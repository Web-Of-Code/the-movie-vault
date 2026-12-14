using Vault.Core;
using Vault.Library;
using Vault.Packs;

namespace Vault.Tests;

/// <summary>Engine fixes for the Documentaries vault (Phase 20): episodes split over several files, years stuck to a title.</summary>
public class DocsEngineTests
{
    [Theory]
    [InlineData("The.Eighties 2016 (httpswww.imdb.comtitlett5144776)/The.Eighties.S01E01.Part1.mp4", 1, 1)]
    [InlineData("The.Eighties 2016 (httpswww.imdb.comtitlett5144776)/The.Eighties.S01E01.Part2.mp4", 1, 2)]
    [InlineData("Show/Show.S02E03.Part 2.mkv", 3, 2)]
    [InlineData("Show/Show.S01E04.pt.3.mkv", 4, 3)]
    [InlineData("Show/Show S01E05 CD1.mkv", 5, 1)]
    public void PartMarkersAfterTheEpisodeNumberArePartsNotTitles(string path, int episode, int part)
    {
        ParsedName parsed = FilenameParser.Parse(path);
        Assert.Equal(episode, parsed.Episode);
        Assert.Equal(part, parsed.Part);
        Assert.Null(parsed.EpisodeTitle);
    }

    [Theory]
    [InlineData("Dark.Net/Dark.Net.S01/Dark.Net.S01E01.Crush.mkv", "Crush")]
    [InlineData("The.Toys/The Toys That Made Us S03E04 Professional Wrestling.mkv", "Professional Wrestling")]
    [InlineData("Show/Show.S01E02.Partners.in.Crime.mkv", "Partners in Crime")]
    public void OtherEpisodeTitlesAreNotParts(string path, string title)
    {
        ParsedName parsed = FilenameParser.Parse(path);
        Assert.Null(parsed.Part);
        Assert.Equal(title, parsed.EpisodeTitle);
    }

    [Theory]
    [InlineData("American.The.Bill.Hicks.Story2009.mp4", "American The Bill Hicks Story", 2009)]
    [InlineData("Apollo 13.mkv", "Apollo 13", null)]
    [InlineData("Blink182.Live.mkv", "Blink182 Live", null)]
    [InlineData("Blade Runner 2049 (2017).mkv", "Blade Runner 2049", 2017)]
    public void AYearStuckToTheLastWordIsTheYear(string file, string title, int? year)
    {
        ParsedName parsed = FilenameParser.Parse(file);
        Assert.Equal(title, parsed.Title);
        Assert.Equal(year, parsed.Year);
    }

    private static (TempVault Vault, LibraryDb Db) TwoPartVault()
    {
        var vault = new TempVault();
        vault.AddMedia("Series/X-Men '97/Season 01/X-Men.97.S01E01.Part1.mkv");
        vault.AddMedia("Series/X-Men '97/Season 01/X-Men.97.S01E01.Part2.mkv");
        vault.AddMedia("Series/X-Men '97/Season 01/X-Men.97.S01E02.mkv");
        var db = new LibraryDb(vault.Paths.DatabasePath);
        PackIndexer.ScanAll(vault.Paths, db);
        return (vault, db);
    }

    private const string Part1 = "Series/X-Men '97/Season 01/X-Men.97.S01E01.Part1.mkv";
    private const string Part2 = "Series/X-Men '97/Season 01/X-Men.97.S01E01.Part2.mkv";

    [Fact]
    public void APartedEpisodeIsListedOnceAndPlaysItsPartsInTurn()
    {
        var (vault, db) = TwoPartVault();
        using var _ = vault;
        Catalog catalog = CatalogBuilder.Build(vault.Paths, db);
        TitleCard show = catalog.Find("xmen", "xmen-97")!;
        var episodes = show.Seasons.Single(s => s.Number == 1).Episodes;

        Assert.Equal([1, 2], episodes.Select(e => e.Number));
        EpisodeInfo first = episodes[0];
        Assert.Equal([1, 2], first.Parts.Select(p => p.Number));
        Assert.Equal(Part1, first.RelativePath);
        Assert.Empty(episodes[1].Parts);

        PlayRequest play = PlayRequest.ForEpisode(show, first, 0);
        Assert.Equal(1, play.Part);
        Assert.EndsWith("Part 1 of 2", play.Subtitle);

        PlayRequest next = PlaybackPlanner.Next(catalog, play)!;
        Assert.Equal(Part2, next.RelativePath);
        Assert.Equal(2, next.Part);
        Assert.Equal(0, next.StartMs);
        Assert.True(PlaybackPlanner.IsNextPart(play, next));

        PlayRequest after = PlaybackPlanner.Next(catalog, next)!;
        Assert.Equal((1, 2), (after.Season, after.Episode));
        Assert.Null(after.Part);
        Assert.False(PlaybackPlanner.IsNextPart(next, after));
    }

    [Fact]
    public void APartedEpisodeResumesInTheRightPart()
    {
        var (vault, db) = TwoPartVault();
        using var _ = vault;

        // Part 1 watched, part 2 not started: the episode is in progress at the start of part 2.
        db.SaveProgress("xmen", Part1, 1_000_000, 1_000_000);
        EpisodeInfo episode = CatalogBuilder.Build(vault.Paths, db).Find("xmen", "xmen-97")!.Seasons[0].Episodes[0];
        Assert.Equal(Part2, episode.RelativePath);
        Assert.True(episode.Progress!.InProgress);

        // Part 2 half way: resume there.
        db.SaveProgress("xmen", Part2, 300_000, 1_000_000);
        Catalog catalog = CatalogBuilder.Build(vault.Paths, db);
        episode = catalog.Find("xmen", "xmen-97")!.Seasons[0].Episodes[0];
        Assert.Equal(Part2, episode.RelativePath);
        Assert.Equal(300_000, episode.Progress!.PositionMs);
        Assert.Contains(catalog.Shelves.Single(s => s.Id == "continue").Items, i => i.Episode?.RelativePath == Part2);

        // Both watched: the episode is watched and plays from part 1 again.
        db.SaveProgress("xmen", Part2, 1_000_000, 1_000_000);
        episode = CatalogBuilder.Build(vault.Paths, db).Find("xmen", "xmen-97")!.Seasons[0].Episodes[0];
        Assert.Equal(Part1, episode.RelativePath);
        Assert.True(episode.Progress!.Watched);
    }

    [Fact]
    public void TwoCopiesOfOneFilmAreToldApartByFileType()
    {
        using var vault = new TempVault();
        vault.AddMedia("Films/Logan (2017).mkv");
        vault.AddMedia("Films/Logan.2017.mp4");
        var db = new LibraryDb(vault.Paths.DatabasePath);
        PackIndexer.ScanAll(vault.Paths, db);
        TitleCard logan = CatalogBuilder.Build(vault.Paths, db).Find("xmen", "logan")!;
        Assert.Equal(["Standard · MKV", "Standard · MP4"], logan.Versions.Select(v => v.Label));
    }
}
