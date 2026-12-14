using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Vault.Library;

namespace Vault.App.Services;

/// <summary>
/// Controller navigation for a page laid out in rows (shelves, button bars, season tabs, episode strips).
/// Each row remembers its own column (<see cref="ShelfNavigator"/>). The focused element grows slightly and
/// shows the vault's blue-violet glow ring; mouse clicks and Tab keep the position in sync.
/// </summary>
public sealed class FocusRows
{
    private readonly ShelfNavigator _navigator = new();
    private readonly List<List<FrameworkElement>> _rows = [];
    private readonly Dictionary<FrameworkElement, Action> _actions = [];
    private readonly Dictionary<FrameworkElement, (int Row, int Column)> _positions = [];
    private readonly HashSet<FrameworkElement> _prepared = [];

    /// <summary>Raised when focus moves to another element (row, column, element).</summary>
    public event Action<int, int, FrameworkElement>? FocusChanged;

    /// <summary>Optional custom scrolling for a newly focused element; by default the element is brought into view.</summary>
    public Action<FrameworkElement>? ScrollIntoView { get; set; }

    /// <summary>Elements that show only the ring when focused, without growing (e.g. a full-width seek bar).</summary>
    public HashSet<FrameworkElement> FixedSize { get; } = [];

    /// <summary>How much a focused element grows.</summary>
    public float FocusScale { get; set; } = 1.07f;

    /// <summary>How long the mouse rests on an element before it takes focus.</summary>
    public static readonly TimeSpan HoverDelay = TimeSpan.FromMilliseconds(250);

    private static long _lastPointerMoveMs = -10_000;
    private static readonly System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew();
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _hoverTimer;
    private FrameworkElement? _hoverTarget;

    /// <summary>
    /// Called for every real mouse movement (MainWindow). Hover only counts right after the mouse moved, so tiles
    /// scrolling under a resting pointer while the controller is used never take focus.
    /// </summary>
    public static void NotePointerMoved() => _lastPointerMoveMs = Clock.ElapsedMilliseconds;

    public int Row => _navigator.Row;
    public int Column => _navigator.Column;

    /// <summary>The column a row remembers.</summary>
    public int ColumnOf(int row) => _navigator.ColumnOf(row);

    public FrameworkElement? Current =>
        _rows.Count > Row && _rows[Row].Count > Column ? _rows[Row][Column] : null;

    /// <summary>Replaces all rows. Keeps each row's column where possible.</summary>
    public void SetRows(IReadOnlyList<IReadOnlyList<(FrameworkElement Element, Action Action)>> rows)
    {
        _rows.Clear();
        _actions.Clear();
        _positions.Clear();
        for (int r = 0; r < rows.Count; r++)
        {
            var row = new List<FrameworkElement>();
            for (int c = 0; c < rows[r].Count; c++)
            {
                (FrameworkElement element, Action action) = rows[r][c];
                row.Add(element);
                _actions[element] = action;
                _positions[element] = (r, c);
                Prepare(element);
            }
            _rows.Add(row);
        }
        _navigator.Reset(_rows.Select(r => r.Count).ToList());
    }

    /// <summary>Rows that move as one grid: up and down between them keep the column (call after <see cref="SetRows"/>).</summary>
    public void LinkColumns(IEnumerable<int> rows) => _navigator.LinkColumns(rows);

    /// <summary>Replaces one row (e.g. the episode strip when the season changes) and puts focus on its first item.</summary>
    public void ReplaceRow(int rowIndex, IReadOnlyList<(FrameworkElement Element, Action Action)> items, bool focus)
    {
        var all = _rows.Select((row, r) => r == rowIndex
            ? (IReadOnlyList<(FrameworkElement, Action)>)items
            : row.Select(e => (e, _actions[e])).ToList()).ToList();
        int keepRow = Row;
        SetRows(all);
        if (focus && items.Count > 0)
            MoveTo(rowIndex, 0);
        else
            MoveTo(keepRow, Column);
    }

    /// <summary>Handles movement and Select. Returns false for commands the page should handle itself.</summary>
    public bool Handle(NavCommand command)
    {
        if (command == NavCommand.Select)
        {
            if (Current is { } element && _actions.TryGetValue(element, out Action? action))
                action();
            return Current is not null;
        }
        if (command is not (NavCommand.Up or NavCommand.Down or NavCommand.Left or NavCommand.Right or NavCommand.PageLeft or NavCommand.PageRight))
            return false;
        if (_navigator.Apply(command))
            ApplyFocus();
        return true; // At an edge the press is still ours: nothing else should move.
    }

    public void MoveTo(int row, int column) => MoveTo(row, column, scroll: true);

    /// <summary>Moves focus. Without <paramref name="scroll"/> the view stays put (hover: the tile is under the mouse).</summary>
    public void MoveTo(int row, int column, bool scroll)
    {
        _navigator.MoveTo(row, column);
        ApplyFocus(scroll);
    }

    /// <summary>Focus on the element the mouse rests on, without scrolling (also used by the test pipe).</summary>
    public void Hover(FrameworkElement element)
    {
        if (_positions.TryGetValue(element, out var position))
            MoveTo(position.Row, position.Column, scroll: false);
    }

    /// <summary>The element at a row and column, if there is one.</summary>
    public FrameworkElement? ElementAt(int row, int column) =>
        row >= 0 && row < _rows.Count && column >= 0 && column < _rows[row].Count ? _rows[row][column] : null;

    /// <summary>Puts keyboard focus on the current element (e.g. after the page is shown again).</summary>
    public void ApplyFocus() => ApplyFocus(scroll: true);

    private void ApplyFocus(bool scroll)
    {
        if (Current is not Control control)
            return;
        // Programmatic, so OnGotFocus can tell this apart from focus the mouse or Tab moved.
        control.Focus(FocusState.Programmatic);
        if (scroll && ScrollIntoView is { } custom)
            custom(control);
        else if (scroll)
            control.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = true });
        FocusChanged?.Invoke(Row, Column, control);
    }

    private void Prepare(FrameworkElement element)
    {
        if (!_prepared.Add(element))
            return; // Handlers are attached once, even when rows are rebuilt.
        element.ScaleTransition ??= new Vector3Transition { Duration = TimeSpan.FromMilliseconds(140) };
        element.SizeChanged += (_, _) => element.CenterPoint = new Vector3((float)element.ActualWidth / 2, (float)element.ActualHeight / 2, 0);
        element.GotFocus += OnGotFocus;
        element.PointerEntered += OnPointerEntered;
        element.PointerExited += (_, _) =>
        {
            if (_hoverTarget == element)
                _hoverTimer?.Stop();
        };
        element.LostFocus += OnLostFocus;
        if (element is Button button)
            button.Click += OnClick;
    }

    private void OnPointerEntered(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Mouse
            || Clock.ElapsedMilliseconds - _lastPointerMoveMs > 400)
            return;
        _hoverTarget = (FrameworkElement)sender;
        if (_hoverTimer is null)
        {
            _hoverTimer = _hoverTarget.DispatcherQueue.CreateTimer();
            _hoverTimer.IsRepeating = false;
            _hoverTimer.Interval = HoverDelay;
            _hoverTimer.Tick += (_, _) =>
            {
                if (_hoverTarget is { } target && target != Current)
                    Hover(target);
            };
        }
        _hoverTimer.Stop();
        _hoverTimer.Start();
    }

    private void OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement element && _actions.TryGetValue(element, out Action? action))
            action();
    }

    private void OnGotFocus(object sender, RoutedEventArgs e)
    {
        var element = (FrameworkElement)sender;
        if (!FixedSize.Contains(element))
            element.Scale = new Vector3(FocusScale, FocusScale, 1);
        Canvas.SetZIndex(element, 10);
        SetRing(element, true);
        // Focus that came from the mouse or Tab: follow it, so the controller continues from there. GotFocus arrives
        // after the request, so with quick moves (a held button) a GotFocus for our own earlier request, now
        // Programmatic or already Unfocused, must not pull the position back.
        if (element is Control { FocusState: FocusState.Pointer or FocusState.Keyboard }
            && _positions.TryGetValue(element, out var position) && (position.Row != Row || position.Column != Column))
        {
            _navigator.MoveTo(position.Row, position.Column);
            FocusChanged?.Invoke(Row, Column, element);
        }
    }

    private void OnLostFocus(object sender, RoutedEventArgs e)
    {
        var element = (FrameworkElement)sender;
        element.Scale = Vector3.One;
        Canvas.SetZIndex(element, 0);
        SetRing(element, false);
    }

    /// <summary>Shows or hides the element's focus ring: the first descendant Border tagged "ring".</summary>
    private static void SetRing(DependencyObject root, bool visible)
    {
        if (FindRing(root) is { } ring)
            ring.Opacity = visible ? 1 : 0;
    }

    private static Border? FindRing(DependencyObject root)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is Border { Tag: "ring" } ring)
                return ring;
            if (FindRing(child) is { } found)
                return found;
        }
        return null;
    }
}
