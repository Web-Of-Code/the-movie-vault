using System.Diagnostics;
using System.Numerics;

namespace Vault.Core.Intro;

/// <summary>A stretch of shared audio: where it starts and ends in each of the two episodes, in seconds.</summary>
public sealed record SharedSegment(double StartA, double EndA, double StartB, double EndB)
{
    public double Length => EndA - StartA;
}

/// <summary>
/// Finds an intro by comparing two episodes' audio fingerprints (Chromaprint, made by ffmpeg). The theme song is
/// the longest stretch of near-identical audio the two share, at any time offset. Same idea as Jellyfin's
/// Intro Skipper: vote for offsets using exact fingerprint matches, then walk each candidate offset and keep the
/// longest run of points that differ by only a few bits, bridging short gaps.
/// </summary>
public static class IntroDetector
{
    /// <summary>Seconds per Chromaprint point (ffmpeg's default algorithm at 11025 Hz).</summary>
    public const double SecondsPerPoint = 0.1238;

    public const int MaxBitErrors = 6;
    public const double MinIntroSeconds = 15, MaxIntroSeconds = 150, MaxGapSeconds = 3.5;
    private const int CandidateShifts = 12;

    /// <summary>An intro's edges must be dense: this share of the points in a window this long must match.</summary>
    private const double DenseWindowSeconds = 2.0, DenseFraction = 0.6;

    public static SharedSegment? FindShared(uint[] a, uint[] b)
    {
        if (a.Length == 0 || b.Length == 0)
            return null;

        // Vote for offsets (b index − a index) where fingerprint points match exactly.
        var positions = new Dictionary<uint, List<int>>();
        for (int j = 0; j < b.Length; j++)
        {
            if (!positions.TryGetValue(b[j], out var list))
                positions[b[j]] = list = [];
            list.Add(j);
        }
        var votes = new Dictionary<int, int>();
        for (int i = 0; i < a.Length; i++)
        {
            if (!positions.TryGetValue(a[i], out var list) || list.Count > 50)
                continue; // a value repeated everywhere (silence, a held tone) says nothing about alignment
            foreach (int j in list)
                votes[j - i] = votes.GetValueOrDefault(j - i) + 1;
        }

        SharedSegment? best = null;
        foreach (int shift in votes.OrderByDescending(v => v.Value).Take(CandidateShifts).Select(v => v.Key))
        {
            if (LongestRun(a, b, shift) is { } run && (best is null || run.Length > best.Length))
                best = run;
        }
        return best is { Length: >= MinIntroSeconds and <= MaxIntroSeconds } ? best : null;
    }

    /// <summary>The longest run of matching points at one offset, allowing gaps up to <see cref="MaxGapSeconds"/>.</summary>
    private static SharedSegment? LongestRun(uint[] a, uint[] b, int shift)
    {
        int maxGap = (int)(MaxGapSeconds / SecondsPerPoint);
        int first = Math.Max(0, -shift), last = Math.Min(a.Length, b.Length - shift);
        int runStart = -1, lastMatch = -1, bestStart = -1, bestEnd = -1;
        for (int i = first; i < last; i++)
        {
            if (BitOperations.PopCount(a[i] ^ b[i + shift]) > MaxBitErrors)
                continue;
            if (runStart < 0 || i - lastMatch > maxGap)
                runStart = i;
            lastMatch = i;
            if (lastMatch - runStart > bestEnd - bestStart)
                (bestStart, bestEnd) = (runStart, lastMatch);
        }
        if (bestStart < 0)
            return null;

        // Gap bridging can pull in stray chance matches at either end; trim until the matches are dense.
        bool Match(int i) => BitOperations.PopCount(a[i] ^ b[i + shift]) <= MaxBitErrors;
        int window = (int)(DenseWindowSeconds / SecondsPerPoint);
        bool Dense(int from, int to)
        {
            int hits = 0, count = 0;
            for (int i = Math.Max(from, bestStart); i <= Math.Min(to, bestEnd); i++, count++)
                hits += Match(i) ? 1 : 0;
            return count > 0 && hits >= count * DenseFraction;
        }
        while (bestStart < bestEnd && !(Match(bestStart) && Dense(bestStart, bestStart + window - 1)))
            bestStart++;
        while (bestEnd > bestStart && !(Match(bestEnd) && Dense(bestEnd - window + 1, bestEnd)))
            bestEnd--;

        return new SharedSegment(
            bestStart * SecondsPerPoint, (bestEnd + 1) * SecondsPerPoint,
            (bestStart + shift) * SecondsPerPoint, (bestEnd + shift + 1) * SecondsPerPoint);
    }

    /// <summary>
    /// The Chromaprint fingerprint of the first <paramref name="seconds"/> of a file's audio, via ffmpeg's
    /// chromaprint muxer (raw 32-bit points).
    /// </summary>
    public static async Task<uint[]> FingerprintAsync(string ffmpeg, string mediaPath, int seconds = 600, CancellationToken ct = default)
    {
        var start = new ProcessStartInfo(ffmpeg)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (string arg in new[] { "-v", "error", "-t", seconds.ToString(), "-i", mediaPath, "-vn", "-ac", "1",
                     "-f", "chromaprint", "-fp_format", "raw", "-" })
            start.ArgumentList.Add(arg);

        using Process process = Process.Start(start) ?? throw new InvalidOperationException("ffmpeg did not start.");
        Task<string> errors = process.StandardError.ReadToEndAsync(ct);
        using var buffer = new MemoryStream();
        await process.StandardOutput.BaseStream.CopyToAsync(buffer, ct);
        await process.WaitForExitAsync(ct);
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"ffmpeg could not fingerprint {Path.GetFileName(mediaPath)}: {(await errors).Trim()}");

        byte[] bytes = buffer.ToArray();
        var points = new uint[bytes.Length / 4];
        Buffer.BlockCopy(bytes, 0, points, 0, points.Length * 4);
        return points;
    }
}
