using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;

namespace Vault.App.Services.Playback;

/// <summary>
/// Plays through Windows' media stack (Media Foundation): hardware decoding, MKV/MP4, H.264, HEVC and AV1 with the free
/// Store extensions, AAC/AC-3/E-AC-3/FLAC audio, embedded text subtitles. It cannot decode DTS or TrueHD audio.
/// Same approach as PlayME's PlaybackService.
/// </summary>
public sealed class WindowsMediaEngine : IPlaybackEngine
{
    private readonly DispatcherQueue _dispatcher;
    private readonly MediaPlayer _player;
    private readonly MediaPlayerElement _element;
    private MediaPlaybackItem? _item;
    private TaskCompletionSource? _opened;
    private long _pendingStartMs;
    private EngineState _state = EngineState.Idle;
    private int _selectedSubtitle = -1;
    private bool _disposed;

    public WindowsMediaEngine(DispatcherQueue dispatcher)
    {
        _dispatcher = dispatcher;
        _player = new MediaPlayer
        {
            AudioCategory = MediaPlayerAudioCategory.Movie,
            AutoPlay = false,
        };
        _element = new MediaPlayerElement
        {
            AreTransportControlsEnabled = false,
            Stretch = Stretch.Uniform,
            IsHitTestVisible = false,
        };
        _element.SetMediaPlayer(_player);

        _player.MediaOpened += OnMediaOpened;
        _player.MediaFailed += OnMediaFailed;
        _player.MediaEnded += OnMediaEnded;
        _player.PlaybackSession.PlaybackStateChanged += OnPlaybackStateChanged;
    }

    public UIElement View => _element;
    public EngineState State => _state;
    public long PositionMs => (long)_player.PlaybackSession.Position.TotalMilliseconds;
    public long DurationMs => (long)_player.PlaybackSession.NaturalDuration.TotalMilliseconds;
    public string? Error { get; private set; }

    public IReadOnlyList<TrackInfo> AudioTracks =>
        _item is null ? [] : _item.AudioTracks.Select((t, i) => new TrackInfo(i, t.Label, t.Language)).ToList();

    public IReadOnlyList<string> PreferredAudioLanguages { get; set; } = [];
    public string? PreferredSubtitleLanguage { get; set; }

    public int SelectedAudio => _item?.AudioTracks.SelectedIndex ?? -1;

    public IReadOnlyList<TrackInfo> SubtitleTracks =>
        _item is null
            ? []
            : _item.TimedMetadataTracks
                .Select((t, i) => (Track: t, Index: i))
                .Where(x => x.Track.TimedMetadataKind is TimedMetadataKind.Subtitle or TimedMetadataKind.Caption or TimedMetadataKind.ImageSubtitle)
                .Select(x => new TrackInfo(x.Index, x.Track.Label, x.Track.Language))
                .ToList();

    public int SelectedSubtitle => _selectedSubtitle;

    public event Action? StateChanged;
    public event Action? TracksChanged;

    public async Task OpenAsync(string path, long startMs)
    {
        Error = null;
        _pendingStartMs = startMs;
        _selectedSubtitle = -1;
        SetState(EngineState.Opening);
        _opened = new TaskCompletionSource();

        MediaSource source;
        try
        {
            var uri = new Uri(path, UriKind.Absolute);
            source = (uri.IsFile && File.Exists(path)) || uri.Scheme is "http" or "https"
                ? MediaSource.CreateFromUri(uri)
                : MediaSource.CreateFromStorageFile(await StorageFile.GetFileFromPathAsync(path));
        }
        catch (Exception ex) when (ex is UriFormatException or FileNotFoundException or UnauthorizedAccessException)
        {
            Fail($"The file could not be opened: {ex.Message}");
            return;
        }

        if (_item is not null)
        {
            _item.AudioTracksChanged -= OnItemTracksChanged;
            _item.TimedMetadataTracksChanged -= OnItemTracksChanged;
        }
        AddSidecarSubtitles(source, path);
        _item = new MediaPlaybackItem(source);
        _item.AudioTracksChanged += OnItemTracksChanged;
        _item.TimedMetadataTracksChanged += OnItemTracksChanged;
        _player.Source = _item;
        await _opened.Task;
    }

    /// <summary>
    /// Subtitle files beside the video ("Movie (2000).en.srt", "Movie (2000).spa.forced.srt") become extra subtitle
    /// tracks. The first dot-separated tag after the video's name is taken as the language.
    /// </summary>
    private static void AddSidecarSubtitles(MediaSource source, string videoPath)
    {
        try
        {
            string stem = Path.GetFileNameWithoutExtension(videoPath);
            foreach (string file in Packs.Ingest.Sidecars(videoPath).Order(StringComparer.OrdinalIgnoreCase))
            {
                string tag = Path.GetFileNameWithoutExtension(file)[stem.Length..].TrimStart('.');
                string language = tag.Split('.', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
                TimedTextSource text = language.Length > 0
                    ? TimedTextSource.CreateFromUri(new Uri(file), language)
                    : TimedTextSource.CreateFromUri(new Uri(file));
                source.ExternalTimedTextSources.Add(text);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or UriFormatException)
        {
            CrashLog.Write(ex); // Missing subtitles must not stop the film.
        }
    }

    public void Play() => _player.Play();
    public void Pause() => _player.Pause();

    public void Seek(long positionMs) => _player.PlaybackSession.Position = TimeSpan.FromMilliseconds(Math.Max(0, positionMs));

    public void SelectAudio(int index)
    {
        if (_item is not null && index >= 0 && index < _item.AudioTracks.Count)
        {
            _item.AudioTracks.SelectedIndex = index;
            TracksChanged?.Invoke();
        }
    }

    public void SelectSubtitle(int index)
    {
        if (_item is null)
            return;
        for (uint i = 0; i < _item.TimedMetadataTracks.Count; i++)
        {
            _item.TimedMetadataTracks.SetPresentationMode(i, i == index
                ? TimedMetadataTrackPresentationMode.PlatformPresented
                : TimedMetadataTrackPresentationMode.Disabled);
        }
        _selectedSubtitle = index >= 0 && index < _item.TimedMetadataTracks.Count ? index : -1;
        TracksChanged?.Invoke();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        // Callbacks already queued on the UI thread check this flag: the player must not be touched once disposed.
        _disposed = true;
        _player.MediaOpened -= OnMediaOpened;
        _player.MediaFailed -= OnMediaFailed;
        _player.MediaEnded -= OnMediaEnded;
        _player.PlaybackSession.PlaybackStateChanged -= OnPlaybackStateChanged;
        if (_item is not null)
        {
            _item.AudioTracksChanged -= OnItemTracksChanged;
            _item.TimedMetadataTracksChanged -= OnItemTracksChanged;
        }
        _opened?.TrySetResult();
        _player.Pause();
        _element.SetMediaPlayer(null);
        _player.Source = null;
        _player.Dispose();
    }

    private void OnMediaOpened(MediaPlayer sender, object args) => OnUi(OnOpened);
    private void OnMediaFailed(MediaPlayer sender, MediaPlayerFailedEventArgs e) => OnUi(() => Fail(DescribeError(e.Error, e.ErrorMessage)));
    private void OnMediaEnded(MediaPlayer sender, object args) => OnUi(() => SetState(EngineState.Ended));
    private void OnPlaybackStateChanged(MediaPlaybackSession sender, object args) => OnUi(OnSessionStateChanged);

    private void OnOpened()
    {
        if (_pendingStartMs > 0)
            Seek(_pendingStartMs);
        _player.Play();
        TracksChanged?.Invoke();
        _opened?.TrySetResult();
    }

    private void OnSessionStateChanged()
    {
        if (_state is EngineState.Failed or EngineState.Ended && _player.PlaybackSession.PlaybackState != MediaPlaybackState.Playing)
            return;
        SetState(_player.PlaybackSession.PlaybackState switch
        {
            MediaPlaybackState.Opening => EngineState.Opening,
            MediaPlaybackState.Buffering => EngineState.Buffering,
            MediaPlaybackState.Playing => EngineState.Playing,
            MediaPlaybackState.Paused => EngineState.Paused,
            _ => EngineState.Idle,
        });
    }

    private void OnItemTracksChanged(MediaPlaybackItem sender, Windows.Foundation.Collections.IVectorChangedEventArgs args) =>
        OnUi(() => TracksChanged?.Invoke());

    private void Fail(string message)
    {
        Error = message;
        SetState(EngineState.Failed);
        _opened?.TrySetResult();
    }

    private void SetState(EngineState state)
    {
        if (_state == state)
            return;
        _state = state;
        StateChanged?.Invoke();
    }

    private void OnUi(Action action) => _dispatcher.TryEnqueue(() =>
    {
        if (_disposed)
            return;
        try
        {
            action();
        }
        catch (Exception ex)
        {
            // Never let a player callback take the app down; keep a trace instead.
            CrashLog.Write(ex);
        }
    });

    private static string DescribeError(MediaPlayerError error, string message) => error switch
    {
        MediaPlayerError.SourceNotSupported => "Windows can't play this file's format or codecs.",
        MediaPlayerError.DecodingError => "Windows couldn't decode this file.",
        MediaPlayerError.NetworkError => "The file could not be read.",
        _ => string.IsNullOrWhiteSpace(message) ? "Playback failed." : message,
    };
}
