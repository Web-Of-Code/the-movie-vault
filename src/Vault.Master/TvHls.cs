using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Vault.Master;

/// <summary>
/// Converted streams as HLS, for browsers (Vault Mobile, docs/tv-api.md "Browser playback"). Each session is one ffmpeg
/// writing fMP4 segments and a growing EVENT playlist into its own temp folder. A session's id (128 random bits) is in
/// its URLs instead of the token, because HLS players fetch the playlist's segments by relative URL and cannot add a
/// header. A device has at most one session: starting another (a seek, another track, another file) ends the old one.
/// A session nobody has asked for anything for a minute is ended and its folder deleted.
/// </summary>
public sealed partial class TvHls : IDisposable
{
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan PlaylistWait = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan SegmentWait = TimeSpan.FromSeconds(20);

    private readonly TvPlayback _playback;
    private readonly ConcurrentDictionary<string, Session> _sessions = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private readonly Timer _sweep;

    public TvHls(TvPlayback playback, string? root = null)
    {
        _playback = playback;
        Root = root ?? Path.Combine(Path.GetTempPath(), "vault-hls");
        TryDelete(Root); // leftovers from a master that did not close cleanly
        _sweep = new Timer(_ => Sweep(DateTime.UtcNow), null, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15));
    }

    /// <summary>The folder the sessions' folders are made in.</summary>
    public string Root { get; }

    public int Count => _sessions.Count;

    public sealed class Session
    {
        public required string Id { get; init; }
        public required string Device { get; init; }
        public required string Folder { get; init; }
        public required double StartSeconds { get; init; }
        public Process? Ffmpeg { get; set; }
        public DateTime LastUsedUtc { get; set; } = DateTime.UtcNow;
        public bool HoldsSlot { get; set; }

        /// <summary>For a device away from home: its slot is also one of the away slots.</summary>
        public bool Away { get; init; }
        public bool Closed { get; set; }

        /// <summary>ffmpeg has finished (or died): no more segments will come.</summary>
        public bool Finished => Ffmpeg is null || Ffmpeg.HasExited;
    }

    public enum StartResult { Started, Busy, Failed }

    /// <summary>
    /// Starts converting <paramref name="path"/> for <paramref name="device"/>, ending that device's earlier session.
    /// Busy when the master already runs the most conversions it should (or, <paramref name="away"/>, the most away
    /// conversions). <paramref name="maxHeight"/> and <paramref name="videoKbps"/> (0: the master's own height, no
    /// cap) fit an away stream into the home upload.
    /// </summary>
    public async Task<(StartResult Result, Session? Session, string? Error)> StartAsync(string device, string path, double startSeconds,
        int videoIndex, int audioIndex, bool transcodeVideo, bool copyAudio, string? videoCodec, bool away = false, int maxHeight = 0, int videoKbps = 0)
    {
        if (_playback.Ffmpeg is null)
            return (StartResult.Failed, null, "ffmpeg was not found on the master");
        foreach (Session old in _sessions.Values.Where(s => s.Device == device).ToList())
            Close(old);
        if (!_playback.TryEnter(away))
            return (StartResult.Busy, null, "the master is already converting the most it can; try again");
        TvPlayback.FfmpegFeatures features = await _playback.FeaturesAsync();
        string id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var session = new Session { Id = id, Device = device, Folder = Path.Combine(Root, id), StartSeconds = startSeconds, HoldsSlot = true, Away = away };
        try
        {
            Directory.CreateDirectory(session.Folder);
            var info = new ProcessStartInfo(_playback.Ffmpeg)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = session.Folder, // the playlist, init.mp4 and the segments land here, with relative names
            };
            foreach (string arg in TvPlayback.HlsArguments(path, startSeconds, videoIndex, audioIndex, transcodeVideo, copyAudio,
                         videoCodec, maxHeight > 0 ? maxHeight : _playback.MaxHeight, features.Qsv && transcodeVideo, features.ReadRate && !transcodeVideo,
                         transcodeVideo ? videoKbps : 0))
                info.ArgumentList.Add(arg);
            Process? ffmpeg = Process.Start(info);
            if (ffmpeg is null)
            {
                Close(session);
                return (StartResult.Failed, null, "ffmpeg did not start");
            }
            session.Ffmpeg = ffmpeg;
            try
            {
                ffmpeg.PriorityClass = ProcessPriorityClass.BelowNormal;
            }
            catch (InvalidOperationException)
            {
                // Exited at once (a bad file): the playlist wait reports it.
            }
            _ = ffmpeg.StandardOutput.ReadToEndAsync();
            _ = ffmpeg.StandardError.ReadToEndAsync(); // drain, so ffmpeg never blocks on a full pipe
            ffmpeg.EnableRaisingEvents = true;
            ffmpeg.Exited += (_, _) => ReleaseSlot(session); // done converting: the CPU is free for another
            if (ffmpeg.HasExited)
                ReleaseSlot(session);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        {
            Close(session);
            return (StartResult.Failed, null, ex.Message);
        }
        _sessions[id] = session;
        return (StartResult.Started, session, null);
    }

    /// <summary>A live session by id (and notes it was used), or null.</summary>
    public Session? Find(string id)
    {
        if (!_sessions.TryGetValue(id, out Session? session) || session.Closed)
            return null;
        session.LastUsedUtc = DateTime.UtcNow;
        return session;
    }

    [GeneratedRegex(@"^(index\.m3u8|init\.mp4|seg\d{5}\.m4s)$")]
    private static partial Regex FileName();

    /// <summary>
    /// The full path of a session's file once it is there: the playlist (waits up to 30 s for ffmpeg's first segment)
    /// or a segment (waits up to 20 s while ffmpeg is still converting). Null for other names or when it never comes.
    /// </summary>
    public async Task<string?> WaitForFileAsync(Session session, string name, CancellationToken stop)
    {
        if (!FileName().IsMatch(name))
            return null;
        string full = Path.Combine(session.Folder, name);
        DateTime until = DateTime.UtcNow + (name == "index.m3u8" ? PlaylistWait : SegmentWait);
        while (true)
        {
            if (File.Exists(full))
                return full;
            if (session.Closed || session.Finished || DateTime.UtcNow > until)
                return File.Exists(full) ? full : null;
            session.LastUsedUtc = DateTime.UtcNow;
            await Task.Delay(100, stop);
        }
    }

    /// <summary>Reads a file ffmpeg may be replacing at that moment (the playlist): a few tries.</summary>
    public static async Task<byte[]?> ReadSharedAsync(string path, CancellationToken stop)
    {
        for (int i = 0; i < 20; i++)
        {
            try
            {
                return await File.ReadAllBytesAsync(path, stop);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(50, stop);
            }
        }
        return null;
    }

    /// <summary>Ends the device's session (the player closed, or it plays an MP4 now).</summary>
    public void CloseDevice(string device)
    {
        foreach (Session session in _sessions.Values.Where(s => s.Device == device).ToList())
            Close(session);
    }

    /// <summary>Ends sessions idle for longer than <see cref="IdleTimeout"/>.</summary>
    public void Sweep(DateTime nowUtc)
    {
        foreach (Session session in _sessions.Values.Where(s => nowUtc - s.LastUsedUtc > IdleTimeout).ToList())
            Close(session);
    }

    /// <summary>Stops ffmpeg, frees its conversion slot and deletes the session's folder.</summary>
    public void Close(Session session)
    {
        lock (_gate)
        {
            if (session.Closed)
                return;
            session.Closed = true;
        }
        _sessions.TryRemove(session.Id, out _);
        try
        {
            if (session.Ffmpeg is { HasExited: false } ffmpeg)
            {
                ffmpeg.Kill(entireProcessTree: true);
                ffmpeg.WaitForExit(5000);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
        }
        session.Ffmpeg?.Dispose();
        ReleaseSlot(session);
        TryDelete(session.Folder);
    }

    private void ReleaseSlot(Session session)
    {
        lock (_gate)
        {
            if (!session.HoldsSlot)
                return;
            session.HoldsSlot = false;
        }
        _playback.Leave(session.Away);
    }

    private static void TryDelete(string folder)
    {
        for (int i = 0; i < 5; i++)
        {
            try
            {
                if (Directory.Exists(folder))
                    Directory.Delete(folder, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(100); // ffmpeg's handles close just after it is killed
            }
        }
    }

    public void Dispose()
    {
        _sweep.Dispose();
        foreach (Session session in _sessions.Values.ToList())
            Close(session);
    }
}

/// <summary>
/// Keeps the PC from going to sleep while something is streaming (the display may still turn off). Streams call
/// <see cref="Touch"/> as they send; every 30 s, if something was sent in the last 90 s, Windows' idle timer is reset.
/// </summary>
public sealed class TvKeepAwake : IDisposable
{
    private const uint EsSystemRequired = 0x00000001;
    private readonly Timer _timer;
    private long _lastTouchTicks;

    public TvKeepAwake() => _timer = new Timer(_ => Tick(), null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));

    /// <summary>Something was just streamed.</summary>
    public void Touch() => Interlocked.Exchange(ref _lastTouchTicks, DateTime.UtcNow.Ticks);

    /// <summary>True when something was streamed in the last 90 s.</summary>
    public bool Active => DateTime.UtcNow.Ticks - Interlocked.Read(ref _lastTouchTicks) < TimeSpan.FromSeconds(90).Ticks;

    private void Tick()
    {
        if (Active && OperatingSystem.IsWindows())
            SetThreadExecutionState(EsSystemRequired); // without ES_CONTINUOUS: resets the idle timer once
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);

    public void Dispose() => _timer.Dispose();
}
