# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [0.3.0] - 2026-12-23

### Added
- Preview before copying, with date range, file types, and total size.
- Library of backed up media with thumbnails, search, and filters.
- Session details with the reason for each failure, retry, and CSV export.
- Backup verification for missing or changed files.
- First-run guide, notification area menu, Windows notifications, and keyboard shortcuts.
- Settings search, per-device settings, folder and file name patterns, theme, accent color, spacing, Home cards, notification choices, close behavior, Wi-Fi port and PIN, and settings export, import, and reset.
- Weekly schedules on several days, and catch-up for missed backups.
- A simulated phone and a separate data folder for development.

### Changed
- Home now has one status area with the device, progress, and main action.
- Wi-Fi backup runs on Kestrel, so the download is larger.
- The PC stays awake while copying. This can be turned off.
- Closing the window asks whether to keep running, until a choice is remembered.

### Fixed
- Phones could not reach Wi-Fi backup unless the app ran as administrator, and the QR code was only a picture.
- Settings stopped applying to a device after its first backup.
- Close to notification area, start hidden, and the Wi-Fi switch had no effect.
- Schedules were missed when the PC was asleep or busy at that minute.
- Failed Wi-Fi uploads were shown as successful, and repeated uploads were saved twice.
- Low disk space was only logged. A backup that does not fit is now stopped before copying.
- Time left was wrong for backups longer than an hour.
- Cancelled backups were recorded as failed.
- A folder blocked by Controlled folder access now gets a clear explanation.

### Removed
- The Apple Wi-Fi sync card. Windows offers iPhone photos over USB only.

## [0.2.0] - Not released

Developed on 2026-11-03. No download was published, and these changes first ship in 0.3.0.

### Added
- **Modern Minimalist Brand Icon**: Vector squircle SVG source (`iBackup-logo.svg`), high-DPI 512x512 PNG, and multi-resolution Windows ICO (16, 24, 32, 48, 64, 128, 256 px).
- **Scheduled Automated Backups**: Background `BackupSchedulerService` supporting Daily, Weekly, and On-Connect intervals with AC power condition checks.
- **Wireless Wi-Fi Sync Companion**: Embedded zero-config local LAN server (`LocalWirelessServer` on port 52424) with QR Code mobile camera pairing, 4-digit PIN security, and direct camera roll upload into the local manifest.
- **Dedicated Wireless Page**: Interactive pairing view with QR code, link copying, browser test launcher, and Apple native Wi-Fi sync instructions.
- **Active Preference Wiring**: Full support for custom folder organization (Year/Month, Year/Month/Day, Flat), media type filters (Photos, Videos, RAW, Screenshots), SHA-256 integrity verification, and Windows startup (`StartupHelper`).
- **Device & Storage Meters**: Visual iPhone storage gauge on the dashboard and target drive available capacity indicator.
- **51 Unit Tests**: Comprehensive test suite covering backup engine, media helpers, scheduling, and local wireless server.

## [0.1.4] - 2026-10-14
### Changed
- Refined native interface with softer cards and adaptive navigation.
- Clarified preview boundaries and active vs planned settings.
- Robust path discovery for iOS 18/19 camera roll directories.
