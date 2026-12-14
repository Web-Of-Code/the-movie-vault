using System.Diagnostics;
using Vault.Core.Probe;

namespace Vault.Tests;

public class ProbeTests
{
    [Fact]
    public void ParseJudgesStreams()
    {
        const string json = """
            {"streams":[
              {"index":0,"codec_type":"video","codec_name":"hevc","profile":"Main 10","disposition":{"default":1,"attached_pic":0}},
              {"index":1,"codec_type":"audio","codec_name":"truehd","channels":8,"tags":{"language":"eng"},"disposition":{"default":1,"attached_pic":0}},
              {"index":2,"codec_type":"audio","codec_name":"ac3","channels":6,"tags":{"language":"eng"},"disposition":{"default":0,"attached_pic":0}},
              {"index":3,"codec_type":"subtitle","codec_name":"hdmv_pgs_subtitle","tags":{"language":"eng"},"disposition":{"default":0,"attached_pic":0}},
              {"index":4,"codec_type":"subtitle","codec_name":"subrip","tags":{"language":"spa"},"disposition":{"default":0,"attached_pic":0}},
              {"index":5,"codec_type":"video","codec_name":"mjpeg","disposition":{"default":0,"attached_pic":1}},
              {"index":6,"codec_type":"attachment","codec_name":"ttf"}
            ],"format":{"duration":"8220.5"}}
            """;
        ProbeResult result = MediaProbe.Parse("movie.mkv", json);
        Assert.Equal(8220.5, result.DurationSeconds);
        Assert.Equal(5, result.Streams.Count); // cover art and font attachment left out
        Assert.Equal(StreamSupport.NeedsExtension, result.Streams[0].Support);
        Assert.Equal(StreamSupport.Unsupported, result.Streams[1].Support);
        Assert.Equal(StreamSupport.Native, result.Streams[2].Support);
        Assert.Equal(StreamSupport.Unknown, result.Streams[3].Support);
        Assert.Equal(StreamSupport.Native, result.Streams[4].Support);
        Assert.Equal("eng", result.Streams[1].Language);
        Assert.Equal(8, result.Streams[1].Channels);
        Assert.Equal(3, result.Problems.Count());
    }

    [Fact]
    public async Task ProbesARealFileWhenFfmpegIsInstalled()
    {
        string? ffmpeg = ToolLocator.Find("ffmpeg");
        string? ffprobe = MediaProbe.FindFfprobe();
        if (ffmpeg is null || ffprobe is null)
            return; // Nothing to probe with on this machine.

        string dir = Path.Combine(Path.GetTempPath(), "movievault-probe-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        string clip = Path.Combine(dir, "clip.mkv");
        try
        {
            var start = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
            foreach (string a in new[] { "-v", "error", "-f", "lavfi", "-i", "testsrc=duration=1:size=320x240:rate=24",
                         "-f", "lavfi", "-i", "sine=duration=1", "-c:v", "libx264", "-c:a", "aac", "-shortest", clip })
                start.ArgumentList.Add(a);
            using (Process p = Process.Start(start)!)
            {
                await p.StandardError.ReadToEndAsync();
                await p.WaitForExitAsync();
                Assert.Equal(0, p.ExitCode);
            }

            ProbeResult result = await MediaProbe.ProbeAsync(ffprobe, clip);
            Assert.InRange(result.DurationSeconds, 0.9, 1.2);
            Assert.Contains(result.Streams, s => s.Type == "video" && s.Codec == "h264" && s.Support == StreamSupport.Native);
            Assert.Contains(result.Streams, s => s.Type == "audio" && s.Codec == "aac" && s.Support == StreamSupport.Native);
            Assert.Empty(result.Problems);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
