using System.Diagnostics;
using System.Net.Sockets;
using Microsoft.UI.Dispatching;
using Vault.Library;

namespace Vault.App.Services;

/// <summary>
/// Turns presses from phones (<see cref="PhoneRemote"/>) into controller commands on the UI thread, with the same
/// hold-to-repeat as the Xbox controller. Unlike the controller it works while the window is not in front: a phone
/// is only ever pointed at this app.
/// </summary>
public sealed class PhoneInput : IDisposable
{
    private static readonly IReadOnlySet<NavCommand> Repeatable = new HashSet<NavCommand>
    {
        NavCommand.Up, NavCommand.Down, NavCommand.Left, NavCommand.Right, NavCommand.PageLeft, NavCommand.PageRight,
    };

    private readonly DispatcherQueue _dispatcher;
    private readonly Action<NavCommand> _onCommand;
    private readonly PhoneHeld _held = new();
    private readonly RepeatGate _gate = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly DispatcherQueueTimer _timer;
    private PhoneRemote? _remote;

    public PhoneInput(DispatcherQueue dispatcher, Action<NavCommand> onCommand)
    {
        _dispatcher = dispatcher;
        _onCommand = onCommand;
        _timer = dispatcher.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(16);
        _timer.Tick += (_, _) => Poll();
    }

    /// <summary>A phone opened the controller page for the first time (UI thread).</summary>
    public event Action<string>? PhoneConnected;

    public bool IsRunning => _remote?.IsRunning == true;

    /// <summary>The link for the QR code, or null when the server is off or the PC has no home-network address.</summary>
    public string? Link => _remote is { IsRunning: true } r && PhoneRemote.LocalAddress() is { } host ? r.Link(host) : null;

    /// <summary>Starts the server (once). Returns an error message, or null when it is running.</summary>
    public string? Start(int port)
    {
        if (_remote is { IsRunning: true })
            return null;
        var remote = new PhoneRemote();
        remote.Pressed += (command, down) => _dispatcher.TryEnqueue(() =>
        {
            _held.Set(command, down, _clock.ElapsedMilliseconds);
            Poll();
            if (_held.Any)
                _timer.Start();
        });
        remote.ClientConnected += address => _dispatcher.TryEnqueue(() => PhoneConnected?.Invoke(address));
        try
        {
            remote.Start(port);
        }
        catch (SocketException ex)
        {
            remote.Dispose();
            return $"The phone remote could not start: {ex.Message}";
        }
        _remote = remote;
        return null;
    }

    private void Poll()
    {
        IReadOnlySet<NavCommand> held = _held.Held(_clock.ElapsedMilliseconds);
        foreach (NavCommand command in _gate.Update(held, _clock.ElapsedMilliseconds, Repeatable))
            _onCommand(command);
        if (!_held.Any && held.Count == 0)
            _timer.Stop();
    }

    public void Dispose()
    {
        _timer.Stop();
        _remote?.Dispose();
    }
}
