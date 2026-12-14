using LibVLCSharp.Platforms.Windows;
using LibVLCSharp.Shared;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using VlcPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace Vault.App.Services.Playback;

/// <summary>
/// Plays through LibVLC, bundled in App\libvlc: every common codec (HEVC, AV1, DTS, TrueHD, PGS subtitles) with
/// nothing installed on the PC, so the vault plays the same on any Windows machine. Video is drawn by the GPU
/// through LibVLCSharp's WinUI view. Subtitle files beside the video are picked up by LibVLC itself.
/// LibVLC raises events on its own threads; they are moved to the UI thread, and LibVLC is never called back
/// from inside its own event handlers.
/// </summary>
public sealed class LibVlcEngine : IPlaybackEngine
{
    private static bool _coreReady;

    private readonly DispatcherQueue _dispatcher;
    private readonly VideoView _view;
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private LibVLC? _libVlc;
    private VlcPlayer? _player;
    private Media? _media;
    private TaskCompletionSource? _opened;
    private EngineState _state = EngineState.Idle;
    private List<TrackInfo> _audio = [];
    private List<TrackInfo> _subtitles = [];
    private int[] _audioIds = [];
    private int[] _subtitleIds = [];
    private bool _disposed;

    /// <summary>Loads the bundled LibVLC once. Throws when App\libvlc is missing or broken.</summary>
    public static void EnsureCore()
    {
        // Called from the UI thread and from WarmUp's background thread.
        lock (CoreLock)
        {
            if (_coreReady)
                return;
            LibVLCSharp.Shared.Core.Initialize();
            _coreReady = true;
        }
    }

    private static readonly object CoreLock = new();

    private static Task? _warmUp;

    /// <summary>
    /// Loads LibVLC's ~300 plugin files once in the background at start-up, so the first film opens quickly even from
    /// a slow drive. When the plugin cache (plugins.dat) is missing, LibVLC is asked to write it, which makes every
    /// later start fast too. The cache lives in App\libvlc, inside the vault, so it travels with it.
    /// </summary>
    public static void WarmUp()
    {
        _warmUp ??= Task.Run(() =>
        {
            try
            {
                EnsureCore();
                string? plugins = Directory.EnumerateDirectories(Path.Combine(AppContext.BaseDirectory, "libvlc"), "plugins", SearchOption.AllDirectories).FirstOrDefault();
                bool writeCache = plugins is not null && !File.Exists(Path.Combine(plugins, "plugins.dat"));
                using var libVlc = writeCache ? new LibVLC("--reset-plugins-cache") : new LibVLC();
            }
            catch (Exception ex)
            {
                CrashLog.Write(ex);
            }
        });
    }

    public LibVlcEngine(DispatcherQueue dispatcher)
    {
        EnsureCore();
        _dispatcher = dispatcher;
        _view = new VideoView { IsHitTestVisible = false };
        // The swap chain exists only once the view is on screen; LibVLC is created then, with the swap chain's options.
        _view.Initialized += OnViewInitialized;
    }

    public UIElement View => _view;
    public EngineState State => _state;
    public long PositionMs => Math.Max(0, _player?.Time ?? 0);
    public long DurationMs => Math.Max(0, _player?.Length ?? 0);
    public string? Error { get; private set; }

    public IReadOnlyList<TrackInfo> AudioTracks => _audio;
    public IReadOnlyList<string> PreferredAudioLanguages { get; set; } = [];
    public string? PreferredSubtitleLanguage { get; set; }
    public int SelectedAudio { get; private set; } = -1;
    public IReadOnlyList<TrackInfo> SubtitleTracks => _subtitles;
    public int SelectedSubtitle { get; private set; } = -1;

    public event Action? StateChanged;
    public event Action? TracksChanged;

    private void OnViewInitialized(object? sender, InitializedEventArgs e)
    {
        if (_disposed || _libVlc is not null)
            return;
        try
        {
            // No on-screen title or volume text: the app draws its own OSD.
            string[] options = [.. e.SwapChainOptions, "--no-osd", "--no-video-title-show", "--sub-autodetect-fuzzy=3"];
            _libVlc = new LibVLC(options);
            _player = new VlcPlayer(_libVlc) { EnableHardwareDecoding = true };
            _player.Opening += (_, _) => OnUi(() => SetState(EngineState.Opening));
            // LibVLC reports its read-ahead cache filling throughout playback: only a fill before the first frame
            // counts as buffering, and a full cache while buffering means it plays again.
            _player.Buffering += (_, a) => OnUi(() =>
            {
                if (a.Cache < 100 && _state == EngineState.Opening)
                    SetState(EngineState.Buffering);
                else if (a.Cache >= 100 && _state == EngineState.Buffering && _player?.IsPlaying == true)
                    SetState(EngineState.Playing);
            });
            _player.Playing += (_, _) => OnUi(OnPlaying);
            _player.Paused += (_, _) => OnUi(() => SetState(EngineState.Paused));
            _player.EndReached += (_, _) => OnUi(() => SetState(EngineState.Ended));
            _player.EncounteredError += (_, _) => OnUi(() => Fail("This file could not be played."));
            _player.ESAdded += (_, _) => OnUi(RefreshTracks);
            _player.ESDeleted += (_, _) => OnUi(RefreshTracks);
            // VLC may pick a track itself after it was added (a subtitle the file marks as default): report it.
            _player.ESSelected += (_, _) => OnUi(RefreshTracks);
            _view.MediaPlayer = _player;
            _ready.TrySetResult();
        }
        catch (Exception ex)
        {
            CrashLog.Write(ex);
            _ready.TrySetException(ex);
        }
    }

    public async Task OpenAsync(string path, long startMs)
    {
        Error = null;
        SetState(EngineState.Opening);
        _audio = [];
        _subtitles = [];
        SelectedAudio = SelectedSubtitle = -1;

        try
        {
            // The first start on a slow drive can take a while (LibVLC loads its plugins); WarmUp usually did it already.
            await _ready.Task.WaitAsync(TimeSpan.FromSeconds(60));
        }
        catch (Exception ex)
        {
            Fail($"The player could not start: {ex.Message}");
            return;
        }
        if (_disposed || _player is null || _libVlc is null)
            return;
        // A client's wing plays from the server: an http URL (with the token), not a file.
        bool url = path.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || path.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        if (!url && !File.Exists(path))
        {
            Fail("The file is missing.");
            return;
        }

        _opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Media? old = _media;
        _media = new Media(_libVlc, path, url ? FromType.FromLocation : FromType.FromPath);
        if (url)
            _media.AddOption(":network-caching=1500"); // a little more buffer than a local file needs
        if (startMs > 0)
            _media.AddOption($":start-time={startMs / 1000.0:0.###}".Replace(',', '.'));
        // Choosing a track once playing does not stick when the file starts part-way in, so VLC picks it while opening.
        if (PreferredAudioLanguages.Count > 0)
            _media.AddOption(":audio-language=" + string.Join(",", PreferredAudioLanguages));
        // Likewise subtitles: "none" keeps VLC from showing a track the file marks as default.
        _media.AddOption(":sub-language=" + (PreferredSubtitleLanguage is { Length: > 0 } subs ? subs : "none"));
        _player.Play(_media);
        old?.Dispose();
        await _opened.Task;
    }

    public void Play() => _player?.SetPause(false);
    public void Pause() => _player?.SetPause(true);

    public void Seek(long positionMs)
    {
        if (_player is { IsSeekable: true })
            _player.Time = Math.Max(0, positionMs);
    }

    public void SelectAudio(int index)
    {
        if (_player is null || index < 0 || index >= _audioIds.Length)
            return;
        _player.SetAudioTrack(_audioIds[index]);
        SelectedAudio = index;
        TracksChanged?.Invoke();
    }

    public void SelectSubtitle(int index)
    {
        if (_player is null)
            return;
        if (index >= 0 && index < _subtitleIds.Length)
        {
            _player.SetSpu(_subtitleIds[index]);
            SelectedSubtitle = index;
        }
        else
        {
            _player.SetSpu(-1);
            SelectedSubtitle = -1;
        }
        TracksChanged?.Invoke();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _view.Initialized -= OnViewInitialized;
        _opened?.TrySetResult();
        VlcPlayer? player = _player;
        LibVLC? libVlc = _libVlc;
        Media? media = _media;
        _player = null;
        _libVlc = null;
        _media = null;
        try
        {
            _view.MediaPlayer = null;
        }
        catch (Exception ex)
        {
            CrashLog.Write(ex);
        }
        // Stopping waits for LibVLC's threads, which may be waiting on the UI thread: never do it here.
        _ = Task.Run(() =>
        {
            try
            {
                player?.Stop();
                player?.Dispose();
                media?.Dispose();
                libVlc?.Dispose();
            }
            catch (Exception ex)
            {
                CrashLog.Write(ex);
            }
        });
    }

    private void OnPlaying()
    {
        SetState(EngineState.Playing);
        RefreshTracks();
        _opened?.TrySetResult();
    }

    /// <summary>Reads the audio and subtitle tracks. LibVLC's "Disable" entry (id -1) is the picker's "Off".</summary>
    private void RefreshTracks()
    {
        if (_player is null)
            return;
        var languages = new Dictionary<int, string?>();
        if (_player.Media is { } media)
        {
            foreach (MediaTrack track in media.Tracks)
                languages[track.Id] = string.IsNullOrWhiteSpace(track.Language) ? null : track.Language;
        }

        var audio = _player.AudioTrackDescription.Where(t => t.Id >= 0).ToArray();
        var subs = _player.SpuDescription.Where(t => t.Id >= 0).ToArray();
        _audioIds = audio.Select(t => t.Id).ToArray();
        _subtitleIds = subs.Select(t => t.Id).ToArray();
        _audio = audio.Select((t, i) => new TrackInfo(i, Label(t.Name, i, "Audio"), languages.GetValueOrDefault(t.Id))).ToList();
        _subtitles = subs.Select((t, i) => new TrackInfo(i, Label(t.Name, i, "Subtitles"), languages.GetValueOrDefault(t.Id))).ToList();
        SelectedAudio = Array.IndexOf(_audioIds, _player.AudioTrack);
        SelectedSubtitle = Array.IndexOf(_subtitleIds, _player.Spu);
        TracksChanged?.Invoke();
    }

    private static string Label(string? name, int index, string kind) =>
        string.IsNullOrWhiteSpace(name) ? $"{kind} {index + 1}" : name;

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
        // A finished or failed file stays that way until something plays again.
        if (_state is EngineState.Ended or EngineState.Failed && state is not (EngineState.Playing or EngineState.Opening))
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
            CrashLog.Write(ex);
        }
    });
}
