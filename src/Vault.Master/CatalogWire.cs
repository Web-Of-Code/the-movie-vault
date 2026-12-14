using Vault.Core;
using Vault.Library;
using Vault.Packs;

namespace Vault.Master;

/// <summary>
/// A vault's catalog as the server sends it to a client (<c>GET /tv/v2/vaults/{vault}/catalog</c>) and as the client
/// keeps it (Master\vaults\&lt;id&gt;.catalog.json). It carries everything a vault's own pages read, so the client
/// rebuilds the same <see cref="Catalog"/> the vault's own app would: each pack's small files as they are (pack.json,
/// themes.json, timeline.json, dossiers\characters.json, .cache\intros.json), every title with its files and progress, and the shelves in
/// order. Files are URLs on the server; images are URLs the client downloads into its art folder.
/// </summary>
public sealed class WireCatalog
{
    public const int CurrentFormat = 1;

    public int Format { get; set; } = CurrentFormat;
    public string Vault { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public bool ReadOnly { get; set; }
    public List<WirePack> Packs { get; set; } = [];
    public List<WireTitle> Titles { get; set; } = [];
    public List<WireShelf> Shelves { get; set; } = [];
    public List<LayoutShelf> LayoutShelves { get; set; } = [];
}

/// <summary>A pack's small files, path (relative to the pack folder, with "/") to text.</summary>
public sealed class WirePack
{
    public string Id { get; set; } = string.Empty;
    public Dictionary<string, string> Files { get; set; } = [];
}

public sealed class WireTitle
{
    public string Pack { get; set; } = string.Empty;
    public string Entry { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public int? Year { get; set; }
    public string? Tagline { get; set; }
    public string? Overview { get; set; }
    public int? RuntimeMinutes { get; set; }
    public string? Certification { get; set; }
    public double? Rating { get; set; }
    public List<string> Genres { get; set; } = [];
    public List<CastMember> Cast { get; set; } = [];
    public string? Poster { get; set; }
    public string? Backdrop { get; set; }
    public string? Logo { get; set; }
    public List<WireVersion> Versions { get; set; } = [];
    public List<WireSeason> Seasons { get; set; } = [];
}

public sealed class WireVersion
{
    public string Label { get; set; } = string.Empty;
    public string RelativePath { get; set; } = string.Empty;
    public string File { get; set; } = string.Empty;
    public WatchProgress? Progress { get; set; }
}

public sealed class WireSeason
{
    public int Number { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Poster { get; set; }
    public List<WireEpisode> Episodes { get; set; } = [];
}

public sealed class WireEpisode
{
    public int Season { get; set; }
    public int Number { get; set; }
    public string Title { get; set; } = string.Empty;
    public string? Overview { get; set; }
    public int? RuntimeMinutes { get; set; }
    public string? AirDate { get; set; }
    public string? Still { get; set; }
    public string? RelativePath { get; set; }
    public string? File { get; set; }
    public WatchProgress? Progress { get; set; }
    public List<WireVersion> Parts { get; set; } = [];
    public List<CastMember> Cast { get; set; } = [];
}

public sealed class WireShelf
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public List<WireShelfItem> Items { get; set; } = [];
}

/// <summary>A shelf tile: the title, and the episode or file it points at (by season and number, or relative path).</summary>
public sealed class WireShelfItem
{
    public string Pack { get; set; } = string.Empty;
    public string Entry { get; set; } = string.Empty;
    public string? Subtitle { get; set; }
    public double? Progress { get; set; }
    public int? Season { get; set; }
    public int? EpisodeSeason { get; set; }
    public int? EpisodeNumber { get; set; }
    public string? Version { get; set; }
}

public static class CatalogWire
{
    /// <summary>The widths of the vault app's small copies of posters and backdrops (its ArtCache).</summary>
    public const int PosterWidth = 420, BackdropWidth = 1920;

    /// <summary>A pack's files the client needs (never media; of the pack's cache only the intros found).</summary>
    public static readonly string[] PackFiles =
    [
        PackLoader.ManifestFileName, PackExtras.ThemesFileName, PackExtras.TimelineFileName,
        $"{PackExtras.DossiersFolder}/{PackExtras.DossiersFileName}", $".cache/{Intros.CacheFileName}",
    ];

    // --- server side -------------------------------------------------------------------------------

    /// <summary>The wire form of an online vault's catalog (null when the vault is offline).</summary>
    public static WireCatalog? Build(MasterVault vault)
    {
        if (vault is not { Online: true, Catalog: { } catalog, Paths: { } paths })
            return null;
        string id = vault.Id;
        // Posters and backdrops ask for the vault app's small copies (420 and 1920 pixels wide) where the server has them.
        string? Image(TitleCard card, string? path, int? width = null) =>
            path is null ? null : TvApi.TitleImageUrl(id, card.PackId, card.EntryId, paths, path) + (width is { } w ? $"?w={w}" : "");

        var wire = new WireCatalog { Vault = id, Name = vault.Name, ReadOnly = vault.ReadOnly, LayoutShelves = [.. catalog.LayoutShelves] };
        foreach (LoadedPack pack in catalog.Packs.Where(p => p.Manifest is not null))
        {
            var files = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string name in PackFiles)
            {
                string full = Path.Combine(pack.Directory, name.Replace('/', Path.DirectorySeparatorChar));
                try
                {
                    if (File.Exists(full))
                        files[name] = File.ReadAllText(full);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // A pack file that cannot be read now is left out; the pack still loads from its manifest.
                }
            }
            wire.Packs.Add(new WirePack { Id = pack.Manifest!.Id, Files = files });
        }
        foreach (TitleCard card in catalog.Titles)
        {
            wire.Titles.Add(new WireTitle
            {
                Pack = card.PackId,
                Entry = card.EntryId,
                Title = card.Title,
                Year = card.Year,
                Tagline = card.Tagline,
                Overview = card.Overview,
                RuntimeMinutes = card.RuntimeMinutes,
                Certification = card.Certification,
                Rating = card.Rating,
                Genres = [.. card.Genres],
                Cast = [.. card.Cast],
                Poster = Image(card, card.PosterPath, PosterWidth),
                Backdrop = Image(card, card.BackdropPath, BackdropWidth),
                Logo = Image(card, card.LogoPath),
                Versions = [.. card.Versions.Select(v => new WireVersion
                {
                    Label = v.Label, RelativePath = v.RelativePath, File = TvApi.StreamUrl(id, card.PackId, v.RelativePath), Progress = v.Progress,
                })],
                Seasons = [.. card.Seasons.Select(s => new WireSeason
                {
                    Number = s.Number,
                    Name = s.Name,
                    Poster = Image(card, s.PosterPath, PosterWidth),
                    Episodes = [.. s.Episodes.Select(e => new WireEpisode
                    {
                        Season = e.Season,
                        Number = e.Number,
                        Title = e.Title,
                        Overview = e.Overview,
                        RuntimeMinutes = e.RuntimeMinutes,
                        AirDate = e.AirDate,
                        Still = Image(card, e.StillPath),
                        RelativePath = e.RelativePath,
                        File = e.RelativePath is { } rel && e.FullPath is not null ? TvApi.StreamUrl(id, card.PackId, rel) : null,
                        Progress = e.Progress,
                        Parts = [.. e.Parts.Select(p => new WireVersion
                        {
                            Label = $"Part {p.Number}", RelativePath = p.RelativePath, File = TvApi.StreamUrl(id, card.PackId, p.RelativePath), Progress = p.Progress,
                        })],
                        Cast = [.. e.Cast],
                    })],
                })],
            });
        }
        foreach (Shelf shelf in catalog.Shelves)
        {
            wire.Shelves.Add(new WireShelf
            {
                Id = shelf.Id,
                Title = shelf.Title,
                Items = [.. shelf.Items.Select(i => new WireShelfItem
                {
                    Pack = i.Card.PackId,
                    Entry = i.Card.EntryId,
                    Subtitle = i.Subtitle,
                    Progress = i.Progress,
                    Season = i.Season,
                    EpisodeSeason = i.Episode?.Season,
                    EpisodeNumber = i.Episode?.Number,
                    Version = i.Version?.RelativePath,
                })],
            });
        }
        return wire;
    }

    /// <summary>Every image file a title's catalog card names (to check an image request against).</summary>
    public static IEnumerable<string> ImagesOf(TitleCard card)
    {
        foreach (string? path in new[] { card.PosterPath, card.BackdropPath, card.LogoPath })
            if (path is not null)
                yield return path;
        foreach (SeasonInfo season in card.Seasons)
        {
            if (season.PosterPath is not null)
                yield return season.PosterPath;
            foreach (EpisodeInfo episode in season.Episodes)
                if (episode.StillPath is not null)
                    yield return episode.StillPath;
        }
    }

    // --- client side -------------------------------------------------------------------------------

    /// <summary>
    /// Rebuilds a <see cref="Catalog"/> from the wire form. Pack files are written under <paramref name="packsDir"/>
    /// (one folder per pack) and loaded as the vault's own app loads them. <paramref name="file"/> turns a file URL into
    /// what the player opens; <paramref name="image"/> an image URL into the local path it is (or will be) kept at.
    /// Titles whose pack or entry the manifests do not know are left out.
    /// </summary>
    public static Catalog ToCatalog(WireCatalog wire, string packsDir, Func<string, string> file, Func<string, string> image)
    {
        var packs = new List<LoadedPack>();
        foreach (WirePack pack in wire.Packs)
        {
            if (pack.Id.Length == 0 || pack.Id.IndexOfAny(['/', '\\', '.', ':']) >= 0)
                continue;
            string dir = Path.Combine(packsDir, pack.Id);
            Directory.CreateDirectory(dir);
            foreach (string name in PackFiles)
            {
                string target = Path.Combine(dir, name.Replace('/', Path.DirectorySeparatorChar));
                if (pack.Files.TryGetValue(name, out string? text))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    AtomicFile.WriteAllText(target, text);
                }
                else if (File.Exists(target))
                {
                    File.Delete(target); // the server's pack has no such file any more
                }
            }
            LoadedPack loaded = PackLoader.Load(dir);
            if (loaded.Manifest is not null)
                packs.Add(loaded);
        }

        string? Img(string? url) => url is null ? null : image(url);
        var titles = new List<TitleCard>();
        foreach (WireTitle t in wire.Titles)
        {
            PackEntry? entry = packs.FirstOrDefault(p => p.Manifest!.Id == t.Pack)?.Manifest!.Entries.FirstOrDefault(e => e.Id == t.Entry);
            if (entry is null)
                continue;
            titles.Add(new TitleCard
            {
                PackId = t.Pack,
                Entry = entry,
                Title = t.Title,
                Year = t.Year,
                Tagline = t.Tagline,
                Overview = t.Overview,
                RuntimeMinutes = t.RuntimeMinutes,
                Certification = t.Certification,
                Rating = t.Rating,
                Genres = t.Genres,
                Cast = t.Cast,
                PosterPath = Img(t.Poster),
                BackdropPath = Img(t.Backdrop),
                LogoPath = Img(t.Logo),
                Versions = [.. t.Versions.Select(v => new FilmVersion(v.Label, v.RelativePath, file(v.File), v.Progress))],
                Seasons = [.. t.Seasons.Select(s => new SeasonInfo
                {
                    Number = s.Number,
                    Name = s.Name,
                    PosterPath = Img(s.Poster),
                    Episodes = [.. s.Episodes.Select(e => new EpisodeInfo
                    {
                        Season = e.Season,
                        Number = e.Number,
                        Title = e.Title,
                        Overview = e.Overview,
                        RuntimeMinutes = e.RuntimeMinutes,
                        AirDate = e.AirDate,
                        StillPath = Img(e.Still),
                        RelativePath = e.RelativePath,
                        FullPath = e.File is null ? null : file(e.File),
                        Progress = e.Progress,
                        Parts = [.. e.Parts.Select((p, i) => new EpisodePart(i + 1, p.RelativePath, file(p.File), p.Progress))],
                        Cast = e.Cast,
                    })],
                })],
            });
        }

        var shelves = new List<Shelf>();
        foreach (WireShelf shelf in wire.Shelves)
        {
            var items = new List<ShelfItem>();
            foreach (WireShelfItem i in shelf.Items)
            {
                if (titles.FirstOrDefault(t => t.PackId == i.Pack && t.EntryId == i.Entry) is not { } card)
                    continue;
                EpisodeInfo? episode = i.EpisodeSeason is { } es && i.EpisodeNumber is { } en
                    ? card.Seasons.SelectMany(s => s.Episodes).FirstOrDefault(e => e.Season == es && e.Number == en)
                    : null;
                FilmVersion? version = i.Version is { } rel ? card.Versions.FirstOrDefault(v => v.RelativePath == rel) : null;
                items.Add(new ShelfItem(card, i.Subtitle, i.Progress, episode, version, i.Season));
            }
            shelves.Add(new Shelf(shelf.Id, shelf.Title, items));
        }
        return new Catalog { Packs = packs, Titles = titles, Shelves = shelves, LayoutShelves = wire.LayoutShelves };
    }
}
