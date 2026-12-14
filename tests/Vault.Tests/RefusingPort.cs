using System.Net;
using System.Net.Sockets;

namespace Vault.Tests;

/// <summary>
/// A loopback port where no server answers: every connection is reset at once. Windows retries a connect to a closed
/// loopback port for about two seconds before it gives up, so tests of "the server is off" spent most of their time
/// waiting; a reset fails the request at once, the same way for the code under test. Dispose it before a server is
/// started on the same port again.
/// </summary>
public sealed class RefusingPort : IDisposable
{
    private readonly Socket _listener = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);

    public RefusingPort(int port = 0)
    {
        _listener.Bind(new IPEndPoint(IPAddress.Loopback, port));
        _listener.Listen(16);
        Port = ((IPEndPoint)_listener.LocalEndPoint!).Port;
        _ = Task.Run(RefuseAsync);
    }

    public int Port { get; }

    public string Address => $"127.0.0.1:{Port}";

    private async Task RefuseAsync()
    {
        try
        {
            while (true)
            {
                Socket connection = await _listener.AcceptAsync();
                connection.LingerState = new LingerOption(true, 0); // close with a reset, not a goodbye
                connection.Close();
            }
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException)
        {
            // Disposed.
        }
    }

    public void Dispose() => _listener.Close();
}
