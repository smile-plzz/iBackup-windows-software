# iBackup

This file provides guidance to Claude Code and other coding agents working in this repository.

## What this is

A WinUI 3/.NET 8 Windows desktop app for incremental USB and Wi-Fi copies of iPhone/iPad media. It is not a full device restore backup.

## Commands

See README.md for restore, test, build, and self-contained publish commands. Build on Windows. The test project is src/iBackup.Core.Tests. No secrets are required. There is no automated visual UI suite. README.md lists the environment variables for a simulated phone and a separate data folder. Always set `IBACKUP_DATA_DIR` when running the app for a test, so it never touches the real manifest or photo folders.

## Architecture

- src/iBackup.App/App.xaml.cs starts logging, the database, settings, and services. MainWindow owns navigation, shortcuts, files dropped anywhere, the notification area icon, and closing. Go to pages only through its methods, because they ask before a page with running work closes. Such a page implements Views/IWorkingPage.cs.
- ViewModels/MainViewModel.cs is a singleton that also runs automatic and scheduled backups, so it exists while the window is hidden. Pages are created on each visit and must stop tracking bindings to singletons when unloaded. Only LibraryPage is cached, to keep its filters and scroll position, so it starts tracking again when loaded.
- Views/TransferPage.xaml holds both Wi-Fi directions. WirelessViewModel has the server state, the direction, and the code; SendViewModel has the files for the iPhone. Both are singletons.
- Simulation/SimulatedPhone.cs (debug builds) reads files in the data folder: `phone-away` unplugs it, `phone-healthy` makes every file arrive complete, and `phone-slow` slows down reading its list.
- Services/AppearanceService.cs applies theme, accent, and density. Shared styles live in Themes/Controls.xaml and are reloaded when density changes. Controls/SettingRow.cs is the building block of Settings, including search.
- src/iBackup.Core/Services/SettingsStore.cs is the only source of settings: app-wide preferences plus per-device overrides. `Resolve(udid)` gives the settings in effect.
- Data/ManifestDatabase.cs owns the schema and migrations (`user_version`), and copies the database before migrating. Data/ManifestRepository.cs has the queries.
- BackupEngine.cs orchestrates preview, copy, and recording. FileTransferService.cs copies to a `.partial` file and then renames it. BackupStore.cs puts received files in place for both USB and Wi-Fi: it keeps identical content once and replaces older versions. IRecycleBin/WindowsRecycleBin.cs recycle or refuse, and never delete for good. BackupFolder.cs checks that the destination is writable.
- DeviceConnections.cs is the only place that lists, opens, and closes Windows portable devices. A backup holds one connection for its scan and all transfers. MediaDevices returns new objects from every `GetDevices()` call, and each owns a thread, so list devices only through `ReadDevices`. DeviceErrors.cs turns device errors into text for the user; the raw error goes to the log.
- MediaScannerService.cs finds the media root. Modern devices can expose dated folders directly below Internal Storage, without DCIM.
- LocalWirelessServer.cs hosts Wi-Fi transfer on Kestrel. The phone page is Web/companion.html.
- .github/workflows/release.yml tests, publishes, validates compiled XAML resources, packages, and releases tagged builds.

## Conventions to preserve

- Run blocking WPD work off the UI thread. Avoid reconnecting an already monitored device or adding duplicate event subscriptions.
- Never replace inaccessible/failed scans with a false successful empty backup.
- Never delete originals on the phone, and never overwrite or permanently delete a file in the backup folder. Cleanup may remove only the temporary file received by the current transfer.
- Failed files get one second try per backup, on a new connection. Ten identical failures in a row end that try for files that failed the same way. Record failures only when they are final, also when a run stops early.
- Edit files (.AAE) are attached to their photo (`ScannedFile.EditFiles`) and go beside it under its name. They follow the photo's include setting and are not listed or counted as photos. The same edits under another photo's name are not a duplicate.
- Skip a file without a transfer, and replace a file, only as the table in "Saved and replaced" says. Never skip or replace on weaker evidence.
- Keep the same content once. When the received bytes equal a file on record, or an unrecorded file that already has the target name, discard the received copy and record the source against the existing file. Several records can therefore point to one PC file, so lists, totals, and Verify group by `dest_path`.
- A different capture date at the same phone path is a different photo. Keep both files and both records.
- Keep the custom publish resource-copy target. Missing PRI/XBF files previously caused a process with no usable window.
- Do not claim destination SHA-256 is a source comparison. Do not equate unit tests or a small device sample with full-library verification.
- Add a migration and a test when the schema or stored settings change.
- Keep unavailable preferences out of active controls until wired and tested. Read docs/DESIGN.md before changing presentation.

## Saved and replaced

SavedCheck.cs and `FindCopiesAsync` answer the first question, `BackupEngine.FindProblem` the second, and BackupStore.cs the third. "Listed" is the size the phone reports. "Checked" means that MediaFileCheck found the structure complete.

| Question | Yes, only when all of this is true |
| --- | --- |
| Is it saved? | Name, known capture date, and size (stored or listed) match a complete record. Without a known date: device, path, and size; without a size too, only a record that has no known date either. Edit files: also the modification date, when both are known. The stored size is at least the listed one, or the PC file is still the recorded one and checked (once, then remembered in `is_checked`). The PC file is not empty. On another device id, the PC file must exist. |
| May it be kept? | It is not empty. Size as listed: yes. Larger: checked, or of a type that cannot be judged. Smaller: checked, and it arrived twice with that size. No listed size: checked, or of a type that cannot be judged and it arrived twice with that size. |
| May it replace the older version? | Same device, path, name, and known capture date. The new file is as large as listed, or larger and checked. It is not older, and not smaller unless it is newer or an edit (`IMG_E0001`, `CFQVE5322`, .AAE). The old PC file matches its record or is empty, and no other photo uses it. The new file is flushed to disk and on record before the old one is recycled. Otherwise keep both (`-1`, `-2`). |

- A saved file whose PC copy cannot be reached is skipped and counted in `UnreachableFiles`. It is copied again only after the user marks it as missing in Verify.
- A PC file that differs from its record can be an edit. It is skipped, never replaced, and copied again only on request in Verify; the new copy goes beside it.
- Records marked as missing never count as saved. They stay until the photo is saved again. "Find moved files" accepts them, also at their old place, and Verify takes them back when the fingerprint matches.
- The second copy keeps an earlier copy when the main file was changed. Without an earlier copy, the changed file is copied and reported.
- A copy whose listed or stored size is zero, or whose size differs and cannot be judged, is never safe to delete.
