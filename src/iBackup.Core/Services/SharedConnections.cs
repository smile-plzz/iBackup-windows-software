namespace iBackup.Core.Services;

/// <summary>
/// Shares one open connection per device, and closes it only when nobody uses it any more.
/// </summary>
/// <remarks>
/// Separate from the device library, so the rules can be tested without a phone.
/// </remarks>
/// <param name="open">Opens a connection, or returns null when the device is not attached.</param>
/// <param name="close">Closes a connection.</param>
internal sealed class SharedConnections<T>(Func<string, T?> open, Action<T> close)
    where T : class
{
    private readonly object _sync = new();
    private readonly Dictionary<string, Slot> _slots = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Joins the open connection of a device, or opens one. Returns null when the device is not attached.
    /// </summary>
    public Lease? Open(string id)
    {
        lock (_sync)
        {
            var slot = GetSlot(id);
            if (slot.Current == null)
            {
                if (open(id) is not { } device)
                {
                    return null;
                }

                slot.Current = new Connection(device);
            }

            slot.Current.Users++;
            return new Lease(this, slot, slot.Current);
        }
    }

    /// <summary>
    /// Keeps the connection open between uses until the result is disposed. It does not open one by itself.
    /// </summary>
    public IDisposable KeepOpen(string id)
    {
        lock (_sync)
        {
            var slot = GetSlot(id);
            slot.Keepers++;
            return new Keeper(this, slot);
        }
    }

    /// <summary>
    /// Makes the next use open a new connection. Whoever still uses the old one can finish with it.
    /// </summary>
    public void Reset(string id)
    {
        lock (_sync)
        {
            var slot = GetSlot(id);
            if (slot.Current is { } connection)
            {
                Retire(slot, connection);
            }
        }
    }

    private Slot GetSlot(string id)
    {
        if (!_slots.TryGetValue(id, out var slot))
        {
            _slots[id] = slot = new Slot();
        }

        return slot;
    }

    private void Retire(Slot slot, Connection connection)
    {
        if (slot.Current == connection)
        {
            slot.Current = null;
            CloseIfUnused(slot, connection);
        }
    }

    private void CloseIfUnused(Slot slot, Connection connection)
    {
        bool isKept = slot.Current == connection && slot.Keepers > 0;
        if (connection.Users > 0 || isKept)
        {
            return;
        }

        if (slot.Current == connection)
        {
            slot.Current = null;
        }

        close(connection.Device);
    }

    /// <summary>
    /// The right to use a connection until this is disposed.
    /// </summary>
    internal sealed class Lease : IDisposable
    {
        private readonly SharedConnections<T> _owner;
        private readonly Slot _slot;
        private readonly Connection _connection;
        private bool _disposed;

        internal Lease(SharedConnections<T> owner, Slot slot, Connection connection)
        {
            _owner = owner;
            _slot = slot;
            _connection = connection;
        }

        /// <summary>Gets the open device.</summary>
        public T Device => _connection.Device;

        /// <summary>
        /// Marks this connection as broken, so the next use opens a new one.
        /// </summary>
        public void Retire()
        {
            lock (_owner._sync)
            {
                _owner.Retire(_slot, _connection);
            }
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            lock (_owner._sync)
            {
                if (!_disposed)
                {
                    _disposed = true;
                    _connection.Users--;
                    _owner.CloseIfUnused(_slot, _connection);
                }
            }
        }
    }

    internal sealed class Slot
    {
        public Connection? Current { get; set; }

        public int Keepers { get; set; }
    }

    internal sealed class Connection(T device)
    {
        public T Device => device;

        public int Users { get; set; }
    }

    private sealed class Keeper(SharedConnections<T> owner, Slot slot) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            lock (owner._sync)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                slot.Keepers--;
                if (slot.Current is { } connection)
                {
                    owner.CloseIfUnused(slot, connection);
                }
            }
        }
    }
}
