# Troubleshooting iBackup

## The iPhone is detected, but photos cannot be scanned

1. Unlock the iPhone and keep its screen awake.
2. Reconnect the USB cable and tap **Trust This Computer** on the iPhone.
3. Confirm that the Apple Devices app or iTunes is installed on Windows.
4. Open the Windows Photos app once and confirm that it can see the phone's photos.
5. Return to iBackup and start the backup again.

If iCloud Photos uses **Optimize iPhone Storage**, some full-resolution originals may not exist locally on the phone. iBackup can only copy media exposed by the iPhone through Windows USB access.

## Some files fail or arrive empty

iBackup tries failed files a second time at the end of a backup. If they still fail, Windows cannot tell which of these is the cause:

- **The original is only in iCloud.** Open the photo on the iPhone so it downloads, or turn off **Optimize iPhone Storage**.
- **iOS converts files while they are copied.** On the iPhone, open **Settings**, **Apps**, **Photos** and set **Transfer to Mac or PC** to **Keep Originals**. On older iOS, look in **Settings**, **Photos**.

Reconnect the phone, open the backup in **History**, and choose **Try these files again**. If many files fail for the same reason, iBackup stops the second try early and says so in the log.

## The backup folder cannot be used

iBackup checks the folder before it reads the phone.

- **Windows did not let iBackup write.** Controlled folder access protects Documents, Pictures, and similar folders. Open **Windows Security**, **Virus & threat protection**, **Ransomware protection**, **Allow an app through Controlled folder access**, and add `iBackup.exe`. You can also choose a folder that is not protected.
- **The drive is not connected.** Connect it, or choose **Change folder**.
- **Not enough space.** Free some space, or use **Choose what to copy** to copy less.

## The phone cannot open the Wi-Fi page

1. Check that the phone and PC are on the same network. Guest networks often block devices from reaching each other.
2. Allow iBackup on private networks in Windows Firewall, and check that Windows treats your Wi-Fi as a private network.
3. If a VPN is on, turn it off on both devices.
4. If the port is taken, choose another one in **Settings**, **Wi-Fi transfer**.

After five wrong PINs, a phone has to wait five minutes. After 25 in total, no PIN is accepted until you turn Wi-Fi transfer off and on again. The QR code always works.

## A scheduled backup did not run

iBackup must be running, in a window or in the notification area, and the phone must be connected and unlocked. Turn on **Start with Windows** and **Catch up on missed backups**.

## Understanding the status

- **Looking for new photos and videos**: The number found updates live.
- **Copying to your PC**: Files are transferring to the backup folder.
- **Complete**: Every file is on your PC.
- **Some files not copied**: Open the backup in **History** to see why, and to try again.
- **Cancelled**: Files copied before you cancelled are kept.
- **Failed**: The backup stopped early or copied nothing. The message explains why.

## Going back to an older version

Before converting its database, iBackup saves a copy in `%LOCALAPPDATA%\iBackup`, such as `manifest.db.before-v6-from-v3.bak`. To go back, quit iBackup, move `manifest.db` (and `manifest.db-wal` and `manifest.db-shm`, if they exist) somewhere else, and rename the copy to `manifest.db`. Files backed up since then stay in the backup folder, but the older version does not know about them.

## Diagnostic logs

Open **Settings** and find **Diagnostic logs**. Logs are stored under `%LOCALAPPDATA%\iBackup\logs` and contain technical errors and transfer results. They do not contain photo or video contents.

When reporting a problem, include:

- the newest log file;
- the iPhone and Windows versions;
- whether Windows Photos can import from the phone;
- whether the phone was unlocked and trusted.
