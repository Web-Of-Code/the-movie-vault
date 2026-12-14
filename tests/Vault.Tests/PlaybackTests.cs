using Vault.Core;
using Vault.Library;
using Vault.Packs;

namespace Vault.Tests;

public class PlaybackTests
{
    [Fact]
    public void NextEpisodeSkipsMissingFilesAndCrossesSeasons()
    {
        using var vault = new TempVault();
        vault.AddMedia("Series/X-Men '97/Season 01/X-Men '97 - S01E01.mkv");
        vault.AddMedia("Series/X-Men '97/Season 01/X-Men '97 - S01E03.mkv"); // E02 missing
        vault.AddMedia("Series/X-Men '97/Season 02/X-Men '97 - S02E01.mkv");
        vault.AddMedia("Films/Logan (2017).mkv");
        var db = new LibraryDb(vault.Paths.DatabasePath);
        PackIndexer.ScanAll(vault.Paths, db);
        db.SaveProgress("xmen", "Series/X-Men '97/Season 02/X-Men '97 - S02E01.mkv", 120_000, 1_800_000);
        Catalog catalog = CatalogBuilder.Build(vault.Paths, db);
        TitleCard show = catalog.Find("xmen", "xmen-97")!;

        PlayRequest first = PlayRequest.ForEpisode(show, show.Seasons[0].Episodes[0], 0);
        Assert.Equal("S01E01  ·  Episode 1", first.Subtitle);

        PlayRequest second = PlaybackPlanner.Next(catalog, first)!;
        Assert.Equal((1, 3), (second.Season, second.Episode));

        PlayRequest third = PlaybackPlanner.Next(catalog, second)!;
        Assert.Equal((2, 1), (third.Season, third.Episode));
        Assert.Equal(120_000, third.StartMs); // the next episode was started before: resume it

        Assert.Null(PlaybackPlanner.Next(catalog, third));

        TitleCard logan = catalog.Find("xmen", "logan")!;
        Assert.Null(PlaybackPlanner.Next(catalog, PlayRequest.ForFilm(logan, logan.Versions[0], 0)));
    }

    [Fact]
    public void RewatchingAWatchedFilmOffersResume()
    {
        using var vault = new TempVault();
        vault.AddMedia("Films/Logan (2017).mkv");
        var db = new LibraryDb(vault.Paths.DatabasePath);
        PackIndexer.ScanAll(vault.Paths, db);
        db.SaveProgress("xmen", "Films/Logan (2017).mkv", 40_000, 40_000); // finished
        Assert.DoesNotContain(CatalogBuilder.Build(vault.Paths, db).Shelves, s => s.Id == "continue");

        db.SaveProgress("xmen", "Films/Logan (2017).mkv", 10_000, 40_000); // started again
        WatchProgress progress = db.GetProgress("xmen", "Films/Logan (2017).mkv")!;
        Assert.True(progress.Watched);     // it stays watched
        Assert.True(progress.InProgress);  // and can be resumed
        Shelf shelf = CatalogBuilder.Build(vault.Paths, db).Shelves[0];
        Assert.Equal("continue", shelf.Id);
        Assert.Equal("logan", shelf.Items.Single().Card.EntryId);
    }

    [Theory]
    [InlineData(60_000, 1_000_000, 60_000)]
    [InlineData(960_000, 1_000_000, 0)]   // almost finished: start over
    [InlineData(-5, 1_000_000, 0)]
    [InlineData(5_000, 0, 5_000)]         // unknown duration: trust the saved spot
    public void StartPosition(long saved, long duration, long expected) =>
        Assert.Equal(expected, PlaybackPlanner.StartPosition(saved, duration));

    [Fact]
    public void SeekStaysInsideTheFile()
    {
        Assert.Equal(0, PlaybackPlanner.Seek(5_000, -10_000, 60_000));
        Assert.Equal(59_000, PlaybackPlanner.Seek(50_000, 30_000, 60_000));
        Assert.Equal(40_000, PlaybackPlanner.Seek(10_000, 30_000, 60_000));
    }

    [Theory]
    [InlineData(0, "0:00")]
    [InlineData(65_000, "1:05")]
    [InlineData(3_723_000, "1:02:03")]
    public void Clock(long ms, string expected) => Assert.Equal(expected, PlaybackPlanner.Clock(ms));

    [Theory]
    [InlineData("en", "eng", true)]
    [InlineData("eng", "en-US", true)]
    [InlineData("spa", "es", true)]
    [InlineData("fre", "fr", true)]    // ISO 639-2/B code, as in many MKV files
    [InlineData("ger", "deu", true)]
    [InlineData("en", "es", false)]
    [InlineData("und", "und", false)]
    [InlineData("", "", false)]
    public void LanguagesCompare(string a, string b, bool same) => Assert.Equal(same, Languages.Same(a, b));

    [Theory]
    [InlineData("eng", "English")]
    [InlineData("en-US", "English")]
    [InlineData("spa", "Spanish")]
    [InlineData("und", "Unknown")]
    [InlineData(null, "Unknown")]
    [InlineData("qqq", "qqq")]
    [InlineData("fre", "French")]
    public void LanguagesDisplay(string? code, string expected) => Assert.Equal(expected, Languages.Display(code));

    [Theory]
    [InlineData("ita,eng,spa", 0, null, "en", 1)]     // Daryl Dixon S1: Italian is the file default, English is there
    [InlineData("ita,eng,spa", 0, "es", "en", 2)]     // a remembered language wins
    [InlineData("ita,eng,spa", 0, "de", "en", 1)]     // remembered but missing: the viewer's language
    [InlineData("eng,ita", 0, null, "en", null)]      // already English: keep the default
    [InlineData("jpn,eng", 0, null, "fr", null)]      // no track in the viewer's language: keep the default
    [InlineData("und,eng", 0, null, "en", null)]      // untagged default: keep it
    [InlineData("eng", 0, "it", "en", null)]
    [InlineData("ita,eng,spa", -1, null, "en", 1)]    // the player has not picked a track yet: the first is the default
    [InlineData("Track 1 - [Italian],Track 2 - [English]", 0, null, "en", 1)]   // languages only in LibVLC's labels
    public void StartingAudioPrefersTheViewersLanguageOverAForeignDefault(string languages, int selected, string? remembered, string viewer, int? expected)
    {
        var tracks = languages.Split(',').Select((l, i) => (i, (string?)l)).ToList();
        Assert.Equal(expected, Languages.StartingAudio(tracks, selected, remembered, viewer));
    }

    [Theory]
    [InlineData(null, "en-US", "en")]
    [InlineData("es", "en-US", "es,en")]
    [InlineData("eng", "en-US", "en")]
    [InlineData(null, null, "")]
    [InlineData("qqq", "", "")]
    public void PreferredAudioLanguagesPutTheRememberedOneFirst(string? remembered, string? vault, string expected) =>
        Assert.Equal(expected, string.Join(",", Languages.Preferred(remembered, vault)));

    [Theory]
    [InlineData(0, 1000, 600_000, 0)]
    [InlineData(500, 1000, 600_000, 300_000)]        // half-way along the bar
    [InlineData(250, 1000, 3_620_000, 905_000)]
    [InlineData(-40, 1000, 600_000, 0)]              // dragged off the left end
    [InlineData(1200, 1000, 600_000, 599_000)]       // off the right end: a second before the end, like the step buttons
    [InlineData(300, 0, 600_000, 0)]                 // bar not laid out yet
    [InlineData(300, 1000, 0, 0)]                    // length not known yet
    public void ThePointerOnTheSeekBarPicksThePosition(double x, double width, long duration, long expected) =>
        Assert.Equal(expected, PlaybackPlanner.PositionAt(x, width, duration));
}
