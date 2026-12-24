namespace iBackup.Core.Tests.Tests;

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using iBackup.Core.Interfaces;
using iBackup.Core.Models;
using iBackup.Core.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

[Collection(DatabaseCollection.Name)]
public sealed class LocalWirelessServerTests : IAsyncLifetime
{
    private const string Client = "abcdef1234567890";

    private readonly TestDatabase _database = new();
    private readonly HttpClient _http = new();
    private LocalWirelessServer _server = null!;

    private string Destination => Path.Combine(_database.Folder, "backup");

    public async Task InitializeAsync()
    {
        await _database.Repository.InitializeAsync();
        _server = new LocalWirelessServer(_database.Repository, _database.Store, NullLogger<LocalWirelessServer>.Instance);
        await _server.StartAsync(new WirelessOptions(Destination, new BackupRules(), Port: 0, Pin: "246810", LoopbackOnly: true));
        _http.BaseAddress = new Uri(_server.Url);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X)");
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _server.DisposeAsync();
        _database.Dispose();
    }

    [Fact]
    public async Task Page_IsServed_WithoutRevealingSecrets()
    {
        string html = await _http.GetStringAsync("/");

        html.Should().Contain("Send photos to your PC").And.NotContain("246810").And.NotContain(Key);
    }

    [Theory]
    [InlineData("GET", "/api/status")]
    [InlineData("GET", "/api/check?name=a.jpg&size=1&sig=0")]
    [InlineData("POST", "/api/upload?name=a.jpg&size=1&client=" + Client)]
    [InlineData("GET", "/anything")]
    public async Task EverythingElse_NeedsPairing(string method, string path)
    {
        using var response = await _http.SendAsync(new HttpRequestMessage(new HttpMethod(method), path));

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Pin_GivesTheKey_AndGuessingIsBlocked()
    {
        using var good = await _http.PostAsJsonAsync("/api/pair", new { pin = "246810" });
        (await good.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("key").GetString().Should().Be(Key);

        for (int i = 0; i < PairingGuard.AttemptsPerAddress; i++)
        {
            using var wrong = await _http.PostAsJsonAsync("/api/pair", new { pin = "000000" });
            wrong.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        using var locked = await _http.PostAsJsonAsync("/api/pair", new { pin = "246810" });
        locked.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public void Guard_UnlocksAfterAWhile_ButStopsForGoodAfterManyFailures()
    {
        var now = new DateTime(2026, 1, 1);
        var guard = new PairingGuard("1234", () => now);
        for (int i = 0; i < PairingGuard.AttemptsPerAddress; i++)
        {
            guard.Try("a", "0000");
        }

        guard.Try("a", "1234").Should().Be(PairingGuard.Result.Locked);
        guard.Try("b", "1234").Should().Be(PairingGuard.Result.Accepted);
        now += PairingGuard.LockTime;
        guard.Try("a", "1234").Should().Be(PairingGuard.Result.Accepted);

        for (int i = 0; i < PairingGuard.AttemptsInTotal; i++)
        {
            guard.Try("host" + i, "0000");
        }

        guard.Try("new", "1234").Should().Be(PairingGuard.Result.Stopped);
    }

    [Fact]
    public async Task Upload_SavesTheFile_AndRecordsHistory()
    {
        byte[] content = [1, 2, 3, 4, 5];
        var captured = new DateTime(2026, 5, 6, 7, 8, 9, DateTimeKind.Local);
        BackupSession? completed = null;
        _server.TransferCompleted += (_, session) => completed = session;

        using var response = await UploadAsync("Été #1.jpg", content, captured);
        using var finish = await SendAsync(HttpMethod.Post, $"/api/finish?client={Client}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        string path = Path.Combine(Destination, "iPhone (Wi-Fi)", "2026", "05", "Été #1.jpg");
        (await File.ReadAllBytesAsync(path)).Should().Equal(content);
        File.GetLastWriteTime(path).Should().Be(captured);
        completed.Should().BeEquivalentTo(new { Status = BackupStatus.Complete, NewFiles = 1, TotalFiles = 1, TotalBytes = 5L });
        (await _database.Repository.GetSessionFilesAsync(completed!.Id)).Should().ContainSingle();
    }

    [Fact]
    public async Task SameContent_IsKeptOnce_EvenUnderAnotherName()
    {
        byte[] content = new byte[200_000];
        Random.Shared.NextBytes(content);
        using var first = await UploadAsync("IMG_0001.jpg", content);
        using var second = await UploadAsync("copy.jpg", content);

        (await second.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("saved").GetBoolean().Should().BeFalse();
        SavedFiles().Should().ContainSingle();

        string signature = await LocalWirelessServer.ComputeSignatureAsync(SavedFiles()[0]);
        (await CheckAsync("IMG_0001.jpg", content.Length, signature)).Should().BeTrue();
        (await CheckAsync("IMG_0001.jpg", content.Length, "00000000")).Should().BeFalse("same name and size is not enough");
    }

    [Fact]
    public async Task DamagedCopy_IsNotReportedAsSaved()
    {
        byte[] content = new byte[200_000];
        Random.Shared.NextBytes(content);
        using var first = await UploadAsync("IMG_0001.jpg", content);
        string path = SavedFiles()[0];
        string signature = await LocalWirelessServer.ComputeSignatureAsync(path);
        (await CheckAsync("IMG_0001.jpg", content.Length, signature)).Should().BeTrue();

        // The phone compares only the start and the end, so it cannot notice this.
        byte[] damaged = [.. content];
        damaged[100_000] ^= 0xFF;
        await File.WriteAllBytesAsync(path, damaged);

        (await LocalWirelessServer.ComputeSignatureAsync(path)).Should().Be(signature);
        (await CheckAsync("IMG_0001.jpg", content.Length, signature)).Should().BeFalse();
        using var second = await UploadAsync("IMG_0001.jpg", content);
        (await CheckAsync("IMG_0001.jpg", content.Length, signature)).Should().BeTrue("the new copy is good");
    }

    [Fact]
    public async Task ComparingALargeFile_GoesOnWhenThePhoneStopsWaiting_AndHappensOnce()
    {
        using var upload = await UploadAsync("IMG_0001.mov", [1, 2, 3]);
        string path = SavedFiles()[0];
        string signature = await LocalWirelessServer.ComputeSignatureAsync(path);
        string hash = await BackupEngine.ComputeFileHashAsync(path);
        var finish = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        int started = 0;
        var token = CancellationToken.None;
        _server.ComputeHash = (_, ct) =>
        {
            Interlocked.Increment(ref started);
            token = ct;
            return finish.Task;
        };

        using (var impatient = new CancellationTokenSource(TimeSpan.FromMilliseconds(500)))
        {
            var request = new HttpRequestMessage(HttpMethod.Get, $"/api/check?client={Client}&name=IMG_0001.mov&size=3&sig={signature}");
            request.Headers.Add("X-iBackup-Key", Key);
            await FluentActions.Awaiting(() => _http.SendAsync(request, impatient.Token)).Should().ThrowAsync<OperationCanceledException>();
        }

        var second = CheckAsync("IMG_0001.mov", 3, signature);
        var third = CheckAsync("IMG_0001.mov", 3, signature);
        await Task.Delay(300);
        token.IsCancellationRequested.Should().BeFalse();
        finish.SetResult(hash);

        (await second).Should().BeTrue();
        (await third).Should().BeTrue();
        started.Should().Be(1);
        await _server.StopAsync();
        token.IsCancellationRequested.Should().BeTrue("reading must not go on after Wi-Fi backup is turned off");
    }

    [Theory]
    [InlineData("/api/pair", false)]
    [InlineData("/api/pair", true)]
    [InlineData("/api/finish?client=" + Client, false)]
    public async Task LargeRequest_IsRefused_ExceptForUploads(string path, bool hidesItsLength)
    {
        _http.DefaultRequestHeaders.TransferEncodingChunked = hidesItsLength;
        var content = new StringContent("{\"pin\":\"" + new string('1', 5000) + "\"}", System.Text.Encoding.UTF8, "application/json");

        try
        {
            using var response = await SendAsync(HttpMethod.Post, path, content);
            response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        }
        catch (HttpRequestException)
        {
            // The server closes the connection without reading the rest, sometimes before the client has read the answer.
        }

        using var normal = await _http.PostAsJsonAsync("/api/pair", new { pin = "246810" });
        normal.StatusCode.Should().Be(HttpStatusCode.OK, "a refused request is not a wrong PIN");
    }

    [Fact]
    public void Guard_StopsForGood_AndSaysSo()
    {
        var now = new DateTime(2026, 1, 1);
        var guard = new PairingGuard("1234", () => now);
        for (int i = 0; i < PairingGuard.AttemptsInTotal; i++)
        {
            guard.Try("host" + (i / 4), "0000").Should().Be(PairingGuard.Result.WrongPin);
        }

        now += TimeSpan.FromDays(1);
        guard.Try("new", "1234").Should().Be(PairingGuard.Result.Stopped, "a short PIN must not be guessed over days, and waiting does not help");
    }

    [Fact]
    public async Task SameNameWithOtherContent_IsKeptAsWell()
    {
        using var first = await UploadAsync("image.jpg", [1]);
        using var second = await UploadAsync("image.jpg", [2]);

        SavedFiles().Select(Path.GetFileName).Should().BeEquivalentTo("image.jpg", "image-1.jpg");
    }

    [Theory]
    [InlineData("a.jpg", 10, HttpStatusCode.InternalServerError)]
    [InlineData("a.jpg", 2, HttpStatusCode.InternalServerError)]
    [InlineData("a.exe", 3, HttpStatusCode.UnsupportedMediaType)]
    [InlineData("a.jpg", 0, HttpStatusCode.BadRequest)]
    public async Task BadUpload_IsRefused_AndLeavesNothingBehind(string name, int claimedSize, HttpStatusCode expected)
    {
        using var response = await UploadAsync(name, [1, 2, 3], claimedSize: claimedSize);

        response.StatusCode.Should().Be(expected);
        SavedFiles().Should().BeEmpty();
    }

    [Fact]
    public async Task UploadName_CannotLeaveTheBackupFolder()
    {
        using var response = await UploadAsync(@"..\..\..\evil.jpg", [1]);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        SavedFiles().Should().ContainSingle().Which.Should().EndWith("evil.jpg");
        Directory.GetFiles(_database.Folder, "evil.jpg").Should().BeEmpty();
    }

    [Fact]
    public async Task PortInUse_IsReportedClearly()
    {
        await using var other = new LocalWirelessServer(_database.Repository, _database.Store, NullLogger<LocalWirelessServer>.Instance);
        int port = new Uri(_server.Url).Port;

        var act = () => other.StartAsync(new WirelessOptions(Destination, new BackupRules(), port, LoopbackOnly: true));

        await act.Should().ThrowAsync<IOException>().WithMessage($"Port {port} is not available*");
        other.IsRunning.Should().BeFalse();
    }

    [Fact]
    public async Task Restart_CreatesANewKey()
    {
        string before = _server.PairingUrl;
        _server.CreateQrCode().Take(4).Should().Equal(0x89, (byte)'P', (byte)'N', (byte)'G');

        await _server.StopAsync();
        _server.IsRunning.Should().BeFalse();
        await _server.StartAsync(new WirelessOptions(Destination, new BackupRules(), 0, LoopbackOnly: true));

        _server.PairingUrl.Should().NotBe(before);
        _server.Pin.Should().MatchRegex("^[0-9]{6}$");
    }

    private string Key => _server.PairingUrl.Split("?k=")[1];

    private string[] SavedFiles() =>
        Directory.Exists(Destination) ? Directory.GetFiles(Destination, "*", SearchOption.AllDirectories) : [];

    private async Task<bool> CheckAsync(string name, long size, string signature)
    {
        using var response = await SendAsync(HttpMethod.Get, $"/api/check?client={Client}&name={name}&size={size}&sig={signature}");
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("exists").GetBoolean();
    }

    private Task<HttpResponseMessage> UploadAsync(string name, byte[] content, DateTime? captured = null, int? claimedSize = null)
    {
        long modified = new DateTimeOffset(captured ?? DateTime.Now).ToUnixTimeMilliseconds();
        string query = $"client={Client}&name={Uri.EscapeDataString(name)}&size={claimedSize ?? content.Length}&modified={modified}";
        return SendAsync(HttpMethod.Post, "/api/upload?" + query, new ByteArrayContent(content));
    }

    private Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent? content = null)
    {
        var request = new HttpRequestMessage(method, path) { Content = content };
        request.Headers.Add("X-iBackup-Key", Key);
        return _http.SendAsync(request);
    }
}
