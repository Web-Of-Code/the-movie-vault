using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Vault.Core;
using Vault.Library;

namespace Vault.Master;

/// <summary>The computer a client is connected to (master.json "server"). The token is the one pairing gave.</summary>
public sealed class RemoteServerSettings
{
    /// <summary>"192.168.1.20:8766" (a host name or address, and the port).</summary>
    public string Address { get; set; } = string.Empty;

    /// <summary>The server's own name ("Vault PC").</summary>
    public string Name { get; set; } = string.Empty;

    public string Token { get; set; } = string.Empty;

    /// <summary>The server's permanent id (phase 121): how the client knows it again at a new address. Empty when unknown.</summary>
    public string Id { get; set; } = string.Empty;
}

/// <summary>One of this computer's home networks: an adapter's private IPv4 address and its prefix length.</summary>
public sealed record HomeNetwork(IPAddress Address, int PrefixLength)
{
    /// <summary>The largest network swept address by address; a wider one is swept only in the /24 around this computer.</summary>
    public const int MaxSweepHosts = 1022;

    private uint Mask => PrefixLength == 0 ? 0 : uint.MaxValue << (32 - PrefixLength);

    private uint Own => BinaryPrimitives.ReadUInt32BigEndian(Address.GetAddressBytes());

    /// <summary>The network's own broadcast address (192.168.1.255 for 192.168.1.20/24).</summary>
    public IPAddress Broadcast => ToAddress(Own | ~Mask);

    /// <summary>Every other address of the network (the /24 around this computer when the network is wider).</summary>
    public IEnumerable<IPAddress> Hosts()
    {
        int prefix = (1L << (32 - PrefixLength)) - 2 > MaxSweepHosts ? 24 : PrefixLength;
        uint mask = uint.MaxValue << (32 - prefix);
        uint network = Own & mask;
        uint last = network | ~mask;
        for (uint a = network + 1; a < last; a++)
        {
            if (a != Own)
                yield return ToAddress(a);
        }
    }

    private static IPAddress ToAddress(uint value)
    {
        byte[] bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        return new IPAddress(bytes);
    }

    /// <summary>10/8, 172.16/12 and 192.168/16.</summary>
    public static bool IsPrivate(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork)
            return false;
        byte[] b = address.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168);
    }

    private static readonly string[] VpnWords = ["vpn", "nordlynx", "wireguard", "tailscale", "zerotier", "hamachi", "tap-", "tunnel"];

    /// <summary>
    /// This computer's home networks: adapters that are up, not loopback or a tunnel and not a VPN by name, with a
    /// private IPv4 address and a prefix from /16 to /30. A VPN's default route would otherwise carry the
    /// 255.255.255.255 broadcast away from the home network (phase 121: a VPN on the laptop).
    /// </summary>
    public static IReadOnlyList<HomeNetwork> Find()
    {
        var found = new List<HomeNetwork>();
        NetworkInterface[] adapters;
        try
        {
            adapters = NetworkInterface.GetAllNetworkInterfaces();
        }
        catch (NetworkInformationException)
        {
            return found;
        }
        foreach (NetworkInterface adapter in adapters)
        {
            if (adapter.OperationalStatus != OperationalStatus.Up
                || adapter.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel or NetworkInterfaceType.Ppp)
                continue;
            string label = (adapter.Name + " " + adapter.Description).ToLowerInvariant();
            if (VpnWords.Any(label.Contains))
                continue;
            foreach (UnicastIPAddressInformation unicast in adapter.GetIPProperties().UnicastAddresses)
            {
                if (IsPrivate(unicast.Address) && unicast.PrefixLength is >= 16 and <= 30)
                    found.Add(new HomeNetwork(unicast.Address, unicast.PrefixLength));
            }
        }
        return found;
    }
}

/// <summary>
/// What a client's player opens: <see cref="Url"/> (with the token). <see cref="Converted"/> streams (a file taller than
/// the server's limit) cannot seek by bytes: the player opens them again with "&amp;start=&lt;seconds&gt;" and counts from
/// there; <see cref="DurationMs"/> is then the file's length.
/// </summary>
public sealed record RemotePlay(string Url, bool Converted, long DurationMs, string? Reason);

/// <summary>A master that answered discovery.</summary>
public sealed record FoundServer(string Name, string Address, string Id = "");

/// <summary>A watch position the server has not taken yet (Master\progress-pending.json).</summary>
public sealed record PendingProgress(string Vault, string Pack, string RelativePath, long PositionMs, long DurationMs, string Event, DateTime SavedUtc);

/// <summary>
/// The client side of client mode (phase 103): the master on another computer, reached over the TV server's API
/// (docs/tv-api.md). It finds and pairs with the server, copies each vault's snapshot and the hub's art into this
/// computer's own Master folder (so the hub, search and Tonight read them as they read a local master's), fetches a
/// vault's catalog when its wing opens (kept too, for a fast start), and sends watch progress, keeping any the server
/// could not take and sending it again when the server is back. It never touches a vault's files or database.
/// </summary>
public sealed class RemoteMaster : IDisposable
{
    public const int DefaultPort = TvServer.DefaultPort;
    public const string PendingFileName = "progress-pending.json";

    private readonly MasterPaths _paths;
    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, string> _imageUrls = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _pendingGate = new(1, 1);

    /// <summary>The address requests are written against; <see cref="AddressHandler"/> sends them to <see cref="BaseUri"/>.</summary>
    private static readonly Uri RequestBase = new("http://vault-server.invalid/");

    private readonly HashSet<string> _formerAuthorities = new(StringComparer.OrdinalIgnoreCase);
    private volatile Uri _baseUri;

    public RemoteMaster(MasterPaths paths, RemoteServerSettings server, TimeSpan? timeout = null)
    {
        _paths = paths;
        Server = server;
        _baseUri = ParseAddress(server.Address);
        _http = new HttpClient(new AddressHandler(this)) { BaseAddress = RequestBase, Timeout = timeout ?? TimeSpan.FromSeconds(20) };
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", server.Token);
    }

    public RemoteServerSettings Server { get; }

    /// <summary>"http://192.168.1.20:8766/" (changes when <see cref="MoveTo"/> follows the server to a new address).</summary>
    public Uri BaseUri => _baseUri;

    /// <summary>
    /// The server answers at <paramref name="address"/> now (phase 121: found again by its id). Requests and URLs made
    /// for an earlier address go to the new one. The caller saves master.json.
    /// </summary>
    public void MoveTo(string address)
    {
        Uri next = ParseAddress(address);
        lock (_formerAuthorities)
            _formerAuthorities.Add(_baseUri.Authority);
        _baseUri = next;
        Server.Address = $"{next.Host}:{next.Port}";
    }

    private bool IsFormer(string authority)
    {
        lock (_formerAuthorities)
            return _formerAuthorities.Contains(authority);
    }

    /// <summary>Sends each request to the server's current address (requests use a stand-in, or a former address).</summary>
    private sealed class AddressHandler(RemoteMaster owner) : DelegatingHandler(new SocketsHttpHandler())
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri is { } uri && (uri.Host == RequestBase.Host || owner.IsFormer(uri.Authority)))
                request.RequestUri = new Uri(owner.BaseUri, uri.PathAndQuery);
            return base.SendAsync(request, cancellationToken);
        }
    }

    /// <summary>The server answered the last time it was asked.</summary>
    public bool Reachable { get; private set; }

    /// <summary>The server no longer knows this computer's token (it was removed there): pair again.</summary>
    public bool Unpaired { get; private set; }

    public DateTime? LastContactUtc { get; private set; }

    public string PendingPath => Path.Combine(_paths.DataDir, PendingFileName);

    /// <summary>Where a vault's catalog is kept on this computer.</summary>
    public string CatalogPath(string vaultId) => Path.Combine(_paths.SnapshotsDir, vaultId + ".catalog.json");

    /// <summary>Where a vault's pack files are written for the client's catalog.</summary>
    public string PacksDir(string vaultId) => Path.Combine(_paths.DataDir, "remote", vaultId, "packs");

    /// <summary>"host", "host:port" or "http://host:port" as the server's base address (port 8766 when none is given).</summary>
    public static Uri ParseAddress(string address)
    {
        string text = address.Trim();
        if (!text.Contains("://", StringComparison.Ordinal))
            text = "http://" + text;
        var uri = new Uri(text);
        if (uri.Scheme is not ("http" or "https"))
            throw new UriFormatException("Only http and https addresses.");
        return new UriBuilder(uri.Scheme, uri.Host, uri.IsDefaultPort ? DefaultPort : uri.Port, "/").Uri;
    }

    // --- finding and pairing --------------------------------------------------------------------------

    /// <summary>
    /// Every master on the home network: the discovery question first (<paramref name="ask"/>), then, when nothing
    /// answered, each address of the home networks on <paramref name="port"/> (<paramref name="sweep"/>). Phase 121.
    /// </summary>
    public static async Task<IReadOnlyList<FoundServer>> FindAsync(int port = DefaultPort, TimeSpan? ask = null, TimeSpan? sweep = null,
        CancellationToken ct = default)
    {
        IReadOnlyList<FoundServer> found = await DiscoverAsync(ask ?? TimeSpan.FromSeconds(2), port, ct: ct);
        if (found.Count > 0)
            return found;
        var targets = HomeNetwork.Find().SelectMany(n => n.Hosts()).Distinct().Select(a => new IPEndPoint(a, port)).ToList();
        return await ProbeAsync(targets, sweep ?? TimeSpan.FromSeconds(6), ct);
    }

    /// <summary>
    /// Asks each of <paramref name="targets"/> for /tv/v1/info (many at once, a short connect timeout) and keeps the
    /// masters that answer within <paramref name="wait"/>. For networks where the discovery question gets no answer.
    /// </summary>
    public static async Task<IReadOnlyList<FoundServer>> ProbeAsync(IEnumerable<IPEndPoint> targets, TimeSpan wait, CancellationToken ct = default)
    {
        var found = new ConcurrentDictionary<string, FoundServer>(StringComparer.OrdinalIgnoreCase);
        using var handler = new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromMilliseconds(900) };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(3) };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(wait);
        try
        {
            await Parallel.ForEachAsync(targets, new ParallelOptions { MaxDegreeOfParallelism = 64, CancellationToken = timeout.Token }, async (target, token) =>
            {
                string host = target.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{target.Address}]" : target.Address.ToString();
                string address = $"{host}:{target.Port}";
                try
                {
                    string body = await http.GetStringAsync($"http://{address}{TvApi.Prefix}/info", token);
                    using JsonDocument doc = JsonDocument.Parse(body);
                    if (Answer(doc.RootElement, address) is { } server)
                        found[address] = server;
                }
                catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
                {
                    // Nothing there, or not a master.
                }
            });
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Out of time: keep what answered.
        }
        return [.. found.Values.OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase)];
    }

    /// <summary>A master's /info or discovery answer as a found server, or null when it is not a master's.</summary>
    private static FoundServer? Answer(JsonElement root, string address)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("app", out JsonElement app) || app.GetString() != "vault-master")
            return null;
        string name = root.TryGetProperty("name", out JsonElement n) && n.GetString() is { Length: > 0 } s ? s : address;
        string id = root.TryGetProperty("id", out JsonElement i) && i.ValueKind == JsonValueKind.String ? i.GetString() ?? "" : "";
        return new FoundServer(name, address, id);
    }

    /// <summary>
    /// Asks the home network for masters (the UDP "VAULTTV?1" question, sent to 255.255.255.255 and to each home
    /// network's own broadcast address) and collects the answers for <paramref name="wait"/>. <paramref name="target"/>
    /// asks one address instead (tests).
    /// </summary>
    public static async Task<IReadOnlyList<FoundServer>> DiscoverAsync(TimeSpan wait, int port = DefaultPort, IPEndPoint? target = null,
        CancellationToken ct = default)
    {
        var found = new Dictionary<string, FoundServer>(StringComparer.OrdinalIgnoreCase);
        using var udp = new UdpClient(new IPEndPoint(target?.Address.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0));
        udp.EnableBroadcast = target is null;
        byte[] question = Encoding.ASCII.GetBytes(TvServer.DiscoveryQuestion);
        List<IPEndPoint> destinations = target is not null
            ? [target]
            : [new IPEndPoint(IPAddress.Broadcast, port), .. HomeNetwork.Find().Select(n => n.Broadcast).Distinct().Select(b => new IPEndPoint(b, port))];
        int sent = 0;
        foreach (IPEndPoint destination in destinations)
        {
            try
            {
                await udp.SendAsync(question, destination, ct);
                sent++;
            }
            catch (SocketException)
            {
                // That way is closed; try the others.
            }
        }
        if (sent == 0)
            return []; // no network
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(wait);
        while (true)
        {
            UdpReceiveResult reply;
            try
            {
                reply = await udp.ReceiveAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException)
            {
                continue;
            }
            try
            {
                using JsonDocument doc = JsonDocument.Parse(reply.Buffer);
                JsonElement root = doc.RootElement;
                IPAddress from = reply.RemoteEndPoint.Address.IsIPv4MappedToIPv6 ? reply.RemoteEndPoint.Address.MapToIPv4() : reply.RemoteEndPoint.Address;
                string host = from.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{from}]" : from.ToString();
                string address = $"{host}:{root.GetProperty("port").GetInt32()}";
                if (Answer(root, address) is { } server)
                    found[address] = server;
            }
            catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException)
            {
                // Not a master's answer.
            }
        }
        return [.. found.Values.OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase)];
    }

    public sealed record PairResult(RemoteServerSettings? Server, string? Error);

    /// <summary>
    /// Pairs this computer with a master using the code its hub shows (kind "computer"). <paramref name="model"/> (the
    /// computer's model) is what the server adds when the name is taken there.
    /// </summary>
    public static async Task<PairResult> PairAsync(string address, string code, string deviceName, string? model = null, CancellationToken ct = default)
    {
        Uri baseUri;
        try
        {
            baseUri = ParseAddress(address);
        }
        catch (UriFormatException)
        {
            return new PairResult(null, "That address is not valid.");
        }
        using var http = new HttpClient { BaseAddress = baseUri, Timeout = TimeSpan.FromSeconds(10) };
        try
        {
            using HttpResponseMessage response = await http.PostAsync($"{TvApi.Prefix}/pair",
                new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["code"] = code, ["device"] = deviceName, ["kind"] = TvDevice.ComputerKind, ["model"] = model ?? "",
                }), ct);
            string body = await response.Content.ReadAsStringAsync(ct);
            switch (response.StatusCode)
            {
                case HttpStatusCode.OK:
                    using (JsonDocument doc = JsonDocument.Parse(body))
                    {
                        return new PairResult(new RemoteServerSettings
                        {
                            Address = $"{baseUri.Host}:{baseUri.Port}",
                            Name = doc.RootElement.GetProperty("name").GetString() ?? baseUri.Host,
                            Token = doc.RootElement.GetProperty("token").GetString() ?? "",
                            Id = doc.RootElement.TryGetProperty("id", out JsonElement id) && id.ValueKind == JsonValueKind.String ? id.GetString() ?? "" : "",
                        }, null);
                    }
                case HttpStatusCode.Forbidden:
                    return new PairResult(null, "Wrong code: check the code on the other computer's screen.");
                case HttpStatusCode.TooManyRequests:
                    return new PairResult(null, "Too many wrong codes: wait a minute, then use the new code.");
                default:
                    return new PairResult(null, $"The other computer answered {(int)response.StatusCode}.");
            }
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException)
        {
            return new PairResult(null, "No master answered at that address.");
        }
    }

    // --- vaults ----------------------------------------------------------------------------------------

    /// <summary>A vault as the server says it is now.</summary>
    public sealed record RemoteVault(VaultSnapshot Snapshot, bool Online, bool ReadOnly);

    private sealed record SnapshotAnswer(string ArtBase, bool Online, bool ReadOnly, VaultSnapshot Snapshot);

    private sealed record VaultListItem(string Id);

    /// <summary>
    /// Asks the server for every vault and its snapshot, saves each snapshot into this computer's Master\vaults and
    /// copies any art it does not have yet. Null when the server cannot be reached or no longer knows the token.
    /// </summary>
    public async Task<IReadOnlyList<RemoteVault>?> FetchAsync(CancellationToken ct = default)
    {
        try
        {
            using HttpResponseMessage list = await _http.GetAsync($"{TvApi.Prefix}/vaults", ct);
            if (list.StatusCode == HttpStatusCode.Unauthorized)
            {
                Contact(true, unpaired: true);
                return null;
            }
            list.EnsureSuccessStatusCode();
            List<VaultListItem> ids = TvApi.Deserialize<List<VaultListItem>>(await list.Content.ReadAsStringAsync(ct)) ?? [];
            var vaults = new List<RemoteVault>();
            foreach (VaultListItem item in ids)
            {
                using HttpResponseMessage response = await _http.GetAsync($"{TvApi.Prefix2}/vaults/{TvApi.Escape(item.Id)}/snapshot", ct);
                if (!response.IsSuccessStatusCode)
                    continue;
                SnapshotAnswer? answer = TvApi.Deserialize<SnapshotAnswer>(await response.Content.ReadAsStringAsync(ct));
                if (answer?.Snapshot is not { Id.Length: > 0 } snapshot || !SafeId(snapshot.Id))
                    continue;
                SnapshotBuilder.Save(snapshot, _paths.SnapshotPath(snapshot.Id));
                await CopyArtAsync(answer.ArtBase, snapshot, ct);
                vaults.Add(new RemoteVault(snapshot, answer.Online, answer.ReadOnly));
            }
            Contact(true);
            return vaults;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or IOException or UnauthorizedAccessException)
        {
            if (e is TaskCanceledException && ct.IsCancellationRequested)
                throw;
            Contact(false);
            return null;
        }
    }

    /// <summary>True when the server answers /info (a quick check while it is away).</summary>
    public async Task<bool> PingAsync(CancellationToken ct = default)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            using HttpResponseMessage response = await _http.GetAsync($"{TvApi.Prefix}/info", timeout.Token);
            return response.IsSuccessStatusCode;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            return false;
        }
    }

    /// <summary>The server's id from /info (for a client paired before servers had ids), or null when not answered.</summary>
    public async Task<string?> ServerIdAsync(CancellationToken ct = default)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            using HttpResponseMessage response = await _http.GetAsync($"{TvApi.Prefix}/info", timeout.Token);
            if (!response.IsSuccessStatusCode)
                return null;
            using JsonDocument doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
            return Answer(doc.RootElement, Server.Address)?.Id;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
        }
    }

    private void Contact(bool reached, bool unpaired = false)
    {
        Reachable = reached;
        Unpaired = unpaired;
        if (reached)
            LastContactUtc = DateTime.UtcNow;
    }

    private static bool SafeId(string id) => id.IndexOfAny(['/', '\\', ':', '.']) < 0 && id.Length <= 100;

    /// <summary>Copies the snapshot's art (posters, the hero backdrop) that this computer does not have yet.</summary>
    private async Task CopyArtAsync(string artBase, VaultSnapshot snapshot, CancellationToken ct)
    {
        var wanted = snapshot.Titles.Select(t => t.Poster).Concat(snapshot.Continue.Select(c => c.Poster)).Append(snapshot.Backdrop)
            .OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(relative => InsideArt(relative) is { } full && !File.Exists(full)).ToList();
        await Parallel.ForEachAsync(wanted, new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = ct }, async (relative, token) =>
        {
            string url = artBase + string.Join('/', relative.Replace('\\', '/').Split('/').Select(TvApi.Escape));
            await DownloadAsync(url, InsideArt(relative)!, token);
        });
    }

    /// <summary>The full path of an art-relative path, or null when it would land outside the art folder.</summary>
    private string? InsideArt(string relative)
    {
        if (relative.Contains(':') || relative.Contains('\0'))
            return null;
        string full = _paths.ArtPath(relative);
        string root = Path.GetFullPath(_paths.ArtDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return full.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? full : null;
    }

    private async Task<bool> DownloadAsync(string url, string target, CancellationToken ct)
    {
        try
        {
            using HttpResponseMessage response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
                return false;
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            string temp = target + ".part";
            await using (FileStream file = File.Create(temp))
                await response.Content.CopyToAsync(file, ct);
            File.Move(temp, target, overwrite: true);
            return true;
        }
        catch (Exception e) when (e is HttpRequestException or IOException or UnauthorizedAccessException
                                       || (e is TaskCanceledException && !ct.IsCancellationRequested))
        {
            return false; // shown without this picture; tried again next time
        }
    }

    // --- catalogs --------------------------------------------------------------------------------------

    /// <summary>
    /// A vault's catalog from the server, built into the same <see cref="Catalog"/> the vault's own app uses (files are
    /// stream URLs, images local paths in Master\art\remote). Kept in Master\vaults\&lt;id&gt;.catalog.json; while the
    /// server cannot be reached the kept one is used. Null when there is neither.
    /// </summary>
    public async Task<Catalog?> LoadCatalogAsync(string vaultId, CancellationToken ct = default)
    {
        if (!SafeId(vaultId))
            return null;
        string? json = null;
        try
        {
            using HttpResponseMessage response = await _http.GetAsync($"{TvApi.Prefix2}/vaults/{TvApi.Escape(vaultId)}/catalog", ct);
            Contact(true, response.StatusCode == HttpStatusCode.Unauthorized);
            if (response.IsSuccessStatusCode)
            {
                json = await response.Content.ReadAsStringAsync(ct);
                Directory.CreateDirectory(_paths.SnapshotsDir);
                AtomicFile.WriteAllText(CatalogPath(vaultId), json);
            }
        }
        catch (Exception e) when (e is HttpRequestException || (e is TaskCanceledException && !ct.IsCancellationRequested))
        {
            Contact(false);
        }
        if (json is null && File.Exists(CatalogPath(vaultId)))
            json = await File.ReadAllTextAsync(CatalogPath(vaultId), ct);
        if (json is null)
            return null;
        WireCatalog? wire;
        try
        {
            wire = TvApi.Deserialize<WireCatalog>(json);
        }
        catch (JsonException)
        {
            return null;
        }
        if (wire is null || wire.Format > WireCatalog.CurrentFormat)
            return null;
        return CatalogWire.ToCatalog(wire, PacksDir(vaultId), FileUrl, url => ImagePath(vaultId, url));
    }

    private sealed record PlanAnswer(string Mode, string? Reason, string Url, bool Seekable, long DurationMs);

    /// <summary>
    /// How this computer plays a file of the server (its stream URL from the catalog): the server's plan for a computer
    /// with LibVLC (<see cref="TvCaps.Computer"/>), so every file plays as it is except one taller than the server's
    /// limit, which comes converted. When the server cannot be asked, the file as it is.
    /// </summary>
    public async Task<RemotePlay> PlanAsync(string fileUrl, CancellationToken ct = default)
    {
        var fileUri = new Uri(fileUrl);
        // At the server's current address, even for a catalog built before it moved.
        var direct = new RemotePlay(WithToken(FileUrl(fileUri.PathAndQuery)), false, 0, null);
        string path = fileUri.AbsolutePath;
        string streamPrefix = TvApi.Prefix + "/stream/";
        if (!path.StartsWith(streamPrefix, StringComparison.Ordinal))
            return direct;
        try
        {
            string url = TvApi.Prefix + "/plan/" + path[streamPrefix.Length..] + "?caps=" + TvCaps.Computer;
            using HttpResponseMessage response = await _http.GetAsync(url, ct);
            if (!response.IsSuccessStatusCode)
                return direct;
            PlanAnswer? plan = TvApi.Deserialize<PlanAnswer>(await response.Content.ReadAsStringAsync(ct));
            if (plan is null || plan.Mode == "direct")
                return direct;
            return new RemotePlay(WithToken(FileUrl(plan.Url)), true, plan.DurationMs, plan.Reason);
        }
        catch (Exception e) when (e is HttpRequestException or JsonException || (e is TaskCanceledException && !ct.IsCancellationRequested))
        {
            return direct;
        }
    }

    /// <summary>A file URL from the server as an absolute URL (without the token: the player adds it).</summary>
    public string FileUrl(string url) => new Uri(BaseUri, url).AbsoluteUri;

    /// <summary>A stream URL with this computer's token, for players that cannot send a header.</summary>
    public string WithToken(string url) => url + (url.Contains('?') ? "&" : "?") + "t=" + Uri.EscapeDataString(Server.Token);

    /// <summary>Where a catalog image is kept on this computer (whether or not it is there yet).</summary>
    public string ImagePath(string vaultId, string url)
    {
        string name = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url)))[..24].ToLowerInvariant();
        string ext = Path.GetExtension(url.Split('?')[0]);
        string path = Path.Combine(_paths.ArtDir, "remote", vaultId, name + (ext.Length is > 1 and <= 5 ? ext : ".img"));
        _imageUrls[path] = url;
        return path;
    }

    /// <summary>The server URL (with the token) of a catalog image kept at <paramref name="localPath"/>, or null.</summary>
    public string? ImageUrlFor(string localPath) => _imageUrls.TryGetValue(localPath, out string? url) ? WithToken(FileUrl(url)) : null;

    /// <summary>Downloads a catalog image kept at <paramref name="localPath"/> if it is not there yet. True when it is there.</summary>
    public async Task<bool> FetchImageAsync(string localPath, CancellationToken ct = default) =>
        File.Exists(localPath) || (_imageUrls.TryGetValue(localPath, out string? url) && await DownloadAsync(url, localPath, ct));

    /// <summary>Which of a catalog's images <see cref="FetchImagesAsync"/> downloads.</summary>
    [Flags]
    public enum ImageKinds
    {
        Posters = 1, // titles' and seasons' posters: the home page's tiles
        Logos = 2,
        Stills = 4,
        Backdrops = 8,
        All = Posters | Logos | Stills | Backdrops,
    }

    /// <summary>A catalog's images of the given kinds that this computer does not have yet.</summary>
    public static IReadOnlyList<string> MissingImages(Catalog catalog, ImageKinds kinds)
    {
        var paths = new List<string?>();
        if (kinds.HasFlag(ImageKinds.Posters))
            paths.AddRange(catalog.Titles.Select(t => t.PosterPath).Concat(catalog.Titles.SelectMany(t => t.Seasons).Select(s => s.PosterPath)));
        if (kinds.HasFlag(ImageKinds.Logos))
            paths.AddRange(catalog.Titles.Select(t => t.LogoPath));
        if (kinds.HasFlag(ImageKinds.Stills))
            paths.AddRange(catalog.Titles.SelectMany(t => t.Seasons).SelectMany(s => s.Episodes).Select(e => e.StillPath));
        if (kinds.HasFlag(ImageKinds.Backdrops))
            paths.AddRange(catalog.Titles.Select(t => t.BackdropPath));
        return [.. paths.OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).Where(p => !File.Exists(p))];
    }

    /// <summary>Downloads a catalog's images of the given kinds that this computer does not have yet. How many came.</summary>
    public async Task<int> FetchImagesAsync(Catalog catalog, ImageKinds kinds = ImageKinds.All, CancellationToken ct = default)
    {
        int fetched = 0;
        await Parallel.ForEachAsync(MissingImages(catalog, kinds), new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = ct }, async (path, token) =>
        {
            if (await FetchImageAsync(path, token))
                Interlocked.Increment(ref fetched);
        });
        return fetched;
    }

    // --- progress --------------------------------------------------------------------------------------

    /// <summary>
    /// Sends a watch position to the server (which saves it into the vault's own database). When the server cannot be
    /// reached, cannot write the drive now, or has the vault offline, the position is kept in progress-pending.json
    /// (only the latest per file) and sent again by <see cref="FlushPendingAsync"/>. True when the server took it.
    /// </summary>
    public async Task<bool> SaveProgressAsync(string vaultId, string packId, string relativePath, long positionMs, long durationMs,
        string evt = "stop", CancellationToken ct = default)
    {
        var report = new PendingProgress(vaultId, packId, relativePath, positionMs, durationMs, evt, DateTime.UtcNow);
        SendResult result = await SendAsync(report, ct);
        if (result == SendResult.Later)
        {
            await KeepAsync(report, ct);
            return false;
        }
        await DropAsync(report, ct); // a newer position replaces any kept one for the same file
        return result == SendResult.Taken;
    }

    private enum SendResult { Taken, Refused, Later }

    private async Task<SendResult> SendAsync(PendingProgress r, CancellationToken ct)
    {
        try
        {
            var form = new Dictionary<string, string>
            {
                ["positionMs"] = r.PositionMs.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["durationMs"] = r.DurationMs.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["event"] = r.Event,
            };
            string url = $"{TvApi.Prefix}/progress/{TvApi.Escape(r.Vault)}/{TvApi.Escape(r.Pack)}/{TvApi.FileId(r.RelativePath)}";
            using HttpResponseMessage response = await _http.PostAsync(url, new FormUrlEncodedContent(form), ct);
            Contact(true, response.StatusCode == HttpStatusCode.Unauthorized);
            return response.StatusCode switch
            {
                HttpStatusCode.OK or HttpStatusCode.Accepted => SendResult.Taken,
                // Not plugged in or not writable now, or the token was removed: keep it for later.
                HttpStatusCode.Conflict or HttpStatusCode.ServiceUnavailable or HttpStatusCode.Unauthorized => SendResult.Later,
                _ => SendResult.Refused, // a file or numbers the server will never take: drop it
            };
        }
        catch (Exception e) when (e is HttpRequestException || (e is TaskCanceledException && !ct.IsCancellationRequested))
        {
            Contact(false);
            return SendResult.Later;
        }
    }

    /// <summary>The positions kept for later, oldest first.</summary>
    public IReadOnlyList<PendingProgress> Pending()
    {
        try
        {
            return File.Exists(PendingPath)
                ? JsonSerializer.Deserialize<List<PendingProgress>>(File.ReadAllText(PendingPath), VaultConfig.JsonOptions) ?? []
                : [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    /// <summary>Sends every kept position again; those the server takes (or refuses for good) are dropped.</summary>
    public async Task<int> FlushPendingAsync(CancellationToken ct = default)
    {
        await _pendingGate.WaitAsync(ct);
        try
        {
            List<PendingProgress> left = [];
            int sent = 0;
            foreach (PendingProgress report in Pending())
            {
                SendResult result = await SendAsync(report, ct);
                if (result == SendResult.Later)
                    left.Add(report);
                else if (result == SendResult.Taken)
                    sent++;
            }
            WritePending(left);
            return sent;
        }
        finally
        {
            _pendingGate.Release();
        }
    }

    private async Task KeepAsync(PendingProgress report, CancellationToken ct)
    {
        await _pendingGate.WaitAsync(ct);
        try
        {
            List<PendingProgress> all = [.. Pending().Where(p => !SameFile(p, report)), report];
            WritePending(all);
        }
        finally
        {
            _pendingGate.Release();
        }
    }

    private async Task DropAsync(PendingProgress report, CancellationToken ct)
    {
        await _pendingGate.WaitAsync(ct);
        try
        {
            IReadOnlyList<PendingProgress> all = Pending();
            if (all.Any(p => SameFile(p, report)))
                WritePending([.. all.Where(p => !SameFile(p, report))]);
        }
        finally
        {
            _pendingGate.Release();
        }
    }

    private static bool SameFile(PendingProgress a, PendingProgress b) =>
        a.Vault == b.Vault && a.Pack == b.Pack && a.RelativePath.Equals(b.RelativePath, StringComparison.OrdinalIgnoreCase);

    private void WritePending(List<PendingProgress> all)
    {
        try
        {
            if (all.Count == 0)
            {
                File.Delete(PendingPath);
                return;
            }
            Directory.CreateDirectory(_paths.DataDir);
            AtomicFile.WriteAllText(PendingPath, JsonSerializer.Serialize(all, VaultConfig.JsonOptions));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Kept in memory no further: the position is lost only if this computer's own folder cannot be written.
        }
    }

    public void Dispose()
    {
        _http.Dispose();
        _pendingGate.Dispose();
    }
}
