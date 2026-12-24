namespace iBackup.Core.Services;

using MediaDevices;
using Microsoft.Extensions.Logging;

/// <summary>
/// The only place that lists, opens, and closes Windows portable devices.
/// </summary>
/// <remarks>
/// MediaDevices returns new objects from every GetDevices call, and each one owns a thread until it is disposed.
/// The monitor lists devices every two seconds, so objects that are not needed must be disposed here.
/// </remarks>
public sealed class DeviceConnections
{
    private readonly ILogger<DeviceConnections> _logger;
    private readonly SharedConnections<MediaDevice> _connections;

    /// <summary>
    /// Initializes a new instance of the <see cref="DeviceConnections"/> class.
    /// </summary>
    public DeviceConnections(ILogger<DeviceConnections> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _connections = new SharedConnections<MediaDevice>(Connect, Close);
    }

    /// <summary>
    /// Lists the attached devices for as long as <paramref name="read"/> runs.
    /// </summary>
    internal static TResult ReadDevices<TResult>(Func<IReadOnlyList<MediaDevice>, TResult> read)
    {
        var devices = (MediaDeviceManager.Instance.GetDevices() ?? []).ToList();
        try
        {
            return read(devices);
        }
        finally
        {
            devices.ForEach(device => device.Dispose());
        }
    }

    /// <summary>
    /// Returns whether Windows still lists the device.
    /// </summary>
    internal static bool IsAttached(string deviceId)
    {
        try
        {
            return ReadDevices(devices => devices.Any(device => Matches(device, deviceId)));
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <inheritdoc cref="SharedConnections{T}.Open"/>
    internal SharedConnections<MediaDevice>.Lease? Open(string deviceId) => _connections.Open(deviceId);

    /// <inheritdoc cref="SharedConnections{T}.KeepOpen"/>
    internal IDisposable KeepOpen(string deviceId) => _connections.KeepOpen(deviceId);

    /// <inheritdoc cref="SharedConnections{T}.Reset"/>
    internal void Reset(string deviceId) => _connections.Reset(deviceId);

    private static bool Matches(MediaDevice device, string deviceId) =>
        string.Equals(device.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase)
        || string.Equals(device.FriendlyName, deviceId, StringComparison.OrdinalIgnoreCase);

    private static MediaDevice? Connect(string deviceId)
    {
        var devices = (MediaDeviceManager.Instance.GetDevices() ?? []).ToList();
        var match = devices.Find(device => Matches(device, deviceId));
        try
        {
            match?.Connect();
            return match;
        }
        catch
        {
            match?.Dispose();
            throw;
        }
        finally
        {
            devices.Where(device => device != match).ToList().ForEach(device => device.Dispose());
        }
    }

    private void Close(MediaDevice device)
    {
        try
        {
            device.Disconnect();
        }
        catch (Exception ex)
        {
            // Expected when the phone was unplugged.
            _logger.LogDebug(ex, "The device connection did not close cleanly.");
        }

        device.Dispose();
    }
}
