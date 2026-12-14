using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Shapes;
using Vault.App.Services;
using Vault.Library;
using Vault.Master;
using Windows.UI;

namespace Vault.App.Pages;

/// <summary>
/// Search across every vault (master mode). Controller rows, top to bottom: the seven keyboard rows, the vault chips,
/// then the result rows. Movement is worked out here rather than by FocusRows' per-row memory, so the keyboard and
/// the poster grid behave as grids: Down keeps the column, Right off the keyboard goes into the results, Left off the
/// results comes back to the last key, Up from the results reaches the chips. A physical keyboard types directly
/// (<see cref="ITextEntryPage"/>); X deletes, Y clears, B goes back.
/// </summary>
public sealed partial class MasterSearchPage : Page, INavPage, ITextEntryPage
{
    private const int KeyRows = 7;
    private const int ChipRow = KeyRows;
    private const int FirstResultRow = KeyRows + 1;
    private const int KeyColumns = 6;
    private const double TileWidth = 160, TileGap = 26;
    private const int MaxShown = 120;
    private const double KeySize = 84, KeyGap = 10;

    /// <summary>The keyboard: A to Z and the digits six to a row, then Space, Delete and Clear two columns wide each.</summary>
    private static readonly string[][] Layout = OnScreenKeys.Layout(done: false);

    private readonly FocusRows _rows = new();
    private readonly List<List<(Button Key, string Label)>> _keys = [];
    private string _query = string.Empty;
    private int _columns = 6; // result columns: as many 160-wide posters as the screen's width allows
    private string? _vaultFilter;
    private IReadOnlyList<SearchHit> _hits = [];
    private IReadOnlyList<SearchHit> _shown = [];
    private List<(FrameworkElement, Action)> _chipItems = [];
    private (int Row, int Column) _lastKey = (0, 0);
    private (int Row, int Column) _lastResult = (0, 0); // in result rows, for Right off the keyboard
    private int _keyX; // the keyboard column (0-5) Up and Down keep
    private string? _backdrop;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _caretTimer;

    public MasterSearchPage()
    {
        InitializeComponent();
        BuildKeyboard();
        _rows.FocusChanged += OnFocusChanged;
        // A narrower screen (16:10, 4:3) has room for fewer posters per row; redraw when that changes.
        ResultsScroll.SizeChanged += (_, _) =>
        {
            if (ColumnsFor(ResultsScroll.ActualWidth) != _columns)
                Run(resetScroll: false);
        };
        _rows.ScrollIntoView = element =>
        {
            if (_rows.Row >= FirstResultRow)
                element.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = true, VerticalAlignmentRatio = 0.3 });
        };
    }

    private static MasterLibrary Master => App.Master!;

    private int ResultRows => (_shown.Count + _columns - 1) / _columns;

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        Master.Changed -= OnMasterChanged;
        Master.Changed += OnMasterChanged;
        if (_caretTimer is null)
        {
            _caretTimer = DispatcherQueue.CreateTimer();
            _caretTimer.Interval = TimeSpan.FromMilliseconds(560);
            _caretTimer.Tick += (_, _) => Caret.Opacity = Caret.Opacity > 0 ? 0 : 1;
        }
        _caretTimer.Start();
        if (e.NavigationMode == NavigationMode.New && e.Parameter is string typed)
        {
            _query = typed.ToUpperInvariant(); // a key typed on the hub starts a new search with it
            _vaultFilter = null;
        }
        if (e.NavigationMode == NavigationMode.Back && MainWindow.Instance.OpenWingId is { } wing)
            _ = Task.Run(() => Master.Reload(wing)); // back from a wing: what was played there shows in its catalog
        Run(resetScroll: e.NavigationMode != NavigationMode.Back);
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (e.NavigationMode == NavigationMode.Back)
                _rows.MoveTo(_rows.Row, _rows.Column);
            else
                MoveToKey(_lastKey.Row, _lastKey.Column);
        });
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        Master.Changed -= OnMasterChanged;
        _caretTimer?.Stop();
    }

    private void OnMasterChanged() => DispatcherQueue.TryEnqueue(() => Run(resetScroll: false));

    // ---- Typing ----

    public void TypeText(string text)
    {
        _query = (_query + text.ToUpperInvariant()).TrimStart();
        Run(resetScroll: true);
    }

    public bool Backspace()
    {
        if (_query.Length == 0)
            return false;
        _query = _query[..^1];
        Run(resetScroll: true);
        return true;
    }

    private void Clear()
    {
        _query = string.Empty;
        _vaultFilter = null;
        Run(resetScroll: true);
    }

    private void Press(string label)
    {
        switch (label)
        {
            case "SPACE":
                if (_query.Length > 0 && !_query.EndsWith(' '))
                    TypeText(" ");
                break;
            case "DELETE":
                Backspace();
                break;
            case "CLEAR":
                Clear();
                break;
            default:
                TypeText(label);
                break;
        }
    }

    // ---- Searching and drawing ----

    /// <summary>Runs the search and redraws the query, chips and results, keeping focus where it can.</summary>
    private void Run(bool resetScroll)
    {
        QueryText.Text = _query;
        Caret.Opacity = 1; // solid while typing
        _caretTimer?.Stop();
        _caretTimer?.Start();
        QueryPlaceholder.Visibility = _query.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

        _hits = [.. Master.Search(_query).Where(h => h.Title.InVault)];
        if (_vaultFilter is not null && !_hits.Any(h => h.Vault.Id == _vaultFilter))
            _vaultFilter = null;
        var filtered = _hits.Where(h => _vaultFilter is null || h.Vault.Id == _vaultFilter).ToList();
        _shown = filtered.Take(MaxShown).ToList();
        if (ResultsScroll.ActualWidth > 0)
            _columns = ColumnsFor(ResultsScroll.ActualWidth);

        BuildChips();
        BuildResults();
        UpdateSummary(filtered.Count);

        var rows = new List<IReadOnlyList<(FrameworkElement, Action)>>();
        foreach (var keyRow in _keys)
            rows.Add([.. keyRow.Select(k => ((FrameworkElement)k.Key, (Action)(() => Press(k.Label))))]);
        rows.Add(_chipItems);
        for (int r = 0; r < ResultRows; r++)
        {
            var row = new List<(FrameworkElement, Action)>();
            var panel = (StackPanel)Results.Children[r];
            for (int c = 0; c < panel.Children.Count; c++)
            {
                SearchHit hit = _shown[r * _columns + c];
                row.Add(((FrameworkElement)panel.Children[c], () => Open(hit)));
            }
            rows.Add(row);
        }
        (int row0, int column0) = (_rows.Row, _rows.Column);
        _rows.SetRows(rows);
        if (resetScroll)
        {
            ResultsScroll.ChangeView(null, 0, null, disableAnimation: true);
            _lastResult = (0, 0);
        }
        if (_shown.Count == 0 || (resetScroll && !_shown.Any(h => BackdropOf(h) == _backdrop)))
            HideBackdrop(); // a new search: the old result's vault no longer belongs behind it

        // Keep focus: on the keyboard it stays on the same key; in the results it stays put while the rows exist.
        if (row0 < KeyRows)
            _rows.MoveTo(row0, column0);
        else if (row0 == ChipRow && _chipItems.Count > 0)
            _rows.MoveTo(ChipRow, Math.Min(column0, _chipItems.Count - 1));
        else if (row0 >= FirstResultRow && row0 - FirstResultRow < ResultRows)
            _rows.MoveTo(row0, column0);
        else
            MoveToKey(_lastKey.Row, _lastKey.Column);
    }

    private void UpdateSummary(int filteredCount)
    {
        if (_query.Trim().Length == 0)
        {
            int titles = Master.Vaults.Sum(v => v.Snapshot.Titles.Count(t => t.InVault));
            int online = Master.Vaults.Count(v => v.Online);
            Summary.Text = $"{titles:N0} titles · {Master.Vaults.Count} vaults · {online} online";
            ResultsEmpty.Text = "Search every vault at once. Offline vaults are searched from their saved catalogs, so you can see what is on a drive before plugging it in.";
            ResultsEmpty.Visibility = Visibility.Visible;
            return;
        }
        int vaults = _hits.Select(h => h.Vault.Id).Distinct().Count();
        Summary.Text = _hits.Count == 0
            ? "No matches"
            : $"{_hits.Count:N0} {(_hits.Count == 1 ? "match" : "matches")} in {vaults} {(vaults == 1 ? "vault" : "vaults")}"
              + (filteredCount > MaxShown ? $" · showing {MaxShown}" : "");
        ResultsEmpty.Text = $"Nothing called “{_query.Trim()}” in any vault.";
        ResultsEmpty.Visibility = _hits.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void BuildKeyboard()
    {
        foreach (string[] labels in Layout)
        {
            var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = KeyGap };
            var row = new List<(Button, string)>();
            int span = KeyColumns / labels.Length; // 1 for letters, 2 for the bottom row
            foreach (string label in labels)
            {
                Button key = Key(label, span);
                panel.Children.Add(key);
                row.Add((key, label));
            }
            Keyboard.Children.Add(panel);
            _keys.Add(row);
        }
    }

    private static Button Key(string label, int span)
    {
        bool wide = span > 1;
        var grid = new Grid { Width = KeySize * span + KeyGap * (span - 1), Height = 76 };
        grid.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(4),
            Background = Marquee.Brush("#E0161410"),
            BorderBrush = Marquee.Brush("#40D9B44A"),
            BorderThickness = new Thickness(1),
        });
        grid.Children.Add(new TextBlock
        {
            Text = label,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            FontFamily = Marquee.DisplayFont,
            FontStretch = Windows.UI.Text.FontStretch.Condensed,
            FontWeight = FontWeights.Bold,
            FontSize = wide ? 20 : 32,
            CharacterSpacing = wide ? 160 : 0,
            Foreground = new SolidColorBrush(wide ? Marquee.Gold : Marquee.Text),
        });
        grid.Children.Add(Marquee.Ring(4));
        return new Button { Style = Marquee.TileStyle, Content = grid, Tag = $"key:{label}" };
    }

    private void BuildChips()
    {
        Chips.Children.Clear();
        _chipItems = [];
        if (_hits.Count == 0)
            return;
        AddChip(null, "ALL VAULTS", _hits.Count, online: true);
        foreach (MasterVault vault in Master.Vaults)
        {
            int count = _hits.Count(h => h.Vault.Id == vault.Id);
            if (count > 0)
                AddChip(vault, vault.Name.ToUpperInvariant(), count, vault.Online);
        }
    }

    private void AddChip(MasterVault? vault, string name, int count, bool online)
    {
        bool selected = _vaultFilter == vault?.Id;
        var text = new TextBlock
        {
            Text = $"{name}  {count}" + (online ? "" : "  · OFFLINE"),
            FontSize = 17,
            FontWeight = FontWeights.SemiBold,
            CharacterSpacing = 120,
            Foreground = selected ? Marquee.Brush("#FF050505") : new SolidColorBrush(online ? Marquee.Text : Marquee.Dim),
        };
        var border = new Border
        {
            Padding = new Thickness(20, 10, 20, 10),
            CornerRadius = new CornerRadius(22),
            Background = selected ? new SolidColorBrush(Marquee.Gold) : Marquee.Brush("#C70A0A0A"),
            BorderBrush = new SolidColorBrush(vault is null ? Marquee.Gold : Marquee.AccentOf(vault)),
            BorderThickness = new Thickness(1.5),
            Child = text,
        };
        var grid = new Grid();
        grid.Children.Add(border);
        grid.Children.Add(Marquee.Ring(22));
        var chip = new Button { Style = Marquee.TileStyle, Content = grid, Tag = $"chip:{(vault?.Name ?? "All")}" };
        Chips.Children.Add(chip);
        string? id = vault?.Id;
        _chipItems.Add((chip, () =>
        {
            _vaultFilter = id;
            Run(resetScroll: true);
        }));
    }

    private void BuildResults()
    {
        Results.Children.Clear();
        StackPanel? row = null;
        for (int i = 0; i < _shown.Count; i++)
        {
            if (i % _columns == 0)
            {
                row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = TileGap };
                Results.Children.Add(row);
            }
            row!.Children.Add(ResultTile(_shown[i]));
        }
    }

    private static Button ResultTile(SearchHit hit)
    {
        Color accent = Marquee.AccentOf(hit.Vault);
        var posterGrid = new Grid();
        if (hit.Title.Poster is { } relative && Master.Paths.ArtPath(relative) is var full && File.Exists(full))
        {
            posterGrid.Children.Add(new Image { Source = new BitmapImage(new Uri(full)) { DecodePixelWidth = 320 }, Stretch = Stretch.UniformToFill });
        }
        else
        {
            posterGrid.Children.Add(new TextBlock
            {
                Text = hit.Title.Title.ToUpperInvariant(),
                Margin = new Thickness(14),
                VerticalAlignment = VerticalAlignment.Bottom,
                FontFamily = Marquee.DisplayFont,
                FontStretch = Windows.UI.Text.FontStretch.Condensed,
                FontWeight = FontWeights.Bold,
                FontSize = 24,
                TextWrapping = TextWrapping.WrapWholeWords,
                Foreground = new SolidColorBrush(Marquee.Text),
            });
        }
        posterGrid.Children.Add(new Rectangle { Height = 4, VerticalAlignment = VerticalAlignment.Bottom, Fill = new SolidColorBrush(accent), Opacity = hit.Vault.Online ? 1 : 0.4 });
        if (!hit.Vault.Online)
        {
            posterGrid.Children.Add(new Rectangle { Fill = Marquee.Brush("#80050505") });
            posterGrid.Children.Add(new Border
            {
                Margin = new Thickness(8),
                Padding = new Thickness(8, 3, 8, 3),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                CornerRadius = new CornerRadius(3),
                Background = Marquee.Brush("#E0050505"),
                BorderBrush = Marquee.Brush("#80D9B44A"),
                BorderThickness = new Thickness(1),
                Child = new TextBlock { Text = "OFFLINE", FontSize = 12, CharacterSpacing = 160, Foreground = new SolidColorBrush(Marquee.Gold) },
            });
        }
        var poster = new Border
        {
            Width = 160,
            Height = 240,
            CornerRadius = new CornerRadius(4),
            Background = new SolidColorBrush(Marquee.Darken(accent, 0.75)),
            Child = posterGrid,
        };

        var info = new StackPanel { Spacing = 3, Width = 160 };
        info.Children.Add(new TextBlock
        {
            Text = hit.Title.Title,
            FontSize = 18,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Marquee.Text),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        string line = (hit.Title.Year is { } year ? $"{year} · " : "") + hit.Vault.Name.ToUpperInvariant();
        info.Children.Add(new TextBlock
        {
            Text = line,
            FontSize = 13,
            CharacterSpacing = 100,
            Foreground = new SolidColorBrush(hit.Vault.Online ? Marquee.Muted : Marquee.Dim),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        var stack = new StackPanel { Spacing = 10 };
        stack.Children.Add(poster);
        stack.Children.Add(info);
        var grid = new Grid();
        grid.Children.Add(stack);
        var ring = Marquee.Ring(4);
        ring.Height = 240;
        ring.VerticalAlignment = VerticalAlignment.Top;
        grid.Children.Add(ring);
        return new Button { Style = Marquee.TileStyle, Content = grid, Tag = $"result:{hit.Vault.Name}:{hit.Title.Title}" };
    }

    private void Open(SearchHit hit)
    {
        MasterVault? vault = Master.Vaults.FirstOrDefault(v => v.Id == hit.Vault.Id);
        if (vault is not { Online: true })
        {
            MainWindow.Instance.ShowToast(MasterWords.Offline(Master, hit.Vault, hit.Title.Title));
            return;
        }
        _ = MainWindow.Instance.EnterVaultAsync(vault, new TitleRef(hit.Title.PackId, hit.Title.EntryId));
    }

    private void OnFocusChanged(int row, int column, FrameworkElement element)
    {
        if (row < KeyRows)
            _lastKey = (row, column);
        if (row < FirstResultRow)
            return;
        _lastResult = (row - FirstResultRow, column);
        int index = (row - FirstResultRow) * _columns + column;
        if (index < _shown.Count && BackdropOf(_shown[index]) is { } path)
            ShowBackdrop(path);
    }

    private static string? BackdropOf(SearchHit hit) =>
        hit.Vault.Snapshot.Backdrop is { } relative ? Master.Paths.ArtPath(relative) : null;

    private void HideBackdrop()
    {
        _backdrop = null;
        Backdrop.Opacity = 0;
    }

    private void ShowBackdrop(string path)
    {
        if (path == _backdrop || !File.Exists(path))
            return;
        _backdrop = path;
        Backdrop.Source = new BitmapImage(new Uri(path)) { DecodePixelWidth = 1920 };
        Backdrop.Opacity = 1;
    }

    // ---- Controller ----

    public bool Handle(NavCommand command)
    {
        switch (command)
        {
            case NavCommand.X:
                Backspace();
                return true;
            case NavCommand.Y:
                Clear();
                return true;
            case NavCommand.Select:
                return _rows.Handle(command);
            case NavCommand.Up or NavCommand.Down or NavCommand.Left or NavCommand.Right:
                Move(command);
                return true;
            case NavCommand.PageLeft or NavCommand.PageRight:
                if (_rows.Row >= FirstResultRow)
                    MoveToResult(_rows.Row - FirstResultRow + (command == NavCommand.PageRight ? 2 : -2), _rows.Column);
                return true;
            default:
                return false;
        }
    }

    private void Move(NavCommand command)
    {
        int row = _rows.Row, column = _rows.Column;
        if (row < KeyRows)
        {
            int count = _keys[row].Count;
            switch (command)
            {
                case NavCommand.Left when column > 0:
                    MoveToKey(row, column - 1, keepX: false);
                    break;
                case NavCommand.Right when column < count - 1:
                    MoveToKey(row, column + 1, keepX: false);
                    break;
                case NavCommand.Right when ResultRows > 0:
                    MoveToResult(_lastResult.Row, _lastResult.Column);
                    break;
                case NavCommand.Up when row > 0:
                    MoveToKey(row - 1, KeyAt(row - 1, _keyX));
                    break;
                case NavCommand.Up when _chipItems.Count > 0:
                    _rows.MoveTo(ChipRow, _rows.ColumnOf(ChipRow));
                    break;
                case NavCommand.Down when row < KeyRows - 1:
                    MoveToKey(row + 1, KeyAt(row + 1, _keyX));
                    break;
            }
        }
        else if (row == ChipRow)
        {
            switch (command)
            {
                case NavCommand.Left when column > 0:
                    _rows.MoveTo(ChipRow, column - 1);
                    break;
                case NavCommand.Left:
                    MoveToKey(_lastKey.Row, _lastKey.Column);
                    break;
                case NavCommand.Right:
                    _rows.MoveTo(ChipRow, column + 1);
                    break;
                case NavCommand.Down when ResultRows > 0:
                    MoveToResult(0, Math.Min(column, _columns - 1));
                    break;
                case NavCommand.Down:
                    MoveToKey(0, 0);
                    break;
            }
        }
        else
        {
            int resultRow = row - FirstResultRow;
            switch (command)
            {
                case NavCommand.Left when column > 0:
                    _rows.MoveTo(row, column - 1);
                    break;
                case NavCommand.Left:
                    MoveToKey(_lastKey.Row, _lastKey.Column);
                    break;
                case NavCommand.Right:
                    _rows.MoveTo(row, column + 1);
                    break;
                case NavCommand.Up when resultRow > 0:
                    MoveToResult(resultRow - 1, column);
                    break;
                case NavCommand.Up when _chipItems.Count > 0:
                    _rows.MoveTo(ChipRow, _rows.ColumnOf(ChipRow));
                    break;
                case NavCommand.Down when resultRow < ResultRows - 1:
                    MoveToResult(resultRow + 1, column);
                    break;
            }
        }
    }

    /// <summary>How many posters fit across (the panel's padding and the focused tile's growth included).</summary>
    private static int ColumnsFor(double width) => Math.Clamp((int)((width - 12 + TileGap) / (TileWidth + TileGap)), 2, 8);

    /// <summary>The key in a keyboard row that covers keyboard column <paramref name="x"/> (0-5).</summary>
    private int KeyAt(int row, int x) => Math.Min(_keys[row].Count - 1, x / (KeyColumns / _keys[row].Count));

    private void MoveToKey(int row, int column, bool keepX = true)
    {
        row = Math.Clamp(row, 0, KeyRows - 1);
        column = Math.Clamp(column, 0, _keys[row].Count - 1);
        if (!keepX)
            _keyX = column * (KeyColumns / _keys[row].Count);
        _rows.MoveTo(row, column);
    }

    private void MoveToResult(int resultRow, int column)
    {
        if (ResultRows == 0)
            return;
        resultRow = Math.Clamp(resultRow, 0, ResultRows - 1);
        int inRow = Math.Min(_columns, _shown.Count - resultRow * _columns);
        _rows.MoveTo(FirstResultRow + resultRow, Math.Min(column, inRow - 1));
    }

    public string Describe()
    {
        string focus = _rows.Current?.Tag is string tag ? $"{tag} (row {_rows.Row}, column {_rows.Column})" : "nothing focused";
        return $"query \"{_query}\" · {_hits.Count} hits · {focus}";
    }
}
