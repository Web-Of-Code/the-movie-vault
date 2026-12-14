using Vault.Core.Probe;
using Vault.Master;

namespace Vault.Tests;

/// <summary>Phase 68: how the TV plays each file (as it is, or converted by the master with ffmpeg).</summary>
public class TvPlaybackTests
{
    private static ProbeResult File(params ProbedStream[] streams) => new("x", 3000.5, streams);

    private static ProbedStream V(int i, string codec, string? profile = null, int? height = 1080) =>
        new(i, "video", codec, profile, null, null, true, StreamSupport.Native, height);

    private static ProbedStream A(int i, string codec, string? lang = "eng", int ch = 2, bool def = false) =>
        new(i, "audio", codec, null, lang, ch, def, StreamSupport.Native);

    private static readonly TvCaps Tcl = TvCaps.Parse("avc,hevc,aac,mp3");

    [Fact]
    public void PlayableFilesGoDirect()
    {
        TvPlan plan = TvPlayback.Plan(File(V(0, "h264"), A(1, "aac")), Tcl, ".mkv");
        Assert.Equal(TvPlayMode.Direct, plan.Mode);
        Assert.Equal(3000500, plan.DurationMs);
        Assert.Equal(1, plan.AudioIndex);
    }

    [Fact]
    public void Ac3AudioIsConvertedUnlessTheTvDecodesIt()
    {
        TvPlan plan = TvPlayback.Plan(File(V(0, "h264"), A(1, "ac3", ch: 6)), Tcl, ".mp4");
        Assert.Equal(TvPlayMode.Remux, plan.Mode);
        Assert.Equal("AC-3 audio converted to AAC", plan.Reason);
        Assert.False(Assert.Single(plan.Audio).Playable);
        Assert.Equal("English · AC-3 · 5.1", plan.Audio[0].Label);

        Assert.Equal(TvPlayMode.Direct, TvPlayback.Plan(File(V(0, "h264"), A(1, "ac3")), TvCaps.Parse("avc,aac,ac3"), ".mp4").Mode);
    }

    [Fact]
    public void VideoTheTvCannotDecodeIsTranscoded()
    {
        TvPlan tenBit = TvPlayback.Plan(File(V(0, "hevc", "Main 10"), A(1, "aac")), Tcl, ".mkv");
        Assert.Equal(TvPlayMode.Transcode, tenBit.Mode);
        Assert.StartsWith("HEVC video converted to H.264", tenBit.Reason);
        Assert.Equal(TvPlayMode.Direct, TvPlayback.Plan(File(V(0, "hevc", "Main 10"), A(1, "aac")), TvCaps.Parse("avc,hevc10,aac"), ".mkv").Mode);

        TvPlan vc1 = TvPlayback.Plan(File(V(0, "vc1"), A(1, "dts")), Tcl, ".mkv");
        Assert.Equal(TvPlayMode.Transcode, vc1.Mode);
        Assert.Equal("VC1 video converted to H.264, DTS audio to AAC", vc1.Reason);
    }

    [Fact]
    public void OtherContainersAndTracksAreRepackaged()
    {
        TvPlan avi = TvPlayback.Plan(File(V(0, "h264"), A(1, "mp3")), Tcl, ".avi");
        Assert.Equal(TvPlayMode.Remux, avi.Mode);
        Assert.Equal("AVI file repackaged", avi.Reason);

        // The default track is the second one: a TV player cannot be trusted to pick it, so the master sends only it.
        TvPlan second = TvPlayback.Plan(File(V(0, "h264"), A(1, "aac", "fre"), A(2, "aac", "eng", def: true)), Tcl, ".mkv");
        Assert.Equal(TvPlayMode.Remux, second.Mode);
        Assert.Equal(2, second.AudioIndex);
        Assert.Equal("audio track switched", second.Reason);

        TvPlan picked = TvPlayback.Plan(File(V(0, "h264"), A(1, "aac", "fre"), A(2, "aac")), Tcl, ".mkv", audioIndex: 1);
        Assert.Equal(TvPlayMode.Direct, picked.Mode);
    }

    [Fact]
    public void ForceConvertsAFileTheTvFailedToPlay()
    {
        TvPlan plan = TvPlayback.Plan(File(V(0, "h264"), A(1, "aac")), Tcl, ".mkv", force: true);
        Assert.Equal(TvPlayMode.Remux, plan.Mode);
        Assert.Equal("the TV could not play it as it is", plan.Reason);
    }

    [Fact]
    public void WithoutFfmpegTheTvTriesTheFileAsItIs()
    {
        TvPlan plan = TvPlayback.Plan(File(V(0, "h264"), A(1, "ac3")), Tcl, ".mkv", canConvert: false);
        Assert.Equal(TvPlayMode.Direct, plan.Mode);
        Assert.Contains("no ffmpeg", plan.Reason);
    }

    [Fact]
    public void CapsParseTheTvsTokensAndDefaultToACautiousTv()
    {
        TvCaps none = TvCaps.Parse(null);
        Assert.Equal(["h264"], none.Video);
        Assert.Equal(["aac", "mp3"], none.Audio.Order());
        TvCaps tv = TvCaps.Parse("AVC, hevc10;eac3 unknown");
        Assert.Contains("hevc", tv.Video);
        Assert.True(tv.Hevc10);
        Assert.Equal(["eac3"], tv.Audio);
    }

    [Fact]
    public void FfmpegArgumentsCopyVideoAndConvertAudioByDefault()
    {
        string args = string.Join(' ', TvPlayback.FfmpegArguments("in.mkv", 125.5, 0, 2, transcodeVideo: false, copyAudio: false));
        Assert.Contains("-ss 125.5 -i in.mkv -map 0:0 -map 0:2", args);
        Assert.Contains("-c:v copy", args);
        Assert.Contains("-c:a aac -b:a 192k -ac 2", args);
        Assert.EndsWith("-f mpegts -muxdelay 0 pipe:1", args);
        string transcode = string.Join(' ', TvPlayback.FfmpegArguments("in.mkv", 0, 0, 1, transcodeVideo: true, copyAudio: true));
        Assert.DoesNotContain("-ss", transcode);
        Assert.Contains("-c:v libx264", transcode);
        Assert.Contains("-c:a copy", transcode);
    }

    // --- Phase 102 -------------------------------------------------------------------------------------

    [Fact]
    public void TallerThanTheLimitIsAlwaysConvertedDown()
    {
        TvCaps all = TvCaps.Parse("avc,hevc,hevc10,aac,ac3");
        TvPlan uhd = TvPlayback.Plan(File(V(0, "hevc", "Main 10", 2160), A(1, "aac")), all, ".mkv", maxHeight: 1080);
        Assert.Equal(TvPlayMode.Transcode, uhd.Mode);
        Assert.Equal("4K video converted to 1080p H.264", uhd.Reason);
        Assert.Equal(TvPlayMode.Direct, TvPlayback.Plan(File(V(0, "hevc", "Main 10", 1080), A(1, "aac")), all, ".mkv", maxHeight: 1080).Mode);
        Assert.Equal(TvPlayMode.Direct, TvPlayback.Plan(File(V(0, "h264", height: 2160), A(1, "aac")), all, ".mkv").Mode); // no limit given
        Assert.Equal("1440p video converted to 1080p H.264, AC-3 audio to AAC",
            TvPlayback.Plan(File(V(0, "h264", height: 1440), A(1, "ac3")), Tcl, ".mkv", maxHeight: 1080).Reason);
    }

    [Fact]
    public void BrowsersPlayOnlyTheContainersTheyName()
    {
        TvCaps chrome = TvCaps.Parse("avc,hevc,aac,mp3,opus,mp4,webm,hls");
        Assert.True(chrome.Hls);
        Assert.Equal(TvPlayMode.Direct, TvPlayback.Plan(File(V(0, "h264"), A(1, "aac")), chrome, ".mp4").Mode);
        Assert.Equal(TvPlayMode.Direct, TvPlayback.Plan(File(V(0, "h264"), A(1, "aac")), chrome, ".M4V").Mode);
        TvPlan mkv = TvPlayback.Plan(File(V(0, "h264"), A(1, "aac")), chrome, ".mkv");
        Assert.Equal(TvPlayMode.Remux, mkv.Mode);
        Assert.Equal("MKV file repackaged", mkv.Reason);
        Assert.Null(TvCaps.Parse("avc,aac").Containers); // the TV's own list
        Assert.False(TvCaps.Parse("avc,aac").Hls);
    }

    // --- Phase 128: one MP4 for browsers that play the video but not the file type -------------------

    private static readonly TvCaps Mobile = TvCaps.Parse("avc,aac,mp3,opus,mp4,webm,hls,file");

    [Fact]
    public void AnMkvWithH264AndAacBecomesOneMp4()
    {
        Assert.True(Mobile.File);
        Assert.False(TvCaps.Parse("avc,aac,mp4,hls").File);
        TvPlan plan = TvPlayback.Plan(File(V(0, "h264"), A(1, "aac")), Mobile, ".mkv");
        Assert.Equal(TvPlayMode.File, plan.Mode);
        Assert.Equal("MKV file repackaged as MP4", plan.Reason);
        // An MP4 the browser plays still goes direct; an AVI with H.264 is repackaged too.
        Assert.Equal(TvPlayMode.Direct, TvPlayback.Plan(File(V(0, "h264"), A(1, "aac")), Mobile, ".mp4").Mode);
        Assert.Equal(TvPlayMode.File, TvPlayback.Plan(File(V(0, "h264"), A(1, "mp3")), Mobile, ".avi").Mode);
    }

    [Fact]
    public void AnMkvWithAc3BecomesOneMp4WithAacAudio()
    {
        TvPlan plan = TvPlayback.Plan(File(V(0, "h264"), A(1, "ac3")), Mobile, ".mkv");
        Assert.Equal(TvPlayMode.File, plan.Mode);
        Assert.Equal("MKV file repackaged as MP4, AC-3 audio to AAC", plan.Reason);
        Assert.False(plan.Audio.Single().Playable);
        // An MP4 whose audio the browser cannot decode, and a second audio track: the same MP4 path.
        Assert.Equal("repackaged as MP4, E-AC-3 audio to AAC", TvPlayback.Plan(File(V(0, "h264"), A(1, "eac3")), Mobile, ".mp4").Reason);
        TvPlan second = TvPlayback.Plan(File(V(0, "h264"), A(1, "aac"), A(2, "aac", "fre")), Mobile, ".mp4", audioIndex: 2);
        Assert.Equal(TvPlayMode.File, second.Mode);
        Assert.Equal("audio track switched (MP4)", second.Reason);
    }

    [Fact]
    public void HevcWithoutHevcCapsStaysAnHlsConversion()
    {
        TvPlan plan = TvPlayback.Plan(File(V(0, "hevc", "Main 10"), A(1, "aac")), Mobile, ".mkv");
        Assert.Equal(TvPlayMode.Transcode, plan.Mode);
        TvPlan hevc = TvPlayback.Plan(File(V(0, "hevc", "Main 10"), A(1, "aac")), TvCaps.Parse("avc,hevc,hevc10,aac,mp4,hls,file"), ".mkv");
        Assert.Equal(TvPlayMode.File, hevc.Mode);
        // A browser whose MP4 failed (force) gets the HLS copy, as before; without ffmpeg it tries the file as it is.
        Assert.Equal(TvPlayMode.Remux, TvPlayback.Plan(File(V(0, "h264"), A(1, "aac")), Mobile, ".mkv", force: true).Mode);
        Assert.Equal(TvPlayMode.Direct, TvPlayback.Plan(File(V(0, "h264"), A(1, "aac")), Mobile, ".mkv", canConvert: false).Mode);
        // Away, a file over the cap is still converted under it.
        Assert.Equal(TvPlayMode.Transcode, TvPlayback.Plan(File(V(0, "h264"), A(1, "aac")), Mobile, ".mkv", maxKbps: 4000, fileKbps: 9000).Mode);
    }

    [Fact]
    public void Mp4ArgumentsCopyTheVideoAndPutTheIndexFirst()
    {
        string copy = string.Join(' ', TvPlayback.Mp4Arguments("in.mkv", 0, 2, copyAudio: true, "hevc", "out.mp4.part"));
        Assert.StartsWith("-hide_banner -loglevel error -nostdin -i in.mkv -map 0:0 -map 0:2 -c:v copy -tag:v hvc1 -c:a copy", copy);
        Assert.Contains("-movflags +faststart", copy);
        Assert.DoesNotContain("frag_keyframe", copy);
        Assert.DoesNotContain("-readrate", copy);
        Assert.EndsWith("-progress pipe:1 -nostats -f mp4 -y out.mp4.part", copy);
        string aac = string.Join(' ', TvPlayback.Mp4Arguments("in.mkv", 0, 1, copyAudio: false, "h264", "o.mp4"));
        Assert.Contains("-c:v copy -c:a aac -aac_coder fast -b:a 192k -ac 2", aac);
        Assert.DoesNotContain("hvc1", aac);
    }

    [Fact]
    public void TextSubtitlesAreListedAndPictureOnesAreNot()
    {
        var srt = new ProbedStream(2, "subtitle", "subrip", null, "eng", null, false, StreamSupport.Native, null, "SDH");
        var pgs = new ProbedStream(3, "subtitle", "hdmv_pgs_subtitle", null, "fre", null, false, StreamSupport.Unknown);
        var ass = new ProbedStream(4, "subtitle", "ass", null, "und", null, false, StreamSupport.Native);
        TvPlan plan = TvPlayback.Plan(File(V(0, "h264"), A(1, "aac"), srt, pgs, ass), Tcl, ".mkv");
        Assert.Equal([2, 4], plan.Subtitles!.Select(s => s.Index));
        Assert.Equal("English · SDH", plan.Subtitles![0].Label);
        Assert.Equal("Subtitles 2", plan.Subtitles![1].Label);
        Assert.Null(plan.Subtitles![1].Language);
    }

    [Fact]
    public void ConvertedVideoFitsInside1080pOnTheCpuOrTheIntelChip()
    {
        string cpu = string.Join(' ', TvPlayback.FfmpegArguments("in.mkv", 0, 0, 1, transcodeVideo: true, copyAudio: false, maxHeight: 1080));
        Assert.Contains("scale='min(1920,iw)':'min(1080,ih)':force_original_aspect_ratio=decrease:force_divisible_by=2", cpu);
        Assert.Contains("-c:v libx264", cpu);
        Assert.DoesNotContain("-hwaccel", cpu);
        string qsv = string.Join(' ', TvPlayback.FfmpegArguments("in.mkv", 0, 0, 1, transcodeVideo: true, copyAudio: false, maxHeight: 720, qsv: true));
        Assert.StartsWith("-hide_banner -loglevel error -nostdin -hwaccel auto -i in.mkv", qsv);
        Assert.Contains("scale='min(1280,iw)':'min(720,ih)'", qsv);
        Assert.Contains(",format=nv12 -c:v h264_qsv", qsv);
    }

    [Fact]
    public void HlsArgumentsWriteFmp4SegmentsAndAGrowingPlaylist()
    {
        string copy = string.Join(' ', TvPlayback.HlsArguments("in.mkv", 10, 0, 1, false, true, "hevc", readRate: true));
        Assert.Contains("-readrate 8 -readrate_initial_burst 60 -ss 10 -i in.mkv", copy);
        Assert.Contains("-c:v copy -c:a copy -tag:v hvc1", copy);
        Assert.Contains("-f hls -hls_time 4 -hls_list_size 0 -hls_playlist_type event -hls_segment_type fmp4", copy);
        Assert.EndsWith("-hls_fmp4_init_filename init.mp4 -hls_flags independent_segments+temp_file -hls_segment_filename seg%05d.m4s index.m3u8", copy);
        Assert.DoesNotContain("-force_key_frames", copy);
        Assert.DoesNotContain("-hls_init_time", copy);
        string transcode = string.Join(' ', TvPlayback.HlsArguments("in.mkv", 0, 0, 1, true, false, "vc1"));
        Assert.Contains("-force_key_frames expr:gte(t,if(lt(n_forced,4),n_forced,(n_forced-3)*4))", transcode);
        Assert.Contains("-f hls -hls_time 1 -hls_list_size 0 -hls_playlist_type event -hls_segment_type fmp4", transcode);
        Assert.DoesNotContain("hvc1", transcode);
        Assert.DoesNotContain("-readrate", transcode);
    }

    [Fact]
    public void ConvertedHlsHasKeyframesOnlyWhereSegmentsAreCut()
    {
        // Phase 122: one-second segments for the first four seconds, then four, so no other keyframes (a long GOP,
        // no scene cuts), on the CPU and on the Intel chip, capped or not.
        foreach ((bool qsv, int kbps) in new[] { (false, 0), (false, 3808), (true, 0), (true, 7808) })
        {
            string args = string.Join(' ', TvPlayback.HlsArguments("in.mkv", 0, 0, 1, true, false, "hevc", 1080, qsv: qsv, videoKbps: kbps));
            Assert.Contains(" -g 600", args);
            Assert.DoesNotContain(" -g 48", args);
            Assert.Equal(!qsv, args.Contains("-sc_threshold 0"));
            Assert.Equal(qsv, args.Contains("-forced_idr 1"));
            Assert.Contains("-force_key_frames " + TvPlayback.HlsKeyFrames, args);
        }
        // The TV's MPEG-TS stream keeps its two-second GOP and scene cuts.
        string ts = string.Join(' ', TvPlayback.FfmpegArguments("in.mkv", 0, 0, 1, true, false));
        Assert.Contains(" -g 48", ts);
        Assert.DoesNotContain("-sc_threshold", ts);
        Assert.DoesNotContain("-force_key_frames", ts);
    }

    [Fact]
    public void ConvertedHlsStartsWithOneSecondSegments()
    {
        if (Vault.Core.Probe.ToolLocator.Find("ffmpeg") is not { } ffmpeg)
            return; // no ffmpeg on this machine
        string folder = Path.Combine(Path.GetTempPath(), "vault-hls-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string input = Path.Combine(folder, "in.mkv");
            Run(ffmpeg, folder, ["-hide_banner", "-loglevel", "error", "-nostdin", "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=24000/1001:duration=14",
                "-f", "lavfi", "-i", "sine=frequency=440:duration=14", "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "ac3", input]);
            Run(ffmpeg, folder, TvPlayback.HlsArguments(input, 0, 0, 1, true, false, "h264", 720));
            double[] lengths = System.IO.File.ReadAllLines(Path.Combine(folder, "index.m3u8")).Where(l => l.StartsWith("#EXTINF:"))
                .Select(l => double.Parse(l[8..].TrimEnd(','), System.Globalization.CultureInfo.InvariantCulture)).ToArray();
            Assert.Equal([1.0, 1, 1, 1, 4, 4], lengths.Take(6).Select(x => Math.Round(x)));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static void Run(string exe, string folder, IEnumerable<string> args)
    {
        var info = new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = folder, RedirectStandardError = true };
        foreach (string a in args)
            info.ArgumentList.Add(a);
        using var process = System.Diagnostics.Process.Start(info)!;
        string error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
    }

    [Fact]
    public void ProbeReadsHeightAndTrackTitles()
    {
        ProbeResult probe = MediaProbe.Parse("x", """
            {"format":{"duration":"10.0"},"streams":[
              {"index":0,"codec_type":"video","codec_name":"hevc","height":2160,"disposition":{"default":1}},
              {"index":1,"codec_type":"subtitle","codec_name":"subrip","tags":{"language":"eng","title":"Forced"},"disposition":{"default":0}}]}
            """);
        Assert.Equal(2160, probe.Streams[0].Height);
        Assert.Equal("Forced", probe.Streams[1].Title);
        Assert.Null(probe.Streams[1].Height);
    }

    // --- Phase 106: away from home ------------------------------------------------------------------

    [Fact]
    public void AFileAboveTheCapIsConvertedUnderIt()
    {
        var all = TvCaps.Parse("avc,hevc10,aac,ac3");
        TvPlan phone = TvPlayback.Plan(File(V(0, "h264"), A(1, "aac")), all, ".mkv", maxHeight: 1080, maxKbps: 4000, fileKbps: 12000);
        Assert.Equal(TvPlayMode.Transcode, phone.Mode);
        Assert.Equal("12 Mbit/s file converted to 720p at 4 Mbit/s", phone.Reason);
        Assert.Equal(4000, phone.MaxKbps);
        using (var json = System.Text.Json.JsonDocument.Parse(TvApi.Serialize(TvApi.PlanJson("v", "p", "f", phone))))
            Assert.EndsWith("?a=1&v=h264&kbps=4000", json.RootElement.GetProperty("url").GetString());

        TvPlan tablet = TvPlayback.Plan(File(V(0, "hevc", "Main 10", 2160), A(1, "truehd")), all, ".mkv", maxHeight: 1080, maxKbps: 8000, fileKbps: 60000);
        Assert.Equal("60 Mbit/s file converted to 1080p at 8 Mbit/s", tablet.Reason);

        // Under the cap: as before. Converted for another reason: the cap still holds.
        Assert.Equal(TvPlayMode.Direct, TvPlayback.Plan(File(V(0, "h264"), A(1, "aac")), all, ".mkv", maxKbps: 8000, fileKbps: 6000).Mode);
        TvPlan vc1 = TvPlayback.Plan(File(V(0, "vc1"), A(1, "aac")), all, ".mkv", maxKbps: 4000, fileKbps: 3000);
        Assert.Equal((TvPlayMode.Transcode, 4000), (vc1.Mode, vc1.MaxKbps));
        TvPlan remux = TvPlayback.Plan(File(V(0, "h264"), A(1, "dts")), all, ".mkv", maxKbps: 4000, fileKbps: 3000);
        Assert.Equal((TvPlayMode.Remux, 0), (remux.Mode, remux.MaxKbps));
        // A forced retry of a file above the cap is converted too, not copied.
        Assert.Equal(TvPlayMode.Transcode, TvPlayback.Plan(File(V(0, "h264"), A(1, "aac")), all, ".mkv", force: true, maxKbps: 4000, fileKbps: 9000).Mode);
        // No cap (at home): the bitrate does not matter.
        Assert.Equal(TvPlayMode.Direct, TvPlayback.Plan(File(V(0, "h264"), A(1, "aac")), all, ".mkv", fileKbps: 60000).Mode);
    }

    [Theory]
    [InlineData(4000, 1080, 720)]
    [InlineData(5000, 1080, 720)]
    [InlineData(8000, 1080, 1080)]
    [InlineData(8000, 720, 720)]
    [InlineData(8000, 0, 1080)]
    public void TheCapPicksTheHeight(int kbps, int maxHeight, int height) =>
        Assert.Equal(height, TvPlayback.HeightForKbps(kbps, maxHeight));

    [Fact]
    public void CappedConversionsLimitTheBitrate()
    {
        string cpu = string.Join(' ', TvPlayback.FfmpegArguments("in.mkv", 0, 0, 1, true, false, 720, videoKbps: TvPlayback.VideoKbps(4000)));
        Assert.Contains("min(720,ih)", cpu);
        Assert.Contains("-c:v libx264 -preset veryfast -crf 21 -maxrate 3808k -bufsize 7616k", cpu);
        string qsv = string.Join(' ', TvPlayback.HlsArguments("in.mkv", 0, 0, 1, true, false, "hevc", 1080, qsv: true, videoKbps: 7808));
        Assert.Contains("-c:v h264_qsv -preset veryfast -b:v 6246k -maxrate 7808k -bufsize 15616k", qsv);
        Assert.DoesNotContain("global_quality", qsv);
        Assert.DoesNotContain("maxrate", string.Join(' ', TvPlayback.FfmpegArguments("in.mkv", 0, 0, 1, true, false)));
    }

    [Fact]
    public void AtMostTwoAwayConversionsAtOnce()
    {
        var playback = new TvPlayback(null, null);
        Assert.True(playback.TryEnter(away: true));
        Assert.True(playback.TryEnter(away: true));
        Assert.False(playback.TryEnter(away: true)); // a third away stream: busy
        Assert.True(playback.TryEnter()); // a home device still gets the last slot
        Assert.False(playback.TryEnter());
        playback.Leave(away: true);
        Assert.True(playback.TryEnter(away: true));
        playback.Leave();
        playback.Leave(away: true);
        playback.Leave(away: true);
        Assert.True(playback.TryEnter(away: true));
    }
}
