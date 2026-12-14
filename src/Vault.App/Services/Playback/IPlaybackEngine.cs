using Microsoft.UI.Xaml;

namespace Vault.App.Services.Playback;

public enum EngineState
{
    Idle,
    Opening,
    Buffering,
    Playing,
    Paused,
    Ended,
    Failed,
}

/// <summary>An audio or subtitle track as the pickers show it.</summary>
public sealed record TrackInfo(int Index, string Label, string? Language);

/// <summary>
/// The player behind the player page: LibVLC (<see cref="LibVlcEngine"/>, the default, bundled) or Windows' own media
/// stack (<see cref="WindowsMediaEngine"/>, the fallback), chosen by <see cref="PlaybackEngines"/>.
/// Events are raised on the UI thread.
/// </summary>
public interface IPlaybackEngine : IDisposable
{
    /// <summary>The element that shows the video (and the subtitles).</summary>
    UIElement View { get; }

    EngineState State { get; }
    long PositionMs { get; }
    long DurationMs { get; }
    string? Error { get; }

    IReadOnlyList<TrackInfo> AudioTracks { get; }
    int SelectedAudio { get; }

    IReadOnlyList<TrackInfo> SubtitleTracks { get; }

    /// <summary>The shown subtitle track, or -1 when subtitles are off.</summary>
    int SelectedSubtitle { get; }

    event Action? StateChanged;
    event Action? TracksChanged;

    /// <summary>
    /// Audio languages to start on, best first ("it", "en"), for the next file opened. An engine that can only switch
    /// tracks once the file plays ignores this; the player page then switches after opening.
    /// </summary>
    IReadOnlyList<string> PreferredAudioLanguages { get; set; }

    /// <summary>
    /// The subtitle language to start on for the next file opened, null for none: no track is shown, not even one the
    /// file marks as its default. An engine that can only switch once the file plays ignores this.
    /// </summary>
    string? PreferredSubtitleLanguage { get; set; }

    /// <summary>Opens a file and starts playing it at <paramref name="startMs"/>. Completes when it plays or fails.</summary>
    Task OpenAsync(string path, long startMs);

    void Play();
    void Pause();
    void Seek(long positionMs);
    void SelectAudio(int index);

    /// <summary>Shows a subtitle track, or hides subtitles with -1.</summary>
    void SelectSubtitle(int index);
}
