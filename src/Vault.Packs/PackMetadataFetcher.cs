using System.Text.Json;
using System.Text.Json.Nodes;
using Vault.Core;
using Vault.Core.Metadata;

namespace Vault.Packs;

public enum FetchStatus
{
    /// <summary>Downloaded now.</summary>
    Fetched,
    /// <summary>Already cached; nothing downloaded.</summary>
    Cached,
    /// <summary>The pack's TMDB id pointed at a different title, so search found the right one.</summary>
    Corrected,
    Failed,
}

public sealed record FetchReport(string EntryId, FetchStatus Status, int? TmdbId, string Message);

/// <summary>
/// Downloads TMDB metadata and artwork for every entry of a pack, once, into the pack's .cache folder:
///   .cache/metadata/{entry}.json            TMDB's movie or series record (readable, Jellyfin style)
///   .cache/metadata/{entry}/season-01.json  one file per season, for series
///   .cache/art/{entry}/poster.jpg, backdrop.jpg, logo.png, s01e01.jpg (episode stills)
/// After that the app needs no internet. Use refresh to download again.
/// </summary>
public sealed class PackMetadataFetcher(TmdbClient tmdb)
{
    private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true };

    public async Task<IReadOnlyList<FetchReport>> FetchAsync(LoadedPack pack, bool refresh = false, CancellationToken ct = default)
    {
        PackManifest manifest = pack.Manifest ?? throw new ArgumentException("The pack has no usable pack.json.", nameof(pack));
        var reports = new List<FetchReport>();
        foreach (PackEntry entry in manifest.Entries)
        {
            try
            {
                reports.Add(entry.Kind == PackEntryKind.Film
                    ? await FetchFilmAsync(pack, entry, refresh, ct)
                    : await FetchSeriesAsync(pack, entry, refresh, ct));
            }
            catch (Exception ex) when (ex is TmdbException or HttpRequestException or JsonException or IOException
                                       || (ex is TaskCanceledException && !ct.IsCancellationRequested)) // a request timing out
            {
                reports.Add(new FetchReport(entry.Id, FetchStatus.Failed, entry.TmdbId, ex.Message));
                if (ex is TmdbException { Status: System.Net.HttpStatusCode.Unauthorized })
                    break; // Every other entry would fail the same way.
            }
        }
        return reports;
    }

    private async Task<FetchReport> FetchFilmAsync(LoadedPack pack, PackEntry entry, bool refresh, CancellationToken ct)
    {
        string metadataPath = Path.Combine(pack.MetadataDir, entry.Id + ".json");
        if (!refresh && File.Exists(metadataPath))
            return new FetchReport(entry.Id, FetchStatus.Cached, entry.TmdbId, "Already cached.");

        bool corrected = false;
        bool tv = entry.TmdbType == "tv";
        async Task<JsonObject> Get(int tmdbId) =>
            tv ? SeriesAsFilm(Parse(await tmdb.GetTvJsonAsync(tmdbId, ct))) : Parse(await tmdb.GetMovieJsonAsync(tmdbId, ct));

        JsonObject? movie = null;
        if (entry.TmdbId is { } id)
        {
            movie = await Get(id);
            if (!Agrees(entry, Str(movie, "title"), Str(movie, "original_title"), TmdbClient.YearOf(Str(movie, "release_date"))))
                movie = null;
        }
        if (movie is null)
        {
            TmdbSearchHit hit = await SearchAsync(entry, ct, tv);
            movie = await Get(hit.Id);
            corrected = entry.TmdbId is { } pinned && pinned != hit.Id;
        }

        int tmdbId = movie["id"]!.GetValue<int>();
        string artDir = Path.Combine(pack.ArtDir, entry.Id);
        await DownloadAsync(Str(movie, "poster_path"), "w780", Path.Combine(artDir, "poster"), ct);
        await DownloadAsync(Str(movie, "backdrop_path"), "original", Path.Combine(artDir, "backdrop"), ct);
        await DownloadAsync(BestLogo(movie), "w500", Path.Combine(artDir, "logo"), ct);
        // The film record is written last, so a fetch that fails halfway (an image timing out) is retried next time.
        await SaveJsonAsync(metadataPath, movie, ct);

        return corrected
            ? new FetchReport(entry.Id, FetchStatus.Corrected, tmdbId, $"pack.json has TMDB id {entry.TmdbId}, but that is not \"{entry.Title}\"; used {tmdbId}. Update pack.json.")
            : new FetchReport(entry.Id, FetchStatus.Fetched, tmdbId, Str(movie, "title") ?? entry.Title);
    }

    /// <summary>
    /// A TMDB series record in the shape of a film record, for a film entry with tmdbType "tv": name, first air date,
    /// episode length and the series' cast (first role per person) under the film field names the catalog reads.
    /// </summary>
    public static JsonObject SeriesAsFilm(JsonObject show)
    {
        show["title"] = Str(show, "name");
        show["original_title"] = Str(show, "original_name");
        show["release_date"] = Str(show, "first_air_date");
        if (show["episode_run_time"]?.AsArray().Select(n => n?.GetValue<int>() ?? 0).FirstOrDefault(n => n > 0) is > 0 and var minutes)
            show["runtime"] = minutes;
        var cast = new JsonArray();
        foreach (JsonNode? person in show["aggregate_credits"]?["cast"]?.AsArray() ?? [])
        {
            cast.Add(new JsonObject
            {
                ["name"] = person?["name"]?.GetValue<string>(),
                ["character"] = person?["roles"]?.AsArray().FirstOrDefault()?["character"]?.GetValue<string>() ?? "",
            });
        }
        show["credits"] = new JsonObject { ["cast"] = cast };
        return show;
    }

    private async Task<FetchReport> FetchSeriesAsync(LoadedPack pack, PackEntry entry, bool refresh, CancellationToken ct)
    {
        string metadataPath = Path.Combine(pack.MetadataDir, entry.Id + ".json");
        if (!refresh && File.Exists(metadataPath))
            return new FetchReport(entry.Id, FetchStatus.Cached, entry.TmdbId, "Already cached.");

        bool corrected = false;
        JsonObject? show = null;
        if (entry.TmdbId is { } id)
        {
            show = Parse(await tmdb.GetTvJsonAsync(id, ct));
            if (!Agrees(entry, Str(show, "name"), Str(show, "original_name"), TmdbClient.YearOf(Str(show, "first_air_date"))))
                show = null;
        }
        if (show is null)
        {
            TmdbSearchHit hit = await SearchAsync(entry, ct, tv: true);
            show = Parse(await tmdb.GetTvJsonAsync(hit.Id, ct));
            corrected = entry.TmdbId is { } pinned && pinned != hit.Id;
        }

        int tmdbId = show["id"]!.GetValue<int>();
        string artDir = Path.Combine(pack.ArtDir, entry.Id);
        await DownloadAsync(Str(show, "poster_path"), "w780", Path.Combine(artDir, "poster"), ct);
        await DownloadAsync(Str(show, "backdrop_path"), "original", Path.Combine(artDir, "backdrop"), ct);
        await DownloadAsync(BestLogo(show), "w500", Path.Combine(artDir, "logo"), ct);

        int episodes = 0;
        foreach (JsonNode? seasonNode in show["seasons"]?.AsArray() ?? [])
        {
            int number = seasonNode?["season_number"]?.GetValue<int>() ?? 0;
            // Specials only when the pack points a file at one ("episodeMap": {"s01e08": "s00e02"}).
            if (number < 0 || (number == 0 && !UsesSpecials(entry)))
                continue;
            JsonObject season = Parse(await tmdb.GetSeasonJsonAsync(tmdbId, number, ct));
            await SaveJsonAsync(Path.Combine(pack.MetadataDir, entry.Id, $"season-{number:00}.json"), season, ct);
            await DownloadAsync(Str(season, "poster_path"), "w500", Path.Combine(artDir, $"season-{number:00}"), ct);
            foreach (JsonNode? episode in season["episodes"]?.AsArray() ?? [])
            {
                int e = episode?["episode_number"]?.GetValue<int>() ?? 0;
                await DownloadAsync(episode?["still_path"]?.GetValue<string>(), "w300", Path.Combine(artDir, $"s{number:00}e{e:00}"), ct);
                episodes++;
            }
        }

        // The series record is written last, so a fetch that fails halfway is retried next time.
        await SaveJsonAsync(metadataPath, show, ct);
        string summary = $"{Str(show, "name") ?? entry.Title}, {episodes} episodes";
        return corrected
            ? new FetchReport(entry.Id, FetchStatus.Corrected, tmdbId, $"pack.json has TMDB id {entry.TmdbId}, but that is not \"{entry.Title}\"; used {tmdbId}. Update pack.json. ({summary})")
            : new FetchReport(entry.Id, FetchStatus.Fetched, tmdbId, summary);
    }

    private async Task<TmdbSearchHit> SearchAsync(PackEntry entry, CancellationToken ct, bool tv)
    {
        IReadOnlyList<TmdbSearchHit> hits = tv
            ? await tmdb.SearchTvAsync(entry.Title, entry.Year, ct)
            : await tmdb.SearchMovieAsync(entry.Title, entry.Year, ct);
        TmdbSearchHit? best = hits.FirstOrDefault(h => Agrees(entry, h.Title, h.OriginalTitle, h.Year));

        // The year in a file name is often the year it was filmed or aired, not TMDB's release year
        // ("Ziggy Stardust ... 1973", released 1979): search again without the year and take the same title, the one
        // nearest the file's year, so a remake is not swapped for the original ("The Toxic Avenger (2023)", which TMDB
        // dates 2025, is not the 1984 film).
        if (best is null && entry.Year is { } fileYear)
        {
            IReadOnlyList<TmdbSearchHit> anyYear = tv
                ? await tmdb.SearchTvAsync(entry.Title, null, ct)
                : await tmdb.SearchMovieAsync(entry.Title, null, ct);
            best = anyYear.Where(h => Agrees(entry, h.Title, h.OriginalTitle, year: null))
                .OrderBy(h => h.Year is { } y ? Math.Abs(y - fileYear) : int.MaxValue)
                .FirstOrDefault();
        }

        best ??= hits.FirstOrDefault(h => entry.Year is null || h.Year == entry.Year);
        return best ?? throw new TmdbException($"TMDB has no {(tv ? "series" : "film")} matching \"{entry.Title}\" ({entry.Year}).");
    }

    /// <summary>True when a TMDB record is the pack entry: same normalized title (or alias) and a year within one.</summary>
    public static bool Agrees(PackEntry entry, string? title, string? originalTitle, int? year)
    {
        var names = entry.Aliases.Prepend(entry.Title).Select(TitleText.Normalize).ToHashSet(StringComparer.Ordinal);
        bool titleOk = names.Contains(TitleText.Normalize(title)) || names.Contains(TitleText.Normalize(originalTitle));
        bool yearOk = entry.Year is null || year is null || Math.Abs(entry.Year.Value - year.Value) <= 1;
        return titleOk && yearOk;
    }

    /// <summary>The English (or language-free) logo with the most votes, preferring PNG over SVG.</summary>
    /// <summary>True when the entry maps a file to TMDB's specials (season 0), so that season is fetched too.</summary>
    public static bool UsesSpecials(PackEntry entry) =>
        entry.EpisodeMap.Values.Any(v => v.Season == 0) || entry.SeasonMap.Values.Any(v => v == 0);

    private static string? BestLogo(JsonObject record) =>
        record["images"]?["logos"]?.AsArray()
            .Where(l => l?["file_path"] is not null)
            .OrderByDescending(l => l!["iso_639_1"]?.GetValue<string>() == "en")
            .ThenByDescending(l => l!["file_path"]!.GetValue<string>().EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(l => l!["vote_average"]?.GetValue<double>() ?? 0)
            .Select(l => l!["file_path"]!.GetValue<string>())
            .FirstOrDefault();

    private async Task DownloadAsync(string? filePath, string size, string targetWithoutExtension, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(filePath))
            return;
        string target = targetWithoutExtension + Path.GetExtension(filePath);
        // Big images (an "original" backdrop) can time out on a slow connection: try three times before giving up.
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                byte[] bytes = await tmdb.GetImageAsync(filePath, size, ct);
                await AtomicFile.WriteAllBytesAsync(target, bytes, ct);
                return;
            }
            catch (Exception ex) when (attempt < 3 && !ct.IsCancellationRequested && ex is TaskCanceledException or HttpRequestException)
            {
                await Task.Delay(TimeSpan.FromSeconds(2 * attempt), ct);
            }
        }
    }

    private static async Task SaveJsonAsync(string path, JsonObject json, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await AtomicFile.WriteAllBytesAsync(path, JsonSerializer.SerializeToUtf8Bytes(json, Pretty), ct);
    }

    private static JsonObject Parse(string json) =>
        JsonNode.Parse(json) as JsonObject ?? throw new JsonException("TMDB returned something that is not a JSON object.");

    private static string? Str(JsonObject record, string field) =>
        record[field] is JsonValue value && value.TryGetValue(out string? s) ? s : null;
}
