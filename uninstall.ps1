#Requires -RunAsAdministrator
[CmdletBinding()]
param(
    [string]$InstallDir = "C:\Program Files\SunSyncRGB",
    [string]$DataDir = "C:\ProgramData\SunSyncRGB",
    [switch]$RemoveData
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$RunRegistryPath = "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run"
$RunRegistryValueName = "SunSyncRGB"

$InstalledHelper = Join-Path $InstallDir "scripts\service-setup.ps1"
$RepoHelper = Join-Path $PSScriptRoot "scripts\service-setup.ps1"
$SetupHelper = if (Test-Path -LiteralPath $InstalledHelper -PathType Leaf) { $InstalledHelper } else { $RepoHelper }

Write-Host "[1/3] Removing service and stopping tray processes..." -ForegroundColor Cyan
if (Test-Path -LiteralPath $SetupHelper -PathType Leaf) {
    $argsMap = @{
        Action     = "Uninstall"
        InstallDir = $InstallDir
        DataDir    = $DataDir
    }
    if ($RemoveData.IsPresent) {
        $argsMap.RemoveData = $true
    }
    & $SetupHelper @argsMap
}
else {
    Get-Process -Name "SunSyncRGB.Tray" -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Stop-Service -Name "SunSyncRGBService" -Force -ErrorAction SilentlyContinue
    & sc.exe delete "SunSyncRGBService" | Out-Null
    if ($RemoveData.IsPresent -and (Test-Path -LiteralPath $DataDir)) {
        Remove-Item -LiteralPath $DataDir -Recurse -Force
    }
}

Write-Host "[2/3] Removing tray autostart entry and shortcuts..." -ForegroundColor Cyan
if (Test-Path -LiteralPath $RunRegistryPath) {
    $prop = Get-ItemProperty -LiteralPath $RunRegistryPath -Name $RunRegistryValueName -ErrorAction SilentlyContinue
    if ($null -ne $prop) {
        Remove-ItemProperty -LiteralPath $RunRegistryPath -Name $RunRegistryValueName -Force
    }
}

foreach ($folder in @([Environment]::GetFolderPath("CommonPrograms"), [Environment]::GetFolderPath("CommonDesktopDirectory"))) {
    if (-not [string]::IsNullOrWhiteSpace($folder)) {
        $lnkPath = Join-Path $folder "SunSyncRGB.lnk"
        if (Test-Path -LiteralPath $lnkPath -PathType Leaf) {
            Remove-Item -LiteralPath $lnkPath -Force -ErrorAction SilentlyContinue
        }
    }
}

Start-Sleep -Milliseconds 400

Write-Host "[3/3] Removing program files from '$InstallDir'..." -ForegroundColor Cyan
if (Test-Path -LiteralPath $InstallDir) {
    Remove-Item -LiteralPath $InstallDir -Recurse -Force
}

Write-Host ""
Write-Host "SunSyncRGB uninstalled successfully." -ForegroundColor Green
if (-not $RemoveData.IsPresent) {
    Write-Host "Configuration and logs were preserved in '$DataDir' (use -RemoveData to delete them)." -ForegroundColor Yellow
}
