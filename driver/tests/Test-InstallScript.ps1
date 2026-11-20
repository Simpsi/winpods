<#
.SYNOPSIS
    Smoke tests for driver/WinPodsAap/install.ps1 on a disposable, elevated Windows machine (the CI runner).

.DESCRIPTION
    Runs install.ps1 in child Windows PowerShell processes and checks the exit code, the final
    WINPODS_RESULT=<code>;<message> line and the log of every run.

    The certificate test adds certificates to LocalMachine\Root and LocalMachine\TrustedPublisher and lets
    install.ps1 -Uninstall remove them, so this script refuses to run outside GitHub Actions unless -Force is
    given. Every test that would change the boot configuration or install a driver uses -WhatIf.

.PARAMETER PackageDir
    A built driver package, e.g. the WinPodsAap-x64-Release artifact.

.PARAMETER Force
    Run outside GitHub Actions anyway (only on a disposable VM).
#>
#Requires -Version 5.1
#Requires -RunAsAdministrator
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSAvoidUsingWriteHost', '', Justification = 'CI test output.')]
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$PackageDir,
    [switch]$Force
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ($env:GITHUB_ACTIONS -ne 'true' -and -not $Force) {
    throw 'These tests change the machine certificate stores. Run them on a CI runner, or pass -Force on a disposable VM.'
}

$InstallScript = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\WinPodsAap\install.ps1')).ProviderPath
$PackageDir = (Resolve-Path -LiteralPath $PackageDir).ProviderPath
$WindowsPowerShell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
$WorkDir = Join-Path ([IO.Path]::GetTempPath()) ('winpods-install-tests-' + [guid]::NewGuid().ToString('N'))
$EmptyDir = Join-Path $WorkDir 'empty'
$MarkerName = 'WinPods AAP test certificate'
$Failures = New-Object -TypeName 'System.Collections.Generic.List[string]'
New-Item -ItemType Directory -Path $EmptyDir -Force | Out-Null

function Add-Failure {
    param([string]$Message)
    Write-Host ('::error::' + $Message)
    $Failures.Add($Message)
}

function Invoke-InstallScript {
    # Runs install.ps1 in a child Windows PowerShell and checks the result line and the log. Returns the exit code.
    param(
        [Parameter(Mandatory = $true)][string]$Name,
        [string[]]$Arguments = @(),
        [Parameter(Mandatory = $true)][int[]]$Expect,
        [switch]$DefaultLog,
        [string]$LogMustContain
    )
    $childArguments = @('-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File', $InstallScript) + $Arguments
    $log = $null
    if (-not $DefaultLog) {
        $log = Join-Path $WorkDir ($Name + '.log')
        $childArguments += @('-LogPath', $log)
    }
    Write-Host ''
    Write-Host ('=== {0}: install.ps1 {1}' -f $Name, ($Arguments -join ' ')) -ForegroundColor Cyan
    $started = (Get-Date).AddSeconds(-2)
    $output = @(& $WindowsPowerShell @childArguments)
    $code = $LASTEXITCODE
    foreach ($line in $output) { Write-Host ('  | ' + $line) }

    $results = @($output | Where-Object { "$_" -like 'WINPODS_RESULT=*' })
    if ($results.Count -ne 1) {
        Add-Failure ('{0}: expected exactly one WINPODS_RESULT line, got {1}' -f $Name, $results.Count)
        return $code
    }
    $result = [string]$results[0]
    $last = @($output | Where-Object { "$_".Trim() } | Select-Object -Last 1)
    if ($last.Count -eq 0 -or [string]$last[0] -ne $result) { Add-Failure ('{0}: WINPODS_RESULT is not the last line' -f $Name) }
    if ($result -notmatch '^WINPODS_RESULT=(\d+);(.+)$') { Add-Failure ('{0}: malformed result line: {1}' -f $Name, $result) }
    elseif ([int]$Matches[1] -ne $code) { Add-Failure ('{0}: result line says {1}, exit code is {2}' -f $Name, $Matches[1], $code) }
    if ($Expect -notcontains $code) { Add-Failure ('{0}: exit code {1}, expected {2}' -f $Name, $code, ($Expect -join ' or ')) }

    if ($DefaultLog) {
        $folder = Join-Path $env:ProgramData 'WinPods'
        $log = Get-ChildItem -LiteralPath $folder -Filter 'install-*.log' -File -ErrorAction SilentlyContinue |
            Where-Object { $_.LastWriteTime -ge $started } | Sort-Object LastWriteTime | Select-Object -Last 1 -ExpandProperty FullName
    }
    if (-not $log -or -not (Test-Path -LiteralPath $log -PathType Leaf)) {
        Add-Failure ('{0}: no log file was written' -f $Name)
        return $code
    }
    $logText = [IO.File]::ReadAllText($log)
    if (-not $logText.Contains($result)) { Add-Failure ('{0}: the log {1} does not contain the result line' -f $Name, $log) }
    if ($LogMustContain -and -not $logText.Contains($LogMustContain)) {
        Add-Failure ("{0}: the log does not contain '{1}'" -f $Name, $LogMustContain)
    }
    # -WhatIf must not leak into the modules install.ps1 calls (a dry run has to read the machine like a real run),
    # and no run on the runner may hit an unexpected error.
    foreach ($forbidden in @('"Set Alias"', 'Get-BitLockerVolume failed', 'Unexpected error')) {
        if ($logText.Contains($forbidden)) { Add-Failure ("{0}: the log contains '{1}'" -f $Name, $forbidden) }
    }
    Write-Host ('  exit code {0}, log {1}' -f $code, $log)
    return $code
}

function Get-PublicCertificate {
    param([Parameter(Mandatory = $true)][System.Security.Cryptography.X509Certificates.X509Certificate2]$Certificate)
    return New-Object -TypeName System.Security.Cryptography.X509Certificates.X509Certificate2 -ArgumentList (, $Certificate.RawData)
}

function New-TestCertificate {
    # A throwaway self-signed code-signing certificate (public part only).
    param([Parameter(Mandatory = $true)][string]$Subject)
    $created = New-SelfSignedCertificate -Subject $Subject -Type CodeSigningCert -CertStoreLocation 'Cert:\LocalMachine\My'
    $public = Get-PublicCertificate -Certificate $created
    Remove-Item -LiteralPath ('Cert:\LocalMachine\My\' + $created.Thumbprint) -DeleteKey
    return $public
}

function Add-StoreCertificate {
    param(
        [Parameter(Mandatory = $true)][string]$StoreName,
        [Parameter(Mandatory = $true)][System.Security.Cryptography.X509Certificates.X509Certificate2]$Certificate,
        [string]$FriendlyName
    )
    $copy = Get-PublicCertificate -Certificate $Certificate
    if ($FriendlyName) { $copy.FriendlyName = $FriendlyName }
    $store = New-Object -TypeName System.Security.Cryptography.X509Certificates.X509Store -ArgumentList $StoreName, ([System.Security.Cryptography.X509Certificates.StoreLocation]::LocalMachine)
    $store.Open([System.Security.Cryptography.X509Certificates.OpenFlags]::ReadWrite)
    try { $store.Add($copy) } finally { $store.Close() }
}

function Test-StoreCertificate {
    param([string]$StoreName, [string]$Thumbprint)
    return (Test-Path -LiteralPath ('Cert:\LocalMachine\{0}\{1}' -f $StoreName, $Thumbprint))
}

function Remove-StoreCertificate {
    param([string]$StoreName, [string]$Thumbprint)
    $path = 'Cert:\LocalMachine\{0}\{1}' -f $StoreName, $Thumbprint
    if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path }
}

function Copy-Package {
    param([string]$Name)
    $target = Join-Path $WorkDir $Name
    New-Item -ItemType Directory -Path $target -Force | Out-Null
    Copy-Item -Path (Join-Path $PackageDir '*') -Destination $target
    return $target
}

Write-Host ('Windows PowerShell: {0}' -f $WindowsPowerShell)
Write-Host ('install.ps1: {0}' -f $InstallScript)
Write-Host ('Package: {0}' -f $PackageDir)
Get-ChildItem -LiteralPath $PackageDir | Format-Table Name, Length -AutoSize | Out-String | Write-Host

# ----------------------------------------------------------------------------------------- invalid usage
[void](Invoke-InstallScript -Name 'usage-enable-and-disable' -Arguments @('-EnableTestSigning', '-DisableTestSigning') -Expect 2 -DefaultLog)
[void](Invoke-InstallScript -Name 'usage-enable-and-uninstall' -Arguments @('-EnableTestSigning', '-Uninstall') -Expect 2)
[void](Invoke-InstallScript -Name 'usage-risk-alone' -Arguments @('-IUnderstandBitLockerRisk') -Expect 2)
[void](Invoke-InstallScript -Name 'usage-uninstall-suspend' -Arguments @('-Uninstall', '-SuspendBitLocker') -Expect 2)
# -PauseOnError must not hang without a console to read from.
[void](Invoke-InstallScript -Name 'usage-pause-on-error' -Arguments @('-EnableTestSigning', '-DisableTestSigning', '-PauseOnError') -Expect 2)

# ----------------------------------------------------------------------------------------- package checks
[void](Invoke-InstallScript -Name 'install-missing-folder' -Arguments @('-PackageDir', (Join-Path $WorkDir 'missing')) -Expect 10)
[void](Invoke-InstallScript -Name 'install-empty-folder' -Arguments @('-PackageDir', $EmptyDir) -Expect 10)

$noCertificate = Copy-Package -Name 'no-certificate'
Remove-Item -LiteralPath (Join-Path $noCertificate 'WinPodsAap.cer')
[void](Invoke-InstallScript -Name 'install-without-certificate' -Arguments @('-PackageDir', $noCertificate) -Expect 11)

$unrelated = New-TestCertificate -Subject 'CN=WinPods smoke test unrelated'
$mismatch = Copy-Package -Name 'mismatch'
[IO.File]::WriteAllBytes((Join-Path $mismatch 'WinPodsAap.cer'), $unrelated.RawData)
[void](Invoke-InstallScript -Name 'install-foreign-certificate' -Arguments @('-PackageDir', $mismatch) -Expect 11)

# The real package: the certificate check must pass. Test mode is off on the runner, so this stops at 20.
[void](Invoke-InstallScript -Name 'install-dry-run' -Arguments @('-PackageDir', $PackageDir, '-WhatIf') -Expect @(0, 20) -LogMustContain 'Certificate check: WinPodsAap.cer')

# ------------------------------------------------------------------------------ boot configuration (dry runs)
# The runner's BitLocker status decides between 0 (off) and 31 (unknown: Windows Server has no BitLocker feature
# by default); 30 would mean it is on. None of these change anything (-WhatIf).
[void](Invoke-InstallScript -Name 'disable-dry-run' -Arguments @('-DisableTestSigning', '-WhatIf') -Expect @(0, 30, 31))
[void](Invoke-InstallScript -Name 'disable-dry-run-risk' -Arguments @('-DisableTestSigning', '-IUnderstandBitLockerRisk', '-WhatIf') -Expect @(0, 30))
[void](Invoke-InstallScript -Name 'disable-dry-run-suspend' -Arguments @('-DisableTestSigning', '-SuspendBitLocker', '-WhatIf') -Expect @(0))
[void](Invoke-InstallScript -Name 'enable-dry-run-risk' -Arguments @('-EnableTestSigning', '-IUnderstandBitLockerRisk', '-WhatIf') -Expect @(0, 21, 30))
[void](Invoke-InstallScript -Name 'suspend-dry-run' -Arguments @('-SuspendBitLocker', '-WhatIf') -Expect @(0))
[void](Invoke-InstallScript -Name 'uninstall-disable-dry-run' -Arguments @('-Uninstall', '-DisableTestSigning', '-IUnderstandBitLockerRisk', '-WhatIf') -Expect @(0, 30))

# ------------------------------------------------------------------------------------- certificate cleanup
# The package's own CI certificate (CN="WDKTestCert runneradmin,<FILETIME>") must be found by its subject alone
# (empty -PackageDir), a certificate with the WinPods friendly name by that name, and nothing else.
$ci = New-Object -TypeName System.Security.Cryptography.X509Certificates.X509Certificate2 -ArgumentList (Join-Path $PackageDir 'WinPodsAap.cer')
$marked = New-TestCertificate -Subject 'CN=WinPods smoke test marked'
$otherWdk = New-TestCertificate -Subject 'CN="WDKTestCert someone,133000000000000000"'
Write-Host ''
Write-Host ('CI certificate: {0} {1}' -f $ci.Subject, $ci.Thumbprint)
Write-Host ('Marked:         {0} {1}' -f $marked.Subject, $marked.Thumbprint)
Write-Host ('Decoys:         {0} {1}; {2} {3}' -f $otherWdk.Subject, $otherWdk.Thumbprint, $unrelated.Subject, $unrelated.Thumbprint)
Add-StoreCertificate -StoreName 'Root' -Certificate $ci
Add-StoreCertificate -StoreName 'TrustedPublisher' -Certificate $ci
Add-StoreCertificate -StoreName 'TrustedPublisher' -Certificate $marked -FriendlyName $MarkerName
Add-StoreCertificate -StoreName 'Root' -Certificate $otherWdk
Add-StoreCertificate -StoreName 'TrustedPublisher' -Certificate $unrelated

try {
    [void](Invoke-InstallScript -Name 'uninstall-dry-run' -Arguments @('-Uninstall', '-PackageDir', $EmptyDir, '-WhatIf') -Expect 0 -LogMustContain $ci.Thumbprint)
    foreach ($check in @(@('Root', $ci), @('TrustedPublisher', $ci), @('TrustedPublisher', $marked))) {
        if (-not (Test-StoreCertificate -StoreName $check[0] -Thumbprint $check[1].Thumbprint)) {
            Add-Failure ('uninstall-dry-run removed {0} from {1}' -f $check[1].Subject, $check[0])
        }
    }

    [void](Invoke-InstallScript -Name 'uninstall' -Arguments @('-Uninstall', '-PackageDir', $EmptyDir) -Expect 0 -LogMustContain $marked.Thumbprint)
    foreach ($check in @(@('Root', $ci), @('TrustedPublisher', $ci), @('TrustedPublisher', $marked))) {
        if (Test-StoreCertificate -StoreName $check[0] -Thumbprint $check[1].Thumbprint) {
            Add-Failure ('uninstall left {0} in {1}' -f $check[1].Subject, $check[0])
        }
    }
    foreach ($check in @(@('Root', $otherWdk), @('TrustedPublisher', $unrelated))) {
        if (-not (Test-StoreCertificate -StoreName $check[0] -Thumbprint $check[1].Thumbprint)) {
            Add-Failure ('uninstall removed the unrelated certificate {0} from {1}' -f $check[1].Subject, $check[0])
        }
    }

    # Nothing left to remove: a second uninstall still succeeds.
    [void](Invoke-InstallScript -Name 'uninstall-again' -Arguments @('-Uninstall', '-PackageDir', $PackageDir) -Expect 0 -LogMustContain 'No WinPods test certificates found.')
}
finally {
    foreach ($storeName in 'Root', 'TrustedPublisher') {
        foreach ($certificate in $ci, $marked, $otherWdk, $unrelated) {
            Remove-StoreCertificate -StoreName $storeName -Thumbprint $certificate.Thumbprint
        }
    }
}

Write-Host ''
if ($Failures.Count -gt 0) {
    Write-Host ('{0} check(s) failed:' -f $Failures.Count) -ForegroundColor Red
    foreach ($failure in $Failures) { Write-Host (' - ' + $failure) }
    exit 1
}
Write-Host 'All install.ps1 smoke tests passed.' -ForegroundColor Green
exit 0
