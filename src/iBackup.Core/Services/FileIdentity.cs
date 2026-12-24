namespace iBackup.Core.Services;

using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

/// <summary>
/// Tells whether two paths lead to the same file or folder. Links, mapped drives, and short names can hide that.
/// </summary>
internal static class FileIdentity
{
    private const uint ShareAll = 0x7; // FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE
    private const uint OpenExisting = 3;
    private const uint AllowFolders = 0x02000000; // FILE_FLAG_BACKUP_SEMANTICS
    private const int FileIdInfoClass = 18;

    /// <summary>
    /// Gets text that is the same for every path and hard link of one file.
    /// </summary>
    /// <exception cref="IOException">The file cannot be opened.</exception>
    public static string GetKey(string path)
    {
        using var handle = Open(path);

        // Without a file number, the resolved path still recognizes links and mapped drives. Such drives have no hard links.
        return GetFileInformationByHandleEx(handle, FileIdInfoClass, out var id, (uint)Marshal.SizeOf<FileIdInfo>())
            && (id.Low | id.High) != 0
                ? $"{id.Volume:X}:{id.High:X}:{id.Low:X}"
                : GetFinalPath(handle).ToUpperInvariant();
    }

    /// <summary>
    /// Gets the path without links, mapped drives, or short names. Parts that do not exist yet are kept as they are.
    /// </summary>
    public static string GetRealPath(string path)
    {
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        for (string? existing = path; !string.IsNullOrEmpty(existing); existing = Path.GetDirectoryName(existing))
        {
            try
            {
                using var handle = Open(existing);
                string rest = Path.GetRelativePath(existing, path);
                string real = GetFinalPath(handle);
                return Path.TrimEndingDirectorySeparator(rest == "." ? real : Path.Combine(real, rest));
            }
            catch (IOException)
            {
                // Try the folder above.
            }
        }

        return path;
    }

    /// <summary>
    /// Returns true when a path is a folder, or lies inside it. Both paths must be written the same way.
    /// </summary>
    public static bool IsInside(string path, string folder)
    {
        folder = Path.TrimEndingDirectorySeparator(folder);
        return path.StartsWith(folder, StringComparison.OrdinalIgnoreCase)
            && (path.Length == folder.Length || Path.EndsInDirectorySeparator(folder) || path[folder.Length] is '\\' or '/');
    }

    private static SafeFileHandle Open(string path)
    {
        var handle = CreateFile(path, 0, ShareAll, 0, OpenExisting, AllowFolders, 0);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new IOException($"Windows could not open {path}.", unchecked((int)0x80070000 | error));
        }

        return handle;
    }

    private static string GetFinalPath(SafeFileHandle handle)
    {
        var text = new StringBuilder(32768);
        if (GetFinalPathNameByHandle(handle, text, (uint)text.Capacity, 0) is 0)
        {
            throw new IOException("Windows could not resolve a path.");
        }

        string path = text.ToString();
        return path.StartsWith(@"\\?\UNC\", StringComparison.Ordinal) ? @"\\" + path[8..]
            : path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..]
            : path;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "CreateFileW", SetLastError = true)]
    private static extern SafeFileHandle CreateFile(
        string path, uint access, uint share, nint security, uint creation, uint flags, nint template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint length, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, out FileIdInfo info, uint size);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdInfo
    {
        public ulong Volume;
        public ulong Low;
        public ulong High;
    }
}
