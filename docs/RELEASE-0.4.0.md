Click **Back up now** as often as you like: a saved photo is not copied again. You can also send photos and videos from the PC to your iPhone.

## New

- **No duplicates.** The same photo is saved once, over USB or Wi-Fi. When you edit a photo on the iPhone, the new version replaces the old one, which goes to the Recycle Bin. If you edited the copy on your PC, both are kept.
- **Send to iPhone.** Drop files anywhere on the app, scan the code, and save them from the phone's browser. Optional one-tap saving handles many files at once.
- **Transfer.** One page for both Wi-Fi directions.
- **Find moved files.** Tell iBackup where your backup folder went, instead of copying everything again.
- **Second copy** on another drive, updated after each backup.
- **Review duplicates**, and a **Safe to delete report** that lists phone files with a checked copy on this PC. iBackup never deletes from the phone.
- **Edits from the Photos app** (`.AAE` files) are copied beside their photo.

## Fixed

- Older versions slowed down the longer they stayed open.
- Incomplete files were recorded as saved. They are now rejected, and copies cut off by an older version are copied again.
- Failed files get a second try, and History explains what went wrong.
- Finding new photos no longer searches each folder again for every file.

The full list is in the [changelog](https://github.com/smile-plzz/iBackup-windows-software/blob/main/CHANGELOG.md).

## Install

1. Download `iBackup-win-x64.zip` and extract the whole folder.
2. Quit any older copy, also in the notification area, then open the new `iBackup.exe`.

Your history and settings are kept. iBackup saves a copy of its database before converting it, because older versions cannot use the converted one. The app is not signed, so Windows may ask you to confirm.

## What was tested

@TESTS@ automated tests pass, and the app was checked with a simulated iPhone. Repeat backups were also replayed on a copy of a real backup database: nothing was copied again.

**Not yet tested in this version:** a real iPhone, over USB or Wi-Fi. That includes saving to Photos, one-tap saving in Safari, and how much faster the scan is. For that reason it is marked as a pre-release.
