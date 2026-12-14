using Vault.Core;

namespace Vault.Packs;

public sealed record MatchResult(PackEntry? Entry, string? Reason)
{
    public static MatchResult Hit(PackEntry entry) => new(entry, null);
    public static MatchResult Miss(string reason) => new(null, reason);
}

/// <summary>Decides which pack entry a scanned file belongs to, by normalized title (or alias) and year.</summary>
public sealed class PackMatcher
{
    private readonly ILookup<string, PackEntry> _films;
    private readonly ILookup<string, PackEntry> _series;

    public PackMatcher(PackManifest manifest)
    {
        _films = Index(manifest.Entries.Where(e => e.Kind == PackEntryKind.Film));
        _series = Index(manifest.Entries.Where(e => e.Kind == PackEntryKind.Series));
    }

    public MatchResult MatchFilm(ParsedName parsed)
    {
        if (parsed.IsEpisode)
            return MatchResult.Miss("Looks like an episode, but it is in the films folder.");

        var candidates = _films[TitleText.Normalize(parsed.Title)].Distinct().ToList();
        if (candidates.Count == 0)
            return MatchResult.Miss($"No film in this pack is called \"{parsed.Title}\".");

        if (parsed.Year is { } year)
        {
            // One year either way: release dates differ between countries.
            var exact = candidates.Where(e => e.Year == year).ToList();
            if (exact.Count == 1)
                return MatchResult.Hit(exact[0]);
            var near = candidates.Where(e => e.Year is null || Math.Abs(e.Year.Value - year) <= 1).ToList();
            if (near.Count == 1)
                return MatchResult.Hit(near[0]);
            if (near.Count == 0)
                return MatchResult.Miss($"\"{parsed.Title}\" is in this pack, but not from {year}.");
            return MatchResult.Miss($"\"{parsed.Title}\" ({year}) matches more than one film.");
        }

        return candidates.Count == 1
            ? MatchResult.Hit(candidates[0])
            : MatchResult.Miss($"\"{parsed.Title}\" matches more than one film; add the year to the file name.");
    }

    public MatchResult MatchEpisode(ParsedName parsed)
    {
        if (!parsed.IsEpisode)
            return MatchResult.Miss("No season and episode number found (expected S01E01 or a Season 01 folder).");

        // An entry that owns only some seasons (one show folder split over two TMDB shows) takes only those.
        List<PackEntry> Named(string name) => _series[TitleText.Normalize(name)].Distinct()
            .Where(e => e.Seasons.Count == 0 || e.Seasons.Contains(parsed.Season ?? 0)).ToList();
        var candidates = Named(parsed.Title);
        if (candidates.Count == 0 && parsed.FileTitle is { } fileTitle)
            candidates = Named(fileTitle);
        return candidates.Count switch
        {
            1 => MatchResult.Hit(candidates[0]),
            0 when _series[TitleText.Normalize(parsed.Title)].Any() => MatchResult.Miss($"\"{parsed.Title}\" season {parsed.Season} is not in this pack."),
            0 => MatchResult.Miss($"No series in this pack is called \"{parsed.Title}\"."),
            _ => MatchResult.Miss($"\"{parsed.Title}\" matches more than one series."),
        };
    }

    private static ILookup<string, PackEntry> Index(IEnumerable<PackEntry> entries) =>
        entries
            .SelectMany(e => e.Aliases.Prepend(e.Title).Select(name => (Key: TitleText.Normalize(name), Entry: e)))
            .Where(pair => pair.Key.Length > 0)
            .ToLookup(pair => pair.Key, pair => pair.Entry);
}
