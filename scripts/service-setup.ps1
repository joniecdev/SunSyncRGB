#Requires -RunAsAdministrator
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidateSet("Install", "Uninstall")]
    [string]$Action,

    [string]$InstallDir = "C:\Program Files\SunSyncRGB",
    [string]$DataDir = "C:\ProgramData\SunSyncRGB",
    [string]$ProfilesDir = "",
    [string]$Latitude = "52.23",
    [string]$Longitude = "21.01",
    [string]$AutoRevertTime = "05:00",
    [string]$NightEarliestStartTime = "22:00",
    [string]$SunsetOffsetMinutes = "120",
    [switch]$NoStart,
    [switch]$RemoveData
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$ServiceName = "SunSyncRGBService"
$ServiceAccountName = "NT SERVICE\$ServiceName"
$ServiceDisplayName = "SunSyncRGB Scheduler"
$ServiceDescription = "Automatically switches OpenRGB lighting profiles based on NOAA solar position and a configurable night schedule."

function Assert-Administrator {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($identity)
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw "This script requires an elevated PowerShell session (Run as Administrator)."
    }
}

function Get-DefaultProfilesDir {
    $serviceDefault = "C:\Program Files\OpenRGB\service_config\profiles"
    if (Test-Path -LiteralPath $serviceDefault -PathType Container) {
        return $serviceDefault
    }

    if (-not [string]::IsNullOrWhiteSpace($env:APPDATA)) {
        $userProfiles = Join-Path $env:APPDATA "OpenRGB"
        if (Test-Path -LiteralPath $userProfiles -PathType Container) {
            return $userProfiles
        }
    }

    return $serviceDefault
}

function Resolve-EffectiveProfilesDir {
    param(
        [Parameter(Mandatory = $true)][string]$ConfigFilePath,
        [string]$RequestedDir = ""
    )

    if (-not [string]::IsNullOrWhiteSpace($RequestedDir)) {
        if ($RequestedDir -match '^[A-Za-z]:[\\/]' -and -not $RequestedDir.StartsWith('\\')) {
            return [System.IO.Path]::GetFullPath($RequestedDir)
        }
        throw "ProfilesDir must be a fully-qualified local path (got '$RequestedDir')."
    }

    if (Test-Path -LiteralPath $ConfigFilePath -PathType Leaf) {
        try {
            $raw = Get-Content -LiteralPath $ConfigFilePath -Raw -Encoding UTF8
            $cfg = $raw | ConvertFrom-Json
            if ($null -ne $cfg -and $null -ne $cfg.OpenRgb -and -not [string]::IsNullOrWhiteSpace($cfg.OpenRgb.ProfilesDirectory)) {
                $candidate = [string]$cfg.OpenRgb.ProfilesDirectory
                if ($candidate -match '^[A-Za-z]:[\\/]' -and -not $candidate.StartsWith('\\')) {
                    return [System.IO.Path]::GetFullPath($candidate)
                }
            }
        }
        catch {
            Write-Warning "Failed to read ProfilesDirectory from '$ConfigFilePath'; falling back to auto-detection."
        }
    }

    return Get-DefaultProfilesDir
}

function Grant-MinimalAcls {
    param(
        [Parameter(Mandatory = $true)][string]$TargetDataDir,
        [Parameter(Mandatory = $true)][string]$TargetProfilesDir
    )

    $inheritance = [System.Security.AccessControl.InheritanceFlags]::ContainerInherit -bor [System.Security.AccessControl.InheritanceFlags]::ObjectInherit
    $propagation = [System.Security.AccessControl.PropagationFlags]::None

    $serviceAccount = New-Object System.Security.Principal.NTAccount($ServiceAccountName)
    $serviceSid = $serviceAccount.Translate([System.Security.Principal.SecurityIdentifier])
    $usersSid = New-Object System.Security.Principal.SecurityIdentifier([System.Security.Principal.WellKnownSidType]::BuiltinUsersSid, $null)

    # Modify on C:\ProgramData\SunSyncRGB\ for the virtual service account and BUILTIN\Users (UAC-free config editing)
    $serviceDataRule = New-Object System.Security.AccessControl.FileSystemAccessRule(
        $serviceSid,
        [System.Security.AccessControl.FileSystemRights]::Modify,
        $inheritance,
        $propagation,
        [System.Security.AccessControl.AccessControlType]::Allow
    )
    $usersDataRule = New-Object System.Security.AccessControl.FileSystemAccessRule(
        $usersSid,
        [System.Security.AccessControl.FileSystemRights]::Modify,
        $inheritance,
        $propagation,
        [System.Security.AccessControl.AccessControlType]::Allow
    )

    $dataAcl = Get-Acl -LiteralPath $TargetDataDir
    $dataAcl.SetAccessRule($serviceDataRule)
    $dataAcl.SetAccessRule($usersDataRule)
    Set-Acl -LiteralPath $TargetDataDir -AclObject $dataAcl
    Write-Host "Granted '$ServiceAccountName' Modify access on '$TargetDataDir'." -ForegroundColor Green

    # Read-only on OpenRGB profiles directory for the virtual service account
    if (Test-Path -LiteralPath $TargetProfilesDir -PathType Container) {
        $serviceProfilesRule = New-Object System.Security.AccessControl.FileSystemAccessRule(
            $serviceSid,
            [System.Security.AccessControl.FileSystemRights]::Read,
            $inheritance,
            $propagation,
            [System.Security.AccessControl.AccessControlType]::Allow
        )
        $profilesAcl = Get-Acl -LiteralPath $TargetProfilesDir
        $profilesAcl.SetAccessRule($serviceProfilesRule)
        Set-Acl -LiteralPath $TargetProfilesDir -AclObject $profilesAcl
        Write-Host "Granted '$ServiceAccountName' Read-only access on '$TargetProfilesDir'." -ForegroundColor Green
    }
    else {
        Write-Warning "Profiles directory '$TargetProfilesDir' does not exist yet. After creating it, grant Read access with: icacls `"$TargetProfilesDir`" /grant `"${ServiceAccountName}:(OI)(CI)(R)`""
    }
}

Assert-Administrator

if ($Action -eq "Install") {
    $TargetServiceExe = [System.IO.Path]::GetFullPath((Join-Path $InstallDir "Service\SunSyncRGB.Service.exe"))
    if (-not (Test-Path -LiteralPath $TargetServiceExe -PathType Leaf)) {
        throw "Service executable not found at '$TargetServiceExe'."
    }

    $quotedServiceBin = "`"$TargetServiceExe`""

    # Register or reconfigure service with quoted binPath (prevents Unquoted Service Path) and Automatic start (non-delayed)
    if ($null -eq (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue)) {
        New-Service -Name $ServiceName `
                    -BinaryPathName $quotedServiceBin `
                    -DisplayName $ServiceDisplayName `
                    -Description $ServiceDescription `
                    -StartupType Automatic | Out-Null
    }
    else {
        $existingSvc = Get-Service -Name $ServiceName
        if ($existingSvc.Status -ne [ServiceProcess.ServiceControllerStatus]::Stopped) {
            Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
            $existingSvc.WaitForStatus([ServiceProcess.ServiceControllerStatus]::Stopped, [TimeSpan]::FromSeconds(15))
        }

        $svcCim = Get-CimInstance -ClassName Win32_Service -Filter "Name='$ServiceName'"
        $changeRes = Invoke-CimMethod -InputObject $svcCim -MethodName Change -Arguments @{
            PathName    = $quotedServiceBin
            DisplayName = $ServiceDisplayName
            StartMode   = "Automatic"
        }
        if ($changeRes.ReturnValue -ne 0) {
            throw "Failed to update service configuration via CIM (return code: $($changeRes.ReturnValue))."
        }
    }

    # Enable unrestricted Service SID, switch to virtual account NT SERVICE\SunSyncRGBService, clear DelayedAutostart
    & sc.exe sidtype $ServiceName unrestricted | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "sc.exe sidtype unrestricted failed for '$ServiceName'." }

    & sc.exe config $ServiceName start= auto obj= $ServiceAccountName DisplayName= $ServiceDisplayName | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "sc.exe config failed for '$ServiceName'." }

    & sc.exe description $ServiceName $ServiceDescription | Out-Null
    & sc.exe failure $ServiceName reset= 86400 actions= restart/5000/restart/10000/restart/30000 | Out-Null

    # Enforce quoted ImagePath in SCM registry
    $serviceRegPath = "HKLM:\SYSTEM\CurrentControlSet\Services\$ServiceName"
    $currentImagePath = [string](Get-ItemProperty -LiteralPath $serviceRegPath -Name "ImagePath").ImagePath
    if (-not ($currentImagePath.StartsWith('"') -and $currentImagePath.EndsWith('"'))) {
        Set-ItemProperty -LiteralPath $serviceRegPath -Name "ImagePath" -Value $quotedServiceBin -Type ExpandString
    }

    # Ensure data directory and default config.json exist
    New-Item -ItemType Directory -Path $DataDir -Force | Out-Null
    $ConfigPath = Join-Path $DataDir "config.json"
    $EffectiveProfilesDir = Resolve-EffectiveProfilesDir -ConfigFilePath $ConfigPath -RequestedDir $ProfilesDir

    if (-not (Test-Path -LiteralPath $ConfigPath -PathType Leaf)) {
        $invariant = [System.Globalization.CultureInfo]::InvariantCulture
        $parsedLat = 52.23
        $parsedLon = 21.01
        $parsedOffset = 120
        [void][double]::TryParse($Latitude, [System.Globalization.NumberStyles]::Float, $invariant, [ref]$parsedLat)
        [void][double]::TryParse($Longitude, [System.Globalization.NumberStyles]::Float, $invariant, [ref]$parsedLon)
        [void][int]::TryParse($SunsetOffsetMinutes, [System.Globalization.NumberStyles]::Integer, $invariant, [ref]$parsedOffset)

        $effectiveAutoRevert = if ([string]::IsNullOrWhiteSpace($AutoRevertTime)) { "05:00" } else { $AutoRevertTime.Trim() }
        $effectiveNightStart = if ([string]::IsNullOrWhiteSpace($NightEarliestStartTime)) { "22:00" } else { $NightEarliestStartTime.Trim() }

        $configObj = [ordered]@{
            OpenRgb = [ordered]@{
                Host                         = "127.0.0.1"
                Port                         = 6742
                ClientName                   = "SunSyncRGB"
                ProfilesDirectory            = $EffectiveProfilesDir
                ResumeReapplyDelaySeconds    = 3
                ExpectedControllerCount      = 2
                ControllerWaitTimeoutSeconds = 30
            }
            Location = [ordered]@{
                Latitude  = $parsedLat
                Longitude = $parsedLon
            }
            Schedule = [ordered]@{
                CheckIntervalSeconds = 30
                AutoRevertTime       = $effectiveAutoRevert
                Night = [ordered]@{
                    EarliestStartTime   = $effectiveNightStart
                    SunsetOffsetMinutes = $parsedOffset
                }
                LightWindow = [ordered]@{
                    MinElevationDeg = 12.0
                    MaxElevationDeg = 90.0
                    MinAzimuthDeg   = 0.0
                    MaxAzimuthDeg   = 360.0
                }
            }
        }

        $json = $configObj | ConvertTo-Json -Depth 5
        $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
        [System.IO.File]::WriteAllText($ConfigPath, $json + [Environment]::NewLine, $utf8NoBom)
        Write-Host "Created default config at '$ConfigPath'." -ForegroundColor Green
    }
    else {
        Write-Host "Preserved existing config at '$ConfigPath'." -ForegroundColor Yellow
    }

    Grant-MinimalAcls -TargetDataDir $DataDir -TargetProfilesDir $EffectiveProfilesDir

    if (-not $NoStart.IsPresent) {
        Start-Service -Name $ServiceName
        Write-Host "Started service '$ServiceName' ($ServiceAccountName, Automatic)." -ForegroundColor Green
    }
    else {
        Write-Host "Configured service '$ServiceName' ($ServiceAccountName, Automatic; start deferred via -NoStart)." -ForegroundColor Green
    }
}
elseif ($Action -eq "Uninstall") {
    # Stop tray processes
    Get-Process -Name "SunSyncRGB.Tray" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue

    # Best-effort removal of virtual account ACL rule from OpenRGB profiles directory before deleting service
    try {
        $configFile = Join-Path $DataDir "config.json"
        $targetProfiles = Resolve-EffectiveProfilesDir -ConfigFilePath $configFile -RequestedDir $ProfilesDir
        if (Test-Path -LiteralPath $targetProfiles -PathType Container) {
            $svcSid = (New-Object System.Security.Principal.NTAccount($ServiceAccountName)).Translate([System.Security.Principal.SecurityIdentifier])
            $acl = Get-Acl -LiteralPath $targetProfiles
            $acl.PurgeAccessRules($svcSid)
            Set-Acl -LiteralPath $targetProfiles -AclObject $acl
        }
    }
    catch {
        # Best-effort cleanup; ignore if SID or directory is unavailable.
    }

    $svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
    if ($null -ne $svc) {
        if ($svc.Status -ne [ServiceProcess.ServiceControllerStatus]::Stopped) {
            Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
            try {
                $svc.WaitForStatus([ServiceProcess.ServiceControllerStatus]::Stopped, [TimeSpan]::FromSeconds(15))
            }
            catch {
                Write-Warning "Timed out waiting for '$ServiceName' to stop; proceeding with removal."
            }
        }

        & sc.exe delete $ServiceName | Out-Null
        Write-Host "Removed service '$ServiceName'." -ForegroundColor Green
    }

    if ($RemoveData.IsPresent -and (Test-Path -LiteralPath $DataDir)) {
        Remove-Item -LiteralPath $DataDir -Recurse -Force
        Write-Host "Removed data directory '$DataDir'." -ForegroundColor Yellow
    }
}
