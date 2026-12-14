using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Vault.Master;

/// <summary>
/// The master's server for the Vault TV app (docs/tv-api.md): catalog JSON, art and the video files, with seeking
/// (HTTP Range), on the home network only. Plain HTTP on a TcpListener like the phone remote (no URL reservation or
/// admin rights). Every request except /info and /pair needs a paired TV's token. A UDP listener on the same port
/// answers "VAULTTV?1" so the TV can find the master without typing an address.
/// </summary>
public sealed class TvServer : IDisposable
{
    public const int DefaultPort = 8766;
    public const string DiscoveryQuestion = "VAULTTV?1";
    private const int MaxHeaderBytes = 16 * 1024;
    private const int MaxBodyBytes = 4 * 1024;
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(60);

    private readonly MasterLibrary _master;
    private readonly string _name;
    private TcpListener? _listener;
    private UdpClient? _udp;
    private CancellationTokenSource? _stop;

    public TvServer(MasterLibrary master, TvPairing pairing, string? name = null, TvPlayback? playback = null, TimeSpan? progressWindow = null,
        string? hlsRoot = null, string? fileRoot = null)
    {
        _master = master;
        Pairing = pairing;
        _name = string.IsNullOrWhiteSpace(name) ? Environment.MachineName : name;
        if (master.Settings.ServerId.Length == 0)
        {
            master.Settings.ServerId = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
            try
            {
                master.SaveSettings();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Kept for this run; saved with the next settings change.
            }
        }
        Id = master.Settings.ServerId;
        // A paired device never takes the server's own names (phase 121: two computers were both "DESKTOP-1").
        pairing.ReservedNames = [_name, Environment.MachineName];
        Playback = playback ?? TvPlayback.ForMaster(master.Paths, master.Settings.MaxHeight);
        Progress = new TvProgress(master, progressWindow);
        Hls = new TvHls(Playback, hlsRoot);
        Files = new TvFileCache(Playback, fileRoot);
    }

    public TvPairing Pairing { get; }

    /// <summary>This server's permanent id (master.json "serverId"), sent in /info and the discovery answer.</summary>
    public string Id { get; }

    /// <summary>Playback plans and ffmpeg conversions for files the TV cannot play as they are.</summary>
    public TvPlayback Playback { get; }

    /// <summary>Watch progress from the TV, saved into each vault's own database (periodic reports held back).</summary>
    public TvProgress Progress { get; }

    /// <summary>Converted streams as HLS, for browsers.</summary>
    public TvHls Hls { get; }

    /// <summary>Repackaged files as one MP4 per device, for browsers (phase 128).</summary>
    public TvFileCache Files { get; }

    /// <summary>Keeps the PC awake while something streams.</summary>
    public TvKeepAwake KeepAwake { get; } = new();

    /// <summary>The port the server listens on (once started).</summary>
    public int Port { get; private set; }

    public bool IsRunning => _listener is not null;

    /// <summary>
    /// Starts listening (TCP and UDP) on <paramref name="port"/> or the next free one of the ten after it.
    /// Port 0 picks any free port (tests). <paramref name="discovery"/> false skips the UDP listener.
    /// </summary>
    public void Start(int port = DefaultPort, IPAddress? address = null, bool discovery = true)
    {
        if (_listener is not null)
            return;
        SocketException? last = null;
        int tries = port == 0 ? 1 : 10;
        for (int p = port; p < port + tries; p++)
        {
            var listener = new TcpListener(address ?? IPAddress.Any, p);
            try
            {
                listener.Start();
            }
            catch (SocketException ex)
            {
                last = ex;
                continue;
            }
            _listener = listener;
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            _stop = new CancellationTokenSource();
            _ = AcceptLoopAsync(listener, _stop.Token);
            _ = Playback.FeaturesAsync(); // the one-time ffmpeg test now, not at the first converted play (phase 122)
            if (discovery)
                StartDiscovery(address ?? IPAddress.Any, Port, _stop.Token);
            return;
        }
        throw last ?? new SocketException((int)SocketError.AddressAlreadyInUse);
    }

    public void Dispose()
    {
        _stop?.Cancel();
        _listener?.Stop();
        _listener = null;
        _udp?.Dispose();
        _udp = null;
        Progress.Dispose(); // saves any held position
        Hls.Dispose();
        Files.Dispose();
        KeepAwake.Dispose();
        _subsLock.Dispose();
    }

    // --- discovery ---------------------------------------------------------------------------------

    /// <summary>The answer to a discovery question (also used by tests).</summary>
    public string DiscoveryAnswer() => TvApi.Serialize(new { App = "vault-master", Api = TvApi.Version, Name = _name, Id, Port });

    private void StartDiscovery(IPAddress address, int port, CancellationToken stop)
    {
        try
        {
            var udp = new UdpClient(AddressFamily.InterNetwork);
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.Client.Bind(new IPEndPoint(address.AddressFamily == AddressFamily.InterNetwork ? address : IPAddress.Any, port));
            _udp = udp;
            _ = DiscoveryLoopAsync(udp, stop);
        }
        catch (SocketException)
        {
            // Discovery is a convenience: the TV can still be given the address by hand.
        }
    }

    private async Task DiscoveryLoopAsync(UdpClient udp, CancellationToken stop)
    {
        byte[] answer = Encoding.UTF8.GetBytes(DiscoveryAnswer());
        while (!stop.IsCancellationRequested)
        {
            UdpReceiveResult received;
            try
            {
                received = await udp.ReceiveAsync(stop);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                return;
            }
            catch (SocketException)
            {
                continue; // e.g. ICMP "port unreachable" from an earlier reply
            }
            if (!IsHomeNetwork(received.RemoteEndPoint.Address))
                continue;
            if (Encoding.ASCII.GetString(received.Buffer).Trim() != DiscoveryQuestion)
                continue;
            try
            {
                await udp.SendAsync(answer, received.RemoteEndPoint, stop);
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException or ObjectDisposedException)
            {
            }
        }
    }

    // --- HTTP ----------------------------------------------------------------------------------------

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(stop);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                return;
            }
            _ = ServeAsync(client, stop);
        }
    }

    /// <summary>Only the home network: private IPv4 ranges, loopback, link-local and unique-local IPv6.</summary>
    public static bool IsHomeNetwork(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address))
            return true;
        byte[] b = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
            return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254);
        return address.IsIPv6LinkLocal || (b[0] & 0xfe) == 0xfc;
    }

    /// <param name="Away">Forwarded by <c>tailscale serve</c> from a device away from home (phase 106).</param>
    private sealed record Request(string Method, string Path, Dictionary<string, string> Query, Dictionary<string, string> Headers, string Body,
        bool Away = false);

    /// <summary>The header <c>tailscale serve</c> adds to the requests it forwards from a tailnet user's device.</summary>
    public const string TailscaleUserHeader = "Tailscale-User-Login";

    /// <summary>
    /// A request <c>tailscale serve</c> forwarded: it comes from this PC's loopback address with Tailscale's user header.
    /// (Tailscale's own 100.x addresses are not the home network, so a tailnet device cannot reach the port directly.)
    /// </summary>
    public static bool IsAway(IPAddress remote, IReadOnlyDictionary<string, string> headers)
    {
        if (remote.IsIPv4MappedToIPv6)
            remote = remote.MapToIPv4();
        return IPAddress.IsLoopback(remote) && headers.ContainsKey(TailscaleUserHeader);
    }

    /// <summary>
    /// The cap for a stream (kbit/s, 0: none): the asked one (?kbps= or ?maxKbps=) at home; away, at most
    /// <see cref="TvPlayback.MaxAwayKbps"/>, which is also the default.
    /// </summary>
    public static int KbpsFor(string? asked, bool away)
    {
        int kbps = int.TryParse(asked, out int k) && k > 0 ? Math.Max(k, 500) : 0;
        return away ? (kbps == 0 ? TvPlayback.MaxAwayKbps : Math.Min(kbps, TvPlayback.MaxAwayKbps)) : kbps;
    }

    private async Task ServeAsync(TcpClient client, CancellationToken stop)
    {
        using (client)
        {
            client.NoDelay = true;
            if (client.Client.RemoteEndPoint is not IPEndPoint remote || !IsHomeNetwork(remote.Address))
                return;
            NetworkStream stream = client.GetStream();
            var buffer = new byte[MaxHeaderBytes];
            int filled = 0;
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    int end;
                    while ((end = HeaderEnd(buffer, filled)) < 0)
                    {
                        if (filled == buffer.Length)
                            return;
                        using var idle = CancellationTokenSource.CreateLinkedTokenSource(stop);
                        idle.CancelAfter(IdleTimeout);
                        int read = await stream.ReadAsync(buffer.AsMemory(filled), idle.Token);
                        if (read == 0)
                            return;
                        filled += read;
                    }
                    string head = Encoding.ASCII.GetString(buffer, 0, end);
                    Buffer.BlockCopy(buffer, end + 4, buffer, 0, filled - end - 4);
                    filled -= end + 4;

                    Request? request = Parse(head);
                    if (request is null)
                    {
                        await WriteAsync(stream, 400, "text/plain", Encoding.UTF8.GetBytes("Bad request"), null, false, stop);
                        return;
                    }
                    int length = request.Headers.TryGetValue("content-length", out string? cl) && int.TryParse(cl, out int n) ? n : 0;
                    if (length < 0 || length > MaxBodyBytes)
                    {
                        await WriteAsync(stream, 413, "text/plain", [], null, false, stop);
                        return;
                    }
                    while (filled < length)
                    {
                        int read = await stream.ReadAsync(buffer.AsMemory(filled), stop);
                        if (read == 0)
                            return;
                        filled += read;
                    }
                    string body = Encoding.UTF8.GetString(buffer, 0, length);
                    Buffer.BlockCopy(buffer, length, buffer, 0, filled - length);
                    filled -= length;
                    request = request with { Body = body, Away = IsAway(remote.Address, request.Headers) };

                    bool keepAlive = !(request.Headers.TryGetValue("connection", out string? c) && c.Equals("close", StringComparison.OrdinalIgnoreCase));
                    if (!await HandleAsync(stream, request, keepAlive, stop) || !keepAlive)
                        return;
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException or ObjectDisposedException)
            {
                // The TV went away, seeked (players drop the connection and open a new one) or idled out.
            }
        }
    }

    private static Request? Parse(string head)
    {
        string[] lines = head.Split("\r\n");
        string[] parts = lines[0].Split(' ');
        if (parts.Length != 3 || !parts[2].StartsWith("HTTP/1.", StringComparison.Ordinal))
            return null;
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string line in lines.Skip(1))
        {
            int colon = line.IndexOf(':');
            if (colon > 0)
                headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }
        string target = parts[1];
        int q = target.IndexOf('?');
        string path = q < 0 ? target : target[..q];
        return new Request(parts[0], path, ParseQuery(q < 0 ? "" : target[(q + 1)..]), headers, "");
    }

    /// <summary>Answers one request. False when the connection should close.</summary>
    private async Task<bool> HandleAsync(NetworkStream stream, Request request, bool keepAlive, CancellationToken stop)
    {
        if (request.Away && !_master.Settings.AwayAccess)
            return await JsonAsync(stream, 403, new { Error = "away access is off on " + _name }, keepAlive, stop);
        if (request.Path is "/" or "/app")
            return await RedirectAsync(stream, MobileApp.Prefix, keepAlive, stop);
        if (request.Path.StartsWith(MobileApp.Prefix, StringComparison.Ordinal))
            return await AppFileAsync(stream, request, keepAlive, stop);
        int version = request.Path.StartsWith(TvApi.Prefix + "/", StringComparison.Ordinal) ? 1
            : request.Path.StartsWith(TvApi.Prefix2 + "/", StringComparison.Ordinal) ? 2
            : 0;
        if (version == 0)
            return await JsonAsync(stream, 404, new { Error = "not found" }, keepAlive, stop);
        // Split before unescaping, so an escaped "/" inside a name stays part of that name. Both prefixes are as long.
        string[] segments;
        try
        {
            segments = request.Path[(TvApi.Prefix.Length + 1)..].Split('/').Select(Uri.UnescapeDataString).ToArray();
        }
        catch (UriFormatException)
        {
            return await JsonAsync(stream, 400, new { Error = "bad path" }, keepAlive, stop);
        }
        if (segments.Any(s => s is "." or ".." || s.Contains('\\') || s.Contains('\0')))
            return await JsonAsync(stream, 400, new { Error = "bad path" }, keepAlive, stop);

        string? token = request.Headers.TryGetValue("authorization", out string? auth) && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? auth[7..].Trim()
            : request.Query.GetValueOrDefault("t");
        bool get = request.Method is "GET" or "HEAD";
        // An HLS session's files: its id is the key (players fetch segments by relative URL, with no token).
        if (version == 2 && get && segments is ["hls", "s", var sessionId, var name])
            return await HlsFileAsync(stream, request, sessionId, name, keepAlive, stop);
        // A finished MP4 (phase 128): its id is the key, like an HLS session's.
        if (version == 2 && get && segments is ["mp4", var mp4Id, "video.mp4"])
            return await Mp4FileAsync(stream, request, mp4Id, keepAlive, stop);

        TvDevice? device = Pairing.Device(token, DateTime.UtcNow);
        bool paired = device is not null;

        switch (segments[0])
        {
            case "info" when get:
                return await JsonAsync(stream, 200, TvApi.Info(_name, paired, Id), keepAlive, stop);
            case "pair" when request.Method == "POST":
            {
                var form = ParseQuery(request.Body);
                (TvPairing.Result result, string? newToken) = Pairing.Pair(form.GetValueOrDefault("code"), form.GetValueOrDefault("device"), DateTime.UtcNow,
                    form.GetValueOrDefault("kind"), form.GetValueOrDefault("model"));
                string? pairedAs = result == TvPairing.Result.Paired ? Pairing.Device(newToken, null)?.Name : null;
                return result switch
                {
                    TvPairing.Result.Paired => await JsonAsync(stream, 200, new { Token = newToken, Name = _name, Id, Device = pairedAs }, keepAlive, stop),
                    TvPairing.Result.Locked => await JsonAsync(stream, 429, new { Error = "too many wrong codes: wait a minute and use the new code" }, keepAlive, stop),
                    _ => await JsonAsync(stream, 403, new { Error = "wrong code" }, keepAlive, stop),
                };
            }
        }
        if (!paired)
            return await JsonAsync(stream, 401, new { Error = "not paired" }, keepAlive, stop);
        if (segments is ["progress", var pv, var pp, var pf] && request.Method == "POST")
        {
            Files.Touch(device!.Id); // still watching: the MP4 is not idle
            return await ProgressAsync(stream, request, pv, pp, pf, keepAlive, stop);
        }
        if (segments is ["stop"] && request.Method == "POST" && version == 2)
        {
            // The player closed: its stream and MP4 go at once (phase 128, nothing watched is kept).
            Files.Close(device!.Id);
            Hls.CloseDevice(device.Id);
            return await JsonAsync(stream, 200, new { Stopped = true }, keepAlive, stop);
        }
        if (!get)
            return await JsonAsync(stream, 405, new { Error = "GET only" }, keepAlive, stop);

        switch (segments)
        {
            case ["vaults"]:
                return await JsonAsync(stream, 200, TvApi.Vaults(_master), keepAlive, stop);
            case ["continue"]:
                return await JsonAsync(stream, 200, TvApi.Continue(_master), keepAlive, stop);
            case ["vaults", var vault, "titles"]:
                return await JsonOrMissingAsync(stream, TvApi.Titles(_master, vault), keepAlive, stop);
            case ["vaults", var vault, "titles", var pack, var entry]:
                return await JsonOrMissingAsync(stream, TvApi.Title(_master, vault, pack, entry), keepAlive, stop);
            case ["art", ..] when segments.Length > 1:
                return await FileAsync(stream, request, TvApi.ArtFile(_master.Paths, string.Join('/', segments[1..])), keepAlive, stop);
            case ["image", var vault, var pack, var entry, var kind]:
                return await FileAsync(stream, request, TvApi.ImagePath(_master, vault, pack, entry, kind), keepAlive, stop);
            case ["stream", var vault, var pack, var fileId]:
                return await FileAsync(stream, request,
                    TvApi.RelativePathOf(fileId) is { } relative ? TvApi.StreamPath(_master, vault, pack, relative) : null, keepAlive, stop);
            case ["plan", var vault, var pack, var fileId]:
                return await PlanAsync(stream, request, vault, pack, fileId, keepAlive, stop);
            case ["remux", var vault, var pack, var fileId]:
                return await RemuxAsync(stream, request,
                    TvApi.RelativePathOf(fileId) is { } rel ? TvApi.StreamPath(_master, vault, pack, rel) : null, stop);
            case ["vaults", var vault, "snapshot"] when version == 2:
                return await JsonOrMissingAsync(stream, TvApi.Snapshot(_master, vault), keepAlive, stop);
            case ["vaults", var vault, "catalog"] when version == 2:
                return await JsonOrMissingAsync(stream, _master.Vaults.FirstOrDefault(v => v.Id.Equals(vault, StringComparison.OrdinalIgnoreCase)) is { } mv
                    ? CatalogWire.Build(mv) : null, keepAlive, stop);
            case ["img", var vault, var pack, var entry, var imageId] when version == 2:
                return await FileAsync(stream, request, TvApi.TitleImagePath(_master, vault, pack, entry, imageId,
                    int.TryParse(request.Query.GetValueOrDefault("w"), out int w) ? w : null), keepAlive, stop);
            case ["hls", var vault, var pack, var fileId] when version == 2:
                return await HlsStartAsync(stream, request, device!, vault, pack, fileId, keepAlive, stop);
            case ["file", var vault, var pack, var fileId] when version == 2:
                return await FilePrepareAsync(stream, request, device!, vault, pack, fileId, keepAlive, stop);
            case ["subs", var vault, var pack, var fileId] when version == 2:
                return await SubtitlesAsync(stream, request, vault, pack, fileId, keepAlive, stop);
            default:
                return await JsonAsync(stream, 404, new { Error = "not found" }, keepAlive, stop);
        }
    }

    /// <summary>
    /// Vault Mobile's own files (no token: they hold no data). Always checked with the server ("no-cache"): the app's
    /// service worker keeps its own copy for opening at once.
    /// </summary>
    private static async Task<bool> AppFileAsync(NetworkStream stream, Request request, bool keepAlive, CancellationToken stop)
    {
        if (request.Method is not ("GET" or "HEAD"))
            return await JsonAsync(stream, 405, new { Error = "GET only" }, keepAlive, stop);
        if (MobileApp.Find(request.Path[MobileApp.Prefix.Length..]) is not { } file)
            return await JsonAsync(stream, 404, new { Error = "not found" }, keepAlive, stop);
        string extra = "Cache-Control: no-cache\r\n";
        if (file.ContentType.StartsWith("text/html", StringComparison.Ordinal))
            extra += "Content-Security-Policy: default-src 'self'; img-src 'self' data: blob:; media-src 'self' blob:; " +
                     "worker-src 'self' blob:; style-src 'self'; script-src 'self'; connect-src 'self'; object-src 'none'; " +
                     "base-uri 'none'; frame-ancestors 'none'\r\nReferrer-Policy: no-referrer\r\n";
        await WriteHeadAsync(stream, 200, file.ContentType, file.Body.Length, extra, keepAlive, stop);
        if (request.Method == "GET")
            await stream.WriteAsync(file.Body, stop);
        return true;
    }

    private static async Task<bool> RedirectAsync(NetworkStream stream, string location, bool keepAlive, CancellationToken stop)
    {
        await WriteHeadAsync(stream, 302, "text/plain", 0, $"Location: {location}\r\nCache-Control: no-store\r\n", keepAlive, stop);
        return true;
    }

    private static Task<bool> JsonOrMissingAsync(NetworkStream stream, object? value, bool keepAlive, CancellationToken stop) =>
        value is null
            ? JsonAsync(stream, 404, new { Error = "not found, or the vault's drive is not plugged in" }, keepAlive, stop)
            : JsonAsync(stream, 200, value, keepAlive, stop);

    private static async Task<bool> JsonAsync(NetworkStream stream, int status, object value, bool keepAlive, CancellationToken stop)
    {
        await WriteAsync(stream, status, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(TvApi.Serialize(value)), null, keepAlive, stop);
        return true;
    }

    /// <summary>
    /// A watch position from the TV (form body: positionMs, durationMs, event). "tick" (or no event) may be held back
    /// (<see cref="TvProgress"/>); pause, stop, end and seek are saved at once.
    /// </summary>
    private async Task<bool> ProgressAsync(NetworkStream stream, Request request, string vault, string pack, string fileId, bool keepAlive, CancellationToken stop)
    {
        var form = ParseQuery(request.Body);
        string evt = form.GetValueOrDefault("event") is { Length: > 0 } e ? e : "tick";
        if (TvApi.RelativePathOf(fileId) is not { } relative)
            return await JsonAsync(stream, 404, new { Error = "not a file of this vault's catalog" }, keepAlive, stop);
        if (!long.TryParse(form.GetValueOrDefault("positionMs"), out long position) || !long.TryParse(form.GetValueOrDefault("durationMs"), out long duration))
            return await JsonAsync(stream, 400, new { Error = "positionMs and durationMs are needed" }, keepAlive, stop);
        TvProgress.Outcome outcome = await Task.Run(() => Progress.Save(vault, pack, relative, position, duration, evt != "tick"), stop);
        return outcome switch
        {
            TvProgress.Outcome.Saved => await JsonAsync(stream, 200, new { Saved = true, Held = false }, keepAlive, stop),
            TvProgress.Outcome.Held => await JsonAsync(stream, 202, new { Saved = false, Held = true }, keepAlive, stop),
            TvProgress.Outcome.Invalid => await JsonAsync(stream, 400, new { Error = "positionMs must be 0 or more and durationMs more than 0" }, keepAlive, stop),
            TvProgress.Outcome.Offline => await JsonAsync(stream, 409, new { Error = "the vault's drive is not plugged in: progress not saved" }, keepAlive, stop),
            TvProgress.Outcome.ReadOnly => await JsonAsync(stream, 409, new { Error = "the vault is read-only: progress not saved" }, keepAlive, stop),
            TvProgress.Outcome.Failed => await JsonAsync(stream, 503, new { Error = "the vault's database could not be written: progress not saved" }, keepAlive, stop),
            _ => await JsonAsync(stream, 404, new { Error = "not a file of this vault's catalog" }, keepAlive, stop),
        };
    }

    /// <summary>How the TV should play a file, given what it can decode (?caps=) and an optional audio track (?a=).</summary>
    private async Task<bool> PlanAsync(NetworkStream stream, Request request, string vault, string pack, string fileId, bool keepAlive, CancellationToken stop)
    {
        string? path = TvApi.RelativePathOf(fileId) is { } relative ? TvApi.StreamPath(_master, vault, pack, relative) : null;
        if (path is null || !File.Exists(path))
            return await JsonAsync(stream, 404, new { Error = "not found, or the vault's drive is not plugged in" }, keepAlive, stop);
        TvCaps caps = TvCaps.Parse(request.Query.GetValueOrDefault("caps"));
        int? audio = int.TryParse(request.Query.GetValueOrDefault("a"), out int a) ? a : null;
        Vault.Core.Probe.ProbeResult probe;
        try
        {
            probe = await Playback.ProbeAsync(path, stop);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
        {
            // Without ffprobe the TV can still try the file as it is.
            return await JsonAsync(stream, 200, TvApi.PlanJson(vault, pack, fileId,
                new TvPlan(TvPlayMode.Direct, "not checked: " + ex.Message, 0, -1, -1, [])), keepAlive, stop);
        }
        bool force = request.Query.GetValueOrDefault("force") == "1"; // the TV tried the file as it is and failed
        int maxKbps = KbpsFor(request.Query.GetValueOrDefault("maxKbps"), request.Away);
        int fileKbps = probe.DurationSeconds > 0 ? (int)Math.Min(int.MaxValue, new FileInfo(path).Length * 8 / probe.DurationSeconds / 1000) : 0;
        TvPlan plan = TvPlayback.Plan(probe, caps, Path.GetExtension(path), audio, Playback.Ffmpeg is not null, force, Playback.MaxHeight, maxKbps, fileKbps);
        return await JsonAsync(stream, 200, TvApi.PlanJson(vault, pack, fileId, plan, caps.Hls), keepAlive, stop);
    }

    /// <summary>
    /// A converted stream (?a= audio stream, ?v=copy or h264, ?start= seconds): ffmpeg's MPEG-TS output, sent as it
    /// comes (no length, no ranges; the TV seeks by asking again with another start). ffmpeg stops when the TV hangs up.
    /// </summary>
    private async Task<bool> RemuxAsync(NetworkStream stream, Request request, string? path, CancellationToken stop)
    {
        if (path is null || !File.Exists(path))
            return await JsonAsync(stream, 404, new { Error = "not found, or the vault's drive is not plugged in" }, false, stop);
        if (Playback.Ffmpeg is null)
            return await JsonAsync(stream, 503, new { Error = "ffmpeg was not found on the master" }, false, stop);
        Vault.Core.Probe.ProbeResult probe;
        try
        {
            probe = await Playback.ProbeAsync(path, stop);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
        {
            return await JsonAsync(stream, 503, new { Error = ex.Message }, false, stop);
        }
        var video = probe.Streams.FirstOrDefault(s => s.Type == "video");
        var audios = probe.Streams.Where(s => s.Type == "audio").ToList();
        var audio = int.TryParse(request.Query.GetValueOrDefault("a"), out int ai) ? audios.FirstOrDefault(x => x.Index == ai) : audios.FirstOrDefault();
        if (audios.Count > 0 && audio is null)
            return await JsonAsync(stream, 400, new { Error = "no such audio track" }, false, stop);
        bool transcode = request.Query.GetValueOrDefault("v") == "h264";
        double start = double.TryParse(request.Query.GetValueOrDefault("start"), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out double s) ? Math.Clamp(s, 0, Math.Max(0, probe.DurationSeconds - 1)) : 0;
        bool copyAudio = request.Query.GetValueOrDefault("ac") == "copy";

        if (request.Method == "HEAD")
        {
            await WriteStreamHeadAsync(stream, stop);
            return false;
        }
        int kbps = transcode ? KbpsFor(request.Query.GetValueOrDefault("kbps"), request.Away) : 0;
        if (!Playback.TryEnter(request.Away))
            return await JsonAsync(stream, 503, new { Error = Busy(request.Away) }, false, stop);
        System.Diagnostics.Process? ffmpeg = null;
        try
        {
            var info = new System.Diagnostics.ProcessStartInfo(Playback.Ffmpeg)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            bool qsv = transcode && (await Playback.FeaturesAsync()).Qsv;
            foreach (string arg in TvPlayback.FfmpegArguments(path, start, video?.Index ?? -1, audio?.Index ?? -1, transcode, copyAudio,
                         kbps > 0 ? TvPlayback.HeightForKbps(kbps, Playback.MaxHeight) : Playback.MaxHeight, qsv, kbps > 0 ? TvPlayback.VideoKbps(kbps) : 0))
                info.ArgumentList.Add(arg);
            ffmpeg = System.Diagnostics.Process.Start(info);
            if (ffmpeg is null)
                return await JsonAsync(stream, 503, new { Error = "ffmpeg did not start" }, false, stop);
            ffmpeg.PriorityClass = System.Diagnostics.ProcessPriorityClass.BelowNormal;
            _ = ffmpeg.StandardError.ReadToEndAsync(stop); // drain, so ffmpeg never blocks on a full pipe
            await WriteStreamHeadAsync(stream, stop);
            Stream output = ffmpeg.StandardOutput.BaseStream;
            var buffer = new byte[128 * 1024];
            int read;
            while ((read = await output.ReadAsync(buffer, stop)) > 0)
            {
                await stream.WriteAsync(buffer.AsMemory(0, read), stop);
                KeepAwake.Touch();
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException or ObjectDisposedException
                                       or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // The TV hung up (stop, seek, new track) or the drive went away.
        }
        finally
        {
            try
            {
                if (ffmpeg is { HasExited: false })
                    ffmpeg.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
            }
            ffmpeg?.Dispose();
            Playback.Leave(request.Away);
        }
        return false;
    }

    /// <summary>
    /// Starts an HLS session for a browser (?a= audio stream, ?v=copy or h264, ?ac=copy, ?start= seconds) and answers
    /// with its playlist's URL. The device's earlier session ends.
    /// </summary>
    private async Task<bool> HlsStartAsync(NetworkStream stream, Request request, TvDevice device, string vault, string pack, string fileId,
        bool keepAlive, CancellationToken stop)
    {
        string? path = TvApi.RelativePathOf(fileId) is { } rel ? TvApi.StreamPath(_master, vault, pack, rel) : null;
        if (path is null || !File.Exists(path))
            return await JsonAsync(stream, 404, new { Error = "not found, or the vault's drive is not plugged in" }, keepAlive, stop);
        Vault.Core.Probe.ProbeResult probe;
        try
        {
            probe = await Playback.ProbeAsync(path, stop);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
        {
            return await JsonAsync(stream, 503, new { Error = ex.Message }, keepAlive, stop);
        }
        var video = probe.Streams.FirstOrDefault(s => s.Type == "video");
        var audios = probe.Streams.Where(s => s.Type == "audio").ToList();
        var audio = int.TryParse(request.Query.GetValueOrDefault("a"), out int ai) ? audios.FirstOrDefault(x => x.Index == ai) : audios.FirstOrDefault();
        if (audios.Count > 0 && audio is null)
            return await JsonAsync(stream, 400, new { Error = "no such audio track" }, keepAlive, stop);
        // A file taller than the limit is always converted, whatever the URL says.
        bool transcode = request.Query.GetValueOrDefault("v") == "h264" || video?.Height > Playback.MaxHeight;
        double start = double.TryParse(request.Query.GetValueOrDefault("start"), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out double s) ? Math.Clamp(s, 0, Math.Max(0, probe.DurationSeconds - 1)) : 0;
        bool copyAudio = request.Query.GetValueOrDefault("ac") == "copy";
        int kbps = transcode ? KbpsFor(request.Query.GetValueOrDefault("kbps"), request.Away) : 0;
        Files.Close(device.Id); // one stream per device
        (TvHls.StartResult result, TvHls.Session? session, string? error) = await Hls.StartAsync(device.Id, path, start,
            video?.Index ?? -1, audio?.Index ?? -1, transcode, copyAudio, video?.Codec, request.Away,
            kbps > 0 ? TvPlayback.HeightForKbps(kbps, Playback.MaxHeight) : 0, kbps > 0 ? TvPlayback.VideoKbps(kbps) : 0);
        return result switch
        {
            TvHls.StartResult.Started => await JsonAsync(stream, 200, new
            {
                Url = $"{TvApi.Prefix2}/hls/s/{session!.Id}/index.m3u8",
                Start = start,
                DurationMs = (long)Math.Round(probe.DurationSeconds * 1000),
            }, keepAlive, stop),
            TvHls.StartResult.Busy => await JsonAsync(stream, 503, new { Error = Busy(request.Away) }, keepAlive, stop),
            _ => await JsonAsync(stream, 503, new { Error = error }, keepAlive, stop),
        };
    }

    /// <summary>
    /// The device's MP4 of a file (?a= audio stream, ?ac=copy), phase 128: started on the first ask, then asked again
    /// (about once a second) until it is ready. Answers { ready, progress, url, durationMs }; once ready, url is the MP4,
    /// played and seeked with ranges. The device's earlier MP4 or HLS session ends.
    /// </summary>
    private async Task<bool> FilePrepareAsync(NetworkStream stream, Request request, TvDevice device, string vault, string pack, string fileId,
        bool keepAlive, CancellationToken stop)
    {
        string? path = TvApi.RelativePathOf(fileId) is { } rel ? TvApi.StreamPath(_master, vault, pack, rel) : null;
        if (path is null || !File.Exists(path))
            return await JsonAsync(stream, 404, new { Error = "not found, or the vault's drive is not plugged in" }, keepAlive, stop);
        Vault.Core.Probe.ProbeResult probe;
        try
        {
            probe = await Playback.ProbeAsync(path, stop);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
        {
            return await JsonAsync(stream, 503, new { Error = ex.Message }, keepAlive, stop);
        }
        var video = probe.Streams.FirstOrDefault(s => s.Type == "video");
        var audios = probe.Streams.Where(s => s.Type == "audio").ToList();
        var audio = int.TryParse(request.Query.GetValueOrDefault("a"), out int ai) ? audios.FirstOrDefault(x => x.Index == ai) : audios.FirstOrDefault();
        if (audios.Count > 0 && audio is null)
            return await JsonAsync(stream, 400, new { Error = "no such audio track" }, keepAlive, stop);
        if (video is null)
            return await JsonAsync(stream, 400, new { Error = "this file has no video" }, keepAlive, stop);
        bool copyAudio = request.Query.GetValueOrDefault("ac") == "copy";
        Hls.CloseDevice(device.Id); // one stream per device
        (TvFileCache.StartResult result, TvFileCache.Entry? entry, string? error) = Files.Prepare(device.Id, path, video.Index, audio?.Index ?? -1,
            copyAudio, video.Codec, probe.DurationSeconds, request.Away);
        long durationMs = (long)Math.Round(probe.DurationSeconds * 1000);
        if (result == TvFileCache.StartResult.Busy)
            return await JsonAsync(stream, 503, new { Error = Busy(request.Away) }, keepAlive, stop);
        if (result == TvFileCache.StartResult.Failed || entry is null)
            return await JsonAsync(stream, 503, new { Error = error ?? "the file could not be repackaged" }, keepAlive, stop);
        if (entry.State == TvFileCache.State.Failed)
            return await JsonAsync(stream, 503, new { Error = entry.Error ?? "the file could not be repackaged" }, keepAlive, stop);
        bool ready = entry.State == TvFileCache.State.Ready;
        return await JsonAsync(stream, 200, new
        {
            Ready = ready,
            Progress = Math.Round(entry.Progress, 3),
            Url = ready ? $"{TvApi.Prefix2}/mp4/{entry.Id}/video.mp4" : null,
            DurationMs = durationMs,
        }, keepAlive, stop);
    }

    /// <summary>A device's finished MP4, with ranges (its id is the key).</summary>
    private async Task<bool> Mp4FileAsync(NetworkStream stream, Request request, string id, bool keepAlive, CancellationToken stop)
    {
        if (Files.Find(id) is not { State: TvFileCache.State.Ready } entry)
            return await JsonAsync(stream, 404, new { Error = "this file has been closed: start it again" }, keepAlive, stop);
        return await FileAsync(stream, request, entry.FilePath, keepAlive, stop);
    }

    /// <summary>Why a conversion cannot start now. Away, a third stream gets "&lt;server&gt; is busy" (phase 106).</summary>
    private string Busy(bool away) => away
        ? $"{_name} is busy: it already sends the most streams away from home; try again later"
        : "the master is already converting the most it can; try again";

    /// <summary>A file of an HLS session: the playlist (once ffmpeg has written it) or a segment.</summary>
    private async Task<bool> HlsFileAsync(NetworkStream stream, Request request, string sessionId, string name, bool keepAlive, CancellationToken stop)
    {
        if (Hls.Find(sessionId) is not { } session)
            return await JsonAsync(stream, 404, new { Error = "this stream has ended: start it again" }, keepAlive, stop);
        string? full = await Hls.WaitForFileAsync(session, name, stop);
        if (full is null)
            return await JsonAsync(stream, 404, new { Error = "not converted (yet)" }, keepAlive, stop);
        KeepAwake.Touch();
        if (name == "index.m3u8")
        {
            byte[]? playlist = await TvHls.ReadSharedAsync(full, stop);
            if (playlist is null)
                return await JsonAsync(stream, 503, new { Error = "the playlist could not be read" }, keepAlive, stop);
            await WriteAsync(stream, 200, "application/vnd.apple.mpegurl", request.Method == "HEAD" ? [] : playlist, null, keepAlive, stop);
            return true;
        }
        return await FileAsync(stream, request, full, keepAlive, stop);
    }

    private readonly SemaphoreSlim _subsLock = new(1, 1);

    /// <summary>One text subtitle track (?s= stream index) as WebVTT, made once with ffmpeg and kept in a temp folder.</summary>
    private async Task<bool> SubtitlesAsync(NetworkStream stream, Request request, string vault, string pack, string fileId, bool keepAlive, CancellationToken stop)
    {
        string? path = TvApi.RelativePathOf(fileId) is { } rel ? TvApi.StreamPath(_master, vault, pack, rel) : null;
        if (path is null || !File.Exists(path))
            return await JsonAsync(stream, 404, new { Error = "not found, or the vault's drive is not plugged in" }, keepAlive, stop);
        if (Playback.Ffmpeg is null)
            return await JsonAsync(stream, 503, new { Error = "ffmpeg was not found on the master" }, keepAlive, stop);
        Vault.Core.Probe.ProbeResult probe;
        try
        {
            probe = await Playback.ProbeAsync(path, stop);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
        {
            return await JsonAsync(stream, 503, new { Error = ex.Message }, keepAlive, stop);
        }
        if (!int.TryParse(request.Query.GetValueOrDefault("s"), out int index)
            || probe.Streams.FirstOrDefault(x => x.Index == index && x.Type == "subtitle") is not { } track
            || !TvPlayback.TextSubtitles.Contains(track.Codec))
            return await JsonAsync(stream, 404, new { Error = "no such text subtitle track" }, keepAlive, stop);

        var info = new FileInfo(path);
        string key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            Encoding.UTF8.GetBytes($"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}|{index}")))[..32];
        string cached = Path.Combine(Path.GetTempPath(), "vault-subs", key + ".vtt");
        await _subsLock.WaitAsync(stop); // one extraction at a time (each reads the whole file)
        try
        {
            if (!File.Exists(cached))
            {
                byte[]? vtt = await ExtractWebVttAsync(path, index, stop);
                if (vtt is null)
                    return await JsonAsync(stream, 503, new { Error = "the subtitles could not be converted" }, keepAlive, stop);
                Directory.CreateDirectory(Path.GetDirectoryName(cached)!);
                await File.WriteAllBytesAsync(cached + ".tmp", vtt, stop);
                File.Move(cached + ".tmp", cached, overwrite: true);
            }
        }
        finally
        {
            _subsLock.Release();
        }
        byte[] body = await File.ReadAllBytesAsync(cached, stop);
        await WriteAsync(stream, 200, "text/vtt; charset=utf-8", request.Method == "HEAD" ? [] : body, null, keepAlive, stop);
        return true;
    }

    private async Task<byte[]?> ExtractWebVttAsync(string path, int index, CancellationToken stop)
    {
        var info = new System.Diagnostics.ProcessStartInfo(Playback.Ffmpeg!)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (string arg in TvPlayback.WebVttArguments(path, index))
            info.ArgumentList.Add(arg);
        try
        {
            using var ffmpeg = System.Diagnostics.Process.Start(info);
            if (ffmpeg is null)
                return null;
            _ = ffmpeg.StandardError.ReadToEndAsync(stop);
            using var output = new MemoryStream();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
            timeout.CancelAfter(TimeSpan.FromMinutes(2));
            try
            {
                await ffmpeg.StandardOutput.BaseStream.CopyToAsync(output, timeout.Token);
                await ffmpeg.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                ffmpeg.Kill(entireProcessTree: true);
                throw;
            }
            return ffmpeg.ExitCode == 0 && output.Length > 0 ? output.ToArray() : null;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    private static async Task WriteStreamHeadAsync(NetworkStream stream, CancellationToken stop)
    {
        const string head = "HTTP/1.1 200 OK\r\nContent-Type: video/mp2t\r\nCache-Control: no-store\r\n" +
                            "X-Content-Type-Options: nosniff\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head), stop);
    }

    /// <summary>Sends a file, the whole of it or one byte range ("Range: bytes=a-b", "a-" or "-n").</summary>
    private async Task<bool> FileAsync(NetworkStream stream, Request request, string? path, bool keepAlive, CancellationToken stop)
    {
        FileStream file;
        try
        {
            if (path is null)
                throw new FileNotFoundException();
            file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, useAsync: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return await JsonAsync(stream, 404, new { Error = "not found, or the vault's drive is not plugged in" }, keepAlive, stop);
        }
        await using (file)
        {
            long size = file.Length;
            string type = TvApi.ContentType(path!);
            bool video = type.StartsWith("video/", StringComparison.Ordinal);
            string cache = type.StartsWith("image/", StringComparison.Ordinal) ? "Cache-Control: private, max-age=86400\r\n" : "Cache-Control: no-store\r\n";
            long start = 0, end = size - 1;
            int status = 200;
            if (request.Headers.TryGetValue("range", out string? range))
            {
                if (!TryParseRange(range, size, out start, out end))
                {
                    await WriteAsync(stream, 416, type, [], $"Content-Range: bytes */{size}\r\nAccept-Ranges: bytes\r\n", keepAlive, stop);
                    return true;
                }
                status = 206;
            }
            long length = size == 0 ? 0 : end - start + 1;
            string extra = "Accept-Ranges: bytes\r\n" + cache + (status == 206 ? $"Content-Range: bytes {start}-{end}/{size}\r\n" : "");
            await WriteHeadAsync(stream, status, type, length, extra, keepAlive, stop);
            if (request.Method == "HEAD" || length == 0)
                return true;
            file.Seek(start, SeekOrigin.Begin);
            var chunk = new byte[256 * 1024];
            long left = length;
            while (left > 0)
            {
                int read = await file.ReadAsync(chunk.AsMemory(0, (int)Math.Min(chunk.Length, left)), stop);
                if (read == 0)
                    return false; // The file shrank (or the drive went away): end the connection.
                await stream.WriteAsync(chunk.AsMemory(0, read), stop);
                left -= read;
                if (video)
                    KeepAwake.Touch();
            }
            return true;
        }
    }

    /// <summary>Parses one byte range. False for anything that cannot be served (416).</summary>
    public static bool TryParseRange(string header, long size, out long start, out long end)
    {
        start = 0;
        end = size - 1;
        header = header.Trim();
        if (!header.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase) || size <= 0)
            return false;
        string spec = header[6..].Split(',')[0].Trim(); // several ranges: serve the first
        int dash = spec.IndexOf('-');
        if (dash < 0)
            return false;
        string a = spec[..dash].Trim(), b = spec[(dash + 1)..].Trim();
        if (a.Length == 0)
        {
            if (!long.TryParse(b, out long suffix) || suffix <= 0)
                return false;
            start = Math.Max(0, size - suffix);
            return true;
        }
        if (!long.TryParse(a, out start) || start < 0 || start >= size)
            return false;
        if (b.Length > 0)
        {
            if (!long.TryParse(b, out end) || end < start)
                return false;
            end = Math.Min(end, size - 1);
        }
        return true;
    }

    private static async Task WriteAsync(NetworkStream stream, int status, string type, byte[] body, string? extra, bool keepAlive, CancellationToken stop)
    {
        await WriteHeadAsync(stream, status, type, body.Length, (extra ?? "") + "Cache-Control: no-store\r\n", keepAlive, stop);
        if (body.Length > 0)
            await stream.WriteAsync(body, stop);
    }

    private static async Task WriteHeadAsync(NetworkStream stream, int status, string type, long length, string extra, bool keepAlive, CancellationToken stop)
    {
        string reason = status switch
        {
            200 => "OK", 202 => "Accepted", 206 => "Partial Content", 302 => "Found", 400 => "Bad Request", 401 => "Unauthorized", 403 => "Forbidden",
            404 => "Not Found", 405 => "Method Not Allowed", 409 => "Conflict", 413 => "Payload Too Large", 416 => "Range Not Satisfiable",
            429 => "Too Many Requests", 503 => "Service Unavailable", _ => "Error",
        };
        string head = $"HTTP/1.1 {status} {reason}\r\nContent-Type: {type}\r\nContent-Length: {length}\r\n" +
                      "X-Content-Type-Options: nosniff\r\n" + extra +
                      $"Connection: {(keepAlive ? "keep-alive" : "close")}\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head), stop);
    }

    private static int HeaderEnd(byte[] buffer, int length)
    {
        for (int i = 0; i + 3 < length; i++)
            if (buffer[i] == '\r' && buffer[i + 1] == '\n' && buffer[i + 2] == '\r' && buffer[i + 3] == '\n')
                return i;
        return -1;
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] kv = pair.Split('=', 2);
            try
            {
                result[Uri.UnescapeDataString(kv[0].Replace('+', ' '))] = kv.Length > 1 ? Uri.UnescapeDataString(kv[1].Replace('+', ' ')) : "";
            }
            catch (UriFormatException)
            {
            }
        }
        return result;
    }
}
