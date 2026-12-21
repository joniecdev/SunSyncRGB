<p align="center">
  <img src="assets/icon.png" alt="SunSyncRGB icon" width="96" height="96" />
</p>

<h1 align="center">SunSyncRGB</h1>

<p align="center">
  Lightweight, solar-aware profile scheduler for <strong>OpenRGB</strong> on Windows 11.
</p>

<p align="center">
  <img alt="Platform" src="https://img.shields.io/badge/platform-Windows%2011%20(x64)-0078D4?style=flat-square" />
  <img alt=".NET" src="https://img.shields.io/badge/.NET-8.0-512BD4?style=flat-square" />
  <img alt="License" src="https://img.shields.io/badge/license-MIT-green?style=flat-square" />
</p>

---

**SunSyncRGB** automatically switches your saved **OpenRGB** lighting profiles throughout the day using offline **NOAA Solar Position** math (elevation + azimuth) and a configurable night schedule. It runs as a hardened least-privilege Windows Service in Session 0, paired with an ultra-lightweight pure Win32 system tray icon.

> **Note:** SunSyncRGB is an independent companion tool and is not affiliated with the official OpenRGB project. It switches profiles based on time and sun position (not screen capture / Ambilight).

## Features

- **Offline NOAA Solar Scheduling** — Calculates exact sun elevation, azimuth, and local sunset (with full DST and polar day/night handling) with zero internet access or API keys.
- **Three-Tier Auto Themes** — Automatically switches between `<Theme>_light`, `<Theme>_mid`, and `<Theme>_dark` based on a configurable `LightWindow` (elevation + azimuth) and night window (`max(EarliestStartTime, Sunset + SunsetOffsetMinutes)`).
- **Morning Auto-Revert** — Manual profile overrides and *Force night* automatically revert to `Auto` at your configured `MorningResetTime` (default `05:00`), even if the PC was powered off overnight.
- **Native Windows 11 System Tray (no WinForms/WPF)** — Pure Win32 host (`Shell_NotifyIconW` + `TrackPopupMenuEx`) modeled after PowerToys Awake:
  - Opens on **both Left-Click and Right-Click**.
  - Native Windows 11 **rounded corners**, shadows, and automatic **Dark / Light Mode** (`uxtheme.dll`).
  - Automatic recovery after `explorer.exe` restarts (`TaskbarCreated`) and live DPI / taskbar theme updates.
- **Reliable Wake & Overnight Reboot Handling** —
  - Runs as standard **`Automatic`** (not Delayed Start) so lights dim immediately after Windows Update reboots.
  - Fast startup retry loop (`1.5 s` for the first 60 s), followed by gentle backoff (`2 s → 5 s → 15 s → 30 s`).
  - Queries `NET_PACKET_ID_REQUEST_CONTROLLER_COUNT` before loading a profile until `ExpectedControllerCount` devices are initialized (or falls back after `ControllerWaitTimeoutSeconds`).
  - Two-stage resume reapply on wake from sleep/hibernation (`PowerRegisterSuspendResumeNotification` + clock-jump fallback): loads after `ResumeReapplyDelaySeconds` (default `3 s`), then performs one verification reload `+10 s` later for slower USB/I2C controllers.
- **Hardened Least-Privilege Architecture** —
  - Dedicated virtual service account **`NT SERVICE\SunSyncRGBService`** (not `LocalSystem`) with quoted `ImagePath`.
  - Minimal NTFS ACLs: **`Read`** on the OpenRGB profiles directory, **`Modify`** on `C:\ProgramData\SunSyncRGB\`.
  - Named Pipes (`SunSyncRGBIpc`, `SunSyncRGBEvents`) locked down via `PipeSecurity` (`InteractiveSid` only, explicit **`Deny` for `NetworkSid`** to block SMB access), hard **4096-byte** message cap, and strict profile whitelist validation.
  - Safe shell launches in the tray (`Path.GetFullPath` verification against `C:\ProgramData\SunSyncRGB\config.json`; local-only `Directory.Exists` check before launching `explorer.exe`).
  - Zero third-party NuGet dependencies in production projects (only official `Microsoft.Extensions.Hosting.WindowsServices`).

## Tray Icon States

Monochrome shape-based icons match your Windows 11 taskbar theme (light on dark taskbar, charcoal on light taskbar), reserving color strictly for non-default states:

<p align="center">
  <img src="assets/tray-states.png" alt="SunSyncRGB tray icon states" />
</p>

| Icon | State | Meaning |
|---|---|---|
| `●` | **Auto · `light`** | Full disc (100%) — sun is inside `LightWindow` |
| `◐` | **Auto · `mid`** | Half-filled circle (50%) — standard daylight / evening |
| `☾` | **Auto · `dark`** | Crescent moon — night window active |
| `☾` + violet dot | **Auto · `Force night`** | Manual night override until morning reset |
| `◉` (amber center) | **Manual profile** | User-selected profile active |
| `○` | **Manual · `OFF`** | Hollow muted ring (`OFF` profile active) |
| `○` + red dot | **Service offline** | Tray cannot reach `SunSyncRGBService` |

## Prerequisites

1. **Windows 11 (x64)** (Windows 10 1903+ is also supported).
2. **OpenRGB** running with its SDK server enabled on **loopback only**:
   ```text
   --server --server-host 127.0.0.1 --server-port 6742
   ```
3. Saved profiles in your OpenRGB profiles folder (typically `C:\Program Files\OpenRGB\service_config\profiles` or `%AppData%\OpenRGB`):
   - **Auto themes**: complete sets of 3 files — `<Name>_light.orp`, `<Name>_mid.orp`, `<Name>_dark.orp` (`.json` is also supported).
   - **Optional quick-off profile**: `OFF.orp` (automatically pinned at the top of the `Active profile` menu).

## Installation

### Option 1: Installer (Recommended)

1. Download the latest `SunSyncRGB-Setup-*.exe` (and optional `SHA256SUMS.txt`) from the [Releases](../../releases) page.
2. Run the installer as Administrator (it will automatically detect your OpenRGB profiles folder or let you choose it).

> **Windows SmartScreen notice:** Because this open-source project does not use a paid code-signing certificate, Windows SmartScreen may show *"Windows protected your PC"* on first launch. Click **More info → Run anyway**. Every release binary is built publicly from source via GitHub Actions — you can inspect the workflow in [`.github/workflows/release.yml`](.github/workflows/release.yml) and verify `SHA256SUMS.txt`.

### Option 2: Install from Source (PowerShell as Administrator)

Requires the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0):

```powershell
Set-ExecutionPolicy -Scope Process -ExecutionPolicy Bypass -Force
.\install.ps1
```

## Configuration (`C:\ProgramData\SunSyncRGB\config.json`)

The installer grants `BUILTIN\Users` `Modify` access to `C:\ProgramData\SunSyncRGB\`, so clicking **Open config** in the tray menu lets you edit `config.json` without UAC. Changes are hot-reloaded automatically.

```json
{
  "OpenRgb": {
    "Host": "127.0.0.1",
    "Port": 6742,
    "ClientName": "SunSyncRGB",
    "ProfilesDirectory": "C:\\Program Files\\OpenRGB\\service_config\\profiles",
    "ResumeReapplyDelaySeconds": 3,
    "ExpectedControllerCount": 2,
    "ControllerWaitTimeoutSeconds": 30
  },
  "Location": {
    "Latitude": 52.23,
    "Longitude": 21.01
  },
  "Schedule": {
    "CheckIntervalSeconds": 30,
    "MorningResetTime": "05:00",
    "Night": {
      "EarliestStartTime": "22:00",
      "SunsetOffsetMinutes": 120
    },
    "LightWindow": {
      "MinElevationDeg": 12.0,
      "MaxElevationDeg": 90.0,
      "MinAzimuthDeg": 170.0,
      "MaxAzimuthDeg": 275.0
    }
  }
}
```

- Set `Location.Latitude` and `Location.Longitude` to your city for accurate sunset and sun-position calculations.
- Set `ExpectedControllerCount` to the number of RGB controllers OpenRGB detects on your PC (`0` disables waiting).
- Logs are written to `C:\ProgramData\SunSyncRGB\service.log` (automatically rotated at ~2 MB).

## Verification & Troubleshooting

Run these commands in an elevated PowerShell window to verify the hardened installation:

```powershell
# 1. Verify virtual account, quoted BINARY_PATH_NAME, and non-delayed AUTO_START
sc.exe qc SunSyncRGBService
sc.exe qsidtype SunSyncRGBService

# 2. Verify least-privilege NTFS ACLs
icacls "C:\ProgramData\SunSyncRGB"
icacls "C:\Program Files\OpenRGB\service_config\profiles"

# 3. Ensure OpenRGB SDK listens ONLY on loopback 127.0.0.1:6742
Get-NetTCPConnection -LocalPort 6742 -State Listen | Select-Object LocalAddress, LocalPort, OwningProcess

# 4. Inspect service startup, controller wait, and wake-from-sleep logs
Get-Content "C:\ProgramData\SunSyncRGB\service.log" -Tail 30
```

## Architecture

- **`SunSyncRGB.Shared`** — Domain library: config/state stores (with reparse-point & size guards), profile scanner/whitelist validator, NOAA solar calculator, schedule state machine, two-stage wake coordinator, bounded 4 KB IPC reader, binary OpenRGB SDK client, and 4×4 SSAA tray icon rasterizer.
- **`SunSyncRGB.Service`** — Windows Service (`SunSyncRGBService`) running in Session 0 under `NT SERVICE\SunSyncRGBService`, hosting Named Pipes IPC, `FileSystemWatcher` hot-reload, and Win32 `PowerRegisterSuspendResumeNotification`.
- **`SunSyncRGB.Tray`** — Pure Win32 windowless tray client (`asInvoker`, no WinForms/WPF) launched from `HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Run`.
- **`SunSyncRGB.Tests`** — xUnit unit test suite (solar math, DST, auto-revert, OpenRGB protocol & controller-count polling, IPC 4 KB limits, whitelist validation, path guards, retry policy, icon rasterizer).

## Building from Source

```bash
dotnet build SunSyncRGB.sln -c Release
dotnet test SunSyncRGB.Tests/SunSyncRGB.Tests.csproj -c Release

dotnet publish SunSyncRGB.Service/SunSyncRGB.Service.csproj -c Release -r win-x64 --self-contained true \
  -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish/Service

dotnet publish SunSyncRGB.Tray/SunSyncRGB.Tray.csproj -c Release -r win-x64 --self-contained true \
  -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish/Tray
```

To build the Windows installer locally (requires [Inno Setup 6](https://jrsoftware.org/isinfo.php)):

```powershell
& "C:\Program Files (x86)\Inno Setup 6\ISCC.exe" /DAppVersion=1.0.0 installer\SunSyncRGB.iss
```

To publish a new GitHub Release automatically, push a version tag:

```bash
git tag v1.0.0
git push origin v1.0.0
```

## Uninstallation

Uninstall **SunSyncRGB** from **Settings → Apps → Installed apps** (the uninstaller removes the service, ACL rule, and autostart entry, and asks whether to keep or delete `C:\ProgramData\SunSyncRGB\`), or run `.\uninstall.ps1` as Administrator (add `-RemoveData` to delete configuration and logs).

## License

Licensed under the [MIT License](LICENSE).
