namespace iBackup.Core.Services;

using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using iBackup.Core.Exceptions;
using iBackup.Core.Interfaces;
using iBackup.Core.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using QRCoder;

/// <summary>
/// Wi-Fi backup page, hosted with Kestrel so it works without admin rights.
/// </summary>
public sealed partial class LocalWirelessServer : ILocalWirelessServer
{
    private const string KeyHeader = "X-iBackup-Key";
    private const int SignatureBlock = 64 * 1024;
    private const long ReservedBytes = 200L * 1024 * 1024;
    private static readonly TimeSpan IdleLimit = TimeSpan.FromSeconds(60);
    private static readonly Lazy<string> Page = new(ReadPage);

    private readonly IManifestRepository _repository;
    private readonly ILogger<LocalWirelessServer> _logger;
    private readonly SemaphoreSlim _stateGate = new(1, 1);
    private readonly SemaphoreSlim _transferGate = new(1, 1);
    private readonly ConcurrentDictionary<string, Transfer> _transfers = new();

    private volatile Running? _running;

    /// <summary>
    /// Initializes a new instance of the <see cref="LocalWirelessServer"/> class.
    /// </summary>
    public LocalWirelessServer(IManifestRepository repository, ILogger<LocalWirelessServer> logger)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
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

            Directory.CreateDirectory(options.DestinationPath);
            string key = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            string pin = options.Pin ?? PairingGuard.CreatePin();
            var app = Build(options, key, new PairingGuard(pin));

            try
            {
                await app.StartAsync(ct);
            }
            catch (Exception ex)
            {
                await app.DisposeAsync();
                _logger.LogError(ex, "Wi-Fi backup could not start on port {Port}.", options.Port);
                throw new IOException($"Port {options.Port} is not available. Choose another port in Settings, under Wi-Fi backup.", ex);
            }

            int port = new Uri(app.Urls.First().Replace("[::]", "localhost", StringComparison.Ordinal)).Port;
            var stopping = new CancellationTokenSource();
            _running = new Running(app, $"http://{host}:{port}", key, pin, stopping);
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
            using (var limit = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
            {
                await running.App.StopAsync(limit.Token);
            }

            await running.App.DisposeAsync();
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
    public byte[] CreateQrCode()
    {
        if (!IsRunning)
        {
            return [];
        }

        using var data = QRCodeGenerator.GenerateQrCode(PairingUrl, QRCodeGenerator.ECCLevel.M);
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

    private WebApplication Build(WirelessOptions options, string key, PairingGuard guard)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [], ContentRootPath = AppContext.BaseDirectory });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            kestrel.Limits.MaxRequestBodySize = null;
            if (options.LoopbackOnly)
            {
                kestrel.Listen(IPAddress.Loopback, options.Port);
            }
            else
            {
                kestrel.ListenAnyIP(options.Port);
            }
        });

        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers["X-Frame-Options"] = "DENY";

            string path = context.Request.Path;
            bool isOpen = path is "/" or "/api/pair";
            if (!isOpen && !PairingGuard.Matches(context.Request.Headers[KeyHeader], key))
            {
                await FailAsync(context, StatusCodes.Status401Unauthorized, "Pair this device again.");
                return;
            }

            try
            {
                await next(context);
            }
            catch (Exception ex) when (!context.Response.HasStarted && !context.RequestAborted.IsCancellationRequested)
            {
                _logger.LogError(ex, "A Wi-Fi backup request failed.");
                await FailAsync(context, StatusCodes.Status500InternalServerError, "The PC could not handle this request.");
            }
        });

        app.MapGet("/", (HttpContext context) =>
        {
            context.Response.ContentType = "text/html; charset=utf-8";
            return context.Response.WriteAsync(Page.Value);
        });
        app.MapPost("/api/pair", (HttpContext context) => PairAsync(context, guard, key));
        app.MapGet("/api/status", (HttpContext context) =>
        {
            DevicePaired?.Invoke(this, DescribeDevice(context));
            return context.Response.WriteAsJsonAsync(new { ready = true });
        });
        app.MapGet("/api/check", CheckAsync);
        app.MapPost("/api/upload", (HttpContext context) => UploadAsync(context, options));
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
                if (File.Exists(match.DestPath)
                    && new FileInfo(match.DestPath).Length == size
                    && await ComputeSignatureAsync(match.DestPath) == signature)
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

    private async Task UploadAsync(HttpContext context, WirelessOptions options)
    {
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
        string partial = $"{destination}.{Guid.NewGuid():N}.partial";

        try
        {
            string hash = await SaveBodyAsync(context, partial, name, size);
            if (await _repository.FindByHashAsync(hash) is { } existing)
            {
                transfer.Count(session => session.SkippedFiles++);
                return new WirelessResult(name, WirelessOutcome.Duplicate, existing.DestPath);
            }

            if (options.Rules.KeepOriginalDates)
            {
                File.SetLastWriteTime(partial, captured);
            }

            destination = MoveToFreeName(partial, destination);
            try
            {
                await _repository.RecordBackupAsync(new BackupFileRecord
                {
                    DeviceUdid = transfer.Session.DeviceUdid,
                    SourcePath = file.SourcePath,
                    DestPath = destination,
                    FileName = name,
                    FileSize = size,
                    SourceSize = size,
                    CreationDate = captured,
                    Sha256Hash = hash,
                    MediaType = file.MediaType,
                    BackupDate = DateTime.UtcNow,
                    SessionId = transfer.Session.Id
                });
            }
            catch
            {
                // The phone is told that this file failed, so do not leave an untracked copy behind.
                File.Delete(destination);
                throw;
            }

            transfer.Count(session =>
            {
                session.NewFiles++;
                session.TotalBytes += size;
            });
            return new WirelessResult(name, WirelessOutcome.Saved, destination);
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

        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    private static string MoveToFreeName(string partial, string destination)
    {
        while (true)
        {
            string candidate = BackupEngine.ResolveAvailableDestinationPath(destination);
            try
            {
                File.Move(partial, candidate, overwrite: false);
                return candidate;
            }
            catch (IOException) when (File.Exists(candidate) && File.Exists(partial))
            {
                // Another upload took the name first. Look for the next free one.
            }
        }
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

    private static string ReadPage()
    {
        using var stream = typeof(LocalWirelessServer).Assembly.GetManifestResourceStream("iBackup.Core.Web.companion.html")
            ?? throw new InvalidOperationException("The Wi-Fi backup page is missing from this build.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    [GeneratedRegex("^[a-z0-9]{8,32}$")]
    private static partial Regex ClientRegex();

    private sealed record PairRequest(string? Pin);

    private sealed record Running(WebApplication App, string Url, string Key, string Pin, CancellationTokenSource Stopping);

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
