using System.Text.Json.Nodes;
using Vault.Core;
using Vault.Library;
using Vault.Packs;

namespace Vault.Tests;

/// <summary>The owner's vault layout (Phase 113): shelf order, hidden shelves, names and the opening view.</summary>
public class VaultLayoutTests
{
    private static readonly string[] McuShelves =
        ["series", "collection:infinity-saga", "collection:multiverse-saga", "collection:xmen", "collection:spider-verse", "collection:street-level", "collection:animated"];

    private static TempVault McuVault()
    {
        var vault = new TempVault();
        string packDir = Path.Combine(vault.Paths.PacksDir, "mcu");
        Directory.CreateDirectory(packDir);
        File.Copy(Path.Combine(TempVault.RepoPacks, "mcu", "pack.json"), Path.Combine(packDir, "pack.json"));
        return vault;
    }

    private static Catalog Build(TempVault vault, VaultLayout? layout)
    {
        var db = new LibraryDb(vault.Paths.DatabasePath);
        PackIndexer.ScanAll(vault.Paths, db);
        return CatalogBuilder.Build(vault.Paths, db, layout);
    }

    private static List<string> McuTitles(Catalog catalog) =>
        catalog.Shelves.Where(s => s.Id.StartsWith("mcu:collection:", StringComparison.Ordinal) || s.Id == "mcu:series").Select(s => s.Title).ToList();



    [Fact]
    public void MovingStopsAtTheEnds()
    {
        var layout = new PackLayout();
        layout.Move("series", -1, McuShelves);
        Assert.Equal(McuShelves, VaultLayout.Arrange(layout, McuShelves));
        layout.Move("series", +100, McuShelves);
        Assert.Equal("series", VaultLayout.Arrange(layout, McuShelves)[^1]);
        layout.Move("collection:not-there", +1, McuShelves); // ignored
        Assert.Equal(McuShelves.Length, layout.Order.Count);
    }

    [Fact]
    public void APackThatGainsOrLosesShelvesKeepsTheOwnersOrder()
    {
        // Saved when the pack had "gone" and no "new".
        var layout = new PackLayout
        {
            Order = ["collection:b", "collection:gone", "collection:a"],
            Hidden = ["collection:gone", "collection:a"],
            Names = new() { ["collection:gone"] = "Old", ["collection:b"] = "Bee" },
        };
        string[] now = ["collection:a", "collection:b", "collection:new"];

        // The owner's order first, a shelf added later at the end, a dropped one ignored.
        Assert.Equal(["collection:b", "collection:a", "collection:new"], VaultLayout.Arrange(layout, now));

        Assert.True(VaultLayout.Tidy(layout, now));
        Assert.Equal(["collection:b", "collection:a", "collection:new"], layout.Order);
        Assert.Equal(["collection:a"], layout.Hidden);
        Assert.Equal(["collection:b"], layout.Names.Keys);
        Assert.False(VaultLayout.Tidy(layout, now));
    }

    [Fact]
    public void TheLayoutIsSavedInConfigJsonBesideTheOtherSettings()
    {
        using var vault = new TempVault();
        string path = vault.Paths.ConfigPath;
        var config = VaultConfig.LoadOrCreate(path);
        config.TmdbApiKey = "key";
        config.Save(path);
        Assert.Null(JsonNode.Parse(File.ReadAllText(path))!["layout"]); // nothing set: nothing written

        var layout = new VaultLayout { OpensIn = VaultLayout.Shelves };
        layout.Edit("xmen").SetHidden("series", true);
        layout.Edit("xmen").Rename("collection:a", "Alpha");
        Assert.Null(VaultLayout.TrySave(path, layout));
        Assert.False(File.Exists(path + ".tmp"));

        // The vault's own app and the master read the same thing; other settings are kept.
        VaultConfig reread = VaultConfig.LoadOrCreate(path);
        Assert.Equal("key", reread.TmdbApiKey);
        Assert.Equal("shelves", reread.Layout.OpensIn);
        Assert.Equal(["series"], reread.Layout.For("xmen").Hidden);
        Assert.Equal("Alpha", VaultLayout.Load(path).For("xmen").Names["collection:a"]);

        // The app saving its own settings keeps the layout.
        reread.Language = "fr-FR";
        reread.Save(path);
        Assert.Equal("Alpha", VaultLayout.Load(path).For("xmen").Names["collection:a"]);

        // Reset to default: no layout left in the file.
        Assert.Null(VaultLayout.TrySave(path, new VaultLayout()));
        Assert.Null(JsonNode.Parse(File.ReadAllText(path))!["layout"]);
        Assert.Equal("fr-FR", VaultConfig.LoadOrCreate(path).Language);
        Assert.True(VaultLayout.Load(path).IsEmpty);
    }

    [Fact]
    public void AMissingOrBrokenLayoutReadsAsEmpty()
    {
        using var vault = new TempVault();
        string path = vault.Paths.ConfigPath;
        Assert.True(VaultLayout.Load(path).IsEmpty);
        File.WriteAllText(path, "{ \"layout\": { \"packs\": 5 } }");
        Assert.True(VaultLayout.Load(path).IsEmpty);
        File.WriteAllText(path, "{ // comment\n \"layout\": { \"opensIn\": \"grid\" }, }");
        Assert.Equal("grid", VaultLayout.Load(path).OpensIn);
    }

    [Fact]
    public void AReadOnlyVaultSaysWhyAndIsNotChanged()
    {
        using var vault = new TempVault();
        string path = vault.Paths.ConfigPath;
        VaultConfig.LoadOrCreate(path);
        string before = File.ReadAllText(path);
        File.SetAttributes(path, FileAttributes.ReadOnly);
        try
        {
            var layout = new VaultLayout { OpensIn = VaultLayout.Shelves };
            Assert.NotNull(VaultLayout.TrySave(path, layout));
            Assert.Equal(before, File.ReadAllText(path));
            Assert.False(File.Exists(path + ".tmp"));
        }
        finally
        {
            File.SetAttributes(path, FileAttributes.Normal);
        }
    }

    [Theory]
    [InlineData(null, null, "grid")]          // every vault opens in the grid by default
    [InlineData(null, "shelves", "shelves")]  // the pack's homeView is the fallback
    [InlineData("shelves", "grid", "shelves")] // the owner's "Opens in" wins
    [InlineData("grid", "shelves", "grid")]
    public void TheVaultOpensInTheOwnersViewThenThePacksThenTheGrid(string? opensIn, string? packView, string view)
    {
        Assert.Equal(view, HomeGrid.OpensIn(new VaultLayout { OpensIn = opensIn }, [packView]));
    }
}
