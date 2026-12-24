#Requires -RunAsAdministrator
[CmdletBinding()]
param(
    [string]$InstallDir = "C:\Program Files\SunSyncRGB",
    [string]$DataDir = "C:\ProgramData\SunSyncRGB",
    [string]$ProfilesDir = "",
    [switch]$SkipPublish
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$ServiceName = "SunSyncRGBService"
$RunRegistryPath = "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run"
$RunRegistryValueName = "SunSyncRGB"

$RepoRoot = $PSScriptRoot
$SetupHelper = Join-Path $RepoRoot "scripts\service-setup.ps1"
$PrebuiltServiceDir = Join-Path $RepoRoot "publish\Service"
$PrebuiltTrayDir = Join-Path $RepoRoot "publish\Tray"
$ServiceProj = Join-Path $RepoRoot "SunSyncRGB.Service\SunSyncRGB.Service.csproj"
$TrayProj = Join-Path $RepoRoot "SunSyncRGB.Tray\SunSyncRGB.Tray.csproj"

if (-not (Test-Path -LiteralPath $SetupHelper -PathType Leaf)) {
    throw "Required helper script not found at '$SetupHelper'."
}

$dotnetCmd = Get-Command dotnet -ErrorAction SilentlyContinue
$usePrebuilt = $SkipPublish.IsPresent

if (-not $usePrebuilt) {
    if ((Test-Path $ServiceProj) -and (Test-Path $TrayProj) -and ($null -ne $dotnetCmd)) {
        Write-Host "[1/5] Publishing Service and Tray (Release, win-x64, self-contained trimmed single-file)..." -ForegroundColor Cyan
        & dotnet publish $ServiceProj -c Release -r win-x64 --self-contained true `
            -p:PublishSingleFile=true -p:PublishTrimmed=true -p:TrimMode=partial -p:IncludeNativeLibrariesForSelfExtract=true `
            -o $PrebuiltServiceDir
        if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for SunSyncRGB.Service." }

        & dotnet publish $TrayProj -c Release -r win-x64 --self-contained true `
            -p:PublishSingleFile=true -p:PublishTrimmed=true -p:TrimMode=partial -p:IncludeNativeLibrariesForSelfExtract=true `
            -o $PrebuiltTrayDir
        if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for SunSyncRGB.Tray." }
    }
    elseif ((Test-Path (Join-Path $PrebuiltServiceDir "SunSyncRGB.Service.exe")) -and
            (Test-Path (Join-Path $PrebuiltTrayDir "SunSyncRGB.Tray.exe"))) {
        Write-Host "[1/5] Found prebuilt binaries in .\publish\ (skipping dotnet publish)..." -ForegroundColor Cyan
    }
    else {
        throw "Neither .NET SDK nor prebuilt binaries in '$PrebuiltServiceDir' and '$PrebuiltTrayDir' were found."
    }
}
else {
    Write-Host "[1/5] Using existing binaries from .\publish\ (-SkipPublish)..." -ForegroundColor Cyan
}

Write-Host "[2/5] Stopping existing Tray and service instances (if running)..." -ForegroundColor Cyan
Get-Process -Name "SunSyncRGB.Tray" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
$existingSvc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($null -ne $existingSvc -and $existingSvc.Status -ne [ServiceProcess.ServiceControllerStatus]::Stopped) {
    Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
    $existingSvc.WaitForStatus([ServiceProcess.ServiceControllerStatus]::Stopped, [TimeSpan]::FromSeconds(15))
}
Start-Sleep -Milliseconds 400

Write-Host "[3/5] Installing binaries into '$InstallDir'..." -ForegroundColor Cyan
$TargetServiceDir = Join-Path $InstallDir "Service"
$TargetTrayDir = Join-Path $InstallDir "Tray"
$TargetScriptsDir = Join-Path $InstallDir "scripts"
$TargetTrayExe = [System.IO.Path]::GetFullPath((Join-Path $TargetTrayDir "SunSyncRGB.Tray.exe"))

foreach ($dir in @($TargetServiceDir, $TargetTrayDir, $TargetScriptsDir)) {
    if (Test-Path -LiteralPath $dir) {
        Get-ChildItem -LiteralPath $dir -Force | Remove-Item -Recurse -Force
    }
    New-Item -ItemType Directory -Path $dir -Force | Out-Null
}

Copy-Item -Path (Join-Path $PrebuiltServiceDir "*") -Destination $TargetServiceDir -Recurse -Force
Copy-Item -Path (Join-Path $PrebuiltTrayDir "*") -Destination $TargetTrayDir -Recurse -Force
Copy-Item -LiteralPath $SetupHelper -Destination (Join-Path $TargetScriptsDir "service-setup.ps1") -Force

Write-Host "[4/5] Configuring service '$ServiceName' and least-privilege ACLs..." -ForegroundColor Cyan
$setupArgs = @{
    Action     = "Install"
    InstallDir = $InstallDir
    DataDir    = $DataDir
}
if (-not [string]::IsNullOrWhiteSpace($ProfilesDir)) {
    $setupArgs.ProfilesDir = $ProfilesDir
}
& (Join-Path $TargetScriptsDir "service-setup.ps1") @setupArgs

Write-Host "[5/5] Registering tray autostart, Start Menu shortcut, and launching SunSyncRGB.Tray.exe..." -ForegroundColor Cyan
$quotedTrayBin = "`"$TargetTrayExe`""
Set-ItemProperty -Path $RunRegistryPath -Name $RunRegistryValueName -Value "$quotedTrayBin --autostart" -Type String

$commonProgramsDir = [Environment]::GetFolderPath("CommonPrograms")
if (-not [string]::IsNullOrWhiteSpace($commonProgramsDir) -and (Test-Path -LiteralPath $commonProgramsDir)) {
    $startMenuShortcut = Join-Path $commonProgramsDir "SunSyncRGB.lnk"
    $wshShell = New-Object -ComObject WScript.Shell
    $shortcut = $wshShell.CreateShortcut($startMenuShortcut)
    $shortcut.TargetPath = $TargetTrayExe
    $shortcut.WorkingDirectory = $TargetTrayDir
    $shortcut.Description = "Launch SunSyncRGB system tray icon"
    $shortcut.IconLocation = "$TargetTrayExe,0"
    $shortcut.Save()
}

$explorerProc = Get-Process -Name "explorer" -ErrorAction SilentlyContinue
if ($null -ne $explorerProc) {
    Start-Process -FilePath "explorer.exe" -ArgumentList $quotedTrayBin
}
else {
    Start-Process -FilePath $TargetTrayExe
}

Write-Host ""
Write-Host "SunSyncRGB installed successfully!" -ForegroundColor Green
Write-Host "  Service:  $ServiceName (Running, Automatic, NT SERVICE\$ServiceName)"
Write-Host "  Binaries: $InstallDir"
Write-Host "  Config:   $(Join-Path $DataDir 'config.json')"
Write-Host "  Log file: $(Join-Path $DataDir 'service.log')"
