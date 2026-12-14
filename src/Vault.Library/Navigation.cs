namespace Vault.Library;

/// <summary>
/// Everything the user can do, whatever the device. The Xbox controller, the keyboard and the test pipe
/// all turn their input into these, so the app behaves the same with each.
/// </summary>
public enum NavCommand
{
    Up,
    Down,
    Left,
    Right,
    /// <summary>A / Enter.</summary>
    Select,
    /// <summary>B / Escape / Backspace.</summary>
    Back,
    /// <summary>LB / Page Up: jump a page left.</summary>
    PageLeft,
    /// <summary>RB / Page Down: jump a page right.</summary>
    PageRight,
    /// <summary>Menu (≡) button.</summary>
    Menu,
    /// <summary>View (⧉) button: toggles full screen.</summary>
    View,
    /// <summary>X button.</summary>
    X,
    /// <summary>Y button.</summary>
    Y,
    /// <summary>Guide (centre) button, or View and Menu held together: the Guide menu (Phase 109).</summary>
    Guide,
}

/// <summary>
/// Focus position on the home screen: one row per shelf, and each row remembers its own column,
/// like Plex. Pure logic, so it is tested without a UI.
/// </summary>
public sealed class ShelfNavigator
{
    public const int PageSize = 5;
    private int[] _counts = [];
    private int[] _columns = [];
    private HashSet<int> _linked = [];

    public int Row { get; private set; }
    public int Column => _columns.Length == 0 ? 0 : _columns[Row];
    public bool IsEmpty => _counts.All(c => c == 0);

    /// <summary>The column a row remembers (where focus lands when moving into it).</summary>
    public int ColumnOf(int row) => row >= 0 && row < _columns.Length ? _columns[row] : 0;

    /// <summary>Sets the shelf sizes. Keeps the current position where it still exists.</summary>
    public void Reset(IReadOnlyList<int> rowCounts)
    {
        int[] oldColumns = _columns;
        _linked = [];
        _counts = rowCounts.ToArray();
        _columns = new int[_counts.Length];
        for (int r = 0; r < _counts.Length; r++)
            _columns[r] = r < oldColumns.Length ? Math.Clamp(oldColumns[r], 0, Math.Max(0, _counts[r] - 1)) : 0;
        Row = Math.Clamp(Row, 0, Math.Max(0, _counts.Length - 1));
        if (_counts.Length > 0 && _counts[Row] == 0)
            Row = FirstNonEmpty(Row, +1) ?? FirstNonEmpty(Row, -1) ?? 0;
    }

    /// <summary>
    /// Rows that act as one grid: moving up or down between two of them keeps the column (clamped to the shorter
    /// row) instead of each row's remembered one. Cleared by <see cref="Reset"/>.
    /// </summary>
    public void LinkColumns(IEnumerable<int> rows) => _linked = rows.ToHashSet();

    public void MoveTo(int row, int column)
    {
        if (row < 0 || row >= _counts.Length || _counts[row] == 0)
            return;
        Row = row;
        _columns[row] = Math.Clamp(column, 0, _counts[row] - 1);
    }

    /// <summary>Applies a movement. Returns true when the position changed.</summary>
    public bool Apply(NavCommand command)
    {
        if (IsEmpty)
            return false;
        (int row, int column) = (Row, Column);
        switch (command)
        {
            case NavCommand.Up:
                if (FirstNonEmpty(Row - 1, -1) is { } up)
                    Row = up;
                break;
            case NavCommand.Down:
                if (FirstNonEmpty(Row + 1, +1) is { } down)
                    Row = down;
                break;
            case NavCommand.Left:
                _columns[Row] = Math.Max(0, Column - 1);
                break;
            case NavCommand.Right:
                _columns[Row] = Math.Min(_counts[Row] - 1, Column + 1);
                break;
            case NavCommand.PageLeft:
                _columns[Row] = Math.Max(0, Column - PageSize);
                break;
            case NavCommand.PageRight:
                _columns[Row] = Math.Min(_counts[Row] - 1, Column + PageSize);
                break;
            default:
                return false;
        }
        if (row != Row && _linked.Contains(row) && _linked.Contains(Row))
            _columns[Row] = Math.Min(column, _counts[Row] - 1);
        return row != Row || column != Column;
    }

    private int? FirstNonEmpty(int start, int step)
    {
        for (int r = start; r >= 0 && r < _counts.Length; r += step)
        {
            if (_counts[r] > 0)
                return r;
        }
        return null;
    }
}

/// <summary>
/// Turns held buttons into repeated presses: one press at once, then after a delay a steady repeat that speeds up
/// once it has repeated <c>accelerateAfter</c> times (long shelves go by quickly), like holding an arrow key.
/// Times are in milliseconds so it is tested without a clock.
/// </summary>
public sealed class RepeatGate(int initialDelayMs = 350, int repeatMs = 110, int fastRepeatMs = 60, int accelerateAfter = 6)
{
    private readonly Dictionary<NavCommand, (long Next, int Repeats)> _state = [];

    /// <summary>Commands to fire now, given which ones are held at <paramref name="nowMs"/>.</summary>
    public IEnumerable<NavCommand> Update(IReadOnlySet<NavCommand> held, long nowMs, IReadOnlySet<NavCommand> repeatable)
    {
        var fire = new List<NavCommand>();
        foreach (NavCommand command in held)
        {
            if (!_state.TryGetValue(command, out var state))
            {
                fire.Add(command);
                _state[command] = (repeatable.Contains(command) ? nowMs + initialDelayMs : long.MaxValue, 0);
            }
            else if (nowMs >= state.Next)
            {
                fire.Add(command);
                int repeats = state.Repeats + 1;
                _state[command] = (nowMs + (repeats >= accelerateAfter ? fastRepeatMs : repeatMs), repeats);
            }
        }
        foreach (NavCommand released in _state.Keys.Where(k => !held.Contains(k)).ToList())
            _state.Remove(released);
        return fire;
    }
}
