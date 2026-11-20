<#
.SYNOPSIS
    Installs or removes the WinPods AAP driver (test-signed development build) and turns Windows test mode
    on or off, with BitLocker safety checks.

.DESCRIPTION
    DEVELOPMENT AND TESTING ONLY. The driver is test-signed, so Windows must run in test mode, and test mode
    needs Secure Boot turned off in the firmware settings. Read docs/DRIVER.md before using this on a machine
    you care about.

    Run it from an elevated Windows PowerShell. By default the script uses the folder it lives in, which is
    the layout of the CI artifact and of the release zip: WinPodsAap.inf, WinPodsAap.sys, WinPodsAap.cat, the
    test certificate WinPodsAap.cer and this script.

    One action per run:

      (no action switch)   Install. Needs test mode. Checks that WinPodsAap.cer signed WinPodsAap.cat,
                           removes every older WinPods test certificate, trusts WinPodsAap.cer in
                           LocalMachine\Root and LocalMachine\TrustedPublisher, runs
                           pnputil /add-driver WinPodsAap.inf /install and lists the AirPods AAP devices.
      -EnableTestSigning   Only turns test mode on (bcdedit /set testsigning on). Never installs the driver.
      -DisableTestSigning  Turns test mode off (bcdedit /set testsigning off). Can follow -Uninstall in the
                           same run.
      -Uninstall           Removes every WinPodsAap package from the driver store and the devices, and every
                           WinPods test certificate.
      -SuspendBitLocker    On its own: suspends BitLocker on the Windows drive for the next two restarts,
                           for example before you turn Secure Boot off or on in the firmware settings.

    BitLocker: before any boot configuration change, the script reads the protection status of the Windows
    drive (Get-BitLockerVolume, then WMI Win32_EncryptableVolume, then manage-bde). It never changes the boot
    configuration while protection is on and not suspended. Add -SuspendBitLocker to suspend it for the next
    two restarts first; Windows resumes it by itself afterwards. If the status cannot be read, the script
    needs -SuspendBitLocker or -IUnderstandBitLockerRisk.

    Certificates: every CI build signs with a new self-signed WDK test certificate,
    CN="WDKTestCert runneradmin,<FILETIME>". Install and uninstall remove from LocalMachine\Root and
    LocalMachine\TrustedPublisher only certificates that are provably WinPods': (1) the signer of this package
    or of a WinPodsAap package in the driver store, and (2) certificates with the friendly name
    'WinPods AAP test certificate', which this script gives every certificate it trusts. The signers of the
    released WinPods packages (v0.1.0-alpha.2, hardcoded thumbprints) are removed only with
    -RemoveLegacyWinPodsCerts; without it they are listed as "not removed". Other self-signed
    "WDKTestCert runneradmin,<digits>" certificates may belong to other projects: they are listed, never
    removed.

    -WhatIf runs every check and prints what would change, without changing anything. The exit codes are the
    same as for a real run, so it works as a preflight check.

    Every run writes a transcript (see -LogPath), prints one final line WINPODS_RESULT=<exit code>;<message>
    and exits with one of the exit codes listed under NOTES.

.PARAMETER PackageDir
    Folder that contains WinPodsAap.inf, .sys, .cat and .cer. Default: the folder of this script. Required
    for install. -Uninstall uses it, if present, to recognize this build's certificate. The other actions
    ignore it.

.PARAMETER Uninstall
    Remove the driver and the WinPods test certificates instead of installing. Test mode stays as it is
    unless -DisableTestSigning is also given (then the BitLocker check runs before anything is removed).

.PARAMETER RemoveLegacyWinPodsCerts
    Only with install or -Uninstall: also remove the certificates of released WinPods packages
    (v0.1.0-alpha.2 x64 and ARM64, matched by thumbprint), which older installers trusted without a mark.

.PARAMETER EnableTestSigning
    Turn test mode on (bcdedit /set testsigning on) and nothing else. Does nothing if test mode is already
    active. Fails with exit code 21 while Secure Boot is on. Restart Windows afterwards.

.PARAMETER DisableTestSigning
    Turn test mode off (bcdedit /set testsigning off). Does nothing if Secure Boot is on and test mode is not
    active (Windows ignores test signing then). Restart Windows afterwards, then turn Secure Boot back on in
    the firmware settings.

.PARAMETER SuspendBitLocker
    With -EnableTestSigning or -DisableTestSigning: suspend BitLocker on the Windows drive for the next two
    restarts before bcdedit runs. On its own: only suspend BitLocker (before changing Secure Boot in the
    firmware settings). Uses Suspend-BitLocker -RebootCount 2, or manage-bde -protectors -disable.

.PARAMETER IUnderstandBitLockerRisk
    Only with -EnableTestSigning or -DisableTestSigning: continue when the BitLocker status of the Windows
    drive cannot be determined. It never overrides a drive that is known to be protected.

.PARAMETER PauseOnError
    When the script fails, wait for Enter before the window closes, so the error stays readable.

.PARAMETER LogPath
    Path of the transcript. Default: %ProgramData%\WinPods\install-<yyyyMMdd-HHmmss>.log. An existing file
    is overwritten, so one file holds one run. The script refuses to write through a symbolic link or
    junction.

.OUTPUTS
    System.String. Exactly one line on the success output stream, the last line of the run:
    WINPODS_RESULT=<exit code>;<message>
    The message is a single line; split at the first ';'. Everything else is host output, which the
    transcript also records.

.NOTES
    Exit codes:
       0  Success (the message says whether a restart is needed).
       1  Unexpected error. Also what PowerShell itself returns when the parameters cannot be bound or the
          script is not elevated (#Requires -RunAsAdministrator); in those cases there is no log.
       2  Invalid parameter combination.
       3  32-bit PowerShell on 64-bit Windows; run the 64-bit Windows PowerShell.
      10  Driver package incomplete: the folder or WinPodsAap.inf/.sys/.cat is missing.
      11  Package certificate problem: WinPodsAap.cer is missing, unreadable, or did not sign WinPodsAap.cat.
      20  Test mode is not active (install needs it).
      21  Secure Boot is on, so test mode cannot be turned on.
      22  bcdedit failed.
      30  BitLocker protects the Windows drive and is not suspended; run again with -SuspendBitLocker.
      31  BitLocker status unknown; run again with -SuspendBitLocker or -IUnderstandBitLockerRisk.
      32  Suspending BitLocker failed or is not possible.
      40  Adding or removing a certificate failed.
      50  pnputil could not install the driver.
      51  The driver could not be removed (or the driver store could not be read).

.EXAMPLE
    .\install.ps1 -SuspendBitLocker
    Suspends BitLocker for two restarts. Then turn off Secure Boot in the firmware settings.

.EXAMPLE
    .\install.ps1 -EnableTestSigning -SuspendBitLocker
    Turns test mode on (suspending BitLocker first if it protects the drive). Restart Windows afterwards.

.EXAMPLE
    .\install.ps1
    Installs the driver from the script's folder (test mode must be active).

.EXAMPLE
    .\install.ps1 -Uninstall -DisableTestSigning -SuspendBitLocker
    Removes the driver and its certificates and turns test mode off. Restart, then turn Secure Boot back on.

.EXAMPLE
    .\install.ps1 -DisableTestSigning -WhatIf
    Shows what turning test mode off would do, including the BitLocker check, without changing anything.
#>
#Requires -Version 5.1
#Requires -RunAsAdministrator
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSAvoidUsingWriteHost', '', Justification = 'Interactive installer: host output is meant for the console window and the transcript.')]
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [string]$PackageDir = $PSScriptRoot,
    [switch]$Uninstall,
    [switch]$EnableTestSigning,
    [switch]$DisableTestSigning,
    [switch]$SuspendBitLocker,
    [switch]$IUnderstandBitLockerRisk,
    [switch]$RemoveLegacyWinPodsCerts,
    [switch]$PauseOnError,
    [string]$LogPath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# Exit codes. Documented in NOTES above and in docs/DRIVER.md; the app maps them to messages, so never renumber.
$ExitSuccess = 0
$ExitUnexpected = 1
$ExitUsage = 2
$ExitUnsupportedHost = 3
$ExitPackageIncomplete = 10
$ExitCertificateInvalid = 11
$ExitTestModeOff = 20
$ExitSecureBootOn = 21
$ExitBcdeditFailed = 22
$ExitBitLockerOn = 30
$ExitBitLockerUnknown = 31
$ExitBitLockerSuspendFailed = 32
$ExitCertificateStoreFailed = 40
$ExitInstallFailed = 50
$ExitUninstallFailed = 51

$AapServiceUuid = '74ec2172-0bad-4d01-8f77-997b2be0722a'
$InfName = 'WinPodsAap.inf'
$SysName = 'WinPodsAap.sys'
$CatName = 'WinPodsAap.cat'
$CerName = 'WinPodsAap.cer'
$CertStoreNames = @('Root', 'TrustedPublisher')
# Every certificate this script trusts gets this friendly name, so later runs find it whatever its subject.
$CertFriendlyName = 'WinPods AAP test certificate'
# The WDK test-signs each CI build with a new self-signed certificate CN="WDKTestCert runneradmin,<FILETIME>"
# (runneradmin is the account of GitHub's Windows runners). Other projects built on GitHub get the same kind
# of subject, so a subject match alone never removes anything: such certificates are only listed.
$CiCertNamePattern = '^WDKTestCert runneradmin,\d+$'
# Signers of the released WinPods driver packages, read from the .cer (and checked against the .cat) of each
# release zip. v0.1.0-alpha.1 shipped no driver package. Older installers trusted these without a friendly
# name; -RemoveLegacyWinPodsCerts removes them. Add the signers of future releases here only if they predate
# the friendly name (the current script marks everything it trusts).
$LegacyReleaseSigners = @{
    '2924E615707C84D918C71CEA3A123B5ED814CD7B' = 'v0.1.0-alpha.2 x64'
    'A5A1B548561EC11C69E52689342FF71DF110F2B1' = 'v0.1.0-alpha.2 ARM64'
}
$BitLockerRebootCount = 2
$RecoveryKeyUrl = 'https://aka.ms/myrecoverykey'
$SystemDrive = $env:SystemDrive
$System32 = [Environment]::GetFolderPath([Environment+SpecialFolder]::System)
$Bcdedit = Join-Path $System32 'bcdedit.exe'
$PnpUtil = Join-Path $System32 'pnputil.exe'
$ManageBde = Join-Path $System32 'manage-bde.exe'

$script:ResultMessage = ''


# ------------------------------------------------------------------------------------------------- helpers

function Exit-Install {
    # Ends the run with a documented exit code. The handler at the bottom turns it into the result line.
    param(
        [Parameter(Mandatory = $true)][int]$Code,
        [Parameter(Mandatory = $true)][string]$Message
    )
    $exception = New-Object -TypeName System.Exception -ArgumentList $Message
    $exception.Data['WinPodsExitCode'] = $Code
    throw $exception
}

function Write-Step {
    param([string]$Text)
    Write-Host ''
    Write-Host ('==> ' + $Text) -ForegroundColor Cyan
}

function Invoke-Native {
    # Runs a System32 tool and echoes its output through PowerShell, so the transcript records it (output that
    # a tool writes straight to the console is not recorded).
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)][string]$FilePath,
        [string[]]$ArgumentList = @()
    )
    if (-not (Test-Path -LiteralPath $FilePath -PathType Leaf)) {
        throw "$FilePath was not found."
    }
    Write-Host ('> {0} {1}' -f [IO.Path]::GetFileName($FilePath), ($ArgumentList -join ' '))
    # Windows PowerShell 5.1 turns redirected stderr lines into terminating errors under 'Stop'.
    $ErrorActionPreference = 'Continue'
    $lines = @(& $FilePath @ArgumentList 2>&1 | ForEach-Object { $_.ToString() })
    $exitCode = $LASTEXITCODE
    foreach ($line in $lines) {
        if ($line.Trim()) { Write-Host ('  ' + $line) }
    }
    return [pscustomobject]@{ ExitCode = $exitCode; Output = $lines }
}

function Get-FirstLine {
    param([string[]]$Lines)
    $first = @($Lines | Where-Object { $_ -and $_.Trim() } | Select-Object -First 1)
    if ($first.Count -eq 0) { return '(no output)' }
    return $first[0].Trim()
}

function Test-ReparsePoint {
    param([string]$Path)
    if (-not (Test-Path -LiteralPath $Path)) { return $false }
    $item = Get-Item -LiteralPath $Path -Force
    return [bool]($item.Attributes -band [IO.FileAttributes]::ReparsePoint)
}

function Open-InstallLog {
    # Starts the transcript. Returns its path, or $null when it cannot be written (the run continues).
    param([string]$Path)
    try {
        if ([string]::IsNullOrWhiteSpace($Path)) {
            $folder = Join-Path $env:ProgramData 'WinPods'
            $Path = Join-Path $folder ('install-{0}.log' -f (Get-Date -Format 'yyyyMMdd-HHmmss'))
        }
        $Path = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path)
        $folder = Split-Path -Parent $Path
        if (-not (Test-Path -LiteralPath $folder -PathType Container)) {
            New-Item -ItemType Directory -Path $folder -Force -WhatIf:$false | Out-Null
        }
        # This runs elevated: never follow a link that someone planted in a user-writable folder.
        if ((Test-ReparsePoint -Path $folder) -or (Test-ReparsePoint -Path $Path)) {
            throw "$Path or its folder is a symbolic link or junction."
        }
        Start-Transcript -LiteralPath $Path -Force -WhatIf:$false | Out-Null
        return $Path
    }
    catch {
        Write-Warning ('Could not write the log {0}: {1}' -f $Path, $_.Exception.Message)
        return $null
    }
}

function Close-InstallLog {
    try { Stop-Transcript | Out-Null }
    catch { Write-Verbose ('Stop-Transcript: ' + $_.Exception.Message) }
}

function Wait-ForEnter {
    param([string]$Prompt)
    try { [void](Read-Host $Prompt) }
    catch { Write-Verbose ('No interactive console: ' + $_.Exception.Message) }
}

function Resolve-PackageDir {
    param([string]$Path, [switch]$Required)
    if (-not [string]::IsNullOrWhiteSpace($Path) -and (Test-Path -LiteralPath $Path -PathType Container)) {
        return (Resolve-Path -LiteralPath $Path).ProviderPath
    }
    if ($Required) {
        Exit-Install -Code $ExitPackageIncomplete -Message ("The driver package folder '$Path' was not found. " +
            'Choose the extracted WinPodsAap folder (-PackageDir).')
    }
    return $null
}


# ------------------------------------------------------------------------------- test mode and Secure Boot

function Test-TestModeActive {
    # SystemStartOptions holds the options of the *current* boot and is not localized (bcdedit output is).
    $options = (Get-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Control' -Name SystemStartOptions).SystemStartOptions
    return [bool]($options -match '(^|[\s/])TESTSIGNING([\s/]|$)')
}

function Test-SecureBootOn {
    try {
        return [bool](Confirm-SecureBootUEFI -ErrorAction Stop)
    }
    catch {
        # Legacy BIOS, or the cmdlet is unavailable: read the state Windows mirrors into the registry.
        try {
            $state = Get-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Control\SecureBoot\State' -Name UEFISecureBootEnabled -ErrorAction Stop
            return ($state.UEFISecureBootEnabled -eq 1)
        }
        catch {
            return $false
        }
    }
}

function Set-TestSigning {
    [CmdletBinding(SupportsShouldProcess = $true)]
    param([Parameter(Mandatory = $true)][ValidateSet('on', 'off')][string]$Value)
    if (-not $PSCmdlet.ShouldProcess('Windows boot configuration', "bcdedit /set testsigning $Value")) {
        return
    }
    $result = Invoke-Native -FilePath $Bcdedit -ArgumentList @('/set', 'testsigning', $Value)
    if ($result.ExitCode -ne 0) {
        $detail = Get-FirstLine -Lines $result.Output
        Exit-Install -Code $ExitBcdeditFailed -Message "bcdedit /set testsigning $Value failed (exit code $($result.ExitCode)): $detail"
    }
}


# ------------------------------------------------------------------------------------------------ BitLocker

function Get-OsVolumeBitLocker {
    # Protection status of the Windows drive. State: 'On', 'Off' (not encrypted, or protection suspended) or
    # 'Unknown'. Encrypted: $true, $false, or $null when the source cannot tell.
    if (Get-Command -Name Get-BitLockerVolume -ErrorAction SilentlyContinue) {
        try {
            $volume = Get-BitLockerVolume -MountPoint $SystemDrive -ErrorAction Stop | Select-Object -First 1
            if ($null -ne $volume) {
                $protection = [string]$volume.ProtectionStatus
                $volumeStatus = [string]$volume.VolumeStatus
                $detail = "ProtectionStatus=$protection, VolumeStatus=$volumeStatus"
                if ($protection -eq 'On' -or $protection -eq 'Off') {
                    return [pscustomobject]@{
                        State = $protection; Encrypted = ($volumeStatus -ne 'FullyDecrypted')
                        Source = 'Get-BitLockerVolume'; Detail = $detail
                    }
                }
                Write-Host ('Get-BitLockerVolume: ' + $detail)
            }
        }
        catch {
            Write-Host ('Get-BitLockerVolume failed: ' + $_.Exception.Message)
        }
    }
    else {
        Write-Host 'Get-BitLockerVolume is not available (BitLocker module missing).'
    }

    try {
        $volume = Get-CimInstance -Namespace 'root\CIMV2\Security\MicrosoftVolumeEncryption' -ClassName Win32_EncryptableVolume -Filter "DriveLetter='$SystemDrive'" -ErrorAction Stop |
            Select-Object -First 1
        if ($null -ne $volume) {
            $protection = [int]$volume.ProtectionStatus   # 0 off, 1 on, 2 unknown
            $conversion = [int]$volume.ConversionStatus   # 0 fully decrypted
            $detail = "ProtectionStatus=$protection, ConversionStatus=$conversion"
            if ($protection -eq 0 -or $protection -eq 1) {
                $state = 'Off'
                if ($protection -eq 1) { $state = 'On' }
                return [pscustomobject]@{
                    State = $state; Encrypted = ($conversion -ne 0)
                    Source = 'Win32_EncryptableVolume'; Detail = $detail
                }
            }
            Write-Host ('Win32_EncryptableVolume: ' + $detail)
        }
        else {
            Write-Host "Win32_EncryptableVolume has no entry for $SystemDrive."
        }
    }
    catch {
        Write-Host ('Win32_EncryptableVolume is not available: ' + $_.Exception.Message)
    }

    if (Test-Path -LiteralPath $ManageBde -PathType Leaf) {
        try {
            $result = Invoke-Native -FilePath $ManageBde -ArgumentList @('-status', $SystemDrive)
            $text = $result.Output -join "`n"
            # English output only. Localized output stays 'Unknown' rather than being guessed at.
            if ($result.ExitCode -eq 0 -and $text -match 'Protection Status:\s+Protection (On|Off)\b') {
                $state = 'Off'
                if ($Matches[1] -eq 'On') { $state = 'On' }
                $encrypted = $null
                if ($text -match 'Conversion Status:\s+Fully Decrypted') { $encrypted = $false }
                elseif ($text -match 'Conversion Status:\s+\S') { $encrypted = $true }
                return [pscustomobject]@{
                    State = $state; Encrypted = $encrypted
                    Source = 'manage-bde'; Detail = "Protection $state"
                }
            }
        }
        catch {
            Write-Host ('manage-bde failed: ' + $_.Exception.Message)
        }
    }
    else {
        Write-Host 'manage-bde.exe is not available.'
    }

    return [pscustomobject]@{ State = 'Unknown'; Encrypted = $null; Source = 'none'; Detail = 'status could not be read' }
}

function Suspend-OsVolumeBitLocker {
    # Returns 'Suspended', 'WhatIf' or 'NoTool'. Throws when the tool fails.
    [CmdletBinding(SupportsShouldProcess = $true)]
    [OutputType([string])]
    param()
    $target = "BitLocker on $SystemDrive"
    if (-not $PSCmdlet.ShouldProcess($target, "Suspend protection for the next $BitLockerRebootCount restarts")) {
        return 'WhatIf'
    }
    if (Get-Command -Name Suspend-BitLocker -ErrorAction SilentlyContinue) {
        Write-Host "> Suspend-BitLocker -MountPoint $SystemDrive -RebootCount $BitLockerRebootCount"
        Suspend-BitLocker -MountPoint $SystemDrive -RebootCount $BitLockerRebootCount -Confirm:$false -ErrorAction Stop | Out-Null
        return 'Suspended'
    }
    if (Test-Path -LiteralPath $ManageBde -PathType Leaf) {
        $result = Invoke-Native -FilePath $ManageBde -ArgumentList @('-protectors', '-disable', $SystemDrive, '-RebootCount', "$BitLockerRebootCount")
        if ($result.ExitCode -ne 0) {
            throw ('manage-bde -protectors -disable failed (exit code {0}): {1}' -f $result.ExitCode, (Get-FirstLine -Lines $result.Output))
        }
        return 'Suspended'
    }
    return 'NoTool'
}

function Get-RecoveryKeyHint {
    return ('Before you continue, make sure you can get the BitLocker recovery key: {0} (Microsoft account), ' +
        'your work or school IT, a printout, or run "manage-bde -protectors -get {1}" as administrator and ' +
        'write down the 48-digit recovery password.') -f $RecoveryKeyUrl, $SystemDrive
}

function Assert-BootConfigChangeAllowed {
    # Never change the boot configuration while BitLocker protects the Windows drive and is not suspended:
    # Windows would ask for the recovery key at the next start. Suspends it when -SuspendBitLocker is given.
    Write-Step "Checking BitLocker on $SystemDrive"
    $status = Get-OsVolumeBitLocker
    Write-Host ('BitLocker ({0}): {1} (source: {2}; {3})' -f $SystemDrive, $status.State, $status.Source, $status.Detail)

    if ($status.State -eq 'Off') {
        if ($SuspendBitLocker -and $status.Encrypted -eq $true) {
            # Encrypted but not protected: suspended already. Suspend again so the restart count covers the
            # restarts ahead (an earlier suspension may have one restart left).
            try {
                if ((Suspend-OsVolumeBitLocker -WhatIf:$script:DryRun) -eq 'Suspended') {
                    $script:BitLockerNote = "BitLocker stays suspended for the next $BitLockerRebootCount restarts."
                }
            }
            catch {
                Write-Warning ('Could not renew the BitLocker suspension: ' + $_.Exception.Message)
                $script:BitLockerNote = 'BitLocker is suspended, but the restart count could not be renewed.'
            }
        }
        elseif ($status.Encrypted -eq $true) {
            $script:BitLockerNote = 'BitLocker is suspended at the moment; suspend it again (install.ps1 -SuspendBitLocker) before you change Secure Boot.'
        }
        Write-Host 'BitLocker does not block the change.'
        return
    }

    if ($status.State -eq 'On') {
        if (-not $SuspendBitLocker) {
            Exit-Install -Code $ExitBitLockerOn -Message ("BitLocker protects $SystemDrive. Changing the boot configuration now " +
                'would make Windows ask for the BitLocker recovery key at the next start. Run again with ' +
                "-SuspendBitLocker to suspend BitLocker for the next $BitLockerRebootCount restarts (it resumes by itself). " +
                (Get-RecoveryKeyHint))
        }
        try {
            $outcome = Suspend-OsVolumeBitLocker -WhatIf:$script:DryRun
        }
        catch {
            Exit-Install -Code $ExitBitLockerSuspendFailed -Message ("Could not suspend BitLocker on $SystemDrive. " +
                $_.Exception.Message + ' Nothing was changed.')
        }
        if ($outcome -eq 'NoTool') {
            Exit-Install -Code $ExitBitLockerSuspendFailed -Message ("BitLocker protects $SystemDrive, but neither Suspend-BitLocker " +
                'nor manage-bde is available to suspend it. Suspend it in Control Panel > BitLocker Drive Encryption, then run again.')
        }
        if ($outcome -eq 'Suspended') {
            $after = Get-OsVolumeBitLocker
            if ($after.State -eq 'On') {
                Exit-Install -Code $ExitBitLockerSuspendFailed -Message ("BitLocker on $SystemDrive still reports protection on after " +
                    'suspending it. Nothing was changed. Suspend it in Control Panel > BitLocker Drive Encryption, then run again.')
            }
            $script:BitLockerNote = "BitLocker is suspended for the next $BitLockerRebootCount restarts and resumes by itself."
            Write-Host $script:BitLockerNote
        }
        return
    }

    # Unknown: no source could tell.
    if ($SuspendBitLocker) {
        $outcome = $null
        $failure = $null
        try { $outcome = Suspend-OsVolumeBitLocker -WhatIf:$script:DryRun }
        catch { $failure = $_.Exception.Message }
        if ($outcome -eq 'Suspended') {
            $script:BitLockerNote = "BitLocker is suspended for the next $BitLockerRebootCount restarts and resumes by itself."
            Write-Host $script:BitLockerNote
            return
        }
        if ($outcome -eq 'WhatIf') { return }
        $reason = 'no BitLocker tool is available'
        if ($failure) { $reason = $failure }
        if ($IUnderstandBitLockerRisk) {
            Write-Warning ("BitLocker status unknown and it could not be suspended ($reason); continuing because " +
                '-IUnderstandBitLockerRisk was given.')
            return
        }
        if ($failure) {
            Exit-Install -Code $ExitBitLockerSuspendFailed -Message ("The BitLocker status of $SystemDrive is unknown and " +
                "suspending it failed: $failure Nothing was changed.")
        }
        Exit-Install -Code $ExitBitLockerSuspendFailed -Message ("The BitLocker status of $SystemDrive is unknown and no BitLocker " +
            'tool is available to suspend it. If this PC does not use BitLocker or device encryption, run again with ' +
            '-IUnderstandBitLockerRisk. ' + (Get-RecoveryKeyHint))
    }
    if ($IUnderstandBitLockerRisk) {
        Write-Warning 'BitLocker status unknown; continuing because -IUnderstandBitLockerRisk was given.'
        return
    }
    Exit-Install -Code $ExitBitLockerUnknown -Message ("Could not determine whether BitLocker protects $SystemDrive, so the boot " +
        'configuration was not changed. Run again with -SuspendBitLocker (recommended), or with ' +
        '-IUnderstandBitLockerRisk if this PC does not use BitLocker or device encryption. ' + (Get-RecoveryKeyHint))
}


# --------------------------------------------------------------------------------------------- certificates

function Get-CertificateFromFile {
    param([Parameter(Mandatory = $true)][string]$Path)
    return New-Object -TypeName System.Security.Cryptography.X509Certificates.X509Certificate2 -ArgumentList $Path
}

function Get-SignerThumbprint {
    # Thumbprint of the certificate that signed a file (a catalog here), or $null.
    param([string]$Path)
    if ([string]::IsNullOrWhiteSpace($Path) -or -not (Test-Path -LiteralPath $Path -PathType Leaf)) { return $null }
    try {
        $signature = Get-AuthenticodeSignature -LiteralPath $Path -ErrorAction Stop
        if ($null -ne $signature.SignerCertificate) { return $signature.SignerCertificate.Thumbprint }
        Write-Host ('No signer found in {0}: {1}' -f $Path, $signature.StatusMessage)
    }
    catch {
        Write-Host ('Could not read the signature of {0}: {1}' -f $Path, $_.Exception.Message)
    }
    return $null
}

function Get-WinPodsDriverPackage {
    # Third-party driver store packages whose original INF is WinPodsAap.inf (published as oemNN.inf).
    return @(Get-WindowsDriver -Online -ErrorAction Stop | Where-Object { $_.OriginalFileName -like "*\$InfName" })
}

function Get-KnownWinPodsThumbprint {
    # Certificates known to have signed WinPods packages: the catalogs of the packages in the driver store, and
    # the .cer/.cat of the package folder.
    param([object[]]$DriverPackage = @(), [string]$Folder)
    $thumbprints = New-Object -TypeName 'System.Collections.Generic.List[string]'
    foreach ($package in $DriverPackage) {
        $storeFolder = Split-Path -Parent $package.OriginalFileName
        foreach ($catalog in @(Get-ChildItem -LiteralPath $storeFolder -Filter '*.cat' -File -ErrorAction SilentlyContinue)) {
            $thumbprint = Get-SignerThumbprint -Path $catalog.FullName
            if ($thumbprint) { $thumbprints.Add($thumbprint) }
        }
    }
    if ($Folder) {
        $cerPath = Join-Path $Folder $CerName
        if (Test-Path -LiteralPath $cerPath -PathType Leaf) {
            try { $thumbprints.Add((Get-CertificateFromFile -Path $cerPath).Thumbprint) }
            catch { Write-Host ('Could not read {0}: {1}' -f $cerPath, $_.Exception.Message) }
        }
        $thumbprint = Get-SignerThumbprint -Path (Join-Path $Folder $CatName)
        if ($thumbprint) { $thumbprints.Add($thumbprint) }
    }
    return @($thumbprints | Sort-Object -Unique)
}

function Get-WinPodsCertificateClass {
    # Classifies a certificate. Only what is provably WinPods' is removed by default:
    #   Remove      signed a WinPods package (catalog in the driver store or the package folder), or carries the
    #               friendly name this script gives every certificate it trusts; also a released WinPods signer
    #               when -RemoveLegacyWinPodsCerts is given
    #   Legacy      signer of a released WinPods package (hardcoded thumbprint), kept without the switch
    #   Unverified  a GitHub-built WDK test certificate that cannot be tied to WinPods: listed, never removed
    # Returns $null for every other certificate.
    param(
        [Parameter(Mandatory = $true)][System.Security.Cryptography.X509Certificates.X509Certificate2]$Certificate,
        [string[]]$KnownThumbprint = @()
    )
    if ($KnownThumbprint -contains $Certificate.Thumbprint) {
        return [pscustomobject]@{ Action = 'Remove'; Reason = 'signed a WinPods driver package' }
    }
    if ($Certificate.FriendlyName -eq $CertFriendlyName) {
        return [pscustomobject]@{ Action = 'Remove'; Reason = "friendly name '$CertFriendlyName'" }
    }
    if ($LegacyReleaseSigners.ContainsKey($Certificate.Thumbprint)) {
        $release = $LegacyReleaseSigners[$Certificate.Thumbprint]
        if ($RemoveLegacyWinPodsCerts) {
            return [pscustomobject]@{ Action = 'Remove'; Reason = "signer of WinPods $release (-RemoveLegacyWinPodsCerts)" }
        }
        return [pscustomobject]@{ Action = 'Legacy'; Reason = "signer of WinPods $release; not removed (use -RemoveLegacyWinPodsCerts)" }
    }
    $simpleName = [System.Security.Cryptography.X509Certificates.X509NameType]::SimpleName
    $subject = $Certificate.GetNameInfo($simpleName, $false)
    $issuer = $Certificate.GetNameInfo($simpleName, $true)
    if ($subject -match $CiCertNamePattern -and $subject -eq $issuer) {
        return [pscustomobject]@{ Action = 'Unverified'; Reason = 'WDK test certificate of some GitHub-built driver, not provably WinPods; not removed' }
    }
    return $null
}

function Find-WinPodsCertificate {
    # WinPods test certificates and look-alikes in LocalMachine\Root and LocalMachine\TrustedPublisher.
    param([string[]]$KnownThumbprint = @())
    $location = [System.Security.Cryptography.X509Certificates.StoreLocation]::LocalMachine
    foreach ($storeName in $CertStoreNames) {
        $store = New-Object -TypeName System.Security.Cryptography.X509Certificates.X509Store -ArgumentList $storeName, $location
        $store.Open([System.Security.Cryptography.X509Certificates.OpenFlags]::ReadOnly)
        try {
            foreach ($certificate in $store.Certificates) {
                $class = Get-WinPodsCertificateClass -Certificate $certificate -KnownThumbprint $KnownThumbprint
                if ($null -ne $class) {
                    [pscustomobject]@{
                        Store = $storeName; Action = $class.Action; Thumbprint = $certificate.Thumbprint
                        Subject = $certificate.Subject; Reason = $class.Reason
                    }
                }
            }
        }
        finally {
            $store.Close()
        }
    }
}

function Get-LegacyCertificateNote {
    # Result-message hint when released WinPods signers were found but kept (no -RemoveLegacyWinPodsCerts).
    param([object[]]$Certificate = @())
    $legacy = @($Certificate | Where-Object { $_.Action -eq 'Legacy' } | ForEach-Object { $_.Thumbprint } | Sort-Object -Unique)
    if ($legacy.Count -eq 0) { return '' }
    return (' {0} certificate(s) of older WinPods releases were not removed; run again with -RemoveLegacyWinPodsCerts ' +
        'to remove them.') -f $legacy.Count
}

function Remove-TrustedCertificate {
    # Returns how many store entries were removed.
    [CmdletBinding(SupportsShouldProcess = $true)]
    [OutputType([int])]
    param([object[]]$Certificate = @())
    $location = [System.Security.Cryptography.X509Certificates.StoreLocation]::LocalMachine
    $removed = 0
    foreach ($entry in $Certificate) {
        $target = 'LocalMachine\{0}: {1} ({2})' -f $entry.Store, $entry.Subject, $entry.Thumbprint
        if (-not $PSCmdlet.ShouldProcess($target, 'Remove certificate')) { continue }
        $store = New-Object -TypeName System.Security.Cryptography.X509Certificates.X509Store -ArgumentList $entry.Store, $location
        $store.Open([System.Security.Cryptography.X509Certificates.OpenFlags]::ReadWrite)
        try {
            $matching = $store.Certificates.Find([System.Security.Cryptography.X509Certificates.X509FindType]::FindByThumbprint, $entry.Thumbprint, $false)
            foreach ($item in $matching) { $store.Remove($item) }
        }
        finally {
            $store.Close()
        }
        $removed++
        Write-Host ('Removed {0} [{1}]' -f $target, $entry.Reason)
    }
    return $removed
}

function Add-TrustedCertificate {
    # Trusts the package certificate in LocalMachine\Root and LocalMachine\TrustedPublisher and marks it with
    # the WinPods friendly name.
    [CmdletBinding(SupportsShouldProcess = $true)]
    param([Parameter(Mandatory = $true)][string]$Path)
    $location = [System.Security.Cryptography.X509Certificates.StoreLocation]::LocalMachine
    foreach ($storeName in $CertStoreNames) {
        if (-not $PSCmdlet.ShouldProcess("LocalMachine\$storeName", "Trust $CerName")) { continue }
        $certificate = Get-CertificateFromFile -Path $Path
        $certificate.FriendlyName = $CertFriendlyName
        $store = New-Object -TypeName System.Security.Cryptography.X509Certificates.X509Store -ArgumentList $storeName, $location
        $store.Open([System.Security.Cryptography.X509Certificates.OpenFlags]::ReadWrite)
        try { $store.Add($certificate) }
        finally { $store.Close() }
        Write-Host ('Trusted {0} ({1}) in LocalMachine\{2}' -f $CerName, $certificate.Thumbprint, $storeName)
    }
}

function Write-CertificateTable {
    param([object[]]$Certificate = @())
    if ($Certificate.Count -eq 0) { return }
    $Certificate | Format-Table -AutoSize Store, Action, Thumbprint, Subject, Reason | Out-String -Width 260 | Write-Host
}


# ------------------------------------------------------------------------------------------- driver store

function Get-AapDevice {
    return @(Get-PnpDevice -ErrorAction SilentlyContinue | Where-Object { $_.InstanceId -like "BTHENUM\{$AapServiceUuid}*" })
}

function Get-AapDeviceDriver {
    # Which driver each AirPods AAP devnode uses (oemNN.inf and provider).
    param([object[]]$Device = @())
    foreach ($item in $Device) {
        $inf = $null
        $provider = $null
        try {
            $inf = (Get-PnpDeviceProperty -InstanceId $item.InstanceId -KeyName 'DEVPKEY_Device_DriverInfPath' -ErrorAction Stop).Data
            $provider = (Get-PnpDeviceProperty -InstanceId $item.InstanceId -KeyName 'DEVPKEY_Device_DriverProvider' -ErrorAction Stop).Data
        }
        catch {
            Write-Host ('Could not read the driver of {0}: {1}' -f $item.InstanceId, $_.Exception.Message)
        }
        [pscustomobject]@{ Status = $item.Status; DriverInf = $inf; Provider = $provider; InstanceId = $item.InstanceId }
    }
}

function Install-DriverPackage {
    # Returns pnputil's exit code, or $null under -WhatIf.
    [CmdletBinding(SupportsShouldProcess = $true)]
    param([Parameter(Mandatory = $true)][string]$InfPath)
    if (-not $PSCmdlet.ShouldProcess($InfPath, 'pnputil /add-driver /install')) { return $null }
    return (Invoke-Native -FilePath $PnpUtil -ArgumentList @('/add-driver', $InfPath, '/install')).ExitCode
}

function Uninstall-DriverPackage {
    # Returns pnputil's exit code, or $null under -WhatIf.
    [CmdletBinding(SupportsShouldProcess = $true)]
    param([Parameter(Mandatory = $true)][string]$PublishedName, [string]$OriginalFileName)
    if (-not $PSCmdlet.ShouldProcess("$PublishedName ($OriginalFileName)", 'pnputil /delete-driver /uninstall /force')) { return $null }
    return (Invoke-Native -FilePath $PnpUtil -ArgumentList @('/delete-driver', $PublishedName, '/uninstall', '/force')).ExitCode
}


# ------------------------------------------------------------------------------------------------- actions

function Invoke-EnableTestSigning {
    Write-Step 'Turning test mode on'
    if (Test-TestModeActive) {
        $script:ResultMessage = 'Test mode is already on. Nothing changed.'
        return
    }
    if (Test-SecureBootOn) {
        Exit-Install -Code $ExitSecureBootOn -Message ('Secure Boot is on, so test mode cannot be turned on. If BitLocker protects ' +
            'this PC, suspend it first (install.ps1 -SuspendBitLocker), then turn off Secure Boot in the firmware ' +
            'settings (UEFI setup) and run this step again.')
    }
    Assert-BootConfigChangeAllowed
    Set-TestSigning -Value 'on' -WhatIf:$script:DryRun
    if ($script:DryRun) {
        $script:ResultMessage = 'Dry run: test mode would be turned on (bcdedit /set testsigning on). Nothing changed.'
        return
    }
    $script:ResultMessage = 'Test mode is turned on. Restart Windows, then install the driver.'
    if ($script:BitLockerNote) { $script:ResultMessage += ' ' + $script:BitLockerNote }
}

function Test-TestSigningOffNeeded {
    # With Secure Boot on, Windows ignores test signing and bcdedit refuses to touch it: nothing to turn off.
    if ((Test-SecureBootOn) -and -not (Test-TestModeActive)) {
        Write-Host 'Secure Boot is on and test mode is not active: nothing to turn off.'
        return $false
    }
    return $true
}

function Invoke-DisableTestSigning {
    # Returns the part of the result message that describes test mode.
    param([switch]$BootConfigChecked)
    Write-Step 'Turning test mode off'
    if (-not $BootConfigChecked) {
        if (-not (Test-TestSigningOffNeeded)) {
            return 'Test mode is off: Secure Boot is on, so Windows ignores test signing. Nothing changed.'
        }
        Assert-BootConfigChangeAllowed
    }
    Set-TestSigning -Value 'off' -WhatIf:$script:DryRun
    if ($script:DryRun) {
        return 'Dry run: test mode would be turned off (bcdedit /set testsigning off).'
    }
    $message = 'Test mode is turned off. Restart Windows, then turn Secure Boot back on in the firmware settings.'
    if ($script:BitLockerNote) { $message += ' ' + $script:BitLockerNote }
    return $message
}

function Invoke-SuspendBitLockerOnly {
    Write-Step "Suspending BitLocker on $SystemDrive"
    $status = Get-OsVolumeBitLocker
    Write-Host ('BitLocker ({0}): {1} (source: {2}; {3})' -f $SystemDrive, $status.State, $status.Source, $status.Detail)
    if ($status.State -eq 'Off' -and $status.Encrypted -ne $true) {
        $script:ResultMessage = "BitLocker does not protect $SystemDrive. Nothing to suspend."
        if ($null -eq $status.Encrypted) {
            $script:ResultMessage = "BitLocker protection is off on $SystemDrive. Nothing to suspend."
        }
        return
    }
    try {
        $outcome = Suspend-OsVolumeBitLocker -WhatIf:$script:DryRun
    }
    catch {
        Exit-Install -Code $ExitBitLockerSuspendFailed -Message ('Could not suspend BitLocker on {0}. {1}' -f $SystemDrive, $_.Exception.Message)
    }
    if ($outcome -eq 'WhatIf') {
        $script:ResultMessage = "Dry run: BitLocker on $SystemDrive would be suspended for the next $BitLockerRebootCount restarts. Nothing changed."
        return
    }
    if ($outcome -eq 'NoTool') {
        Exit-Install -Code $ExitBitLockerSuspendFailed -Message ("Could not suspend BitLocker on $SystemDrive because neither Suspend-BitLocker " +
            'nor manage-bde is available. If BitLocker protects this PC, suspend it in Control Panel > BitLocker Drive Encryption.')
    }
    $after = Get-OsVolumeBitLocker
    if ($after.State -eq 'On') {
        Exit-Install -Code $ExitBitLockerSuspendFailed -Message "BitLocker on $SystemDrive still reports protection on after suspending it."
    }
    $script:ResultMessage = ("BitLocker on $SystemDrive is suspended for the next $BitLockerRebootCount restarts. You can now " +
        'change Secure Boot in the firmware settings; BitLocker resumes by itself afterwards.')
}

function Invoke-Uninstall {
    $disableAfter = [bool]$DisableTestSigning
    $bootConfigChange = $false
    if ($disableAfter) {
        # Check BitLocker before anything is removed, so a refusal leaves the machine untouched.
        $bootConfigChange = Test-TestSigningOffNeeded
        if ($bootConfigChange) { Assert-BootConfigChangeAllowed }
    }

    Write-Step 'Removing the WinPods driver'
    try {
        $packages = @(Get-WinPodsDriverPackage)
    }
    catch {
        Exit-Install -Code $ExitUninstallFailed -Message ('Could not list the driver store: ' + $_.Exception.Message)
    }
    $folder = Resolve-PackageDir -Path $PackageDir
    # Read the signers before the packages (and their catalogs) are gone.
    $known = @(Get-KnownWinPodsThumbprint -DriverPackage $packages -Folder $folder)
    $failed = New-Object -TypeName 'System.Collections.Generic.List[string]'
    $restart = $false
    if ($packages.Count -eq 0) { Write-Host "No $InfName package in the driver store." }
    foreach ($package in $packages) {
        $code = Uninstall-DriverPackage -PublishedName $package.Driver -OriginalFileName $package.OriginalFileName -WhatIf:$script:DryRun
        if ($null -eq $code) { continue }
        if ($code -eq 3010) { $restart = $true }
        elseif ($code -ne 0) { $failed.Add(('{0} (pnputil exit code {1})' -f $package.Driver, $code)) }
    }

    Write-Step 'Removing WinPods test certificates'
    $found = @(Find-WinPodsCertificate -KnownThumbprint $known)
    $certificates = @($found | Where-Object { $_.Action -eq 'Remove' })
    if ($certificates.Count -eq 0) { Write-Host 'No WinPods test certificates found.' }
    Write-CertificateTable -Certificate $found
    $certificateCount = @($certificates | ForEach-Object { $_.Thumbprint } | Sort-Object -Unique).Count
    $certificateError = $null
    try { [void](Remove-TrustedCertificate -Certificate $certificates -WhatIf:$script:DryRun) }
    catch { $certificateError = $_.Exception.Message }

    if ($failed.Count -gt 0) {
        $message = 'Could not remove ' + ($failed -join ', ') + '. Details are in the log and in %windir%\INF\setupapi.dev.log.'
        if ($certificateError) { $message += ' Removing the certificates failed too: ' + $certificateError }
        Exit-Install -Code $ExitUninstallFailed -Message $message
    }
    if ($certificateError) {
        Exit-Install -Code $ExitCertificateStoreFailed -Message ('The driver was removed, but removing the WinPods test certificates failed: ' + $certificateError)
    }

    if ($script:DryRun) {
        $message = 'Dry run: {0} driver package(s) and {1} WinPods test certificate(s) would be removed.' -f $packages.Count, $certificateCount
    }
    else {
        $message = 'Removed {0} driver package(s) and {1} WinPods test certificate(s).' -f $packages.Count, $certificateCount
        if ($restart) { $message += ' Restart Windows to finish removing the driver.' }
    }
    $message += Get-LegacyCertificateNote -Certificate $found

    if ($disableAfter) {
        if ($bootConfigChange) {
            $disableMessage = Invoke-DisableTestSigning -BootConfigChecked
            if ($script:DryRun) { $message += ' Test mode would be turned off as well (bcdedit /set testsigning off).' }
            else { $message += ' ' + $disableMessage }
        }
        else {
            $message += ' Test mode is off: Secure Boot is on, so Windows ignores test signing.'
        }
    }
    elseif (Test-TestModeActive) {
        $message += ' Test mode is still on; turn it off with install.ps1 -DisableTestSigning.'
    }
    $script:ResultMessage = $message
}

function Invoke-Install {
    Write-Step 'Checking the driver package'
    $folder = Resolve-PackageDir -Path $PackageDir -Required
    Write-Host "Package folder: $folder"
    foreach ($file in $InfName, $SysName, $CatName) {
        if (-not (Test-Path -LiteralPath (Join-Path $folder $file) -PathType Leaf)) {
            Exit-Install -Code $ExitPackageIncomplete -Message ("$file is missing in $folder. Choose the extracted WinPodsAap folder; " +
                "it contains $InfName, $SysName, $CatName and $CerName.")
        }
    }
    $cerPath = Join-Path $folder $CerName
    if (-not (Test-Path -LiteralPath $cerPath -PathType Leaf)) {
        Exit-Install -Code $ExitCertificateInvalid -Message ("$CerName is missing in $folder, so the driver's test signature " +
            'cannot be trusted. Download the driver package again.')
    }
    try {
        $certificate = Get-CertificateFromFile -Path $cerPath
    }
    catch {
        Exit-Install -Code $ExitCertificateInvalid -Message ('{0} is not a valid certificate: {1}' -f $cerPath, $_.Exception.Message)
    }
    # Only ever trust the certificate that actually signed this package.
    $catalogSigner = Get-SignerThumbprint -Path (Join-Path $folder $CatName)
    if (-not $catalogSigner) {
        Exit-Install -Code $ExitCertificateInvalid -Message ("Could not read who signed $CatName, so $CerName is not trusted. " +
            'Download the driver package again.')
    }
    if ($catalogSigner -ne $certificate.Thumbprint) {
        Exit-Install -Code $ExitCertificateInvalid -Message ("$CerName ($($certificate.Thumbprint)) did not sign $CatName " +
            "(signer $catalogSigner): the folder mixes files of different builds. Download the driver package again.")
    }
    Write-Host ('Certificate check: {0} ({1}, {2}) signed {3}.' -f $CerName, $certificate.Subject, $certificate.Thumbprint, $CatName)

    Write-Step 'Checking test mode'
    if (-not (Test-TestModeActive)) {
        Exit-Install -Code $ExitTestModeOff -Message ('Windows is not in test mode, so it would not load the test-signed driver. ' +
            'Turn test mode on (install.ps1 -EnableTestSigning), restart Windows, then install again.')
    }
    Write-Host 'Test mode is active.'

    Write-Step 'Replacing older WinPods test certificates'
    $packages = @()
    try { $packages = @(Get-WinPodsDriverPackage) }
    catch { Write-Warning ('Could not list the driver store ({0}); certificates of installed packages are not recognized.' -f $_.Exception.Message) }
    $known = @(Get-KnownWinPodsThumbprint -DriverPackage $packages -Folder $folder)
    $found = @(Find-WinPodsCertificate -KnownThumbprint $known | Where-Object { $_.Thumbprint -ne $certificate.Thumbprint })
    $stale = @($found | Where-Object { $_.Action -eq 'Remove' })
    if ($stale.Count -eq 0) { Write-Host 'No older WinPods test certificates found.' }
    Write-CertificateTable -Certificate $found
    $script:ResultSuffix = Get-LegacyCertificateNote -Certificate $found
    try {
        [void](Remove-TrustedCertificate -Certificate $stale -WhatIf:$script:DryRun)
        Add-TrustedCertificate -Path $cerPath -WhatIf:$script:DryRun
    }
    catch {
        Exit-Install -Code $ExitCertificateStoreFailed -Message ('Could not update the trusted certificates: ' + $_.Exception.Message)
    }

    Write-Step 'Installing the driver'
    $code = Install-DriverPackage -InfPath (Join-Path $folder $InfName) -WhatIf:$script:DryRun
    $devices = @(Get-AapDevice)
    $drivers = @(Get-AapDeviceDriver -Device $devices)
    if ($drivers.Count -gt 0) {
        $drivers | Format-Table -AutoSize Status, DriverInf, Provider, InstanceId | Out-String -Width 220 | Write-Host
    }
    else {
        Write-Host ('No AirPods AAP device (BTHENUM\{' + $AapServiceUuid + '}) yet.')
    }

    if ($null -eq $code) {
        $script:ResultMessage = 'Dry run: the driver would be installed (pnputil /add-driver /install). Nothing changed.'
        return
    }
    $connectHint = 'Pair the AirPods in Windows Settings and connect them once; the driver starts when Windows creates their AAP device.'
    if ($code -eq 0) {
        $script:ResultMessage = 'The WinPods driver is installed.'
        if ($devices.Count -eq 0) { $script:ResultMessage += ' ' + $connectHint }
        return
    }
    if ($code -eq 3010 -or $code -eq 1641) {
        $script:ResultMessage = 'The WinPods driver is installed. Restart Windows to finish.'
        return
    }
    if ($code -eq 259) {
        # Staged, but no device took it: no matching device yet, or the device keeps a "better" driver.
        if ($devices.Count -eq 0) {
            $script:ResultMessage = 'The WinPods driver is installed and waits for the AirPods. ' + $connectHint
            return
        }
        $ours = @()
        try { $ours = @(Get-WinPodsDriverPackage | ForEach-Object { $_.Driver }) }
        catch { Write-Host ('Could not list the driver store: ' + $_.Exception.Message) }
        $foreign = @($drivers | Where-Object { -not $_.DriverInf -or ($ours -notcontains $_.DriverInf) })
        if ($foreign.Count -eq 0) {
            $script:ResultMessage = 'The WinPods driver is installed; the AirPods already use it.'
            return
        }
        $users = ($foreign | ForEach-Object {
                if ($_.DriverInf) { '{0} ({1})' -f $_.Provider, $_.DriverInf } else { 'no driver' }
            }) -join ', '
        Exit-Install -Code $ExitInstallFailed -Message ('The driver package was added, but Windows kept the current driver of the ' +
            "AirPods AAP device: $users. Remove that driver (for example another AirPods tool), then install again.")
    }
    Exit-Install -Code $ExitInstallFailed -Message ("pnputil could not install the driver (exit code $code). Details are in the " +
        'log and in %windir%\INF\setupapi.dev.log.')
}

function Invoke-Main {
    param([string]$BoundParameters)
    Write-Host ('WinPods install.ps1, {0}' -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'))
    Write-Host ('Parameters: {0}' -f $BoundParameters)
    Write-Host ('Windows {0}, PowerShell {1}' -f [Environment]::OSVersion.Version, $PSVersionTable.PSVersion)
    Write-Host ('Test mode active: {0}, Secure Boot on: {1}' -f (Test-TestModeActive), (Test-SecureBootOn))
    if ($script:DryRun) { Write-Host 'Dry run (-WhatIf): nothing will be changed.' }

    if ([Environment]::Is64BitOperatingSystem -and -not [Environment]::Is64BitProcess) {
        Exit-Install -Code $ExitUnsupportedHost -Message ('This is 32-bit PowerShell on 64-bit Windows. Run the 64-bit Windows ' +
            'PowerShell (%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe).')
    }
    if ($EnableTestSigning -and $DisableTestSigning) {
        Exit-Install -Code $ExitUsage -Message '-EnableTestSigning and -DisableTestSigning cannot be combined.'
    }
    if ($EnableTestSigning -and $Uninstall) {
        Exit-Install -Code $ExitUsage -Message '-EnableTestSigning cannot be combined with -Uninstall.'
    }
    if ($IUnderstandBitLockerRisk -and -not ($EnableTestSigning -or $DisableTestSigning)) {
        Exit-Install -Code $ExitUsage -Message '-IUnderstandBitLockerRisk only applies to -EnableTestSigning and -DisableTestSigning.'
    }
    if ($RemoveLegacyWinPodsCerts -and ($EnableTestSigning -or ($DisableTestSigning -and -not $Uninstall) -or ($SuspendBitLocker -and -not $Uninstall))) {
        Exit-Install -Code $ExitUsage -Message '-RemoveLegacyWinPodsCerts only applies to install and -Uninstall.'
    }
    if ($SuspendBitLocker -and $Uninstall -and -not $DisableTestSigning) {
        Exit-Install -Code $ExitUsage -Message ('-SuspendBitLocker cannot be combined with -Uninstall alone (removing the driver does ' +
            'not change the boot configuration). Add -DisableTestSigning, or run -SuspendBitLocker on its own.')
    }

    if ($EnableTestSigning) { Invoke-EnableTestSigning }
    elseif ($Uninstall) { Invoke-Uninstall }
    elseif ($DisableTestSigning) { $script:ResultMessage = Invoke-DisableTestSigning }
    elseif ($SuspendBitLocker) { Invoke-SuspendBitLockerOnly }
    else { Invoke-Install }
}


# ---------------------------------------------------------------------------------------------------- main

$script:BitLockerNote = $null
$script:ResultSuffix = ''
# -WhatIf would otherwise leak into the modules the script calls (Get-BitLockerVolume then fails, module imports
# print "What if: Set Alias"), so a dry run would read the machine differently than a real run. Keep the flag
# here and pass it explicitly (-WhatIf:$script:DryRun) to the functions that change something.
$script:DryRun = [bool]$WhatIfPreference
$WhatIfPreference = $false
$boundParameters = ($PSBoundParameters.GetEnumerator() | ForEach-Object { '-{0}:{1}' -f $_.Key, $_.Value }) -join ' '
$exitCode = $ExitUnexpected
$logFile = Open-InstallLog -Path $LogPath
try {
    $null = Invoke-Main -BoundParameters $boundParameters
    $script:ResultMessage += $script:ResultSuffix
    $exitCode = $ExitSuccess
}
catch {
    $record = $_
    if ($record.Exception.Data.Contains('WinPodsExitCode')) {
        $exitCode = [int]$record.Exception.Data['WinPodsExitCode']
        $script:ResultMessage = $record.Exception.Message
    }
    else {
        $exitCode = $ExitUnexpected
        $script:ResultMessage = 'Unexpected error: ' + $record.Exception.Message
        Write-Host $record.InvocationInfo.PositionMessage
        Write-Host $record.ScriptStackTrace
    }
    Write-Host ''
    Write-Host ('ERROR: ' + $script:ResultMessage) -ForegroundColor Red
}

$resultLine = ([string]$script:ResultMessage -replace '\s*[\r\n]+\s*', ' ').Trim()
if (-not $resultLine) { $resultLine = 'Done.' }
Write-Host ''
if ($logFile) { Write-Host ('Log: ' + $logFile) }
Write-Output ('WINPODS_RESULT={0};{1}' -f $exitCode, $resultLine)
if ($logFile) { Close-InstallLog }
if ($PauseOnError -and $exitCode -ne $ExitSuccess) {
    # Nothing is printed after the result line except this prompt (and only in an interactive window).
    Wait-ForEnter -Prompt ('install.ps1 failed (exit code {0}). Press Enter to close this window' -f $exitCode)
}
exit $exitCode
