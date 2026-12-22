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
/// </summary>
public sealed class SimulatedPhone(ISettingsStore settings) : IDeviceMonitor, IMediaScanner, IFileTransferService
{
    private const int FileCount = 90;
    private const string FailsOnce = "IMG_0013.JPG";

    private static readonly DeviceInfo Phone = new(
        "simulated-iphone", "Test iPhone", "iPhone 15", "18.1", 128L << 30, 81L << 30, true);

    private readonly Dictionary<string, (ScannedFile File, byte[] Bytes)> _files = CreateFiles();
    private bool _hasFailed;
    private bool _isConnected;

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
        await Task.Delay(1500, ct);
        _isConnected = true;
        DeviceConnected?.Invoke(this, Phone);
    }

    /// <inheritdoc/>
    public Task StopMonitoringAsync()
    {
        _isConnected = false;
        DeviceDisconnected?.Invoke(this, Phone.Udid);
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public IReadOnlyList<DeviceInfo> GetConnectedDevices() => _isConnected ? [Phone] : [];

    /// <inheritdoc/>
    public async IAsyncEnumerable<ScannedFile> ScanMediaFilesAsync(DeviceInfo device, [EnumeratorCancellation] CancellationToken ct = default)
    {
        foreach (var (file, _) in _files.Values)
        {
            await Task.Delay(15, ct);
            yield return file;
        }
    }

    /// <inheritdoc/>
    public Task<int> GetMediaCountAsync(DeviceInfo device, CancellationToken ct = default) => Task.FromResult(_files.Count);

    /// <inheritdoc/>
    public Task<bool> IsAccessibleAsync(DeviceInfo device) => Task.FromResult(_isConnected);

    /// <inheritdoc/>
    public async Task<TransferResult> TransferFileAsync(
        string deviceUdid, string sourcePath, string destinationPath, IProgress<long>? progress = null, CancellationToken ct = default)
    {
        await Task.Delay(150, ct);
        if (sourcePath.EndsWith(FailsOnce, StringComparison.Ordinal) && !_hasFailed)
        {
            _hasFailed = true;
            return new TransferResult(false, 0, "The device stopped sending this file (simulated).", TimeSpan.Zero);
        }

        if (!destinationPath.StartsWith(AppPaths.DataDirectory, StringComparison.OrdinalIgnoreCase))
        {
            return new TransferResult(false, 0, "Simulated files stay inside the test data folder.", TimeSpan.Zero);
        }

        byte[] bytes = _files[sourcePath].Bytes;
        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
        await File.WriteAllBytesAsync(destinationPath, bytes, ct);
        progress?.Report(bytes.Length);
        return new TransferResult(true, bytes.Length, null, TimeSpan.FromMilliseconds(150));
    }

    /// <inheritdoc/>
    public void Dispose()
    {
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
            files[path] = (new ScannedFile(path, name, bytes.Length, date, date, MediaTypeHelper.DetermineMediaType(name)), bytes);
        }

        return files;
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
