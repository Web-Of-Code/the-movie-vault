using Vault.Core;
using Vault.Library;
using Vault.Packs;

namespace Vault.Tests;

public class TimelineTests
{
    [Fact]
    public void XmenTimelineAndThemesLoadCleanly()
    {
        LoadedPack pack = PackLoader.Load(Path.Combine(TempVault.RepoPacks, "xmen"));
        Loaded<PackTimeline> timeline = PackExtras.LoadTimeline(pack);
        Loaded<PackThemes> themes = PackExtras.LoadThemes(pack);
        Assert.Empty(timeline.Errors);
        Assert.Empty(themes.Errors);
        Assert.Equal(7, timeline.Value!.Branches.Count);
        Assert.Equal(7, themes.Value!.Eras.Count);

        // Every pack entry is on the map at least once.
        var onMap = timeline.Value.Events.Select(e => e.Entry).ToHashSet();
        Assert.All(pack.Manifest!.Entries, e => Assert.Contains(e.Id, onMap));
    }

    [Fact]
    public void MissingExtrasAreFineAndBrokenOnesAreReported()
    {
        using var vault = new TempVault();
        LoadedPack pack = PackLoader.LoadAll(vault.Paths).Single();
        Assert.Null(PackExtras.LoadTimeline(pack).Value);
        Assert.Empty(PackExtras.LoadTimeline(pack).Errors);

        File.WriteAllText(Path.Combine(vault.PackDir, "themes.json"), "{ nope");
        Assert.Single(PackExtras.LoadThemes(pack).Errors);

        var bad = new PackTimeline
        {
            Branches = [new() { Id = "a", Color = "blue" }, new() { Id = "a" }, new() { Id = "b", From = "zzz" }],
            Events = [new() { Entry = "nobody" }, new() { Entry = "logan", Branch = "c" }],
        };
        List<string> errors = PackExtras.Validate(bad, pack.Manifest!);
        Assert.Contains(errors, e => e.Contains("listed twice"));
        Assert.Contains(errors, e => e.Contains("not #RRGGBB"));
        Assert.Contains(errors, e => e.Contains("unknown branch \"zzz\""));
        Assert.Contains(errors, e => e.Contains("unknown entry \"nobody\""));
        Assert.Contains(errors, e => e.Contains("unknown branch \"c\""));

        var themes = new PackThemes { Eras = { ["classic"] = new EraTheme { Accent = "#123456", Accent2 = "#zzzzzz" } } };
        List<string> themeErrors = PackExtras.Validate(themes, pack.Manifest!);
        Assert.Contains(themeErrors, e => e.Contains("accent2"));
        Assert.Contains(themeErrors, e => e.Contains("no era \"logan\""));
    }

    [Fact]
    public void LayoutPlacesTitlesOnLanesByYear()
    {
        using var vault = new TempVault();
        File.Copy(Path.Combine(TempVault.RepoPacks, "xmen", "timeline.json"), Path.Combine(vault.PackDir, "timeline.json"));
        var db = new LibraryDb(vault.Paths.DatabasePath);
        PackIndexer.ScanAll(vault.Paths, db);
        Catalog catalog = CatalogBuilder.Build(vault.Paths, db);
        LoadedPack pack = catalog.Packs.Single();

        TimelineMap map = TimelineLayout.Build("xmen", PackExtras.LoadTimeline(pack).Value!, catalog);

        Assert.Equal(map.Years.Order(), map.Years);
        Assert.Equal(1962, map.Years[0]);
        Assert.Equal(2029, map.Years[^1]);
        // The Deadpool lanes hold only optional titles without files, so they are not drawn.
        Assert.Equal(["original", "logan", "reset", "revised", "animated"], map.Lanes.Select(l => l.Branch.Id));

        // Days of Future Past is on the map twice: 2023 on the original lane, 1973 where history changes.
        var dofp = map.Lanes.SelectMany(l => l.Nodes).Where(n => n.Card.EntryId == "dofp").ToList();
        Assert.Equal([2023, 1973], dofp.Select(n => n.StoryYear));

        TimelineLane reset = map.Lanes.Single(l => l.Branch.Id == "reset");
        Assert.Equal(0, reset.ParentLane);
        Assert.Equal(map.ColumnOf(1973), reset.ForkColumn);
        TimelineLane animated = map.Lanes.Single(l => l.Branch.Id == "animated");
        Assert.Null(animated.ParentLane);

        // Nodes in a lane run left to right.
        Assert.All(map.Lanes, l => Assert.Equal(l.Nodes.Select(n => n.Column).Order(), l.Nodes.Select(n => n.Column)));
    }

    [Fact]
    public void LanesWithoutTitlesAreDroppedUnlessTheyLeadSomewhere()
    {
        using var vault = new TempVault();
        var db = new LibraryDb(vault.Paths.DatabasePath);
        PackIndexer.ScanAll(vault.Paths, db);
        Catalog catalog = CatalogBuilder.Build(vault.Paths, db);
        var timeline = new PackTimeline
        {
            Branches = [new() { Id = "root" }, new() { Id = "middle", From = "root", ForkYear = 1990 }, new() { Id = "leaf", From = "middle", ForkYear = 2000 }, new() { Id = "empty" }],
            Events = [new() { Entry = "logan", Branch = "leaf", StoryYear = 2029 }],
        };
        TimelineMap map = TimelineLayout.Build("xmen", timeline, catalog);
        Assert.Equal(["root", "middle", "leaf"], map.Lanes.Select(l => l.Branch.Id));
        Assert.Equal([1990, 2000, 2029], map.Years);
        Assert.Equal((1, 1), (map.Lanes[2].ParentLane!.Value, map.Lanes[2].ForkColumn!.Value));
    }
}
