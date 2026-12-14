using Vault.Core;
using Vault.Packs;

namespace Vault.Library;

public sealed record CastMember(string Name, string Character);

/// <summary>One playable file of a film. Films can have several (theatrical, extended, Rogue Cut...).</summary>
public sealed record FilmVersion(string Label, string RelativePath, string FullPath, WatchProgress? Progress);

/// <summary>An episode: what TMDB says about it, plus the file if it is in the vault.</summary>
public sealed class EpisodeInfo
{
    public required int Season { get; init; }
    public required int Number { get; init; }
    public required string Title { get; init; }
    public string? Overview { get; init; }
    public int? RuntimeMinutes { get; init; }
    public string? AirDate { get; init; }
    public string? StillPath { get; init; }
    public string? RelativePath { get; init; }
    public string? FullPath { get; init; }
    public WatchProgress? Progress { get; init; }

    /// <summary>
    /// The files of an episode split over several ("S01E01.Part1", "Part2"), in order; empty for a one-file episode.
    /// RelativePath, FullPath and Progress then describe the part to play next (see <see cref="EpisodePart.Current"/>).
    /// </summary>
    public IReadOnlyList<EpisodePart> Parts { get; init; } = [];

    /// <summary>Guest stars and season regulars, from TMDB.</summary>
    public IReadOnlyList<CastMember> Cast { get; init; } = [];
    public bool InVault => FullPath is not null;
    public string Code => $"S{Season:00}E{Number:00}";
}

/// <summary>One file of an episode split over several.</summary>
public sealed record EpisodePart(int Number, string RelativePath, string FullPath, WatchProgress? Progress)
{
    /// <summary>
    /// The part to play and the episode's progress: a part in progress (the latest), else the first part not watched
    /// (shown as in progress from its start once an earlier part is watched), else the first part with the last part's
    /// progress (the episode is watched).
    /// </summary>
    public static (string RelativePath, WatchProgress? Progress) Current(IReadOnlyList<EpisodePart> parts)
    {
        if (parts.Where(p => p.Progress is { InProgress: true }).MaxBy(p => p.Progress!.UpdatedUtc) is { } resume)
            return (resume.RelativePath, resume.Progress);
        int next = parts.ToList().FindIndex(p => p.Progress is not { Watched: true });
        if (next < 0)
            return (parts[0].RelativePath, parts[^1].Progress);
        EpisodePart part = parts[next];
        if (part.Progress is null && parts.Take(next).LastOrDefault(p => p.Progress is not null)?.Progress is { } before)
            return (part.RelativePath, new WatchProgress(before.PackId, part.RelativePath, 1, 0, false, before.UpdatedUtc));
        return (part.RelativePath, part.Progress);
    }
}

public sealed class SeasonInfo
{
    public required int Number { get; init; }
    public required string Name { get; init; }
    public string? PosterPath { get; init; }
    public required IReadOnlyList<EpisodeInfo> Episodes { get; init; }
}

/// <summary>A film or series as the UI shows it. Every image path is a local file (or null).</summary>
public sealed class TitleCard
{
    public required string PackId { get; init; }
    public required PackEntry Entry { get; init; }
    public string EntryId => Entry.Id;
    public PackEntryKind Kind => Entry.Kind;
    public required string Title { get; init; }
    public int? Year { get; init; }
    public string? Tagline { get; init; }
    public string? Overview { get; init; }
    public int? RuntimeMinutes { get; init; }
    public string? Certification { get; init; }
    public double? Rating { get; init; }
    public IReadOnlyList<string> Genres { get; init; } = [];
    public IReadOnlyList<CastMember> Cast { get; init; } = [];
    public string? PosterPath { get; init; }
    public string? BackdropPath { get; init; }
    public string? LogoPath { get; init; }

    /// <summary>Films: the files of this film. Empty when the film is not in the vault.</summary>
    public IReadOnlyList<FilmVersion> Versions { get; init; } = [];

    /// <summary>Series: seasons with their episodes (from TMDB, else from the files found).</summary>
    public IReadOnlyList<SeasonInfo> Seasons { get; init; } = [];

    public bool InVault => Kind == PackEntryKind.Film ? Versions.Count > 0 : Seasons.Any(s => s.Episodes.Any(e => e.InVault));

    /// <summary>"2017 · R · 2h 17m" style line.</summary>
    public string MetaLine
    {
        get
        {
            var parts = new List<string>();
            if (Year is { } year)
                parts.Add(year.ToString());
            if (!string.IsNullOrEmpty(Certification))
                parts.Add(Certification);
            if (Kind == PackEntryKind.Film && RuntimeMinutes is > 0)
                parts.Add(FormatRuntime(RuntimeMinutes.Value));
            if (Kind == PackEntryKind.Series)
            {
                int episodes = Seasons.Sum(s => s.Episodes.Count);
                parts.Add(Seasons.Count == 1 ? $"{episodes} episodes" : $"{Seasons.Count} seasons");
            }
            if (Rating is > 0)
                parts.Add($"★ {Rating.Value:0.0}");
            return string.Join("  ·  ", parts);
        }
    }

    public static string FormatRuntime(int minutes) => minutes >= 60 ? $"{minutes / 60}h {minutes % 60}m" : $"{minutes}m";
}

/// <summary>
/// A tile on a shelf. Continue Watching tiles point at an episode or a specific file; story-order tiles can point at
/// one season of a series (<see cref="Season"/>), when the pack places its seasons apart.
/// </summary>
public sealed record ShelfItem(TitleCard Card, string? Subtitle, double? Progress, EpisodeInfo? Episode = null, FilmVersion? Version = null, int? Season = null)
{
    /// <summary>The tile's poster: the season's own poster for a season tile when TMDB has one, else the title's.</summary>
    public string? PosterPath =>
        Season is { } number && Card.Seasons.FirstOrDefault(s => s.Number == number)?.PosterPath is { } seasonPoster
            ? seasonPoster
            : Card.PosterPath;
}

public sealed record Shelf(string Id, string Title, IReadOnlyList<ShelfItem> Items);

/// <summary>
/// A shelf the owner can move, hide and rename (Series or a collection; not an ordering or Continue Watching), as the
/// layout leaves it. <see cref="ShelfId"/> is the id within the pack ("collection:annabelle"); the catalog's shelf is
/// "<see cref="PackId"/>:<see cref="ShelfId"/>".
/// </summary>
public sealed record LayoutShelf(string PackId, string ShelfId, string PackTitle, string PackName, string Name, bool Hidden, int Count)
{
    public string CatalogId => $"{PackId}:{ShelfId}";

    /// <summary>The collection this shelf shows, or null for the Series shelf.</summary>
    public string? CollectionId => ShelfId.StartsWith("collection:", StringComparison.Ordinal) ? ShelfId["collection:".Length..] : null;

    public bool Renamed => Name != PackName;
}

public sealed class Catalog
{
    public required IReadOnlyList<LoadedPack> Packs { get; init; }
    public required IReadOnlyList<TitleCard> Titles { get; init; }

    /// <summary>The shelves to show, in order: Continue Watching, then each pack's orderings and its visible shelves.</summary>
    public required IReadOnlyList<Shelf> Shelves { get; init; }

    /// <summary>
    /// Each pack's movable shelves in the owner's order, hidden ones included, for Customize and the menu's Show list.
    /// </summary>
    public IReadOnlyList<LayoutShelf> LayoutShelves { get; init; } = [];

    /// <summary>The movable shelf ids of one pack, in the owner's order (what <see cref="PackLayout.Move"/> moves among).</summary>
    public IReadOnlyList<string> ShelfIds(string packId) =>
        LayoutShelves.Where(s => s.PackId == packId).Select(s => s.ShelfId).ToList();

    public TitleCard? Find(string packId, string entryId) =>
        Titles.FirstOrDefault(t => t.PackId == packId && t.EntryId == entryId);
}
