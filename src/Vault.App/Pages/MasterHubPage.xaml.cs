using Microsoft.UI;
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
using Vault.Packs;
using Windows.UI;

namespace Vault.App.Pages;

/// <summary>
/// The master's hub. Rows for the controller: one per Tonight tile (top to bottom), then the vault strip. Focus starts
/// on the strip; the focused vault fills the hero. A opens a vault's wing (its own home page) or resumes a Tonight tile.
/// Y, or typing on a keyboard, opens search across every vault.
/// </summary>
public sealed partial class MasterHubPage : Page, INavPage, ITextEntryPage
{
    private static readonly Color Gold = Marquee.Gold;

    private readonly FocusRows _rows = new();
    private IReadOnlyList<MasterVault> _vaults = [];
    private IReadOnlyList<ContinueItem> _tonight = [];
    private string? _focusedVaultId;
    private string? _shownBackdrop;
    private bool _backAIsFront;
    private bool _refreshing;
    private static readonly TimeSpan PushInTime = TimeSpan.FromSeconds(30);
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _pushInTimer;
    private Windows.Foundation.TypedEventHandler<Microsoft.UI.Dispatching.DispatcherQueueTimer, object>? _pushInTick;

    public MasterHubPage()
    {
        InitializeComponent();
        _rows.FocusChanged += (row, column, _) =>
        {
            if (row == StripRow && column < _vaults.Count)
            {
                _focusedVaultId = _vaults[column].Id;
                ShowHero(_vaults[column], column);
            }
            else if (row < _tonight.Count && _vaults.FirstOrDefault(v => v.Id == _tonight[row].Vault.Id) is { } vault)
            {
                ShowHero(vault, Index(vault));
            }
        };
    }

    private int StripRow => _tonight.Count;

    private static MasterLibrary Master => App.Master!;

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        Master.Changed -= OnMasterChanged;
        Master.Changed += OnMasterChanged;
        Build();
        if (!Master.Settings.ReduceMotion)
            _pushInTimer?.Start(); // the same backdrop as before: carry on breathing
        // Back from a wing: what was played there is in that vault's database; refresh its saved catalog.
        if (e.NavigationMode == NavigationMode.Back && MainWindow.Instance.OpenWingId is { } wing)
            _ = Task.Run(() => Master.Reload(wing));
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        Master.Changed -= OnMasterChanged;
        _pushInTimer?.Stop();
    }

    /// <summary>Drives are being searched (shown in the top bar until the first refresh ends).</summary>
    public void SetRefreshing(bool refreshing)
    {
        _refreshing = refreshing;
        UpdateDriveStatus();
    }

    private void OnMasterChanged() => DispatcherQueue.TryEnqueue(Build);

    private void Build()
    {
        int rowBefore = _rows.Row, tonightBefore = _tonight.Count;
        _vaults = Master.Vaults;
        _tonight = Master.ContinueWatching().Take(4).ToList();
        UpdateDriveStatus();

        TonightList.Children.Clear();
        var rows = new List<IReadOnlyList<(FrameworkElement, Action)>>();
        foreach (ContinueItem item in _tonight)
        {
            Button tile = TonightTile(item);
            TonightList.Children.Add(tile);
            rows.Add([(tile, () => Resume(item))]);
        }
        TonightEmpty.Visibility = _tonight.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        Strip.Children.Clear();
        var strip = new List<(FrameworkElement, Action)>();
        foreach (MasterVault vault in _vaults)
        {
            Button card = VaultCard(vault);
            Strip.Children.Add(card);
            MasterVault captured = vault;
            strip.Add((card, () => Enter(captured)));
        }
        rows.Add(strip);
        _rows.SetRows(rows);

        if (_vaults.Count == 0)
        {
            Eyebrow.Text = "NO VAULTS YET";
            (VaultTitle.Text, VaultDetail.Text) = MasterWords.Empty(Master, _refreshing);
            EnterHint.Visibility = Visibility.Collapsed;
            return;
        }
        int column = Math.Max(0, _vaults.ToList().FindIndex(v => v.Id == _focusedVaultId));
        // A redraw (a drive came or went) leaves focus on the Tonight panel when it was there.
        bool onTonight = rowBefore < tonightBefore && rowBefore < _tonight.Count;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (onTonight)
                _rows.MoveTo(rowBefore, 0);
            else
                _rows.MoveTo(StripRow, column);
        });
        ShowHero(_vaults[column], column);
    }

    private void UpdateDriveStatus()
    {
        DriveStatus.Text = MasterWords.Status(Master, _refreshing);
    }

    private void ShowHero(MasterVault vault, int index)
    {
        VaultSnapshot s = vault.Snapshot;
        Eyebrow.Text = $"NOW SHOWING · WING {Roman(index + 1)} · {MasterWords.Where(Master, vault)}" + (vault.Online ? "" : " · OFFLINE");
        VaultTitle.Text = s.Name.ToUpperInvariant();
        VaultDetail.Text = Detail(vault);
        EnterHint.Visibility = Visibility.Visible;
        EnterHint.Background = new SolidColorBrush(vault.Online ? Gold : Color.FromArgb(255, 0x3A, 0x34, 0x28));
        EnterText.Foreground = new SolidColorBrush(vault.Online ? Colors.Black : Color.FromArgb(255, 0xCF, 0xC6, 0xB0));
        EnterText.Text = vault.Online ? "Ⓐ  ENTER WING" : MasterWords.OfflineButton(Master, vault);
        BackdropTint.Background = new SolidColorBrush(Darken(AccentOf(vault), 0.88));
        ShowBackdrop(s.Backdrop is { } relative ? Master.Paths.ArtPath(relative) : null);
    }

    private static string Detail(MasterVault vault)
    {
        var titles = vault.Snapshot.Titles.Where(t => t.InVault).ToList();
        int films = titles.Count(t => t.Kind == PackEntryKind.Film), shows = titles.Count - films;
        var parts = new List<string>();
        if (films > 0)
            parts.Add($"{films:N0} {(films == 1 ? "film" : "films")}");
        if (shows > 0)
            parts.Add($"{shows:N0} {(shows == 1 ? "show" : "shows")}");
        int eras = vault.Snapshot.Titles.Select(t => t.Era).Where(e => e is not null).Distinct().Count();
        if (eras > 1)
            parts.Add($"{eras} eras");
        string line = string.Join(" · ", parts);
        if (!vault.Online)
            line += (line.Length > 0 ? ".  " : "") + $"Last seen {vault.Snapshot.LastSeenUtc.ToLocalTime():d MMM}; showing its saved catalog.";
        else if (vault.ReadOnly)
            line += "  ·  Read-only drive: progress is not saved.";
        else if (vault.Snapshot.NeedsRepublish)
            line += "  ·  Older vault: republish it for the latest player.";
        return line;
    }

    private void ShowBackdrop(string? path)
    {
        if (path == _shownBackdrop)
            return;
        _shownBackdrop = path;
        Image front = _backAIsFront ? BackB : BackA, back = _backAIsFront ? BackA : BackB;
        _backAIsFront = !_backAIsFront;
        back.Opacity = 0;
        if (path is null || !File.Exists(path))
        {
            front.Source = null;
            front.Opacity = 0;
            return;
        }
        front.Source = new BitmapImage(new Uri(path)) { DecodePixelWidth = 1920 };
        front.Opacity = 1;
        PushIn(front);
    }

    /// <summary>
    /// The hero backdrop's slow push-in: from full size to 8% larger over 30 seconds, then back, so the art is never
    /// quite still. Done with the Scale facade and a ScaleTransition (the images already use an OpacityTransition,
    /// which rules out RenderTransform). Skipped with ReduceMotion (master.json) for a slower PC.
    /// </summary>
    private void PushIn(Image image)
    {
        _pushInTimer?.Stop();
        foreach (Image other in new[] { BackA, BackB })
        {
            other.ScaleTransition = null;
            other.Scale = System.Numerics.Vector3.One;
        }
        if (Master.Settings.ReduceMotion)
            return;
        double width = ActualWidth > 0 ? ActualWidth : 1920, height = ActualHeight > 0 ? ActualHeight : 1080;
        image.CenterPoint = new System.Numerics.Vector3((float)(width * 0.62), (float)(height * 0.4), 0);
        image.ScaleTransition = new Vector3Transition { Duration = PushInTime };
        bool grown = false;
        void Flip()
        {
            grown = !grown;
            image.Scale = grown ? new System.Numerics.Vector3(1.08f, 1.08f, 1) : System.Numerics.Vector3.One;
        }
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, Flip);
        _pushInTimer ??= DispatcherQueue.CreateTimer();
        _pushInTimer.Interval = PushInTime;
        _pushInTimer.Tick -= _pushInTick;
        _pushInTick = (_, _) => Flip();
        _pushInTimer.Tick += _pushInTick;
        _pushInTimer.Start();
    }

    private Button TonightTile(ContinueItem item)
    {
        var poster = new Image { Width = 72, Height = 108, Stretch = Stretch.UniformToFill };
        if (item.Item.Poster is { } relative && Master.Paths.ArtPath(relative) is var full && File.Exists(full))
            poster.Source = new BitmapImage(new Uri(full)) { DecodePixelWidth = 144 };
        var posterBox = new Border { CornerRadius = new CornerRadius(4), Child = poster, Background = new SolidColorBrush(Darken(AccentOf(item.Vault), 0.7)) };

        var text = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = item.Item.Title, FontSize = 22, FontWeight = FontWeights.SemiBold, Foreground = Brush("#FFF5EFE0"), TextTrimming = TextTrimming.CharacterEllipsis });
        string sub = item.Vault.Name + (item.Item.Subtitle is { Length: > 0 } s ? " · " + s : "") + (item.Vault.Online ? "" : " · offline");
        text.Children.Add(new TextBlock { Text = sub, FontSize = 17, Foreground = Brush("#FFB5AD98"), TextTrimming = TextTrimming.CharacterEllipsis });
        var track = new Grid { Height = 3, Background = Brush("#FF333333"), Margin = new Thickness(0, 4, 0, 0) };
        if (item.Item.Progress is { } fraction)
        {
            track.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Clamp(fraction, 0.02, 1), GridUnitType.Star) });
            track.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1 - Math.Clamp(fraction, 0.02, 1), GridUnitType.Star) });
            track.Children.Add(new Rectangle { Fill = new SolidColorBrush(Gold) });
        }
        text.Children.Add(track);

        var row = new Grid { ColumnSpacing = 16, Padding = new Thickness(10) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.Children.Add(posterBox);
        Grid.SetColumn(text, 1);
        row.Children.Add(text);

        var content = new Grid();
        content.Children.Add(row);
        content.Children.Add(Ring(6));
        return new Button
        {
            Style = (Style)Application.Current.Resources["TileButtonStyle"],
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = content,
            Tag = $"tonight:{item.Vault.Name}:{item.Item.Title}",
        };
    }

    private Button VaultCard(MasterVault vault)
    {
        var grid = new Grid { Width = 300, Height = 172 };
        Color accent = AccentOf(vault);
        var clip = new Border { CornerRadius = new CornerRadius(6), Background = new SolidColorBrush(Darken(accent, vault.Online ? 0.8 : 0.9)) };
        var inner = new Grid();
        clip.Child = inner;
        if (vault.Online && vault.Snapshot.Backdrop is { } relative && Master.Paths.ArtPath(relative) is var full && File.Exists(full))
        {
            inner.Children.Add(new Image { Source = new BitmapImage(new Uri(full)) { DecodePixelWidth = 600 }, Stretch = Stretch.UniformToFill });
            inner.Children.Add(new Rectangle
            {
                Fill = new LinearGradientBrush
                {
                    StartPoint = new Windows.Foundation.Point(0, 0),
                    EndPoint = new Windows.Foundation.Point(0, 1),
                    GradientStops = { new GradientStop { Offset = 0.2, Color = Color.FromArgb(0x40, 5, 5, 5) }, new GradientStop { Offset = 1, Color = Color.FromArgb(0xE6, 5, 5, 5) } },
                },
            });
        }
        inner.Children.Add(new Rectangle { Height = 5, VerticalAlignment = VerticalAlignment.Bottom, Fill = new SolidColorBrush(accent), Opacity = vault.Online ? 1 : 0.4 });
        if (!vault.Online)
        {
            inner.Children.Add(new TextBlock
            {
                Text = "OFFLINE",
                Margin = new Thickness(18, 16, 0, 0),
                FontSize = 14,
                CharacterSpacing = 200,
                Foreground = Brush("#FF9C9078"),
            });
        }
        inner.Children.Add(new TextBlock
        {
            Text = vault.Name.ToUpperInvariant(),
            Margin = new Thickness(18, 0, 18, 18),
            VerticalAlignment = VerticalAlignment.Bottom,
            FontFamily = new FontFamily("Bahnschrift"),
            FontStretch = Windows.UI.Text.FontStretch.Condensed,
            FontWeight = FontWeights.Bold,
            FontSize = 32,
            LineHeight = 32,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            TextWrapping = TextWrapping.WrapWholeWords,
            MaxLines = 2,
            Foreground = vault.Online ? Brush("#FFF5EFE0") : Brush("#FF8E8470"),
        });
        grid.Children.Add(clip);
        grid.Children.Add(new Rectangle
        {
            RadiusX = 6,
            RadiusY = 6,
            Stroke = new SolidColorBrush(Color.FromArgb(vault.Online ? (byte)0x40 : (byte)0x66, 0xD9, 0xB4, 0x4A)),
            StrokeThickness = 1.5,
            StrokeDashArray = vault.Online ? null : new DoubleCollection { 4, 3 },
            IsHitTestVisible = false,
        });
        grid.Children.Add(Ring(6));
        return new Button { Style = (Style)Application.Current.Resources["TileButtonStyle"], Content = grid, Tag = $"vault:{vault.Name}" };
    }

    private static Border Ring(double radius) => Marquee.Ring(radius);

    private void Enter(MasterVault vault)
    {
        if (!vault.Online)
        {
            MainWindow.Instance.ShowToast(MasterWords.Offline(Master, vault));
            return;
        }
        _ = MainWindow.Instance.EnterVaultAsync(vault);
    }

    private void Resume(ContinueItem item)
    {
        MasterVault? vault = _vaults.FirstOrDefault(v => v.Id == item.Vault.Id);
        if (vault is not { Online: true })
        {
            MainWindow.Instance.ShowToast(MasterWords.Offline(Master, item.Vault, item.Item.Title));
            return;
        }
        _ = MainWindow.Instance.EnterVaultAsync(vault, new TitleRef(item.Item.PackId, item.Item.EntryId));
    }

    public bool Handle(NavCommand command)
    {
        if (command == NavCommand.Y)
        {
            OpenSearch(null);
            return true;
        }
        if (command == NavCommand.Menu)
        {
            MainWindow.Instance.ShowPhonePanel();
            return true;
        }
        return _rows.Handle(command);
    }

    private void OnSearchPillClick(object sender, Microsoft.UI.Xaml.RoutedEventArgs e) => MainWindow.Instance.DispatchFromMouse(NavCommand.Y);

    private void OnPhonePillClick(object sender, Microsoft.UI.Xaml.RoutedEventArgs e) => MainWindow.Instance.DispatchFromMouse(NavCommand.Menu);

    public void TypeText(string text)
    {
        if (text.Trim().Length > 0)
            OpenSearch(text);
    }

    public bool Backspace() => false;

    private static void OpenSearch(string? typed) => MainWindow.Instance.Navigate(typeof(MasterSearchPage), typed);

    public string Describe() =>
        _rows.Current?.Tag is string tag ? $"{tag} (row {_rows.Row}, column {_rows.Column})" : "nothing focused";

    private int Index(MasterVault vault) => Math.Max(0, _vaults.ToList().FindIndex(v => v.Id == vault.Id));

    private static Color AccentOf(MasterVault vault) => Marquee.AccentOf(vault);

    private static Color Darken(Color color, double amount) => Marquee.Darken(color, amount);

    private static SolidColorBrush Brush(string argb) => Marquee.Brush(argb);

    private static string Roman(int n) => Marquee.Roman(n);
}
