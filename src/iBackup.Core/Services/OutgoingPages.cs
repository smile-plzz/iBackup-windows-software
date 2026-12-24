namespace iBackup.Core.Services;

using System.Security.Cryptography;
using iBackup.Core.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;
using SameSiteMode = Microsoft.AspNetCore.Http.SameSiteMode;

/// <summary>
/// The part of the Wi-Fi server that lets a paired phone list and fetch queued files.
/// </summary>
/// <param name="files">The queue.</param>
/// <param name="findOneTapUrl">Returns the HTTPS address, or an empty text while one-tap saving is off.</param>
internal sealed class OutgoingPages(OutgoingFiles files, Func<string> findOneTapUrl)
{
    private const string MediaPath = "/media";

    // Images and download links cannot send the pairing key as a header, so they use this cookie instead. It holds its own
    // secret and opens nothing but queued files: browsers send cookies to every port of a host, and by themselves.
    private readonly string _ticket = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    /// <summary>
    /// Checks whether the cookie allows this request. Everything except reading a queued file needs the pairing key.
    /// </summary>
    public bool Allows(HttpContext context) =>
        (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method))
        && context.Request.Path.StartsWithSegments(MediaPath)
        && PairingGuard.Matches(context.Request.Cookies[CookieName(context)], _ticket);

    /// <summary>
    /// Adds the routes.
    /// </summary>
    public void Map(WebApplication app)
    {
        app.MapGet("/api/items", ListAsync);
        app.MapMethods(MediaPath + "/{id}", ["GET", "HEAD"], SendAsync);
        app.MapGet(MediaPath + "/{id}/thumbnail", SendThumbnailAsync);
    }

    // A plain page may not replace a cookie that a secure page set, so each has its own name.
    private static string CookieName(HttpContext context) => context.Request.IsHttps ? "ibackup-media-s" : "ibackup-media";

    private Task ListAsync(HttpContext context)
    {
        context.Response.Cookies.Append(CookieName(context), _ticket, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            Secure = context.Request.IsHttps,
            Path = MediaPath
        });

        var items = files.Files.Where(file => file.Rejection == null).Select(file => new
        {
            id = file.Id,
            name = file.Name,
            size = file.Size,
            type = file.ContentType,
            modified = new DateTimeOffset(file.Modified).ToUnixTimeMilliseconds(),
            problem = file.FindProblem()
        });
        return context.Response.WriteAsJsonAsync(new { oneTap = findOneTapUrl(), items });
    }

    private async Task SendAsync(HttpContext context, string id)
    {
        if (await FindAsync(context, id) is not { } file)
        {
            return;
        }

        FileStream stream;
        try
        {
            stream = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, useAsync: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await FailAsync(context, StatusCodes.Status409Conflict, "The PC cannot read this file. Another program may be using it.");
            return;
        }

        bool isDownload = context.Request.Query.ContainsKey("download");
        var disposition = new ContentDispositionHeaderValue(isDownload ? "attachment" : "inline");
        disposition.SetHttpFileName(file.Name);
        context.Response.Headers.ContentDisposition = disposition.ToString();

        // Handles HEAD and Range, which Safari needs for video, and copies in small blocks. It also closes the stream.
        await Results.Stream(
            stream,
            file.ContentType,
            lastModified: new DateTimeOffset(file.Modified),
            entityTag: new EntityTagHeaderValue($"\"{file.Id}\""),
            enableRangeProcessing: true).ExecuteAsync(context);

        if (HttpMethods.IsGet(context.Request.Method) && !context.RequestAborted.IsCancellationRequested)
        {
            var range = context.Response.GetTypedHeaders().ContentRange;
            switch (context.Response.StatusCode)
            {
                case StatusCodes.Status200OK:
                    files.Deliver(file, 0, file.Size, isDownload);
                    break;
                case StatusCodes.Status206PartialContent when range is { From: { } from, To: { } to }:
                    files.Deliver(file, from, to + 1, isDownload);
                    break;
            }
        }
    }

    private async Task SendThumbnailAsync(HttpContext context, string id)
    {
        if (await FindAsync(context, id) is not { } file)
        {
            return;
        }

        if (await FileThumbnail.ReadAsync(file.Path) is not { } picture)
        {
            await FailAsync(context, StatusCodes.Status404NotFound, "No preview.");
            return;
        }

        context.Response.ContentType = picture.ContentType;
        context.Response.ContentLength = picture.Data.Length;
        await context.Response.Body.WriteAsync(picture.Data, context.RequestAborted);
    }

    private async Task<OutgoingFile?> FindAsync(HttpContext context, string id)
    {
        if (files.Find(id) is not { } file)
        {
            await FailAsync(context, StatusCodes.Status404NotFound, "The PC no longer offers this file.");
            return null;
        }

        if (file.FindProblem() is { } problem)
        {
            await FailAsync(context, StatusCodes.Status409Conflict, problem);
            return null;
        }

        return file;
    }

    // Plain text, because the browser shows it as is when a download link fails.
    private static Task FailAsync(HttpContext context, int status, string message)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "text/plain; charset=utf-8";
        return context.Response.WriteAsync(message);
    }
}
