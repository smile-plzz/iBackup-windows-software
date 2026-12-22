# iBackup

This file provides guidance to Claude Code and other coding agents working in this repository.

## What this is

A WinUI 3/.NET 8 Windows desktop app for incremental USB and Wi-Fi copies of iPhone/iPad media. It is not a full device restore backup.

## Commands

See README.md for restore, test, build, and self-contained publish commands. Build on Windows. The test project is src/iBackup.Core.Tests. No secrets are required. There is no automated visual UI suite. README.md lists the environment variables for a simulated phone and a separate data folder. Always set `IBACKUP_DATA_DIR` when running the app for a test, so it never touches the real manifest or photo folders.

## Architecture

- src/iBackup.App/App.xaml.cs starts logging, the database, settings, and services. MainWindow owns navigation, shortcuts, the notification area icon, and closing.
- ViewModels/MainViewModel.cs is a singleton that also runs automatic and scheduled backups, so it exists while the window is hidden. Pages are created on each visit and must stop tracking bindings to singletons when unloaded.
- Services/AppearanceService.cs applies theme, accent, and density. Shared styles live in Themes/Controls.xaml and are reloaded when density changes. Controls/SettingRow.cs is the building block of Settings, including search.
- src/iBackup.Core/Services/SettingsStore.cs is the only source of settings: app-wide preferences plus per-device overrides. `Resolve(udid)` gives the settings in effect.
- Data/ManifestDatabase.cs owns the schema and migrations (`user_version`), and copies the database before migrating. Data/ManifestRepository.cs has the queries.
- BackupEngine.cs orchestrates preview, copy, and recording. FileTransferService.cs copies to a `.partial` file and then renames it. BackupFolder.cs checks that the destination is writable.
- MediaScannerService.cs finds the media root. Modern devices can expose dated folders directly below Internal Storage, without DCIM.
- LocalWirelessServer.cs hosts Wi-Fi backup on Kestrel. The phone page is Web/companion.html.
- .github/workflows/release.yml tests, publishes, validates compiled XAML resources, packages, and releases tagged builds.

## Conventions to preserve

- Run blocking WPD work off the UI thread. Avoid reconnecting an already monitored device or adding duplicate event subscriptions.
- Never replace inaccessible/failed scans with a false successful empty backup.
- Never overwrite existing destination files or delete originals. Cleanup may remove only a partial file created by the current transfer.
- Keep the custom publish resource-copy target. Missing PRI/XBF files previously caused a process with no usable window.
- Do not claim destination SHA-256 is a source comparison. Do not equate unit tests or a small device sample with full-library verification.
- Add a migration and a test when the schema or stored settings change.
- Keep unavailable preferences out of active controls until wired and tested. Read docs/DESIGN.md before changing presentation.
