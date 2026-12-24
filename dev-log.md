# Development Log

## [2026-11-03 14:12] Task Initiation & Baseline Inspection
- **Task**: Modern minimalist icon, scheduled backup, wireless backup, UI/UX refinement, and feature implementation plan.
- **Verification**: Verified baseline unit tests in `src/iBackup.Core.Tests` pass completely (40 passed, 0 failed).
- **Documentation**: Verified and initialized required project documentation files (`README.md`, `dev-log.md`, `context.md`, `CHANGELOG.md`).
- **Phase**: Formulating comprehensive architectural & UI/UX implementation plan for user review.


## [2026-11-03 14:36] Feature Implementation & Verification Complete
- **Modern Minimalist Icon**:
  - Designed vector squircle geometry with obsidian slate gradient, dynamic island iPhone frame, storage disc platter, and electric cyan sync pulse.
  - Generated `iBackup-logo.svg`, high-DPI 512x512 `iBackup-icon.png`, and multi-layer `iBackup.ico` (16, 24, 32, 48, 64, 128, 256 px).
- **Scheduled Automated Backups**:
  - Implemented `BackupSchedule` model with `Daily`, `Weekly`, and `OnConnect` frequencies.
  - Implemented `IBackupSchedulerService` and `BackupSchedulerService` with low-overhead periodic evaluation, power state validation (`GetSystemPowerStatus`), and event dispatching.
  - Connected scheduled trigger to `MainViewModel` for automatic background backup execution.
- **Wireless Wi-Fi Sync Companion**:
  - Implemented `ILocalWirelessServer` and `LocalWirelessServer` with embedded local HTTP listener on port 52424.
  - Created zero-dependency SVG QR Code generator (`QrCodeSvgBuilder`) and 4-digit pairing PIN security.
  - Built responsive mobile web companion for direct camera roll transfers with deduplication and SQLite manifest tracking.
  - Added native Apple Wi-Fi Sync guide and detection indicator.
- **Settings & UI/UX Polish**:
  - Created `WirelessPage.xaml` and `WirelessViewModel.cs`.
  - Wired active folder organization (`ByYearMonth`, `ByYearMonthDay`, `Flat`), media type filters (Photos, Videos, RAW, Screenshots), SHA-256 verification, and Windows startup (`StartupHelper`).
  - Polished `MainPage.xaml` with iPhone storage capacity meter, destination drive free space monitor, and scheduled sync indicator.
- **Verification**:
  - Unit test suite: 51 passed, 0 failed, 0 skipped.
  - Full solution build: 0 errors, 0 warnings.
  - Self-contained portable publish: verified `artifacts/win-x64/iBackup.exe`.

## [2026-12-23] v0.3.0
- Found that several 0.2.0 features did not work: Wi-Fi backup was unreachable without administrator rights, settings stopped applying after a device's first backup, and tray, startup, and schedule options had no effect. 0.2.0 was never tagged or published.
- Rebuilt settings, scheduling, copying, and Wi-Fi backup in the core, with a database migration.
- Redesigned the app, and added preview, library, session details, verification, and customization.
- Verification: 114 core tests passed. The app was checked with a simulated phone in light, dark, narrow, and compact layouts. The migration ran on a copy of a real older database. The phone page was checked in a desktop browser.
- Not verified: a real iPhone over USB or Wi-Fi, and the Windows Firewall prompt.

## [2026-12-24] v0.4.0

- In the first real USB backup with 0.3.0, a run of JPGs failed. The cause is not proven; originals that are only in iCloud fit best.
- Added one set of rules for saved and replaced files (table in CLAUDE.md), Send to iPhone, relinking, second copy, duplicate review, and the safe to delete report.
- Two rounds of independent review of the file rules found and closed problems with unknown sizes, incomplete files, and lost drives.
- Next: real iPhone test, then .NET 10 in 0.4.1.
