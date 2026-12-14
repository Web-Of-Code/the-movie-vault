using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Vault.App.Controls;
using Vault.App.Services;
using Vault.App.Services.Playback;
using Vault.Core.Probe;
using Vault.Library;

namespace Vault.App.Pages;

/// <summary>
/// Full-screen player driven by the controller.
///   OSD hidden:  A play/pause · ←/→ back 10 s / forward 30 s · LB/RB back/forward 5 min · X audio · Y subtitles · B stop
///   OSD shown:   seek bar row (←/→ seek, A play/pause) and a button row (↓ from the bar); B hides the OSD
/// Progress is saved every few seconds and on exit. After an episode, "Up next" counts down to the next one.
/// </summary>
public sealed partial class PlayerPage : Page, INavPage
{
    private const long BackStepMs = 10_000, ForwardStepMs = 30_000, BigStepMs = 300_000;
    private const int UpNextSeconds = 10;
    private static readonly TimeSpan OsdTimeout = TimeSpan.FromSeconds(4);

    private readonly FocusRows _osdRows = new();
    private readonly FocusRows _pickerRows = new();
    private readonly FocusRows _upNextRows = new();
    private readonly DispatcherQueueTimer _tick;
    private readonly DispatcherQueueTimer _osdTimer;
    private IPlaybackEngine? _engine;
    private PlayRequest _request = null!;
    private PlayRequest? _next;
    private Button _playPause = null!, _audioButton = null!, _subtitleButton = null!;
    private string? _picker;
    private int _upNextLeft;
    private bool _audioApplied, _subtitlesChosen, _exiting;
    private int _ticks;
    private IReadOnlyList<DossierMatch> _dossiers = [];
    private List<(FrameworkElement, Action)> _buttonRow = [];
    private bool _stripVisible;
    private int _detailIndex = -1;
    private (double Start, double End)? _intro;

    // Dragging the seek bar with the mouse, pen or a finger: where the head is, when the video last followed it, and
    // whether the button's Click (which pauses, for the controller) came from that press and should be ignored.
    private bool _scrubbing, _pointerOnScrubber;
    private long _scrubMs, _lastPreviewSeekMs;
    private const long PreviewSeekEveryMs = 200;

    /// <summary>The seek bar's row: below the dossier strip when that is showing.</summary>
    private int SeekRow => _stripVisible ? 1 : 0;

    public PlayerPage()
    {
        InitializeComponent();
        _osdRows.FixedSize.Add(Scrubber);
        // The Button marks pointer events handled, so listen to handled ones too.
        Scrubber.AddHandler(PointerPressedEvent, new PointerEventHandler(OnScrubPressed), true);
        Scrubber.AddHandler(PointerMovedEvent, new PointerEventHandler(OnScrubMoved), true);
        Scrubber.AddHandler(PointerReleasedEvent, new PointerEventHandler(OnScrubReleased), true);
        Scrubber.AddHandler(PointerCaptureLostEvent, new PointerEventHandler(OnScrubReleased), true);
        _tick = DispatcherQueue.CreateTimer();
        _tick.Interval = TimeSpan.FromMilliseconds(250);
        _tick.Tick += (_, _) => OnTick();
        _osdTimer = DispatcherQueue.CreateTimer();
        _osdTimer.Interval = OsdTimeout;
        _osdTimer.IsRepeating = false;
        _osdTimer.Tick += (_, _) => HideOsdIfPlaying();
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is not PlayRequest request)
            return;
        _engine = PlaybackEngines.Create(App.Session.Config.PlaybackEngine, DispatcherQueue);
        if (App.Session.IsRemote)
            _engine = new RemoteStreamEngine(_engine, App.Session.ResolveAsync); // a client's wing: files play from the server
        _engine.StateChanged += OnEngineStateChanged;
        _engine.TracksChanged += OnTracksChanged;
        VideoHost.Children.Add(_engine.View);
        _tick.Start();
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, _osdRows.ApplyFocus);
        try
        {
            await OpenAsync(request);
        }
        catch (Exception ex)
        {
            // async void: an exception here would end the app without a trace.
            CrashLog.Write(ex);
            ErrorText.Text = ex.Message;
            ErrorPanel.Visibility = Visibility.Visible;
        }
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        Shutdown();
    }

    public bool Handle(NavCommand command)
    {
        if (_engine is null)
            return false;

        if (ErrorPanel.Visibility == Visibility.Visible)
        {
            if (command == NavCommand.Back)
                Exit();
            return true;
        }

        if (_detailIndex >= 0)
        {
            switch (command)
            {
                case NavCommand.Left: ShowDetail(_detailIndex - 1); break;
                case NavCommand.Right: ShowDetail(_detailIndex + 1); break;
                case NavCommand.Back or NavCommand.Select: CloseDetail(); break;
            }
            return true;
        }

        if (UpNext.Visibility == Visibility.Visible)
        {
            if (command == NavCommand.Back)
                CancelUpNext();
            else
                _upNextRows.Handle(command);
            return true;
        }

        if (_picker is not null)
        {
            if (command is NavCommand.Back or NavCommand.Left)
                ClosePicker();
            else
                _pickerRows.Handle(command);
            return true;
        }

        bool osdVisible = Osd.Opacity > 0;
        switch (command)
        {
            case NavCommand.Back when osdVisible && _engine.State == EngineState.Playing:
                HideOsd();
                return true;
            case NavCommand.Back:
                Exit();
                return true;
            case NavCommand.X:
                OpenPicker("audio");
                return true;
            case NavCommand.Y:
                OpenPicker("subtitles");
                return true;
            case NavCommand.Menu:
                if (osdVisible) HideOsd(); else ShowOsd();
                return true;
        }

        // While the intro plays, A skips it (unless the user is on the OSD's buttons or dossiers).
        if (command == NavCommand.Select && SkipIntro.Visibility == Visibility.Visible && (!osdVisible || _osdRows.Row == SeekRow))
        {
            SkipIntroNow();
            return true;
        }

        if (!osdVisible || _osdRows.Row == SeekRow)
        {
            switch (command)
            {
                case NavCommand.Left: SeekBy(-BackStepMs); return true;
                case NavCommand.Right: SeekBy(ForwardStepMs); return true;
                case NavCommand.PageLeft: SeekBy(-BigStepMs); return true;
                case NavCommand.PageRight: SeekBy(BigStepMs); return true;
                case NavCommand.Select: TogglePause(); return true;
            }
        }

        if (!osdVisible)
        {
            ShowOsd();
            return true;
        }

        ShowOsd(); // keep it up while the user is moving around
        return _osdRows.Handle(command);
    }

    public string Describe()
    {
        if (_engine is null)
            return "player (empty)";
        string focus = _picker is not null ? $"picker {_picker} item {_pickerRows.Row}"
            : UpNext.Visibility == Visibility.Visible ? $"up next {_upNextLeft}s"
            : Osd.Opacity > 0 ? $"osd row {_osdRows.Row}: {(_osdRows.Current is { } c ? AutomationProperties.GetName(c) : "-")}"
            : "osd hidden";
        return $"player {_engine.State} {PlaybackPlanner.Clock(_engine.PositionMs)}/{PlaybackPlanner.Clock(_engine.DurationMs)} " +
               $"\"{_request.Title} {_request.Subtitle}\" audio {_engine.SelectedAudio}/{_engine.AudioTracks.Count} " +
               $"[{string.Join(", ", _engine.AudioTracks.Select(t => $"{t.Language ?? "-"}:{t.Label}"))}] " +
               $"subs {_engine.SelectedSubtitle}/{_engine.SubtitleTracks.Count} next {(_next?.Subtitle ?? "-")} " +
               $"intro {(_intro is { } i ? $"{i.Start:0.0}-{i.End:0.0}{(SkipIntro.Visibility == Visibility.Visible ? " skip shown" : "")}" : "-")} " +
               $"dossiers {_dossiers.Count}{(_stripVisible ? " shown" : "")}{(_detailIndex >= 0 ? $" open {_dossiers[_detailIndex].Dossier.Id}" : "")} | {focus}" +
               (_engine.Error is { } error ? $" | error {error}" : "");
    }

    private async Task OpenAsync(PlayRequest request)
    {
        _request = request;
        _next = App.Session.Catalog is { } catalog ? PlaybackPlanner.Next(catalog, request) : null;
        _audioApplied = _subtitlesChosen = false;
        _dossiers = FindDossiers(request);
        _intro = App.Session.IntroFor(request);
        SkipIntro.Visibility = Visibility.Collapsed;
        CloseDetail();
        HideStrip();
        TitleText.Text = request.Title;
        SubtitleText.Text = request.Subtitle ?? "";
        UpNext.Visibility = Visibility.Collapsed;
        ErrorPanel.Visibility = Visibility.Collapsed;
        BuildButtons();
        ShowOsd();
        // LibVLC plays every codec; only Windows' own player needs the warning.
        if (_engine is WindowsMediaEngine && !App.Session.IsRemote)
            _ = WarnAboutCodecsAsync(request.FullPath);
        _engine!.PreferredAudioLanguages = Languages.Preferred(StartAudioLanguage(), App.Session.Config.Language);
        _engine.PreferredSubtitleLanguage = Languages.Key(StartSubtitleLanguage()) is { Length: > 0 } subs ? subs : null;
        await _engine.OpenAsync(request.FullPath, request.StartMs);
        if (_engine is RemoteStreamEngine { Current: { Converted: true, Reason: { } reason } })
            MainWindow.Instance.ShowToast($"{reason}. Seeking restarts the stream at the new time.");
    }

    private void BuildButtons()
    {
        ButtonBar.Children.Clear();
        var buttons = new List<(FrameworkElement, Action)>();
        Button Add(string label, string glyph, bool primary, Action action)
        {
            Button pill = Tiles.Pill(label, glyph, primary);
            ButtonBar.Children.Add(pill);
            buttons.Add((pill, action));
            return pill;
        }

        _playPause = Add("Pause", "", true, TogglePause);
        Add("10 s", "", false, () => SeekBy(-BackStepMs));
        Add("30 s", "", false, () => SeekBy(ForwardStepMs));
        _audioButton = Add("Audio", "", false, () => OpenPicker("audio"));
        _subtitleButton = Add("Subtitles: Off", "", false, () => OpenPicker("subtitles"));
        if (_next is not null)
            Add($"Next: {_next.Subtitle?.Split("  ·  ")[0]}", "", false, () => _ = PlayNextAsync());

        _buttonRow = buttons;
        SetOsdRows(focusSeekBar: true);
    }

    private void OnTick()
    {
        if (_engine is null)
            return;
        long position = _engine.PositionMs, duration = _engine.DurationMs;
        if (_scrubbing)
            position = _scrubMs; // The head follows the pointer, not the video, while dragging.
        DrawProgress(position, duration);

        // Offer to skip from the start of the intro until two seconds before it ends.
        bool inIntro = _intro is { } intro && position >= intro.Start * 1000 && position < (intro.End - 2) * 1000
            && _engine.State is EngineState.Playing or EngineState.Paused;
        SkipIntro.Visibility = inIntro ? Visibility.Visible : Visibility.Collapsed;

        // Save every 10 seconds of playback.
        if (_engine.State == EngineState.Playing && ++_ticks % 40 == 0)
            App.Session.SaveProgress(_request, position, duration);
    }

    private void OnEngineStateChanged()
    {
        if (_engine is null)
            return;
        EngineState state = _engine.State;
        Busy.IsActive = state is EngineState.Opening or EngineState.Buffering;
        Busy.Visibility = Busy.IsActive ? Visibility.Visible : Visibility.Collapsed;
        Tiles.SetPill(_playPause, state == EngineState.Playing ? "Pause" : "Play", state == EngineState.Playing ? "" : "");
        Awake.Set(state == EngineState.Playing);

        switch (state)
        {
            case EngineState.Paused:
                App.Session.SaveProgress(_request, _engine.PositionMs, _engine.DurationMs);
                ShowStrip();
                ShowOsd();
                _osdTimer.Stop(); // stays up while paused
                break;
            case EngineState.Playing:
                HideStrip();
                CloseDetail();
                RestartOsdTimer();
                break;
            case EngineState.Ended:
                App.Session.SaveProgress(_request, _engine.DurationMs, _engine.DurationMs);
                if (_next is not null && PlaybackPlanner.IsNextPart(_request, _next))
                    _ = PlayNextAsync(); // the rest of the same episode: no countdown
                else if (_next is not null)
                    StartUpNext();
                else
                    Exit();
                break;
            case EngineState.Failed:
                ErrorText.Text = _engine.Error ?? "Playback failed.";
                ErrorPanel.Visibility = Visibility.Visible;
                Osd.Opacity = 0;
                break;
        }
    }

    /// <summary>The pack's own audio language ("audioLanguage" in pack.json) if it has one, else the last one picked.</summary>
    private string? StartAudioLanguage() => Languages.StartLanguage(
        App.Session.Catalog?.Packs.FirstOrDefault(p => p.Manifest?.Id == _request.PackId)?.Manifest?.AudioLanguage,
        App.Session.Config.AudioLanguage);

    /// <summary>The pack's own subtitles ("subtitleLanguage": "off" or a code) if it has them, else the last pick; null: off.</summary>
    private string? StartSubtitleLanguage() => Languages.StartSubtitles(
        App.Session.Catalog?.Packs.FirstOrDefault(p => p.Manifest?.Id == _request.PackId)?.Manifest?.SubtitleLanguage,
        App.Session.Config.SubtitleLanguage);

    /// <summary>Applies the remembered audio and subtitle languages once the file's tracks are known.</summary>
    private void OnTracksChanged()
    {
        if (_engine is null)
            return;
        var config = App.Session.Config;
        if (!_audioApplied && _engine.AudioTracks.Count > 0)
        {
            _audioApplied = true;
            var tracks = _engine.AudioTracks.Select(t => (t.Index, (string?)(t.Language ?? t.Label))).ToList();
            if (Languages.StartingAudio(tracks, _engine.SelectedAudio, StartAudioLanguage(),
                    Languages.Preferred(null, config.Language).FirstOrDefault() ?? "en") is { } start)
                _engine.SelectAudio(start);
        }
        // Until a track is picked in the player, the start choice holds, also when VLC selects a default track later.
        if (!_subtitlesChosen && _engine.SubtitleTracks.Count > 0)
        {
            int wanted = Languages.StartingSubtitle(_engine.SubtitleTracks.Select(t => (t.Index, t.Language)).ToList(), StartSubtitleLanguage());
            if (_engine.SelectedSubtitle != wanted)
                _engine.SelectSubtitle(wanted);
        }

        TrackInfo? current = _engine.AudioTracks.FirstOrDefault(t => t.Index == _engine.SelectedAudio);
        Tiles.SetPill(_audioButton, current is null || _engine.AudioTracks.Count < 2 ? "Audio" : $"Audio: {Short(current)}", null);
        TrackInfo? sub = _engine.SubtitleTracks.FirstOrDefault(t => t.Index == _engine.SelectedSubtitle);
        Tiles.SetPill(_subtitleButton, sub is null ? "Subtitles: Off" : $"Subtitles: {Short(sub)}", null);
    }

    private void SkipIntroNow()
    {
        if (_engine is null || _intro is not { } intro)
            return;
        _engine.Seek((long)(intro.End * 1000));
        SkipIntro.Visibility = Visibility.Collapsed;
        OnTick();
    }

    private void DrawProgress(long position, long duration)
    {
        ElapsedText.Text = PlaybackPlanner.Clock(position);
        RemainingText.Text = duration > 0 ? "-" + PlaybackPlanner.Clock(duration - position) : "";
        double fraction = duration > 0 ? Math.Clamp((double)position / duration, 0, 1) : 0;
        double width = Track.ActualWidth;
        Fill.Width = width * fraction;
        Knob.Margin = new Thickness(width * fraction - Knob.Width / 2, 0, 0, 0);
    }

    private void OnScrubPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_engine is null || _engine.DurationMs <= 0)
            return;
        _pointerOnScrubber = true;
        Scrubber.CapturePointer(e.Pointer);
        BeginScrub(e.GetCurrentPoint(Track).Position.X);
    }

    private void OnScrubMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_scrubbing)
            ScrubTo(e.GetCurrentPoint(Track).Position.X);
    }

    private void OnScrubReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_scrubbing)
            return;
        Scrubber.ReleasePointerCaptures();
        EndScrub();
        // The Button's Click for this press arrives around now; let it see the flag, then clear it.
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => _pointerOnScrubber = false);
    }

    private void BeginScrub(double x)
    {
        _scrubbing = true;
        _lastPreviewSeekMs = 0;
        ScrubTo(x);
    }

    /// <summary>Moves the head to <paramref name="x"/> pixels along the bar; the video follows a few times a second.</summary>
    private void ScrubTo(double x)
    {
        long duration = _engine!.DurationMs;
        _scrubMs = PlaybackPlanner.PositionAt(x, Track.ActualWidth, duration);
        DrawProgress(_scrubMs, duration);
        ShowOsd();
        long now = Environment.TickCount64;
        if (now - _lastPreviewSeekMs >= PreviewSeekEveryMs)
        {
            _lastPreviewSeekMs = now;
            _engine.Seek(_scrubMs);
        }
    }

    private void EndScrub()
    {
        _scrubbing = false;
        _engine?.Seek(_scrubMs);
        ShowOsd();
        OnTick();
    }

    /// <summary>
    /// Test pipe "scrub 0.2 0.5 0.75": presses the seek bar at the first fraction of its width, drags through the rest
    /// and lets go at the last, through the same code as the pointer (without moving the real mouse).
    /// </summary>
    public string ScrubTest(string[] fractions)
    {
        if (_engine is null || _engine.DurationMs <= 0)
            return "error nothing is playing";
        var xs = fractions.Select(f => double.Parse(f, System.Globalization.CultureInfo.InvariantCulture) * Track.ActualWidth).ToList();
        if (xs.Count == 0)
            return "error give one or more fractions";
        BeginScrub(xs[0]);
        foreach (double x in xs.Skip(1))
            ScrubTo(x);
        long target = _scrubMs;
        EndScrub();
        return $"ok seek {PlaybackPlanner.Clock(target)}";
    }

    /// <summary>The seek bar's action: Select on the controller pauses; a click or drag on it has already seeked.</summary>
    private void OnScrubberSelected()
    {
        if (_pointerOnScrubber)
        {
            _pointerOnScrubber = false;
            return;
        }
        TogglePause();
    }

    private void SeekBy(long deltaMs)
    {
        if (_engine is null || _engine.DurationMs <= 0)
            return;
        _engine.Seek(PlaybackPlanner.Seek(_engine.PositionMs, deltaMs, _engine.DurationMs));
        ShowOsd();
        OnTick();
    }

    /// <summary>The Guide menu opened over the player: pause (it stays paused when the menu closes).</summary>
    public void PauseForMenu()
    {
        if (_engine is { State: EngineState.Playing })
        {
            _engine.Pause();
            ShowOsd();
        }
    }

    private void TogglePause()
    {
        if (_engine is null)
            return;
        if (_engine.State == EngineState.Playing)
            _engine.Pause();
        else
            _engine.Play();
        ShowOsd();
    }

    private void ShowOsd()
    {
        Osd.Opacity = 1;
        // XamlRoot is null until the page is on screen; focus is applied once it is (see OnNavigatedTo).
        if (XamlRoot is not null
            && (Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(XamlRoot) is null || _osdRows.Current is { FocusState: FocusState.Unfocused }))
            _osdRows.ApplyFocus();
        RestartOsdTimer();
    }

    private void HideOsd()
    {
        Osd.Opacity = 0;
        _osdTimer.Stop();
        _osdRows.MoveTo(SeekRow, 0); // next time the OSD opens on the seek bar
    }

    private void HideOsdIfPlaying()
    {
        if (_engine?.State == EngineState.Playing && _picker is null)
            HideOsd();
    }

    private void RestartOsdTimer()
    {
        _osdTimer.Stop();
        if (_engine?.State == EngineState.Playing)
            _osdTimer.Start();
    }

    /// <summary>Rows: [dossier cards when paused], [seek bar], [buttons].</summary>
    private void SetOsdRows(bool focusSeekBar)
    {
        var rows = new List<IReadOnlyList<(FrameworkElement, Action)>>();
        if (_stripVisible)
        {
            var cards = new List<(FrameworkElement, Action)>();
            foreach (FrameworkElement card in DossierRow.Children.OfType<FrameworkElement>())
            {
                int index = cards.Count;
                cards.Add((card, () => ShowDetail(index)));
            }
            rows.Add(cards);
        }
        rows.Add([(Scrubber, OnScrubberSelected)]);
        rows.Add(_buttonRow);
        _osdRows.SetRows(rows);
        if (focusSeekBar && XamlRoot is not null)
            _osdRows.MoveTo(SeekRow, 0);
    }

    private IReadOnlyList<DossierMatch> FindDossiers(PlayRequest request)
    {
        if (App.Session.Catalog?.Find(request.PackId, request.EntryId) is not { } card
            || !App.Session.Dossiers.TryGetValue(request.PackId, out var pack))
            return [];
        EpisodeInfo? episode = request.Season is { } s && request.Episode is { } e
            ? card.Seasons.FirstOrDefault(x => x.Number == s)?.Episodes.FirstOrDefault(x => x.Number == e)
            : null;
        return DossierMatcher.For(pack.Dossiers, pack.Folder, card, episode);
    }

    /// <summary>Shows the dossier strip (on pause) and adds it as the top row, keeping focus where it was.</summary>
    private void ShowStrip()
    {
        if (_stripVisible || _dossiers.Count == 0)
            return;
        DossierRow.Children.Clear();
        DossierHeading.Text = _dossiers[0].Labels.InThisStory.ToUpperInvariant();
        foreach (DossierMatch match in _dossiers)
            DossierRow.Children.Add(DossierCards.Card(match));
        DossierStrip.Visibility = Visibility.Visible;
        bool onButtons = _osdRows.Row == SeekRow + 1;
        int column = _osdRows.Column;
        _stripVisible = true;
        SetOsdRows(focusSeekBar: false);
        if (XamlRoot is not null)
            _osdRows.MoveTo(onButtons ? SeekRow + 1 : SeekRow, onButtons ? column : 0);
    }

    private void HideStrip()
    {
        if (!_stripVisible)
            return;
        bool onButtons = _osdRows.Row == SeekRow + 1;
        int column = _osdRows.Column;
        _stripVisible = false;
        DossierStrip.Visibility = Visibility.Collapsed;
        DossierRow.Children.Clear();
        SetOsdRows(focusSeekBar: false);
        if (XamlRoot is not null && Osd.Opacity > 0)
            _osdRows.MoveTo(onButtons ? SeekRow + 1 : SeekRow, onButtons ? column : 0);
    }

    private void ShowDetail(int index)
    {
        if (_dossiers.Count == 0)
            return;
        _detailIndex = (index % _dossiers.Count + _dossiers.Count) % _dossiers.Count;
        DossierDetailHost.Content = DossierCards.Detail(_dossiers[_detailIndex], _detailIndex, _dossiers.Count);
        DossierDetail.Visibility = Visibility.Visible;
    }

    private void CloseDetail()
    {
        if (_detailIndex < 0)
            return;
        int index = _detailIndex;
        _detailIndex = -1;
        DossierDetail.Visibility = Visibility.Collapsed;
        DossierDetailHost.Content = null;
        if (_stripVisible)
            _osdRows.MoveTo(0, index);
    }

    private void OpenPicker(string kind)
    {
        if (_engine is null)
            return;
        _picker = kind;
        PickerTitle.Text = kind == "audio" ? "Audio" : "Subtitles";
        PickerList.Children.Clear();
        var rows = new List<IReadOnlyList<(FrameworkElement, Action)>>();
        int selectedRow = 0;

        void Add(string label, bool selected, Action action)
        {
            Button pill = Tiles.Pill(label, selected ? "" : null, selected);
            pill.HorizontalAlignment = HorizontalAlignment.Stretch;
            pill.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            PickerList.Children.Add(pill);
            if (selected)
                selectedRow = rows.Count;
            rows.Add([(pill, action)]);
        }

        if (kind == "audio")
        {
            if (_engine.AudioTracks.Count == 0)
                Add("No audio tracks", false, ClosePicker);
            foreach (TrackInfo track in _engine.AudioTracks)
            {
                Add(Long(track), track.Index == _engine.SelectedAudio, () =>
                {
                    _engine.SelectAudio(track.Index);
                    App.Session.Config.AudioLanguage = Languages.Key(track.Language) is { Length: > 0 } k ? k : null;
                    App.Session.SaveConfig();
                    ClosePicker();
                });
            }
        }
        else
        {
            Add("Off", _engine.SelectedSubtitle < 0, () =>
            {
                _subtitlesChosen = true;
                _engine.SelectSubtitle(-1);
                App.Session.Config.SubtitleLanguage = null;
                App.Session.SaveConfig();
                ClosePicker();
            });
            foreach (TrackInfo track in _engine.SubtitleTracks)
            {
                Add(Long(track), track.Index == _engine.SelectedSubtitle, () =>
                {
                    _subtitlesChosen = true;
                    _engine.SelectSubtitle(track.Index);
                    App.Session.Config.SubtitleLanguage = Languages.Key(track.Language) is { Length: > 0 } k ? k : null;
                    App.Session.SaveConfig();
                    ClosePicker();
                });
            }
        }

        _pickerRows.SetRows(rows);
        Picker.Visibility = Visibility.Visible;
        Osd.Opacity = 1;
        _osdTimer.Stop();
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => _pickerRows.MoveTo(selectedRow, 0));
    }

    private void ClosePicker()
    {
        _picker = null;
        Picker.Visibility = Visibility.Collapsed;
        OnTracksChanged();
        _osdRows.ApplyFocus();
        RestartOsdTimer();
    }

    private void StartUpNext()
    {
        Osd.Opacity = 0;
        _upNextLeft = UpNextSeconds;
        UpNextTitle.Text = _next!.Subtitle ?? _next.Title;
        UpNextCountdown.Text = $"Up next in {_upNextLeft}";
        UpNextButtons.Children.Clear();
        Button now = Tiles.Pill("Play now", "", true);
        Button cancel = Tiles.Pill("Cancel", "", false);
        UpNextButtons.Children.Add(now);
        UpNextButtons.Children.Add(cancel);
        _upNextRows.SetRows([[(now, () => _ = PlayNextAsync()), (cancel, CancelUpNext)]]);
        UpNext.Visibility = Visibility.Visible;
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => _upNextRows.MoveTo(0, 0));
        CountDown();
    }

    private async void CountDown()
    {
        while (UpNext.Visibility == Visibility.Visible && _upNextLeft > 0)
        {
            await Task.Delay(1000);
            if (UpNext.Visibility != Visibility.Visible)
                return;
            _upNextLeft--;
            UpNextCountdown.Text = $"Up next in {_upNextLeft}";
        }
        if (UpNext.Visibility == Visibility.Visible)
            await PlayNextAsync();
    }

    private void CancelUpNext()
    {
        UpNext.Visibility = Visibility.Collapsed;
        ShowOsd();
    }

    private async Task PlayNextAsync()
    {
        if (_next is null || _engine is null)
            return;
        App.Session.SaveProgress(_request, _engine.PositionMs, _engine.DurationMs);
        UpNext.Visibility = Visibility.Collapsed;
        await App.Session.RefreshAsync();
        await OpenAsync(_next);
    }

    /// <summary>Saves progress, stops, refreshes the catalog and returns to the page before.</summary>
    private void Exit() => _ = ExitAsync();

    private async Task ExitAsync()
    {
        if (_exiting)
            return;
        _exiting = true;
        Shutdown();
        await App.Session.RefreshAsync(); // off the UI thread: the window stays responsive meanwhile
        if (Frame.CanGoBack)
            Frame.GoBack();
    }

    private void Shutdown()
    {
        _tick.Stop();
        _osdTimer.Stop();
        Awake.Set(false);
        if (_engine is null)
            return;
        if (_engine.State is not (EngineState.Failed or EngineState.Ended or EngineState.Opening))
            App.Session.SaveProgress(_request, _engine.PositionMs, _engine.DurationMs);
        _engine.StateChanged -= OnEngineStateChanged;
        _engine.TracksChanged -= OnTracksChanged;
        _engine.Dispose();
        VideoHost.Children.Clear();
        _engine = null;
    }

    /// <summary>Checks the file with ffprobe (if available) and warns about streams Windows can't play.</summary>
    private async Task WarnAboutCodecsAsync(string path)
    {
        if (MediaProbe.FindFfprobe(App.Session.Paths) is not { } ffprobe)
            return;
        try
        {
            ProbeResult result = await MediaProbe.ProbeAsync(ffprobe, path);
            var audio = result.Streams.Where(s => s.Type == "audio").ToList();
            if (audio.Count > 0 && audio.All(s => s.Support == StreamSupport.Unsupported))
                MainWindow.Instance.ShowToast($"{audio[0].Codec.ToUpperInvariant()} audio: the Windows player can't decode it (no sound).");
            else if (result.Streams.Any(s => s.Type == "video" && s.Support == StreamSupport.NeedsExtension))
                MainWindow.Instance.ShowToast($"Needs the free {result.Streams.First(s => s.Type == "video").Codec.ToUpperInvariant()} Video Extension from the Microsoft Store.");
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or System.Text.Json.JsonException)
        {
            // No probe, no warning.
        }
    }

    private static string Short(TrackInfo track) =>
        Languages.Display(track.Language) is { } name && name != "Unknown" ? name : track.Label.Length > 0 ? track.Label : $"Track {track.Index + 1}";

    private static string Long(TrackInfo track)
    {
        string language = Languages.Display(track.Language);
        if (track.Label.Length == 0 || track.Label.Equals(language, StringComparison.OrdinalIgnoreCase))
            return language == "Unknown" ? $"Track {track.Index + 1}" : language;
        return language == "Unknown" ? track.Label : $"{language} · {track.Label}";
    }

    /// <summary>Keeps the display on while a video plays.</summary>
    private static class Awake
    {
        private const uint EsContinuous = 0x80000000, EsDisplayRequired = 0x00000002, EsSystemRequired = 0x00000001;

        [DllImport("kernel32.dll")]
        private static extern uint SetThreadExecutionState(uint flags);

        public static void Set(bool on) =>
            SetThreadExecutionState(on ? EsContinuous | EsDisplayRequired | EsSystemRequired : EsContinuous);
    }
}
