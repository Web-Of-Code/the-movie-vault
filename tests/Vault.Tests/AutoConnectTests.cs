using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Vault.Library;
using Vault.Master;

namespace Vault.Tests;

/// <summary>
/// Phase 121: one code, then automatic. Finding the server past a VPN (each home network's broadcast, then a sweep),
/// the server's permanent id and a client following it to a new address, and paired names that never clash.
/// </summary>
[Collection(NetworkTimingCollection.Name)]
public sealed class AutoConnectTests : IDisposable
{
    private const string Code = "246810";
    private readonly string _base = Path.Combine(Path.GetTempPath(), "movievault-auto-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly MasterLibrary _server;
    private readonly TvServer _tv;

    public AutoConnectTests()
    {
        _server = new MasterLibrary(new MasterPaths(Path.Combine(_base, "Server")), () => []);
        _server.Refresh();
        var pairing = new TvPairing(_server.Settings.TvDevices, () => _server.SaveSettings(), Code);
        _tv = new TvServer(_server, pairing, "Vault PC", hlsRoot: Path.Combine(_base, "hls"));
        _tv.Start(0, IPAddress.Loopback, discovery: false);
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

    private string Address => $"127.0.0.1:{_tv.Port}";

    // --- home networks -------------------------------------------------------------------------------

    [Fact]
    public void AHomeNetworkHasItsOwnBroadcastAndHosts()
    {
        var net = new HomeNetwork(IPAddress.Parse("10.0.0.66"), 24);
        Assert.Equal(IPAddress.Parse("10.0.0.255"), net.Broadcast);
        List<IPAddress> hosts = [.. net.Hosts()];
        Assert.Equal(253, hosts.Count); // .1 to .254 without this computer
        Assert.DoesNotContain(IPAddress.Parse("10.0.0.66"), hosts);
        Assert.Contains(IPAddress.Parse("10.0.0.14"), hosts);

        Assert.Equal(IPAddress.Parse("192.168.1.3"), new HomeNetwork(IPAddress.Parse("192.168.1.1"), 30).Broadcast);
        Assert.Equal([IPAddress.Parse("192.168.1.2")], new HomeNetwork(IPAddress.Parse("192.168.1.1"), 30).Hosts()); // .0/30: .1 own, .2

        // A /16 is swept only in the /24 around this computer.
        List<IPAddress> wide = [.. new HomeNetwork(IPAddress.Parse("172.16.5.9"), 16).Hosts()];
        Assert.Equal(253, wide.Count);
        Assert.All(wide, a => Assert.StartsWith("172.16.5.", a.ToString()));
        Assert.Equal(IPAddress.Parse("172.16.255.255"), new HomeNetwork(IPAddress.Parse("172.16.5.9"), 16).Broadcast);
    }

    [Fact]
    public void OnlyPrivateAddressesAreHomeNetworks()
    {
        Assert.True(HomeNetwork.IsPrivate(IPAddress.Parse("10.0.0.14")));
        Assert.True(HomeNetwork.IsPrivate(IPAddress.Parse("172.20.1.1")));
        Assert.True(HomeNetwork.IsPrivate(IPAddress.Parse("192.168.0.2")));
        Assert.False(HomeNetwork.IsPrivate(IPAddress.Parse("100.101.1.2"))); // Tailscale
        Assert.False(HomeNetwork.IsPrivate(IPAddress.Parse("172.32.0.1")));
        Assert.False(HomeNetwork.IsPrivate(IPAddress.Parse("8.8.8.8")));
        Assert.False(HomeNetwork.IsPrivate(IPAddress.IPv6Loopback));
        Assert.All(HomeNetwork.Find(), n => Assert.InRange(n.PrefixLength, 16, 30));
    }

    // --- the server's id ----------------------------------------------------------------------------

    [Fact]
    public async Task TheServerHasAPermanentIdInInfoAndDiscovery()
    {
        Assert.Matches("^[0-9a-f]{16}$", _tv.Id);
        Assert.Equal(_tv.Id, MasterSettings.Load(_server.Paths.SettingsPath).ServerId); // saved on first start
        // The same id on the next start.
        using var again = new TvServer(new MasterLibrary(_server.Paths, () => []), new TvPairing([], () => { }), "Vault PC");
        Assert.Equal(_tv.Id, again.Id);

        using JsonDocument answer = JsonDocument.Parse(_tv.DiscoveryAnswer());
        Assert.Equal(_tv.Id, answer.RootElement.GetProperty("id").GetString());
        using var http = new HttpClient();
        using JsonDocument info = JsonDocument.Parse(await http.GetStringAsync($"http://{Address}/tv/v1/info"));
        Assert.Equal(_tv.Id, info.RootElement.GetProperty("id").GetString());
    }

    [Fact]
    public async Task DiscoveryAnswersWithTheId()
    {
        var pairing = new TvPairing([], () => { });
        using var tv = new TvServer(new MasterLibrary(new MasterPaths(Path.Combine(_base, "Other")), () => []), pairing, "Other");
        tv.Start(0, IPAddress.Loopback);
        IReadOnlyList<FoundServer> found = await RemoteMaster.DiscoverAsync(TimeSpan.FromSeconds(1), target: new IPEndPoint(IPAddress.Loopback, tv.Port));
        FoundServer server = Assert.Single(found);
        Assert.Equal(tv.Id, server.Id);
        Assert.Equal("Other", server.Name);
    }

    // --- the sweep ----------------------------------------------------------------------------------

    [Fact]
    public async Task TheSweepFindsTheServerByAskingItsInfo()
    {
        using var closed = new RefusingPort();
        IReadOnlyList<FoundServer> found = await RemoteMaster.ProbeAsync(
            [new IPEndPoint(IPAddress.Loopback, closed.Port), new IPEndPoint(IPAddress.Loopback, _tv.Port)], TimeSpan.FromSeconds(5));
        FoundServer server = Assert.Single(found);
        Assert.Equal(Address, server.Address);
        Assert.Equal("Vault PC", server.Name);
        Assert.Equal(_tv.Id, server.Id);
    }

    [Fact]
    public async Task TheSweepKeepsWhatAnsweredWhenTimeRunsOut()
    {
        // Addresses that never answer (TEST-NET-1) cannot hold the sweep past its time.
        var silent = Enumerable.Range(1, 40).Select(i => new IPEndPoint(IPAddress.Parse($"192.0.2.{i}"), 8766));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        IReadOnlyList<FoundServer> found = await RemoteMaster.ProbeAsync(silent.Append(new IPEndPoint(IPAddress.Loopback, _tv.Port)), TimeSpan.FromSeconds(3));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(6), $"took {watch.Elapsed}");
        Assert.Contains(found, f => f.Id == _tv.Id);
    }

    // --- pairing names ------------------------------------------------------------------------------

    [Fact]
    public void ANameTheServerAlreadyHasGetsTheModelThenANumber()
    {
        var now = DateTime.UtcNow;
        var pairing = new TvPairing([], () => { }, "111111") { ReservedNames = ["Vault PC", "DESKTOP-1"] };
        string NameOf(string name, string? model)
        {
            (_, string? token) = pairing.Pair(pairing.Code, name, now, "computer", model);
            return pairing.Device(token, null)!.Name;
        }

        Assert.Equal("DESKTOP-1 (Laptop X1)", NameOf("DESKTOP-1", "Laptop X1"));
        Assert.Equal("Laptop", NameOf("Laptop", "Laptop X1"));
        Assert.Equal("Laptop (ThinkPad X1)", NameOf("Laptop", "ThinkPad X1"));
        Assert.Equal("Laptop 2", NameOf("Laptop", null));
        Assert.Equal("vault pc (Galaxy)", NameOf("vault pc", "Galaxy"));
        Assert.Equal("DESKTOP-1 (Laptop X1) 2", NameOf("DESKTOP-1", "Laptop X1"));
    }

    [Fact]
    public async Task PairingOverHttpGivesTheIdAndAName()
    {
        RemoteMaster.PairResult paired = await RemoteMaster.PairAsync(Address, Code, Environment.MachineName, "Laptop X1");
        Assert.Null(paired.Error);
        Assert.Equal(_tv.Id, paired.Server!.Id);
        // The server's own Windows name is taken: this computer is told apart by its model.
        Assert.Contains(_tv.Pairing.Devices, d => d.Name == $"{Environment.MachineName} (Laptop X1)" && d.Kind == "computer");
    }

    // --- following the server -----------------------------------------------------------------------

    private MasterLibrary Client(RemoteServerSettings server)
    {
        var client = new MasterLibrary(new MasterPaths(Path.Combine(_base, "Client")), () => throw new InvalidOperationException("a client scans no drives"));
        client.Connect(server);
        return client;
    }

    [Fact]
    public async Task TheClientFollowsTheServerToANewAddress()
    {
        RemoteMaster.PairResult paired = await RemoteMaster.PairAsync(Address, Code, "Laptop");
        RemoteServerSettings server = paired.Server!;
        using var gone = new RefusingPort();
        string old = gone.Address; // where the server used to answer
        server.Address = old;
        MasterLibrary client = Client(server);
        client.Refresh();
        Assert.False(client.Remote!.Reachable);

        int searches = 0;
        string? moved = null;
        using var watcher = new RemoteWatcher(client, TimeSpan.FromHours(1), find: _ =>
        {
            searches++;
            return Task.FromResult<IReadOnlyList<FoundServer>>([new FoundServer("Someone else", "127.0.0.1:1", "ffff"), new FoundServer("Vault PC", Address, _tv.Id)]);
        }, searchEvery: TimeSpan.FromHours(1));
        watcher.Moved += a => moved = a;

        DriveChange? change = watcher.Check();
        Assert.NotNull(change); // found, moved and refreshed at once
        Assert.Equal(1, searches);
        Assert.Equal(Address, moved);
        Assert.True(client.Remote.Reachable);
        Assert.Equal(Address, client.Remote.Server.Address);
        Assert.Equal($"http://{Address}/", client.Remote.BaseUri.AbsoluteUri);
        Assert.Equal(Address, MasterSettings.Load(client.Paths.SettingsPath).Server!.Address); // saved

        // A URL made for the old address is played at the new one.
        RemotePlay play = await client.Remote.PlanAsync($"http://{old}/tv/v1/stream/x/xmen/abc");
        Assert.StartsWith($"http://{Address}/tv/v1/stream/x/xmen/abc?t=", play.Url);
    }

    [Fact]
    public void TheSearchWaitsBetweenTriesAndNeedsAnId()
    {
        using var gone = new RefusingPort();
        var noId = new RemoteServerSettings { Address = gone.Address, Name = "Vault PC", Token = "x" };
        MasterLibrary client = Client(noId);
        client.Refresh();
        int searches = 0;
        using var watcher = new RemoteWatcher(client, TimeSpan.FromHours(1), find: _ =>
        {
            searches++;
            return Task.FromResult<IReadOnlyList<FoundServer>>([]);
        }, searchEvery: TimeSpan.FromHours(1));
        watcher.Check();
        Assert.Equal(0, searches); // no id: nothing to know the server by

        noId.Id = "0123456789abcdef";
        watcher.Check();
        watcher.Check();
        Assert.Equal(1, searches); // once per 30 s (here an hour)
        Assert.Equal(noId.Address, client.Remote!.Server.Address);
    }

    [Fact]
    public async Task AClientPairedBeforeIdsLearnsIt()
    {
        RemoteMaster.PairResult paired = await RemoteMaster.PairAsync(Address, Code, "Laptop");
        RemoteServerSettings server = paired.Server!;
        server.Id = ""; // paired with an older server
        MasterLibrary client = Client(server);
        client.Refresh();
        using var watcher = new RemoteWatcher(client, TimeSpan.Zero);
        watcher.Check(force: true);
        Assert.Equal(_tv.Id, client.Remote!.Server.Id);
        Assert.Equal(_tv.Id, MasterSettings.Load(client.Paths.SettingsPath).Server!.Id);
    }
}
