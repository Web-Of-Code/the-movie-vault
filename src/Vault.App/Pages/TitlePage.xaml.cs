using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Vault.App.Controls;
using Vault.App.Services;
using Vault.Library;
using Vault.Packs;

namespace Vault.App.Pages;

/// <summary>
/// Detail page for a film or a series. Rows for the controller:
///   film:   [play buttons]
///   series: [play buttons] [season tabs] [episode strip]
/// Moving across season tabs switches the episode strip straight away.
/// </summary>
public sealed partial class TitlePage : Page, INavPage
{
    private readonly FocusRows _rows = new();
    private readonly List<Button> _seasonPills = [];
    private TitleCard? _card;
    private int _seasonIndex;

    public TitlePage()
    {
        InitializeComponent();
        _rows.FocusChanged += OnFocusChanged;
        _rows.ScrollIntoView = ScrollTo;
        SmoothScroll.ReleaseOnWheel(PageScroll);
        AddEpisodeArrows();
    }

    private const double EpisodeEdge = 96;

    /// <summary>
    /// Play buttons: the page scrolls to the top. Season tabs and episodes: to the bottom, so the strip and the focused
    /// episode's details show; the strip keeps the focused episode and a little of its neighbours in view.
    /// </summary>
    private void ScrollTo(FrameworkElement element)
    {
        SmoothScroll.To(PageScroll, null, _rows.Row == 0 ? 0 : PageScroll.ScrollableHeight);
        if (_rows.Row == 2)
            SmoothScroll.KeepInView(EpisodeScroll, element, EpisodeEdge, Tiles.StillWidth * 0.4, _rows.Column == 0);
    }

    /// <summary>‹ › over the episode strip while the mouse is on it; each moves focus five episodes.</summary>
    private void AddEpisodeArrows()
    {
        Button left = Tiles.Arrow(right: false), right = Tiles.Arrow(right: true);
        left.HorizontalAlignment = HorizontalAlignment.Left;
        right.HorizontalAlignment = HorizontalAlignment.Right;
        left.VerticalAlignment = right.VerticalAlignment = VerticalAlignment.Top;
        left.Margin = new Thickness(16, 14 + Tiles.StillHeight / 2 - 32, 0, 0);
        right.Margin = new Thickness(0, 14 + Tiles.StillHeight / 2 - 32, 16, 0);
        left.Click += (_, _) => PageEpisodes(-1);
        right.Click += (_, _) => PageEpisodes(+1);
        EpisodeArea.Children.Add(left);
        EpisodeArea.Children.Add(right);
        void Show(bool visible)
        {
            foreach (Button arrow in new[] { left, right })
            {
                arrow.Opacity = visible ? 1 : 0;
                arrow.IsHitTestVisible = visible;
            }
        }
        EpisodeArea.PointerEntered += (_, e) => Show(e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse);
        EpisodeArea.PointerExited += (_, _) => Show(false);
    }

    private void PageEpisodes(int direction)
    {
        if (_card?.Kind != PackEntryKind.Series)
            return;
        int count = _card.Seasons[_seasonIndex].Episodes.Count;
        _rows.MoveTo(2, Math.Clamp(_rows.ColumnOf(2) + direction * ShelfNavigator.PageSize, 0, Math.Max(0, count - 1)));
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is not TitleRef reference || App.Session.Catalog?.Find(reference.PackId, reference.EntryId) is not { } card)
            return;
        _card = card;
        ShowHeader(card);

        var actions = BuildActions(card, reference.Season);
        var rows = new List<IReadOnlyList<(FrameworkElement, Action)>> { actions };
        if (card.Kind == PackEntryKind.Series && card.Seasons.Count > 0)
        {
            SeriesPanel.Visibility = Visibility.Visible;
            // The season asked for (a season tile on a story-order shelf), else the first one with files.
            int asked = reference.Season is { } wanted ? card.Seasons.ToList().FindIndex(s => s.Number == wanted) : -1;
            _seasonIndex = asked >= 0 ? asked : Math.Max(0, card.Seasons.ToList().FindIndex(s => s.Episodes.Any(ep => ep.InVault)));
            rows.Add(BuildSeasonPills(card));
            rows.Add(BuildEpisodes(card.Seasons[_seasonIndex]));
        }
        _rows.SetRows(rows);
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            SmoothScroll.JumpTo(PageScroll, null, 0);
            SmoothScroll.JumpTo(EpisodeScroll, 0, null);
            _rows.MoveTo(0, 0);
        });
    }

    public bool Handle(NavCommand command) => _rows.Handle(command);

    public string Describe() =>
        $"title {_card?.EntryId} row {_rows.Row} item {_rows.Column}: {(_rows.Current is { } c ? AutomationProperties.GetName(c) : "-")}" +
        (_card?.Kind == PackEntryKind.Series ? $" (season tab {_seasonIndex})" : "");

    /// <summary>The backdrop from the shared cache (usually already decoded by the home hero).</summary>
    private async Task ShowBackdropAsync(TitleCard card, string backdrop)
    {
        var bitmap = await Services.ArtCache.BackdropAsync(backdrop);
        if (ReferenceEquals(_card, card) && bitmap is not null)
            Backdrop.Source = bitmap;
    }

    private void ShowHeader(TitleCard card)
    {
        Services.EraPalette.Apply(card);
        BackdropFallback.Background = Tiles.FallbackFor(card);
        Backdrop.Source = null;
        if (card.BackdropPath is { } backdrop)
            _ = ShowBackdropAsync(card, backdrop);

        PosterFrame.Background = Tiles.FallbackFor(card);
        PosterFrame.Children.Clear();
        if (card.PosterPath is { } poster)
            PosterFrame.Children.Add(Tiles.Image(poster, 600));
        else
            PosterFrame.Children.Add(new Image
            {
                Source = Tiles.Bitmap(Path.Combine(AppContext.BaseDirectory, "Assets", "Logo.png"), 360),
                Width = 180, Opacity = 0.5,
            });

        if (card.LogoPath is { } logo)
        {
            TitleLogo.Source = Tiles.Bitmap(logo, 520);
            TitleText.Visibility = Visibility.Collapsed;
        }
        else
        {
            TitleText.Text = card.Title;
            TitleLogo.Visibility = Visibility.Collapsed;
        }

        MetaText.Text = card.MetaLine;
        GenresText.Text = string.Join("  ·  ", card.Genres);
        TaglineText.Text = card.Tagline ?? "";
        TaglineText.Visibility = card.Tagline is null ? Visibility.Collapsed : Visibility.Visible;
        OverviewText.Text = card.Overview ?? (card.InVault ? "" : "This title is not in the vault yet.");
        CastText.Text = card.Cast.Count == 0
            ? ""
            : "Starring " + string.Join(", ", card.Cast.Take(6).Select(c => c.Character.Length > 0 ? $"{c.Name} ({c.Character})" : c.Name));
    }

    private List<(FrameworkElement, Action)> BuildActions(TitleCard card, int? season)
    {
        var actions = new List<(FrameworkElement, Action)>();
        void Add(string label, string? glyph, bool primary, Action action)
        {
            Button pill = Tiles.Pill(label, glyph, primary);
            ActionBar.Children.Add(pill);
            actions.Add((pill, action));
        }

        if (card.Kind == PackEntryKind.Film)
        {
            foreach (FilmVersion version in card.Versions)
            {
                string suffix = card.Versions.Count > 1 ? $" · {version.Label}" : "";
                if (version.Progress is { InProgress: true } p)
                {
                    Add($"Resume{suffix}", "", actions.Count == 0, () => Play(PlayRequest.ForFilm(card, version, p.PositionMs)));
                    Add($"Start over{suffix}", "", false, () => Play(PlayRequest.ForFilm(card, version, 0)));
                }
                else
                {
                    Add($"Play{suffix}", "", actions.Count == 0, () => Play(PlayRequest.ForFilm(card, version, 0)));
                }
            }
        }
        else if (((season is { } s ? NextEpisodeIn(card, s) : null) ?? NextEpisode(card)) is { } next)
        {
            bool started = card.Seasons.SelectMany(s => s.Episodes).Any(e => e.Progress is not null);
            string verb = next.Progress is { InProgress: true } ? "Resume" : started ? "Up next" : "Play";
            Add($"{verb} {next.Code}", "", true, () => Play(PlayRequest.ForEpisode(card, next, next.Progress is { InProgress: true } np ? np.PositionMs : 0)));
        }

        if (actions.Count == 0)
            Add("Not in vault", "", false, () => MainWindow.Instance.ShowToast("This title is not in the vault yet."));
        return actions;
    }

    private List<(FrameworkElement, Action)> BuildSeasonPills(TitleCard card)
    {
        var pills = new List<(FrameworkElement, Action)>();
        for (int i = 0; i < card.Seasons.Count; i++)
        {
            int index = i;
            Button pill = Tiles.Pill(card.Seasons[i].Name, null, i == _seasonIndex);
            SeasonBar.Children.Add(pill);
            _seasonPills.Add(pill);
            pills.Add((pill, () => _rows.MoveTo(2, 0)));
        }
        return pills;
    }

    private List<(FrameworkElement, Action)> BuildEpisodes(SeasonInfo season)
    {
        EpisodeStrip.Children.Clear();
        var tiles = new List<(FrameworkElement, Action)>();
        foreach (EpisodeInfo episode in season.Episodes)
        {
            Button tile = Tiles.Episode(_card!, episode);
            EpisodeStrip.Children.Add(tile);
            tiles.Add((tile, episode.InVault
                ? () => Play(PlayRequest.ForEpisode(_card!, episode, episode.Progress is { InProgress: true } p ? p.PositionMs : 0))
                : () => MainWindow.Instance.ShowToast($"{episode.Code} is not in the vault yet.")));
        }
        ShowEpisode(season.Episodes.FirstOrDefault());
        return tiles;
    }

    private void OnFocusChanged(int row, int column, FrameworkElement element)
    {
        if (_card?.Kind != PackEntryKind.Series)
            return;
        if (row == 1 && column != _seasonIndex)
        {
            Tiles.SetSelected(_seasonPills[_seasonIndex], false);
            _seasonIndex = column;
            Tiles.SetSelected(_seasonPills[_seasonIndex], true);
            SmoothScroll.JumpTo(EpisodeScroll, 0, null);
            _rows.ReplaceRow(2, BuildEpisodes(_card.Seasons[_seasonIndex]), focus: false);
        }
        else if (row == 2)
        {
            ShowEpisode(_card.Seasons[_seasonIndex].Episodes.ElementAtOrDefault(column));
        }
    }

    private void ShowEpisode(EpisodeInfo? episode)
    {
        EpisodeTitle.Text = episode is null ? "" : $"{episode.Code}  ·  {episode.Title}" + (episode.AirDate is { } d ? $"  ·  {d}" : "");
        EpisodeOverview.Text = episode?.Overview ?? "";
    }

    /// <summary>The episode to offer first: one in progress, else the first unwatched after the last watched one.</summary>
    private static EpisodeInfo? NextEpisode(TitleCard card)
    {
        var episodes = card.Seasons.Where(s => s.Number > 0).SelectMany(s => s.Episodes).Where(e => e.InVault).ToList();
        EpisodeInfo? latest = episodes.Where(e => e.Progress is not null).MaxBy(e => e.Progress!.UpdatedUtc);
        if (latest?.Progress is { InProgress: true })
            return latest;
        if (latest is not null)
            return episodes.SkipWhile(e => e != latest).Skip(1).FirstOrDefault(e => e.Progress is not { Watched: true }) ?? latest;
        return episodes.FirstOrDefault();
    }

    /// <summary>
    /// Opened from a season tile on a story-order shelf: that season's episode in progress, else its first unwatched one,
    /// else its first. Null when the season has no files.
    /// </summary>
    private static EpisodeInfo? NextEpisodeIn(TitleCard card, int season)
    {
        var episodes = card.Seasons.Where(x => x.Number == season).SelectMany(x => x.Episodes).Where(e => e.InVault).ToList();
        return episodes.FirstOrDefault(e => e.Progress is { InProgress: true })
            ?? episodes.FirstOrDefault(e => e.Progress is not { Watched: true })
            ?? episodes.FirstOrDefault();
    }

    private static void Play(PlayRequest request) => MainWindow.Instance.Navigate(typeof(PlayerPage), request, slide: false);
}
