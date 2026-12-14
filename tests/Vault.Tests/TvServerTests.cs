using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Vault.Core;
using Vault.Master;
using Vault.Packs;

namespace Vault.Tests;

/// <summary>Phase 67: the master's server for the Vault TV app, over real HTTP on this PC's loopback address.</summary>
public sealed class TvServerTests : IDisposable
{
    private const string Code = "482913";
    private readonly string _base = Path.Combine(Path.GetTempPath(), "movievault-tv-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly byte[] _film = Enumerable.Range(0, 5000).Select(i => (byte)(i * 7 % 251)).ToArray();
    private readonly MasterLibrary _master;
    private readonly TvServer _server;
    private readonly HttpClient _http;
    private int _saves;

    public TvServerTests()
    {
        string drive = Path.Combine(_base, "G");
        var vault = new VaultPaths(Path.Combine(drive, "xmen-vault-app"));
        vault.EnsureLayout();
        string pack = Path.Combine(vault.PacksDir, "xmen");
        Directory.CreateDirectory(Path.Combine(pack, "Films"));
        File.Copy(Path.Combine(TempVault.RepoPacks, "xmen", "pack.json"), Path.Combine(pack, "pack.json"));
        File.Copy(Path.Combine(TempVault.RepoPacks, "xmen", "themes.json"), Path.Combine(pack, "themes.json"));
        File.WriteAllBytes(Path.Combine(pack, "Films", "Logan (2017).mkv"), _film);
        File.WriteAllBytes(Path.Combine(pack, "Films", "X-Men Days of Future Past (2014).mkv"), new byte[16]);
        string art = Path.Combine(pack, ".cache", "art", "logan");
        Directory.CreateDirectory(Path.Combine(art, "sized"));
        File.WriteAllBytes(Path.Combine(art, "poster.jpg"), new byte[400]);
        File.WriteAllBytes(Path.Combine(art, "sized", "poster-420.jpg"), new byte[40]);
        var db = new LibraryDb(vault.DatabasePath);
        PackIndexer.ScanAll(vault, db);
        VaultIdentity.Ensure(vault, [new VaultPackRef("xmen", "X-Men")]);
        File.WriteAllText(Path.Combine(_base, "secret.txt"), "not for the TV");

        _master = new MasterLibrary(new MasterPaths(Path.Combine(_base, "MasterApp")), () => [SearchRoot.ForFolder(drive)]);
        _master.Refresh();
        var pairing = new TvPairing(_master.Settings.TvDevices, () => { _saves++; _master.SaveSettings(); }, Code);
        _server = new TvServer(_master, pairing, "Test PC", progressWindow: TimeSpan.FromMilliseconds(700), hlsRoot: Path.Combine(_base, "hls"),
            fileRoot: Path.Combine(_base, "mp4"));
        _server.Start(0, IPAddress.Loopback);
        _http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{_server.Port}") };
    }

    public void Dispose()
    {
        _http.Dispose();
        _server.Dispose();
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_base, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private async Task<string> PairAsync(string? kind = null, string device = "TCL C06")
    {
        var form = new Dictionary<string, string> { ["code"] = _server.Pairing.Code, ["device"] = device };
        if (kind is not null)
            form["kind"] = kind;
        using var response = await _http.PostAsync("/tv/v1/pair", new FormUrlEncodedContent(form));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using JsonDocument doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("token").GetString()!;
    }

    private async Task<HttpResponseMessage> GetAsync(string path, string? token, string? range = null, HttpMethod? method = null)
    {
        var request = new HttpRequestMessage(method ?? HttpMethod.Get, path);
        if (token is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (range is not null)
            request.Headers.TryAddWithoutValidation("Range", range);
        return await _http.SendAsync(request);
    }

    private async Task<JsonElement> JsonAsync(string path, string token)
    {
        using HttpResponseMessage response = await GetAsync(path, token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    private async Task<string> LoganFileAsync(string token)
    {
        string vaultId = _master.Vaults.Single().Id;
        JsonElement titles = await JsonAsync($"/tv/v1/vaults/{vaultId}/titles", token);
        JsonElement logan = titles.EnumerateArray().Single(t => t.GetProperty("title").GetString() == "Logan");
        JsonElement detail = await JsonAsync($"/tv/v1/vaults/{vaultId}/titles/xmen/{logan.GetProperty("entry").GetString()}", token);
        return detail.GetProperty("versions")[0].GetProperty("file").GetString()!;
    }

    [Fact]
    public async Task InfoIsOpenButEverythingElseNeedsAPairedToken()
    {
        JsonElement info = JsonDocument.Parse(await _http.GetStringAsync("/tv/v1/info")).RootElement;
        Assert.Equal("vault-master", info.GetProperty("app").GetString());
        Assert.Equal("Test PC", info.GetProperty("name").GetString());
        Assert.False(info.GetProperty("paired").GetBoolean());

        using (HttpResponseMessage response = await GetAsync("/tv/v1/vaults", null))
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        using (HttpResponseMessage response = await GetAsync("/tv/v1/vaults", "made-up-token"))
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);

        string token = await PairAsync();
        using (HttpResponseMessage response = await GetAsync("/tv/v1/vaults", token))
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using (HttpResponseMessage response = await _http.GetAsync($"/tv/v1/vaults?t={token}"))
            Assert.Equal(HttpStatusCode.OK, response.StatusCode); // players that cannot set headers put it in the query
    }

    [Fact]
    public async Task PairingSavesOnlyAHashAndChangesTheCode()
    {
        string token = await PairAsync();

        TvDevice device = Assert.Single(_master.Settings.TvDevices);
        Assert.Equal("TCL C06", device.Name);
        Assert.DoesNotContain(token, File.ReadAllText(_master.Paths.SettingsPath));
        Assert.Contains(device.TokenHash, File.ReadAllText(_master.Paths.SettingsPath));
        Assert.Equal(1, _saves);
        Assert.NotEqual(Code, _server.Pairing.Code); // the shown code is used up

        using HttpResponseMessage again = await _http.PostAsync("/tv/v1/pair", new FormUrlEncodedContent(new Dictionary<string, string> { ["code"] = Code }));
        Assert.Equal(HttpStatusCode.Forbidden, again.StatusCode);
    }

    [Fact]
    public void WrongCodesLockPairingForAMinuteAndChangeTheCode()
    {
        var devices = new List<TvDevice>();
        var pairing = new TvPairing(devices, () => { }, Code);
        var now = new DateTime(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc);

        for (int i = 1; i < TvPairing.MaxWrongTries; i++)
            Assert.Equal(TvPairing.Result.WrongCode, pairing.Pair("000000", "x", now).Result);
        Assert.Equal(TvPairing.Result.Locked, pairing.Pair("000000", "x", now).Result);
        string newCode = pairing.Code;
        Assert.NotEqual(Code, newCode);
        Assert.Equal(TvPairing.Result.Locked, pairing.Pair(newCode, "x", now.AddSeconds(30)).Result);

        (TvPairing.Result result, string? token) = pairing.Pair(newCode[..3] + " " + newCode[3..], "Living room", now.AddMinutes(1));
        Assert.Equal(TvPairing.Result.Paired, result);
        Assert.True(pairing.IsValid(token));
        Assert.Equal("Living room", Assert.Single(devices).Name);

        pairing.Forget();
        Assert.False(pairing.IsValid(token));
    }

    [Fact]
    public async Task CatalogListsVaultsTitlesAndDetailWithStreamUrls()
    {
        string token = await PairAsync();
        JsonElement vaults = await JsonAsync("/tv/v1/vaults", token);
        JsonElement vault = Assert.Single(vaults.EnumerateArray());
        Assert.True(vault.GetProperty("online").GetBoolean());
        Assert.Equal(2, vault.GetProperty("titleCount").GetInt32());

        JsonElement titles = await JsonAsync($"/tv/v1/vaults/{vault.GetProperty("id").GetString()}/titles", token);
        JsonElement logan = titles.EnumerateArray().Single(t => t.GetProperty("title").GetString() == "Logan");
        Assert.True(logan.GetProperty("inVault").GetBoolean());
        Assert.Equal("film", logan.GetProperty("kind").GetString());
        Assert.StartsWith("/tv/v1/art/", logan.GetProperty("poster").GetString());

        string file = await LoganFileAsync(token);
        Assert.StartsWith("/tv/v1/stream/", file);
        Assert.EndsWith(".mkv", file);
        Assert.Equal("Films/Logan (2017).mkv", TvApi.RelativePathOf(file.Split('/')[^1]));

        using HttpResponseMessage poster = await GetAsync(logan.GetProperty("poster").GetString()!, token);
        Assert.Equal(HttpStatusCode.OK, poster.StatusCode);
        Assert.Equal(40, (await poster.Content.ReadAsByteArrayAsync()).Length); // the 420-pixel copy
    }

    [Fact]
    public async Task StreamingServesWholeFilesAndByteRanges()
    {
        string token = await PairAsync();
        string file = await LoganFileAsync(token);

        using (HttpResponseMessage whole = await GetAsync(file, token))
        {
            Assert.Equal(HttpStatusCode.OK, whole.StatusCode);
            Assert.Equal("video/x-matroska", whole.Content.Headers.ContentType!.MediaType);
            Assert.Equal(["bytes"], whole.Headers.AcceptRanges);
            Assert.Equal(_film, await whole.Content.ReadAsByteArrayAsync());
        }
        using (HttpResponseMessage part = await GetAsync(file, token, "bytes=1000-1999"))
        {
            Assert.Equal(HttpStatusCode.PartialContent, part.StatusCode);
            Assert.Equal("bytes 1000-1999/5000", part.Content.Headers.ContentRange!.ToString());
            Assert.Equal(_film[1000..2000], await part.Content.ReadAsByteArrayAsync());
        }
        using (HttpResponseMessage tail = await GetAsync(file, token, "bytes=4500-"))
            Assert.Equal(_film[4500..], await tail.Content.ReadAsByteArrayAsync());
        using (HttpResponseMessage suffix = await GetAsync(file, token, "bytes=-100"))
            Assert.Equal(_film[4900..], await suffix.Content.ReadAsByteArrayAsync());
        using (HttpResponseMessage beyond = await GetAsync(file, token, "bytes=6000-"))
        {
            Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, beyond.StatusCode);
            Assert.Equal("bytes */5000", beyond.Content.Headers.ContentRange!.ToString());
        }
        using (HttpResponseMessage head = await GetAsync(file, token, method: HttpMethod.Head))
        {
            Assert.Equal(HttpStatusCode.OK, head.StatusCode);
            Assert.Equal(5000, head.Content.Headers.ContentLength);
        }
    }

    [Fact]
    public async Task OnlyFilesTheCatalogListsCanBeReached()
    {
        string token = await PairAsync();
        string vaultId = _master.Vaults.Single().Id;
        string[] refused =
        [
            $"/tv/v1/stream/{vaultId}/xmen/{TvApi.FileId("pack.json")}",
            $"/tv/v1/stream/{vaultId}/xmen/{TvApi.FileId("../../../secret.txt")}",
            $"/tv/v1/stream/{vaultId}/xmen/{TvApi.FileId("Films/../../../../secret.txt")}",
            $"/tv/v1/stream/{vaultId}/xmen/Films/Logan%20(2017).mkv",
            $"/tv/v1/stream/{vaultId}/xmen/not-base64!.mkv",
            $"/tv/v1/stream/no-such-vault/xmen/{TvApi.FileId("Films/Logan (2017).mkv")}",
            "/tv/v1/art/..%2F..%2Fsecret.txt",
            "/tv/v1/art/../../secret.txt",
            "/tv/v1/art/C:%2FWindows%2Fwin.ini",
            $"/tv/v1/image/{vaultId}/xmen/logan/../../secret",
            "/tv/v1/../secret.txt",
        ];
        foreach (string path in refused)
        {
            using HttpResponseMessage response = await GetAsync(path, token);
            Assert.True(response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest, $"{path}: {response.StatusCode}");
            Assert.DoesNotContain("not for the TV", await response.Content.ReadAsStringAsync());
        }
    }

    [Fact]
    public async Task DotDotPathsSentAsIsAreRefused()
    {
        // HttpClient tidies "..", so these go over a raw socket exactly as written.
        string token = await PairAsync();
        string vaultId = _master.Vaults.Single().Id;
        foreach (string path in new[] { $"/tv/v1/stream/{vaultId}/xmen/../{TvApi.FileId("pack.json")}", "/tv/v1/art/../../secret.txt", "/tv/v1/art/..\\..\\secret.txt" })
        {
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, _server.Port);
            NetworkStream stream = client.GetStream();
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"GET {path} HTTP/1.1\r\nHost: x\r\nAuthorization: Bearer {token}\r\nConnection: close\r\n\r\n"));
            string reply = await new StreamReader(stream).ReadToEndAsync();
            Assert.StartsWith("HTTP/1.1 400", reply);
            Assert.DoesNotContain("not for the TV", reply);
        }
    }

    [Fact]
    public async Task OfflineVaultKeepsItsTitleListButHasNoFiles()
    {
        string token = await PairAsync();
        string file = await LoganFileAsync(token);
        string vaultId = _master.Vaults.Single().Id;

        Directory.Move(Path.Combine(_base, "G"), Path.Combine(_base, "G-unplugged"));
        SqliteConnection.ClearAllPools();
        _master.Refresh();

        Assert.False(_master.Vaults.Single().Online);
        JsonElement titles = await JsonAsync($"/tv/v1/vaults/{vaultId}/titles", token);
        Assert.Equal(2, titles.EnumerateArray().Count(t => t.GetProperty("inVault").GetBoolean()));
        using HttpResponseMessage stream = await GetAsync(file, token);
        Assert.Equal(HttpStatusCode.NotFound, stream.StatusCode);
    }

    /// <summary>
    /// A real clip (H.264 video, AC-3 audio) made with ffmpeg in place of the second film; with <paramref name="subtitles"/>
    /// an English SRT track too.
    /// </summary>
    private string? MakeAc3Clip(string size = "320x180", int seconds = 6, bool subtitles = false)
    {
        string? ffmpeg = Vault.Core.Probe.ToolLocator.Find("ffmpeg");
        if (ffmpeg is null || _server.Playback.Ffprobe is null)
            return null;
        string target = Directory.EnumerateFiles(_base, "X-Men Days of Future Past (2014).mkv", SearchOption.AllDirectories).Single();
        var args = new List<string> { "-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", $"testsrc=size={size}:rate=24:duration={seconds}",
            "-f", "lavfi", "-i", $"sine=frequency=440:duration={seconds}" };
        if (subtitles)
        {
            string srt = Path.Combine(_base, "subs.srt");
            File.WriteAllText(srt, "1\n00:00:01,000 --> 00:00:03,000\nI'm the best there is at what I do.\n\n");
            args.AddRange(["-i", srt, "-map", "0:v", "-map", "1:a", "-map", "2:s", "-c:s", "srt", "-metadata:s:s:0", "language=eng"]);
        }
        args.AddRange(["-c:v", "libx264", "-preset", "ultrafast", "-g", "24", "-pix_fmt", "yuv420p", "-c:a", "ac3", "-b:a", "96k", target]);
        var info = new System.Diagnostics.ProcessStartInfo(ffmpeg) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (string a in args)
            info.ArgumentList.Add(a);
        using var p = System.Diagnostics.Process.Start(info)!;
        string error = p.StandardError.ReadToEnd();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, error);
        return TvApi.FileId("Films/X-Men Days of Future Past (2014).mkv");
    }

    [Fact]
    public async Task Ac3FileGetsAPlanAndARealConvertedStream()
    {
        if (MakeAc3Clip() is not { } fileId)
            return; // no ffmpeg on this machine
        string token = await PairAsync();
        string vaultId = _master.Vaults.Single().Id;

        JsonElement direct = await JsonAsync($"/tv/v1/plan/{vaultId}/xmen/{fileId}?caps=avc,aac,ac3", token);
        Assert.Equal("direct", direct.GetProperty("mode").GetString());
        Assert.StartsWith("/tv/v1/stream/", direct.GetProperty("url").GetString());

        JsonElement plan = await JsonAsync($"/tv/v1/plan/{vaultId}/xmen/{fileId}?caps=avc,aac", token);
        Assert.Equal("remux", plan.GetProperty("mode").GetString());
        Assert.Equal("AC-3 audio converted to AAC", plan.GetProperty("reason").GetString());
        Assert.False(plan.GetProperty("seekable").GetBoolean());
        Assert.InRange(plan.GetProperty("durationMs").GetInt64(), 5900, 6100);
        string url = plan.GetProperty("url").GetString()!;
        Assert.StartsWith("/tv/v1/remux/", url);

        // Start 2 s in, as a seek would: about 4 s of H.264 and AAC come back.
        using HttpResponseMessage response = await GetAsync(url + "&start=2", token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("video/mp2t", response.Content.Headers.ContentType!.MediaType);
        string saved = Path.Combine(_base, "converted.ts");
        await File.WriteAllBytesAsync(saved, await response.Content.ReadAsByteArrayAsync());
        Vault.Core.Probe.ProbeResult probe = await Vault.Core.Probe.MediaProbe.ProbeAsync(_server.Playback.Ffprobe!, saved);
        Assert.Equal(["h264", "aac"], probe.Streams.Select(s => s.Codec));
        Assert.InRange(probe.DurationSeconds, 3.0, 4.6);

        using HttpResponseMessage unpaired = await GetAsync(url, null);
        Assert.Equal(HttpStatusCode.Unauthorized, unpaired.StatusCode);
        using HttpResponseMessage badTrack = await GetAsync(url.Replace("a=1", "a=7"), token);
        Assert.Equal(HttpStatusCode.BadRequest, badTrack.StatusCode);
    }

    // --- Phase 102: version 2, device kinds, the 1080p limit, browsers ----------------------------------

    [Fact]
    public async Task Version2GivesSnapshotsAndCatalogs()
    {
        string token = await PairAsync("computer", "Laptop");
        string vaultId = _master.Vaults.Single().Id;
        JsonElement info = JsonDocument.Parse(await _http.GetStringAsync("/tv/v2/info")).RootElement;
        Assert.Equal(1, info.GetProperty("api").GetInt32()); // Vault TV reads this: unchanged
        Assert.Equal([1, 2], info.GetProperty("apis").EnumerateArray().Select(x => x.GetInt32()));

        JsonElement snap = await JsonAsync($"/tv/v2/vaults/{vaultId}/snapshot", token);
        Assert.Equal("/tv/v1/art/", snap.GetProperty("artBase").GetString());
        Assert.True(snap.GetProperty("online").GetBoolean());
        JsonElement snapshot = snap.GetProperty("snapshot");
        Assert.Equal(vaultId, snapshot.GetProperty("id").GetString());
        JsonElement logan = snapshot.GetProperty("titles").EnumerateArray().Single(t => t.GetProperty("title").GetString() == "Logan");
        Assert.Equal("film", logan.GetProperty("kind").GetString());
        Assert.Equal("xmen", snapshot.GetProperty("packs")[0].GetProperty("id").GetString());

        JsonElement catalog = await JsonAsync($"/tv/v2/vaults/{vaultId}/catalog", token);
        Assert.Equal(1, catalog.GetProperty("format").GetInt32());
        JsonElement pack = Assert.Single(catalog.GetProperty("packs").EnumerateArray());
        Assert.Equal("xmen", pack.GetProperty("id").GetString());
        Assert.Contains("\"id\"", pack.GetProperty("files").GetProperty("pack.json").GetString());
        Assert.True(pack.GetProperty("files").TryGetProperty("themes.json", out _));
        Assert.NotEmpty(catalog.GetProperty("shelves").EnumerateArray());
        JsonElement loganCard = catalog.GetProperty("titles").EnumerateArray().Single(t => t.GetProperty("title").GetString() == "Logan");
        Assert.Equal(await LoganFileAsync(token), loganCard.GetProperty("versions")[0].GetProperty("file").GetString());

        // Version 1 routes work under v2 too; v2 routes are not under v1.
        using (HttpResponseMessage v2Vaults = await GetAsync("/tv/v2/vaults", token))
            Assert.Equal(HttpStatusCode.OK, v2Vaults.StatusCode);
        using (HttpResponseMessage v1Snapshot = await GetAsync($"/tv/v1/vaults/{vaultId}/snapshot", token))
            Assert.Equal(HttpStatusCode.NotFound, v1Snapshot.StatusCode);
        using (HttpResponseMessage unknown = await GetAsync("/tv/v2/vaults/no-such-vault/catalog", token))
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        using (HttpResponseMessage unpaired = await GetAsync($"/tv/v2/vaults/{vaultId}/catalog", null))
            Assert.Equal(HttpStatusCode.Unauthorized, unpaired.StatusCode);

        // Unplugged: the snapshot stays (offline), the catalog does not.
        Directory.Move(Path.Combine(_base, "G"), Path.Combine(_base, "G-unplugged"));
        SqliteConnection.ClearAllPools();
        _master.Refresh();
        Assert.False((await JsonAsync($"/tv/v2/vaults/{vaultId}/snapshot", token)).GetProperty("online").GetBoolean());
        using (HttpResponseMessage offline = await GetAsync($"/tv/v2/vaults/{vaultId}/catalog", token))
            Assert.Equal(HttpStatusCode.NotFound, offline.StatusCode);
    }

    [Fact]
    public async Task DevicesHaveAKindALastSeenTimeAndCanBeRemoved()
    {
        string tv = await PairAsync();
        string computer = await PairAsync("computer", "Laptop");
        string phone = await PairAsync("browser", "");
        Assert.Equal(["tv", "computer", "browser"], _master.Settings.TvDevices.Select(d => d.Kind));
        Assert.Equal("Phone or tablet", _master.Settings.TvDevices[2].Name);
        Assert.All(_master.Settings.TvDevices, d => Assert.NotNull(d.LastSeenUtc));
        Assert.Equal(3, _master.Settings.TvDevices.Select(d => d.Id).Distinct().Count());
        string saved = File.ReadAllText(_master.Paths.SettingsPath);
        Assert.Contains("\"kind\": \"computer\"", saved);

        TvDevice workstation = _server.Pairing.Devices.Single(d => d.Name == "Laptop");
        Assert.True(_server.Pairing.Remove(workstation.Id));
        Assert.False(_server.Pairing.Remove(workstation.Id));
        using (HttpResponseMessage removed = await GetAsync("/tv/v1/vaults", computer))
            Assert.Equal(HttpStatusCode.Unauthorized, removed.StatusCode);
        using (HttpResponseMessage still = await GetAsync("/tv/v1/vaults", tv))
            Assert.Equal(HttpStatusCode.OK, still.StatusCode);
        Assert.DoesNotContain("Laptop", File.ReadAllText(_master.Paths.SettingsPath));
        Assert.True(_server.Pairing.IsValid(phone));
    }

    [Fact]
    public void LastSeenIsSavedAtMostHourlyAndOldDevicesGetAnId()
    {
        var devices = new List<TvDevice> { new() { Name = "Old TV", TokenHash = "x", Kind = "" } };
        int saves = 0;
        var pairing = new TvPairing(devices, () => saves++, Code);
        Assert.Equal(8, devices[0].Id.Length);
        Assert.Equal("tv", devices[0].Kind);

        var now = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
        (_, string? token) = pairing.Pair(Code, "Pixel 7", now, "browser");
        Assert.Equal(1, saves);
        Assert.Equal("browser", pairing.Device(token, now.AddMinutes(30))!.Kind);
        Assert.Equal(1, saves); // seen 30 minutes after pairing: not saved again
        Assert.Equal(now.AddMinutes(61), pairing.Device(token, now.AddMinutes(61))!.LastSeenUtc);
        Assert.Equal(2, saves);
        Assert.Null(pairing.Device("wrong", now));
        Assert.Equal("tv", pairing.Pair(pairing.Code, "x", now, "toaster").Token is { } t ? pairing.Device(t, null)!.Kind : null);
    }

    [Fact]
    public async Task A4kFileIsConvertedTo1080pForEveryDevice()
    {
        if (MakeAc3Clip("3840x2160", 2) is not { } fileId)
            return; // no ffmpeg on this machine
        string token = await PairAsync();
        string vaultId = _master.Vaults.Single().Id;

        // Even a device that decodes everything gets 1080p at most.
        JsonElement plan = await JsonAsync($"/tv/v1/plan/{vaultId}/xmen/{fileId}?caps=avc,hevc,hevc10,aac,ac3", token);
        Assert.Equal("transcode", plan.GetProperty("mode").GetString());
        Assert.Equal("4K video converted to 1080p H.264", plan.GetProperty("reason").GetString());

        using HttpResponseMessage response = await GetAsync(plan.GetProperty("url").GetString()!, token);
        string saved = Path.Combine(_base, "converted-4k.ts");
        await File.WriteAllBytesAsync(saved, await response.Content.ReadAsByteArrayAsync());
        Vault.Core.Probe.ProbeResult probe = await Vault.Core.Probe.MediaProbe.ProbeAsync(_server.Playback.Ffprobe!, saved);
        Assert.Equal(1080, probe.Streams.Single(s => s.Type == "video").Height);
    }

    [Fact]
    public async Task BrowsersGetHlsThatReallyPlays()
    {
        if (MakeAc3Clip() is not { } fileId)
            return; // no ffmpeg on this machine
        string token = await PairAsync("browser", "Pixel 7");
        string vaultId = _master.Vaults.Single().Id;

        JsonElement plan = await JsonAsync($"/tv/v2/plan/{vaultId}/xmen/{fileId}?caps=avc,hevc,aac,mp3,mp4,webm,hls", token);
        Assert.Equal("remux", plan.GetProperty("mode").GetString());
        Assert.True(plan.GetProperty("hls").GetBoolean());
        string start = plan.GetProperty("url").GetString()!;
        Assert.StartsWith("/tv/v2/hls/", start);

        JsonElement session = await JsonAsync(start + "&start=2", token);
        Assert.Equal(2, session.GetProperty("start").GetDouble());
        string playlistUrl = session.GetProperty("url").GetString()!;
        Assert.Matches("^/tv/v2/hls/s/[0-9a-f]{32}/index.m3u8$", playlistUrl);
        Assert.Equal(1, _server.Hls.Count);

        // The player fetches the playlist and its segments with no token; wait for ffmpeg to finish.
        string playlist = "";
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (!playlist.Contains("#EXT-X-ENDLIST") && waited.Elapsed < TimeSpan.FromSeconds(20))
        {
            using HttpResponseMessage list = await GetAsync(playlistUrl, null);
            Assert.Equal(HttpStatusCode.OK, list.StatusCode);
            Assert.Equal("application/vnd.apple.mpegurl", list.Content.Headers.ContentType!.MediaType);
            playlist = await list.Content.ReadAsStringAsync();
            await Task.Delay(200);
        }
        Assert.Contains("#EXT-X-PLAYLIST-TYPE:EVENT", playlist);
        Assert.Contains("init.mp4", playlist);
        string folder = playlistUrl[..playlistUrl.LastIndexOf('/')];
        string joined = Path.Combine(_base, "joined.mp4");
        await using (FileStream output = File.Create(joined))
        {
            foreach (string name in new[] { "init.mp4" }.Concat(playlist.Split('\n').Select(l => l.Trim()).Where(l => l.EndsWith(".m4s"))))
            {
                using HttpResponseMessage part = await GetAsync($"{folder}/{name}", null);
                Assert.Equal(HttpStatusCode.OK, part.StatusCode);
                await (await part.Content.ReadAsStreamAsync()).CopyToAsync(output);
            }
        }
        Vault.Core.Probe.ProbeResult probe = await Vault.Core.Probe.MediaProbe.ProbeAsync(_server.Playback.Ffprobe!, joined);
        Assert.Equal(["h264", "aac"], probe.Streams.Select(s => s.Codec));
        Assert.InRange(probe.DurationSeconds, 3.0, 4.6);

        // Only the session's own files; nothing else in its folder or outside it.
        foreach (string bad in new[] { $"{folder}/index.m3u8.tmp", $"{folder}/..%2F..%2Fsecret.txt", "/tv/v2/hls/s/0123456789abcdef0123456789abcdef/index.m3u8" })
        {
            using HttpResponseMessage refused = await GetAsync(bad, null);
            Assert.True(refused.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest, $"{bad}: {refused.StatusCode}");
        }
        using (HttpResponseMessage unpaired = await GetAsync(start, null))
            Assert.Equal(HttpStatusCode.Unauthorized, unpaired.StatusCode);

        // A seek starts a new session and ends the device's old one.
        string next = (await JsonAsync(start + "&start=4", token)).GetProperty("url").GetString()!;
        Assert.NotEqual(playlistUrl, next);
        using (HttpResponseMessage old = await GetAsync(playlistUrl, null))
            Assert.Equal(HttpStatusCode.NotFound, old.StatusCode);
        Assert.Equal(1, _server.Hls.Count);

        // Idle sessions end and their folder goes.
        _server.Hls.Sweep(DateTime.UtcNow + TvHls.IdleTimeout + TimeSpan.FromSeconds(5));
        Assert.Equal(0, _server.Hls.Count);
        Assert.Empty(Directory.Exists(_server.Hls.Root) ? Directory.EnumerateFileSystemEntries(_server.Hls.Root) : []);
        Assert.True(_server.KeepAwake.Active); // something was streamed just now
    }

    /// <summary>Asks for the device's MP4 until it is ready (phase 128); its URL.</summary>
    private async Task<string> PreparedMp4Async(string url, string token)
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (waited.Elapsed < TimeSpan.FromSeconds(30))
        {
            JsonElement answer = await JsonAsync(url, token);
            Assert.InRange(answer.GetProperty("progress").GetDouble(), 0, 1);
            Assert.InRange(answer.GetProperty("durationMs").GetInt64(), 5900, 6100);
            if (answer.GetProperty("ready").GetBoolean())
                return answer.GetProperty("url").GetString()!;
            Assert.False(answer.TryGetProperty("url", out _));
            await Task.Delay(100);
        }
        throw new TimeoutException("the MP4 was not ready in 30 s");
    }

    private string[] Mp4Files() => Directory.Exists(_server.Files.Root) ? Directory.GetFiles(_server.Files.Root) : [];

    [Fact]
    public async Task BrowsersGetAnMkvAsOneMp4WithRanges()
    {
        if (MakeAc3Clip() is not { } fileId)
            return; // no ffmpeg on this machine
        string token = await PairAsync("browser", "Xbox Series S");
        string vaultId = _master.Vaults.Single().Id;

        JsonElement plan = await JsonAsync($"/tv/v2/plan/{vaultId}/xmen/{fileId}?caps=avc,aac,mp3,mp4,hls,file", token);
        Assert.Equal("file", plan.GetProperty("mode").GetString());
        Assert.Equal("MKV file repackaged as MP4, AC-3 audio to AAC", plan.GetProperty("reason").GetString());
        Assert.True(plan.GetProperty("seekable").GetBoolean());
        Assert.False(plan.TryGetProperty("hls", out _));
        string prepare = plan.GetProperty("url").GetString()!;
        Assert.StartsWith("/tv/v2/file/", prepare);
        Assert.DoesNotContain("ac=copy", prepare);
        using (HttpResponseMessage unpaired = await GetAsync(prepare, null))
            Assert.Equal(HttpStatusCode.Unauthorized, unpaired.StatusCode);

        string mp4 = await PreparedMp4Async(prepare, token);
        Assert.Matches("^/tv/v2/mp4/[0-9a-f]{32}/video.mp4$", mp4);
        Assert.Single(Mp4Files());
        Assert.Equal(mp4, await PreparedMp4Async(prepare, token)); // asked again: the same MP4

        // Ranges, with no token (the id is the key), like a file on the drive.
        long size;
        using (HttpResponseMessage part = await GetAsync(mp4, null, "bytes=0-99"))
        {
            Assert.Equal(HttpStatusCode.PartialContent, part.StatusCode);
            Assert.Equal("video/mp4", part.Content.Headers.ContentType!.MediaType);
            Assert.Equal(100, (await part.Content.ReadAsByteArrayAsync()).Length);
            size = part.Content.Headers.ContentRange!.Length!.Value;
            Assert.Equal(new FileInfo(Mp4Files().Single()).Length, size);
        }
        using (HttpResponseMessage tail = await GetAsync(mp4, null, $"bytes={size - 50}-"))
            Assert.Equal(50, (await tail.Content.ReadAsByteArrayAsync()).Length);
        string saved = Path.Combine(_base, "whole.mp4");
        using (HttpResponseMessage whole = await GetAsync(mp4, null))
            await File.WriteAllBytesAsync(saved, await whole.Content.ReadAsByteArrayAsync());
        Vault.Core.Probe.ProbeResult probe = await Vault.Core.Probe.MediaProbe.ProbeAsync(_server.Playback.Ffprobe!, saved);
        Assert.Equal(["h264", "aac"], probe.Streams.Select(s => s.Codec));
        Assert.InRange(probe.DurationSeconds, 5.8, 6.3);
        byte[] head = File.ReadAllBytes(saved)[..64];
        Assert.Contains("moov", Encoding.ASCII.GetString(File.ReadAllBytes(saved)[..4096])); // the index is at the front
        Assert.Equal("ftyp", Encoding.ASCII.GetString(head, 4, 4));
        using (HttpResponseMessage unknown = await GetAsync("/tv/v2/mp4/0123456789abcdef0123456789abcdef/video.mp4", null))
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);

        // Another audio choice is another MP4: the device's first one is deleted. Still one file.
        JsonElement withAc3 = await JsonAsync($"/tv/v2/plan/{vaultId}/xmen/{fileId}?caps=avc,aac,ac3,mp4,hls,file", token);
        Assert.Equal("MKV file repackaged as MP4", withAc3.GetProperty("reason").GetString());
        string copyUrl = withAc3.GetProperty("url").GetString()!;
        Assert.EndsWith("&ac=copy", copyUrl);
        string copied = await PreparedMp4Async(copyUrl, token);
        Assert.NotEqual(mp4, copied);
        using (HttpResponseMessage old = await GetAsync(mp4, null))
            Assert.Equal(HttpStatusCode.NotFound, old.StatusCode);
        Assert.Single(Mp4Files());
        Assert.Equal(1, _server.Files.Count);

        // An HLS stream for the device ends its MP4.
        JsonElement hlsPlan = await JsonAsync($"/tv/v2/plan/{vaultId}/xmen/{fileId}?caps=avc,aac,mp4,hls", token);
        Assert.Equal("remux", hlsPlan.GetProperty("mode").GetString()); // a Vault Mobile without "file": HLS, as before
        await JsonAsync(hlsPlan.GetProperty("url").GetString()! + "&start=0", token);
        Assert.Equal(0, _server.Files.Count);
        Assert.Empty(Mp4Files());

        // Closing the player (stop) ends both at once.
        await PreparedMp4Async(prepare, token);
        Assert.Equal(1, _server.Files.Count);
        using (var stopRequest = new HttpRequestMessage(HttpMethod.Post, "/tv/v2/stop"))
        {
            stopRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using HttpResponseMessage stopped = await _http.SendAsync(stopRequest);
            Assert.Equal(HttpStatusCode.OK, stopped.StatusCode);
        }
        Assert.Equal(0, _server.Files.Count);
        Assert.Equal(0, _server.Hls.Count);
        Assert.Empty(Mp4Files());

        // Idle for 15 minutes: deleted.
        await PreparedMp4Async(prepare, token);
        _server.Files.Sweep(DateTime.UtcNow + TvFileCache.IdleTimeout - TimeSpan.FromMinutes(1));
        Assert.Equal(1, _server.Files.Count);
        _server.Files.Sweep(DateTime.UtcNow + TvFileCache.IdleTimeout + TimeSpan.FromSeconds(5));
        Assert.Equal(0, _server.Files.Count);
        Assert.Empty(Mp4Files());
    }

    [Fact]
    public void TheMp4FolderIsEmptiedWhenTheMasterStartsAndExits()
    {
        string root = Path.Combine(_base, "mp4-left");
        Directory.CreateDirectory(root);
        File.WriteAllBytes(Path.Combine(root, "left-over.mp4"), new byte[10]);
        var files = new TvFileCache(_server.Playback, root);
        Assert.False(Directory.Exists(root));
        Directory.CreateDirectory(root);
        File.WriteAllBytes(Path.Combine(root, "x.mp4.part"), new byte[10]);
        files.Dispose();
        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public async Task TextSubtitlesAreServedAsWebVtt()
    {
        if (MakeAc3Clip(subtitles: true) is not { } fileId)
            return; // no ffmpeg on this machine
        string token = await PairAsync("browser", "Tab S7");
        string vaultId = _master.Vaults.Single().Id;

        JsonElement plan = await JsonAsync($"/tv/v2/plan/{vaultId}/xmen/{fileId}?caps=avc,aac,mp4,hls", token);
        JsonElement sub = Assert.Single(plan.GetProperty("subtitles").EnumerateArray());
        Assert.Equal("English", sub.GetProperty("label").GetString());
        string url = sub.GetProperty("url").GetString()!;
        Assert.StartsWith("/tv/v2/subs/", url);

        using HttpResponseMessage vtt = await GetAsync(url, token);
        Assert.Equal(HttpStatusCode.OK, vtt.StatusCode);
        Assert.Equal("text/vtt", vtt.Content.Headers.ContentType!.MediaType);
        string text = await vtt.Content.ReadAsStringAsync();
        Assert.StartsWith("WEBVTT", text);
        Assert.Contains("00:01.000 --> 00:03.000", text);
        Assert.Contains("the best there is", text);

        using (HttpResponseMessage again = await GetAsync(url + $"&t={token}", null))
            Assert.Equal(text, await again.Content.ReadAsStringAsync()); // a <track> element sends the token in the URL
        using (HttpResponseMessage audio = await GetAsync(url.Replace("s=2", "s=1"), token))
            Assert.Equal(HttpStatusCode.NotFound, audio.StatusCode); // stream 1 is the audio
    }

    // --- Phase 69: progress from the TV ---------------------------------------------------------------

    private async Task<HttpResponseMessage> ReportAsync(string streamUrl, string? token, long positionMs, long durationMs, string? evt = null)
    {
        var form = new Dictionary<string, string> { ["positionMs"] = positionMs.ToString(), ["durationMs"] = durationMs.ToString() };
        if (evt is not null)
            form["event"] = evt;
        var request = new HttpRequestMessage(HttpMethod.Post, streamUrl.Replace("/tv/v1/stream/", "/tv/v1/progress/")) { Content = new FormUrlEncodedContent(form) };
        if (token is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await _http.SendAsync(request);
    }

    /// <summary>Logan's progress straight from the vault's own library.db (what the vault's own app reads).</summary>
    private WatchProgress? LoganInVaultDb()
    {
        MasterVault vault = _master.Vaults.Single();
        SqliteConnection.ClearAllPools();
        return new LibraryDb(vault.Paths!.DatabasePath).GetProgress("xmen", "Films/Logan (2017).mkv");
    }

    [Fact]
    public async Task ProgressFromTheTvGoesIntoTheVaultsOwnDatabaseAndBack()
    {
        string token = await PairAsync();
        string file = await LoganFileAsync(token);
        int changes = 0;
        _master.Changed += () => changes++;

        using (HttpResponseMessage saved = await ReportAsync(file, token, 1_234_000, 8_220_000, "stop"))
        {
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
            Assert.True(JsonDocument.Parse(await saved.Content.ReadAsStringAsync()).RootElement.GetProperty("saved").GetBoolean());
        }
        Assert.Equal(1_234_000, LoganInVaultDb()!.PositionMs);
        Assert.Equal(1, changes); // the master hub's Tonight row updates too

        JsonElement cont = await JsonAsync("/tv/v1/continue", token);
        JsonElement tile = Assert.Single(cont.EnumerateArray());
        Assert.Equal("Logan", tile.GetProperty("title").GetString());
        Assert.Equal(file, tile.GetProperty("file").GetString());
        Assert.Equal(1_234_000, tile.GetProperty("positionMs").GetInt64());

        string vaultId = _master.Vaults.Single().Id;
        JsonElement titles = await JsonAsync($"/tv/v1/vaults/{vaultId}/titles", token);
        string entry = titles.EnumerateArray().Single(t => t.GetProperty("title").GetString() == "Logan").GetProperty("entry").GetString()!;
        JsonElement progress = (await JsonAsync($"/tv/v1/vaults/{vaultId}/titles/xmen/{entry}", token)).GetProperty("versions")[0].GetProperty("progress");
        Assert.Equal(1_234_000, progress.GetProperty("positionMs").GetInt64());
        Assert.Equal(8_220_000, progress.GetProperty("durationMs").GetInt64());
        Assert.False(progress.GetProperty("watched").GetBoolean());

        // Played to the end: watched, and gone from Continue Watching.
        using (HttpResponseMessage end = await ReportAsync(file, token, 8_220_000, 8_220_000, "end"))
            Assert.Equal(HttpStatusCode.OK, end.StatusCode);
        Assert.True(LoganInVaultDb()!.Watched);
        Assert.Empty((await JsonAsync("/tv/v1/continue", token)).EnumerateArray());
    }

    [Fact]
    public async Task PeriodicReportsAreHeldBackAndTheLatestIsSavedLater()
    {
        string token = await PairAsync();
        string file = await LoganFileAsync(token);

        using (HttpResponseMessage first = await ReportAsync(file, token, 100_000, 8_220_000))
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        using (HttpResponseMessage held = await ReportAsync(file, token, 110_000, 8_220_000, "tick"))
        {
            Assert.Equal(HttpStatusCode.Accepted, held.StatusCode);
            Assert.True(JsonDocument.Parse(await held.Content.ReadAsStringAsync()).RootElement.GetProperty("held").GetBoolean());
        }
        using (HttpResponseMessage held = await ReportAsync(file, token, 120_000, 8_220_000))
            Assert.Equal(HttpStatusCode.Accepted, held.StatusCode);
        Assert.Equal(100_000, LoganInVaultDb()!.PositionMs); // the drive is not written every 10 s

        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (LoganInVaultDb()!.PositionMs != 120_000 && waited.Elapsed < TimeSpan.FromSeconds(5))
            await Task.Delay(100);
        Assert.Equal(120_000, LoganInVaultDb()!.PositionMs); // the latest held position, once the window ended

        // A pause is saved at once, even inside the window.
        using (HttpResponseMessage pause = await ReportAsync(file, token, 125_000, 8_220_000, "pause"))
            Assert.Equal(HttpStatusCode.OK, pause.StatusCode);
        Assert.Equal(125_000, LoganInVaultDb()!.PositionMs);
    }

    [Fact]
    public async Task HeldProgressIsSavedWhenTheServerStops()
    {
        string token = await PairAsync();
        string file = await LoganFileAsync(token);
        using (HttpResponseMessage first = await ReportAsync(file, token, 200_000, 8_220_000))
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        using (HttpResponseMessage held = await ReportAsync(file, token, 210_000, 8_220_000))
            Assert.Equal(HttpStatusCode.Accepted, held.StatusCode);
        _server.Dispose();
        Assert.Equal(210_000, LoganInVaultDb()!.PositionMs);
    }

    [Fact]
    public async Task ProgressIsRefusedForAnythingButCatalogFilesOfAWritableOnlineVault()
    {
        string token = await PairAsync();
        string file = await LoganFileAsync(token);
        string vaultId = _master.Vaults.Single().Id;

        using (HttpResponseMessage unpaired = await ReportAsync(file, null, 60_000, 8_220_000, "stop"))
            Assert.Equal(HttpStatusCode.Unauthorized, unpaired.StatusCode);
        using (HttpResponseMessage noDuration = await ReportAsync(file, token, 60_000, 0, "stop"))
            Assert.Equal(HttpStatusCode.BadRequest, noDuration.StatusCode);
        using (HttpResponseMessage negative = await ReportAsync(file, token, -5, 8_220_000, "stop"))
            Assert.Equal(HttpStatusCode.BadRequest, negative.StatusCode);
        foreach (string other in new[]
                 {
                     $"/tv/v1/stream/{vaultId}/xmen/{TvApi.FileId("pack.json")}",
                     $"/tv/v1/stream/{vaultId}/xmen/{TvApi.FileId("../../../secret.txt")}",
                     $"/tv/v1/stream/{vaultId}/other-pack/{TvApi.FileId("Films/Logan (2017).mkv")}",
                     $"/tv/v1/stream/no-such-vault/xmen/{TvApi.FileId("Films/Logan (2017).mkv")}",
                 })
        {
            using HttpResponseMessage refused = await ReportAsync(other, token, 60_000, 8_220_000, "stop");
            Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
        }
        using (HttpResponseMessage get = await GetAsync(file.Replace("/stream/", "/progress/"), token))
            Assert.Equal(HttpStatusCode.NotFound, get.StatusCode);
        Assert.Null(LoganInVaultDb());

        // Unplugged: a clear answer, nothing saved.
        Directory.Move(Path.Combine(_base, "G"), Path.Combine(_base, "G-unplugged"));
        SqliteConnection.ClearAllPools();
        _master.Refresh();
        using (HttpResponseMessage offline = await ReportAsync(file, token, 60_000, 8_220_000, "stop"))
        {
            Assert.Equal(HttpStatusCode.Conflict, offline.StatusCode);
            Assert.Contains("not plugged in", await offline.Content.ReadAsStringAsync());
        }
    }

    [Fact]
    public async Task DiscoveryAnswersOnTheSamePort()
    {
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        await udp.SendAsync(Encoding.ASCII.GetBytes(TvServer.DiscoveryQuestion), new IPEndPoint(IPAddress.Loopback, _server.Port));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        UdpReceiveResult reply = await udp.ReceiveAsync(timeout.Token);

        JsonElement answer = JsonDocument.Parse(reply.Buffer).RootElement;
        Assert.Equal("vault-master", answer.GetProperty("app").GetString());
        Assert.Equal(_server.Port, answer.GetProperty("port").GetInt32());
        Assert.Equal("Test PC", answer.GetProperty("name").GetString());
    }

    [Theory]
    [InlineData("Films/Logan (2017).mkv")]
    [InlineData("../../Action/10,000 BC (2008).mp4")]
    [InlineData("Séries/Été ?/E01+2.MKV")]
    public void FileIdsRoundTripAndKeepTheExtension(string relative)
    {
        string id = TvApi.FileId(relative);
        Assert.Matches(@"^[A-Za-z0-9_-]+(\.[a-z0-9]+)?$", id);
        Assert.EndsWith(Path.GetExtension(relative).ToLowerInvariant(), id);
        Assert.Equal(relative, TvApi.RelativePathOf(id));
    }

    [Theory]
    [InlineData("bytes=0-99", 1000, true, 0, 99)]
    [InlineData("bytes=900-", 1000, true, 900, 999)]
    [InlineData("bytes=-10", 1000, true, 990, 999)]
    [InlineData("bytes=-5000", 1000, true, 0, 999)]
    [InlineData("bytes=500-99999", 1000, true, 500, 999)]
    [InlineData("bytes=0-1,5-9", 1000, true, 0, 1)]
    [InlineData("bytes=1000-", 1000, false, 0, 0)]
    [InlineData("bytes=50-10", 1000, false, 0, 0)]
    [InlineData("bytes=-0", 1000, false, 0, 0)]
    [InlineData("items=0-1", 1000, false, 0, 0)]
    [InlineData("bytes=0-", 0, false, 0, 0)]
    public void RangesParse(string header, long size, bool ok, long start, long end)
    {
        Assert.Equal(ok, TvServer.TryParseRange(header, size, out long s, out long e));
        if (ok)
            Assert.Equal((start, end), (s, e));
    }

    [Theory]
    [InlineData("192.168.1.20", true)]
    [InlineData("10.0.0.9", true)]
    [InlineData("172.20.1.1", true)]
    [InlineData("127.0.0.1", true)]
    [InlineData("::1", true)]
    [InlineData("fe80::1", true)]
    [InlineData("fd12::5", true)]
    [InlineData("8.8.8.8", false)]
    [InlineData("172.32.0.1", false)]
    [InlineData("2001:4860::8888", false)]
    public void OnlyHomeNetworkAddressesAreServed(string address, bool home) =>
        Assert.Equal(home, TvServer.IsHomeNetwork(IPAddress.Parse(address)));

    // --- Phase 106: away from home through tailscale serve ----------------------------------------------

    private async Task<HttpResponseMessage> AwayGetAsync(string path, string? token)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.TryAddWithoutValidation(TvServer.TailscaleUserHeader, "owner@example.com");
        if (token is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await _http.SendAsync(request);
    }

    [Fact]
    public async Task AwayRequestsAreRefusedUntilAwayAccessIsOnAndStillNeedATokenAfter()
    {
        string token = await PairAsync();
        Assert.False(_master.Settings.AwayAccess);
        foreach (string path in new[] { "/tv/v1/info", "/tv/v1/vaults" })
        {
            using HttpResponseMessage refused = await AwayGetAsync(path, token);
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Contains("away access is off on Test PC", await refused.Content.ReadAsStringAsync());
        }
        using (HttpResponseMessage home = await GetAsync("/tv/v1/vaults", token))
            Assert.Equal(HttpStatusCode.OK, home.StatusCode); // the home network is unchanged

        _master.Settings.AwayAccess = true;
        using (HttpResponseMessage info = await AwayGetAsync("/tv/v1/info", null))
            Assert.Equal(HttpStatusCode.OK, info.StatusCode);
        using (HttpResponseMessage noToken = await AwayGetAsync("/tv/v1/vaults", null))
            Assert.Equal(HttpStatusCode.Unauthorized, noToken.StatusCode);
        using (HttpResponseMessage vaults = await AwayGetAsync("/tv/v1/vaults", token))
            Assert.Equal(HttpStatusCode.OK, vaults.StatusCode);
    }

    [Fact]
    public async Task AFileAboveTheAwayCapIsConvertedUnderIt()
    {
        if (MakeAc3Clip("1920x1080", 3) is not { } fileId)
            return; // no ffmpeg on this machine
        _master.Settings.AwayAccess = true;
        string token = await PairAsync();
        string vaultId = _master.Vaults.Single().Id;

        // At home with no cap the clip plays as it is; away with a 500 kbit/s cap it is converted to 720p under it.
        JsonElement home = await JsonAsync($"/tv/v1/plan/{vaultId}/xmen/{fileId}?caps=avc,aac,ac3", token);
        Assert.Equal("direct", home.GetProperty("mode").GetString());
        using HttpResponseMessage planResponse = await AwayGetAsync($"/tv/v1/plan/{vaultId}/xmen/{fileId}?caps=avc,aac,ac3&maxKbps=500", token);
        Assert.Equal(HttpStatusCode.OK, planResponse.StatusCode);
        JsonElement plan = JsonDocument.Parse(await planResponse.Content.ReadAsStringAsync()).RootElement.Clone();
        Assert.Equal("transcode", plan.GetProperty("mode").GetString());
        Assert.Matches(@"^[\d.]+ Mbit/s file converted to 720p at 0\.5 Mbit/s$", plan.GetProperty("reason").GetString());
        string url = plan.GetProperty("url").GetString()!;
        Assert.Contains("&v=h264", url);
        Assert.EndsWith("&kbps=500", url);

        using HttpResponseMessage response = await AwayGetAsync(url, token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        string saved = Path.Combine(_base, "away.ts");
        await File.WriteAllBytesAsync(saved, await response.Content.ReadAsByteArrayAsync());
        Vault.Core.Probe.ProbeResult probe = await Vault.Core.Probe.MediaProbe.ProbeAsync(_server.Playback.Ffprobe!, saved);
        Assert.Equal(720, probe.Streams.Single(s => s.Type == "video").Height);
    }

    [Theory]
    [InlineData("127.0.0.1", true, true)]
    [InlineData("::1", true, true)]
    [InlineData("::ffff:127.0.0.1", true, true)]
    [InlineData("127.0.0.1", false, false)] // a local program without the header: the home network as before
    [InlineData("10.0.0.66", true, false)] // the header from the home network means nothing
    public void OnlyLoopbackWithTailscalesHeaderIsAway(string address, bool header, bool away)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (header)
            headers["tailscale-user-login"] = "owner@example.com";
        Assert.Equal(away, TvServer.IsAway(IPAddress.Parse(address), headers));
    }

    [Theory]
    [InlineData(null, false, 0)]
    [InlineData("4000", false, 4000)]
    [InlineData(null, true, 8000)]
    [InlineData("4000", true, 4000)]
    [InlineData("40000", true, 8000)] // never above 8 Mbit/s away
    [InlineData("100", true, 500)]
    [InlineData("junk", true, 8000)]
    public void AwayStreamsAreCappedAt8Mbits(string? asked, bool away, int kbps) =>
        Assert.Equal(kbps, TvServer.KbpsFor(asked, away));

    // --- Phase 107: Vault Mobile's own files ------------------------------------------------------------

    [Fact]
    public async Task TheMobileAppIsServedAtAppWithoutAToken()
    {
        using (HttpResponseMessage root = await _http.SendAsync(new HttpRequestMessage(HttpMethod.Get, "/")))
            Assert.Equal("/app/", root.RequestMessage!.RequestUri!.AbsolutePath); // "/" redirects to the app

        using HttpResponseMessage page = await GetAsync("/app/", null);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Equal("text/html", page.Content.Headers.ContentType!.MediaType);
        Assert.Contains("default-src 'self'", page.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal("no-cache", page.Headers.CacheControl!.ToString());
        Assert.Contains("manifest.webmanifest", await page.Content.ReadAsStringAsync());

        foreach ((string name, string type) in new[] { ("app.js", "text/javascript"), ("app.css", "text/css"), ("sw.js", "text/javascript"),
                     ("manifest.webmanifest", "application/manifest+json"), ("icons/icon-512.png", "image/png"), ("icons/apple-touch-icon.png", "image/png") })
        {
            using HttpResponseMessage file = await GetAsync("/app/" + name, null);
            Assert.Equal(HttpStatusCode.OK, file.StatusCode);
            Assert.Equal(type, file.Content.Headers.ContentType!.MediaType);
        }
        // The service worker's cache is named after this build.
        string sw = await _http.GetStringAsync("/app/sw.js");
        Assert.Contains($"const VERSION = '{MobileApp.Version}';", sw);
        Assert.DoesNotContain(MobileApp.VersionMarker, sw);
        Assert.Matches("^[0-9a-f]{12}$", MobileApp.Version);
        using JsonDocument manifest = JsonDocument.Parse(await _http.GetStringAsync("/app/manifest.webmanifest"));
        Assert.Equal("/app/", manifest.RootElement.GetProperty("start_url").GetString());

        using (HttpResponseMessage missing = await GetAsync("/app/../secret.txt", null))
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        using (HttpResponseMessage missing = await GetAsync("/app/nothing.js", null))
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        using (HttpResponseMessage post = await _http.PostAsync("/app/app.js", new StringContent("")))
            Assert.Equal(HttpStatusCode.MethodNotAllowed, post.StatusCode);
    }

    [Fact]
    public async Task TheMobileAppIsBehindAwayAccessToo()
    {
        using (HttpResponseMessage off = await AwayGetAsync("/app/", null))
            Assert.Equal(HttpStatusCode.Forbidden, off.StatusCode);
        _master.Settings.AwayAccess = true;
        using HttpResponseMessage on = await AwayGetAsync("/app/", null);
        Assert.Equal(HttpStatusCode.OK, on.StatusCode);
    }

    [Fact]
    public void TheMobileAppHasItsFiles() =>
        Assert.Superset(new HashSet<string> { "index.html", "app.js", "app.css", "sw.js", "manifest.webmanifest", "icons/icon-192.png",
            "icons/icon-512.png", "icons/maskable-512.png", "icons/apple-touch-icon.png" }, MobileApp.Names.ToHashSet());
}
