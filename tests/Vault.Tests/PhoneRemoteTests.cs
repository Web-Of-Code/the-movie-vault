using System.Collections.Concurrent;
using System.Net;
using Vault.Library;
using Xunit;

namespace Vault.Tests;

public class PhoneRemoteTests
{
    private const string Code = "abcd2345";

    [Fact]
    public void RequestsNeedThePairingCode()
    {
        var remote = new PhoneRemote(Code);
        Assert.Equal(403, remote.Handle("GET / HTTP/1.1\r\nHost: x", "10.0.0.5").Status);
        Assert.Equal(403, remote.Handle("GET /?k=wrong123 HTTP/1.1", "10.0.0.5").Status);
        Assert.Equal(403, remote.Handle("GET /p?c=Up&s=1 HTTP/1.1", "10.0.0.5").Status);
        Assert.Equal(200, remote.Handle($"GET /?k={Code} HTTP/1.1", "10.0.0.5").Status);
    }

    [Fact]
    public void PressesBecomeControllerCommands()
    {
        var remote = new PhoneRemote(Code);
        var seen = new List<(NavCommand, bool)>();
        remote.Pressed += (c, down) => seen.Add((c, down));

        Assert.Equal(204, remote.Handle($"GET /p?k={Code}&c=Up&s=1 HTTP/1.1", "p").Status);
        Assert.Equal(204, remote.Handle($"GET /p?k={Code}&c=Up&s=0 HTTP/1.1", "p").Status);
        Assert.Equal(204, remote.Handle($"GET /p?k={Code}&c=Select&s=1 HTTP/1.1", "p").Status);
        Assert.Equal([(NavCommand.Up, true), (NavCommand.Up, false), (NavCommand.Select, true)], seen);

        // Unknown, numeric or malformed presses are refused without raising anything.
        Assert.Equal(404, remote.Handle($"GET /p?k={Code}&c=Explode&s=1 HTTP/1.1", "p").Status);
        Assert.Equal(404, remote.Handle($"GET /p?k={Code}&c=5&s=1 HTTP/1.1", "p").Status);
        Assert.Equal(404, remote.Handle($"GET /p?k={Code}&c=Up&s=2 HTTP/1.1", "p").Status);
        Assert.Equal(400, remote.Handle($"POST /p?k={Code}&c=Up&s=1 HTTP/1.1", "p").Status);
        Assert.Equal(3, seen.Count);
    }

    [Fact]
    public void FirstPageLoadPerDeviceIsReported()
    {
        var remote = new PhoneRemote(Code);
        var clients = new List<string>();
        remote.ClientConnected += clients.Add;
        remote.Handle($"GET /?k={Code} HTTP/1.1", "10.0.0.5");
        remote.Handle($"GET /?k={Code} HTTP/1.1", "10.0.0.5");
        remote.Handle($"GET /?k={Code} HTTP/1.1", "10.0.0.6");
        Assert.Equal(["10.0.0.5", "10.0.0.6"], clients);
    }

    [Fact]
    public async Task ServesThePageAndPressesOverHttp()
    {
        using var remote = new PhoneRemote(Code);
        var presses = new ConcurrentQueue<(NavCommand, bool)>();
        remote.Pressed += (c, down) => presses.Enqueue((c, down));
        remote.Start(0, IPAddress.Loopback);
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{remote.Port}") };

        string page = await http.GetStringAsync($"/?k={Code}");
        Assert.Contains("THE MOVIE VAULT", page);
        Assert.Equal(HttpStatusCode.Forbidden, (await http.GetAsync("/?k=nope")).StatusCode);
        // Several requests on one kept-alive connection.
        Assert.Equal(HttpStatusCode.NoContent, (await http.GetAsync($"/p?k={Code}&c=Right&s=1")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await http.GetAsync($"/p?k={Code}&c=Right&s=0")).StatusCode);
        Assert.Equal([(NavCommand.Right, true), (NavCommand.Right, false)], presses.ToArray());
    }

    [Fact]
    public void CodesAreRandomAndReadable()
    {
        string a = PhoneRemote.NewCode(), b = PhoneRemote.NewCode();
        Assert.NotEqual(a, b);
        Assert.Equal(8, a.Length);
        Assert.DoesNotContain(a, ch => "0o1il".Contains(ch));
    }

    [Fact]
    public void HeldButtonsExpireAndTapsCountOnce()
    {
        var held = new PhoneHeld();
        held.Set(NavCommand.Up, true, 0);
        Assert.Contains(NavCommand.Up, held.Held(100));
        held.Set(NavCommand.Up, true, 250);                          // heartbeat
        Assert.Contains(NavCommand.Up, held.Held(1000));             // 750 ms after the heartbeat: still held
        Assert.DoesNotContain(NavCommand.Up, held.Held(1200));       // quiet too long: released

        held.Set(NavCommand.Select, true, 2000);                     // a quick tap, released before it was read
        held.Set(NavCommand.Select, false, 2010);
        Assert.Contains(NavCommand.Select, held.Held(2016));         // still seen once
        Assert.Empty(held.Held(2032));
        Assert.False(held.Any);
    }
}
