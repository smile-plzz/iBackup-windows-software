namespace iBackup.Core.Services;

using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using iBackup.Core.Exceptions;
using iBackup.Core.Interfaces;
using iBackup.Core.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;
using QRCoder;
using ListenOptions = Microsoft.AspNetCore.Server.Kestrel.Core.ListenOptions;

/// <summary>
/// Wi-Fi pages for sending photos to this PC and getting files from it, hosted with Kestrel so it works without admin rights.
/// </summary>
public sealed partial class LocalWirelessServer : ILocalWirelessServer
{
    private const string KeyHeader = "X-iBackup-Key";
    private const string ReceivePath = "/get";
    private const string UploadPath = "/api/upload";
    private const int SignatureBlock = 64 * 1024;

    /// <summary>Only uploads send more than a PIN.</summary>
    private const int MaxRequestBytes = 1024;
    private const long ReservedBytes = 200L * 1024 * 1024;
    private static readonly TimeSpan IdleLimit = TimeSpan.FromSeconds(60);

    // These hold no secrets. Every other address needs pairing.
    private static readonly Dictionary<string, (string Type, Lazy<byte[]> Content)> Pages = new()
    {
        ["/"] = ("text/html", new(() => ReadResource("companion.html"))),
        [ReceivePath] = ("text/html", new(() => ReadResource("receive.html"))),
        ["/page.css"] = ("text/css", new(() => ReadResource("page.css"))),
        ["/page.js"] = ("text/javascript", new(() => ReadResource("page.js")))
    };

    private readonly IManifestRepository _repository;
    private readonly BackupStore _store;
    private readonly ILogger<LocalWirelessServer> _logger;
    private readonly SemaphoreSlim _stateGate = new(1, 1);
    private readonly SemaphoreSlim _transferGate = new(1, 1);
    private readonly ConcurrentDictionary<string, Transfer> _transfers = new();

    /// <summary>Fingerprints of files that were compared before, or are being read. Reading a long video for every question would take too long.</summary>
    private readonly Dictionary<string, (long Size, DateTime Written, Task<string> Hash)> _hashes = new(StringComparer.OrdinalIgnoreCase);

    private volatile Running? _running;

    /// <summary>Gets or sets how a file is read for its fingerprint, so a test can make it slow.</summary>
    internal Func<string, CancellationToken, Task<string>> ComputeHash { get; set; } = BackupEngine.ComputeFileHashAsync;

    /// <summary>
    /// Initializes a new instance of the <see cref="LocalWirelessServer"/> class.
    /// </summary>
    public LocalWirelessServer(IManifestRepository repository, BackupStore store, ILogger<LocalWirelessServer> logger)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc/>
    public event EventHandler? StateChanged;

    /// <inheritdoc/>
    public event EventHandler<string>? DevicePaired;

    /// <inheritdoc/>
    public event EventHandler<WirelessProgress>? UploadProgress;

    /// <inheritdoc/>
    public event EventHandler<WirelessResult>? FileProcessed;

    /// <inheritdoc/>
    public event EventHandler<BackupSession>? TransferCompleted;

    /// <inheritdoc/>
    public bool IsRunning => _running != null;

    /// <inheritdoc/>
    public string Pin => _running?.Pin ?? string.Empty;

    /// <inheritdoc/>
    public string Url => _running?.Url ?? string.Empty;

    /// <inheritdoc/>
    public string PairingUrl => _running is { } running ? $"{running.Url}/?k={running.Key}" : string.Empty;

    /// <inheritdoc/>
    public OutgoingFiles Outgoing { get; } = new();

    /// <inheritdoc/>
    public string ReceiveUrl => _running is { } running ? running.Url + ReceivePath : string.Empty;

    /// <inheritdoc/>
    public string OneTapUrl => _running?.OneTap?.Url ?? string.Empty;

    /// <inheritdoc/>
    public async Task StartAsync(WirelessOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.DestinationPath);

        await _stateGate.WaitAsync(ct);
        try
        {
            if (_running != null)
            {
                return;
            }

            string host = "127.0.0.1";
            if (!options.LoopbackOnly)
            {
                host = LocalNetwork.FindAddress()
                    ?? throw new IOException("This PC is not connected to a network. Connect it to the same Wi-Fi as your iPhone.");
            }

            BackupFolder.Prepare(options.DestinationPath);
            string key = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            string pin = options.Pin ?? PairingGuard.CreatePin();
            var guard = new PairingGuard(pin);
            var outgoing = new OutgoingPages(Outgoing, () => OneTapUrl);
            WebApplication BuildSite(int sitePort, X509Certificate2? certificate) => Build(options, sitePort, certificate, key, guard, outgoing);
            var app = BuildSite(options.Port, null);

            try
            {
                await app.StartAsync(ct);
            }
            catch (Exception ex)
            {
                await app.DisposeAsync();
                _logger.LogError(ex, "Wi-Fi backup could not start on port {Port}.", options.Port);
                throw new IOException($"Port {options.Port} is not available. Choose another port in Settings, under Wi-Fi transfer.", ex);
            }

            int port = ReadPort(app);
            var stopping = new CancellationTokenSource();
            _running = new Running(app, host, $"http://{host}:{port}", key, pin, stopping, BuildSite);
            _ = CloseIdleTransfersAsync(stopping.Token);
            _logger.LogInformation("Wi-Fi backup is available on port {Port}.", port);
        }
        finally
        {
            _stateGate.Release();
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <inheritdoc/>
    public async Task StopAsync()
    {
        await _stateGate.WaitAsync();
        try
        {
            if (_running is not { } running)
            {
                return;
            }

            _running = null;
            await running.Stopping.CancelAsync();
            await CloseAsync(running.App);
            if (running.OneTap is { } oneTap)
            {
                await CloseAsync(oneTap);
            }

            running.Stopping.Dispose();
            foreach (string client in _transfers.Keys)
            {
                await FinishTransferAsync(client);
            }

            _logger.LogInformation("Wi-Fi backup stopped.");
        }
        finally
        {
            _stateGate.Release();
        }

        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <inheritdoc/>
    public async Task StartOneTapAsync(int port, string certificateFolder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(certificateFolder);
        await _stateGate.WaitAsync();
        try
        {
            if (_running is not { OneTap: null } running)
            {
                return;
            }

            X509Certificate2? certificate = null;
            WebApplication? app = null;
            try
            {
                certificate = await LocalCertificate.GetAsync(certificateFolder, IPAddress.Parse(running.Host), DateTimeOffset.Now);
                app = running.BuildSite(port, certificate);
                await app.StartAsync();
                _running = running with { OneTap = new OneTapSite(app, $"https://{running.Host}:{ReadPort(app)}", certificate) };
            }
            catch (Exception ex)
            {
                if (app != null)
                {
                    await app.DisposeAsync();
                }

                certificate?.Dispose();
                _logger.LogError(ex, "One-tap saving could not start on port {Port}.", port);
                throw new IOException($"One-tap saving could not start. Port {port} may be in use. The other ways to save still work.", ex);
            }
        }
        finally
        {
            _stateGate.Release();
        }
    }

    /// <inheritdoc/>
    public async Task StopOneTapAsync()
    {
        await _stateGate.WaitAsync();
        try
        {
            if (_running is { OneTap: { } oneTap } running)
            {
                _running = running with { OneTap = null };
                await CloseAsync(oneTap);
            }
        }
        finally
        {
            _stateGate.Release();
        }
    }

    /// <inheritdoc/>
    public byte[] CreateQrCode(bool forReceiving = false)
    {
        if (_running is not { } running)
        {
            return [];
        }

        string address = forReceiving ? $"{running.Url}{ReceivePath}?k={running.Key}" : PairingUrl;
        using var data = QRCodeGenerator.GenerateQrCode(address, QRCodeGenerator.ECCLevel.M);
        using var code = new PngByteQRCode(data);
        return code.GetGraphic(12);
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync() => await StopAsync();

    /// <summary>
    /// Fingerprints the start and end of a file. The phone computes the same value to spot files it already sent.
    /// </summary>
    internal static async Task<string> ComputeSignatureAsync(string path)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        uint hash = 2166136261;
        byte[] buffer = new byte[SignatureBlock];

        async Task AddAsync(long offset)
        {
            stream.Position = offset;
            int read = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false);
            for (int i = 0; i < read; i++)
            {
                hash = unchecked((hash ^ buffer[i]) * 16777619);
            }
        }

        await AddAsync(0);
        await AddAsync(Math.Max(0, stream.Length - SignatureBlock));
        return hash.ToString("x8", CultureInfo.InvariantCulture);
    }

    private static int ReadPort(WebApplication app) => new Uri(app.Urls.First().Replace("[::]", "localhost", StringComparison.Ordinal)).Port;

    private static async Task CloseAsync(WebApplication app)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await app.StopAsync(limit.Token);
        await app.DisposeAsync();
    }

    private static async Task CloseAsync(OneTapSite site)
    {
        await CloseAsync(site.App);
        site.Certificate.Dispose();
    }

    private WebApplication Build(
        WirelessOptions options, int port, X509Certificate2? certificate, string key, PairingGuard guard, OutgoingPages outgoing)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [], ContentRootPath = AppContext.BaseDirectory });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            kestrel.Limits.MaxRequestBodySize = MaxRequestBytes;
            void Configure(ListenOptions listen)
            {
                if (certificate != null)
                {
                    listen.UseHttps(certificate);
                }
            }

            if (options.LoopbackOnly)
            {
                kestrel.Listen(IPAddress.Loopback, port, Configure);
            }
            else
            {
                kestrel.ListenAnyIP(port, Configure);
            }
        });
        builder.WebHost.UseKestrelHttpsConfiguration();

        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers["X-Frame-Options"] = "DENY";
            context.Response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";

            string path = context.Request.Path;
            bool isOpen = path == "/api/pair" || Pages.ContainsKey(path);
            if (!isOpen && !PairingGuard.Matches(context.Request.Headers[KeyHeader], key) && !outgoing.Allows(context))
            {
                await FailAsync(context, StatusCodes.Status401Unauthorized, "Pair this device again.");
                return;
            }

            if (path != UploadPath && context.Request.ContentLength > MaxRequestBytes)
            {
                await FailAsync(context, StatusCodes.Status413PayloadTooLarge, "The request is too large.");
                return;
            }

            try
            {
                await next(context);
            }
            catch (BadHttpRequestException ex) when (!context.Response.HasStarted && !context.RequestAborted.IsCancellationRequested)
            {
                await FailAsync(context, ex.StatusCode, "The request is not valid.");
            }
            catch (Exception ex) when (!context.Response.HasStarted && !context.RequestAborted.IsCancellationRequested)
            {
                _logger.LogError(ex, "A Wi-Fi backup request failed.");
                await FailAsync(context, StatusCodes.Status500InternalServerError, "The PC could not handle this request.");
            }
        });

        foreach (var (path, page) in Pages)
        {
            app.MapGet(path, async (HttpContext context) =>
            {
                context.Response.ContentType = page.Type + "; charset=utf-8";
                await context.Response.Body.WriteAsync(page.Content.Value, context.RequestAborted);
            });
        }

        outgoing.Map(app);
        app.MapPost("/api/pair", (HttpContext context) => PairAsync(context, guard, key));
        app.MapGet("/api/status", (HttpContext context) =>
        {
            DevicePaired?.Invoke(this, DescribeDevice(context));
            return context.Response.WriteAsJsonAsync(new { ready = true });
        });
        app.MapGet("/api/check", CheckAsync);
        app.MapPost(UploadPath, (HttpContext context) => UploadAsync(context, options));
        app.MapPost("/api/finish", async (HttpContext context) =>
        {
            if (ReadClient(context) is { } client)
            {
                await FinishTransferAsync(client);
            }

            await context.Response.WriteAsJsonAsync(new { done = true });
        });
        return app;
    }

    private static async Task PairAsync(HttpContext context, PairingGuard guard, string key)
    {
        var body = await context.Request.ReadFromJsonAsync<PairRequest>(context.RequestAborted);
        switch (guard.Try(context.Connection.RemoteIpAddress?.ToString() ?? "unknown", body?.Pin))
        {
            case PairingGuard.Result.Accepted:
                await context.Response.WriteAsJsonAsync(new { key });
                break;
            case PairingGuard.Result.Locked:
                await FailAsync(context, StatusCodes.Status429TooManyRequests, "Too many wrong PINs. Wait five minutes, or scan the QR code.");
                break;
            case PairingGuard.Result.Stopped:
                await FailAsync(
                    context, StatusCodes.Status429TooManyRequests, "Too many wrong PINs. Scan the QR code, or turn Wi-Fi transfer on the PC off and on again.");
                break;
            default:
                await FailAsync(context, StatusCodes.Status403Forbidden, "That PIN is not right.");
                break;
        }
    }

    private async Task CheckAsync(HttpContext context)
    {
        string name = CleanFileName(context.Request.Query["name"]);
        string signature = context.Request.Query["sig"].ToString();
        bool exists = false;
        if (long.TryParse(context.Request.Query["size"], CultureInfo.InvariantCulture, out long size) && size > 0)
        {
            foreach (var match in await _repository.FindByNameAndSizeAsync(name, size))
            {
                if (await IsIntactAsync(match, signature, context.RequestAborted))
                {
                    exists = true;
                    break;
                }
            }
        }

        if (exists && ReadClient(context) is { } client)
        {
            var transfer = await GetTransferAsync(client, context);
            transfer.Count(session => session.SkippedFiles++);
            FileProcessed?.Invoke(this, new WirelessResult(name, WirelessOutcome.Duplicate));
        }

        await context.Response.WriteAsJsonAsync(new { exists });
    }

    /// <summary>
    /// Compares a saved file with what the phone sent about it, and with its own record. The phone looks only at the start and
    /// the end, so damage in between shows only in the recorded fingerprint. Without one, the phone sends the file again,
    /// and the usual comparison keeps it once.
    /// </summary>
    private async Task<bool> IsIntactAsync(BackupFileRecord saved, string signature, CancellationToken ct)
    {
        try
        {
            var file = new FileInfo(saved.DestPath);
            if (saved.Sha256Hash == null || !file.Exists || file.Length != saved.FileSize || await ComputeSignatureAsync(saved.DestPath) != signature)
            {
                return false;
            }

            return await GetHashAsync(file).WaitAsync(ct) == saved.Sha256Hash;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not compare {Path} with the phone.", saved.DestPath);
            return false;
        }
    }

    /// <summary>
    /// Reads a file once for all requests. It goes on when a phone stops waiting, so the next question finds the answer.
    /// </summary>
    private Task<string> GetHashAsync(FileInfo file)
    {
        lock (_hashes)
        {
            if (!_hashes.TryGetValue(file.FullName, out var known)
                || known.Size != file.Length || known.Written != file.LastWriteTimeUtc || known.Hash.IsFaulted || known.Hash.IsCanceled)
            {
                var stopping = _running?.Stopping.Token ?? new CancellationToken(canceled: true);
                known = (file.Length, file.LastWriteTimeUtc, Task.Run(() => ComputeHash(file.FullName, stopping), stopping));
                _hashes[file.FullName] = known;
            }

            return known.Hash;
        }
    }

    private async Task UploadAsync(HttpContext context, WirelessOptions options)
    {
        // The size is checked while the file arrives.
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
        {
            limit.MaxRequestBodySize = null;
        }

        string name = CleanFileName(context.Request.Query["name"]);
        if (ReadClient(context) is not { } client
            || !long.TryParse(context.Request.Query["size"], CultureInfo.InvariantCulture, out long size)
            || size <= 0)
        {
            await FailAsync(context, StatusCodes.Status400BadRequest, "The request is incomplete.");
            return;
        }

        if (!MediaTypeHelper.IsMediaFile(name))
        {
            await FailAsync(context, StatusCodes.Status415UnsupportedMediaType, "Only photos and videos can be backed up.");
            return;
        }

        var transfer = await GetTransferAsync(client, context);
        transfer.Begin();
        WirelessResult result;
        try
        {
            result = await ReceiveAsync(context, options, transfer, client, name, size);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException or BadHttpRequestException)
        {
            bool dropped = context.RequestAborted.IsCancellationRequested || ex is BadHttpRequestException;
            string message = dropped ? "The connection was lost before the file arrived." : ex.Message;
            _logger.LogWarning(ex, "Wi-Fi upload of {File} failed.", name);
            transfer.Count(session => session.FailedFiles++);
            result = new WirelessResult(name, WirelessOutcome.Failed, Error: message);
            FileProcessed?.Invoke(this, result);
            if (!context.RequestAborted.IsCancellationRequested)
            {
                int status = ex is InsufficientSpaceException ? StatusCodes.Status507InsufficientStorage : StatusCodes.Status500InternalServerError;
                await FailAsync(context, status, message);
            }

            return;
        }
        finally
        {
            transfer.End();
        }

        FileProcessed?.Invoke(this, result);
        await context.Response.WriteAsJsonAsync(new { saved = result.Outcome == WirelessOutcome.Saved });
    }

    private async Task<WirelessResult> ReceiveAsync(HttpContext context, WirelessOptions options, Transfer transfer, string client, string name, long size)
    {
        if (BackupEngine.GetFreeSpace(options.DestinationPath) is { } free && free - ReservedBytes < size)
        {
            throw new InsufficientSpaceException("The backup drive is full.");
        }

        DateTime captured = ReadDate(context.Request.Query["modified"]);
        var file = new ScannedFile($"wifi://{Guid.NewGuid():N}/{name}", name, size, captured, null, MediaTypeHelper.DetermineMediaType(name));
        string destination = PathPattern.Build(
            options.DestinationPath, options.Rules.EffectiveFolderPattern, options.Rules.FileNamePattern, transfer.Session.DeviceName, file);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        string partial = BackupStore.GetReceivePath(destination);

        try
        {
            string hash = await SaveBodyAsync(context, partial, name, size);
            if (options.Rules.KeepOriginalDates)
            {
                File.SetLastWriteTime(partial, captured);
            }

            var record = new BackupFileRecord
            {
                DeviceUdid = transfer.Session.DeviceUdid,
                SourcePath = file.SourcePath,
                FileName = name,
                FileSize = size,
                SourceSize = size,
                CreationDate = captured,
                Sha256Hash = hash,
                MediaType = file.MediaType,
                BackupDate = DateTime.UtcNow,
                SessionId = transfer.Session.Id
            };
            var outcome = await _store.SaveAsync(partial, destination, record, alwaysHash: true, context.RequestAborted);
            transfer.Count(session => session.Count(outcome, size));
            return new WirelessResult(
                name, outcome == StoreOutcome.Identical ? WirelessOutcome.Duplicate : WirelessOutcome.Saved, record.DestPath);
        }
        finally
        {
            File.Delete(partial);
        }
    }

    private async Task<string> SaveBodyAsync(HttpContext context, string path, string name, long size)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, useAsync: true);
        byte[] buffer = new byte[128 * 1024];
        long received = 0;
        long lastReport = 0;
        int read;
        while ((read = await context.Request.Body.ReadAsync(buffer, context.RequestAborted)) > 0)
        {
            received += read;
            if (received > size)
            {
                throw new IOException("The phone sent more data than expected.");
            }

            hash.AppendData(buffer, 0, read);
            await output.WriteAsync(buffer.AsMemory(0, read), context.RequestAborted);
            if (Environment.TickCount64 - lastReport > 150)
            {
                lastReport = Environment.TickCount64;
                UploadProgress?.Invoke(this, new WirelessProgress(name, received, size));
            }
        }

        if (received != size)
        {
            throw new IOException("The file arrived incomplete.");
        }

        // The record, and the answer that the file is saved, must not come before the data is really on the drive.
        output.Flush(flushToDisk: true);

        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    private async Task<Transfer> GetTransferAsync(string client, HttpContext context)
    {
        await _transferGate.WaitAsync();
        try
        {
            if (!_transfers.TryGetValue(client, out var transfer))
            {
                transfer = new Transfer(await _repository.CreateSessionAsync($"wifi:{client}", DescribeDevice(context)));
                _transfers[client] = transfer;
            }

            return transfer;
        }
        finally
        {
            _transferGate.Release();
        }
    }

    private async Task FinishTransferAsync(string client)
    {
        if (!_transfers.TryRemove(client, out var transfer))
        {
            return;
        }

        var session = transfer.Session;
        session.TotalFiles = session.NewFiles + session.SkippedFiles + session.FailedFiles;
        session.Status = session.FailedFiles == 0
            ? BackupStatus.Complete
            : session.NewFiles + session.SkippedFiles > 0 ? BackupStatus.Partial : BackupStatus.Failed;
        session.CompletedAt = DateTime.UtcNow;
        await _repository.CompleteSessionAsync(session);
        TransferCompleted?.Invoke(this, session);
    }

    private async Task CloseIdleTransfersAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        try
        {
            while (await timer.WaitForNextTickAsync(token))
            {
                foreach (var (client, _) in _transfers.Where(pair => pair.Value.IsIdle(IdleLimit)))
                {
                    try
                    {
                        await FinishTransferAsync(client);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Could not close an idle Wi-Fi transfer.");
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The server stopped.
        }
    }

    private static Task FailAsync(HttpContext context, int status, string message)
    {
        // A refused request can have a body that nobody reads. The connection then ends, and a client that is not told
        // would send its next request into it. HTTP/2 has no such header, and ends only the one request.
        if (HttpProtocol.IsHttp11(context.Request.Protocol))
        {
            context.Response.Headers.Connection = "close";
        }

        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(new { error = message });
    }

    private static string CleanFileName(string? value)
    {
        string name = (value ?? string.Empty).Split('/', '\\')[^1];
        string stem = PathPattern.CleanSegment(Path.GetFileNameWithoutExtension(name));
        string extension = PathPattern.CleanSegment(Path.GetExtension(name));
        return (stem.Length == 0 ? "photo" : stem) + extension;
    }

    private static string? ReadClient(HttpContext context)
    {
        string client = context.Request.Query["client"].ToString();
        return ClientRegex().IsMatch(client) ? client : null;
    }

    private static string DescribeDevice(HttpContext context)
    {
        string agent = context.Request.Headers.UserAgent.ToString();
        string kind = agent.Contains("iPhone", StringComparison.Ordinal) ? "iPhone"
            : agent.Contains("iPad", StringComparison.Ordinal) || agent.Contains("Macintosh", StringComparison.Ordinal) ? "iPad"
            : agent.Contains("Android", StringComparison.Ordinal) ? "Android"
            : "Browser";
        return $"{kind} (Wi-Fi)";
    }

    private static DateTime ReadDate(string? milliseconds)
    {
        if (long.TryParse(milliseconds, CultureInfo.InvariantCulture, out long value)
            && value > 0
            && value < DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeMilliseconds())
        {
            var date = DateTimeOffset.FromUnixTimeMilliseconds(value).LocalDateTime;
            if (date.Year > 1980)
            {
                return date;
            }
        }

        return DateTime.Now;
    }

    private static byte[] ReadResource(string name)
    {
        using var stream = typeof(LocalWirelessServer).Assembly.GetManifestResourceStream("iBackup.Core.Web." + name)
            ?? throw new InvalidOperationException("The Wi-Fi backup page is missing from this build.");
        using var content = new MemoryStream();
        stream.CopyTo(content);
        return content.ToArray();
    }

    [GeneratedRegex("^[a-z0-9]{8,32}$")]
    private static partial Regex ClientRegex();

    private sealed record PairRequest(string? Pin);

    private sealed record Running(
        WebApplication App,
        string Host,
        string Url,
        string Key,
        string Pin,
        CancellationTokenSource Stopping,
        Func<int, X509Certificate2?, WebApplication> BuildSite,
        OneTapSite? OneTap = null);

    /// <summary>
    /// The same pages over HTTPS, which Safari requires before a page may open the share sheet with files.
    /// </summary>
    private sealed record OneTapSite(WebApplication App, string Url, X509Certificate2 Certificate);

    /// <summary>
    /// A group of files sent by one device, shown as one entry in History.
    /// </summary>
    private sealed class Transfer(BackupSession session)
    {
        private int _active;
        private long _lastActivity = Environment.TickCount64;

        public BackupSession Session { get; } = session;

        public void Begin()
        {
            Interlocked.Increment(ref _active);
            Touch();
        }

        public void End()
        {
            Interlocked.Decrement(ref _active);
            Touch();
        }

        public void Count(Action<BackupSession> change)
        {
            lock (Session)
            {
                change(Session);
            }

            Touch();
        }

        public bool IsIdle(TimeSpan limit) =>
            Volatile.Read(ref _active) == 0 && Environment.TickCount64 - Interlocked.Read(ref _lastActivity) > limit.TotalMilliseconds;

        private void Touch() => Interlocked.Exchange(ref _lastActivity, Environment.TickCount64);
    }
}
