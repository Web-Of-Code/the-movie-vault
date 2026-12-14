using Vault.Core;
using Vault.Library;
using Vault.Packs;

namespace Vault.Tests;

/// <summary>The home screen's grid view (Phase 66): rows, columns, the view setting and grid navigation.</summary>
public class HomeGridTests
{
    [Theory]
    [InlineData(1920, 7)]   // 16:9 stage: (1920 - 192 + 30) / 240 = 7.3
    [InlineData(1723.7, 6)] // the tablet's stage
    [InlineData(1000, 3)]
    [InlineData(300, 1)]    // never fewer than one
    public void ColumnsFitTheWidth(double width, int columns)
    {
        Assert.Equal(columns, HomeGrid.Columns(width, edge: 96, tileWidth: 210, spacing: 30));
    }

    [Fact]
    public void RowsKeepTheOrderAndTheLastRowMayBeShorter()
    {
        int[] items = Enumerable.Range(1, 229).ToArray();
        var rows = HomeGrid.Rows(items, 6);
        Assert.Equal(39, rows.Count);
        Assert.All(rows.Take(38), r => Assert.Equal(6, r.Count));
        Assert.Equal([229], rows[^1]);
        Assert.Equal(items, rows.SelectMany(r => r));
        Assert.Empty(HomeGrid.Rows(Array.Empty<int>(), 6));
    }

    [Theory]
    [InlineData(null, new string?[] { "grid" }, "grid")]          // the pack's default
    [InlineData("shelves", new string?[] { "grid" }, "shelves")]  // the viewer's pick wins
    [InlineData("grid", new string?[] { null }, "grid")]
    [InlineData(null, new string?[] { null, "grid" }, "grid")]     // first pack that sets one
    [InlineData(null, new string?[] { null }, "grid")]             // nothing set: the grid (Phase 113)
    [InlineData("tiles", new string?[] { "list" }, "grid")]        // unknown values are ignored
    public void ViewIsThePickThenThePackDefaultThenTheGrid(string? picked, string?[] packDefaults, string view)
    {
        Assert.Equal(view, HomeGrid.ViewFor(picked, packDefaults));
    }

    [Fact]
    public void GridRowsKeepTheColumnGoingUpAndDown()
    {
        var nav = new ShelfNavigator();
        nav.Reset([4, 3, 6, 6, 2]);   // top bar, Continue Watching, then three grid rows
        nav.LinkColumns([2, 3, 4]);
        nav.MoveTo(2, 4);
        Assert.True(nav.Apply(NavCommand.Down));
        Assert.Equal((3, 4), (nav.Row, nav.Column));       // same column in the next row
        Assert.True(nav.Apply(NavCommand.Down));
        Assert.Equal((4, 1), (nav.Row, nav.Column));       // clamped to the short last row
        Assert.True(nav.Apply(NavCommand.Up));
        Assert.Equal((3, 1), (nav.Row, nav.Column));       // follows the column it came from
        Assert.True(nav.Apply(NavCommand.Up));
        Assert.True(nav.Apply(NavCommand.Up));
        Assert.Equal((1, 0), (nav.Row, nav.Column));       // Continue Watching keeps its own column

        nav.Reset([4, 3, 6]);                               // a rebuild clears the links
        nav.MoveTo(2, 5);
        nav.Apply(NavCommand.Up);
        Assert.Equal((1, 0), (nav.Row, nav.Column));
    }

    [Fact]
    public void PackHomeViewIsCheckedAndConfigKeepsThePick()
    {
        using var vault = new TempVault();
        string dir = Path.Combine(vault.Paths.PacksDir, "gridtest");
        Directory.CreateDirectory(dir);
        string pack(string view) => $$"""{"schema": 1, "id": "gridtest", "name": "Grid test", "homeView": "{{view}}", "entries": []}""";

        File.WriteAllText(Path.Combine(dir, "pack.json"), pack("grid"));
        LoadedPack loaded = PackLoader.Load(dir);
        Assert.Empty(loaded.Errors);
        Assert.Equal("grid", loaded.Manifest!.HomeView);

        File.WriteAllText(Path.Combine(dir, "pack.json"), pack("tiles"));
        Assert.Contains(PackLoader.Load(dir).Errors, e => e.Contains("homeView"));

        string config = Path.Combine(vault.Paths.Root, "Vault", "config.json");
        var settings = VaultConfig.LoadOrCreate(config);
        Assert.Null(settings.HomeView);
        settings.HomeView = "shelves";
        settings.Save(config);
        Assert.Equal("shelves", VaultConfig.LoadOrCreate(config).HomeView);
    }

}
