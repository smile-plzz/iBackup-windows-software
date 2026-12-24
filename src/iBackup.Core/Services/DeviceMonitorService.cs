namespace iBackup.Core.Services;

using System.Collections.Concurrent;
using iBackup.Core.Interfaces;
using iBackup.Core.Models;
using MediaDevices;
using Microsoft.Extensions.Logging;

/// <summary>
/// Monitors connected iOS devices using the Windows Portable Devices (WPD) MTP protocol via MediaDevices.
/// Periodically polls for attached and detached devices and raises corresponding events.
/// </summary>
public sealed class DeviceMonitorService : IDeviceMonitor
{
    private readonly DeviceConnections _connections;
    private readonly ILogger<DeviceMonitorService> _logger;
    private readonly ConcurrentDictionary<string, DeviceInfo> _connectedDevices = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _syncRoot = new();

    private CancellationTokenSource? _cts;
    private Task? _monitoringTask;
    private bool _disposed;

    /// <inheritdoc/>
    public event EventHandler<DeviceInfo>? DeviceConnected;

    /// <inheritdoc/>
    public event EventHandler<string>? DeviceDisconnected;

    /// <summary>
    /// Initializes a new instance of the <see cref="DeviceMonitorService"/> class.
    /// </summary>
    /// <param name="connections">The shared device connections.</param>
    /// <param name="logger">The logger instance.</param>
    public DeviceMonitorService(DeviceConnections connections, ILogger<DeviceMonitorService> logger)
    {
        _connections = connections ?? throw new ArgumentNullException(nameof(connections));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc/>
    public Task StartMonitoringAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        lock (_syncRoot)
        {
            if (_monitoringTask != null && !_monitoringTask.IsCompleted)
            {
                _logger.LogInformation("Device monitoring is already running.");
                return Task.CompletedTask;
            }

            _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _logger.LogInformation("Starting iOS device monitor polling loop.");
            _monitoringTask = Task.Run(() => PollDevicesLoopAsync(_cts.Token), CancellationToken.None);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public async Task StopMonitoringAsync()
    {
        CancellationTokenSource? ctsToCancel;
        Task? taskToWait;

        lock (_syncRoot)
        {
            ctsToCancel = _cts;
            taskToWait = _monitoringTask;
            _cts = null;
            _monitoringTask = null;
        }

        if (ctsToCancel != null)
        {
            try
            {
                await ctsToCancel.CancelAsync();
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Exception while requesting cancellation of device monitor.");
            }
        }

        if (taskToWait != null)
        {
            try
            {
                await taskToWait;
            }
            catch (OperationCanceledException)
            {
                // Expected on cancellation
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Exception while awaiting device monitor completion.");
            }
            finally
            {
                ctsToCancel?.Dispose();
            }
        }

        _logger.LogInformation("Device monitoring stopped.");
    }

    /// <inheritdoc/>
    public IReadOnlyList<DeviceInfo> GetConnectedDevices()
    {
        return _connectedDevices.Values.ToList().AsReadOnly();
    }

    private async Task PollDevicesLoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));

        // Initial scan on start
        try
        {
            ScanDevices();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error occurred during initial device scan.");
        }

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (!await timer.WaitForNextTickAsync(cancellationToken))
                {
                    break;
                }

                ScanDevices();
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected error in device monitor poll cycle. Continuing monitoring.");
            }
        }
    }

    private void ScanDevices()
    {
        Dictionary<string, DeviceInfo> currentDeviceMap;
        try
        {
            currentDeviceMap = DeviceConnections.ReadDevices(DescribeDevices);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to enumerate media devices.");
            return;
        }

        // Identify newly connected devices
        foreach (var kvp in currentDeviceMap)
        {
            if (_connectedDevices.TryAdd(kvp.Key, kvp.Value))
            {
                _logger.LogInformation("New iOS device connected: {DeviceName} ({DeviceUdid})", kvp.Value.Name, kvp.Key);
                try
                {
                    DeviceConnected?.Invoke(this, kvp.Value);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error in DeviceConnected event handler for {DeviceUdid}.", kvp.Key);
                }
            }
            else
            {
                // Update existing record
                _connectedDevices[kvp.Key] = kvp.Value;
            }
        }

        // Identify disconnected devices
        var disconnectedKeys = _connectedDevices.Keys.Where(k => !currentDeviceMap.ContainsKey(k)).ToList();
        foreach (var disconnectedKey in disconnectedKeys)
        {
            if (_connectedDevices.TryRemove(disconnectedKey, out var removedDevice))
            {
                _logger.LogInformation("iOS device disconnected: {DeviceName} ({DeviceUdid})", removedDevice.Name, disconnectedKey);
                try
                {
                    DeviceDisconnected?.Invoke(this, disconnectedKey);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error in DeviceDisconnected event handler for {DeviceUdid}.", disconnectedKey);
                }
            }
        }
    }

    private Dictionary<string, DeviceInfo> DescribeDevices(IReadOnlyList<MediaDevice> devices)
    {
        var map = new Dictionary<string, DeviceInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var mediaDevice in devices.Where(IsAppleMobileDevice))
        {
            try
            {
                string udid = ResolveDeviceUdid(mediaDevice);

                // A known device needs no new look, so a scan or a copy keeps the phone to itself.
                map[udid] = _connectedDevices.TryGetValue(udid, out var knownDevice) ? knownDevice : Describe(udid, mediaDevice);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to inspect individual media device.");
            }
        }

        return map;
    }

    private DeviceInfo Describe(string udid, MediaDevice mediaDevice)
    {
        string friendlyName = !string.IsNullOrWhiteSpace(mediaDevice.FriendlyName)
            ? mediaDevice.FriendlyName
            : (!string.IsNullOrWhiteSpace(mediaDevice.Description) ? mediaDevice.Description : "Apple iPhone");

        string model = !string.IsNullOrWhiteSpace(mediaDevice.Model)
            ? mediaDevice.Model
            : (!string.IsNullOrWhiteSpace(mediaDevice.Description) ? mediaDevice.Description : "iOS Device");

        var (totalBytes, usedBytes) = ReadStorage(udid, friendlyName);
        return new DeviceInfo(
            Udid: udid,
            Name: friendlyName,
            Model: model,
            IOSVersion: mediaDevice.FirmwareVersion,
            TotalStorageBytes: totalBytes,
            UsedStorageBytes: usedBytes,
            IsConnected: true);
    }

    private (long Total, long Used) ReadStorage(string udid, string friendlyName)
    {
        long totalBytes = 0;
        long usedBytes = 0;
        try
        {
            using var lease = _connections.Open(udid);
            foreach (string storageObjectId in lease?.Device.FunctionalObjects(FunctionalCategory.Storage) ?? [])
            {
                if (lease!.Device.GetStorageInfo(storageObjectId) is { } storage)
                {
                    long capacity = (long)storage.Capacity;
                    totalBytes += capacity;
                    usedBytes += Math.Max(0L, capacity - (long)storage.FreeSpaceInBytes);
                }
            }
        }
        catch (Exception ex)
        {
            // A locked phone does not answer. It is still listed, only without its storage.
            _logger.LogDebug(ex, "Could not query storage information for device {FriendlyName}.", friendlyName);
        }

        return (totalBytes, usedBytes);
    }

    private static string ResolveDeviceUdid(MediaDevice device)
    {
        if (!string.IsNullOrWhiteSpace(device.DeviceId))
        {
            return device.DeviceId;
        }

        if (!string.IsNullOrWhiteSpace(device.SerialNumber))
        {
            return device.SerialNumber;
        }

        if (!string.IsNullOrWhiteSpace(device.FriendlyName))
        {
            return device.FriendlyName;
        }

        return Guid.NewGuid().ToString("N");
    }

    private static bool IsAppleMobileDevice(MediaDevice device)
    {
        string identity = string.Join('|',
            device.DeviceId,
            device.FriendlyName,
            device.Description,
            device.Model,
            device.Manufacturer);

        return identity.Contains("vid_05ac", StringComparison.OrdinalIgnoreCase)
            || identity.Contains("iphone", StringComparison.OrdinalIgnoreCase)
            || identity.Contains("ipad", StringComparison.OrdinalIgnoreCase)
            || identity.Contains("apple", StringComparison.OrdinalIgnoreCase);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _cts?.Cancel();
        _cts?.Dispose();
        _connectedDevices.Clear();
    }
}
