# iBackup

Your memories, on your own drive.

A native Windows app that copies photos and videos from an iPhone or iPad over USB or Wi-Fi. Files land in ordinary folders. Repeat backups copy only what is new, and nothing on the phone is ever changed or deleted.

iBackup saves media. It is not a full device backup.

## What it does

- **USB backup** with live progress, speed, and time left. Pause or cancel at any time.
- **Wi-Fi backup** from the phone's browser. Scan a QR code or enter a PIN. No phone app is needed.
- **Choose what to copy.** Scan first, then pick dates and file types, and see the total size.
- **Library** of everything backed up, with thumbnails, search, and filters.
- **History** with the reason for each failed file, a retry button, and CSV export.
- **Verify backup** finds saved files that are missing or have changed.
- **Automation.** Back up when a phone connects, or on chosen days. Missed backups can catch up.
- **Your folders, your names.** Use a ready-made layout, or write your own pattern with a live example.
- **Per-device settings**, theme, accent color, spacing, notifications, and settings export.
- **Private.** No account, cloud, or telemetry.

## Install

1. Download `iBackup-win-x64.zip` from [Releases](https://github.com/smile-plzz/iBackup-windows-software/releases) and extract the whole folder.
2. Install the Apple Devices app from the Microsoft Store. It includes the USB driver.
3. Quit any older copy, then open `iBackup.exe`. The app is not signed, so Windows may ask you to confirm.

Updating from an older version keeps your history and settings. iBackup saves a copy of its database next to the original before converting it.

## Back up over USB

1. Connect the phone, unlock it, and tap **Trust**.
2. Select **Back up now**, or **Choose what to copy** to pick files.

## Back up over Wi-Fi

1. Open **Wi-Fi** and turn it on. If Windows asks about network access, allow private networks.
2. Scan the code with the phone's camera, then choose photos and videos.

The phone and PC must be on the same network. Files are not encrypted on the way, so avoid public Wi-Fi.

## Shortcuts

| Keys | Action |
|---|---|
| Ctrl+1 to Ctrl+5 | Home, Library, Wi-Fi, History, Settings |
| Ctrl+B | Back up now |
| Ctrl+F | Search in Library or Settings |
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
$env:IBACKUP_LOOPBACK_ONLY = "1"                   # keep Wi-Fi backup on this PC
```

## Documentation

- [Troubleshooting](docs/TROUBLESHOOTING.md)
- [Technical design](docs/TECHNICAL-DESIGN.md)
- [Interface conventions](docs/DESIGN.md)
- [Product requirements](docs/PRD.md)
- [Changelog](CHANGELOG.md)

## License

MIT / Proprietary. All rights reserved.
