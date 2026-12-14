namespace Vault.Library;

/// <summary>
/// Turns the controller's Guide button, and View and Menu held together, into one <see cref="NavCommand.Guide"/>
/// (Phase 109). The chord is the fallback for streams that cannot send Guide (Moonlight on Apple TV: tvOS keeps the
/// controller's Home button). View and Menu on their own then fire when they are let go, so pressing both never
/// also toggles full screen or opens a page's menu. Pure logic, times in milliseconds, tested without a controller.
/// </summary>
public sealed class GuideGate(int samePressGapMs = 200)
{
    private bool _active;
    private bool _chordThisPress;
    private bool _menuDown, _viewDown;
    private long _lastActive = long.MinValue / 2;

    /// <summary>
    /// Takes every button held now (Guide, Menu and View among them) and returns what to fire at once (Guide, or Menu
    /// or View just let go) and the held set without those three, for the repeat gate.
    /// </summary>
    public (IReadOnlyList<NavCommand> Fire, IReadOnlySet<NavCommand> Held) Update(IReadOnlySet<NavCommand> held, long nowMs)
    {
        var fire = new List<NavCommand>();
        bool menu = held.Contains(NavCommand.Menu), view = held.Contains(NavCommand.View);
        bool chord = menu && view;
        bool active = held.Contains(NavCommand.Guide) || chord;
        if (chord)
            _chordThisPress = true;

        // One Guide per press of Guide or of the chord. A stream that turns the chord into Guide (or Guide into the
        // chord) leaves at most a short gap between the two: still the same press.
        if (active && !_active && nowMs - _lastActive >= samePressGapMs)
            fire.Add(NavCommand.Guide);
        if (active)
            _lastActive = nowMs;
        _active = active;

        if (_menuDown && !menu && !_chordThisPress)
            fire.Add(NavCommand.Menu);
        if (_viewDown && !view && !_chordThisPress)
            fire.Add(NavCommand.View);
        _menuDown = menu;
        _viewDown = view;
        if (!menu && !view)
            _chordThisPress = false;

        var rest = new HashSet<NavCommand>(held);
        rest.Remove(NavCommand.Guide);
        rest.Remove(NavCommand.Menu);
        rest.Remove(NavCommand.View);
        return (fire, rest);
    }
}

/// <summary>What the Guide menu asks the window to do.</summary>
public enum GuideAction
{
    None,
    Close,
    Volume,
    Mute,
    Hub,
    Phone,
    ScreenOff,
    Exit,
}

/// <summary>One line of the Guide menu.</summary>
public sealed record GuideItem(GuideAction Action, string Label);

/// <summary>
/// The Guide menu (Phase 109): Resume, the system volume and Mute, Back to the hub (master, inside a wing), Phone &amp; TV,
/// Turn off the screen, and Exit (A twice). Up/Down picks, wrapping; Left/Right on Volume steps it; A does the item;
/// B or Guide closes. Pure logic, so the navigation is tested without a window.
/// </summary>
public sealed class GuideMenuModel
{
    public const int VolumeStep = 5;

    public GuideMenuModel(bool hub, bool screenOff, string screenOffLabel = "Turn off the screen")
    {
        var items = new List<GuideItem>
        {
            new(GuideAction.Close, "Resume"),
            new(GuideAction.Volume, "Volume"),
            new(GuideAction.Mute, "Mute"),
        };
        if (hub)
            items.Add(new(GuideAction.Hub, "Back to all vaults"));
        items.Add(new(GuideAction.Phone, "Phone & TV"));
        if (screenOff)
            items.Add(new(GuideAction.ScreenOff, screenOffLabel));
        items.Add(new(GuideAction.Exit, "Exit The Movie Vault"));
        Items = items;
    }

    public IReadOnlyList<GuideItem> Items { get; }
    public int Index { get; private set; }
    public GuideItem Current => Items[Index];

    /// <summary>True after the first A on Exit: the next A exits; moving away or B cancels.</summary>
    public bool ExitArmed { get; private set; }

    /// <summary>
    /// A click on a row (phase 123): that row is chosen and A pressed on it. A click on Exit arms it like A; a second
    /// click exits.
    /// </summary>
    public (GuideAction Action, int VolumeDelta) Pick(int index)
    {
        if (index < 0 || index >= Items.Count)
            return (GuideAction.None, 0);
        if (index != Index)
            ExitArmed = false;
        Index = index;
        return Apply(NavCommand.Select);
    }

    /// <summary>
    /// Applies one command. Returns what the window should do, and for Volume the step (+5 or -5 points).
    /// </summary>
    public (GuideAction Action, int VolumeDelta) Apply(NavCommand command)
    {
        switch (command)
        {
            case NavCommand.Up:
            case NavCommand.Down:
                Index = (Index + (command == NavCommand.Down ? 1 : -1) + Items.Count) % Items.Count;
                ExitArmed = false;
                return (GuideAction.None, 0);
            case NavCommand.Left:
            case NavCommand.Right:
                return Current.Action == GuideAction.Volume
                    ? (GuideAction.Volume, command == NavCommand.Right ? VolumeStep : -VolumeStep)
                    : (GuideAction.None, 0);
            case NavCommand.Back when ExitArmed:
                ExitArmed = false;
                return (GuideAction.None, 0);
            case NavCommand.Back:
            case NavCommand.Guide:
                return (GuideAction.Close, 0);
            case NavCommand.Select:
                if (Current.Action == GuideAction.Exit && !ExitArmed)
                {
                    ExitArmed = true;
                    return (GuideAction.None, 0);
                }
                // A on Volume mutes or unmutes, like the Mute line: Left/Right change it.
                return (Current.Action == GuideAction.Volume ? GuideAction.Mute : Current.Action, 0);
            default:
                return (GuideAction.None, 0);
        }
    }

    /// <summary>The volume after one step, 0–100, landing on the 5-point grid ("33" up gives 35, down gives 30).</summary>
    public static int Step(int volume, int delta)
    {
        int v = Math.Clamp(volume, 0, 100);
        int next = delta > 0 ? (v / VolumeStep + 1) * VolumeStep : ((v + VolumeStep - 1) / VolumeStep - 1) * VolumeStep;
        return Math.Clamp(next, 0, 100);
    }

    /// <summary>"Battery: full" style text for a wireless controller's level (0 empty to 3 full), null when unknown or wired.</summary>
    public static string? BatteryText(int? level) => level switch
    {
        0 => "Controller battery: empty",
        1 => "Controller battery: low",
        2 => "Controller battery: medium",
        3 => "Controller battery: full",
        _ => null,
    };
}

/// <summary>
/// Whether a Sunshine stream (Moonlight on the Apple TV) is running, from Sunshine's log: the last "CLIENT CONNECTED"
/// or "CLIENT DISCONNECTED" line in it. Turning the PC's screen off could blank or end the stream, so the Guide menu
/// only blacks out the app's own window while one runs.
/// </summary>
public static class SunshineStream
{
    public enum State
    {
        /// <summary>Sunshine is not running.</summary>
        None,
        /// <summary>Sunshine runs and its log says a client is connected.</summary>
        Streaming,
        /// <summary>Sunshine runs and its log says no client is connected.</summary>
        Idle,
        /// <summary>Sunshine runs but its log could not be read: treat it as a stream, to be safe.</summary>
        Unknown,
    }

    /// <summary>The state from whether Sunshine runs and its log's text (null when it could not be read).</summary>
    public static State From(bool sunshineRunning, string? logText)
    {
        if (!sunshineRunning)
            return State.None;
        if (logText is null)
            return State.Unknown;
        int connected = logText.LastIndexOf("CLIENT CONNECTED", StringComparison.Ordinal);
        int disconnected = logText.LastIndexOf("CLIENT DISCONNECTED", StringComparison.Ordinal);
        return connected > disconnected ? State.Streaming : State.Idle;
    }

    /// <summary>Where Sunshine keeps its log by default, and the one Apollo (a Sunshine fork) uses.</summary>
    public static IEnumerable<string> LogPaths(string programFiles) =>
    [
        Path.Combine(programFiles, "Sunshine", "config", "sunshine.log"),
        Path.Combine(programFiles, "Apollo", "config", "sunshine.log"),
    ];

    /// <summary>The process names a Sunshine or Apollo host runs as.</summary>
    public static readonly string[] ProcessNames = ["sunshine", "apollo"];
}
