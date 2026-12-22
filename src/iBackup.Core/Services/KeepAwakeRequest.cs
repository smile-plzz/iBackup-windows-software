namespace iBackup.Core.Services;

using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

/// <summary>
/// Stops Windows from going to sleep until it is disposed. The display can still turn off.
/// </summary>
public sealed class KeepAwakeRequest : IDisposable
{
    private const int SystemRequired = 1;
    private const uint SimpleString = 1;
    private readonly SafeFileHandle? _handle;

    /// <summary>
    /// Initializes a new instance of the <see cref="KeepAwakeRequest"/> class.
    /// </summary>
    /// <param name="reason">Text that Windows shows in power diagnostics.</param>
    public KeepAwakeRequest(string reason)
    {
        var context = new ReasonContext { Version = 0, Flags = SimpleString, Reason = reason };
        var handle = PowerCreateRequest(ref context);
        if (!handle.IsInvalid && PowerSetRequest(handle, SystemRequired))
        {
            _handle = handle;
        }
        else
        {
            handle.Dispose();
        }
    }

    /// <summary>Gets a value indicating whether Windows accepted the request.</summary>
    public bool IsActive => _handle is { IsClosed: false };

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_handle is { IsClosed: false })
        {
            PowerClearRequest(_handle, SystemRequired);
            _handle.Dispose();
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ReasonContext
    {
        public uint Version;
        public uint Flags;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string Reason;
        private readonly nint _reserved1;
        private readonly nint _reserved2;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle PowerCreateRequest(ref ReasonContext context);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PowerSetRequest(SafeFileHandle handle, int type);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PowerClearRequest(SafeFileHandle handle, int type);
}
