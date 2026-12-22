Wi-Fi backup now works, every setting does what it says, and there is a lot more to adjust.

## New

- **Choose what to copy.** Scan first, then pick dates and file types, and see the total size.
- **Library.** Browse everything backed up, with thumbnails, search, and filters.
- **History details.** See why a file failed, try it again, or export a CSV.
- **Verify backup.** Find saved files that are missing or have changed.
- **Your folders, your names.** Write folder and file name patterns, with a live example.
- **Per-device settings**, theme, accent color, spacing, notifications, settings search, and export.
- **A clearer Home**, a first-run guide, a notification area menu, and keyboard shortcuts.

## Fixed

- Phones could not reach Wi-Fi backup without administrator rights, and the QR code was only a picture.
- Settings stopped applying to a phone after its first backup.
- Closing to the notification area, starting hidden, and missed schedules now work as described.
- A backup that does not fit is stopped before copying, and failed uploads are no longer shown as successful.

The full list is in the [changelog](https://github.com/smile-plzz/iBackup-windows-software/blob/main/CHANGELOG.md). It includes the 0.2.0 changes, which were never published.

## Install

1. Download `iBackup-win-x64.zip` and extract the whole folder.
2. Quit any older copy, then open `iBackup.exe`.

The Apple Devices app is still needed for USB. iBackup is not signed, so Windows may ask you to confirm. Your history and settings are kept, and the old database is saved as a copy first.

If your backup folder is in Pictures or Documents, Controlled folder access can block it. iBackup now says so, and [Troubleshooting](https://github.com/smile-plzz/iBackup-windows-software/blob/main/docs/TROUBLESHOOTING.md) explains how to allow it.

## What was tested

114 automated tests pass. The app was checked with a simulated phone, and the update was run on a copy of a real older database.

**Not yet tested in this version:** copying from a real iPhone over USB, uploading from a real iPhone over Wi-Fi, and the Windows Firewall prompt. For that reason it is marked as a pre-release.
