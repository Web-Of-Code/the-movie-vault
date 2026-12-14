using System.Text.Json;
using Vault.Core;
using Vault.Core.Intro;

namespace Vault.Packs;

/// <summary>An episode's intro (null Start/End: checked, none found). Size and time say which file version was checked.</summary>
public sealed record IntroMark(double? Start, double? End, long Size, long ModifiedTicks);

public sealed record IntroScanReport(string RelativePath, IntroMark Mark, bool Cached);

/// <summary>
/// Intro detection for a pack's series, kept in the pack's .cache/intros.json (readable, keyed by file path).
/// Each episode is compared with its neighbours in the same season; its intro is the longest shared stretch found.
/// Files already checked (same size and time) are skipped.
/// </summary>
public static class Intros
{
    public const string CacheFileName = "intros.json";

    public static string CachePath(LoadedPack pack) => Path.Combine(pack.CacheDir, CacheFileName);

    /// <summary>The pack's intros, or none when the pack turns "Skip intro" off.</summary>
    public static Dictionary<string, IntroMark> Load(LoadedPack pack) => pack.Manifest is { SkipIntro: false } ? [] : Load(CachePath(pack));

    public static Dictionary<string, IntroMark> Load(string path)
    {
        try
        {
            return File.Exists(path)
                ? JsonSerializer.Deserialize<Dictionary<string, IntroMark>>(File.ReadAllText(path), VaultConfig.JsonOptions) ?? []
                : [];
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return []; // A damaged cache is rebuilt by the next scan.
        }
    }

    /// <summary>The intro of a file, if one was found for this exact version of it.</summary>
    public static (double Start, double End)? For(Dictionary<string, IntroMark> cache, LibraryItem item) =>
        cache.TryGetValue(item.RelativePath, out IntroMark? mark)
        && mark is { Start: { } start, End: { } end }
        && mark.Size == item.Size && mark.ModifiedTicks == item.ModifiedUtc.Ticks
            ? (start, end)
            : null;

    public static async Task<IReadOnlyList<IntroScanReport>> ScanAsync(
        LoadedPack pack, LibraryDb db, string ffmpeg, bool refresh = false, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        if (!pack.Manifest!.SkipIntro)
            return [];
        var cache = refresh ? [] : Load(pack);
        var reports = new List<IntroScanReport>();
        var episodes = db.GetItems(pack.Manifest!.Id).Where(i => i.Kind == MediaKind.Episode && i.Season is not null);

        foreach (var season in episodes.GroupBy(i => (i.EntryId, i.Season)))
        {
            var files = season.OrderBy(i => i.Episode).ToList();
            bool Done(LibraryItem i) => cache.TryGetValue(i.RelativePath, out var m) && m.Size == i.Size && m.ModifiedTicks == i.ModifiedUtc.Ticks;
            if (files.Count < 2 || files.All(Done))
            {
                reports.AddRange(files.Where(Done).Select(f => new IntroScanReport(f.RelativePath, cache[f.RelativePath], true)));
                continue;
            }

            var prints = new Dictionary<string, uint[]>();
            async Task<uint[]> Print(LibraryItem item)
            {
                if (!prints.TryGetValue(item.RelativePath, out uint[]? points))
                {
                    progress?.Report($"fingerprinting {Path.GetFileName(item.RelativePath)}");
                    points = await IntroDetector.FingerprintAsync(ffmpeg, VaultPaths.FromStored(pack.Directory, item.RelativePath), ct: ct);
                    prints[item.RelativePath] = points;
                }
                return points;
            }

            var found = files.ToDictionary(f => f.RelativePath, _ => (SharedSegment?)null);
            for (int n = 0; n < files.Count; n++)
            {
                if (Done(files[n]))
                    continue;
                // Compare with the next episode (the previous one for the last), both ways recorded.
                LibraryItem other = n + 1 < files.Count ? files[n + 1] : files[n - 1];
                SharedSegment? shared = IntroDetector.FindShared(await Print(files[n]), await Print(other));
                if (shared is null)
                    continue;
                Keep(found, files[n].RelativePath, shared);
                Keep(found, other.RelativePath, new SharedSegment(shared.StartB, shared.EndB, shared.StartA, shared.EndA));
            }

            foreach (LibraryItem file in files.Where(f => !Done(f)))
            {
                SharedSegment? s = found[file.RelativePath];
                var mark = new IntroMark(s is null ? null : Math.Round(s.StartA, 2), s is null ? null : Math.Round(s.EndA, 2), file.Size, file.ModifiedUtc.Ticks);
                cache[file.RelativePath] = mark;
                reports.Add(new IntroScanReport(file.RelativePath, mark, false));
            }
            Save(pack, cache); // after each season, so a long run keeps what it found
        }
        return reports;
    }

    private static void Keep(Dictionary<string, SharedSegment?> found, string path, SharedSegment segment)
    {
        if (found[path] is not { } current || segment.Length > current.Length)
            found[path] = segment;
    }

    private static void Save(LoadedPack pack, Dictionary<string, IntroMark> cache)
    {
        Directory.CreateDirectory(pack.CacheDir);
        AtomicFile.WriteAllText(CachePath(pack), JsonSerializer.Serialize(cache, VaultConfig.JsonOptions));
    }
}
