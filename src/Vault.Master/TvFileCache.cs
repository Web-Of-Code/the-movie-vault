using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Vault.Master;

/// <summary>
/// One finished MP4 per device for browsers (<see cref="TvPlayMode.File"/>, phase 128): ffmpeg copies the video of an
/// MKV (or another file type the browser cannot open) into a temp MP4, and the browser plays and seeks it with HTTP
/// ranges like a direct file. Nothing is kept once it is not watched (owner, 2026-12-11): a device has at most one MP4;
/// it is deleted when the player closes (<see cref="Close(string)"/>), when the device starts another title or stream,
/// and when nobody has asked for it for <see cref="IdleTimeout"/>. The folder is emptied when the master starts and
/// when it exits. The MP4's URL holds a random id instead of the token, like an HLS session's.
/// </summary>
public sealed class TvFileCache : IDisposable
{
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(15);

    /// <summary>Room left on the temp drive beyond the MP4 itself.</summary>
    public const long SpareBytes = 1L << 30;

    private readonly TvPlayback _playback;
    private readonly ConcurrentDictionary<string, Entry> _byDevice = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private readonly Timer _sweep;

    public TvFileCache(TvPlayback playback, string? root = null)
    {
        _playback = playback;
        Root = root ?? Path.Combine(Path.GetTempPath(), "vault-mp4");
        TryDelete(Root); // leftovers from a master that did not close cleanly
        _sweep = new Timer(_ => Sweep(DateTime.UtcNow), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    }

    /// <summary>The folder the MP4s are made in.</summary>
    public string Root { get; }

    public int Count => _byDevice.Count;

    public enum State { Building, Ready, Failed }

    public sealed class Entry
    {
        public required string Id { get; init; }
        public required string Device { get; init; }
        public required string Key { get; init; }
        public required string FilePath { get; init; }
        public required double DurationSeconds { get; init; }
        public bool Away { get; init; }
        public Process? Ffmpeg { get; set; }
        public State State { get; set; }
        public string? Error { get; set; }

        /// <summary>How far ffmpeg has got, 0 to 1 (0.99 while it moves the index to the front).</summary>
        public double Progress { get; set; }

        public DateTime LastUsedUtc { get; set; } = DateTime.UtcNow;
        public bool HoldsSlot { get; set; }
        public bool Closed { get; set; }
    }

    public enum StartResult { Started, Busy, Failed }

    /// <summary>The MP4's name: the source (path, size, time) and the audio choice.</summary>
    public static string KeyFor(string path, int videoIndex, int audioIndex, bool copyAudio)
    {
        var info = new FileInfo(path);
        string text = $"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}|{videoIndex}|{audioIndex}|{(copyAudio ? "copy" : "aac")}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..32].ToLowerInvariant();
    }

    /// <summary>
    /// The device's MP4 of this file with this audio: the one it has (being made or ready), else a new one (the device's
    /// earlier MP4 is deleted first). Busy when the master already runs the most conversions it should.
    /// </summary>
    public (StartResult Result, Entry? Entry, string? Error) Prepare(string device, string path, int videoIndex, int audioIndex, bool copyAudio,
        string? videoCodec, double durationSeconds, bool away = false)
    {
        if (_playback.Ffmpeg is null)
            return (StartResult.Failed, null, "ffmpeg was not found on the master");
        string key = KeyFor(path, videoIndex, audioIndex, copyAudio);
        Entry? have;
        lock (_gate)
        {
            if (_byDevice.TryGetValue(device, out have) && !have.Closed && have.Key == key && have.State != State.Failed)
            {
                have.LastUsedUtc = DateTime.UtcNow;
                return (StartResult.Started, have, null);
            }
        }
        if (have is { Closed: false, State: State.Failed } && have.Key == key)
        {
            Close(have); // reported once; asking again tries again
            return (StartResult.Failed, null, have.Error);
        }
        Close(device);

        long size = new FileInfo(path).Length;
        try
        {
            Directory.CreateDirectory(Root);
            long free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(Root))!).AvailableFreeSpace;
            if (free < size + SpareBytes)
                return (StartResult.Failed, null,
                    $"not enough free space on the master's {Path.GetPathRoot(Path.GetFullPath(Root))} drive for this file ({size / (1 << 20):N0} MB)");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return (StartResult.Failed, null, ex.Message);
        }
        if (!_playback.TryEnter(away))
            return (StartResult.Busy, null, null);

        string id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var entry = new Entry
        {
            Id = id, Device = device, Key = key, FilePath = Path.Combine(Root, $"{key}-{id[..8]}.mp4"), DurationSeconds = durationSeconds,
            Away = away, HoldsSlot = true, State = State.Building,
        };
        string partial = entry.FilePath + ".part";
        try
        {
            var info = new ProcessStartInfo(_playback.Ffmpeg)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (string arg in TvPlayback.Mp4Arguments(path, videoIndex, audioIndex, copyAudio, videoCodec, partial))
                info.ArgumentList.Add(arg);
            Process ffmpeg = Process.Start(info) ?? throw new InvalidOperationException("ffmpeg did not start");
            entry.Ffmpeg = ffmpeg;
            try
            {
                ffmpeg.PriorityClass = ProcessPriorityClass.BelowNormal;
            }
            catch (InvalidOperationException)
            {
                // Exited at once (a bad file): WatchAsync reports it.
            }
            _byDevice[device] = entry;
            _ = WatchAsync(entry, ffmpeg, partial);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        {
            ReleaseSlot(entry);
            TryDeleteFile(partial);
            return (StartResult.Failed, null, ex.Message);
        }
        return (StartResult.Started, entry, null);
    }

    /// <summary>Reads ffmpeg's progress lines; on exit, the finished MP4 is renamed into place (or the entry fails).</summary>
    private async Task WatchAsync(Entry entry, Process ffmpeg, string partial)
    {
        Task<string> errors = ffmpeg.StandardError.ReadToEndAsync();
        try
        {
            string? line;
            while ((line = await ffmpeg.StandardOutput.ReadLineAsync()) is not null)
            {
                if (line.StartsWith("out_time_us=", StringComparison.Ordinal)
                    && long.TryParse(line.AsSpan(12), NumberStyles.Integer, CultureInfo.InvariantCulture, out long us) && entry.DurationSeconds > 0)
                    entry.Progress = Math.Clamp(us / 1e6 / entry.DurationSeconds, 0, 0.99);
                else if (line == "progress=end")
                    entry.Progress = 0.99;
            }
            await ffmpeg.WaitForExitAsync();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
        {
        }
        string error = "";
        try
        {
            error = (await errors).Trim();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
        {
        }
        ReleaseSlot(entry);
        lock (_gate)
        {
            if (entry.Closed)
            {
                TryDeleteFile(partial);
                return;
            }
            bool ok;
            try
            {
                ok = ffmpeg.ExitCode == 0 && File.Exists(partial);
            }
            catch (InvalidOperationException)
            {
                ok = false;
            }
            if (ok)
            {
                try
                {
                    File.Move(partial, entry.FilePath, overwrite: true);
                    entry.Progress = 1;
                    entry.State = State.Ready;
                    entry.LastUsedUtc = DateTime.UtcNow;
                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    error = ex.Message;
                }
            }
            entry.State = State.Failed;
            entry.Error = "the file could not be repackaged" + (error.Length > 0 ? ": " + error.Split('\n')[^1].Trim() : "");
            TryDeleteFile(partial);
        }
    }

    /// <summary>A live MP4 by its id (and notes it was used), or null.</summary>
    public Entry? Find(string id)
    {
        Entry? entry = _byDevice.Values.FirstOrDefault(e => e.Id == id && !e.Closed);
        if (entry is not null)
            entry.LastUsedUtc = DateTime.UtcNow;
        return entry;
    }

    /// <summary>The device is still watching (a progress report): its MP4 is not idle.</summary>
    public void Touch(string device)
    {
        if (_byDevice.TryGetValue(device, out Entry? entry))
            entry.LastUsedUtc = DateTime.UtcNow;
    }

    /// <summary>Deletes MP4s nobody has asked for in <see cref="IdleTimeout"/>.</summary>
    public void Sweep(DateTime nowUtc)
    {
        foreach (Entry entry in _byDevice.Values.Where(e => nowUtc - e.LastUsedUtc > IdleTimeout).ToList())
            Close(entry);
    }

    /// <summary>Ends the device's MP4 (stops ffmpeg, deletes the file).</summary>
    public void Close(string device)
    {
        if (_byDevice.TryGetValue(device, out Entry? entry))
            Close(entry);
    }

    private void Close(Entry entry)
    {
        lock (_gate)
        {
            if (entry.Closed)
                return;
            entry.Closed = true;
            _byDevice.TryRemove(new KeyValuePair<string, Entry>(entry.Device, entry));
        }
        try
        {
            if (entry.Ffmpeg is { HasExited: false } ffmpeg)
            {
                ffmpeg.Kill(entireProcessTree: true);
                ffmpeg.WaitForExit(5000);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
        }
        ReleaseSlot(entry);
        // A browser reading it holds it open; Windows deletes it once the last handle closes (FileShare.Delete).
        TryDeleteFile(entry.FilePath);
        TryDeleteFile(entry.FilePath + ".part");
    }

    private void ReleaseSlot(Entry entry)
    {
        lock (_gate)
        {
            if (!entry.HoldsSlot)
                return;
            entry.HoldsSlot = false;
        }
        _playback.Leave(entry.Away);
    }

    private static void TryDeleteFile(string path)
    {
        for (int i = 0; i < 5; i++)
        {
            try
            {
                File.Delete(path);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(100); // ffmpeg's handle closes just after it is killed
            }
        }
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
                Thread.Sleep(100);
            }
        }
    }

    public void Dispose()
    {
        _sweep.Dispose();
        foreach (Entry entry in _byDevice.Values.ToList())
            Close(entry);
        TryDelete(Root); // nothing outlives the master
    }
}
