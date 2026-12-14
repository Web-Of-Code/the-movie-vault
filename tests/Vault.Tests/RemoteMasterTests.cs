using System.Net;
using Microsoft.Data.Sqlite;
using Vault.Core;
using Vault.Library;
using Vault.Master;
using Vault.Packs;

namespace Vault.Tests;

/// <summary>
/// Phase 103: client mode's core. A real server (a master with an X-Men vault and its TV server on loopback) and a
/// client master in another folder, as on Laptop and Vault PC.
/// </summary>
[Collection(NetworkTimingCollection.Name)]
public sealed class RemoteMasterTests : IDisposable
{
    private const string Code = "135790";
    private readonly string _base = Path.Combine(Path.GetTempPath(), "movievault-client-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly byte[] _film = Enumerable.Range(0, 3000).Select(i => (byte)(i * 11 % 251)).ToArray();
    private readonly MasterLibrary _server;
    private TvServer _tv;
    private int _port;

    public RemoteMasterTests()
    {
        string drive = Path.Combine(_base, "G");
        var vault = new VaultPaths(Path.Combine(drive, "xmen-vault-app"));
        vault.EnsureLayout();
        string pack = Path.Combine(vault.PacksDir, "xmen");
        Directory.CreateDirectory(Path.Combine(pack, "Films"));
        File.Copy(Path.Combine(TempVault.RepoPacks, "xmen", "pack.json"), Path.Combine(pack, "pack.json"));
        File.Copy(Path.Combine(TempVault.RepoPacks, "xmen", "themes.json"), Path.Combine(pack, "themes.json"));
        File.WriteAllBytes(Path.Combine(pack, "Films", "Logan (2017).mkv"), _film);
        string art = Path.Combine(pack, ".cache", "art", "logan");
        Directory.CreateDirectory(Path.Combine(art, "sized"));
        File.WriteAllBytes(Path.Combine(art, "poster.jpg"), new byte[400]);
        File.WriteAllBytes(Path.Combine(art, "sized", "poster-420.jpg"), new byte[40]);
        var db = new LibraryDb(vault.DatabasePath);
        PackIndexer.ScanAll(vault, db);
        VaultIdentity.Ensure(vault, [new VaultPackRef("xmen", "X-Men")]);

        _server = new MasterLibrary(new MasterPaths(Path.Combine(_base, "Server")), () => [SearchRoot.ForFolder(drive)]);
        _server.Refresh();
        _tv = StartServer(0);
    }

    private TvServer StartServer(int port)
    {
        var pairing = new TvPairing(_server.Settings.TvDevices, () => _server.SaveSettings(), Code);
        var tv = new TvServer(_server, pairing, "Vault PC", progressWindow: TimeSpan.FromMilliseconds(300), hlsRoot: Path.Combine(_base, "hls"));
        tv.Start(port, IPAddress.Loopback);
        _port = tv.Port;
        return tv;
    }

    public void Dispose()
    {
        _tv.Dispose();
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_base, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private string Address => $"127.0.0.1:{_port}";

    /// <summary>Pairs a client master and returns it, refreshed once.</summary>
    private async Task<MasterLibrary> ClientAsync(string folder = "Client")
    {
        RemoteMaster.PairResult paired = await RemoteMaster.PairAsync(Address, _tv.Pairing.Code, "Laptop");
        Assert.Null(paired.Error);
        var client = new MasterLibrary(new MasterPaths(Path.Combine(_base, folder)), () => throw new InvalidOperationException("a client scans no drives"));
        client.Connect(paired.Server!);
        client.Refresh();
        return client;
    }

    private WatchProgress? LoganOnServer()
    {
        SqliteConnection.ClearAllPools();
        return new LibraryDb(_server.Vaults.Single().Paths!.DatabasePath).GetProgress("xmen", "Films/Logan (2017).mkv");
    }

    [Fact]
    public async Task PairingMakesAComputerDeviceAndTheClientListsTheServersVaults()
    {
        MasterLibrary client = await ClientAsync();

        TvDevice device = Assert.Single(_server.Settings.TvDevices);
        Assert.Equal(("Laptop", "computer"), (device.Name, device.Kind));
        Assert.True(client.IsClient);
        Assert.Equal("Vault PC", client.Settings.Server!.Name);
        Assert.Equal(Address, client.Settings.Server.Address);
        Assert.Contains("\"server\"", File.ReadAllText(client.Paths.SettingsPath));

        MasterVault vault = Assert.Single(client.Vaults);
        Assert.True(vault.IsRemote);
        Assert.True(vault.Online);
        Assert.Null(vault.Paths); // never the server's files
        Assert.Equal(_server.Vaults.Single().Id, vault.Id);
        Assert.Contains(vault.Snapshot.Titles, t => t.Title == "Logan");
        Assert.True(File.Exists(client.Paths.SnapshotPath(vault.Id)));

        // The hub's art was copied into the client's own art folder, where the hub looks for it.
        string poster = vault.Snapshot.Titles.Single(t => t.Title == "Logan").Poster!;
        Assert.Equal(40, new FileInfo(client.Paths.ArtPath(poster)).Length);
        Assert.Empty(client.Problems);
        Assert.Single(client.Search("logan"));
    }

    [Fact]
    public async Task PairingWithAWrongCodeOrNoServerSaysSo()
    {
        Assert.Contains("Wrong code", (await RemoteMaster.PairAsync(Address, "000000", "Laptop")).Error);
        using var nobody = new RefusingPort();
        Assert.Contains("No master answered", (await RemoteMaster.PairAsync(nobody.Address, Code, "Laptop")).Error);
        Assert.Empty(_server.Settings.TvDevices);
    }

    [Fact]
    public async Task TheCatalogIsRebuiltWithStreamUrlsAndImagesOnThisComputer()
    {
        MasterLibrary client = await ClientAsync();
        string id = client.Vaults.Single().Id;

        Catalog catalog = (await client.LoadRemoteCatalogAsync(id))!;
        LoadedPack pack = Assert.Single(catalog.Packs);
        Assert.Equal("xmen", pack.Manifest!.Id);
        Assert.StartsWith(client.Paths.DataDir, pack.Directory);
        Assert.NotNull(PackExtras.LoadThemes(pack).Value); // themes.json came along

        TitleCard logan = catalog.Titles.Single(t => t.Title == "Logan");
        Assert.True(logan.InVault);
        Assert.Equal("logan", logan.Entry.Id);
        FilmVersion version = Assert.Single(logan.Versions);
        Assert.Equal("Films/Logan (2017).mkv", version.RelativePath);
        Assert.StartsWith($"http://{Address}/tv/v1/stream/", version.FullPath);
        Assert.Equal(_server.Vaults.Single().Catalog!.Titles.Count, catalog.Titles.Count);
        Assert.Equal(_server.Vaults.Single().Catalog!.Shelves.Select(s => s.Id), catalog.Shelves.Select(s => s.Id));

        // The stream plays with the token, and not without it.
        using var http = new HttpClient();
        Assert.Equal(_film, await http.GetByteArrayAsync(client.Remote!.WithToken(version.FullPath)));
        using (HttpResponseMessage bare = await http.GetAsync(version.FullPath))
            Assert.Equal(HttpStatusCode.Unauthorized, bare.StatusCode);

        // Images: a path in the client's art folder, downloaded on demand (the server's 420-pixel copy of the poster).
        Assert.StartsWith(client.Paths.ArtDir, logan.PosterPath);
        Assert.False(File.Exists(logan.PosterPath));
        Assert.Equal(1, await client.Remote.FetchImagesAsync(catalog));
        Assert.Equal(40, new FileInfo(logan.PosterPath!).Length);
    }

    [Fact]
    public async Task TitleImagesAreOnlyThoseTheCatalogNames()
    {
        MasterLibrary client = await ClientAsync();
        string id = client.Vaults.Single().Id;
        using var http = new HttpClient { BaseAddress = new Uri($"http://{Address}") };
        http.DefaultRequestHeaders.Authorization = new("Bearer", client.Settings.Server!.Token);
        foreach (string path in new[] { "Packs/xmen/pack.json", "Vault/library.db", "../secret.txt", "Packs/xmen/.cache/art/logan/sized/poster-420.jpg" })
        {
            using HttpResponseMessage response = await http.GetAsync($"/tv/v2/img/{id}/xmen/logan/{TvApi.FileId(path)}");
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
        using HttpResponseMessage poster = await http.GetAsync($"/tv/v2/img/{id}/xmen/logan/{TvApi.FileId("Packs/xmen/.cache/art/logan/poster.jpg")}");
        Assert.Equal(HttpStatusCode.OK, poster.StatusCode);
    }

    [Fact]
    public async Task WhileTheServerIsOffTheSavedCatalogShowsAndItComesBack()
    {
        MasterLibrary client = await ClientAsync();
        string id = client.Vaults.Single().Id;
        Assert.NotNull(await client.LoadRemoteCatalogAsync(id));
        // No search of the real home network while the server is off (AutoConnectTests cover following it).
        var watcher = new RemoteWatcher(client, refreshEvery: TimeSpan.FromHours(1), find: _ => Task.FromResult<IReadOnlyList<FoundServer>>([]));

        int port = _port;
        _tv.Dispose();
        var off = new RefusingPort(port);
        DriveChange wentOff = watcher.Check(force: true)!;
        Assert.Equal(id, Assert.Single(wentOff.WentOffline).Id);
        MasterVault vault = Assert.Single(client.Vaults);
        Assert.False(vault.Online);
        Assert.Contains("Vault PC is off", Assert.Single(client.Problems));
        Assert.Contains(vault.Snapshot.Titles, t => t.Title == "Logan"); // still listed and searchable
        Assert.False(client.Remote!.Reachable);
        Assert.Contains(client.Vaults.Single().Snapshot.Titles, t => t.Title == "Logan");
        Assert.Contains((await client.LoadRemoteCatalogAsync(id))!.Titles, t => t.Title == "Logan"); // the kept copy

        // A fresh start while the server is off: the saved snapshots, offline.
        var restarted = new MasterLibrary(client.Paths);
        restarted.LoadSaved();
        Assert.True(Assert.Single(restarted.Vaults).IsRemote);
        Assert.False(restarted.Vaults[0].Online);

        Assert.Null(watcher.Check()); // not due, and the server does not answer yet
        off.Dispose();
        _tv = StartServer(port);
        DriveChange back = watcher.Check()!; // not due, but the server answers again: refreshed at once
        Assert.Equal(id, Assert.Single(back.CameOnline).Id);
        Assert.Empty(client.Problems);
    }

    [Fact]
    public async Task ProgressGoesThroughTheServerAndWaitsWhileItIsAway()
    {
        MasterLibrary client = await ClientAsync();
        MasterVault vault = client.Vaults.Single();

        Assert.True(await client.Remote!.SaveProgressAsync(vault.Id, "xmen", "Films/Logan (2017).mkv", 1_000_000, 8_220_000, "stop"));
        Assert.Equal(1_000_000, LoganOnServer()!.PositionMs);

        // Through MasterLibrary, as the player will (it returns at once).
        Assert.True(client.SaveProgress(vault, "xmen", "Films/Logan (2017).mkv", 1_100_000, 8_220_000));
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (LoganOnServer()!.PositionMs != 1_100_000 && waited.Elapsed < TimeSpan.FromSeconds(5))
            await Task.Delay(50);
        Assert.Equal(1_100_000, LoganOnServer()!.PositionMs);

        int port = _port;
        _tv.Dispose();
        var off = new RefusingPort(port);
        Assert.False(await client.Remote.SaveProgressAsync(vault.Id, "xmen", "Films/Logan (2017).mkv", 2_000_000, 8_220_000, "pause"));
        Assert.False(await client.Remote.SaveProgressAsync(vault.Id, "xmen", "Films/Logan (2017).mkv", 2_500_000, 8_220_000, "stop"));
        PendingProgress kept = Assert.Single(client.Remote.Pending()); // only the latest per file
        Assert.Equal(2_500_000, kept.PositionMs);
        Assert.Equal(1_100_000, LoganOnServer()!.PositionMs);

        off.Dispose();
        _tv = StartServer(port);
        client.Refresh(); // the server is back: the kept position goes
        Assert.Equal(2_500_000, LoganOnServer()!.PositionMs);
        Assert.Empty(client.Remote.Pending());
        Assert.False(File.Exists(client.Remote.PendingPath));

        // Continue Watching on the client shows it after the refresh.
        client.Refresh();
        Assert.Equal("Logan", Assert.Single(client.ContinueWatching()).Item.Title);
    }

    [Fact]
    public async Task ProgressTheServerWillNeverTakeIsDropped()
    {
        MasterLibrary client = await ClientAsync();
        string id = client.Vaults.Single().Id;
        Assert.False(await client.Remote!.SaveProgressAsync(id, "xmen", "Films/Not in the catalog.mkv", 1000, 9000));
        Assert.Empty(client.Remote.Pending());
    }

    [Fact]
    public async Task ARemovedComputerIsToldToPairAgain()
    {
        MasterLibrary client = await ClientAsync();
        Assert.True(_tv.Pairing.Remove(_tv.Pairing.Devices.Single().Id));
        client.Refresh();
        Assert.True(client.Remote!.Unpaired);
        Assert.False(client.Vaults.Single().Online);
        Assert.Contains("pair again", Assert.Single(client.Problems));

        client.Disconnect();
        Assert.False(client.IsClient);
        Assert.Null(MasterSettings.Load(client.Paths.SettingsPath).Server);
    }

    [Fact]
    public async Task DiscoveryFindsTheServer()
    {
        IReadOnlyList<FoundServer> found = await RemoteMaster.DiscoverAsync(TimeSpan.FromSeconds(1), _port, new IPEndPoint(IPAddress.Loopback, _port));
        FoundServer server = Assert.Single(found);
        Assert.Equal("Vault PC", server.Name);
        Assert.Equal(Address, server.Address);
    }

    [Theory]
    [InlineData("192.168.1.20", "http://192.168.1.20:8766/")]
    [InlineData("192.168.1.20:9000", "http://192.168.1.20:9000/")]
    [InlineData("http://vault-pc:8766", "http://vault-pc:8766/")]
    [InlineData(" vault-pc ", "http://vault-pc:8766/")]
    [InlineData("[fd00::5]:8766", "http://[fd00::5]:8766/")]
    public void AddressesParse(string typed, string expected) => Assert.Equal(expected, RemoteMaster.ParseAddress(typed).AbsoluteUri);

    [Fact]
    public void WireCatalogsRoundTripWithoutAServer()
    {
        MasterVault vault = _server.Vaults.Single();
        WireCatalog wire = CatalogWire.Build(vault)!;
        string json = TvApi.Serialize(wire);
        Assert.DoesNotContain(_base.Replace("\\", "\\\\"), json); // no server paths go out
        WireCatalog back = TvApi.Deserialize<WireCatalog>(json)!;
        Catalog catalog = CatalogWire.ToCatalog(back, Path.Combine(_base, "packs-copy"), url => "remote:" + url, url => "img:" + url);
        Assert.Equal(vault.Catalog!.Titles.Select(t => (t.PackId, t.EntryId, t.Title, t.InVault)), catalog.Titles.Select(t => (t.PackId, t.EntryId, t.Title, t.InVault)));
        Assert.Equal(vault.Catalog.LayoutShelves.Count, catalog.LayoutShelves.Count);
        Assert.StartsWith("remote:/tv/v1/stream/", catalog.Titles.Single(t => t.Title == "Logan").Versions[0].FullPath);
    }

    // --- Phase 104 -------------------------------------------------------------------------------------

    [Fact]
    public async Task TheHubSaysWhereVaultsAreOnAClient()
    {
        MasterLibrary client = await ClientAsync();
        MasterVault vault = client.Vaults.Single();
        Assert.Equal("Vault PC", MasterWords.ServerName(client));
        Assert.Equal("From Vault PC · 1 vault online", MasterWords.Status(client, false));
        Assert.Equal("FROM VAULT PC", MasterWords.Where(client, vault));

        int port = _port;
        _tv.Dispose();
        var off = new RefusingPort(port);
        client.Refresh();
        vault = client.Vaults.Single();
        Assert.Equal("Vault PC is off · showing its saved catalog", MasterWords.Status(client, false));
        Assert.Equal("VAULT PC IS OFF", MasterWords.OfflineButton(client, vault));
        Assert.Equal("Logan is on X-Men, which is on Vault PC, which is off. Turn it on to watch.", MasterWords.Offline(client, vault, "Logan"));
        off.Dispose();
        _tv = StartServer(port);

        // The server's own wording is unchanged.
        Assert.Null(MasterWords.ServerName(_server));
        Assert.Equal("1 drive · 1 online", MasterWords.Status(_server, false));
        Assert.Equal("G: DRIVE", MasterWords.Where(_server, _server.Vaults.Single()).Replace(_server.Vaults.Single().Snapshot.DriveLetter.TrimEnd(':'), "G"));
    }

    [Fact]
    public async Task TheClientAsksTheServerHowToPlayEachFile()
    {
        MasterLibrary client = await ClientAsync();
        Catalog catalog = (await client.LoadRemoteCatalogAsync(client.Vaults.Single().Id))!;
        string file = catalog.Titles.Single(t => t.Title == "Logan").Versions[0].FullPath;
        RemotePlay play = await client.Remote!.PlanAsync(file);
        Assert.False(play.Converted); // no ffprobe answer needed: a made-up file plays as it is
        Assert.Equal(client.Remote.WithToken(file), play.Url);
        using var http = new HttpClient();
        Assert.Equal(_film, await http.GetByteArrayAsync(play.Url));

        _tv.Dispose();
        var off = new RefusingPort(_port);
        RemotePlay away = await client.Remote.PlanAsync(file);
        Assert.Equal(client.Remote.WithToken(file), away.Url); // the server is away: the file as it is (the player says it failed)
        off.Dispose();
        _tv = StartServer(_port);
    }

    [Fact]
    public void TheServerNameComesFromMasterJson()
    {
        _server.Settings.Name = "Vault PC";
        Assert.Equal("Vault PC", _server.Settings.DisplayName);
        _server.Settings.Name = " ";
        Assert.Equal(Environment.MachineName, _server.Settings.DisplayName);
        _server.SaveSettings();
        Assert.DoesNotContain("displayName", File.ReadAllText(_server.Paths.SettingsPath));
    }
}
