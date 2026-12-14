using System.Diagnostics;
using Vault.Core;
using Vault.Core.Intro;
using Vault.Core.Probe;
using Vault.Packs;

namespace Vault.Tests;

public class IntroTests
{
    /// <summary>
    /// A test episode: <paramref name="preSeconds"/> of an episode-specific melody, the same 30 s "theme" melody in every
    /// episode, then 20 s more of its own. Same recipe as tools/make-test-vault.py.
    /// </summary>
    internal static void MakeEpisode(string ffmpeg, string path, int preSeconds, int seed)
    {
        const string theme = "0.5*sin(2*PI*t*220*pow(2\\,mod(floor(t*2.5)*7\\,12)/12))+0.3*sin(2*PI*t*110*pow(2\\,mod(floor(t*1.25)*5\\,12)/12))";
        // The parts before and after the theme are each episode's own melody (like a cold open with its own sound).
        string own(int k) => $"0.5*sin(2*PI*t*{310 + k * 47}*pow(2\\,mod(floor(t*{3 + k % 4})*{k + 2}\\,9)/12))";
        string graph = $"aevalsrc=exprs={own(seed)}:d={preSeconds}:s=44100[p];" +
                       $"aevalsrc=exprs={theme}:d=30:s=44100[t];" +
                       $"aevalsrc=exprs={own(seed + 10)}:d=20:s=44100[q];" +
                       "[p][t][q]concat=n=3:v=0:a=1[a]";
        var start = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (string arg in new[] { "-v", "error", "-y", "-filter_complex", graph, "-map", "[a]", "-c:a", "aac", path })
            start.ArgumentList.Add(arg);
        using Process p = Process.Start(start)!;
        string errors = p.StandardError.ReadToEnd();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, errors);
    }

    [Fact]
    public void FindsASharedRunAtAnyOffset()
    {
        var random = new Random(7);
        uint[] Noise(int n) => Enumerable.Range(0, n).Select(_ => (uint)random.NextInt64(0, uint.MaxValue)).ToArray();
        uint[] theme = Noise(250); // ~31 s

        // Episode A: theme at point 80; B: theme at point 200, with a few bits flipped (re-encoding noise).
        uint[] a = [.. Noise(80), .. theme, .. Noise(300)];
        uint[] b = [.. Noise(200), .. theme.Select((v, i) => i % 9 == 0 ? v ^ 0b1011u : v), .. Noise(100)];

        SharedSegment s = IntroDetector.FindShared(a, b)!;
        Assert.InRange(s.StartA, 80 * IntroDetector.SecondsPerPoint - 0.2, 80 * IntroDetector.SecondsPerPoint + 0.2);
        Assert.InRange(s.Length, 30, 32);
        Assert.InRange(s.StartB - s.StartA, 120 * IntroDetector.SecondsPerPoint - 0.01, 120 * IntroDetector.SecondsPerPoint + 0.01);
    }

    [Fact]
    public void ShortOrMissingMatchesAreNotIntros()
    {
        var random = new Random(3);
        uint[] Noise(int n) => Enumerable.Range(0, n).Select(_ => (uint)random.NextInt64(0, uint.MaxValue)).ToArray();
        uint[] jingle = Noise(40); // 5 s: too short to be an intro
        Assert.Null(IntroDetector.FindShared([.. Noise(50), .. jingle, .. Noise(50)], [.. Noise(90), .. jingle, .. Noise(10)]));
        Assert.Null(IntroDetector.FindShared(Noise(500), Noise(500)));
        Assert.Null(IntroDetector.FindShared([], Noise(10)));
    }

    [Fact]
    public async Task DetectsTheThemeInRealEpisodes()
    {
        string? ffmpeg = ToolLocator.Find("ffmpeg");
        if (ffmpeg is null)
            return; // Needs ffmpeg with Chromaprint.

        using var vault = new TempVault();
        string season = Path.Combine(vault.PackDir, "Series", "X-Men '97", "Season 01");
        Directory.CreateDirectory(season);
        int[] pre = [8, 14, 5];
        for (int e = 0; e < pre.Length; e++)
            MakeEpisode(ffmpeg, Path.Combine(season, $"X-Men '97 - S01E{e + 1:00}.m4a"), pre[e], seed: e + 1);
        // .m4a is not a video extension: rename to .mkv-free names the scanner accepts.
        foreach (string f in Directory.GetFiles(season))
            File.Move(f, Path.ChangeExtension(f, ".mp4"));

        var db = new LibraryDb(vault.Paths.DatabasePath);
        PackIndexer.ScanAll(vault.Paths, db);
        LoadedPack pack = PackLoader.LoadAll(vault.Paths).Single();

        var reports = await Intros.ScanAsync(pack, db, ffmpeg);
        Assert.Equal(3, reports.Count);
        foreach (var (report, start) in reports.OrderBy(r => r.RelativePath).Zip(pre))
        {
            Assert.NotNull(report.Mark.Start);
            Assert.InRange(report.Mark.Start!.Value, start - 1.5, start + 1.5);
            Assert.InRange(report.Mark.End!.Value, start + 28, start + 31.5);
        }

        // Cached: a second scan fingerprints nothing and reports the same marks.
        var again = await Intros.ScanAsync(pack, db, ffmpeg);
        Assert.All(again, r => Assert.True(r.Cached));
        LibraryItem first = db.GetItems("xmen").OrderBy(i => i.Episode).First();
        Assert.NotNull(Intros.For(Intros.Load(pack), first));
    }
}
