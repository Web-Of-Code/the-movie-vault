using System.Text.Json;
using Vault.Core;
using Vault.Library;
using Vault.Packs;

namespace Vault.Tests;

/// <summary>Engine changes made for the Musical Biopics vault (Phase 16); they apply to every pack.</summary>
public class MusicEngineTests
{
    [Theory]
    [InlineData("808.2015 (Httpswww.Imdb.Comtitlett2268622).mov", "808", 2015)]
    [InlineData("a-ha.the.movie.2021 (httpswww.imdb.comtitlett10851414).mkv", "a-ha the movie", 2021)]
    [InlineData("Tina.2021 (httpswww.imdb.comtitlett8399720).mkv", "Tina", 2021)]
    [InlineData("Leonard.Cohen.Live.At.The.Isle.Of.Wight.1970 (2009) Httpswww.Imdb.Comtitlett1604116.mp4", "Leonard Cohen Live At The Isle Of Wight 1970", 2009)]
    [InlineData("Some Film (www.imdb.com_title_tt0123456).mkv", "Some Film", null)]
    [InlineData("Some Film [imdb.com-title-tt0123456] 1999.mkv", "Some Film", 1999)]
    public void ImdbLinksAreStrippedFromFileNames(string path, string title, int? year)
    {
        ParsedName parsed = FilenameParser.Parse(path);
        Assert.False(parsed.IsEpisode);
        Assert.Equal(title, parsed.Title);
        Assert.Equal(year, parsed.Year);
    }

    [Theory]
    [InlineData("Metal Evolution (httpswww.imdb.comtitlett1978940)/Metal.Evolution.S01E03.mkv", "Metal Evolution", 1, 3)]
    [InlineData("STAX.Soulsville.U.S.A. 2024 (httpswww.imdb.comtitlett19891206)/STAX.Soulsville.U.S.A.S01E02.mkv", "STAX Soulsville U S A", 1, 2)]
    [InlineData("Jazz - A Film By Ken Burns/01 Gumbo—Beginnings.avi", "Jazz - A Film By Ken Burns", 1, 1)]
    [InlineData("Jazz - A Film By Ken Burns/13 Extra - Interview with Ken Burns.avi", "Jazz - A Film By Ken Burns", 1, 13)]
    [InlineData("Some Show/02.Second.Part.mkv", "Some Show", 1, 2)]
    public void ShowFoldersWithImdbLinksAndNumberedFiles(string path, string show, int season, int episode)
    {
        ParsedName parsed = FilenameParser.Parse(path);
        Assert.True(parsed.IsEpisode);
        Assert.Equal(show, parsed.Title);
        Assert.Equal(season, parsed.Season);
        Assert.Equal(episode, parsed.Episode);
    }

    [Theory]
    [InlineData("10 Things I Hate About You/10.Things.I.Hate.About.You.mkv", "10 Things I Hate About You")]
    [InlineData("Some Film (2000)/01 Feature.mkv", "Some Film")]
    [InlineData("24 Hour Party People 2002.mkv", "24 Hour Party People")]
    [InlineData("8.Mile.2002.mp4", "8 Mile")]
    public void NumberedFilmsStayFilms(string path, string title)
    {
        ParsedName parsed = FilenameParser.Parse(path);
        Assert.False(parsed.IsEpisode);
        Assert.Equal(title, parsed.Title);
    }

    [Fact]
    public void SharedTmdbKeyComesFromTheNearestFileAboveTheVault()
    {
        string top = Path.Combine(Path.GetTempPath(), "vault-shared-" + Guid.NewGuid().ToString("N")[..6]);
        string vault = Path.Combine(top, "The Movie Vault", "music-vault-app");
        string config = Path.Combine(vault, "Vault", "config.json");
        string? saved = Environment.GetEnvironmentVariable(VaultConfig.TmdbKeyEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(VaultConfig.TmdbKeyEnvironmentVariable, null);
            Directory.CreateDirectory(vault);
            Assert.Equal("", VaultConfig.LoadOrCreate(config).EffectiveTmdbKey);

            File.WriteAllText(Path.Combine(top, SharedSettings.FileName), """{ "tmdbApiKey": "far" }""");
            File.WriteAllText(Path.Combine(top, "The Movie Vault", SharedSettings.FileName), """{ "tmdbApiKey": " near " }""");
            VaultConfig loaded = VaultConfig.LoadOrCreate(config);
            Assert.Equal("near", loaded.EffectiveTmdbKey);

            // Saving never copies the shared key into the vault's own file.
            loaded.Save(config);
            Assert.DoesNotContain("near", File.ReadAllText(config));

            // The vault's own key wins over the shared one.
            loaded.TmdbApiKey = "own";
            loaded.Save(config);
            Assert.Equal("own", VaultConfig.LoadOrCreate(config).EffectiveTmdbKey);

            // A broken shared file is skipped.
            File.WriteAllText(Path.Combine(top, "The Movie Vault", SharedSettings.FileName), "{ not json");
            Assert.Equal(("far", Path.Combine(top, SharedSettings.FileName)), SharedSettings.FindTmdbKey(vault));
        }
        finally
        {
            Environment.SetEnvironmentVariable(VaultConfig.TmdbKeyEnvironmentVariable, saved);
            Directory.Delete(top, recursive: true);
        }
    }

    [Theory]
    [InlineData("Self", true)]
    [InlineData("Himself (archive footage)", true)]
    [InlineData("Herself - Narrator", true)]
    [InlineData("Self - Lead Vocals", true)]
    [InlineData("Bob Dylan", false)]
    [InlineData("Selfie Guy", false)]
    [InlineData("", false)]
    public void SelfCredits(string character, bool expected) => Assert.Equal(expected, DossierMatcher.IsSelfCredit(character));

    [Fact]
    public void ArtistsPlayingThemselvesMatchByName()
    {
        using var vault = new TempVault();
        vault.AddMedia("Films/Logan (2017).mkv");
        string meta = Path.Combine(vault.PackDir, ".cache", "metadata");
        Directory.CreateDirectory(meta);
        File.WriteAllText(Path.Combine(meta, "logan.json"), """
            {"title":"Logan","credits":{"cast":[
              {"name":"Timothée Chalamet","character":"Bob Dylan"},
              {"name":"Bob Dylan","character":"Self (archive footage)"},
              {"name":"Joan Baez","character":"Herself"},
              {"name":"Someone Else","character":"Self"}]}}
            """);
        var db = new LibraryDb(vault.Paths.DatabasePath);
        PackIndexer.ScanAll(vault.Paths, db);
        Catalog catalog = CatalogBuilder.Build(vault.Paths, db);

        var dossiers = JsonSerializer.Deserialize<PackDossiers>("""
            {"labels": {"affiliations": "Bands", "firstAppearance": "Debut", "stamp": "Backstage pass"},
             "characters": [
               {"id": "dylan", "codename": "Bob Dylan", "matches": ["Bob Dylan"]},
               {"id": "baez", "codename": "Joan Baez", "matches": ["Joan Baez"]}]}
            """, VaultConfig.JsonOptions)!;

        var found = DossierMatcher.For(dossiers, "", catalog.Find("xmen", "logan")!);
        Assert.Equal(["dylan", "baez"], found.Select(m => m.Dossier.Id));
        Assert.Equal(["Timothée Chalamet"], found[0].Actors); // the self credit adds no "Played by Bob Dylan"
        Assert.Empty(found[1].Actors);
        Assert.Equal("Bands", found[0].Labels.Affiliations);
        Assert.Equal("Backstage pass", found[0].Labels.Stamp);
        Assert.Equal("Played by", found[0].Labels.PlayedBy); // defaults for what the pack leaves out
    }

    [Fact]
    public void PacksWithoutLabelsKeepTheComicBookWording()
    {
        PackDossiers xmen = PackExtras.LoadDossiers(PackLoader.Load(Path.Combine(TempVault.RepoPacks, "xmen"))).Value!;
        Assert.Equal("CLASSIFIED", xmen.Labels.Stamp);
        Assert.Equal("Affiliations", xmen.Labels.Affiliations);
        Assert.Equal("First appearance", xmen.Labels.FirstAppearance);
    }

    [Fact]
    public void SeriesRecordsAreStoredInFilmShape()
    {
        var show = System.Text.Json.Nodes.JsonNode.Parse("""
            {"id": 74906, "name": "History of the Eagles", "original_name": "History of the Eagles", "first_air_date": "2013-01-19",
             "episode_run_time": [0, 110], "poster_path": "/p.jpg",
             "aggregate_credits": {"cast": [{"name": "Glenn Frey", "roles": [{"character": "Self"}]}, {"name": "Don Henley", "roles": []}]}}
            """)!.AsObject();
        var film = PackMetadataFetcher.SeriesAsFilm(show);
        Assert.Equal("History of the Eagles", (string?)film["title"]);
        Assert.Equal("2013-01-19", (string?)film["release_date"]);
        Assert.Equal(110, (int?)film["runtime"]);
        Assert.Equal("/p.jpg", (string?)film["poster_path"]);
        var cast = film["credits"]!["cast"]!.AsArray();
        Assert.Equal(["Glenn Frey", "Don Henley"], cast.Select(c => (string?)c!["name"]));
        Assert.Equal(["Self", ""], cast.Select(c => (string?)c!["character"]));
    }


    [Theory]
    [InlineData("The.Blues.2003/The.Blues.S01E02.The.Soul.Of.A.Man.mkv", "The Soul Of A Man")]
    [InlineData("Jazz - A Film By Ken Burns/05 Swing—Pure Pleasure.avi", "Swing—Pure Pleasure")]
    [InlineData("Show/Season 01/03 - Third.mkv", "Third")]
    [InlineData("Daredevil.Born.Again.S01/Daredevil.Born.Again.S01E09.1080p.DSNP.WEB-DL.H264-NTB.mkv", null)]
    [InlineData("Dear.Mama.S01/Dear.Mama.S01E01.mkv", null)]
    public void EpisodeTitlesComeFromFileNames(string path, string? title) =>
        Assert.Equal(title, FilenameParser.Parse(path).EpisodeTitle);

    [Fact]
    public void ExtraPartsKeepTheirOwnTitlesAndTheRestFollowTmdbByTitle()
    {
        using var vault = new TempVault();
        foreach (string name in new[] { "S01E01 - Alpha", "S01E02 - Swinging Extra", "S01E03 - Gamma", "S01E04 - Delta", "S01E05 - Interview" })
            vault.AddMedia($"Series/X-Men '97/Season 01/X-Men '97 - {name}.mkv");
        string meta = Path.Combine(vault.PackDir, ".cache", "metadata", "xmen-97");
        Directory.CreateDirectory(meta);
        File.WriteAllText(Path.Combine(meta, "season-01.json"), """
            {"season_number": 1, "episodes": [
              {"episode_number": 1, "name": "Alpha: The Start", "overview": "one"},
              {"episode_number": 2, "name": "Gamma", "overview": "two"},
              {"episode_number": 3, "name": "Delta", "overview": "three"}]}
            """);
        var db = new LibraryDb(vault.Paths.DatabasePath);
        PackIndexer.ScanAll(vault.Paths, db);
        TitleCard show = CatalogBuilder.Build(vault.Paths, db).Find("xmen", "xmen-97")!;
        var episodes = show.Seasons.Single(s => s.Number == 1).Episodes;

        Assert.Equal([1, 2, 3, 4, 5], episodes.Select(e => e.Number));
        Assert.Equal(["Alpha: The Start", "Swinging Extra", "Gamma", "Delta", "Interview"], episodes.Select(e => e.Title));
        Assert.Equal(["one", null, "two", "three", null], episodes.Select(e => e.Overview));
        Assert.All(episodes, e => Assert.NotNull(e.RelativePath));
    }

    [Fact]
    public void EpisodeMapPairsOnlyTheListedFiles()
    {
        using var vault = new TempVault();
        for (int e = 1; e <= 5; e++)
            vault.AddMedia($"Series/X-Men '97/Season 01/X-Men.97.S01E{e:00}.mkv");
        string meta = Path.Combine(vault.PackDir, ".cache", "metadata", "xmen-97");
        Directory.CreateDirectory(meta);
        File.WriteAllText(Path.Combine(meta, "season-01.json"), """
            {"season_number": 1, "episodes": [
              {"episode_number": 1, "name": "Part 1", "overview": "one"},
              {"episode_number": 2, "name": "Part 2", "overview": "two"},
              {"episode_number": 3, "name": "Bonus", "overview": "three"}]}
            """);
        string packFile = Path.Combine(vault.PackDir, "pack.json");
        File.WriteAllText(packFile, File.ReadAllText(packFile)
            .Replace("\"id\": \"xmen-97\",", "\"id\": \"xmen-97\", \"episodeMap\": {\"s01e05\": 3},"));

        var db = new LibraryDb(vault.Paths.DatabasePath);
        PackIndexer.ScanAll(vault.Paths, db);
        var episodes = CatalogBuilder.Build(vault.Paths, db).Find("xmen", "xmen-97")!.Seasons.Single(s => s.Number == 1).Episodes;

        Assert.Equal([1, 2, 3, 4, 5], episodes.Select(e => e.Number));
        Assert.Equal(["Episode 1", "Episode 2", "Episode 3", "Episode 4", "Bonus"], episodes.Select(e => e.Title));
        Assert.Equal([null, null, null, null, "three"], episodes.Select(e => e.Overview));
    }

    [Fact]
    public void EpisodeMapKeysAreValidated()
    {
        string dir = Path.Combine(Path.GetTempPath(), "epmap-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "pack.json"), """
                {"schema": 1, "id": "t", "name": "T", "entries": [
                  {"id": "a", "kind": "Film", "title": "A", "episodeMap": {"s01e01": 1}},
                  {"id": "b", "kind": "Series", "title": "B", "episodeMap": {"9": 4}}]}
                """);
            var errors = PackLoader.Load(dir).Errors;
            Assert.Contains(errors, e => e.Contains("not a series"));
            Assert.Contains(errors, e => e.Contains("key \"9\""));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
