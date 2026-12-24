namespace iBackup.App.Helpers;

using System.Diagnostics;
using Serilog;
using Windows.Storage.Pickers;
using WinRT.Interop;

/// <summary>
/// File and folder dialogs, and handing paths to Windows.
/// </summary>
public static class FileDialogs
{
    /// <summary>Asks for a folder. Returns null when cancelled.</summary>
    public static async Task<string?> PickFolderAsync()
    {
        var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
        picker.FileTypeFilter.Add("*");
        Attach(picker);
        return (await picker.PickSingleFolderAsync())?.Path;
    }

    /// <summary>Asks for any number of files. Returns nothing when cancelled.</summary>
    public static async Task<IReadOnlyList<string>> PickFilesAsync()
    {
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.PicturesLibrary, ViewMode = PickerViewMode.Thumbnail };
        picker.FileTypeFilter.Add("*");
        Attach(picker);
        return [.. (await picker.PickMultipleFilesAsync()).Select(file => file.Path)];
    }

    /// <summary>Asks for a file to open. Returns null when cancelled.</summary>
    public static async Task<string?> PickFileAsync(string extension)
    {
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
        picker.FileTypeFilter.Add(extension);
        Attach(picker);
        return (await picker.PickSingleFileAsync())?.Path;
    }

    /// <summary>Asks where to save text, and saves it. Returns null when cancelled.</summary>
    public static async Task<string?> SaveTextAsync(string suggestedName, string kind, string extension, string text)
    {
        var picker = new FileSavePicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary, SuggestedFileName = suggestedName };
        picker.FileTypeChoices.Add(kind, [extension]);
        Attach(picker);
        var file = await picker.PickSaveFileAsync();
        if (file == null)
        {
            return null;
        }

        // The byte order mark makes Excel read names with accents correctly.
        await File.WriteAllTextAsync(file.Path, text, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: extension == ".csv"));
        return file.Path;
    }

    /// <summary>Opens a file or folder. Returns false when it is missing or Windows cannot open it.</summary>
    public static bool Open(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path))
        {
            return false;
        }

        return Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }

    /// <summary>Shows a file selected in File Explorer.</summary>
    public static bool ShowInFolder(string path) =>
        File.Exists(path) && Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\""));

    private static bool Start(ProcessStartInfo info)
    {
        try
        {
            Process.Start(info)?.Dispose();
            return true;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Windows could not open an item.");
            return false;
        }
    }

    private static void Attach(object picker)
    {
        if (App.MainWindow is { } window)
        {
            InitializeWithWindow.Initialize(picker, WindowHelper.GetWindowHandle(window));
        }
    }
}
