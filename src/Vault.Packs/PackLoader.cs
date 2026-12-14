using System.Text.Json;
using System.Text.RegularExpressions;
using Vault.Core;

namespace Vault.Packs;

/// <summary>A pack folder that was read. <see cref="Manifest"/> is null when pack.json could not be used.</summary>
public sealed record LoadedPack(string Directory, PackManifest? Manifest, IReadOnlyList<string> Errors)
{
    public bool IsValid => Manifest is not null && Errors.Count == 0;
    public string CacheDir => Path.Combine(Directory, ".cache");
    public string MetadataDir => Path.Combine(CacheDir, "metadata");
    public string ArtDir => Path.Combine(CacheDir, "art");

    /// <summary>Every film folder, as full paths. Media in them is read in place and never changed.</summary>
    public IReadOnlyList<string> FilmDirs => Resolve(Manifest?.Media.Films, "Films");

    /// <summary>Every series folder, as full paths.</summary>
    public IReadOnlyList<string> SeriesDirs => Resolve(Manifest?.Media.Series, "Series");

    /// <summary>The first film folder: where Incoming puts new films.</summary>
    public string FilmsDir => FilmDirs[0];

    /// <summary>The first series folder: where Incoming puts new episodes.</summary>
    public string SeriesDir => SeriesDirs[0];

    private IReadOnlyList<string> Resolve(List<string>? folders, string fallback)
    {
        var list = (folders is { Count: > 0 } ? folders : [fallback])
            .Select(f => Path.GetFullPath(Path.Combine(Directory, f.Replace('/', Path.DirectorySeparatorChar))))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return list;
    }
}

public static partial class PackLoader
{
    public const string ManifestFileName = "pack.json";

    /// <summary>Every folder under Packs that has a pack.json, sorted by folder name.</summary>
    public static IReadOnlyList<LoadedPack> LoadAll(VaultPaths paths)
    {
        if (!Directory.Exists(paths.PacksDir))
            return [];

        var packs = Directory.EnumerateDirectories(paths.PacksDir)
            .Where(dir => File.Exists(Path.Combine(dir, ManifestFileName)))
            .OrderBy(dir => dir, StringComparer.OrdinalIgnoreCase)
            .Select(Load)
            .ToList();

        // Two folders claiming the same id would share watch progress; refuse the later ones.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < packs.Count; i++)
        {
            // Media folders may sit outside the pack, but never outside the vault, or the vault would stop being portable.
            if (packs[i].Manifest is not null)
            {
                var outside = packs[i].FilmDirs.Concat(packs[i].SeriesDirs).Where(dir => !IsInside(paths.Root, dir)).ToList();
                if (outside.Count > 0)
                    packs[i] = packs[i] with { Errors = [.. packs[i].Errors, .. outside.Select(dir => $"Media folder \"{dir}\" is outside the vault.")] };
            }

            if (packs[i].Manifest is { } manifest && !seen.Add(manifest.Id))
                packs[i] = packs[i] with { Errors = [.. packs[i].Errors, $"Another pack already uses the id \"{manifest.Id}\"."] };
        }
        return packs;
    }

    /// <summary>True when <paramref name="path"/> is <paramref name="root"/> or a folder inside it.</summary>
    public static bool IsInside(string root, string path)
    {
        string relative = Path.GetRelativePath(Path.GetFullPath(root), Path.GetFullPath(path));
        return relative == "." || (!Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal));
    }

    public static LoadedPack Load(string packDirectory)
    {
        string manifestPath = Path.Combine(packDirectory, ManifestFileName);
        PackManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<PackManifest>(File.ReadAllText(manifestPath), VaultConfig.JsonOptions);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return new LoadedPack(packDirectory, null, [$"pack.json could not be read: {ex.Message}"]);
        }

        if (manifest is null)
            return new LoadedPack(packDirectory, null, ["pack.json is empty."]);
        return new LoadedPack(packDirectory, manifest, Validate(manifest));
    }

    public static List<string> Validate(PackManifest manifest)
    {
        var errors = new List<string>();
        if (manifest.Schema > PackManifest.CurrentSchema)
            errors.Add($"pack.json uses schema {manifest.Schema}; this app understands up to {PackManifest.CurrentSchema}.");
        if (!IdPattern().IsMatch(manifest.Id))
            errors.Add($"Pack id \"{manifest.Id}\" must be lower-case letters, digits and dashes.");
        if (string.IsNullOrWhiteSpace(manifest.Name))
            errors.Add("Pack name is missing.");
        if (manifest.AudioLanguage is { } audio && !System.Text.RegularExpressions.Regex.IsMatch(audio, "^[a-z]{2,3}(-[A-Za-z]{2})?$"))
            errors.Add($"audioLanguage \"{audio}\" must be a language code such as \"en\".");
        if (manifest.SubtitleLanguage is { } subs && subs != "off" && !System.Text.RegularExpressions.Regex.IsMatch(subs, "^[a-z]{2,3}(-[A-Za-z]{2})?$"))
            errors.Add($"subtitleLanguage \"{subs}\" must be \"off\" or a language code such as \"en\".");
        if (manifest.HomeView is { } view && view is not ("shelves" or "grid"))
            errors.Add($"homeView \"{view}\" must be \"shelves\" or \"grid\".");

        foreach (string folder in manifest.Media.Films.Concat(manifest.Media.Series))
        {
            if (string.IsNullOrWhiteSpace(folder))
                errors.Add("A media folder name is empty.");
            else if (Path.IsPathRooted(folder) || folder.Contains(':'))
                errors.Add($"Media folder \"{folder}\" must be relative to the pack folder, so the vault can move.");
        }

        var orderingIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (PackOrdering ordering in manifest.Orderings)
        {
            if (!orderingIds.Add(ordering.Id))
                errors.Add($"Ordering \"{ordering.Id}\" is listed twice.");
        }

        var collectionIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (PackCollection collection in manifest.Collections)
        {
            if (!IdPattern().IsMatch(collection.Id))
                errors.Add($"Collection id \"{collection.Id}\" must be lower-case letters, digits and dashes.");
            if (!collectionIds.Add(collection.Id))
                errors.Add($"Collection \"{collection.Id}\" is listed twice.");
        }

        var entryIds = new HashSet<string>(StringComparer.Ordinal);
        var titleKeys = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (PackEntry entry in manifest.Entries)
        {
            if (!IdPattern().IsMatch(entry.Id))
                errors.Add($"Entry id \"{entry.Id}\" must be lower-case letters, digits and dashes.");
            if (!entryIds.Add(entry.Id))
                errors.Add($"Entry id \"{entry.Id}\" is used twice.");
            if (string.IsNullOrWhiteSpace(entry.Title))
                errors.Add($"Entry \"{entry.Id}\" has no title.");
            if (entry.TmdbType is not (null or "movie" or "tv"))
                errors.Add($"Entry \"{entry.Id}\" has tmdbType \"{entry.TmdbType}\"; use \"movie\" or \"tv\".");
            else if (entry.TmdbType == "tv" && entry.Kind != PackEntryKind.Film)
                errors.Add($"Entry \"{entry.Id}\" is a series; tmdbType \"tv\" is only for films.");
            if (entry.EpisodeMap.Count > 0 && entry.Kind != PackEntryKind.Series)
                errors.Add($"Entry \"{entry.Id}\" has an episodeMap but is not a series.");
            foreach (string key in entry.EpisodeMap.Keys.Where(k => !EpisodeKey().IsMatch(k)))
                errors.Add($"Entry \"{entry.Id}\" has episodeMap key \"{key}\"; use the form \"s01e09\" (or \"s01e09e\" for an extra).");
            foreach (var (key, target) in entry.EpisodeMap.Where(m => m.Value.Episode < 0 || m.Value.Season < 0))
                errors.Add($"Entry \"{entry.Id}\" maps \"{key}\" to \"{target}\", which is not an episode.");
            if (entry.AbsoluteEpisodes && entry.Kind != PackEntryKind.Series)
                errors.Add($"Entry \"{entry.Id}\" has absoluteEpisodes but is not a series.");
            if (entry.AbsoluteEpisodes && (entry.SeasonMap.Count > 0 || entry.EpisodeMap.Count > 0))
                errors.Add($"Entry \"{entry.Id}\" has absoluteEpisodes and a seasonMap or episodeMap; use one or the other.");
            if ((entry.Seasons.Count > 0 || entry.SeasonMap.Count > 0) && entry.Kind != PackEntryKind.Series)
                errors.Add($"Entry \"{entry.Id}\" has seasons or a seasonMap but is not a series.");
            foreach (var (season, target) in entry.SeasonMap)
            {
                if (!int.TryParse(season, out int number) || number < 0 || target < 0)
                    errors.Add($"Entry \"{entry.Id}\" has seasonMap \"{season}\": {target}; both must be season numbers.");
                else if (entry.Seasons.Count > 0 && !entry.Seasons.Contains(number))
                    errors.Add($"Entry \"{entry.Id}\" maps season {number}, which is not one of its seasons.");
            }
            foreach (string orderingId in entry.Order.Keys)
            {
                if (!orderingIds.Contains(orderingId))
                    errors.Add($"Entry \"{entry.Id}\" uses unknown ordering \"{orderingId}\".");
            }
            foreach (var (orderingId, seasons) in entry.SeasonOrder)
            {
                if (entry.Kind != PackEntryKind.Series)
                    errors.Add($"Entry \"{entry.Id}\" is a film but has season positions.");
                if (!orderingIds.Contains(orderingId))
                    errors.Add($"Entry \"{entry.Id}\" uses unknown ordering \"{orderingId}\" for its seasons.");
                foreach (string season in seasons.Keys)
                {
                    if (!int.TryParse(season, out int number) || number < 0)
                        errors.Add($"Entry \"{entry.Id}\" has a season position for \"{season}\", which is not a season number.");
                }
            }
            foreach (string collectionId in entry.Collections)
            {
                if (!collectionIds.Contains(collectionId))
                    errors.Add($"Entry \"{entry.Id}\" uses unknown collection \"{collectionId}\".");
            }

            // The same name and year on two entries would make file matching ambiguous.
            foreach (string name in entry.Aliases.Prepend(entry.Title))
            {
                string key = $"{entry.Kind}|{TitleText.Normalize(name)}|{entry.Year}";
                if (titleKeys.TryGetValue(key, out string? other) && other != entry.Id)
                    errors.Add($"Entries \"{other}\" and \"{entry.Id}\" share the name \"{name}\".");
                titleKeys[key] = entry.Id;
            }
        }
        return errors;
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9-]*$")]
    private static partial Regex IdPattern();

    [GeneratedRegex("^[sS][0-9]{2}[eE][0-9]{2}[eE]?$")]
    private static partial Regex EpisodeKey();
}
