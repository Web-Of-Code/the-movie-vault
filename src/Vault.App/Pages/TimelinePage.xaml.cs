using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Shapes;
using Vault.App.Controls;
using Vault.App.Services;
using Vault.Library;
using Vault.Packs;
using Windows.Foundation;
using Windows.UI;

namespace Vault.App.Pages;

/// <summary>
/// The branching timeline map, drawn from the pack's timeline.json. Lanes are branches, columns are story years.
/// Forks curve off their parent lane at the year they split; merging lanes run on and curve into the lane they join. ←/→ move along a lane; ↑/↓ jump to the nearest title
/// on the next lane; A opens the title. Colours follow the focused title's era.
/// </summary>
public sealed partial class TimelinePage : Page, INavPage
{
    private const double Gutter = 330, ColumnWidth = 210, AxisHeight = 56, LaneHeight = 250, NodeWidth = 112, PosterW = 96, PosterH = 144;

    private readonly FocusRows _rows = new();
    private TimelineMap? _map;
    private readonly List<int> _laneRows = []; // FocusRows row → lane index (lanes without titles have no row)
    private (string PackId, int Row, int Column)? _saved;

    /// <summary>Mouse drag to pan the map: where it started, and whether it moved far enough to not be a click.</summary>
    private (Point Start, double X, double Y)? _drag;
    private bool _dragged;
    private const double DragThreshold = 8;

    public TimelinePage()
    {
        InitializeComponent();
        // The focused title sits in the middle of the map view.
        _rows.ScrollIntoView = element => SmoothScroll.CenterOn(MapScroll, element);
        // Mouse: the wheel scrolls up and down (Shift+wheel sideways) and a left-button drag pans; both are free scrolling.
        SmoothScroll.ReleaseOnWheel(MapScroll);
        MapScroll.AddHandler(PointerPressedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler(OnDragStart), handledEventsToo: true);
        MapScroll.AddHandler(PointerMovedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler(OnDragMove), handledEventsToo: true);
        MapScroll.AddHandler(PointerReleasedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler(OnDragEnd), handledEventsToo: true);
        MapScroll.AddHandler(PointerCaptureLostEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler(OnDragEnd), handledEventsToo: true);
        _rows.FocusChanged += (row, column, _) => ShowNode(Node(row, column));
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is not string packId
            || App.Session.Catalog is not { } catalog
            || !App.Session.Timelines.TryGetValue(packId, out PackTimeline? timeline))
            return;

        // Rebuilt every visit: cheap, and progress may have changed.
        _map = TimelineLayout.Build(packId, timeline, catalog);
        Draw(_map);

        // Back where we were (the page is cached), else on the earliest title, preferring one in the vault.
        var first = _map.Lanes.SelectMany(l => l.Nodes).OrderBy(n => n.Column).ThenBy(n => n.Card.InVault ? 0 : 1).FirstOrDefault();
        (int row, int column) = _saved is { } s && s.PackId == packId && s.Row < _laneRows.Count
            ? (s.Row, s.Column)
            : first is null ? (0, 0) : (_laneRows.IndexOf(first.Lane), _map.Lanes[first.Lane].Nodes.ToList().IndexOf(first));
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => _rows.MoveTo(row, column));
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        if (_map is not null)
            _saved = (_map.PackId, _rows.Row, _rows.Column);
    }

    public bool Handle(NavCommand command)
    {
        if (_map is null || _rows.Current is null)
            return false;
        if (command is NavCommand.Up or NavCommand.Down)
        {
            // Jump to the title on the next lane that is closest in time, not to a remembered column.
            TimelineNode here = Node(_rows.Row, _rows.Column);
            int step = command == NavCommand.Up ? -1 : 1;
            int target = _rows.Row + step;
            if (target < 0 || target >= _laneRows.Count)
                return true;
            var nodes = _map.Lanes[_laneRows[target]].Nodes;
            int nearest = nodes.Select((n, i) => (Distance: Math.Abs(n.Column - here.Column), Index: i)).MinBy(x => x.Distance).Index;
            _rows.MoveTo(target, nearest);
            return true;
        }
        return _rows.Handle(command);
    }

    public string Describe()
    {
        if (_map is null || _rows.Current is null)
            return "timeline (empty)";
        TimelineNode node = Node(_rows.Row, _rows.Column);
        return $"timeline lane \"{_map.Lanes[node.Lane].Branch.Name}\" {node.StoryYear}: {node.Card.Title} | era {EraPalette.Current}";
    }

    /// <summary>The map canvas (for the test pipe's whole-map screenshot).</summary>
    public FrameworkElement MapElement => Map;

    private TimelineNode Node(int row, int column) => _map!.Lanes[_laneRows[row]].Nodes[column];

    private void ShowNode(TimelineNode node)
    {
        TimelineBranch branch = _map!.Lanes[node.Lane].Branch;
        EraPalette.Apply(node.Card);
        NodeTitle.Text = node.Card.Title;
        NodeWhere.Text = $"{node.Label}  ·  {branch.Name}" + (node.Card.InVault ? "" : "  ·  not in vault");
        BranchDot.Background = new SolidColorBrush(BranchColor(branch));
        NodeNote.Text = node.Note ?? branch.Description ?? "";
    }

    private void Draw(TimelineMap map)
    {
        Map.Children.Clear();
        _laneRows.Clear();
        double width = Gutter + map.ColumnCount * ColumnWidth + 120;
        double height = AxisHeight + map.Lanes.Count * LaneHeight + 40;
        Map.Width = width;
        Map.Height = height;

        double X(int column) => Gutter + column * ColumnWidth + ColumnWidth / 2;
        double Y(int lane) => AxisHeight + lane * LaneHeight + LaneHeight / 2;

        // Year axis and faint grid lines: one label per year, centred over the columns it spans.
        for (int i = 0; i < map.Years.Count; i++)
        {
            double left = X(map.YearStarts[i]) - ColumnWidth / 2, span = map.YearWidths[i] * ColumnWidth;
            Map.Children.Add(Place(new Rectangle { Width = 1, Height = height - AxisHeight, Fill = new SolidColorBrush(Color.FromArgb(0x16, 0xFF, 0xFF, 0xFF)) }, left + span / 2, AxisHeight));
            int y = map.Years[i];
            var year = Tiles.Text(y < 0 ? $"{-y} BC" : y.ToString(), 20, FontWeights.SemiBold, "VaultMutedBrush");
            year.Width = span;
            year.TextAlignment = TextAlignment.Center;
            Map.Children.Add(Place(year, left, 12));
        }

        // Lane lines, forks and names (behind the posters).
        foreach (TimelineLane lane in map.Lanes)
        {
            Color color = BranchColor(lane.Branch);
            var brush = new SolidColorBrush(color);
            double y = Y(lane.Index);
            int startColumn = lane.ForkColumn ?? lane.Nodes.FirstOrDefault()?.Column ?? 0;
            int endColumn = lane.Nodes.Count > 0 ? lane.Nodes[^1].Column : startColumn;
            // A forked lane starts at its first title, or half a column after the fork when the first title is later.
            int firstColumn = lane.Nodes.FirstOrDefault()?.Column ?? startColumn;
            double x0 = lane.ForkColumn is { } fc && firstColumn > fc ? X(fc) + ColumnWidth * 0.5 : X(firstColumn);
            double x1 = Math.Max(x0, X(endColumn));
            // A lane that joins another runs on until half a column before the year it joins.
            if (lane.MergeLane is not null && lane.MergeColumn is { } mc && X(mc) - ColumnWidth * 0.5 > x1)
                x1 = X(mc) - ColumnWidth * 0.5;
            // A lane that another splits off later (the 2023 revival, nine years after the Fox run ended) runs on to the
            // fork, so the fork's dot sits on a line instead of floating.
            foreach (TimelineLane child in map.Lanes.Where(l => l.ParentLane == lane.Index && l.ForkColumn is not null))
                x1 = Math.Max(x1, X(child.ForkColumn!.Value));
            Map.Children.Add(Place(new Rectangle { Width = x1 - x0 + 2, Height = 5, RadiusX = 2.5, RadiusY = 2.5, Fill = brush, Opacity = 0.85 }, x0, y - 2.5));

            if (lane.ParentLane is { } parent && lane.ForkColumn is { } fork)
            {
                // A curve from the parent lane at the fork year down (or up) to this lane.
                double fx = X(fork), fy = Y(parent);
                var figure = new PathFigure { StartPoint = new Point(fx, fy) };
                // Lane starts later: an S-curve across. Lane starts at the fork year itself: a bulge to the right,
                // which keeps the curve clear of the posters in that column.
                bool sCurve = x0 > fx + 1;
                double c1 = sCurve ? fx + (x0 - fx) * 0.6 : fx + ColumnWidth * 0.35;
                double c2 = sCurve ? fx + (x0 - fx) * 0.4 : fx + ColumnWidth * 0.35;
                figure.Segments.Add(new BezierSegment
                {
                    Point1 = new Point(c1, fy),
                    Point2 = new Point(c2, y),
                    Point3 = new Point(x0, y),
                });
                var geometry = new PathGeometry();
                geometry.Figures.Add(figure);
                Map.Children.Add(new Microsoft.UI.Xaml.Shapes.Path { Data = geometry, Stroke = brush, StrokeThickness = 5, Opacity = 0.85 });
                Map.Children.Add(Place(new Ellipse { Width = 18, Height = 18, Fill = brush }, fx - 9, fy - 9));
            }

            if (lane.MergeLane is { } target && lane.MergeColumn is { } merge)
            {
                // A curve from the end of this lane into the lane it joins, with a dot where they meet.
                double mx = X(merge), my = Y(target);
                double sx = Math.Min(x1, mx);
                bool across = mx > sx + 1;
                var figure = new PathFigure { StartPoint = new Point(sx, y) };
                figure.Segments.Add(new BezierSegment
                {
                    Point1 = new Point(across ? sx + (mx - sx) * 0.6 : sx + ColumnWidth * 0.35, y),
                    Point2 = new Point(across ? sx + (mx - sx) * 0.4 : sx + ColumnWidth * 0.35, my),
                    Point3 = new Point(mx, my),
                });
                var geometry = new PathGeometry();
                geometry.Figures.Add(figure);
                Map.Children.Add(new Microsoft.UI.Xaml.Shapes.Path
                {
                    Data = geometry, Stroke = brush, StrokeThickness = 5, Opacity = 0.85,
                    StrokeDashArray = [3, 1.5],
                });
                Map.Children.Add(Place(new Ellipse { Width = 18, Height = 18, Fill = brush, Stroke = new SolidColorBrush(BranchColor(map.Lanes[target].Branch)), StrokeThickness = 3 }, mx - 9, my - 9));
            }

            var name = new StackPanel { Width = Gutter - 60, Spacing = 4 };
            name.Children.Add(new TextBlock
            {
                Text = lane.Branch.Name, FontSize = 22, FontWeight = FontWeights.SemiBold, Foreground = brush,
                TextWrapping = TextWrapping.WrapWholeWords, MaxLines = 2,
            });
            if (lane.ForkColumn is not null && lane.Branch.ForkYear is { } forkYear)
                name.Children.Add(Tiles.Text($"splits off in {YearText(forkYear)}", 16, FontWeights.Normal, "VaultMutedBrush"));
            if (lane.MergeLane is { } joins && lane.Branch.MergeYear is { } mergeYear)
                name.Children.Add(Tiles.Text($"joins {map.Lanes[joins].Branch.Name} in {YearText(mergeYear)}", 16, FontWeights.Normal, "VaultMutedBrush"));
            Map.Children.Add(Place(name, 72, y - 30));
        }

        // Title nodes, one focus row per lane that has titles.
        var rows = new List<IReadOnlyList<(FrameworkElement, Action)>>();
        foreach (TimelineLane lane in map.Lanes.Where(l => l.Nodes.Count > 0))
        {
            var row = new List<(FrameworkElement, Action)>();
            foreach (TimelineNode node in lane.Nodes)
            {
                Button tile = NodeTile(node, BranchColor(lane.Branch));
                Map.Children.Add(Place(tile, X(node.Column) - NodeWidth / 2, Y(lane.Index) - PosterH / 2 - 6));
                TitleCard card = node.Card;
                row.Add((tile, () =>
                {
                    if (!_dragged) // The end of a drag that started on a poster is not a click.
                        MainWindow.Instance.Navigate(typeof(TitlePage), new TitleRef(card.PackId, card.EntryId));
                }));
            }
            _laneRows.Add(lane.Index);
            rows.Add(row);
        }
        _rows.SetRows(rows);
    }

    private static Button NodeTile(TimelineNode node, Color laneColor)
    {
        TitleCard card = node.Card;
        var poster = new Grid { Width = PosterW, Height = PosterH, HorizontalAlignment = HorizontalAlignment.Center };
        var frame = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(2),
            BorderBrush = new SolidColorBrush(laneColor),
            Background = Tiles.FallbackFor(card),
            Child = card.PosterPath is { } path
                ? Tiles.Image(ArtCache.For(path, ArtCache.PosterWidth), 200)
                : new TextBlock
                {
                    Text = card.Title, FontSize = 14, FontWeight = FontWeights.SemiBold, Margin = new Thickness(8),
                    TextWrapping = TextWrapping.WrapWholeWords, VerticalAlignment = VerticalAlignment.Bottom,
                    Foreground = Tiles.Res("VaultTextBrush"),
                },
        };
        if (!card.InVault)
            frame.Opacity = 0.4;
        poster.Children.Add(frame);
        poster.Children.Add(new Border
        {
            Tag = "ring", CornerRadius = new CornerRadius(11), BorderThickness = new Thickness(3), Margin = new Thickness(-5),
            BorderBrush = Tiles.Res("VaultGlowBrush"), Opacity = 0, IsHitTestVisible = false,
        });

        var stack = new StackPanel { Width = NodeWidth, Spacing = 6 };
        stack.Children.Add(poster);
        var label = Tiles.Text(node.Label, 15, FontWeights.SemiBold, "VaultTextBrush", maxLines: 2);
        label.TextAlignment = TextAlignment.Center;
        stack.Children.Add(label);

        var button = new Button { Style = (Style)Application.Current.Resources["TileButtonStyle"], Content = stack };
        AutomationProperties.SetName(button, $"{card.Title}, {node.Label}");
        return button;
    }

    private void OnDragStart(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(MapScroll);
        if (e.Pointer.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Mouse || !point.Properties.IsLeftButtonPressed)
            return;
        _drag = (point.Position, MapScroll.HorizontalOffset, MapScroll.VerticalOffset);
        _dragged = false;
    }

    private void OnDragMove(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (_drag is not { } drag)
            return;
        Point now = e.GetCurrentPoint(MapScroll).Position;
        double dx = now.X - drag.Start.X, dy = now.Y - drag.Start.Y;
        if (!_dragged && Math.Abs(dx) + Math.Abs(dy) < DragThreshold)
            return;
        if (!_dragged)
        {
            _dragged = true;
            MapScroll.CapturePointer(e.Pointer);
        }
        MapScroll.ChangeView(drag.X - dx, drag.Y - dy, null, disableAnimation: true);
    }

    private void OnDragEnd(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (_drag is null)
            return;
        _drag = null;
        MapScroll.ReleasePointerCaptures();
        // A poster's Click comes after the release: clear the flag once it has been seen.
        if (_dragged)
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => _dragged = false);
    }

    private static string YearText(int year) => year < 0 ? $"{-year} BC" : year.ToString();

    private static Color BranchColor(TimelineBranch branch) =>
        branch.Color is { Length: 7 } hex ? EraPalette.Hex(hex) : Colors.SteelBlue;

    private static UIElement Place(UIElement element, double x, double y)
    {
        Canvas.SetLeft(element, x);
        Canvas.SetTop(element, y);
        return element;
    }
}
