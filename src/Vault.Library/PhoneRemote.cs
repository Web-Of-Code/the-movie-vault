using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Vault.Library;

/// <summary>
/// A phone as a controller. A small web server on the home network (no internet, no account) serves a controller page
/// and takes button presses from it. Every request must carry the pairing code from the link shown as a QR code; it is
/// random per start, so other devices on the network cannot drive the app.
///   GET /?k=CODE                 the controller page
///   GET /p?k=CODE&amp;c=Up&amp;s=1       press (s=1, repeated while held as a heartbeat) or release (s=0) a button
/// Plain HTTP on a TcpListener (no URL reservation or admin rights needed), keep-alive, GET only, small requests only.
/// </summary>
public sealed class PhoneRemote : IDisposable
{
    public const int DefaultPort = 8765;
    private const int MaxRequestBytes = 8 * 1024;
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(60);

    private readonly string _page;
    private TcpListener? _listener;
    private CancellationTokenSource? _stop;
    private readonly HashSet<string> _clients = [];

    /// <summary>Buttons a phone can press: the controller's own commands.</summary>
    public static readonly IReadOnlySet<NavCommand> Buttons = new HashSet<NavCommand>
    {
        NavCommand.Up, NavCommand.Down, NavCommand.Left, NavCommand.Right, NavCommand.Select, NavCommand.Back,
        NavCommand.X, NavCommand.Y, NavCommand.PageLeft, NavCommand.PageRight, NavCommand.Menu, NavCommand.View,
    };

    public PhoneRemote(string? code = null, string? page = null)
    {
        Code = code ?? NewCode();
        _page = page ?? PhoneRemotePage.Html;
    }

    /// <summary>The pairing code every request must carry.</summary>
    public string Code { get; }

    /// <summary>The port the server listens on (once started).</summary>
    public int Port { get; private set; }

    public bool IsRunning => _listener is not null;

    /// <summary>A button went down (true) or up (false). Raised on a background thread.</summary>
    public event Action<NavCommand, bool>? Pressed;

    /// <summary>A device (by address) opened the controller page for the first time. Raised on a background thread.</summary>
    public event Action<string>? ClientConnected;

    /// <summary>Starts listening on all interfaces, on <paramref name="port"/> or the next free one of the ten after it.</summary>
    public void Start(int port = DefaultPort, IPAddress? address = null)
    {
        if (_listener is not null)
            return;
        SocketException? last = null;
        for (int p = port; p < port + 10; p++)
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
            return;
        }
        throw last ?? new SocketException((int)SocketError.AddressAlreadyInUse);
    }

    /// <summary>The link for the QR code, on this PC's home-network address.</summary>
    public string Link(string host) => $"http://{host}:{Port}/?k={Code}";

    /// <summary>
    /// This PC's address on the home network: an IPv4 address of a working Wi-Fi or Ethernet adapter with a gateway,
    /// ahead of VPN, tunnel and virtual adapters; private ranges first. Null when there is no network.
    /// </summary>
    public static string? LocalAddress()
    {
        var candidates = new List<(IPAddress Address, int Rank)>();
        foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up
                || nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                continue;
            IPInterfaceProperties props = nic.GetIPProperties();
            bool gateway = props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
            string name = (nic.Name + " " + nic.Description).ToLowerInvariant();
            // VPN and virtual adapters often have a gateway too (NordLynx does), but a phone on the Wi-Fi cannot reach them.
            string[] virtualWords = ["virtual", "vethernet", "hyper-v", "vmware", "virtualbox", "wsl", "vpn", "tunnel", "wireguard",
                "nordlynx", "tap-", "openvpn", "tailscale", "zerotier", "hamachi", "loopback", "bluetooth"];
            bool looksVirtual = virtualWords.Any(name.Contains);
            bool physical = nic.NetworkInterfaceType is NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.Ethernet
                or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetT;
            foreach (UnicastIPAddressInformation info in props.UnicastAddresses)
            {
                if (info.Address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(info.Address))
                    continue;
                byte[] b = info.Address.GetAddressBytes();
                bool isPrivate = b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168);
                if (b[0] == 169 && b[1] == 254)
                    continue; // No DHCP lease.
                candidates.Add((info.Address, (looksVirtual ? 8 : 0) + (gateway ? 0 : 4) + (physical ? 0 : 2) + (isPrivate ? 0 : 1)));
            }
        }
        return candidates.OrderBy(c => c.Rank).Select(c => c.Address.ToString()).FirstOrDefault();
    }

    /// <summary>A random pairing code: 8 characters from an alphabet without look-alikes.</summary>
    public static string NewCode()
    {
        const string alphabet = "abcdefghjkmnpqrstuvwxyz23456789";
        return string.Create(8, 0, (span, _) =>
        {
            for (int i = 0; i < span.Length; i++)
                span[i] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
        });
    }

    public void Dispose()
    {
        _stop?.Cancel();
        _listener?.Stop();
        _listener = null;
    }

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

    private async Task ServeAsync(TcpClient client, CancellationToken stop)
    {
        using (client)
        {
            client.NoDelay = true;
            string remote = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "?";
            NetworkStream stream = client.GetStream();
            var buffer = new byte[MaxRequestBytes];
            int filled = 0;
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    // Read until the end of the headers. Requests have no body (GET only).
                    int end;
                    while ((end = HeaderEnd(buffer, filled)) < 0)
                    {
                        if (filled == buffer.Length)
                            return; // Too big: not ours.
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

                    (int status, string type, byte[] body) = Handle(head, remote);
                    string reason = status switch { 200 => "OK", 204 => "No Content", 403 => "Forbidden", 404 => "Not Found", _ => "Bad Request" };
                    var header = new StringBuilder()
                        .Append($"HTTP/1.1 {status} {reason}\r\n")
                        .Append($"Content-Type: {type}\r\n")
                        .Append($"Content-Length: {body.Length}\r\n")
                        .Append("Cache-Control: no-store\r\n")
                        .Append("X-Content-Type-Options: nosniff\r\n")
                        .Append("Connection: keep-alive\r\n\r\n");
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(header.ToString()), stop);
                    if (body.Length > 0)
                        await stream.WriteAsync(body, stop);
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException or ObjectDisposedException)
            {
                // The phone went away or idled out.
            }
        }
    }

    /// <summary>Answers one request. Public for tests.</summary>
    public (int Status, string ContentType, byte[] Body) Handle(string head, string remote)
    {
        string requestLine = head.Split("\r\n", 2)[0];
        string[] parts = requestLine.Split(' ');
        if (parts.Length != 3 || parts[0] != "GET")
            return (400, "text/plain", Encoding.UTF8.GetBytes("Bad request"));
        string target = parts[1];
        string path = target.Split('?', 2)[0];
        var query = ParseQuery(target.Contains('?') ? target.Split('?', 2)[1] : "");

        if (path == "/favicon.ico")
            return (404, "text/plain", []);
        if (!query.TryGetValue("k", out string? key) || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(key), Encoding.ASCII.GetBytes(Code)))
            return (403, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(
                "<!doctype html><meta name=viewport content=\"width=device-width\"><body style=\"font-family:sans-serif;background:#090b12;color:#ccd\">" +
                "<p>This link is out of date. Scan the QR code on the TV again (Phone, on the home screen's top bar).</p>"));

        switch (path)
        {
            case "/":
                bool first;
                lock (_clients)
                    first = _clients.Add(remote);
                if (first)
                    ClientConnected?.Invoke(remote);
                return (200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(_page));
            case "/p" when query.TryGetValue("c", out string? c) && c.Length > 0 && char.IsLetter(c[0])
                           && Enum.TryParse(c, ignoreCase: false, out NavCommand command)
                           && Buttons.Contains(command) && query.TryGetValue("s", out string? s) && s is "0" or "1":
                Pressed?.Invoke(command, s == "1");
                return (204, "text/plain", []);
            default:
                return (404, "text/plain", Encoding.UTF8.GetBytes("Not found"));
        }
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
            result[Uri.UnescapeDataString(kv[0])] = kv.Length > 1 ? Uri.UnescapeDataString(kv[1].Replace('+', ' ')) : "";
        }
        return result;
    }
}

/// <summary>
/// Tracks buttons held on phones. A held button is re-sent as a heartbeat; one not heard from for
/// <see cref="ExpireMs"/> counts as released (the phone locked or lost Wi-Fi mid-press). Times in milliseconds for tests.
/// </summary>
public sealed class PhoneHeld
{
    public const long ExpireMs = 900;
    private readonly Dictionary<NavCommand, long> _lastSeen = [];

    /// <summary>Pressed since the last <see cref="Held"/>: a tap that was released before it was read still counts once.</summary>
    private readonly HashSet<NavCommand> _fresh = [];

    public void Set(NavCommand command, bool down, long nowMs)
    {
        if (down)
        {
            if (!_lastSeen.ContainsKey(command))
                _fresh.Add(command);
            _lastSeen[command] = nowMs;
        }
        else
        {
            _lastSeen.Remove(command);
        }
    }

    /// <summary>The buttons held now (expired ones are dropped), plus any tapped since the last call.</summary>
    public IReadOnlySet<NavCommand> Held(long nowMs)
    {
        foreach (NavCommand stale in _lastSeen.Where(kv => nowMs - kv.Value > ExpireMs).Select(kv => kv.Key).ToList())
            _lastSeen.Remove(stale);
        var held = _lastSeen.Keys.ToHashSet();
        held.UnionWith(_fresh);
        _fresh.Clear();
        return held;
    }

    public bool Any => _lastSeen.Count > 0 || _fresh.Count > 0;
}
