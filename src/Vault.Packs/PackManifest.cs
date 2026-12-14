using System.Text.Json;
using System.Text.Json.Serialization;

namespace Vault.Packs;

/// <summary>
/// pack.json: everything the engine knows about a collection. The engine reads only this contract,
/// so a pack can be added to or removed from any vault without code changes.
/// </summary>
public sealed class PackManifest
{
    public const int CurrentSchema = 1;

    /// <summary>The contract version this file was written for.</summary>
    public int Schema { get; set; } = CurrentSchema;

    /// <summary>Stable id ("xmen"). Watch progress is keyed by it, so never change it once used.</summary>
    public string Id { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string? Version { get; set; }

    /// <summary>
    /// Folders that hold the pack's media, relative to the pack folder. They may sit outside it ("../../Movies")
    /// as long as they stay inside the vault, so a pack can read media where it already is.
    /// </summary>
    public PackMediaFolders Media { get; set; } = new();

    /// <summary>
    /// Whether the app looks for episode intros and offers "Skip intro". Off ("skipIntro": false) means no intro scan,
    /// no intros.json is read, and the button never shows.
    /// </summary>
    public bool SkipIntro { get; set; } = true;

    /// <summary>
    /// The audio language every title in this pack starts in when the file has a track in it ("en"), ahead of the last
    /// language picked in the player, which then lasts only for that file. Null: the remembered pick, then the file's
    /// default (or a track in the vault's language when the default is in another).
    /// </summary>
    public string? AudioLanguage { get; set; }

    /// <summary>
    /// The subtitles every title in this pack starts with, ahead of the last pick in the player, which then lasts only
    /// for that file: "off", or a language shown when the file has it ("en"). Null: the remembered pick (off if none).
    /// </summary>
    public string? SubtitleLanguage { get; set; }

    /// <summary>
    /// How the vault's home screen starts until the viewer picks with "View" on the top bar: "shelves" (one sideways
    /// shelf per ordering and collection) or "grid" (every title of the chosen ordering in rows that scroll down).
    /// Null: shelves.
    /// </summary>
    public string? HomeView { get; set; }

    /// <summary>The viewing orders this pack offers, e.g. release and chronological. The first is the default.</summary>
    public List<PackOrdering> Orderings { get; set; } = [];

    /// <summary>Groups the home screen can filter by ("X-Men", "Street-level"). Entries list the ones they belong to.</summary>
    public List<PackCollection> Collections { get; set; } = [];

    public List<PackEntry> Entries { get; set; } = [];
}

public sealed class PackMediaFolders
{
    /// <summary>Film folders: one name ("Films") or a list. The first is where Incoming puts new films.</summary>
    [JsonConverter(typeof(FolderListConverter))]
    public List<string> Films { get; set; } = ["Films"];

    /// <summary>Series folders: one name ("Series") or a list. The first is where Incoming puts new episodes.</summary>
    [JsonConverter(typeof(FolderListConverter))]
    public List<string> Series { get; set; } = ["Series"];
}

/// <summary>Reads a folder setting written as one string or as a list of strings.</summary>
public sealed class FolderListConverter : JsonConverter<List<string>>
{
    public override List<string> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
            return [reader.GetString() ?? string.Empty];
        if (reader.TokenType != JsonTokenType.StartArray)
            throw new JsonException("Expected a folder name or a list of folder names.");

        var folders = new List<string>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.String)
                throw new JsonException("Folder lists may only hold folder names.");
            folders.Add(reader.GetString() ?? string.Empty);
        }
        return folders;
    }

    public override void Write(Utf8JsonWriter writer, List<string> value, JsonSerializerOptions options)
    {
        if (value.Count == 1)
        {
            writer.WriteStringValue(value[0]);
            return;
        }
        writer.WriteStartArray();
        foreach (string folder in value)
            writer.WriteStringValue(folder);
        writer.WriteEndArray();
    }
}

public sealed class PackCollection
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
}

public sealed class PackOrdering
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
}

[JsonConverter(typeof(JsonStringEnumConverter<PackEntryKind>))]
public enum PackEntryKind
{
    Film,
    Series,
}

/// <summary>One film or one series in the pack.</summary>
public sealed class PackEntry
{
    /// <summary>Stable id within the pack ("x2", "xmen97").</summary>
    public string Id { get; set; } = string.Empty;

    public PackEntryKind Kind { get; set; }
    public string Title { get; set; } = string.Empty;

    /// <summary>Release year (first air year for a series).</summary>
    public int? Year { get; set; }

    /// <summary>TMDB id. Checked against title and year when fetched; search is used if they disagree.</summary>
    public int? TmdbId { get; set; }

    /// <summary>
    /// For a film whose TMDB record is a series ("tv"): a two-part documentary kept as one file, such as History of the
    /// Eagles. The fetcher reads the series record and stores it as a film. Null or "movie": a TMDB film.
    /// </summary>
    public string? TmdbType { get; set; }

    /// <summary>
    /// For a series whose files are cut differently from TMDB's episodes: file episode ("s01e09", or "s04e03e" for an
    /// extra written S04E03E) to a TMDB episode. A number is an episode in the same TMDB season (the file's season, or
    /// its <see cref="SeasonMap"/> target); "s01e12" names a TMDB season and episode. In a season with any key here,
    /// files not listed get no TMDB episode (their own title, or "Episode N"), unless the entry is remapped (see
    /// <see cref="IsRemapped"/>), where they keep the same number in the mapped season.
    /// The Beatles Anthology: 9 home-video episodes against TMDB's 3 broadcast parts plus Episode Nine.
    /// </summary>
    public Dictionary<string, EpisodeRef> EpisodeMap { get; set; } = [];

    /// <summary>
    /// For a series: the file seasons this entry owns; empty means all. Lets one show folder feed two entries, such as
    /// Kitchen Nightmares 2007 (seasons 1–7) and its 2023 revival (seasons 8–9), which TMDB keeps as separate shows.
    /// </summary>
    public List<int> Seasons { get; set; } = [];

    /// <summary>
    /// For a series numbered differently from TMDB: file season ("8") to TMDB season (1). The app keeps showing the file
    /// season numbers; only the TMDB lookup moves. A key with no files lists that TMDB season as not in the vault.
    /// </summary>
    public Dictionary<string, int> SeasonMap { get; set; } = [];

    /// <summary>
    /// For a series whose files are numbered from the first episode with no season ("Dragon Ball Z 101 …"): file episode
    /// N is the Nth TMDB episode counted across seasons 1 onward, so the app shows TMDB's seasons. Files past TMDB's
    /// last episode stay at the end of the last season. Not used together with <see cref="SeasonMap"/> or
    /// <see cref="EpisodeMap"/>.
    /// </summary>
    public bool AbsoluteEpisodes { get; set; }

    /// <summary>
    /// True when the entry's seasons are laid out by the files rather than by TMDB: it has a <see cref="SeasonMap"/>, an
    /// <see cref="EpisodeMap"/> target in another season, or an extra ("s04e03e") in its map.
    /// </summary>
    [JsonIgnore]
    public bool IsRemapped => SeasonMap.Count > 0 || EpisodeMap.Values.Any(v => v.Season is not null)
        || EpisodeMap.Keys.Any(k => k.EndsWith('e') || k.EndsWith('E'));

    /// <summary>Other names files may use ("X2: X-Men United").</summary>
    public List<string> Aliases { get; set; } = [];

    /// <summary>Position in each ordering, keyed by ordering id. An entry missing from an ordering is left out of it.</summary>
    public Dictionary<string, int> Order { get; set; } = [];

    /// <summary>
    /// Where a series' later seasons sit in an ordering, keyed by ordering id, then season number ("2").
    /// Seasons not listed sit at the entry's own position. Lets a story order put each season in its own place.
    /// </summary>
    public Dictionary<string, Dictionary<string, int>> SeasonOrder { get; set; } = [];

    /// <summary>Collection ids this entry belongs to.</summary>
    public List<string> Collections { get; set; } = [];

    /// <summary>Theme key for era-reactive theming (Phase 4).</summary>
    public string? Era { get; set; }

    /// <summary>Timeline branch id for the timeline map (Phase 4).</summary>
    public string? Branch { get; set; }

    /// <summary>True when the collection is complete without it; missing optional entries are not flagged.</summary>
    public bool Optional { get; set; }
}
