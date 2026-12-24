namespace iBackup.Core.Tests.Tests;

using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using FluentAssertions;
using iBackup.Core.Interfaces;
using iBackup.Core.Models;
using iBackup.Core.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

[Collection(DatabaseCollection.Name)]
public sealed class OutgoingFilesTests : IAsyncLifetime
{
    private readonly TestDatabase _database = new();
    private readonly HttpClient _http = new(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false });
    private LocalWirelessServer _server = null!;

    private OutgoingFiles Queue => _server.Outgoing;

    private string Key => _server.PairingUrl.Split("?k=")[1];

    public async Task InitializeAsync()
    {
        await _database.Repository.InitializeAsync();
        _server = new LocalWirelessServer(_database.Repository, _database.Store, NullLogger<LocalWirelessServer>.Instance);
        await _server.StartAsync(new WirelessOptions(Path.Combine(_database.Folder, "backup"), new BackupRules(), Port: 0, LoopbackOnly: true));
        _http.BaseAddress = new Uri(_server.Url);
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _server.DisposeAsync();
        _database.Dispose();
    }

    [Theory]
    [InlineData("/get")]
    [InlineData("/page.js")]
    [InlineData("/page.css")]
    public async Task PageParts_AreOpen_ButHoldNoSecrets(string path)
    {
        Add("secret-name.jpg", [1]);

        string content = await _http.GetStringAsync(path);

        content.Should().NotContain(Key).And.NotContain(_server.Pin).And.NotContain("secret-name");
    }

    [Fact]
    public async Task ListAndFiles_NeedPairing()
    {
        var file = Add("a.jpg", [1, 2, 3]);

        foreach (string path in new[] { "/api/items", Media(file), Media(file) + "?download=1", Media(file) + "/thumbnail" })
        {
            using var response = await _http.GetAsync(path);
            response.StatusCode.Should().Be(HttpStatusCode.Unauthorized, path);
        }

        file.State.Should().Be(OutgoingState.Waiting);
    }

    [Fact]
    public async Task List_ShowsWhatThePhoneNeeds_AndNoPath()
    {
        var file = Add("a.jpg", [1, 2, 3]);

        using var response = await SendAsync("/api/items");
        string text = await response.Content.ReadAsStringAsync();

        var item = JsonDocument.Parse(text).RootElement.GetProperty("items").EnumerateArray().Should().ContainSingle().Subject;
        item.GetProperty("id").GetString().Should().Be(file.Id).And.MatchRegex("^[0-9a-f]{32}$");
        item.GetProperty("name").GetString().Should().Be("a.jpg");
        item.GetProperty("size").GetInt64().Should().Be(3);
        item.GetProperty("type").GetString().Should().Be("image/jpeg");
        text.Should().NotContain(Path.GetFileName(_database.Folder)).And.NotContain("\\\\");
    }

    [Theory]
    [InlineData("00000000000000000000000000000000")]
    [InlineData("a.jpg")]
    [InlineData("..%2F..%2Fmanifest.db")]
    [InlineData("..%5C..%5Cmanifest.db")]
    [InlineData("C%3A%5CWindows%5Cwin.ini")]
    public async Task AnythingButAQueuedId_IsNotFound(string id)
    {
        Add("a.jpg", [1]);

        using var response = await SendAsync("/media/" + id);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await response.Content.ReadAsStringAsync()).Should().NotContain(_database.Folder);
    }

    [Fact]
    public async Task Download_SendsTheExactFile_AndCountsAsDownloaded()
    {
        byte[] content = new byte[300_000];
        Random.Shared.NextBytes(content);
        var file = Add("clip.mov", content);
        var states = new List<OutgoingState>();
        Queue.StateChanged += (_, changed) => states.Add(changed.State);

        using var response = await SendAsync(Media(file) + "?download=1");

        (await response.Content.ReadAsByteArrayAsync()).Should().Equal(content);
        response.Content.Headers.ContentType!.MediaType.Should().Be("video/quicktime");
        response.Content.Headers.ContentDisposition!.DispositionType.Should().Be("attachment");
        response.Headers.GetValues("X-Content-Type-Options").Should().Equal("nosniff");
        response.Headers.AcceptRanges.Should().Equal("bytes");
        await WaitForAsync(() => file.State == OutgoingState.Downloaded);
        states.Should().Equal(OutgoingState.Downloaded);
        File.ReadAllBytes(file.Path).Should().Equal(content);
    }

    [Fact]
    public async Task Showing_IsOnlyOpened_AndHeadChangesNothing()
    {
        var file = Add("a.jpg", [1, 2, 3]);

        using var head = await _http.SendAsync(Request(HttpMethod.Head, Media(file)));
        head.Content.Headers.ContentLength.Should().Be(3);
        file.State.Should().Be(OutgoingState.Waiting);

        using var response = await SendAsync(Media(file));
        response.Content.Headers.ContentDisposition!.DispositionType.Should().Be("inline");
        await WaitForAsync(() => file.State == OutgoingState.Opened);
    }

    [Fact]
    public async Task Ranges_AreServed_AndCountOnlyOnceTheWholeFileArrived()
    {
        var file = Add("clip.mp4", [0, 1, 2, 3, 4, 5, 6, 7, 8, 9]);

        using var end = await SendAsync(Media(file) + "?download=1", new RangeHeaderValue(6, 9));
        end.StatusCode.Should().Be(HttpStatusCode.PartialContent);
        end.Content.Headers.ContentRange!.ToString().Should().Be("bytes 6-9/10");
        (await end.Content.ReadAsByteArrayAsync()).Should().Equal(6, 7, 8, 9);
        await WaitForAsync(() => file.State == OutgoingState.Opened);

        using var outside = await SendAsync(Media(file), new RangeHeaderValue(20, 30));
        outside.StatusCode.Should().Be(HttpStatusCode.RequestedRangeNotSatisfiable);

        using var start = await SendAsync(Media(file) + "?download=1", new RangeHeaderValue(0, 5));
        using var rest = await SendAsync(Media(file) + "?download=1", new RangeHeaderValue(6, null));
        await WaitForAsync(() => file.State == OutgoingState.Downloaded);
    }

    [Theory]
    [InlineData("Été à Dhaka #1 (50%).jpg")]
    [InlineData("ঢাকা 📷.heic")]
    [InlineData("semi;colon='x', y.png")]
    public async Task OddNames_SurviveTheTrip(string name)
    {
        var file = Add(name, [1]);

        using var response = await SendAsync(Media(file) + "?download=1");

        string header = response.Content.Headers.GetValues("Content-Disposition").Single();
        header.Should().MatchRegex("^[ -~]+$", "headers must be plain ASCII");
        response.Content.Headers.ContentDisposition!.FileNameStar.Should().Be(name);
        using var list = JsonDocument.Parse(await (await SendAsync("/api/items")).Content.ReadAsStringAsync());
        list.RootElement.GetProperty("items")[0].GetProperty("name").GetString().Should().Be(name);
    }

    [Fact]
    public async Task RemovedFile_IsNoLongerServed()
    {
        var first = Add("a.jpg", [1]);
        var second = Add("b.jpg", [2]);

        Queue.Remove(first.Id);
        using var removed = await SendAsync(Media(first));
        using var kept = await SendAsync(Media(second));
        Queue.Clear();
        using var cleared = await SendAsync(Media(second));

        removed.StatusCode.Should().Be(HttpStatusCode.NotFound);
        kept.StatusCode.Should().Be(HttpStatusCode.OK);
        cleared.StatusCode.Should().Be(HttpStatusCode.NotFound);
        File.Exists(first.Path).Should().BeTrue();
    }

    [Fact]
    public async Task DeletedChangedOrCloudOnlyFile_GivesAClearMessage()
    {
        var deleted = Add("deleted.jpg", [1]);
        var changed = Add("changed.jpg", [1]);
        var cloud = Add("cloud.jpg", [1]);
        File.Delete(deleted.Path);
        File.WriteAllBytes(changed.Path, [1, 2]);
        File.SetAttributes(cloud.Path, FileAttributes.Offline);

        (await FailureAsync(deleted)).Should().Contain("no longer on the PC");
        (await FailureAsync(changed)).Should().Contain("changed on the PC");
        (await FailureAsync(cloud)).Should().Contain("only in the cloud");
        string list = await (await SendAsync("/api/items")).Content.ReadAsStringAsync();
        list.Should().Contain("no longer on the PC").And.Contain("changed on the PC").And.Contain("only in the cloud");
    }

    [Fact]
    public async Task UnsupportedFiles_AreFlagged_AndNeverOffered()
    {
        var video = Add("movie.mkv", [1]);
        var text = Add("notes.txt", [1]);
        var empty = Add("empty.jpg", []);

        video.Rejection.Should().Contain(".mkv").And.Contain("MP4");
        text.Rejection.Should().NotBeNull();
        empty.Rejection.Should().Contain("empty");
        using var list = JsonDocument.Parse(await (await SendAsync("/api/items")).Content.ReadAsStringAsync());
        list.RootElement.GetProperty("items").GetArrayLength().Should().Be(0);
        using var response = await SendAsync(Media(text));
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public void Folder_AddsTheMediaInside()
    {
        string folder = Path.Combine(_database.Folder, "trip", "day 1");
        Directory.CreateDirectory(folder);
        foreach (string name in new[] { "a.jpg", "b.MOV", "c.avi", "readme.txt" })
        {
            File.WriteAllBytes(Path.Combine(folder, name), [1]);
        }

        Queue.Add([Path.Combine(_database.Folder, "trip")]).Should().BeTrue();

        Queue.Files.Select(file => (file.Name, file.Rejection == null)).Should().BeEquivalentTo([("a.jpg", true), ("b.MOV", true), ("c.avi", false)]);
    }

    [Fact]
    public async Task AddingAgain_KeepsAWaitingFile_AndSendsADownloadedOneAgain()
    {
        var file = Add("a.jpg", [1]);
        Add("a.jpg", [1]).Should().BeSameAs(file);

        using var response = await SendAsync(Media(file) + "?download=1");
        await WaitForAsync(() => file.State == OutgoingState.Downloaded);
        Queue.Add([file.Path]);

        Queue.Files.Should().ContainSingle().Which.State.Should().Be(OutgoingState.Waiting);
    }

    [Fact]
    public void Queue_HasALimit()
    {
        string folder = Path.Combine(_database.Folder, "many");
        Directory.CreateDirectory(folder);
        for (int i = 0; i <= OutgoingFiles.Limit; i++)
        {
            File.WriteAllBytes(Path.Combine(folder, $"{i}.jpg"), [1]);
        }

        Queue.Add([folder]).Should().BeFalse();

        Queue.Files.Should().HaveCount(OutgoingFiles.Limit);
    }

    [Fact]
    public async Task Cookie_ReadsQueuedFiles_AndNothingElse()
    {
        var file = Add("a.jpg", [1, 2, 3]);
        using var list = await SendAsync("/api/items");
        string header = list.Headers.GetValues("Set-Cookie").Single();
        header.ToLowerInvariant().Should().Contain("httponly").And.Contain("samesite=strict").And.Contain("path=/media");
        header.Should().NotContain(Key);
        string cookie = header.Split(';')[0];

        (await StatusAsync(HttpMethod.Get, Media(file), cookie)).Should().Be(HttpStatusCode.OK);
        (await StatusAsync(HttpMethod.Get, "/api/items", cookie)).Should().Be(HttpStatusCode.Unauthorized);
        (await StatusAsync(HttpMethod.Get, "/api/status", cookie)).Should().Be(HttpStatusCode.Unauthorized);
        (await StatusAsync(HttpMethod.Post, Media(file), cookie)).Should().Be(HttpStatusCode.Unauthorized);
        (await StatusAsync(HttpMethod.Post, "/api/upload?name=a.jpg&size=1&client=abcdef1234567890", cookie)).Should().Be(HttpStatusCode.Unauthorized);
        (await StatusAsync(HttpMethod.Post, "/api/finish?client=abcdef1234567890", cookie)).Should().Be(HttpStatusCode.Unauthorized);
        (await StatusAsync(HttpMethod.Get, Media(file), "ibackup-media=" + new string('0', 32))).Should().Be(HttpStatusCode.Unauthorized);

        // The pairing key itself must never work as a cookie.
        (await StatusAsync(HttpMethod.Get, Media(file), "ibackup-media=" + Key)).Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task OneTap_ServesTheSamePagesOverHttps_AndStopsAlone()
    {
        var file = Add("a.jpg", [1, 2, 3]);
        await _server.StartOneTapAsync(0, CertificateFolder);
        using var secure = new HttpClient(new HttpClientHandler { UseCookies = false, ServerCertificateCustomValidationCallback = (_, _, _, _) => true })
        {
            BaseAddress = new Uri(_server.OneTapUrl)
        };

        _server.OneTapUrl.Should().StartWith("https://127.0.0.1:");
        (await secure.GetStringAsync("/get")).Should().Contain("Get photos from your PC");
        using var refused = await secure.GetAsync(Media(file));
        refused.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        using var list = await secure.SendAsync(Request(HttpMethod.Get, "/api/items"));
        list.Headers.GetValues("Set-Cookie").Single().ToLowerInvariant().Should().Contain("secure").And.StartWith("ibackup-media-s=");
        (await (await SendAsync("/api/items")).Content.ReadAsStringAsync()).Should().Contain(_server.OneTapUrl);

        await _server.StopOneTapAsync();

        _server.OneTapUrl.Should().BeEmpty();
        _server.IsRunning.Should().BeTrue();
        using var plain = await SendAsync(Media(file));
        plain.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task OneTapPortInUse_LeavesThePlainPagesRunning()
    {
        int port = new Uri(_server.Url).Port;

        var act = () => _server.StartOneTapAsync(port, CertificateFolder);

        await act.Should().ThrowAsync<IOException>().WithMessage($"*Port {port}*");
        using var response = await SendAsync("/api/items");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        _server.OneTapUrl.Should().BeEmpty();
    }

    [Fact]
    public async Task Certificate_IsKept_UntilTheAddressChangesOrItNearsExpiry()
    {
        var home = IPAddress.Parse("192.168.1.20");
        var now = DateTimeOffset.Now;
        using var first = await LocalCertificate.GetAsync(CertificateFolder, home, now);
        using var again = await LocalCertificate.GetAsync(CertificateFolder, home, now.AddDays(300));
        using var old = await LocalCertificate.GetAsync(CertificateFolder, home, now.AddDays(370));
        using var moved = await LocalCertificate.GetAsync(CertificateFolder, IPAddress.Parse("192.168.1.21"), now.AddDays(370));

        again.Thumbprint.Should().Be(first.Thumbprint);
        old.Thumbprint.Should().NotBe(first.Thumbprint);
        moved.Thumbprint.Should().NotBe(old.Thumbprint);
        first.MatchesHostname("192.168.1.20").Should().BeTrue();
        moved.MatchesHostname("192.168.1.21").Should().BeTrue();
        (first.NotAfter - first.NotBefore).TotalDays.Should().BeLessThan(398);
        first.Subject.Should().NotContain(Environment.MachineName);
    }

    [Fact]
    public async Task Certificate_KeyIsEncrypted_AndADamagedFileIsReplaced()
    {
        var address = IPAddress.Loopback;
        using var first = await LocalCertificate.GetAsync(CertificateFolder, address, DateTimeOffset.Now);
        string path = Path.Combine(CertificateFolder, LocalCertificate.FileName);
        var open = () => new X509Certificate2(File.ReadAllBytes(path));
        open.Should().Throw<System.Security.Cryptography.CryptographicException>();

        File.WriteAllBytes(path, [1, 2, 3]);
        using var second = await LocalCertificate.GetAsync(CertificateFolder, address, DateTimeOffset.Now);

        second.Thumbprint.Should().NotBe(first.Thumbprint);
        second.HasPrivateKey.Should().BeTrue();
    }

    [Fact]
    public async Task OneTapSetting_IsOffAtFirst_AndIsKept()
    {
        var settings = new SettingsStore(_database.Repository, NullLogger<SettingsStore>.Instance);
        await settings.LoadAsync();
        settings.Preferences.WirelessOneTap.Should().BeFalse();
        await settings.UpdateAsync(preferences => preferences.WirelessOneTap = true);

        var reopened = new SettingsStore(_database.Repository, NullLogger<SettingsStore>.Instance);
        await reopened.LoadAsync();

        reopened.Preferences.WirelessOneTap.Should().BeTrue();
    }

    private static string Media(OutgoingFile file) => "/media/" + file.Id;

    private string CertificateFolder => Path.Combine(_database.Folder, "data");

    private OutgoingFile Add(string name, byte[] content)
    {
        string path = Path.Combine(_database.Folder, name);
        if (!File.Exists(path))
        {
            File.WriteAllBytes(path, content);
        }

        Queue.Add([path]).Should().BeTrue();
        return Queue.Files.Single(file => file.Name == name);
    }

    private HttpRequestMessage Request(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Add("X-iBackup-Key", Key);
        return request;
    }

    private async Task<HttpResponseMessage> SendAsync(string path, RangeHeaderValue? range = null)
    {
        var request = Request(HttpMethod.Get, path);
        request.Headers.Range = range;
        return await _http.SendAsync(request);
    }

    private async Task<string> FailureAsync(OutgoingFile file)
    {
        using var response = await SendAsync(Media(file) + "?download=1");
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        return await response.Content.ReadAsStringAsync();
    }

    private async Task<HttpStatusCode> StatusAsync(HttpMethod method, string path, string cookie)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Add("Cookie", cookie);
        using var response = await _http.SendAsync(request);
        return response.StatusCode;
    }

    // The state changes just after the last byte left, which the client can see first.
    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (int i = 0; i < 100 && !condition(); i++)
        {
            await Task.Delay(20);
        }

        condition().Should().BeTrue();
    }
}
