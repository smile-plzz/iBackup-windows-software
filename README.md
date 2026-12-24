# iBackup

Your memories, on your own drive.

A native Windows app that copies photos and videos from an iPhone or iPad over USB or Wi-Fi, and sends media back to the phone. Files land in ordinary folders. Repeat backups copy only what is new, and nothing on the phone is ever changed or deleted.

iBackup saves media. It is not a full device backup.

## What it does

- **USB backup** with live progress, speed, and time left. Pause or cancel at any time.
- **Wi-Fi backup** from the phone's browser. Scan a QR code or enter a PIN. No phone app is needed.
- **No duplicates.** The same photo is saved once, over USB or Wi-Fi. When you edit a photo on the phone, the new version replaces the old one, which goes to the Recycle Bin.
- **Send to iPhone.** Drop photos, videos, or folders on the app and save them from the phone's browser.
- **Choose what to copy.** Scan first, then pick dates and file types, and see the total size.
- **Library** of everything backed up, with thumbnails, search, and filters.
- **History** with the reason for each failed file, a retry button, and CSV export.
- **Verify backup** finds saved files that are missing or have changed.
- **Find moved files** after you move or rename the backup folder.
- **Second copy** on another drive, updated after each backup.
- **Review duplicates** and see which phone files have a checked copy on this PC.
- **Automation.** Back up when a phone connects, or on chosen days. Missed backups can catch up.
- **Your folders, your names.** Use a ready-made layout, or write your own pattern with a live example.
- **Per-device settings**, theme, accent color, spacing, notifications, and settings export.
- **Private.** No account, cloud, or telemetry.

## Install

1. Download `iBackup-win-x64.zip` from [Releases](https://github.com/smile-plzz/iBackup-windows-software/releases) and extract the whole folder.
2. Install the Apple Devices app from the Microsoft Store. It includes the USB driver.
3. Quit any older copy, then open `iBackup.exe`. The app is not signed, so Windows may ask you to confirm.

Updating from an older version keeps your history and settings. iBackup saves a copy of its database next to the original before converting it. Older versions cannot use the converted database; [Troubleshooting](docs/TROUBLESHOOTING.md) explains how to go back.

## Back up over USB

1. Connect the phone, unlock it, and tap **Trust**.
2. Select **Back up now**, or **Choose what to copy** to pick files.

## Back up over Wi-Fi

1. Open **Transfer**, choose **iPhone to PC**, and turn on Wi-Fi. If Windows asks about network access, allow private networks.
2. Scan the code with the phone's camera, then choose photos and videos.

The phone and PC must be on the same network. Files are not encrypted on the way, so avoid public Wi-Fi.

## Send to the iPhone

1. Drop photos, videos, or folders anywhere on the iBackup window, or open **Transfer** and choose **PC to iPhone**.
2. Scan the code with the phone and follow the steps shown for each file.

Windows cannot add files to the iPhone's Photos app over USB, so you confirm each save on the phone. **One-tap saving** saves many files at once. Safari shows a certificate warning first, because your PC makes its own certificate.

## Look after your backup

**Library**, **Manage** has these tools:

- **Verify backup** checks that saved files are there and unchanged.
- **Find moved files** updates the list after you move the backup folder. It never moves files.
- **Review duplicates** keeps one of several identical files and moves the rest to the Recycle Bin.
- **Safe to delete report** lists phone files with a checked copy on this PC. iBackup never deletes from the phone. With iCloud Photos on, deleting a photo on the phone also removes it from iCloud.

For a second copy on another drive, open **Settings**, **Second copy**. Files you delete from the backup folder stay in the second copy.

## Shortcuts

| Keys | Action |
|---|---|
| Ctrl+1 to Ctrl+5 | Home, Library, Transfer, History, Settings |
| Ctrl+B | Back up now |
| Ctrl+F | Search in Library or Settings |
| Ctrl+V | On Transfer, add copied files to send to the iPhone |
| Alt+Left | Back |

## Development

You need Windows 10 or 11 x64 and the .NET 8 SDK.

```powershell
dotnet restore iBackup.sln
dotnet test src/iBackup.Core.Tests/iBackup.Core.Tests.csproj -c Release
dotnet publish src/iBackup.App/iBackup.App.csproj -c Release -r win-x64 --self-contained true -p:Platform=x64 -p:WindowsAppSDKSelfContained=true -o artifacts/win-x64
```

To try the app without a phone and without touching your real data, use a debug build:

```powershell
$env:IBACKUP_DATA_DIR = "$env:TEMP\ibackup-test"   # separate database, logs, and backup folder
$env:IBACKUP_SIMULATE = "1"                        # pretend iPhone, debug builds only
$env:IBACKUP_LOOPBACK_ONLY = "1"                   # keep Wi-Fi transfer on this PC
```

Put an empty file in that folder to change the pretend iPhone: `phone-away` unplugs it, `phone-healthy` makes every file arrive complete, and `phone-slow` slows down reading its list.

## Documentation

- [Troubleshooting](docs/TROUBLESHOOTING.md)
- [Technical design](docs/TECHNICAL-DESIGN.md)
- [Interface conventions](docs/DESIGN.md)
- [Product requirements](docs/PRD.md)
- [Changelog](CHANGELOG.md)

## License

[MIT](LICENSE)
