using System.Diagnostics;
using System.Text.Json;

namespace Vault.Core.Probe;

public enum StreamSupport
{
    /// <summary>Windows plays it out of the box.</summary>
    Native,
    /// <summary>Windows plays it once a free Microsoft Store codec extension is installed (HEVC, AV1, ...).</summary>
    NeedsExtension,
    /// <summary>The Windows media stack cannot play it; a LibVLC engine would be needed.</summary>
    Unsupported,
    /// <summary>Not sure; test on the real machine.</summary>
    Unknown,
}

/// <summary>One stream of a file. <see cref="Height"/> is set for video, <see cref="Title"/> when the file names the track.</summary>
public sealed record ProbedStream(int Index, string Type, string Codec, string? Profile, string? Language, int? Channels, bool IsDefault, StreamSupport Support,
    int? Height = null, string? Title = null);

public sealed record ProbeResult(string Path, double DurationSeconds, IReadOnlyList<ProbedStream> Streams)
{
    public IEnumerable<ProbedStream> Problems => Streams.Where(s => s.Support is StreamSupport.Unsupported or StreamSupport.NeedsExtension or StreamSupport.Unknown);
}

/// <summary>
/// Reads a file's streams with ffprobe and judges whether the Windows media stack (the first playback engine)
/// can play each one. This decides whether Phase 3 needs a LibVLC engine.
/// </summary>
public static class MediaProbe
{
    // Codec names as ffprobe reports them.
    private static readonly HashSet<string> NativeVideo = ["h264", "mpeg4", "vc1", "wmv3", "mjpeg", "vp8", "vp9", "mpeg2video", "mpeg1video"];
    private static readonly HashSet<string> ExtensionVideo = ["hevc", "av1"];
    private static readonly HashSet<string> NativeAudio = ["aac", "mp3", "mp2", "ac3", "eac3", "flac", "alac", "opus", "vorbis", "wmav2", "wmapro"];
    private static readonly HashSet<string> UnsupportedAudio = ["dts", "truehd", "mlp"];
    private static readonly HashSet<string> NativeSubtitles = ["subrip", "srt", "ass", "ssa", "webvtt", "mov_text"];
    private static readonly HashSet<string> ImageSubtitles = ["hdmv_pgs_subtitle", "dvd_subtitle", "dvb_subtitle"];

    /// <summary>ffprobe from the vault's Tools folder, else from PATH, else null.</summary>
    public static string? FindFfprobe(VaultPaths? paths = null) => ToolLocator.Find("ffprobe", paths);

    public static async Task<ProbeResult> ProbeAsync(string ffprobePath, string mediaPath, CancellationToken ct = default)
    {
        var start = new ProcessStartInfo(ffprobePath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (string arg in new[] { "-v", "error", "-show_streams", "-show_format", "-of", "json", mediaPath })
            start.ArgumentList.Add(arg);

        using Process process = Process.Start(start) ?? throw new InvalidOperationException("ffprobe did not start.");
        Task<string> stdout = process.StandardOutput.ReadToEndAsync(ct);
        Task<string> stderr = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"ffprobe failed on {mediaPath}: {(await stderr).Trim()}");
        return Parse(mediaPath, await stdout);
    }

    public static ProbeResult Parse(string mediaPath, string ffprobeJson)
    {
        using JsonDocument document = JsonDocument.Parse(ffprobeJson);
        JsonElement root = document.RootElement;

        double duration = 0;
        if (root.TryGetProperty("format", out JsonElement format)
            && format.TryGetProperty("duration", out JsonElement d)
            && double.TryParse(d.GetString(), System.Globalization.CultureInfo.InvariantCulture, out double parsed))
            duration = parsed;

        var streams = new List<ProbedStream>();
        if (root.TryGetProperty("streams", out JsonElement list))
        {
            foreach (JsonElement s in list.EnumerateArray())
            {
                string type = s.TryGetProperty("codec_type", out JsonElement t) ? t.GetString() ?? "" : "";
                if (type is not ("video" or "audio" or "subtitle"))
                    continue;
                string codec = s.TryGetProperty("codec_name", out JsonElement c) ? c.GetString() ?? "" : "";
                // Cover art inside MKV/MP4 shows up as a one-frame "video" stream; it is not the movie.
                bool attachedPic = s.TryGetProperty("disposition", out JsonElement disposition)
                    && disposition.TryGetProperty("attached_pic", out JsonElement pic) && pic.GetInt32() == 1;
                if (attachedPic)
                    continue;

                streams.Add(new ProbedStream(
                    s.GetProperty("index").GetInt32(),
                    type,
                    codec,
                    s.TryGetProperty("profile", out JsonElement p) ? p.GetString() : null,
                    s.TryGetProperty("tags", out JsonElement tags) && tags.TryGetProperty("language", out JsonElement lang) ? lang.GetString() : null,
                    s.TryGetProperty("channels", out JsonElement ch) ? ch.GetInt32() : null,
                    disposition.ValueKind == JsonValueKind.Object && disposition.TryGetProperty("default", out JsonElement def) && def.GetInt32() == 1,
                    Judge(type, codec),
                    s.TryGetProperty("height", out JsonElement h) && h.ValueKind == JsonValueKind.Number ? h.GetInt32() : null,
                    tags.ValueKind == JsonValueKind.Object && tags.TryGetProperty("title", out JsonElement title) ? title.GetString() : null));
            }
        }
        return new ProbeResult(mediaPath, duration, streams);
    }

    public static StreamSupport Judge(string type, string codec) => type switch
    {
        "video" when NativeVideo.Contains(codec) => StreamSupport.Native,
        "video" when ExtensionVideo.Contains(codec) => StreamSupport.NeedsExtension,
        "audio" when NativeAudio.Contains(codec) || codec.StartsWith("pcm_", StringComparison.Ordinal) => StreamSupport.Native,
        "audio" when UnsupportedAudio.Contains(codec) => StreamSupport.Unsupported,
        "subtitle" when NativeSubtitles.Contains(codec) => StreamSupport.Native,
        // Windows exposes image subtitles inside MKV on recent builds, but support is patchy. Test on the real files.
        "subtitle" when ImageSubtitles.Contains(codec) => StreamSupport.Unknown,
        _ => StreamSupport.Unknown,
    };
}

public static class ToolLocator
{
    /// <summary>
    /// Finds a command-line tool: first in the vault's Tools folder (the portable copy), then on PATH.
    /// </summary>
    public static string? Find(string name, VaultPaths? paths = null)
    {
        string exe = OperatingSystem.IsWindows() ? name + ".exe" : name;
        if (paths is not null)
        {
            string bundled = Path.Combine(paths.ToolsDir, exe);
            if (File.Exists(bundled))
                return bundled;
        }
        foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                string candidate = Path.Combine(dir.Trim('"'), exe);
                if (File.Exists(candidate))
                    return candidate;
            }
            catch (ArgumentException)
            {
                // A malformed PATH entry; skip it.
            }
        }
        return null;
    }
}
