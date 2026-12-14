using System.Globalization;
using System.Text.Json.Nodes;
using Vault.Core;
using Vault.Packs;

namespace Vault.Library;

/// <summary>
/// Builds what the UI shows from three local sources: each pack's pack.json, the vault database
/// (files and watch progress) and the TMDB files cached in the pack. Works with no metadata at all:
/// titles then fall back to pack.json and the UI draws placeholder art.
/// </summary>
public static class CatalogBuilder
{
    /// <summary>
    /// Builds the catalog. <paramref name="layout"/> is the owner's layout from the vault's config.json: each pack's
    /// shelves (Series and the collections; the orderings are picked, not moved) follow its order, names and hidden
    /// shelves. Null: the pack's own.
    /// </summary>
    public static Catalog Build(VaultPaths paths, LibraryDb db, VaultLayout? layout = null)
    {
        var packs = PackLoader.LoadAll(paths).Where(p => p.IsValid).ToList();
        var titles = new List<TitleCard>();
        var shelves = new List<Shelf>();
        var layoutShelves = new List<LayoutShelf>();
        var continueWatching = new List<(DateTime When, ShelfItem Item)>();

        foreach (LoadedPack pack in packs)
        {
            PackManifest manifest = pack.Manifest!;
            var items = db.GetItems(manifest.Id).ToLookup(i => i.EntryId);
            var progress = db.GetAllProgress(manifest.Id).ToDictionary(p => p.RelativePath, StringComparer.Ordinal);

            var packTitles = manifest.Entries
                .Select(entry => entry.Kind == PackEntryKind.Film
                    ? BuildFilm(pack, entry, items[entry.Id], progress)
                    : BuildSeries(pack, entry, items[entry.Id], progress))
                // Optional titles stay hidden (shelves, timeline, everywhere) until their files are in the vault.
                .Where(t => t.InVault || !t.Entry.Optional)
                .ToList();
            titles.AddRange(packTitles);
            continueWatching.AddRange(ContinueWatching(packTitles));

            foreach (PackOrdering ordering in manifest.Orderings)
            {
                var ordered = OrderingItems(packTitles, ordering.Id);
                if (ordered.Count > 0)
                    shelves.Add(new Shelf($"{manifest.Id}:{ordering.Id}", packs.Count > 1 ? $"{manifest.Name} · {ordering.Name}" : ordering.Name, ordered));
            }

            // The pack's own shelves, by their id within the pack ("series", "collection:annabelle"), in pack order.
            var packShelves = new List<(string Id, string Name, IReadOnlyList<ShelfItem> Items)>();

            // A pack with its own "series" collection (Docuseries) gets that shelf instead of this one.
            var series = packTitles.Where(t => t.Kind == PackEntryKind.Series).ToList();
            if (series.Count > 0 && !manifest.Collections.Any(c => c.Id == "series"))
                packShelves.Add(("series", "Series", series.Select(t => new ShelfItem(t, t.MetaLine, null)).ToList()));

            // One shelf per collection, in release order (or the pack's first ordering).
            string? byRelease = manifest.Orderings.FirstOrDefault(o => o.Id == "release")?.Id ?? manifest.Orderings.FirstOrDefault()?.Id;
            foreach (PackCollection collection in manifest.Collections)
            {
                var members = packTitles
                    .Where(t => t.Entry.Collections.Contains(collection.Id))
                    .OrderBy(t => byRelease is not null && t.Entry.Order.TryGetValue(byRelease, out int pos) ? pos : int.MaxValue)
                    .Select(t => new ShelfItem(t, t.InVault ? t.Year?.ToString() : "Not in vault", FilmProgress(t)))
                    .ToList();
                if (members.Count > 0)
                    packShelves.Add(($"collection:{collection.Id}", collection.Name, members));
            }

            PackLayout packLayout = layout?.For(manifest.Id) ?? new PackLayout();
            var byId = packShelves.ToDictionary(s => s.Id, StringComparer.Ordinal);
            foreach (string id in VaultLayout.Arrange(packLayout, packShelves.Select(s => s.Id).ToList()))
            {
                var (_, packName, shelfItems) = byId[id];
                string name = packLayout.NameOf(id, packName);
                bool hidden = packLayout.IsHidden(id);
                layoutShelves.Add(new LayoutShelf(manifest.Id, id, manifest.Name, packName, name, hidden, shelfItems.Count));
                if (!hidden)
                    shelves.Add(new Shelf($"{manifest.Id}:{id}", name, shelfItems));
            }
        }

        if (continueWatching.Count > 0)
        {
            shelves.Insert(0, new Shelf("continue", "Continue Watching",
                continueWatching.OrderByDescending(c => c.When).Select(c => c.Item).ToList()));
        }

        return new Catalog { Packs = packs, Titles = titles, Shelves = shelves, LayoutShelves = layoutShelves };
    }

    /// <summary>
    /// Films and episodes started but not finished, plus "on deck": the next episode after the last
    /// one finished in a series. Newest activity first.
    /// </summary>
    /// <summary>
    /// The titles in one ordering. A series whose seasons the pack places apart ("seasonOrder") gets one tile per
    /// placement: the seasons not placed elsewhere sit at the series' own position, each placed season at its own.
    /// </summary>
    public static List<ShelfItem> OrderingItems(IEnumerable<TitleCard> titles, string orderingId)
    {
        var placed = new List<(int Position, ShelfItem Item)>();
        foreach (TitleCard t in titles)
        {
            string subtitle = t.InVault ? t.Year?.ToString() ?? "" : "Not in vault";
            if (t.Kind == PackEntryKind.Series && t.Entry.SeasonOrder.TryGetValue(orderingId, out var seasons) && seasons.Count > 0)
            {
                var own = seasons.Keys.Select(int.Parse).ToHashSet();
                if (t.Entry.Order.TryGetValue(orderingId, out int position))
                {
                    int first = t.Seasons.Select(s => s.Number).Where(n => n > 0 && !own.Contains(n)).DefaultIfEmpty(1).Min();
                    placed.Add((position, new ShelfItem(t, SeasonLabel(t, first), null, Season: first)));
                }
                foreach (var (season, pos) in seasons)
                    placed.Add((pos, new ShelfItem(t, SeasonLabel(t, int.Parse(season)), null, Season: int.Parse(season))));
            }
            else if (t.Entry.Order.TryGetValue(orderingId, out int position))
            {
                placed.Add((position, new ShelfItem(t, subtitle, FilmProgress(t))));
            }
        }
        return placed.OrderBy(p => p.Position).Select(p => p.Item).ToList();
    }

    private static string SeasonLabel(TitleCard t, int season) =>
        t.Seasons.Any(s => s.Number == season && s.Episodes.Any(e => e.InVault)) ? $"Season {season}" : $"Season {season} · not in vault";

    private static IEnumerable<(DateTime, ShelfItem)> ContinueWatching(IEnumerable<TitleCard> titles)
    {
        foreach (TitleCard title in titles)
        {
            if (title.Kind == PackEntryKind.Film)
            {
                foreach (FilmVersion version in title.Versions)
                {
                    if (version.Progress is { InProgress: true } p)
                        yield return (p.UpdatedUtc, new ShelfItem(title, Remaining(p), Fraction(p), Version: version));
                }
                continue;
            }

            var episodes = title.Seasons.Where(s => s.Number > 0).SelectMany(s => s.Episodes).Where(e => e.InVault).ToList();
            EpisodeInfo? latest = episodes.Where(e => e.Progress is not null).MaxBy(e => e.Progress!.UpdatedUtc);
            if (latest?.Progress is not { } last)
                continue;
            if (last.InProgress)
            {
                yield return (last.UpdatedUtc, new ShelfItem(title, $"{latest.Code} · {Remaining(last)}", Fraction(last), latest));
                continue;
            }
            EpisodeInfo? next = episodes.SkipWhile(e => e != latest).Skip(1).FirstOrDefault(e => e.Progress is not { Watched: true });
            if (next is not null)
                yield return (last.UpdatedUtc, new ShelfItem(title, $"Up next · {next.Code}", null, next));
        }
    }

    private static TitleCard BuildFilm(LoadedPack pack, PackEntry entry, IEnumerable<LibraryItem> files, IReadOnlyDictionary<string, WatchProgress> progress)
    {
        JsonObject? movie = ReadJson(Path.Combine(pack.MetadataDir, entry.Id + ".json"));
        var ordered = files
            .OrderBy(f => f.Edition is null ? 0 : 1).ThenBy(f => f.Edition, StringComparer.OrdinalIgnoreCase)
            .ThenBy(f => f.RelativePath, StringComparer.OrdinalIgnoreCase).ToList();
        // Two copies with the same edition (a film kept as both .mkv and .mp4) are told apart by file type.
        var shared = ordered.GroupBy(f => f.Edition ?? "Standard", StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var versions = ordered
            .Select(f => new FilmVersion(
                shared.Contains(f.Edition ?? "Standard")
                    ? $"{f.Edition ?? "Standard"} · {Path.GetExtension(f.RelativePath).TrimStart('.').ToUpperInvariant()}"
                    : f.Edition ?? "Standard",
                f.RelativePath,
                VaultPaths.FromStored(pack.Directory, f.RelativePath),
                progress.GetValueOrDefault(f.RelativePath)))
            .ToList();

        return new TitleCard
        {
            PackId = pack.Manifest!.Id,
            Entry = entry,
            Title = Str(movie, "title") ?? entry.Title,
            Year = Metadata.TmdbYear(Str(movie, "release_date")) ?? entry.Year,
            Tagline = NullIfEmpty(Str(movie, "tagline")),
            Overview = NullIfEmpty(Str(movie, "overview")),
            RuntimeMinutes = Int(movie, "runtime"),
            Certification = MovieCertification(movie),
            Rating = Dbl(movie, "vote_average"),
            Genres = Genres(movie),
            Cast = MovieCast(movie),
            PosterPath = Art(pack, entry.Id, "poster"),
            BackdropPath = Art(pack, entry.Id, "backdrop"),
            LogoPath = Art(pack, entry.Id, "logo"),
            Versions = versions,
        };
    }

    private static TitleCard BuildSeries(LoadedPack pack, PackEntry entry, IEnumerable<LibraryItem> files, IReadOnlyDictionary<string, WatchProgress> progress)
    {
        JsonObject? show = ReadJson(Path.Combine(pack.MetadataDir, entry.Id + ".json"));

        // Files by (season, episode). A double episode file (S01E09E10) covers both numbers. An episode split over several
        // files ("S01E01.Part1", "Part2") is listed once, by its first part; partsOf holds every part, in order.
        var episodeFiles = files.Where(f => f.Season is not null && f.Episode is not null)
            .Select(f => (File: f, Part: PartOf(f))).OrderBy(x => x.Part ?? 0).ToList();
        var partsOf = new Dictionary<string, IReadOnlyList<(int Part, LibraryItem File)>>();
        foreach (var group in episodeFiles.Where(x => x.Part is not null).GroupBy(x => (x.File.Season, x.File.Episode)))
        {
            var parts = group.Select(x => (x.Part!.Value, x.File)).ToList();
            if (parts.Count > 1)
                foreach (var (_, file) in parts)
                    partsOf[file.RelativePath] = parts;
        }
        if (entry.IsRemapped)
            return SeriesCard(pack, entry, show, RemappedSeasons(pack, entry, episodeFiles.Select(x => x.File), partsOf, progress));

        var seasonFiles = Directory.Exists(Path.Combine(pack.MetadataDir, entry.Id))
            ? Directory.GetFiles(Path.Combine(pack.MetadataDir, entry.Id), "season-*.json").Order(StringComparer.Ordinal).ToList()
            : [];
        Func<int, int, (int, int)> place = entry.AbsoluteEpisodes ? AbsolutePlacer(seasonFiles) : (s, e) => (s, e);

        var byEpisode = new Dictionary<(int, int), LibraryItem>();
        foreach (LibraryItem file in episodeFiles.Select(x => x.File))
        {
            for (int e = file.Episode!.Value; e <= (file.EpisodeEnd ?? file.Episode.Value); e++)
                byEpisode.TryAdd(place(file.Season!.Value, e), file);
        }

        var seasons = new List<SeasonInfo>();
        var described = new HashSet<(int, int)>();
        foreach (string seasonFile in seasonFiles)
        {
            JsonObject? season = ReadJson(seasonFile);
            if (season is null)
                continue;
            int number = Int(season, "season_number") ?? 0;
            IReadOnlyList<CastMember> seasonCast = CastFrom(season["credits"]?["cast"]);
            var tmdbEpisodes = (season["episodes"]?.AsArray() ?? []).OfType<JsonObject>().ToList();
            var episodes = new List<EpisodeInfo>();
            if ((MapByPack(entry, number, tmdbEpisodes, byEpisode) ?? MatchByTitle(number, tmdbEpisodes, byEpisode)) is { } byTitle)
            {
                // The files are numbered differently from TMDB (extra parts, a bonus interview): the files set the list,
                // each with the TMDB episode its own title names, else the same-numbered one nobody else took.
                foreach ((int e, LibraryItem file, JsonObject? ep, string? fileTitle) in byTitle)
                {
                    described.Add((number, e));
                    int? tmdbNumber = ep is null ? null : Int(ep, "episode_number");
                    string title = Str(ep, "name") ?? fileTitle ?? $"Episode {e}";
                    episodes.Add(Episode(pack, entry, number, e, title, ep, file, progress, seasonCast, tmdbNumber ?? -1, partsOf));
                }
            }
            else
            {
                foreach (JsonObject ep in tmdbEpisodes)
                {
                    int e = Int(ep, "episode_number") ?? 0;
                    described.Add((number, e));
                    byEpisode.TryGetValue((number, e), out LibraryItem? file);
                    episodes.Add(Episode(pack, entry, number, e, Str(ep, "name") ?? $"Episode {e}", ep, file, progress, seasonCast, 0, partsOf));
                }
            }
            seasons.Add(new SeasonInfo
            {
                Number = number,
                Name = NullIfEmpty(Str(season, "name")) ?? $"Season {number}",
                PosterPath = Art(pack, entry.Id, $"season-{number:00}"),
                Episodes = episodes,
            });
        }

        // Files TMDB does not describe (or no metadata yet) still show up.
        foreach (var group in byEpisode.Where(kv => !described.Contains(kv.Key)).GroupBy(kv => kv.Key.Item1))
        {
            SeasonInfo? existing = seasons.FirstOrDefault(s => s.Number == group.Key);
            var extra = group.Select(kv => Episode(pack, entry, kv.Key.Item1, kv.Key.Item2, $"Episode {kv.Key.Item2}", null, kv.Value, progress, null, 0, partsOf));
            var merged = (existing?.Episodes ?? []).Concat(extra).OrderBy(e => e.Number).ToList();
            if (existing is not null)
                seasons.Remove(existing);
            seasons.Add(new SeasonInfo
            {
                Number = group.Key,
                Name = existing?.Name ?? (group.Key == 0 ? "Specials" : $"Season {group.Key}"),
                PosterPath = existing?.PosterPath,
                Episodes = merged,
            });
        }
        return SeriesCard(pack, entry, show, seasons);
    }

    /// <summary>
    /// For an entry with <c>absoluteEpisodes</c>: file episode N (any file season) to its TMDB season and episode, counting
    /// TMDB's episodes across seasons 1 onward. Past TMDB's last episode the count runs on in the last season; with no
    /// metadata yet, files stay where they are.
    /// </summary>
    private static Func<int, int, (int, int)> AbsolutePlacer(IEnumerable<string> seasonFiles)
    {
        var counts = seasonFiles.Select(ReadJson).OfType<JsonObject>()
            .Select(s => (Number: Int(s, "season_number") ?? 0, Count: s["episodes"]?.AsArray().Count ?? 0))
            .Where(s => s.Number > 0 && s.Count > 0).OrderBy(s => s.Number).ToList();
        if (counts.Count == 0)
            return (s, e) => (s, e);
        return (_, absolute) =>
        {
            int before = 0;
            foreach (var (number, count) in counts)
            {
                if (absolute <= before + count || number == counts[^1].Number)
                    return (number, absolute - before);
                before += count;
            }
            return (counts[^1].Number, absolute - before);
        };
    }

    private static TitleCard SeriesCard(LoadedPack pack, PackEntry entry, JsonObject? show, List<SeasonInfo> seasons)
    {
        seasons.Sort((a, b) => (a.Number == 0 ? int.MaxValue : a.Number).CompareTo(b.Number == 0 ? int.MaxValue : b.Number));
        int? runtime = show?["episode_run_time"]?.AsArray().Select(n => (int?)n?.GetValue<int>()).FirstOrDefault(n => n > 0);
        return new TitleCard
        {
            PackId = pack.Manifest!.Id,
            Entry = entry,
            Title = Str(show, "name") ?? entry.Title,
            Year = Metadata.TmdbYear(Str(show, "first_air_date")) ?? entry.Year,
            Tagline = NullIfEmpty(Str(show, "tagline")),
            Overview = NullIfEmpty(Str(show, "overview")),
            RuntimeMinutes = runtime,
            Certification = TvCertification(show),
            Rating = Dbl(show, "vote_average"),
            Genres = Genres(show),
            Cast = TvCast(show),
            PosterPath = Art(pack, entry.Id, "poster"),
            BackdropPath = Art(pack, entry.Id, "backdrop"),
            LogoPath = Art(pack, entry.Id, "logo"),
            Seasons = seasons,
        };
    }

    /// <summary>
    /// The season's files paired with TMDB episodes by the titles in their file names, when that differs from pairing by
    /// number; null when numbers agree (the usual case, so nothing changes). First every file whose own title starts a
    /// TMDB episode's name (or the other way round) takes that episode; then the rest take the same-numbered episode if no
    /// other file took it; anything left keeps its file title. "07 Swinging with Change" in a 12-part Jazz release thus
    /// gets no TMDB episode, while "08 Dedicated to Chaos" gets TMDB's episode 7.
    /// </summary>
    public static IReadOnlyList<(int Number, LibraryItem File, JsonObject? Episode, string? FileTitle)>? MatchByTitle(
        int season, IReadOnlyList<JsonObject> tmdbEpisodes, IReadOnlyDictionary<(int, int), LibraryItem> byEpisode)
    {
        var files = byEpisode.Where(kv => kv.Key.Item1 == season).OrderBy(kv => kv.Key.Item2)
            .DistinctBy(kv => kv.Value.RelativePath).Select(kv => (Number: kv.Key.Item2, File: kv.Value)).ToList();
        if (files.Count == 0 || tmdbEpisodes.Count == 0)
            return null;

        // Only the show folder and file name matter for the title (stored paths start with "../../TV Shows/...").
        string? TitleOf(LibraryItem file)
        {
            string[] parts = file.RelativePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            return FilenameParser.Parse(string.Join('/', parts.TakeLast(2))).EpisodeTitle;
        }
        var titles = files.Select(f => TitleOf(f.File)).ToList();
        var claimed = new Dictionary<int, JsonObject>(); // file index -> TMDB episode
        var taken = new HashSet<JsonObject>();
        for (int i = 0; i < files.Count; i++)
        {
            string key = TitleText.Normalize(titles[i]);
            if (key.Length < 3)
                continue;
            JsonObject? hit = tmdbEpisodes.FirstOrDefault(ep => !taken.Contains(ep) && TitleText.Normalize(Str(ep, "name")) is { Length: > 0 } name
                && (name == key || name.StartsWith(key + " ", StringComparison.Ordinal) || key.StartsWith(name + " ", StringComparison.Ordinal)));
            if (hit is not null)
            {
                claimed[i] = hit;
                taken.Add(hit);
            }
        }
        for (int i = 0; i < files.Count; i++)
        {
            if (claimed.ContainsKey(i))
                continue;
            JsonObject? same = tmdbEpisodes.FirstOrDefault(ep => Int(ep, "episode_number") == files[i].Number);
            if (same is not null && !taken.Contains(same))
            {
                claimed[i] = same;
                taken.Add(same);
            }
        }
        bool sameAsNumbers = Enumerable.Range(0, files.Count)
            .All(i => !claimed.TryGetValue(i, out JsonObject? ep) ? !tmdbEpisodes.Any(t => Int(t, "episode_number") == files[i].Number)
                                                                   : Int(ep, "episode_number") == files[i].Number);
        if (sameAsNumbers)
            return null;
        return files.Select((f, i) => (f.Number, f.File, claimed.GetValueOrDefault(i), titles[i])).ToList();
    }

    /// <summary>
    /// The season's files paired with TMDB episodes by the entry's <c>episodeMap</c>; null when the map names nothing in
    /// this season. Unlisted files get no TMDB episode.
    /// </summary>
    public static IReadOnlyList<(int Number, LibraryItem File, JsonObject? Episode, string? FileTitle)>? MapByPack(
        PackEntry entry, int season, IReadOnlyList<JsonObject> tmdbEpisodes, IReadOnlyDictionary<(int, int), LibraryItem> byEpisode)
    {
        string prefix = $"s{season:00}e";
        if (!entry.EpisodeMap.Keys.Any(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            return null;
        return byEpisode.Where(kv => kv.Key.Item1 == season).OrderBy(kv => kv.Key.Item2).DistinctBy(kv => kv.Value.RelativePath)
            .Select(kv =>
            {
                JsonObject? ep = entry.EpisodeMap.FirstOrDefault(m => m.Key.Equals($"{prefix}{kv.Key.Item2:00}", StringComparison.OrdinalIgnoreCase)) is { Key: not null } m
                    ? tmdbEpisodes.FirstOrDefault(t => Int(t, "episode_number") == m.Value.Episode)
                    : null;
                string[] parts = kv.Value.RelativePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
                string? title = FilenameParser.Parse(string.Join('/', parts.TakeLast(2))).EpisodeTitle;
                return (kv.Key.Item2, kv.Value, ep, title);
            }).ToList();
    }

    /// <summary>
    /// Seasons laid out by the files for an entry numbered differently from TMDB (<see cref="PackEntry.IsRemapped"/>).
    /// Each file season stays a season under its own number; each file points at a TMDB episode through the entry's
    /// <c>episodeMap</c>, else the same number in its <c>seasonMap</c> season, else the same season and number. A season
    /// lists its episodes in TMDB order, numbered 1, 2, 3…, then any file with no TMDB episode. A file season that alone
    /// covers a whole TMDB season (seasonMap, no episodeMap keys) also lists that season's missing episodes.
    /// </summary>
    private static List<SeasonInfo> RemappedSeasons(LoadedPack pack, PackEntry entry, IEnumerable<LibraryItem> files,
        IReadOnlyDictionary<string, IReadOnlyList<(int Part, LibraryItem File)>> partsOf, IReadOnlyDictionary<string, WatchProgress> progress)
    {
        var tmdb = new Dictionary<int, JsonObject>();
        string metaDir = Path.Combine(pack.MetadataDir, entry.Id);
        if (Directory.Exists(metaDir))
        {
            foreach (string seasonFile in Directory.GetFiles(metaDir, "season-*.json"))
                if (ReadJson(seasonFile) is { } season)
                    tmdb[Int(season, "season_number") ?? 0] = season;
        }
        List<JsonObject> EpisodesOf(int season) => tmdb.TryGetValue(season, out JsonObject? s)
            ? (s["episodes"]?.AsArray() ?? []).OfType<JsonObject>().ToList() : [];
        var map = new Dictionary<string, EpisodeRef>(entry.EpisodeMap, StringComparer.OrdinalIgnoreCase);
        int TmdbSeason(int fileSeason) => entry.SeasonMap.TryGetValue(fileSeason.ToString(CultureInfo.InvariantCulture), out int t) ? t : fileSeason;

        // Every file once (a split episode by its first part), with its file key and TMDB target.
        var rows = new List<(int Season, int Episode, bool Extra, LibraryItem File, string? FileTitle, int TmdbSeason, int TmdbEpisode)>();
        foreach (LibraryItem file in files)
        {
            if (partsOf.TryGetValue(file.RelativePath, out var parts) && parts[0].File.RelativePath != file.RelativePath)
                continue;
            string[] segments = file.RelativePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            ParsedName parsed = FilenameParser.Parse(string.Join('/', segments.TakeLast(2)));
            int season = file.Season!.Value, episode = file.Episode!.Value;
            bool extra = parsed.IsEpisode && parsed.Extra;
            string key = $"s{season:00}e{episode:00}{(extra ? "e" : "")}";
            (int ts, int te) = map.TryGetValue(key, out EpisodeRef target)
                ? (target.Season ?? TmdbSeason(season), target.Episode)
                : (TmdbSeason(season), extra ? -1 : episode);
            rows.Add((season, episode, extra, file, parsed.EpisodeTitle, ts, te));
        }

        var seasonNumbers = rows.Select(r => r.Season)
            .Concat(entry.SeasonMap.Keys.Select(k => int.Parse(k, CultureInfo.InvariantCulture)))
            .Where(s => entry.Seasons.Count == 0 || entry.Seasons.Contains(s))
            .Distinct().Order();
        var seasons = new List<SeasonInfo>();
        foreach (int number in seasonNumbers)
        {
            var own = rows.Where(r => r.Season == number).ToList();
            var listed = new List<(int TmdbSeason, int TmdbEpisode, JsonObject? Ep, LibraryItem? File, int FileEpisode, bool Extra, string? FileTitle)>();
            foreach (var r in own)
            {
                JsonObject? ep = r.TmdbEpisode < 0 ? null : EpisodesOf(r.TmdbSeason).FirstOrDefault(t => Int(t, "episode_number") == r.TmdbEpisode);
                listed.Add((r.TmdbSeason, ep is null ? -1 : r.TmdbEpisode, ep, r.File, r.Episode, r.Extra, r.FileTitle));
            }

            string numberKey = number.ToString(CultureInfo.InvariantCulture);
            int mapped = TmdbSeason(number);
            bool wholeSeason = entry.SeasonMap.ContainsKey(numberKey)
                && entry.SeasonMap.Count(kv => kv.Value == mapped) == 1
                && !map.Keys.Any(k => k.StartsWith($"s{number:00}e", StringComparison.OrdinalIgnoreCase));
            if (wholeSeason)
            {
                var taken = rows.Where(r => r.TmdbSeason == mapped).Select(r => r.TmdbEpisode).ToHashSet();
                foreach (JsonObject ep in EpisodesOf(mapped).Where(ep => !taken.Contains(Int(ep, "episode_number") ?? 0)))
                    listed.Add((mapped, Int(ep, "episode_number") ?? 0, ep, null, 0, false, null));
            }

            // A special mapped into a regular season (TMDB season 0) comes after that season's own episodes, so their
            // numbers stay as TMDB has them ("Frozen Planet" s01e08 is TMDB's special 2).
            var ordered = listed.Where(x => x.Ep is not null).OrderBy(x => x.TmdbSeason == 0 && number != 0 ? int.MaxValue : x.TmdbSeason)
                .ThenBy(x => x.TmdbEpisode)
                .Concat(listed.Where(x => x.Ep is null).OrderBy(x => x.FileEpisode).ThenBy(x => x.Extra))
                .ToList();
            var cast = new Dictionary<int, IReadOnlyList<CastMember>>();
            IReadOnlyList<CastMember> CastOf(int s) => cast.TryGetValue(s, out var c) ? c
                : cast[s] = tmdb.TryGetValue(s, out JsonObject? js) ? CastFrom(js["credits"]?["cast"]) : [];
            var episodes = ordered.Select((x, i) => Episode(pack, entry, number, i + 1,
                    Str(x.Ep, "name") ?? x.FileTitle ?? $"Episode {x.FileEpisode}", x.Ep, x.File, progress,
                    x.Ep is null ? null : CastOf(x.TmdbSeason), x.Ep is null ? -1 : x.TmdbEpisode, partsOf, x.TmdbSeason))
                .ToList();

            // The season's poster is that of the TMDB season most of its episodes come from.
            int? posterSeason = ordered.Where(x => x.Ep is not null).GroupBy(x => x.TmdbSeason).OrderByDescending(g => g.Count())
                .Select(g => (int?)g.Key).FirstOrDefault();
            seasons.Add(new SeasonInfo
            {
                Number = number,
                Name = number == 0 ? "Specials" : $"Season {number}",
                PosterPath = posterSeason is { } p ? Art(pack, entry.Id, $"season-{p:00}") : null,
                Episodes = episodes,
            });
        }
        return seasons;
    }

    private static EpisodeInfo Episode(LoadedPack pack, PackEntry entry, int season, int number, string title, JsonObject? ep,
        LibraryItem? file, IReadOnlyDictionary<string, WatchProgress> progress, IReadOnlyList<CastMember>? seasonCast = null,
        int stillNumber = 0, IReadOnlyDictionary<string, IReadOnlyList<(int Part, LibraryItem File)>>? partsOf = null,
        int? stillSeason = null)
    {
        IReadOnlyList<EpisodePart> parts = file is not null && partsOf is not null && partsOf.TryGetValue(file.RelativePath, out var list)
            ? list.Select(x => new EpisodePart(x.Part, x.File.RelativePath, VaultPaths.FromStored(pack.Directory, x.File.RelativePath),
                progress.GetValueOrDefault(x.File.RelativePath))).ToList()
            : [];
        (string? playPath, WatchProgress? playProgress) = parts.Count > 0
            ? EpisodePart.Current(parts)
            : (file?.RelativePath, file is null ? null : progress.GetValueOrDefault(file.RelativePath));
        return new()
    {
        // Guest stars first: they are what makes this episode's cast different from the season's.
        Cast = CastFrom(ep?["guest_stars"]).Concat(seasonCast ?? []).DistinctBy(c => (c.Name, c.Character)).ToList(),
        Season = season,
        Number = number,
        Title = title,
        Overview = NullIfEmpty(Str(ep, "overview")),
        RuntimeMinutes = Int(ep, "runtime"),
        AirDate = NullIfEmpty(Str(ep, "air_date")),
        // The still is stored under TMDB's episode number, which differs from the file's when matched by title (-1: none).
        StillPath = stillNumber < 0 ? null : Art(pack, entry.Id, $"s{stillSeason ?? season:00}e{(stillNumber > 0 ? stillNumber : number):00}"),
        RelativePath = playPath,
        FullPath = playPath is null ? null : VaultPaths.FromStored(pack.Directory, playPath),
        Progress = playProgress,
        Parts = parts,
    };
    }

    /// <summary>The part number in a file's name ("S01E01.Part2" → 2), from the show folder and file name only.</summary>
    private static int? PartOf(LibraryItem file)
    {
        string[] segments = file.RelativePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return FilenameParser.Parse(string.Join('/', segments.TakeLast(2))).Part;
    }

    private static double? FilmProgress(TitleCard title) =>
        title.Versions.Select(v => v.Progress).FirstOrDefault(p => p is { InProgress: true }) is { } p ? Fraction(p) : null;

    private static double? Fraction(WatchProgress p) => p.DurationMs > 0 ? Math.Clamp((double)p.PositionMs / p.DurationMs, 0, 1) : null;

    private static string Remaining(WatchProgress p)
    {
        if (p.DurationMs <= 0)
            return "Resume";
        int minutes = (int)Math.Ceiling((p.DurationMs - p.PositionMs) / 60000.0);
        return $"{TitleCard.FormatRuntime(Math.Max(1, minutes))} left";
    }

    /// <summary>The cached art file for a name ("poster") whatever its extension, or null.</summary>
    private static string? Art(LoadedPack pack, string entryId, string name)
    {
        string dir = Path.Combine(pack.ArtDir, entryId);
        if (!Directory.Exists(dir))
            return null;
        return Directory.EnumerateFiles(dir, name + ".*").FirstOrDefault(f => !f.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase));
    }

    private static string? MovieCertification(JsonObject? movie) =>
        movie?["release_dates"]?["results"]?.AsArray()
            .FirstOrDefault(r => r?["iso_3166_1"]?.GetValue<string>() == "US")?["release_dates"]?.AsArray()
            .Select(d => d?["certification"]?.GetValue<string>())
            .FirstOrDefault(c => !string.IsNullOrWhiteSpace(c));

    private static string? TvCertification(JsonObject? show) =>
        show?["content_ratings"]?["results"]?.AsArray()
            .FirstOrDefault(r => r?["iso_3166_1"]?.GetValue<string>() == "US")?["rating"]?.GetValue<string>();

    private static IReadOnlyList<string> Genres(JsonObject? record) =>
        record?["genres"]?.AsArray().Select(g => g?["name"]?.GetValue<string>()).OfType<string>().ToList() ?? [];

    private static IReadOnlyList<CastMember> CastFrom(JsonNode? list) =>
        list?.AsArray()
            .Select(c => new CastMember(c?["name"]?.GetValue<string>() ?? "", c?["character"]?.GetValue<string>() ?? ""))
            .Where(c => c.Name.Length > 0).ToList() ?? [];

    private static IReadOnlyList<CastMember> MovieCast(JsonObject? movie) =>
        movie?["credits"]?["cast"]?.AsArray().Take(15)
            .Select(c => new CastMember(c?["name"]?.GetValue<string>() ?? "", c?["character"]?.GetValue<string>() ?? ""))
            .Where(c => c.Name.Length > 0).ToList() ?? [];

    private static IReadOnlyList<CastMember> TvCast(JsonObject? show) =>
        show?["aggregate_credits"]?["cast"]?.AsArray().Take(15)
            .Select(c => new CastMember(
                c?["name"]?.GetValue<string>() ?? "",
                c?["roles"]?.AsArray().FirstOrDefault()?["character"]?.GetValue<string>() ?? ""))
            .Where(c => c.Name.Length > 0).ToList() ?? [];

    private static JsonObject? ReadJson(string path)
    {
        if (!File.Exists(path))
            return null;
        try
        {
            return JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
        }
        catch (System.Text.Json.JsonException)
        {
            return null; // A damaged cache file: behave as if there were none.
        }
    }

    private static string? Str(JsonObject? o, string field) =>
        o?[field] is JsonValue v && v.TryGetValue(out string? s) ? s : null;

    private static int? Int(JsonObject? o, string field) =>
        o?[field] is JsonValue v && v.TryGetValue(out int i) ? i : null;

    private static double? Dbl(JsonObject? o, string field) =>
        o?[field] is JsonValue v && v.TryGetValue(out double d) ? d : null;

    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;

    private static class Metadata
    {
        public static int? TmdbYear(string? date) => Vault.Core.Metadata.TmdbClient.YearOf(date);
    }
}
