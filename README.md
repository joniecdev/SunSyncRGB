<p align="center">
  <img src="assets/icon.png" alt="SunSyncRGB icon" width="96" height="96" />
</p>

<h1 align="center">SunSyncRGB</h1>

<p align="center">
  Solar-aware profile scheduler for <strong>OpenRGB</strong> on Windows 11.
</p>

<p align="center">
  <img alt="Platform" src="https://img.shields.io/badge/platform-Windows%2011%20x64-0078D4?style=flat-square" />
  <img alt=".NET" src="https://img.shields.io/badge/.NET-10.0-512BD4?style=flat-square" />
  <img alt="License" src="https://img.shields.io/badge/license-MIT-green?style=flat-square" />
</p>

---

**SunSyncRGB** automatically switches your saved **OpenRGB** profiles based on sun position and time of day. It runs quietly in the background as a Windows service with a minimal system tray icon.

*SunSyncRGB is an independent tool and is not affiliated with OpenRGB.*

## Backstory

I got tired of choosing between blinding LEDs at midnight and barely visible lighting at noon. Since I already use OpenRGB, I wanted a small, set-and-forget tool that switches profiles based on real sunrise and sunset times — all locally on my PC, no Home Assistant or smart-home stack required. Nothing I found fit the bill, so I built my own.

## Features

- **Offline solar scheduling** — Switches lighting using calculated sun position, sunrise, and sunset times. No internet connection or API keys required.
- **Day & night auto themes** — Switches from `<Theme>_light` to `<Theme>_dark` automatically at sunset and back at sunrise. Optionally add `<Theme>_mid` for a 3-stage schedule.
- **Daily auto-revert** — Manual overrides and *Force night* automatically return to `Auto` at your configured `AutoRevertTime` (default `05:00`), even if the PC was off overnight.
- **Native Windows 11 tray menu** — Opens on both **left-click** and **right-click**, with rounded corners, automatic light/dark mode, *Start with Windows* toggle, and *Quit*.
- **Reliable after sleep and restarts** — Starts right away after reboots, waits for your RGB controllers to initialize, and reapplies your profile twice after waking from sleep.
- **Lightweight and local** — Small footprint, live config reload without restarting, and runs with minimal Windows permissions.

## Tray Icons

<p align="center">
  <img src="assets/tray-states.png" alt="SunSyncRGB tray icon states" />
</p>

| Icon | State | Description |
|---|---|---|
| `●` | **Auto · light** | Daytime profile (`LightWindow` when `_mid` is present) |
| `◐` | **Auto · mid** | Intermediate morning / evening state (3-profile themes) |
| `☾` | **Auto · dark** | Night profile (sunset to sunrise, or `Night` schedule when `_mid` is present) |
| `☾` + purple dot | **Force night** | Forced dark profile until `AutoRevertTime` |
| `◉` (amber center) | **Manual** | Custom profile selected |
| `○` | **Manual · OFF** | `OFF` profile active |
| `○` + red dot | **Disconnected** | OpenRGB SDK server is not reachable |

## Prerequisites

1. **Windows 11 (x64)** (also works on Windows 10 1903+).
2. **[OpenRGB](https://openrgb.org/) installed** with the **SDK Server** enabled on `127.0.0.1:6742`:
   - **Recommended:** install OpenRGB in **Windows Service** mode so the SDK server runs automatically in the background from boot (including after overnight restarts before login).
   - **From the OpenRGB GUI:** open the **SDK Server** tab, make sure the host is `127.0.0.1` and port is `6742`, then click **Start Server** (you can also enable *Start Server* automatically in OpenRGB's **Settings**).
   - **Or from the command line:** `--server --server-host 127.0.0.1 --server-port 6742`
3. **Create and save your profiles in OpenRGB** (`.orp` or `.json`):
   - **Auto themes:** save `<Name>_light.orp` and `<Name>_dark.orp` — `_light` is active from sunrise to sunset, and `_dark` applies right at sunset.
   - **Optional 3rd stage:** also save `<Name>_mid.orp` for a 3-stage theme (`_light` inside `LightWindow`, `_mid` during morning/evening, and `_dark` during the `Night` window until sunrise).
   - **Optional:** save `OFF.orp` to pin it at the top of the **Active profile** menu.

## Installation

### Installer (Recommended)

1. Download `SunSyncRGB-Setup-*.exe` from the [Releases](../../releases) page.
2. Run the installer. It detects your OpenRGB profiles folder, pre-fills your approximate location from your Windows time zone, and lets you review your schedule settings.

To update an existing installation, simply run the newer installer — your configuration and state are preserved.

### From Source

With the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) installed, open PowerShell as Administrator in the repository folder and run:

```powershell
Set-ExecutionPolicy -Scope Process -ExecutionPolicy Bypass -Force
.\install.ps1
```

## Configuration

Click **Open config** in the tray menu to edit `C:\ProgramData\SunSyncRGB\config.json` (no admin rights needed). Changes apply automatically when you save.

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
    "AutoRevertTime": "05:00",
    "Night": {
      "EarliestStartTime": "22:00",
      "SunsetOffsetMinutes": 120
    },
    "LightWindow": {
      "MinElevationDeg": 12.0,
      "MaxElevationDeg": 90.0,
      "MinAzimuthDeg": 0.0,
      "MaxAzimuthDeg": 360.0
    }
  }
}
```

- **`Location`** — Set `Latitude` and `Longitude` to your location for accurate sunrise and sunset times.
- **`ExpectedControllerCount`** — Number of RGB devices OpenRGB detects on your PC. Set to `0` to skip waiting.
- **`AutoRevertTime`** — Time of day when manual profiles and *Force night* automatically return to `Auto`. Day/night transitions themselves follow actual sunrise and sunset.
- **`Night` & `LightWindow`** — Used for 3-stage themes that include `<Name>_mid` (`EarliestStartTime` between `16:00` and `02:00`, `SunsetOffsetMinutes` between `-120` and `360`; you can also narrow `MinAzimuthDeg` / `MaxAzimuthDeg` for directional window sunlight). Standard 2-profile themes (`_light` + `_dark`) switch directly at sunrise and sunset.
- **Logs** — Written to `C:\ProgramData\SunSyncRGB\service.log`.

## Building from Source

```bash
dotnet build SunSyncRGB.sln -c Release
dotnet test SunSyncRGB.Tests/SunSyncRGB.Tests.csproj -c Release
```

## Uninstall

Uninstall **SunSyncRGB** from **Settings → Apps → Installed apps**, or run `.\uninstall.ps1` as Administrator.

## License

[MIT](LICENSE)
