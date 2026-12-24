namespace iBackup.Core.Services;

using Windows.Storage;
using Windows.Storage.FileProperties;

/// <summary>
/// Reads the small picture that File Explorer shows for a photo or video.
/// </summary>
public static class FileThumbnail
{
    private const uint Size = 240;

    /// <summary>
    /// Returns the picture and its MIME type, or null when Windows has none.
    /// </summary>
    public static async Task<(byte[] Data, string ContentType)?> ReadAsync(string path)
    {
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(path);
            using var source = await file.GetThumbnailAsync(ThumbnailMode.SingleItem, Size);

            // Without a codec, Windows offers a generic icon that says nothing about the file.
            if (source is not { Size: > 0, Type: ThumbnailType.Image })
            {
                return null;
            }

            using var data = new MemoryStream();
            await source.AsStreamForRead().CopyToAsync(data);
            return (data.ToArray(), source.ContentType);
        }
        catch (Exception)
        {
            // Windows reports many different errors here, and a missing picture is never a reason to fail.
            return null;
        }
    }
}
