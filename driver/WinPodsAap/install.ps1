<#
.SYNOPSIS
    Installs or removes the WinPods AAP driver (test-signed development build).

.DESCRIPTION
    DEVELOPMENT AND TESTING ONLY. The driver is test-signed, so Windows must run in test mode
    (bcdedit /set testsigning on, which requires Secure Boot to be disabled in the firmware).
    See docs/DRIVER.md before using this on a machine you care about.

    Run from an elevated PowerShell. By default the script uses the folder it lives in, which is the
    layout of the CI artifact: WinPodsAap.inf, WinPodsAap.sys, WinPodsAap.cat and the test certificate
    WinPodsAap.cer.

    Install:
      1. checks that test mode is active (or turns it on with -EnableTestSigning, then asks for a reboot),
      2. trusts WinPodsAap.cer (LocalMachine Root + TrustedPublisher) so PnP accepts the package,
      3. pnputil /add-driver WinPodsAap.inf /install,
      4. lists the AirPods AAP devnodes the driver now serves.

    Uninstall (-Uninstall): removes the driver package from the driver store, uninstalls it from the
    devnodes and removes the test certificate again. Turning test mode off is left to you.

.PARAMETER PackageDir
    Folder that contains WinPodsAap.inf/.sys/.cat (and optionally WinPodsAap.cer).

.PARAMETER Uninstall
    Remove the driver instead of installing it.

.PARAMETER EnableTestSigning
    Run 'bcdedit /set testsigning on' if test mode is not active. A reboot is required afterwards.

.EXAMPLE
    .\install.ps1 -EnableTestSigning      # first run: enables test mode, then reboot
    .\install.ps1                         # second run: installs the driver

.EXAMPLE
    .\install.ps1 -Uninstall
#>
#Requires -RunAsAdministrator
[CmdletBinding()]
param(
    [string]$PackageDir = $PSScriptRoot,
    [switch]$Uninstall,
    [switch]$EnableTestSigning
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$AapServiceUuid = '74ec2172-0bad-4d01-8f77-997b2be0722a'
$InfName = 'WinPodsAap.inf'
$CertName = 'WinPodsAap.cer'
$CertStores = @('Cert:\LocalMachine\Root', 'Cert:\LocalMachine\TrustedPublisher')

function Test-TestModeActive {
    # SystemStartOptions reflects the options of the *current* boot and is not localized (bcdedit output is).
    $options = (Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control' -Name SystemStartOptions).SystemStartOptions
    return ($options -match '(^|\s)TESTSIGNING(\s|$)')
}

function Test-SecureBootOn {
    try { return [bool](Confirm-SecureBootUEFI) } catch { return $false }   # legacy BIOS / not supported
}

function Get-AapDevices {
    Get-PnpDevice -ErrorAction SilentlyContinue |
        Where-Object { $_.InstanceId -like "BTHENUM\{$AapServiceUuid}*" }
}

function Get-CertThumbprint([string]$Path) {
    (New-Object System.Security.Cryptography.X509Certificates.X509Certificate2 $Path).Thumbprint
}

$PackageDir = (Resolve-Path $PackageDir).Path
$infPath = Join-Path $PackageDir $InfName
$cerPath = Join-Path $PackageDir $CertName

if ($Uninstall) {
    $packages = @(Get-WindowsDriver -Online | Where-Object { $_.OriginalFileName -like "*\$InfName" })
    if ($packages.Count -eq 0) {
        Write-Host "No $InfName package found in the driver store."
    }
    foreach ($package in $packages) {
        Write-Host "Removing $($package.Driver) ($($package.OriginalFileName))"
        & pnputil.exe /delete-driver $package.Driver /uninstall /force
        if ($LASTEXITCODE -ne 0 -and $LASTEXITCODE -ne 3010) {
            Write-Warning "pnputil /delete-driver exited with $LASTEXITCODE"
        }
    }

    if (Test-Path $cerPath) {
        $thumbprint = Get-CertThumbprint $cerPath
        foreach ($store in $CertStores) {
            $item = Join-Path $store $thumbprint
            if (Test-Path $item) {
                Remove-Item $item
                Write-Host "Removed test certificate $thumbprint from $store"
            }
        }
    }

    Write-Host ''
    Write-Host 'Done. To leave test mode: bcdedit /set testsigning off, then reboot (and re-enable Secure Boot).'
    return
}

foreach ($file in $InfName, 'WinPodsAap.sys', 'WinPodsAap.cat') {
    if (-not (Test-Path (Join-Path $PackageDir $file))) {
        throw "$file not found in $PackageDir. Point -PackageDir at the driver package folder."
    }
}

if (-not (Test-TestModeActive)) {
    if (-not $EnableTestSigning) {
        throw 'Windows is not in test mode. Re-run with -EnableTestSigning (or run "bcdedit /set testsigning on"), reboot, then run this script again.'
    }
    if (Test-SecureBootOn) {
        throw 'Secure Boot is enabled, so test signing cannot be turned on. Disable Secure Boot in the firmware settings first (suspend BitLocker and keep the recovery key at hand).'
    }
    & bcdedit.exe /set testsigning on
    if ($LASTEXITCODE -ne 0) { throw "bcdedit /set testsigning on failed with exit code $LASTEXITCODE" }
    Write-Host 'Test signing enabled. Reboot, then run this script again (without -EnableTestSigning).'
    return
}

if (Test-Path $cerPath) {
    foreach ($store in $CertStores) {
        Import-Certificate -FilePath $cerPath -CertStoreLocation $store | Out-Null
        Write-Host "Trusted $CertName in $store"
    }
}
else {
    Write-Warning "$CertName not found; Windows may refuse the package unless its signer is already trusted."
}

Write-Host "pnputil /add-driver $infPath /install"
& pnputil.exe /add-driver $infPath /install
$exitCode = $LASTEXITCODE
if ($exitCode -eq 3010) {
    Write-Warning 'A reboot is required to finish the installation.'
}
elseif ($exitCode -ne 0) {
    Write-Warning "pnputil exited with $exitCode (the package may be staged without a matching device yet)."
}

$devices = @(Get-AapDevices)
if ($devices.Count -eq 0) {
    Write-Warning ('No AirPods AAP devnode (BTHENUM\{' + $AapServiceUuid + '}) found. Pair the AirPods in ' +
        'Windows Settings and connect them once; the driver binds automatically when the devnode appears.')
}
else {
    $devices | Format-Table -AutoSize Status, FriendlyName, InstanceId
}
