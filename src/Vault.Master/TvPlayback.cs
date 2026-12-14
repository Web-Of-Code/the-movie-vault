using System.Collections.Concurrent;
using Vault.Core;
using Vault.Core.Probe;

namespace Vault.Master;

/// <summary>What a TV says it can decode (sent by Vault TV with each plan request), as ffprobe codec names.</summary>
public sealed class TvCaps
{
    public HashSet<string> Video { get; } = new(StringComparer.Ordinal);
    public HashSet<string> Audio { get; } = new(StringComparer.Ordinal);

    /// <summary>The TV decodes 10-bit HEVC (HEVC Main 10).</summary>
    public bool Hevc10 { get; private set; }

    /// <summary>
    /// The file types played as they are (".mp4", ...), when the caps name them (browsers). Null: the TV's own list
    /// (MKV, MP4, M4V, WebM, TS, M2TS, MOV).
    /// </summary>
    public HashSet<string>? Containers { get; private set; }

    /// <summary>The client wants converted streams as HLS (browsers), not MPEG-TS over plain HTTP.</summary>
    public bool Hls { get; private set; }

    /// <summary>
    /// The client picks the audio track itself (the master in client mode, with LibVLC), so a file whose wanted track is
    /// not the first still plays as it is.
    /// </summary>
    public bool SwitchesTracks { get; private set; }

    /// <summary>The client decodes uncompressed PCM audio (any "pcm_..." codec).</summary>
    public bool Pcm { get; private set; }

    /// <summary>
    /// The client takes a repackaged file as one MP4 (<see cref="TvPlayMode.File"/>, phase 128): Vault Mobile sends
    /// "file" with "mp4".
    /// </summary>
    public bool File { get; private set; }

    /// <summary>True when the client decodes this audio codec.</summary>
    public bool DecodesAudio(string codec) => Audio.Contains(codec) || (Pcm && codec.StartsWith("pcm_", StringComparison.Ordinal));

    /// <summary>Everything the master in client mode plays with LibVLC (every codec, the common file types, its own track switching).</summary>
    public const string Computer = "avc,hevc,hevc10,vp8,vp9,av1,mpeg1,mpeg2,mpeg4,vc1,aac,mp3,mp2,ac3,eac3,dts,truehd,opus,vorbis,flac,alac,wma,pcm," +
                                   "mkv,mp4,webm,mov,ts,avi,wmv,mpg,tracks";

    /// <summary>
    /// "avc,hevc,hevc10,vp9,aac,mp3,ac3" (the TV's own tokens). Unknown tokens are ignored. Empty or missing caps mean
    /// a cautious TV: H.264 with AAC or MP3 only. Browsers add the containers they play ("mp4", "webm", "mkv", "mov",
    /// "ts") and "hls" (converted streams as HLS).
    /// </summary>
    public static TvCaps Parse(string? text)
    {
        var caps = new TvCaps();
        string[] tokens = (text ?? "").ToLowerInvariant().Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0)
            tokens = ["avc", "aac", "mp3"];
        foreach (string t in tokens)
        {
            switch (t)
            {
                case "avc": caps.Video.Add("h264"); break;
                case "hevc": caps.Video.Add("hevc"); break;
                case "hevc10": caps.Video.Add("hevc"); caps.Hevc10 = true; break;
                case "vp8": caps.Video.Add("vp8"); break;
                case "vp9": caps.Video.Add("vp9"); break;
                case "av1": caps.Video.Add("av1"); break;
                case "mpeg2": caps.Video.Add("mpeg2video"); break;
                case "mpeg4": caps.Video.Add("mpeg4"); break;
                case "mpeg1": caps.Video.Add("mpeg1video"); break;
                case "vc1": caps.Video.UnionWith(["vc1", "wmv3"]); break;
                case "mp2": caps.Audio.Add("mp2"); break;
                case "alac": caps.Audio.Add("alac"); break;
                case "wma": caps.Audio.UnionWith(["wmav2", "wmapro"]); break;
                case "pcm": caps.Pcm = true; break;
                case "aac": caps.Audio.Add("aac"); break;
                case "mp3": caps.Audio.Add("mp3"); break;
                case "ac3": caps.Audio.Add("ac3"); break;
                case "eac3": caps.Audio.Add("eac3"); break;
                case "dts": caps.Audio.Add("dts"); break;
                case "truehd": caps.Audio.Add("truehd"); break;
                case "opus": caps.Audio.Add("opus"); break;
                case "vorbis": caps.Audio.Add("vorbis"); break;
                case "flac": caps.Audio.Add("flac"); break;
                case "mp4": caps.AddContainers(".mp4", ".m4v"); break;
                case "webm": caps.AddContainers(".webm"); break;
                case "mkv": caps.AddContainers(".mkv"); break;
                case "mov": caps.AddContainers(".mov"); break;
                case "ts": caps.AddContainers(".ts", ".m2ts"); break;
                case "avi": caps.AddContainers(".avi"); break;
                case "wmv": caps.AddContainers(".wmv"); break;
                case "mpg": caps.AddContainers(".mpg", ".mpeg"); break;
                case "hls": caps.Hls = true; break;
                case "file": caps.File = true; break;
                case "tracks": caps.SwitchesTracks = true; break;
            }
        }
        return caps;
    }

    private void AddContainers(params string[] extensions)
    {
        Containers ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Containers.UnionWith(extensions);
    }
}

/// <summary>How the TV should play one file.</summary>
public enum TvPlayMode
{
    /// <summary>The file as it is (the TV seeks with HTTP ranges).</summary>
    Direct,
    /// <summary>The video copied, the audio converted to AAC, in MPEG-TS (seeking restarts the stream at a time).</summary>
    Remux,
    /// <summary>Video and audio converted (H.264 and AAC), in MPEG-TS. Heavy for the PC.</summary>
    Transcode,
    /// <summary>
    /// The video copied into one finished MP4 (the audio copied, or converted to AAC), served with HTTP ranges and
    /// seeked like a direct file (phase 128: browsers that play the video codec but not the file type).
    /// </summary>
    File,
}

public sealed record TvAudioTrack(int Index, string Label, string Codec, bool Playable);

/// <summary>A subtitle track a browser can show (text subtitles, served as WebVTT).</summary>
public sealed record TvSubtitleTrack(int Index, string Label, string? Language);

public sealed record TvPlan(TvPlayMode Mode, string Reason, long DurationMs, int VideoIndex, int AudioIndex, IReadOnlyList<TvAudioTrack> Audio,
    IReadOnlyList<TvSubtitleTrack>? Subtitles = null, string? VideoCodec = null, int MaxKbps = 0);

/// <summary>
/// Decides, per file and per TV, whether the TV can play a file as it is, and otherwise how the master converts it on
/// the fly with ffmpeg (docs/tv-api.md, "Playback plan"). ffprobe results are cached per file (path, size, time).
/// </summary>
public sealed class TvPlayback(string? ffmpeg, string? ffprobe, int maxHeight = TvPlayback.DefaultMaxHeight)
{
    public const int MaxConversions = 3;
    public const int DefaultMaxHeight = 1080;

    /// <summary>At most two conversions for devices away from home at once (the PC's CPU and the home upload).</summary>
    public const int MaxAwayConversions = 2;

    /// <summary>The most an away stream may use (phase 106: 1080p at 8 Mbit/s; the home upload is 25 Mbit/s).</summary>
    public const int MaxAwayKbps = 8000;

    /// <summary>The audio of a converted stream (AAC stereo), taken off the cap before the video gets the rest.</summary>
    public const int AudioKbps = 192;

    private readonly ConcurrentDictionary<string, ProbeResult> _probes = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _conversions = new(MaxConversions, MaxConversions);
    private readonly SemaphoreSlim _awayConversions = new(MaxAwayConversions, MaxAwayConversions);

    public string? Ffmpeg { get; } = ffmpeg;
    public string? Ffprobe { get; } = ffprobe;

    /// <summary>No file taller than this is sent as it is: it is converted to this height (master.json "maxHeight").</summary>
    public int MaxHeight { get; } = maxHeight > 0 ? maxHeight : DefaultMaxHeight;

    /// <summary>ffmpeg and ffprobe from the master's Tools folder, else from PATH.</summary>
    public static TvPlayback ForMaster(MasterPaths paths, int maxHeight = DefaultMaxHeight)
    {
        var tools = new VaultPaths(paths.Root);
        return new TvPlayback(ToolLocator.Find("ffmpeg", tools), ToolLocator.Find("ffprobe", tools), maxHeight);
    }

    /// <summary>What this ffmpeg can do, checked once (Intel Quick Sync H.264, and -readrate).</summary>
    public sealed record FfmpegFeatures(bool Qsv, bool ReadRate);

    private Task<FfmpegFeatures>? _features;

    /// <summary>
    /// Checks once, with two tiny test runs, whether ffmpeg can encode H.264 on the Intel graphics chip (h264_qsv: the
    /// encoder must be built in and the chip must be there) and knows -readrate (ffmpeg 6.1 or later).
    /// </summary>
    public Task<FfmpegFeatures> FeaturesAsync() => _features ??= Task.Run(async () =>
    {
        if (Ffmpeg is null)
            return new FfmpegFeatures(false, false);
        bool qsv = await RunsAsync(["-f", "lavfi", "-i", "color=black:s=256x144:d=0.2", "-c:v", "h264_qsv", "-f", "null", "-"]);
        bool readRate = await RunsAsync(["-readrate", "8", "-readrate_initial_burst", "30", "-f", "lavfi", "-i", "color=black:s=64x64:d=0.1", "-f", "null", "-"]);
        return new FfmpegFeatures(qsv, readRate);
    });

    private async Task<bool> RunsAsync(string[] args)
    {
        try
        {
            var info = new System.Diagnostics.ProcessStartInfo(Ffmpeg!)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (string a in new[] { "-hide_banner", "-loglevel", "error", "-nostdin" }.Concat(args))
                info.ArgumentList.Add(a);
            using var process = System.Diagnostics.Process.Start(info);
            if (process is null)
                return false;
            _ = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                return false;
            }
            return process.ExitCode == 0;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            return false;
        }
    }

    public async Task<ProbeResult> ProbeAsync(string path, CancellationToken ct)
    {
        var info = new FileInfo(path);
        string key = $"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
        if (_probes.TryGetValue(key, out ProbeResult? known))
            return known;
        if (Ffprobe is null)
            throw new InvalidOperationException("ffprobe was not found (the master's Tools folder or PATH).");
        ProbeResult probe = await MediaProbe.ProbeAsync(Ffprobe, path, ct);
        _probes[key] = probe;
        return probe;
    }

    private static readonly HashSet<string> DirectContainers = new(StringComparer.OrdinalIgnoreCase) { ".mkv", ".mp4", ".m4v", ".webm", ".ts", ".m2ts", ".mov" };

    /// <summary>
    /// The plan for one file on one TV. <paramref name="audioIndex"/> picks an audio stream (ffprobe index); otherwise
    /// the default track, else the first English one, else the first.
    /// </summary>
    /// <param name="maxHeight">A taller video is always converted to this height (0: no limit).</param>
    /// <param name="maxKbps">
    /// The most the stream may use (away from home, phase 106; 0: no limit). A file whose average bitrate
    /// (<paramref name="fileKbps"/>) is above it is converted to H.264 under it, at <see cref="HeightForKbps"/>.
    /// </param>
    public static TvPlan Plan(ProbeResult probe, TvCaps caps, string extension, int? audioIndex = null, bool canConvert = true, bool force = false,
        int maxHeight = 0, int maxKbps = 0, int fileKbps = 0)
    {
        ProbedStream? video = probe.Streams.FirstOrDefault(s => s.Type == "video");
        var audios = probe.Streams.Where(s => s.Type == "audio").ToList();
        ProbedStream? audio = audios.FirstOrDefault(a => a.Index == audioIndex)
                              ?? audios.FirstOrDefault(a => a.IsDefault)
                              ?? audios.FirstOrDefault(a => a.Language is "eng" or "en")
                              ?? audios.FirstOrDefault();
        long durationMs = (long)Math.Round(probe.DurationSeconds * 1000);
        var tracks = audios.Select((a, i) => new TvAudioTrack(a.Index, Label(a, i), a.Codec, caps.DecodesAudio(a.Codec))).ToList();
        var subtitles = probe.Streams.Where(s => s.Type == "subtitle" && TextSubtitles.Contains(s.Codec))
            .Select((s, i) => new TvSubtitleTrack(s.Index, SubtitleLabel(s, i), s.Language is "und" ? null : s.Language)).ToList();

        bool tooTall = maxHeight > 0 && video?.Height > maxHeight;
        bool videoOk = video is null || (VideoOk(video, caps) && !tooTall);
        bool audioOk = audio is null || caps.DecodesAudio(audio.Codec);
        bool containerOk = (caps.Containers ?? DirectContainers).Contains(extension);
        // A file whose first audio track is the one wanted can be played as it is; another track needs a remux
        // (a TV player cannot be trusted to switch to it on its own).
        bool firstAudio = audio is null || audio.Index == audios[0].Index || caps.SwitchesTracks;
        int v = video?.Index ?? -1, a = audio?.Index ?? -1;
        string? codec = video?.Codec;
        // Away (a cap given), every conversion of the video stays under the cap.
        TvPlan Make(TvPlayMode mode, string reason) => new(mode, reason, durationMs, v, a, tracks, subtitles, codec,
            mode == TvPlayMode.Transcode && maxKbps > 0 ? maxKbps : 0);

        if (canConvert && maxKbps > 0 && video is not null && fileKbps > maxKbps)
        {
            int height = HeightForKbps(maxKbps, maxHeight);
            return Make(TvPlayMode.Transcode, $"{Mbit(fileKbps)} Mbit/s file converted to {height}p at {Mbit(maxKbps)} Mbit/s");
        }
        if (force && canConvert && videoOk)
            return Make(TvPlayMode.Remux, "the TV could not play it as it is");
        if (videoOk && audioOk && containerOk && firstAudio)
            return Make(TvPlayMode.Direct, "plays as it is");
        if (!canConvert)
            return Make(TvPlayMode.Direct, "cannot convert (no ffmpeg); trying as it is");
        if (tooTall)
            return Make(TvPlayMode.Transcode, $"{HeightName(video!.Height!.Value)} video converted to {maxHeight}p H.264" + (audioOk ? "" : $", {Name(audio!)} audio to AAC"));
        if (!videoOk)
            return Make(TvPlayMode.Transcode, $"{Name(video!)} video converted to H.264" + (audioOk ? "" : $", {Name(audio!)} audio to AAC"));
        // A browser that plays the video: one finished MP4, seeked like a file (an HLS copy stuttered in Edge on the Xbox).
        if (caps.File && caps.Containers?.Contains(".mp4") == true && video is not null)
        {
            string what = !containerOk ? $"{extension.TrimStart('.').ToUpperInvariant()} file repackaged as MP4"
                : !audioOk ? "repackaged as MP4"
                : "audio track switched (MP4)";
            return Make(TvPlayMode.File, what + (audioOk ? "" : $", {Name(audio!)} audio to AAC"));
        }
        string reason = !audioOk ? $"{Name(audio!)} audio converted to AAC"
            : !containerOk ? $"{extension.TrimStart('.').ToUpperInvariant()} file repackaged"
            : "audio track switched";
        return Make(TvPlayMode.Remux, reason);
    }

    /// <summary>Subtitle codecs that are text, so ffmpeg can turn them into WebVTT (picture subtitles cannot).</summary>
    public static readonly HashSet<string> TextSubtitles = new(StringComparer.Ordinal) { "subrip", "srt", "ass", "ssa", "webvtt", "mov_text", "text" };

    /// <summary>
    /// The height a capped stream is converted to: 720p up to 5 Mbit/s (the phone's 4), else 1080p; never above
    /// <paramref name="maxHeight"/> (when given).
    /// </summary>
    public static int HeightForKbps(int kbps, int maxHeight = 0)
    {
        int height = kbps <= 5000 ? 720 : 1080;
        return maxHeight > 0 ? Math.Min(height, maxHeight) : height;
    }

    /// <summary>The video bitrate of a capped stream: the cap less the audio, 300 kbit/s at least.</summary>
    public static int VideoKbps(int maxKbps) => Math.Max(300, maxKbps - AudioKbps);

    private static string Mbit(int kbps) => (kbps / 1000.0).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);

    private static string HeightName(int height) => height >= 2000 ? "4K" : $"{height}p";

    private static string SubtitleLabel(ProbedStream s, int i)
    {
        string lang = LanguageName(s.Language) ?? $"Subtitles {i + 1}";
        return s.Title is { Length: > 0 } title && !title.Equals(lang, StringComparison.OrdinalIgnoreCase) ? $"{lang} · {title}" : lang;
    }

    private static string? LanguageName(string? code) => code is { Length: > 0 } l && l != "und"
        ? System.Globalization.CultureInfo.GetCultures(System.Globalization.CultureTypes.NeutralCultures)
              .FirstOrDefault(c => c.ThreeLetterISOLanguageName == l || c.TwoLetterISOLanguageName == l)?.EnglishName ?? l
        : null;

    private static bool VideoOk(ProbedStream video, TvCaps caps)
    {
        if (!caps.Video.Contains(video.Codec))
            return false;
        // 10-bit HEVC needs a Main 10 decoder.
        return !(video.Codec == "hevc" && (video.Profile ?? "").Contains("10", StringComparison.Ordinal) && !caps.Hevc10);
    }

    private static string Name(ProbedStream s) => s.Codec switch
    {
        "ac3" => "AC-3",
        "eac3" => "E-AC-3",
        "dts" => "DTS",
        "truehd" => "TrueHD",
        "hevc" => "HEVC",
        "h264" => "H.264",
        _ => s.Codec.ToUpperInvariant(),
    };

    private static string Label(ProbedStream a, int i)
    {
        string lang = LanguageName(a.Language) ?? $"Track {i + 1}";
        string ch = a.Channels switch { 1 => "mono", 2 => "stereo", 6 => "5.1", 8 => "7.1", { } n => $"{n} ch", _ => "" };
        return string.Join(" · ", new[] { lang, Name(a), ch }.Where(x => x.Length > 0));
    }

    /// <summary>
    /// The ffmpeg arguments for a converted stream: from <paramref name="startSeconds"/>, one video and one audio
    /// stream, AAC stereo audio, H.264 video when <paramref name="transcodeVideo"/> (fitted inside
    /// <paramref name="maxHeight"/>p, 16:9 wide at most; on the Intel graphics chip with <paramref name="qsv"/>), MPEG-TS
    /// on stdout.
    /// </summary>
    public static List<string> FfmpegArguments(string input, double startSeconds, int videoIndex, int audioIndex, bool transcodeVideo, bool copyAudio,
        int maxHeight = DefaultMaxHeight, bool qsv = false, int videoKbps = 0)
    {
        List<string> args = InputArguments(input, startSeconds, videoIndex, audioIndex, transcodeVideo, qsv, readRate: false);
        args.AddRange(CodecArguments(transcodeVideo, copyAudio, maxHeight, qsv, videoKbps));
        args.AddRange(["-sn", "-dn", "-max_muxing_queue_size", "1024", "-f", "mpegts", "-muxdelay", "0", "pipe:1"]);
        return args;
    }

    /// <summary>
    /// Keyframes for a converted HLS video: at 0, 1, 2 and 3 s, then every 4 s (phase 122). With "-hls_time 1" the first
    /// four segments are one second each, so the playlist and the picture come after one second of video, not four; the
    /// rest are four seconds (no other keyframes: see <see cref="CodecArguments"/>).
    /// </summary>
    public const string HlsKeyFrames = "expr:gte(t,if(lt(n_forced,4),n_forced,(n_forced-3)*4))";

    /// <summary>
    /// The ffmpeg arguments for a converted stream as HLS (browsers): the same choices as <see cref="FfmpegArguments"/>,
    /// written as fMP4 segments of about four seconds and an EVENT playlist (index.m3u8) that grows as ffmpeg goes. A
    /// converted video starts with four one-second segments (<see cref="HlsKeyFrames"/>; ffmpeg's "-hls_init_time" does
    /// nothing in an EVENT playlist). A copied video is cut only at the file's own keyframes, so it keeps "-hls_time 4". The
    /// names are relative: run ffmpeg in the session's folder (ffmpeg writes init.mp4 in its working folder, and would
    /// put a full path into the playlist). <paramref name="readRate"/> keeps a copy from running far ahead of the viewer (it
    /// would fill the disk with a whole film).
    /// </summary>
    public static List<string> HlsArguments(string input, double startSeconds, int videoIndex, int audioIndex, bool transcodeVideo, bool copyAudio,
        string? videoCodec, int maxHeight = DefaultMaxHeight, bool qsv = false, bool readRate = false, int videoKbps = 0)
    {
        List<string> args = InputArguments(input, startSeconds, videoIndex, audioIndex, transcodeVideo, qsv, readRate);
        args.AddRange(CodecArguments(transcodeVideo, copyAudio, maxHeight, qsv, videoKbps, hls: true));
        if (transcodeVideo)
            args.AddRange(["-force_key_frames", HlsKeyFrames]);
        else if (videoCodec == "hevc")
            args.AddRange(["-tag:v", "hvc1"]); // Safari plays HEVC in fMP4 only with this tag
        args.AddRange(["-sn", "-dn", "-max_muxing_queue_size", "1024", "-f", "hls", "-hls_time", transcodeVideo ? "1" : "4", "-hls_list_size", "0",
            "-hls_playlist_type", "event", "-hls_segment_type", "fmp4", "-hls_fmp4_init_filename", "init.mp4",
            "-hls_flags", "independent_segments+temp_file",
            "-hls_segment_filename", "seg%05d.m4s", "index.m3u8"]);
        return args;
    }

    /// <summary>The ffmpeg arguments that turn one text subtitle track into WebVTT on stdout.</summary>
    public static List<string> WebVttArguments(string input, int subtitleIndex) =>
        ["-hide_banner", "-loglevel", "error", "-nostdin", "-i", input, "-map", $"0:{subtitleIndex}", "-c:s", "webvtt", "-f", "webvtt", "pipe:1"];

    /// <summary>
    /// The ffmpeg arguments for one finished MP4 (<see cref="TvPlayMode.File"/>): the video copied (tagged hvc1 for
    /// HEVC), one audio track copied or converted to AAC stereo (the fast coder: it is the slow part), the index at the
    /// front (+faststart) so a browser opens and seeks it like any MP4, and progress lines on stdout. Not fragmented:
    /// Chromium reads every fragment of a growing fragmented MP4 before it starts (measured, phase 128). Full speed (no
    /// -readrate): the viewer waits for it.
    /// </summary>
    public static List<string> Mp4Arguments(string input, int videoIndex, int audioIndex, bool copyAudio, string? videoCodec, string output)
    {
        List<string> args = InputArguments(input, 0, videoIndex, audioIndex, transcodeVideo: false, qsv: false, readRate: false);
        args.AddRange(["-c:v", "copy"]);
        if (videoCodec == "hevc")
            args.AddRange(["-tag:v", "hvc1"]);
        args.AddRange(copyAudio ? ["-c:a", "copy"] : ["-c:a", "aac", "-aac_coder", "fast", "-b:a", "192k", "-ac", "2"]);
        args.AddRange(["-sn", "-dn", "-map_chapters", "-1", "-max_muxing_queue_size", "4096", "-movflags", "+faststart",
            "-progress", "pipe:1", "-nostats", "-f", "mp4", "-y", output]);
        return args;
    }

    private static List<string> InputArguments(string input, double startSeconds, int videoIndex, int audioIndex, bool transcodeVideo, bool qsv, bool readRate)
    {
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-nostdin" };
        if (transcodeVideo && qsv)
            args.AddRange(["-hwaccel", "auto"]); // decode on the graphics chip where it can (4K HEVC), else on the CPU
        if (readRate)
            args.AddRange(["-readrate", "8", "-readrate_initial_burst", "60"]);
        if (startSeconds > 0)
            args.AddRange(["-ss", startSeconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)]);
        args.AddRange(["-i", input]);
        if (videoIndex >= 0)
            args.AddRange(["-map", $"0:{videoIndex}"]);
        if (audioIndex >= 0)
            args.AddRange(["-map", $"0:{audioIndex}"]);
        return args;
    }

    /// <param name="videoKbps">A bitrate cap for converted video (away streams; 0: quality-based, no cap).</param>
    /// <param name="hls">
    /// For HLS: keyframes only where <see cref="HlsKeyFrames"/> puts them (a long GOP and, with libx264, no scene-cut
    /// keyframes; with h264_qsv the forced ones made IDR frames, which the segmenter cuts at), because with "-hls_time 1"
    /// every keyframe a second or more after the last cut starts a new segment.
    /// </param>
    private static List<string> CodecArguments(bool transcodeVideo, bool copyAudio, int maxHeight, bool qsv, int videoKbps = 0, bool hls = false)
    {
        var args = new List<string>();
        if (transcodeVideo)
        {
            string gop = hls ? "600" : "48";
            int maxWidth = (maxHeight * 16 / 9 + 1) / 2 * 2;
            string scale = $"scale='min({maxWidth},iw)':'min({maxHeight},ih)':force_original_aspect_ratio=decrease:force_divisible_by=2";
            string cap = $"{videoKbps}k", buffer = $"{videoKbps * 2}k";
            if (qsv && videoKbps > 0)
                args.AddRange(["-vf", scale + ",format=nv12", "-c:v", "h264_qsv", "-preset", "veryfast", "-b:v", $"{videoKbps * 4 / 5}k",
                    "-maxrate", cap, "-bufsize", buffer, "-look_ahead", "0", "-g", gop]);
            else if (qsv)
                args.AddRange(["-vf", scale + ",format=nv12", "-c:v", "h264_qsv", "-preset", "veryfast", "-global_quality", "23", "-look_ahead", "0", "-g", gop]);
            else if (videoKbps > 0)
                args.AddRange(["-vf", scale, "-c:v", "libx264", "-preset", "veryfast", "-crf", "21", "-maxrate", cap, "-bufsize", buffer,
                    "-pix_fmt", "yuv420p", "-g", gop]);
            else
                args.AddRange(["-vf", scale, "-c:v", "libx264", "-preset", "veryfast", "-crf", "21", "-pix_fmt", "yuv420p", "-g", gop]);
            if (hls)
                args.AddRange(qsv ? ["-forced_idr", "1"] : ["-sc_threshold", "0"]); // h264_qsv: forced keyframes are plain I-frames without it
        }
        else
        {
            args.AddRange(["-c:v", "copy"]);
        }
        if (copyAudio)
            args.AddRange(["-c:a", "copy"]);
        else
            args.AddRange(["-c:a", "aac", "-b:a", "192k", "-ac", "2"]);
        return args;
    }

    /// <summary>
    /// Takes a conversion slot (false when the PC is already converting the most it should). An
    /// <paramref name="away"/> conversion also takes one of the <see cref="MaxAwayConversions"/> away slots.
    /// </summary>
    public bool TryEnter(bool away = false)
    {
        if (away && !_awayConversions.Wait(0))
            return false;
        if (_conversions.Wait(0))
            return true;
        if (away)
            _awayConversions.Release();
        return false;
    }

    public void Leave(bool away = false)
    {
        _conversions.Release();
        if (away)
            _awayConversions.Release();
    }
}
