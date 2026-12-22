# Changelog

All notable changes to **SunSyncRGB** are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to [Semantic Versioning](https://semver.org/).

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
