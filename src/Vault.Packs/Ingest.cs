using Vault.Core;

namespace Vault.Packs;

public enum IngestStatus
{
    /// <summary>Identified and moved into its pack.</summary>
    Moved,
    /// <summary>No pack has this title; left in Incoming.</summary>
    Unmatched,
    /// <summary>The pack already has a file at the target name; left in Incoming.</summary>
    Duplicate,
    /// <summary>Still being copied (locked or changed in the last few seconds); tried again later.</summary>
    NotReady,
    Failed,
}

public sealed record IngestResult(
    string Source,
    IngestStatus Status,
    string Message,
    string? PackId = null,
    string? EntryId = null,
    string? Target = null,
    IReadOnlyList<string>? Sidecars = null);

/// <summary>
/// The drop folder. Video files put in Incoming\ are identified by name against every pack, renamed to the vault's
/// convention and moved into the pack:
///   film     Packs\&lt;pack&gt;\Films\&lt;Title&gt; (&lt;Year&gt;)\&lt;Title&gt; (&lt;Year&gt;)[ {edition-X}].ext
///   episode  Packs\&lt;pack&gt;\Series\&lt;Show&gt;\Season NN\&lt;Show&gt; - SNNEMM.ext
/// Subtitle files next to a video ("X2.2003.en.srt") travel with it and keep their language tag.
/// Anything not recognised stays in Incoming with a reason.
/// </summary>
public static class Ingest
{
    public static readonly IReadOnlySet<string> SubtitleExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".srt", ".ass", ".ssa", ".vtt",
    };

    /// <summary>How long a file must be unchanged before it counts as fully copied.</summary>
    public static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(5);

    public static IReadOnlyList<IngestResult> Run(VaultPaths paths, Func<string, bool>? isReady = null)
    {
        isReady ??= IsReady;
        var results = new List<IngestResult>();
        if (!Directory.Exists(paths.IncomingDir))
            return results;

        var packs = PackLoader.LoadAll(paths).Where(p => p.IsValid).Select(p => (Pack: p, Matcher: new PackMatcher(p.Manifest!))).ToList();
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
        foreach (string file in Directory.EnumerateFiles(paths.IncomingDir, "*", options).Where(FilenameParser.IsVideo).Order().ToList())
        {
            if (!isReady(file))
            {
                results.Add(new IngestResult(file, IngestStatus.NotReady, "Still copying."));
                continue;
            }
            try
            {
                results.Add(IngestOne(file, paths, packs));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                results.Add(new IngestResult(file, IngestStatus.Failed, ex.Message));
            }
        }
        RemoveEmptyFolders(paths.IncomingDir);
        return results;
    }

    private static IngestResult IngestOne(string file, VaultPaths paths, List<(LoadedPack Pack, PackMatcher Matcher)> packs)
    {
        // Parse the name relative to Incoming, so "Incoming\X-Men '97\Season 01\05.mkv" still works.
        ParsedName parsed = FilenameParser.Parse(Path.GetRelativePath(paths.IncomingDir, file));
        string? lastReason = null;
        foreach (var (pack, matcher) in packs)
        {
            MatchResult match = parsed.IsEpisode ? matcher.MatchEpisode(parsed) : matcher.MatchFilm(parsed);
            if (match.Entry is not { } entry)
            {
                lastReason = match.Reason;
                continue;
            }

            string target = TargetPath(pack, entry, parsed, Path.GetExtension(file));
            if (File.Exists(target))
                return new IngestResult(file, IngestStatus.Duplicate, $"{Path.GetFileName(target)} is already in the vault.", pack.Manifest!.Id, entry.Id, target);

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var sidecars = Sidecars(file).ToList();
            File.Move(file, target);
            var moved = new List<string>();
            foreach (string sidecar in sidecars)
            {
                string destination = SidecarTarget(file, sidecar, target);
                if (!File.Exists(destination))
                {
                    File.Move(sidecar, destination);
                    moved.Add(destination);
                }
            }
            string label = entry.Kind == PackEntryKind.Film ? $"{entry.Title} ({entry.Year})" : $"{entry.Title} S{parsed.Season:00}E{parsed.Episode:00}";
            return new IngestResult(file, IngestStatus.Moved, $"Added {label} to {pack.Manifest!.Name}.", pack.Manifest.Id, entry.Id, target, moved);
        }
        return new IngestResult(file, IngestStatus.Unmatched, lastReason ?? "There are no packs to put it in.");
    }

    /// <summary>The vault name for a file: pack entry title (made safe for Windows), year or season/episode, edition.</summary>
    public static string TargetPath(LoadedPack pack, PackEntry entry, ParsedName parsed, string extension)
    {
        string title = SafeName(entry.Title);
        if (entry.Kind == PackEntryKind.Series)
        {
            int season = parsed.Season ?? 1;
            string code = $"S{season:00}E{parsed.Episode:00}" + (parsed.EpisodeEnd is { } end ? $"-E{end:00}" : "");
            string folder = season == 0 ? "Specials" : $"Season {season:00}";
            return Path.Combine(pack.SeriesDir, title, folder, $"{title} - {code}{extension.ToLowerInvariant()}");
        }

        string name = entry.Year is { } year ? $"{title} ({year})" : title;
        string edition = parsed.Edition is { } e ? $" {{edition-{SafeName(e)}}}" : "";
        return Path.Combine(pack.FilmsDir, name, $"{name}{edition}{extension.ToLowerInvariant()}");
    }

    /// <summary>"X-Men: The Last Stand" → "X-Men - The Last Stand"; other characters Windows forbids are dropped.</summary>
    public static string SafeName(string title)
    {
        string text = title.Replace(": ", " - ").Replace(':', '-');
        var invalid = Path.GetInvalidFileNameChars().Concat(['<', '>', '"', '/', '\\', '|', '?', '*']).ToHashSet();
        text = new string(text.Where(c => !invalid.Contains(c)).ToArray());
        return text.Trim(' ', '.');
    }

    /// <summary>Subtitle files whose name starts with the video's name ("Movie.en.srt", "Movie.srt").</summary>
    public static IEnumerable<string> Sidecars(string video)
    {
        string dir = Path.GetDirectoryName(video)!;
        string stem = Path.GetFileNameWithoutExtension(video);
        return Directory.EnumerateFiles(dir)
            .Where(f => SubtitleExtensions.Contains(Path.GetExtension(f)))
            .Where(f => Path.GetFileNameWithoutExtension(f) is var n && (n.Equals(stem, StringComparison.OrdinalIgnoreCase)
                        || n.StartsWith(stem + ".", StringComparison.OrdinalIgnoreCase)));
    }

    private static string SidecarTarget(string video, string sidecar, string videoTarget)
    {
        // Keep whatever sits between the video name and the extension: ".en", ".en.forced", ".spa".
        string tag = Path.GetFileNameWithoutExtension(sidecar)[Path.GetFileNameWithoutExtension(video).Length..];
        return Path.Combine(Path.GetDirectoryName(videoTarget)!,
            Path.GetFileNameWithoutExtension(videoTarget) + tag + Path.GetExtension(sidecar).ToLowerInvariant());
    }

    /// <summary>Unchanged for a few seconds and not locked by the program copying it.</summary>
    public static bool IsReady(string file)
    {
        try
        {
            if (DateTime.UtcNow - File.GetLastWriteTimeUtc(file) < SettleTime)
                return false;
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void RemoveEmptyFolders(string root)
    {
        foreach (string dir in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length))
        {
            try
            {
                if (!Directory.EnumerateFileSystemEntries(dir).Any())
                    Directory.Delete(dir);
            }
            catch (IOException)
            {
            }
        }
    }
}
