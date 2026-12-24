namespace iBackup.Core.Services;

using System.Runtime.InteropServices;
using System.Text;
using iBackup.Core.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

/// <summary>
/// Moves files to the Windows Recycle Bin through the shell.
/// </summary>
/// <remarks>
/// The simpler shell calls delete a file for good when its drive has no Recycle Bin. IFileOperation says beforehand
/// whether a drive can recycle, which leaves time to refuse. It does not say so for a file that is larger than the
/// Recycle Bin, or when the user turned the bin off, so those settings are read first.
/// </remarks>
public sealed class WindowsRecycleBin(ILogger<WindowsRecycleBin> logger) : IRecycleBin
{
    // FOF_SILENT | FOF_NOCONFIRMATION | FOF_NOERRORUI | FOF_NOCONFIRMMKDIR | FOF_NORECURSION | FOF_NO_CONNECTED_ELEMENTS
    private const uint NoDialogs = 0x0004 | 0x0010 | 0x0400 | 0x0200 | 0x1000 | 0x2000;

    // FOFX_RECYCLEONDELETE | FOFX_ADDUNDORECORD
    private const uint Recycle = 0x00080000 | 0x20000000;

    private const string ExplorerKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket\Volume\";
    private const string PolicyKey = @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer";

    /// <inheritdoc/>
    public bool TryRecycle(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        bool recycled = false;

        // The shell object works only on a single-threaded apartment, and backups run on pool threads.
        var thread = new Thread(() =>
        {
            try
            {
                if (HasRoomFor(path))
                {
                    recycled = Run(Path.GetFullPath(path));
                }
                else
                {
                    logger.LogInformation("{Path} was kept, because its drive has no Recycle Bin with room for it.", path);
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not move {Path} to the Recycle Bin.", path);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        thread.Join();
        return recycled;
    }

    /// <summary>
    /// Checks that the drive has a Recycle Bin that is on and large enough. Anything unclear counts as no.
    /// </summary>
    private static bool HasRoomFor(string path)
    {
        var file = new FileInfo(path);
        var folder = new StringBuilder(1024);
        var volume = new StringBuilder(64);
        if (!file.Exists
            || !GetVolumePathName(file.FullName, folder, folder.Capacity)
            || !GetVolumeNameForVolumeMountPoint(folder.ToString(), volume, volume.Capacity))
        {
            return false;
        }

        // The volume name looks like \\?\Volume{guid}\, and Explorer keeps its settings under the {guid} part.
        string name = volume.ToString();
        using var settings = Registry.CurrentUser.OpenSubKey(ExplorerKey + name[name.IndexOf('{')..].TrimEnd('\\'));
        return settings?.GetValue("MaxCapacity") is int megabytes
            && file.Length < megabytes * 1024L * 1024L
            && settings.GetValue("NukeOnDelete") is not 1
            && !IsOffByPolicy(Registry.CurrentUser)
            && !IsOffByPolicy(Registry.LocalMachine);
    }

    private static bool IsOffByPolicy(RegistryKey root)
    {
        using var policy = root.OpenSubKey(PolicyKey);
        return policy?.GetValue("NoRecycleFiles") is 1;
    }

    private static bool Run(string path)
    {
        SHCreateItemFromParsingName(path, 0, typeof(IShellItem).GUID, out var item);
        var operation = (IFileOperation)new FileOperation();
        try
        {
            var sink = new RecycleOnlySink();
            operation.SetOperationFlags(NoDialogs | Recycle);
            operation.DeleteItem(item, sink);
            int result = operation.PerformOperations();
            return result >= 0 && sink.WasRecycled && !File.Exists(path);
        }
        finally
        {
            Marshal.FinalReleaseComObject(operation);
            Marshal.FinalReleaseComObject(item);
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetVolumePathNameW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumePathName(string path, StringBuilder volumePath, int length);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetVolumeNameForVolumeMountPointW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPoint(string mountPoint, StringBuilder volumeName, int length);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SHCreateItemFromParsingName(
        string path, nint context, [MarshalAs(UnmanagedType.LPStruct)] Guid interfaceId, out IShellItem item);

    /// <summary>
    /// Stops the operation unless the shell is about to recycle the file.
    /// </summary>
    private sealed class RecycleOnlySink : IFileOperationProgressSink
    {
        private const uint RecycleIfPossible = 0x80; // TSF_DELETE_RECYCLE_IF_POSSIBLE
        private const int Ok = 0;
        private const int Abort = unchecked((int)0x80004004); // E_ABORT

        public bool WasRecycled { get; private set; }

        public int PreDeleteItem(uint flags, IShellItem item) => (flags & RecycleIfPossible) != 0 ? Ok : Abort;

        public int PostDeleteItem(uint flags, IShellItem item, int result, IShellItem? newlyCreated)
        {
            // The new item is the file inside the Recycle Bin. There is none when the file was not recycled.
            WasRecycled = result >= 0 && newlyCreated != null;
            return Ok;
        }

        public int StartOperations() => Ok;

        public int FinishOperations(int result) => Ok;

        public int PreRenameItem(uint flags, IShellItem item, string? newName) => Ok;

        public int PostRenameItem(uint flags, IShellItem item, string? newName, int result, IShellItem? newlyCreated) => Ok;

        public int PreMoveItem(uint flags, IShellItem item, IShellItem folder, string? newName) => Ok;

        public int PostMoveItem(uint flags, IShellItem item, IShellItem folder, string? newName, int result, IShellItem? newlyCreated) => Ok;

        public int PreCopyItem(uint flags, IShellItem item, IShellItem folder, string? newName) => Ok;

        public int PostCopyItem(uint flags, IShellItem item, IShellItem folder, string? newName, int result, IShellItem? newlyCreated) => Ok;

        public int PreNewItem(uint flags, IShellItem folder, string? newName) => Ok;

        public int PostNewItem(uint flags, IShellItem folder, string? newName, string? template, uint attributes, int result, IShellItem? newItem) => Ok;

        public int UpdateProgress(uint total, uint soFar) => Ok;

        public int ResetTimer() => Ok;

        public int PauseTimer() => Ok;

        public int ResumeTimer() => Ok;
    }

    [ComImport]
    [Guid("3ad05575-8857-4850-9277-11b85bdb8e09")]
    private class FileOperation;

    [ComImport]
    [Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem;

    // Every method up to the last one used must be declared, because COM finds them by position.
    [ComImport]
    [Guid("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperation
    {
        uint Advise(IFileOperationProgressSink sink);

        void Unadvise(uint cookie);

        void SetOperationFlags(uint flags);

        void SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string message);

        void SetProgressDialog(nint dialog);

        void SetProperties(nint properties);

        void SetOwnerWindow(nint window);

        void ApplyPropertiesToItem(IShellItem item);

        void ApplyPropertiesToItems(nint items);

        void RenameItem(IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string newName, IFileOperationProgressSink? sink);

        void RenameItems(nint items, [MarshalAs(UnmanagedType.LPWStr)] string newName);

        void MoveItem(IShellItem item, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? newName, IFileOperationProgressSink? sink);

        void MoveItems(nint items, IShellItem folder);

        void CopyItem(IShellItem item, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? newName, IFileOperationProgressSink? sink);

        void CopyItems(nint items, IShellItem folder);

        void DeleteItem(IShellItem item, IFileOperationProgressSink? sink);

        void DeleteItems(nint items);

        void NewItem(
            IShellItem folder,
            uint attributes,
            [MarshalAs(UnmanagedType.LPWStr)] string name,
            [MarshalAs(UnmanagedType.LPWStr)] string? template,
            IFileOperationProgressSink? sink);

        [PreserveSig]
        int PerformOperations();
    }

    [ComImport]
    [Guid("04b0f1a7-9490-44bc-96e1-4296a31252e2")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperationProgressSink
    {
        [PreserveSig]
        int StartOperations();

        [PreserveSig]
        int FinishOperations(int result);

        [PreserveSig]
        int PreRenameItem(uint flags, IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string? newName);

        [PreserveSig]
        int PostRenameItem(uint flags, IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string? newName, int result, IShellItem? newlyCreated);

        [PreserveSig]
        int PreMoveItem(uint flags, IShellItem item, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? newName);

        [PreserveSig]
        int PostMoveItem(
            uint flags, IShellItem item, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? newName, int result, IShellItem? newlyCreated);

        [PreserveSig]
        int PreCopyItem(uint flags, IShellItem item, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? newName);

        [PreserveSig]
        int PostCopyItem(
            uint flags, IShellItem item, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? newName, int result, IShellItem? newlyCreated);

        [PreserveSig]
        int PreDeleteItem(uint flags, IShellItem item);

        [PreserveSig]
        int PostDeleteItem(uint flags, IShellItem item, int result, IShellItem? newlyCreated);

        [PreserveSig]
        int PreNewItem(uint flags, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? newName);

        [PreserveSig]
        int PostNewItem(
            uint flags,
            IShellItem folder,
            [MarshalAs(UnmanagedType.LPWStr)] string? newName,
            [MarshalAs(UnmanagedType.LPWStr)] string? template,
            uint attributes,
            int result,
            IShellItem? newItem);

        [PreserveSig]
        int UpdateProgress(uint total, uint soFar);

        [PreserveSig]
        int ResetTimer();

        [PreserveSig]
        int PauseTimer();

        [PreserveSig]
        int ResumeTimer();
    }
}
