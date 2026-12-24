namespace iBackup.Core.Interfaces;

/// <summary>
/// Moves files to the Recycle Bin.
/// </summary>
public interface IRecycleBin
{
    /// <summary>
    /// Moves a file to the Recycle Bin. It never deletes a file for good and never shows a dialog.
    /// </summary>
    /// <returns>False when the file could not be recycled. It is then still in its place.</returns>
    bool TryRecycle(string path);
}
