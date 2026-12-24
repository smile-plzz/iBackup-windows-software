namespace iBackup.App.Helpers;

using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;

/// <summary>
/// Turns image files held in memory into pictures for the screen.
/// </summary>
public static class Picture
{
    /// <summary>Decodes an image. Call this on the UI thread.</summary>
    public static async Task<BitmapImage> FromBytesAsync(byte[] data)
    {
        using var stream = new InMemoryRandomAccessStream();
        await stream.WriteAsync(data.AsBuffer());
        stream.Seek(0);
        var image = new BitmapImage();
        await image.SetSourceAsync(stream);
        return image;
    }
}
