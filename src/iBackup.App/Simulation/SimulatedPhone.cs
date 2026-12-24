#if DEBUG
namespace iBackup.App.Simulation;

using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.CompilerServices;
using iBackup.Core.Interfaces;
using iBackup.Core.Models;
using iBackup.Core.Services;

/// <summary>
/// A pretend iPhone for development. Set IBACKUP_SIMULATE=1 in a debug build, and IBACKUP_DATA_DIR to a test folder.
/// A file named "phone-away" in that folder unplugs it, and one named "phone-healthy" makes every file arrive complete.
/// One named "phone-slow" makes reading its list take long enough to try leaving a page meanwhile.
/// </summary>
public sealed class SimulatedPhone(ISettingsStore settings) : IDeviceMonitor, IMediaScanner, IFileTransferService
{
    private const int FileCount = 90;

    /// <summary>Fails on the first try, and works when the backup tries it again.</summary>
    private const string FailsOnce = "IMG_0013.JPG";

    /// <summary>Always arrives empty, like an original that is only in iCloud.</summary>
    private const string AlwaysEmpty = "IMG_0016.JPG";

    /// <summary>Always arrives cut off.</summary>
    private const string CutOff = "IMG_0018.JPG";

    /// <summary>Arrives complete but smaller than listed, like a file that iOS converts.</summary>
    private const string Converted = "IMG_0019.JPG";

    /// <summary>Is another picture from the first scan after it was copied.</summary>
    private const string EditedLater = "IMG_0021.JPG";

    /// <summary>Has an edit file beside it.</summary>
    private const string WithEditFile = "IMG_0022.JPG";

    private static readonly DeviceInfo Phone = new(
        "simulated-iphone", "Test iPhone", "iPhone 15", "18.1", 128L << 30, 81L << 30, true);

    private readonly Dictionary<string, (ScannedFile File, byte[] Bytes)> _files = CreateFiles();
    private bool _hasFailed;
    private bool _isConnected;
    private bool _isStopped;

    /// <inheritdoc/>
    public event EventHandler<DeviceInfo>? DeviceConnected;

    /// <inheritdoc/>
    public event EventHandler<string>? DeviceDisconnected;

    /// <inheritdoc/>
    public async Task StartMonitoringAsync(CancellationToken ct = default)
    {
        // A copied database can point at real photo folders, and test files must never land there.
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(AppPaths.DataDirectoryVariable)))
        {
            throw new InvalidOperationException($"Set {AppPaths.DataDirectoryVariable} before simulating a phone.");
        }

        await settings.UpdateDeviceAsync(Phone.Udid, device => device.DestinationPath = Path.Combine(AppPaths.DataDirectory, "Simulated"));
        _ = Task.Run(FollowCableAsync, CancellationToken.None);
    }

    /// <inheritdoc/>
    public Task StopMonitoringAsync()
    {
        _isStopped = true;
        _isConnected = false;
        DeviceDisconnected?.Invoke(this, Phone.Udid);
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public IReadOnlyList<DeviceInfo> GetConnectedDevices() => _isConnected ? [Phone] : [];

    /// <inheritdoc/>
    public async IAsyncEnumerable<ScannedFile> ScanMediaFilesAsync(DeviceInfo device, [EnumeratorCancellation] CancellationToken ct = default)
    {
        EditCopiedPhoto();
        foreach (var file in _files.Values.Select(entry => entry.File).Where(file => file.MediaType != MediaType.EditFile).ToList())
        {
            await Task.Delay(HasMark("phone-slow") ? 150 : 15, ct);
            yield return file;
        }
    }

    /// <inheritdoc/>
    public Task<int> GetMediaCountAsync(DeviceInfo device, CancellationToken ct = default) => Task.FromResult(FileCount);

    /// <inheritdoc/>
    public Task<bool> IsAccessibleAsync(DeviceInfo device) => Task.FromResult(_isConnected);

    /// <inheritdoc/>
    public IDisposable KeepConnected(string deviceUdid) => Stream.Null; // There is no connection to close.

    /// <inheritdoc/>
    public async Task<bool> ReconnectAsync(string deviceUdid, CancellationToken ct = default)
    {
        await Task.Delay(1000, ct);
        return _isConnected;
    }

    /// <inheritdoc/>
    public async Task<TransferResult> TransferFileAsync(
        string deviceUdid, string sourcePath, string destinationPath, IProgress<long>? progress = null, CancellationToken ct = default)
    {
        await Task.Delay(150, ct);
        bool isHealthy = HasMark("phone-healthy");
        if (!isHealthy && sourcePath.EndsWith(FailsOnce, StringComparison.Ordinal) && !_hasFailed)
        {
            _hasFailed = true;
            return new TransferResult(false, 0, DeviceErrors.NotSent, TimeSpan.Zero);
        }

        if (!destinationPath.StartsWith(AppPaths.DataDirectory, StringComparison.OrdinalIgnoreCase))
        {
            return new TransferResult(false, 0, "Simulated files stay inside the test data folder.", TimeSpan.Zero);
        }

        byte[] bytes = _files[sourcePath].Bytes;
        if (!isHealthy && sourcePath.EndsWith(AlwaysEmpty, StringComparison.Ordinal))
        {
            await Task.Delay(1000, ct);
            bytes = [];
        }
        else if (!isHealthy && sourcePath.EndsWith(CutOff, StringComparison.Ordinal))
        {
            bytes = bytes[..(bytes.Length / 2)];
        }

        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
        await File.WriteAllBytesAsync(destinationPath, bytes, ct);
        progress?.Report(bytes.Length);
        return new TransferResult(true, bytes.Length, null, TimeSpan.FromMilliseconds(150));
    }

    /// <inheritdoc/>
    public void Dispose()
    {
    }

    private static bool HasMark(string name) => File.Exists(Path.Combine(AppPaths.DataDirectory, name));

    private async Task FollowCableAsync()
    {
        while (!_isStopped)
        {
            await Task.Delay(1500);
            bool isPlugged = !HasMark("phone-away");
            if (isPlugged && !_isConnected)
            {
                _isConnected = true;
                DeviceConnected?.Invoke(this, Phone);
            }
            else if (!isPlugged && _isConnected)
            {
                _isConnected = false;
                DeviceDisconnected?.Invoke(this, Phone.Udid);
            }
        }
    }

    private static Dictionary<string, (ScannedFile File, byte[] Bytes)> CreateFiles()
    {
        var random = new Random(7);
        var files = new Dictionary<string, (ScannedFile, byte[])>();
        for (int i = 1; i <= FileCount; i++)
        {
            string extension = (i % 11) switch { 3 => ".PNG", 6 => ".MOV", 9 => ".DNG", _ => ".JPG" };
            string name = $"IMG_{i:D4}{extension}";
            byte[] bytes = extension is ".MOV" or ".DNG" ? new byte[random.Next(500_000, 4_000_000)] : CreateImage(i, extension);
            var date = DateTime.Today.AddDays(-(FileCount - i) * 5).AddHours(random.Next(8, 21)).AddMinutes(random.Next(60));
            string path = $@"\Internal Storage\DCIM\100APPLE\{name}";
            long listedSize = name == Converted ? bytes.Length * 2 : bytes.Length;
            var file = new ScannedFile(path, name, listedSize, date, date, MediaTypeHelper.DetermineMediaType(name));
            if (name == WithEditFile)
            {
                byte[] edits = "<plist version=\"1.0\"><dict><key>adjustmentFormatIdentifier</key><string>com.apple.photo</string></dict></plist>"u8.ToArray();
                string editPath = Path.ChangeExtension(path, ".AAE");
                var edit = new ScannedFile(editPath, Path.GetFileName(editPath), edits.Length, date, date, MediaType.EditFile);
                files[editPath] = (edit, edits);
                file = file with { EditFiles = [edit] };
            }

            files[path] = (file, bytes);
        }

        return files;
    }

    /// <summary>
    /// Changes one photo once its first version is in the backup folder, also after a restart.
    /// </summary>
    private void EditCopiedPhoto()
    {
        string folder = settings.Resolve(Phone.Udid).DestinationPath;
        if (!Directory.Exists(folder) || !Directory.EnumerateFiles(folder, EditedLater, SearchOption.AllDirectories).Any())
        {
            return;
        }

        string path = _files.Keys.First(key => key.EndsWith(EditedLater, StringComparison.Ordinal));
        byte[] edited = CreateImage(2100, ".JPG");
        _files[path] = (_files[path].File with { FileSize = edited.Length }, edited);
    }

    private static byte[] CreateImage(int number, string extension)
    {
        using var bitmap = new Bitmap(900, 675);
        using (var graphics = Graphics.FromImage(bitmap))
        using (var brush = new LinearGradientBrush(new Rectangle(0, 0, 900, 675), Hue(number * 37), Hue((number * 37) + 70), 50f))
        using (var font = new Font("Segoe UI", 120, FontStyle.Bold))
        {
            graphics.FillRectangle(brush, 0, 0, 900, 675);
            graphics.DrawString(number.ToString(), font, Brushes.White, 40, 420);
        }

        using var stream = new MemoryStream();
        bitmap.Save(stream, extension == ".PNG" ? ImageFormat.Png : ImageFormat.Jpeg);
        return stream.ToArray();
    }

    private static Color Hue(int degrees)
    {
        double radians = degrees * Math.PI / 180;
        int Channel(double shift) => (int)(128 + (90 * Math.Cos(radians + shift)));
        return Color.FromArgb(Channel(0), Channel(2.1), Channel(4.2));
    }
}
#endif
