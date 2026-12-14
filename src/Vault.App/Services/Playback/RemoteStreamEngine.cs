using Microsoft.UI.Xaml;
using Vault.Master;

namespace Vault.App.Services.Playback;

/// <summary>
/// The player for a client's wing (phase 104): asks the server how to play each file (<see cref="RemotePlay"/>), then
/// hands the URL to the real engine. A file the server converts (taller than its limit) cannot seek by bytes, so a seek
/// opens the stream again from that time and the position is counted from there; the length is the file's own.
/// </summary>
public sealed class RemoteStreamEngine : IPlaybackEngine
{
    private readonly IPlaybackEngine inner;
    private readonly Func<string, Task<RemotePlay>> plan;
    private long _offsetMs;

    /// <summary>
    /// A converted stream is being opened again from a new time: the old stream's end (it was cut off) is not the end of
    /// the film, so it is kept from the page until the new one plays.
    /// </summary>
    private bool _reopening;

    public RemoteStreamEngine(IPlaybackEngine inner, Func<string, Task<RemotePlay>> plan)
    {
        this.inner = inner;
        this.plan = plan;
        inner.StateChanged += OnInnerStateChanged;
    }

    private void OnInnerStateChanged()
    {
        if (_reopening && inner.State == EngineState.Ended)
            return;
        if (inner.State is EngineState.Playing or EngineState.Failed)
            _reopening = false;
        StateChanged?.Invoke();
    }

    /// <summary>The server's answer for the file playing now.</summary>
    public RemotePlay? Current { get; private set; }

    private bool Converted => Current is { Converted: true };

    public UIElement View => inner.View;
    public EngineState State => _reopening && inner.State == EngineState.Ended ? EngineState.Opening : inner.State;
    public long PositionMs => Converted ? _offsetMs + inner.PositionMs : inner.PositionMs;
    public long DurationMs => Converted && Current!.DurationMs > 0 ? Current.DurationMs : inner.DurationMs;
    public string? Error => inner.Error;
    public IReadOnlyList<TrackInfo> AudioTracks => inner.AudioTracks;
    public int SelectedAudio => inner.SelectedAudio;
    public IReadOnlyList<TrackInfo> SubtitleTracks => inner.SubtitleTracks;
    public int SelectedSubtitle => inner.SelectedSubtitle;

    public event Action? StateChanged;

    public event Action? TracksChanged
    {
        add => inner.TracksChanged += value;
        remove => inner.TracksChanged -= value;
    }

    public IReadOnlyList<string> PreferredAudioLanguages
    {
        get => inner.PreferredAudioLanguages;
        set => inner.PreferredAudioLanguages = value;
    }

    public string? PreferredSubtitleLanguage
    {
        get => inner.PreferredSubtitleLanguage;
        set => inner.PreferredSubtitleLanguage = value;
    }

    public async Task OpenAsync(string path, long startMs)
    {
        Current = await plan(path);
        _offsetMs = 0;
        if (!Converted)
        {
            await inner.OpenAsync(Current.Url, startMs);
            return;
        }
        _offsetMs = Math.Max(0, startMs);
        await inner.OpenAsync(StartAt(_offsetMs), 0);
    }

    /// <summary>The converted stream from a time: "&amp;start=&lt;seconds&gt;".</summary>
    private string StartAt(long ms) =>
        Current!.Url + (ms > 0 ? "&start=" + (ms / 1000.0).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) : "");

    public void Seek(long positionMs)
    {
        if (!Converted)
        {
            inner.Seek(positionMs);
            return;
        }
        _offsetMs = Math.Clamp(positionMs, 0, Math.Max(0, DurationMs - 1000));
        _reopening = true;
        _ = inner.OpenAsync(StartAt(_offsetMs), 0);
    }

    public void Play() => inner.Play();
    public void Pause() => inner.Pause();
    public void SelectAudio(int index) => inner.SelectAudio(index);
    public void SelectSubtitle(int index) => inner.SelectSubtitle(index);
    public void Dispose()
    {
        inner.StateChanged -= OnInnerStateChanged;
        inner.Dispose();
    }
}
