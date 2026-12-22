namespace iBackup.App.Services;

using System.Security.Cryptography;
using System.Text;
using iBackup.Core.Services;

/// <summary>
/// Allows one running copy per data folder. A second start asks the first one to show its window.
/// </summary>
public sealed class SingleInstance : IDisposable
{
    private readonly Mutex _mutex;
    private readonly EventWaitHandle _signal;
    private RegisteredWaitHandle? _registration;

    /// <summary>
    /// Initializes a new instance of the <see cref="SingleInstance"/> class.
    /// </summary>
    public SingleInstance()
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(AppPaths.DataDirectory.ToUpperInvariant()));
        string name = @"Local\iBackup-" + Convert.ToHexString(hash.AsSpan(0, 8));
        _signal = new EventWaitHandle(false, EventResetMode.AutoReset, name + "-show");
        _mutex = new Mutex(initiallyOwned: false, name, out bool createdNew);
        IsFirst = createdNew;
    }

    /// <summary>Gets a value indicating whether no other copy is running.</summary>
    public bool IsFirst { get; }

    /// <summary>Asks the running copy to show its window.</summary>
    public void SignalFirst() => _signal.Set();

    /// <summary>Runs an action whenever another copy is started.</summary>
    public void OnSignal(Action action) =>
        _registration = ThreadPool.RegisterWaitForSingleObject(_signal, (_, _) => action(), null, Timeout.Infinite, executeOnlyOnce: false);

    /// <inheritdoc/>
    public void Dispose()
    {
        _registration?.Unregister(null);
        _signal.Dispose();
        _mutex.Dispose();
    }
}
