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
- BackupEngine.cs orchestrates preview, copy, and recording. FileTransferService.cs copies to a `.partial` file and then renames it. BackupStore.cs puts received files in place for both USB and Wi-Fi: it keeps identical content once and replaces older versions. IRecycleBin/WindowsRecycleBin.cs recycle or refuse, and never delete for good. BackupFolder.cs checks that the destination is writable.
- DeviceConnections.cs is the only place that lists, opens, and closes Windows portable devices. A backup holds one connection for its scan and all transfers. MediaDevices returns new objects from every `GetDevices()` call, and each owns a thread, so list devices only through `ReadDevices`. DeviceErrors.cs turns device errors into text for the user; the raw error goes to the log.
- MediaScannerService.cs finds the media root. Modern devices can expose dated folders directly below Internal Storage, without DCIM.
- LocalWirelessServer.cs hosts Wi-Fi backup on Kestrel. The phone page is Web/companion.html.
- .github/workflows/release.yml tests, publishes, validates compiled XAML resources, packages, and releases tagged builds.

## Conventions to preserve

- Run blocking WPD work off the UI thread. Avoid reconnecting an already monitored device or adding duplicate event subscriptions.
- Never replace inaccessible/failed scans with a false successful empty backup.
- Never delete originals on the phone, and never overwrite or permanently delete a file in the backup folder. Cleanup may remove only the temporary file received by the current transfer.
- Failed files get one second try per backup, on a new connection. Ten identical failures in a row end that try for files that failed the same way. Record failures only when they are final, also when a run stops early.
- A copy smaller than listed is a failure, unless a second transfer has the same length and MediaFileCheck finds the file complete (iOS converted it).
- Edit files (.AAE) are attached to their photo (`ScannedFile.EditFiles`) and go beside it under its name. They follow the photo's include setting and are not listed or counted as photos. The same edits under another photo's name are not a duplicate.
- Skip a file without a transfer only when its name, known capture date, and size (stored or listed) match a complete record. On another device id, the recorded PC file must also exist. A file without a known date is skipped only by path on the same device. Never skip on weaker evidence.
- Keep the same content once. When the received bytes equal a file on record, or an unrecorded file that already has the target name, discard the received copy and record the source against the existing file. Several records can therefore point to one PC file, so lists, totals, and Verify group by `dest_path`.
- Replace a file only with a new version: same device, phone path, name, and known capture date, but another listed size. The new version must be complete and on record before the old one goes to the Recycle Bin, and only then takes its name. Keep both (`-1`, `-2`) when the PC copy no longer matches its record, another photo's record uses it, the new version is smaller than listed, or recycling fails.
- A different capture date at the same phone path is a different photo. Keep both files and both records.
- Keep the custom publish resource-copy target. Missing PRI/XBF files previously caused a process with no usable window.
- Do not claim destination SHA-256 is a source comparison. Do not equate unit tests or a small device sample with full-library verification.
- Add a migration and a test when the schema or stored settings change.
- Keep unavailable preferences out of active controls until wired and tested. Read docs/DESIGN.md before changing presentation.
