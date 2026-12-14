using Vault.Core;
using Vault.Library;
using Vault.Packs;

namespace Vault.Tests;

public class LibraryTests
{
    [Fact]
    public void CatalogWithoutMetadataFallsBackToPackData()
    {
        using var vault = new TempVault();
        vault.AddMedia("Films/Logan (2017).mkv");
        vault.AddMedia("Films/X-Men Days of Future Past (2014).mkv");
        vault.AddMedia("Films/X-Men Days of Future Past (2014) {edition-Rogue Cut}.mkv");
        vault.AddMedia("Series/X-Men '97/Season 01/X-Men '97 - S01E02.mkv");
        vault.AddMedia("Series/X-Men '97/Season 01/X-Men '97 - S01E01.mkv");
        var db = new LibraryDb(vault.Paths.DatabasePath);
        PackIndexer.ScanAll(vault.Paths, db);

        Catalog catalog = CatalogBuilder.Build(vault.Paths, db);

        // 15 entries, minus the four optional ones without files (Deadpool 1-2, The New Mutants, Deadpool & Wolverine).
        Assert.Equal(11, catalog.Titles.Count);
        TitleCard logan = catalog.Find("xmen", "logan")!;
        Assert.True(logan.InVault);
        Assert.Equal("Logan", logan.Title);
        Assert.Null(logan.PosterPath);

        TitleCard dofp = catalog.Find("xmen", "dofp")!;
        Assert.Equal(["Standard", "Rogue Cut"], dofp.Versions.Select(v => v.Label));

        TitleCard show = catalog.Find("xmen", "xmen-97")!;
        SeasonInfo season = Assert.Single(show.Seasons);
        Assert.Equal([1, 2], season.Episodes.Select(e => e.Number));
        Assert.Equal("Episode 1", season.Episodes[0].Title);

        Assert.False(catalog.Find("xmen", "x2")!.InVault);

        // Shelves: release order, chronological, series. No Continue Watching without progress.
        Assert.Equal(["xmen:release", "xmen:chronological", "xmen:series"], catalog.Shelves.Select(s => s.Id));
        Shelf release = catalog.Shelves[0];
        Assert.Equal("xmen", release.Items[0].Card.EntryId);
        Assert.Equal("Not in vault", release.Items[0].Subtitle);
        Assert.Equal(10, catalog.Shelves[1].Items.Count); // '97 is its own continuity; the four optional films are hidden
    }

    [Fact]
    public void CatalogReadsCachedMetadataAndArt()
    {
        using var vault = new TempVault();
        vault.AddMedia("Films/Logan (2017).mkv");
        vault.AddMedia("Series/X-Men '97/Season 01/X-Men '97 - S01E01.mkv");
        string meta = Path.Combine(vault.PackDir, ".cache", "metadata");
        string art = Path.Combine(vault.PackDir, ".cache", "art");
        Directory.CreateDirectory(Path.Combine(meta, "xmen-97"));
        Directory.CreateDirectory(Path.Combine(art, "logan"));
        Directory.CreateDirectory(Path.Combine(art, "xmen-97"));
        File.WriteAllText(Path.Combine(meta, "logan.json"), """
            {"id":263115,"title":"Logan","release_date":"2017-02-28","runtime":137,"vote_average":7.8,"tagline":"His time has come",
             "overview":"In the near future...","genres":[{"name":"Action"},{"name":"Drama"}],
             "credits":{"cast":[{"name":"Hugh Jackman","character":"Logan / X-24"}]},
             "release_dates":{"results":[{"iso_3166_1":"GB","release_dates":[{"certification":"15"}]},{"iso_3166_1":"US","release_dates":[{"certification":""},{"certification":"R"}]}]}}
            """);
        File.WriteAllBytes(Path.Combine(art, "logan", "poster.jpg"), [1]);
        File.WriteAllBytes(Path.Combine(art, "logan", "logo.png"), [1]);
        File.WriteAllText(Path.Combine(meta, "xmen-97.json"), """
            {"id":138502,"name":"X-Men '97","first_air_date":"2024-03-20","episode_run_time":[],"aggregate_credits":{"cast":[{"name":"Jennifer Hale","roles":[{"character":"Jean Grey (voice)"}]}]},
             "content_ratings":{"results":[{"iso_3166_1":"US","rating":"TV-PG"}]}}
            """);
        File.WriteAllText(Path.Combine(meta, "xmen-97", "season-01.json"), """
            {"season_number":1,"name":"Season 1","episodes":[
              {"episode_number":1,"name":"To Me, My X-Men","runtime":32,"overview":"A new era."},
              {"episode_number":2,"name":"Mutant Liberation Begins","runtime":30}]}
            """);
        File.WriteAllBytes(Path.Combine(art, "xmen-97", "s01e01.jpg"), [1]);
        var db = new LibraryDb(vault.Paths.DatabasePath);
        PackIndexer.ScanAll(vault.Paths, db);

        Catalog catalog = CatalogBuilder.Build(vault.Paths, db);

        TitleCard logan = catalog.Find("xmen", "logan")!;
        Assert.Equal("R", logan.Certification);
        Assert.Equal(137, logan.RuntimeMinutes);
        Assert.Equal("2017  ·  R  ·  2h 17m  ·  ★ 7.8", logan.MetaLine);
        Assert.Equal(["Action", "Drama"], logan.Genres);
        Assert.Equal("Logan / X-24", logan.Cast[0].Character);
        Assert.EndsWith("poster.jpg", logan.PosterPath);
        Assert.EndsWith("logo.png", logan.LogoPath);
        Assert.Null(logan.BackdropPath);

        TitleCard show = catalog.Find("xmen", "xmen-97")!;
        Assert.Equal("TV-PG", show.Certification);
        Assert.Equal("Jean Grey (voice)", show.Cast[0].Character);
        EpisodeInfo e1 = show.Seasons[0].Episodes[0], e2 = show.Seasons[0].Episodes[1];
        Assert.Equal("To Me, My X-Men", e1.Title);
        Assert.True(e1.InVault);
        Assert.EndsWith("s01e01.jpg", e1.StillPath);
        Assert.False(e2.InVault); // described by TMDB, but the file is not here
        Assert.Null(e2.StillPath);
    }

    [Fact]
    public void ContinueWatchingShowsUnfinishedAndUpNext()
    {
        using var vault = new TempVault();
        vault.AddMedia("Films/Logan (2017).mkv");
        vault.AddMedia("Films/X2 (2003).mkv");
        for (int e = 1; e <= 3; e++)
            vault.AddMedia($"Series/X-Men '97/Season 01/X-Men '97 - S01E{e:00}.mkv");
        var db = new LibraryDb(vault.Paths.DatabasePath);
        PackIndexer.ScanAll(vault.Paths, db);

        db.SaveProgress("xmen", "Series/X-Men '97/Season 01/X-Men '97 - S01E01.mkv", 1_900_000, 2_000_000); // watched
        Thread.Sleep(5);
        db.SaveProgress("xmen", "Films/Logan (2017).mkv", 3_000_000, 8_220_000);                            // half way
        db.SaveProgress("xmen", "Films/X2 (2003).mkv", 7_000_000, 7_200_000);                               // finished

        Catalog catalog = CatalogBuilder.Build(vault.Paths, db);
        Shelf shelf = catalog.Shelves[0];
        Assert.Equal("continue", shelf.Id);
        Assert.Equal(2, shelf.Items.Count);
        Assert.Equal("logan", shelf.Items[0].Card.EntryId);    // newest first
        Assert.Equal("1h 27m left", shelf.Items[0].Subtitle);
        Assert.InRange(shelf.Items[0].Progress!.Value, 0.36, 0.37);
        Assert.Equal("Up next · S01E02", shelf.Items[1].Subtitle);
        Assert.Equal(2, shelf.Items[1].Episode!.Number);
    }

    [Fact]
    public void ShelfNavigatorRemembersColumnPerRow()
    {
        var nav = new ShelfNavigator();
        nav.Reset([10, 0, 3]);
        Assert.True(nav.Apply(NavCommand.Right));
        Assert.True(nav.Apply(NavCommand.PageRight));
        Assert.Equal((0, 6), (nav.Row, nav.Column));

        Assert.True(nav.Apply(NavCommand.Down));          // skips the empty shelf
        Assert.Equal((2, 0), (nav.Row, nav.Column));
        Assert.False(nav.Apply(NavCommand.Down));         // bottom edge
        Assert.True(nav.Apply(NavCommand.PageRight));
        Assert.Equal(2, nav.Column);                      // clamped to the shelf length

        Assert.True(nav.Apply(NavCommand.Up));
        Assert.Equal((0, 6), (nav.Row, nav.Column));      // row 0 kept its column
        Assert.False(nav.Apply(NavCommand.Up));
        Assert.False(nav.Apply(NavCommand.Select));

        nav.Reset([4, 0, 3]);                             // a shelf shrank
        Assert.Equal((0, 3), (nav.Row, nav.Column));
    }

    [Fact]
    public void RepeatGateFiresOnceThenRepeatsMovementOnly()
    {
        var gate = new RepeatGate(initialDelayMs: 400, repeatMs: 100);
        var repeatable = new HashSet<NavCommand> { NavCommand.Right };
        var right = new HashSet<NavCommand> { NavCommand.Right };
        var select = new HashSet<NavCommand> { NavCommand.Select };

        Assert.Equal([NavCommand.Right], gate.Update(right, 0, repeatable));
        Assert.Empty(gate.Update(right, 300, repeatable));
        Assert.Equal([NavCommand.Right], gate.Update(right, 400, repeatable));
        Assert.Empty(gate.Update(right, 450, repeatable));
        Assert.Equal([NavCommand.Right], gate.Update(right, 500, repeatable));
        Assert.Empty(gate.Update(new HashSet<NavCommand>(), 520, repeatable));
        Assert.Equal([NavCommand.Right], gate.Update(right, 530, repeatable)); // released and pressed again

        Assert.Equal([NavCommand.Select], gate.Update(select, 0, repeatable));
        Assert.Empty(gate.Update(select, 5000, repeatable));                  // holding A never repeats
    }

    [Fact]
    public void RepeatGateSpeedsUpWhileHeld()
    {
        var gate = new RepeatGate(initialDelayMs: 300, repeatMs: 100, fastRepeatMs: 50, accelerateAfter: 2);
        var repeatable = new HashSet<NavCommand> { NavCommand.Down };
        var down = new HashSet<NavCommand> { NavCommand.Down };

        Assert.Single(gate.Update(down, 0, repeatable));
        Assert.Single(gate.Update(down, 300, repeatable));   // repeat 1, next in 100
        Assert.Empty(gate.Update(down, 350, repeatable));
        Assert.Single(gate.Update(down, 400, repeatable));   // repeat 2: now fast, next in 50
        Assert.Single(gate.Update(down, 450, repeatable));
        Assert.Single(gate.Update(down, 500, repeatable));
        Assert.Empty(gate.Update(new HashSet<NavCommand>(), 510, repeatable));
        Assert.Single(gate.Update(down, 520, repeatable));   // pressed again: back to the slow start
        Assert.Empty(gate.Update(down, 700, repeatable));
    }
}
