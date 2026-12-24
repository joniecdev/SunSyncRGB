# Changelog

All notable changes to **SunSyncRGB** are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to [Semantic Versioning](https://semver.org/).

## [1.2.0]

### Added
- **Interactive installer setup** — Fresh installations now include **Solar Location** (pre-filled automatically from your Windows time zone) and **Daily Schedule** pages alongside the OpenRGB profiles folder picker.
- **Unified app lifecycle (`Start with Windows` & `Quit`)** — Added a `Start with Windows` toggle (controlling both the background service and tray autostart) and a `Quit` action to the tray menu. Launching SunSyncRGB from the Start Menu while the service is stopped now offers to start it via UAC, and stopping the service automatically closes the tray app.
- **OpenRGB SDK disconnect indicator** — When the OpenRGB SDK server is unreachable, the tray shows the red-dot icon, updates the tooltip, and displays `OpenRGB SDK: Not connected` at the top of the menu.

### Changed
- **Upgraded to .NET 10 LTS & much smaller installer** — Migrated to .NET 10, switched JSON serialization to compile-time source generation, and enabled trimming (`PublishTrimmed`), dramatically reducing installer and install size while remaining 100% self-contained.
- **Pure sunrise/sunset night boundary & `AutoRevertTime`** — Renamed `MorningResetTime` to `AutoRevertTime` (legacy `config.json` files continue to work seamlessly). Night mode in `Auto` now always ends at actual sunrise, while `AutoRevertTime` is dedicated solely to reverting manual overrides and *Force night*.
- **Default `LightWindow` azimuth & schedule validation** — New installations default `LightWindow` azimuth to `0..360` (switching on sun elevation `>= 12°`, still customizable in `config.json`), allow post-midnight `EarliestStartTime` (`16:00`–`02:00`), and enforce safe offset/elevation bounds.
- **Picking an Auto theme activates Auto mode** — Clicking a theme in the `Auto theme` submenu now switches straight to clean `Auto` mode (exiting `Manual` and clearing `Force night`) and applies the profile immediately.
- **Cleaner installer finish** — Removed the desktop shortcut option (keeping the Start Menu shortcut) and unified startup into a single `Start SunSyncRGB` checkbox on the finish screen.

## [1.1.0]

### Added
- **2-profile auto themes (`_light` + `_dark`)** — `_mid` is now optional. Themes with just `<Name>_light` and `<Name>_dark` use `_light` during the day and switch to `_dark` right at sunset. Adding `<Name>_mid` still enables the full 3-stage schedule.
- **Start Menu & Desktop shortcuts** — The installer now creates a Start Menu shortcut (plus an optional Desktop icon) so you can easily launch the tray app anytime.

### Fixed
- **High-DPI context menu scaling** — Fixed the tray popup menu rendering too small on 150%+ / 4K displays by properly anchoring the tray window to the clicked monitor's Per-Monitor V2 DPI.
- **Tray night icon consistency** — Unified the `Auto · dark` moon icon color with `Force night` so both render in the same crisp white/dark tone.

## [1.0.0]

### Added
- Initial public release of **SunSyncRGB** (Windows Service + native Win32 Windows 11 system tray app + Inno Setup installer).
- Offline NOAA solar position and sunset scheduler with 3-tier auto themes (`_light`, `_mid`, `_dark`) and morning auto-revert.
- Least-privilege `NT SERVICE\SunSyncRGBService` setup, hardened Named Pipe IPC, controller-count readiness check, and two-stage sleep/resume profile reapplication.
