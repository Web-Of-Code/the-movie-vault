using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using Vault.App.Controls;
using Vault.App.Services;
using Vault.Library;
using Vault.Packs;

namespace Vault.App.Pages;

/// <summary>
/// Plex-style home: a hero banner for the focused title under the vault's name, and either the grid (Phase 114: every
/// title once, in the chosen ordering, rows that scroll down; up and down keep the column) or shelves (Continue
/// Watching, the chosen ordering, Series, one shelf per collection, sideways). The vault opens in the grid. Everything
/// else is in the vault menu on Menu (<see cref="VaultMenuModel"/>): Order, Show, View, Timeline, Phone &amp; TV. Show
/// narrows the titles to one collection (Continue Watching never). Row 0, once the top bar, is empty and skipped.
/// The page colours follow the focused title's era.
/// </summary>
public sealed partial class HomePage : Page, INavPage
{
    private const double ShelfEdge = 96;
    private const double TileSpacing = 30;
    private const int TopBarRow = 0;

    /// <summary>How far the shelf area moves down while the first shelf is at the top, to make room for the full hero.</summary>
    private const double CompactShift = 180;

    /// <summary>One notch of a mouse wheel.</summary>
    private const int WheelNotch = 120;

    private readonly FocusRows _rows = new();
    private readonly List<(Shelf Shelf, FrameworkElement Container, ScrollViewer Scroller)> _shelves = [];
    private int _builtVersion = -1;
    private bool _heroOnA;
    private string? _heroBackdrop = "";
    private bool _warned;
    private bool _compact;
    private int _wheel;
    private NavCommand _wheelStep;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _heroTimer;
    private ShelfItem? _heroPending;
    private readonly Dictionary<string, BitmapImage> _logos = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Is the grid view showing, and how many posters fit in each of its rows.</summary>
    private bool _grid;
    private int _gridColumns;

    /// <summary>How long focus rests on a title before its backdrop is swapped in (text changes at once).</summary>
    private static readonly TimeSpan HeroSettle = TimeSpan.FromMilliseconds(150);

    /// <summary>Where focus was, by identity, so it survives shelves being rebuilt.</summary>
    private (string? ShelfId, string? EntryId, int Row, int Column) _saved = (null, null, 1, 0);

    /// <summary>The shelves as shown (filtered), by shelf id.</summary>
    private readonly Dictionary<string, Shelf> _shown = [];

    public HomePage()
    {
        InitializeComponent();
        string logo = Path.Combine(AppContext.BaseDirectory, "Assets", "Logo.png");
        BrandLogo.Source = new BitmapImage(new Uri(logo)) { DecodePixelWidth = 108 };
        HeroWatermark.Source = new BitmapImage(new Uri(logo)) { DecodePixelWidth = 560 };
        _rows.ScrollIntoView = ScrollTo;
        ShelvesScroll.ViewChanged += (_, _) => LoadVisibleShelves(ShelvesScroll.VerticalOffset);
        // The hero shrinks as soon as a scroll away from the first shelf starts, and grows back when it returns.
        // In the grid the hero stays compact, so more rows of posters show.
        ShelvesScroll.ViewChanging += (_, e) => SetCompact(_grid || e.FinalView.VerticalOffset > 1);
        // The wheel moves focus a shelf at a time (or along a shelf with Shift or a tilt wheel) instead of scrolling freely.
        ShelvesPanel.PointerWheelChanged += OnWheel;
        ShelvesScroll.SizeChanged += (_, _) =>
        {
            // The grid's rows are as wide as the window: lay them out again when a different number of posters fits.
            if (_grid && GridColumns() != _gridColumns)
                Rebuild();
            LoadVisibleShelves(ShelvesScroll.VerticalOffset);
        };
        // ScrollTo places shelves and tiles itself; XAML's own scroll to a newly focused element would fight it.
        ShelvesPanel.BringIntoViewRequested += (_, e) => e.Handled = true;
        _rows.FocusChanged += (row, column, _) =>
        {
            if (row > TopBarRow)
            {
                ShowHero(_shelves[row - 1].Shelf.Items[column]);
                PreloadNeighbours(row - 1, column);
            }
        };
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (_builtVersion != App.Session.Version)
        {
            Build();
            _builtVersion = App.Session.Version;
            _heroBackdrop = "";
        }
        if (App.Session.Refreshing is { IsCompleted: false } refreshing)
            _ = RefreshWhenDoneAsync(refreshing); // e.g. back from Customize before its new catalog was built
        // XAML focuses the first tile on its own when the page returns, so restore the saved spot afterwards.
        var (row, column) = Locate(_saved);
        if (IsLoaded)
        {
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => _rows.MoveTo(row, column));
        }
        else
        {
            // First show: XAML gives focus to the first focusable element (the top bar) once the page loads.
            void OnLoaded(object sender, RoutedEventArgs args)
            {
                Loaded -= OnLoaded;
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => _rows.MoveTo(row, column));
            }
            Loaded += OnLoaded;
        }

        if (!_warned && App.Session.PackWarnings.Count > 0)
        {
            _warned = true;
            MainWindow.Instance.ShowToast(App.Session.PackWarnings[0]);
        }
    }

    private async Task RefreshWhenDoneAsync(Task refreshing)
    {
        try
        {
            await refreshing;
        }
        catch (Exception ex)
        {
            CrashLog.Write(ex);
        }
        if (ReferenceEquals(Frame?.Content, this))
            RefreshIfChanged();
    }

    /// <summary>Redraws in place when the catalog changed while this page is showing (new files arrived).</summary>
    public void RefreshIfChanged()
    {
        if (_builtVersion == App.Session.Version)
            return;
        Rebuild();
    }

    /// <summary>Builds the shelves again, keeping focus on the same title.</summary>
    private void Rebuild()
    {
        var saved = Snapshot();
        Build();
        _builtVersion = App.Session.Version;
        _heroBackdrop = "";
        var (row, column) = Locate(saved);
        // After layout, so the shelf scroll positions can be measured.
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => _rows.MoveTo(row, column));
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        _saved = Snapshot();
    }

    public bool Handle(NavCommand command)
    {
        if (command == NavCommand.Menu)
        {
            if (App.Session.Catalog is not null)
                MainWindow.Instance.ShowVaultMenu(this);
            return true;
        }
        if (command is NavCommand.Up or NavCommand.Down or NavCommand.Left or NavCommand.Right && ScrolledAway())
        {
            // The first move after scrolling by hand (scrollbar, touch) lands on the shelf now at the top, not back
            // where focus was.
            int shelf = ShelfAtTop()!.Value;
            if (shelf != _rows.Row - 1)
            {
                _rows.MoveTo(shelf + 1, _rows.ColumnOf(shelf + 1));
                return true;
            }
        }
        return _rows.Handle(command);
    }

    public string Describe()
    {
        if (_rows.Current is not { } current)
            return "home (empty)";
        string where = _rows.Row == TopBarRow ? "top bar" : $"shelf {_rows.Row} \"{_shelves[_rows.Row - 1].Shelf.Title}\"";
        string scroll = _rows.Row == TopBarRow ? "" :
            $" | scroll {ShelvesScroll.VerticalOffset:0} shelf top {_shelves[_rows.Row - 1].Container.TransformToVisual(ShelvesPanel).TransformPoint(default).Y:0}";
        return $"home {where} item {_rows.Column}: {AutomationProperties.GetName(current)} | era {EraPalette.Current}{scroll}";
    }

    private void Build()
    {
        ShelvesPanel.Children.Clear();
        _shelves.Clear();
        EmptyText.Visibility = Visibility.Collapsed;
        Catalog? catalog = App.Session.Catalog;
        PackName.Text = VaultName(catalog);

        // Row 0 was the top bar; it stays as an empty row (skipped by the navigator) so shelf rows keep their numbers.
        var rows = new List<IReadOnlyList<(FrameworkElement, Action)>> { new List<(FrameworkElement, Action)>() };
        if (catalog is null || catalog.Shelves.Count == 0)
        {
            EmptyText.Text = "Nothing on the shelves yet. Add films to a pack's Films folder and series to its Series folder.";
            EmptyText.Visibility = Visibility.Visible;
            _rows.SetRows(rows);
            return;
        }

        string? ordering = SelectedOrdering();
        var orderingIds = OrderingShelfIds(catalog);
        (string PackId, string CollectionId)? filter = SelectedCollection(catalog);
        _shown.Clear();
        _grid = SelectedView(catalog) == HomeGrid.Grid;
        _gridColumns = GridColumns();
        var gridRows = new List<int>();
        if (_grid)
        {
            // One flat grid of every title, no titles above the rows: the vault's name is the only heading.
            var items = HomeGrid.FlatGrid(catalog, ordering);
            if (filter is { } gf)
                items = items.Where(i => i.Card.PackId != gf.PackId || i.Card.Entry.Collections.Contains(gf.CollectionId)).ToList();
            var gridShelf = new Shelf("grid", filter is { } gn ? CollectionName(catalog, gn) : "All", items);
            _shown[gridShelf.Id] = gridShelf;
            var chunks = HomeGrid.Rows(items, _gridColumns);
            for (int i = 0; i < chunks.Count; i++)
            {
                gridRows.Add(rows.Count);
                AddShelf(gridShelf with { Id = $"grid#{i}", Title = $"{gridShelf.Title} · row {i + 1}", Items = chunks[i] }, null, rows, arrows: false);
            }
        }
        var sources = _grid ? [] : catalog.Shelves.Where(s => !orderingIds.Contains(s.Id) || s.Id == ordering);
        foreach (Shelf source in sources)
        {
            Shelf shelf = source;
            if (filter is { } f)
            {
                if (source.Id.Contains(":collection:", StringComparison.Ordinal))
                    continue; // The filter already shows one collection; its shelf would repeat it.
                if (source.Id != "continue")
                    shelf = source with { Items = source.Items.Where(i => i.Card.PackId != f.PackId || i.Card.Entry.Collections.Contains(f.CollectionId)).ToList() };
                if (shelf.Items.Count == 0)
                    continue;
            }
            _shown[shelf.Id] = shelf;
            string title = filter is { } fl && shelf.Id != "continue" ? $"{shelf.Title} · {CollectionName(catalog, fl)}" : shelf.Title;
            AddShelf(shelf, title, rows, arrows: true);
        }
        _rows.SetRows(rows);
        _rows.LinkColumns(gridRows);
        if (_grid)
            SetCompact(true);
        else
            SetCompact(ShelvesScroll.VerticalOffset > 1);
        ArtCache.ClearMemory();
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => LoadVisibleShelves(ShelvesScroll.VerticalOffset));
    }

    /// <summary>
    /// Adds one row of posters: a shelf that scrolls sideways, or one row of the grid. A grid row after the first has
    /// no title.
    /// </summary>
    private void AddShelf(Shelf shelf, string? title, List<IReadOnlyList<(FrameworkElement, Action)>> rows, bool arrows)
    {
        var strip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = TileSpacing, Padding = new Thickness(ShelfEdge, title is null ? 8 : 22, ShelfEdge, 26) };
        strip.BringIntoViewRequested += (_, e) => e.Handled = true;
        strip.PointerWheelChanged += OnWheel; // Before the shelf's own ScrollViewer can take Shift+wheel.
        var row = new List<(FrameworkElement, Action)>();
        foreach (ShelfItem item in shelf.Items)
        {
            Button tile = Tiles.Poster(item, lazy: true);
            strip.Children.Add(tile);
            row.Add((tile, () => Open(item)));
        }

        var scroller = new ScrollViewer
        {
            Content = strip,
            HorizontalScrollMode = ScrollMode.Enabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, // Shows only while the mouse moves.
            VerticalScrollMode = ScrollMode.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            IsTabStop = false,
            BringIntoViewOnFocusChange = false, // ScrollTo places the tile; XAML's own scroll on focus would fight it.
        };
        var content = new StackPanel();
        if (title is not null)
        {
            content.Children.Add(new TextBlock
            {
                Text = title,
                Style = (Style)Application.Current.Resources["ShelfTitleStyle"],
                Margin = new Thickness(ShelfEdge, 12, 0, 0),
            });
        }
        content.Children.Add(scroller);
        var container = new Grid();
        container.Children.Add(content);
        if (arrows)
            AddArrows(container, _shelves.Count);
        ShelvesPanel.Children.Add(container);

        _shelves.Add((shelf, container, scroller));
        rows.Add(row);
    }

    /// <summary>How many posters fit in a grid row at the shelf area's current width (a 1920-wide stage before layout).</summary>
    private int GridColumns() =>
        HomeGrid.Columns(ShelvesScroll.ActualWidth > 0 ? ShelvesScroll.ActualWidth : 1920, ShelfEdge, Tiles.PosterWidth, TileSpacing);

    /// <summary>The home view: the one picked this visit, else the vault's "Opens in", else the pack's homeView, else the grid.</summary>
    private static string SelectedView(Catalog catalog) =>
        HomeGrid.ViewFor(App.Session.ViewThisVisit ?? App.Session.Config.Layout.OpensIn, catalog.Packs.Select(p => p.Manifest!.HomeView));

    /// <summary>The vault's own name (vault-id.json), else its packs' names.</summary>
    private static string VaultName(Catalog? catalog) =>
        App.Session.Name is { Length: > 0 } name
            ? name
            : string.Join("  ·  ", catalog?.Packs.Select(p => p.Manifest!.Name) ?? []);

    /// <summary>The vault menu for this page, as things stand (Menu).</summary>
    public VaultMenuModel CreateMenu()
    {
        Catalog catalog = App.Session.Catalog!;
        bool several = catalog.Packs.Count > 1;
        var orders = catalog.Packs.SelectMany(p => p.Manifest!.Orderings
                .Where(o => catalog.Shelves.Any(s => s.Id == $"{p.Manifest.Id}:{o.Id}"))
                .Select(o => new MenuChoice($"{p.Manifest.Id}:{o.Id}", several ? $"{p.Manifest.Name} · {o.Name}" : o.Name)))
            .ToList();
        var shows = new List<MenuChoice> { new(null, "Everything") };
        shows.AddRange(catalog.LayoutShelves.Where(s => !s.Hidden && s.CollectionId is not null)
            .Select(s => new MenuChoice($"{s.PackId}:{s.CollectionId}", s.Name)));
        var timelines = catalog.Packs.Where(p => App.Session.Timelines.ContainsKey(p.Manifest!.Id))
            .Select(p => new MenuChoice(p.Manifest!.Id, several ? $"{p.Manifest.Name} timeline" : "Timeline"))
            .ToList();
        string? show = SelectedCollection(catalog) is { } c ? $"{c.PackId}:{c.CollectionId}" : null;
        // A vault whose settings can't be written (a write-protected card) shows Customize greyed, with the reason.
        // A client's wing: the layout belongs to the vault, on the server, so it is changed there.
        string? readOnly = App.Session.IsRemote
            ? $"change it on {App.Master?.Settings.Server?.Name ?? "the server"}"
            : Vault.Core.VaultLayout.CanSave(App.Session.Paths.ConfigPath) is { } why ? $"can't change: {why}" : null;
        return new VaultMenuModel(orders, SelectedOrdering(), shows, show, SelectedView(catalog) == HomeGrid.Grid, timelines,
            customize: true, customizeNote: readOnly);
    }

    /// <summary>Does what the vault menu asked; a value change redraws the page behind the menu.</summary>
    public void ApplyMenu(VaultMenuAction action, VaultMenuModel menu)
    {
        switch (action)
        {
            case VaultMenuAction.Order:
                App.Session.Config.HomeOrdering = menu.Order;
                App.Session.SaveConfig();
                break;
            case VaultMenuAction.Show:
                App.Session.Config.HomeCollection = menu.Show;
                App.Session.SaveConfig();
                break;
            case VaultMenuAction.View:
                App.Session.ViewThisVisit = menu.Grid ? HomeGrid.Grid : HomeGrid.Shelves;
                break;
            case VaultMenuAction.Timeline when menu.Current.PackId is { } packId:
                MainWindow.Instance.Navigate(typeof(TimelinePage), packId);
                return;
            case VaultMenuAction.Customize:
                MainWindow.Instance.Navigate(typeof(CustomizePage), null);
                return;
            default:
                return;
        }
        Build();
        ShelvesScroll.ChangeView(null, 0, null, disableAnimation: true);
        _rows.MoveTo(1, 0);
    }

    /// <summary>
    /// Compact hero (any shelf but the first at the top): the logo shrinks, the overview fades, and the shelf area moves
    /// up by <see cref="CompactShift"/>, so about one and a half shelves show. All animated on the compositor.
    /// </summary>
    private void SetCompact(bool compact)
    {
        if (compact == _compact)
            return;
        _compact = compact;
        HeroLogoBox.CenterPoint = default;
        HeroLogoBox.Scale = compact ? new System.Numerics.Vector3(0.6f, 0.6f, 1) : System.Numerics.Vector3.One;
        HeroDetails.Translation = compact ? new System.Numerics.Vector3(0, -60, 0) : default;
        HeroOverview.Opacity = compact ? 0 : 1;
        ShelvesArea.Translation = compact ? default : new System.Numerics.Vector3(0, (float)CompactShift, 0);
    }

    private double ShelfTop(int shelf) => _shelves[shelf].Container.TransformToVisual(ShelvesPanel).TransformPoint(default).Y;

    /// <summary>The shelf whose top is nearest the top of the view.</summary>
    private int? ShelfAtTop() =>
        _shelves.Count == 0 ? null
            : Enumerable.Range(0, _shelves.Count).MinBy(i => Math.Abs(ShelfTop(i) - ShelvesScroll.VerticalOffset));

    /// <summary>Was the view scrolled by hand away from the focused shelf (scrollbar drag, touch)?</summary>
    private bool ScrolledAway()
    {
        if (_rows.Row == TopBarRow || _shelves.Count == 0 || !SmoothScroll.IsUserPositioned(ShelvesScroll))
            return false;
        double expected = Math.Min(ShelfTop(_rows.Row - 1), ShelvesScroll.ScrollableHeight);
        return Math.Abs(ShelvesScroll.VerticalOffset - expected) > 40;
    }

    /// <summary>‹ and › buttons over the posters of a shelf, shown while the mouse is over it; each pages focus by five.</summary>
    private void AddArrows(Grid container, int shelf)
    {
        Button left = Tiles.Arrow(right: false), right = Tiles.Arrow(right: true);
        // Centred on the posters (below the shelf title), just inside the shelf's edges.
        left.HorizontalAlignment = HorizontalAlignment.Left;
        right.HorizontalAlignment = HorizontalAlignment.Right;
        left.VerticalAlignment = right.VerticalAlignment = VerticalAlignment.Top;
        left.Margin = new Thickness(16, 52 + 22 + Tiles.PosterHeight / 2 - 32, 0, 0);
        right.Margin = new Thickness(0, 52 + 22 + Tiles.PosterHeight / 2 - 32, 16, 0);
        left.Click += (_, _) => PageShelf(shelf, -1);
        right.Click += (_, _) => PageShelf(shelf, +1);
        container.Children.Add(left);
        container.Children.Add(right);

        void Show(bool visible)
        {
            foreach (Button arrow in new[] { left, right })
            {
                arrow.Opacity = visible ? 1 : 0;
                arrow.IsHitTestVisible = visible;
            }
        }
        container.PointerEntered += (_, e) => Show(e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse);
        container.PointerExited += (_, _) => Show(false);
    }

    /// <summary>Test pipe: what the mouse does, without a mouse.</summary>
    public string MouseTest(string[] args)
    {
        switch (args)
        {
            case ["hover", var r, var c] when int.TryParse(r, out int row) && int.TryParse(c, out int column):
                if (_rows.ElementAt(row, column) is not { } element)
                    return "error no such tile";
                _rows.Hover(element);
                return "ok";
            case ["wheel", var a, var d, ..] when int.TryParse(a, out int amount) && Enum.TryParse(d, true, out NavCommand step):
                Wheel(amount, step, args.Length > 3 && int.TryParse(args[3], out int shelf) ? shelf : -1);
                return "ok";
            case ["arrow", var sh, var dir] when int.TryParse(sh, out int arrowShelf) && int.TryParse(dir, out int direction):
                PageShelf(arrowShelf, direction);
                return "ok";
            case ["scroll", var y] when double.TryParse(y, out double offset):
                // Like dragging the scrollbar: no target, so the view stays where it is left.
                SmoothScroll.Release(ShelvesScroll);
                ShelvesScroll.ChangeView(null, offset, null, disableAnimation: true);
                return "ok";
            default:
                return "error usage: mouse hover <row> <col> | wheel <amount> <Up|Down|Left|Right> [shelf] | arrow <shelf> <-1|1> | scroll <y>";
        }
    }

    /// <summary>Moves focus five titles along a shelf (an arrow button), making it the focused shelf.</summary>
    public void PageShelf(int shelf, int direction)
    {
        if (shelf < 0 || shelf >= _shelves.Count)
            return;
        int row = shelf + 1;
        int column = Math.Clamp(_rows.ColumnOf(row) + direction * ShelfNavigator.PageSize, 0, _shelves[shelf].Shelf.Items.Count - 1);
        _rows.MoveTo(row, column);
    }

    /// <summary>Mouse wheel: a notch moves focus one shelf up or down; Shift or a tilt wheel moves along the shelf under the mouse.</summary>
    private void OnWheel(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        e.Handled = true;
        var point = e.GetCurrentPoint(ShelvesPanel);
        int delta = point.Properties.MouseWheelDelta;
        // Wheel down is negative. A tilt wheel reports right as positive; Shift+wheel down means right.
        NavCommand step = point.Properties.IsHorizontalMouseWheel ? (delta > 0 ? NavCommand.Right : NavCommand.Left)
            : e.KeyModifiers.HasFlag(Windows.System.VirtualKeyModifiers.Shift) ? (delta < 0 ? NavCommand.Right : NavCommand.Left)
            : delta < 0 ? NavCommand.Down : NavCommand.Up;
        int shelf = _shelves.FindIndex(s => s.Container.TransformToVisual(ShelvesPanel).TransformPoint(default).Y + s.Container.ActualHeight > point.Position.Y);
        Wheel(Math.Abs(delta), step, shelf);
    }

    /// <summary>
    /// Applies wheel movement in one direction (also used by the test pipe). Small touchpad deltas add up to whole
    /// notches. Sideways steps act on the shelf under the mouse.
    /// </summary>
    public void Wheel(int amount, NavCommand step, int shelfUnderMouse)
    {
        if (step != _wheelStep)
            _wheel = 0; // Changed direction: start counting again.
        _wheelStep = step;
        _wheel += amount;
        while (_wheel >= WheelNotch)
        {
            _wheel -= WheelNotch;
            if (step is NavCommand.Left or NavCommand.Right && shelfUnderMouse >= 0 && shelfUnderMouse + 1 != _rows.Row)
                _rows.MoveTo(shelfUnderMouse + 1, _rows.ColumnOf(shelfUnderMouse + 1));
            _rows.Handle(step);
        }
    }

    /// <summary>Loads the posters of shelves on screen or within one screen of it; the rest wait until they come near.</summary>
    private void LoadVisibleShelves(double offset)
    {
        double view = ShelvesScroll.ViewportHeight > 0 ? ShelvesScroll.ViewportHeight : 520;
        foreach (var (_, container, scroller) in _shelves)
        {
            if (scroller.Content is not StackPanel strip || strip.Tag is "loaded" || container.ActualHeight <= 0)
                continue;
            double top = container.TransformToVisual(ShelvesPanel).TransformPoint(default).Y;
            if (top + container.ActualHeight < offset - view || top > offset + view * 2)
                continue;
            foreach (UIElement child in strip.Children)
                if (child is Button tile)
                    Tiles.LoadArt(tile);
            strip.Tag = "loaded";
        }
    }

    /// <summary>Starts decoding the backdrops either side of the focused title, so the next move shows its hero at once.</summary>
    private void PreloadNeighbours(int shelf, int column)
    {
        var items = _shelves[shelf].Shelf.Items;
        foreach (int c in new[] { column + 1, column - 1, column + 2 })
            if (c >= 0 && c < items.Count && items[c].Card.BackdropPath is { } path)
                _ = ArtCache.BackdropAsync(path);
    }

    /// <summary>The saved collection filter, if that pack and collection still exist.</summary>
    private static (string PackId, string CollectionId)? SelectedCollection(Catalog catalog)
    {
        if (App.Session.Config.HomeCollection is not { } saved || saved.Split(':', 2) is not [var packId, var collectionId])
            return null;
        return catalog.LayoutShelves.Any(s => s.PackId == packId && s.CollectionId == collectionId && !s.Hidden)
            ? (packId, collectionId)
            : null;
    }

    private static string CollectionName(Catalog catalog, (string PackId, string CollectionId) c) =>
        catalog.LayoutShelves.FirstOrDefault(s => s.PackId == c.PackId && s.CollectionId == c.CollectionId)?.Name
            ?? catalog.Packs.First(p => p.Manifest!.Id == c.PackId).Manifest!.Collections.First(x => x.Id == c.CollectionId).Name;

    /// <summary>The ordering shelf the films follow: the saved choice if it still exists, else the first one.</summary>
    private static string? SelectedOrdering()
    {
        if (App.Session.Catalog is not { } catalog)
            return null;
        var ids = OrderingShelfIds(catalog);
        return App.Session.Config.HomeOrdering is { } saved && ids.Contains(saved) ? saved : ids.FirstOrDefault();
    }

    private static List<string> OrderingShelfIds(Catalog catalog) =>
        catalog.Packs.SelectMany(p => p.Manifest!.Orderings.Select(o => $"{p.Manifest.Id}:{o.Id}"))
            .Where(id => catalog.Shelves.Any(s => s.Id == id)).ToList();

    private (string?, string?, int, int) Snapshot() =>
        _rows.Row > TopBarRow && _shelves.ElementAtOrDefault(_rows.Row - 1).Shelf is { } shelf
            ? (shelf.Id, shelf.Items.ElementAtOrDefault(_rows.Column)?.Card.EntryId, _rows.Row, _rows.Column)
            : (null, null, _rows.Row, _rows.Column);

    /// <summary>The row and column of a saved spot in the current shelves (the same title if it is still there).</summary>
    private (int Row, int Column) Locate((string? ShelfId, string? EntryId, int Row, int Column) saved)
    {
        if (_shelves.Count == 0)
            return (TopBarRow, 0);
        if (saved.ShelfId is null)
            return saved.Row == TopBarRow ? (TopBarRow, saved.Column) : (1, 0);
        int shelf = _shelves.FindIndex(s => s.Shelf.Id == saved.ShelfId);
        if ((shelf < 0 || !_shelves[shelf].Shelf.Items.Any(i => i.Card.EntryId == saved.EntryId)) && saved.EntryId is not null)
        {
            // Grid rows are cut by the window's width, and switching views renames the shelves: find the same title
            // on the grid or on the ordering shelf it came from.
            string baseId = saved.ShelfId.Split('#')[0];
            int found = _shelves.FindIndex(s => s.Shelf.Id.Split('#')[0] == baseId && s.Shelf.Items.Any(i => i.Card.EntryId == saved.EntryId));
            if (found >= 0)
                shelf = found;
        }
        if (shelf < 0)
            return (1, 0);
        var items = _shelves[shelf].Shelf.Items.ToList();
        // A series can sit on a story-order shelf more than once (one tile per season): keep the same tile if it is still there.
        int column = saved.Column < items.Count && items[saved.Column].Card.EntryId == saved.EntryId
            ? saved.Column
            : items.FindIndex(i => i.Card.EntryId == saved.EntryId);
        return (shelf + 1, column >= 0 ? column : Math.Min(saved.Column, items.Count - 1));
    }

    private static void Open(ShelfItem item) =>
        MainWindow.Instance.Navigate(typeof(TitlePage), new TitleRef(item.Card.PackId, item.Card.EntryId, item.Season ?? item.Episode?.Season));

    /// <summary>
    /// Vertical: the focused shelf's title sits at the top of the shelf area. Horizontal: scroll only as much as
    /// needed to keep the focused tile and a little of its neighbours in view (see <see cref="SmoothScroll"/>).
    /// </summary>
    private void ScrollTo(FrameworkElement tile)
    {
        if (_rows.Row == TopBarRow)
            return;
        var (_, container, scroller) = _shelves[_rows.Row - 1];
        double shelfTop = container.TransformToVisual(ShelvesPanel).TransformPoint(default).Y;
        LoadVisibleShelves(shelfTop);
        SmoothScroll.To(ShelvesScroll, null, shelfTop);
        SmoothScroll.KeepInView(scroller, tile, ShelfEdge, Tiles.PosterWidth * 0.6, _rows.Column == 0);
    }

    private void ShowHero(ShelfItem item)
    {
        TitleCard card = item.Card;
        EraPalette.Apply(card);
        HeroMeta.Text = card.MetaLine;
        HeroGenres.Text = item.Episode is { } ep
            ? $"{ep.Code}  ·  {ep.Title}"
            : item.Season is { } season
                ? $"Season {season}"
                : string.Join("  ·  ", card.Genres);
        HeroOverview.Text = item.Episode?.Overview ?? card.Overview ?? card.Tagline ?? (card.InVault ? "" : "Not in the vault yet.");

        if (card.LogoPath is { } logo)
        {
            if (!_logos.TryGetValue(logo, out var logoBitmap))
                _logos[logo] = logoBitmap = Tiles.Bitmap(logo, 560);
            HeroLogo.Source = logoBitmap;
            HeroLogo.Visibility = Visibility.Visible;
            HeroTitle.Visibility = Visibility.Collapsed;
        }
        else
        {
            HeroLogo.Visibility = Visibility.Collapsed;
            HeroTitle.Text = card.Title;
            HeroTitle.Visibility = Visibility.Visible;
        }

        HeroFallback.Background = Tiles.FallbackFor(card);
        if (card.BackdropPath == _heroBackdrop && card.BackdropPath is not null)
            return;
        // The backdrop waits until focus rests, so holding a direction does not decode a picture per step.
        _heroPending = item;
        if (_heroTimer is null)
        {
            _heroTimer = DispatcherQueue.CreateTimer();
            _heroTimer.IsRepeating = false;
            _heroTimer.Interval = HeroSettle;
            _heroTimer.Tick += (_, _) => _ = ShowBackdropAsync();
        }
        _heroTimer.Stop();
        _heroTimer.Start();
    }

    private async Task ShowBackdropAsync()
    {
        if (_heroPending?.Card is not { } card)
            return;
        string? backdrop = card.BackdropPath;
        if (backdrop == _heroBackdrop && backdrop is not null)
            return;
        _heroBackdrop = backdrop;
        if (backdrop is null)
        {
            HeroA.Opacity = HeroB.Opacity = 0;
            HeroWatermark.Opacity = 0.16;
            return;
        }
        Microsoft.UI.Xaml.Media.Imaging.BitmapImage? bitmap = await ArtCache.BackdropAsync(backdrop);
        if (_heroBackdrop != backdrop || bitmap is null)
            return; // Focus moved on while it decoded.
        Image next = _heroOnA ? HeroB : HeroA, previous = _heroOnA ? HeroA : HeroB;
        next.Source = bitmap;
        next.Opacity = 1;
        previous.Opacity = 0;
        _heroOnA = !_heroOnA;
        HeroWatermark.Opacity = 0;
    }
}

/// <summary>Which title a title page shows, and optionally which season tab to open on.</summary>
public sealed record TitleRef(string PackId, string EntryId, int? Season = null);
