using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Vault.Library;
using Windows.Gaming.Input;

namespace Vault.App.Services;

/// <summary>
/// Reads Xbox controllers through Windows.Gaming.Input (part of Windows, nothing to install) on the UI thread,
/// about 60 times a second, and turns them into <see cref="NavCommand"/>s.
///   D-pad / left stick   move      A select     B back      X / Y   page actions
///   LB / RB              page jump Menu menu    View full screen
///   Guide, or View and Menu held together: the Guide menu (Guide is read through XInput; see <see cref="GuideGate"/>)
/// Movement repeats while held (see <see cref="RepeatGate"/>); buttons fire once per press; View and Menu alone fire
/// when let go, so the chord never also does what they do.
/// </summary>
public sealed class GamepadInput : IDisposable
{
    private const double StickThreshold = 0.6;

    private static readonly IReadOnlySet<NavCommand> Repeatable = new HashSet<NavCommand>
    {
        NavCommand.Up, NavCommand.Down, NavCommand.Left, NavCommand.Right, NavCommand.PageLeft, NavCommand.PageRight,
    };

    private readonly DispatcherQueueTimer _timer;
    private readonly RepeatGate _gate = new();
    private readonly GuideGate _guide = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Action<NavCommand> _onCommand;
    private readonly DispatcherQueue _dispatcher;

    public GamepadInput(DispatcherQueue dispatcher, Action<NavCommand> onCommand)
    {
        _onCommand = onCommand;
        _dispatcher = dispatcher;
        // Gamepad.Gamepads fills in through these events; subscribing early makes already-connected pads show up.
        Gamepad.GamepadAdded += OnGamepadChanged;
        Gamepad.GamepadRemoved += OnGamepadChanged;

        _timer = dispatcher.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(16);
        _timer.Tick += (_, _) => Poll();
        _timer.Start();
    }

    /// <summary>Raised when a controller is connected or disconnected.</summary>
    public event Action<int>? ControllersChanged;

    public int ControllerCount => Gamepad.Gamepads.Count;

    /// <summary>
    /// False while the app's window is not in front (a game is being played): the controller then drives nothing here.
    /// Buttons are still read, so a button held while the window comes back does not fire until it is pressed again.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Windows raises these on a background thread; listeners touch the UI, so they run on the UI thread.</summary>
    private void OnGamepadChanged(object? sender, Gamepad e) =>
        _dispatcher.TryEnqueue(() => ControllersChanged?.Invoke(Gamepad.Gamepads.Count));

    private void Poll()
    {
        var held = new HashSet<NavCommand>();
        foreach (Gamepad pad in Gamepad.Gamepads)
        {
            GamepadReading r = pad.GetCurrentReading();
            GamepadButtons b = r.Buttons;
            if (b.HasFlag(GamepadButtons.DPadUp) || r.LeftThumbstickY > StickThreshold) held.Add(NavCommand.Up);
            if (b.HasFlag(GamepadButtons.DPadDown) || r.LeftThumbstickY < -StickThreshold) held.Add(NavCommand.Down);
            if (b.HasFlag(GamepadButtons.DPadLeft) || r.LeftThumbstickX < -StickThreshold) held.Add(NavCommand.Left);
            if (b.HasFlag(GamepadButtons.DPadRight) || r.LeftThumbstickX > StickThreshold) held.Add(NavCommand.Right);
            if (b.HasFlag(GamepadButtons.A)) held.Add(NavCommand.Select);
            if (b.HasFlag(GamepadButtons.B)) held.Add(NavCommand.Back);
            if (b.HasFlag(GamepadButtons.X)) held.Add(NavCommand.X);
            if (b.HasFlag(GamepadButtons.Y)) held.Add(NavCommand.Y);
            if (b.HasFlag(GamepadButtons.LeftShoulder)) held.Add(NavCommand.PageLeft);
            if (b.HasFlag(GamepadButtons.RightShoulder)) held.Add(NavCommand.PageRight);
            if (b.HasFlag(GamepadButtons.Menu)) held.Add(NavCommand.Menu);
            if (b.HasFlag(GamepadButtons.View)) held.Add(NavCommand.View);
        }

        if (XInput.GuideHeld())
            held.Add(NavCommand.Guide);

        long now = _clock.ElapsedMilliseconds;
        var (special, rest) = _guide.Update(held, now);
        var fire = special.Concat(_gate.Update(rest, now, Repeatable)).ToList();
        if (!Enabled)
            return;
        foreach (NavCommand command in fire)
            _onCommand(command);
    }

    public void Dispose()
    {
        _timer.Stop();
        Gamepad.GamepadAdded -= OnGamepadChanged;
        Gamepad.GamepadRemoved -= OnGamepadChanged;
    }
}
