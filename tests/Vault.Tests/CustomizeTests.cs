using Vault.Core;
using Vault.Library;

namespace Vault.Tests;

/// <summary>Customize this vault (Phase 115): moving, hiding, renaming, the opening view, reset, and typing names.</summary>
public class CustomizeTests
{
    private static readonly CustomizeShelf[] Shelves =
    [
        new("a", "series", "Series", "Alpha"),
        new("a", "collection:x", "X-Men", "Alpha"),
        new("a", "collection:y", "Young", "Alpha"),
        new("b", "collection:z", "Zed", "Beta"),
    ];

    private static CustomizeModel Model(VaultLayout? layout = null, string? packView = null) => new(layout ?? new VaultLayout(), Shelves, packView);

    private static string[] Names(CustomizeModel m) => m.Shelves.Select(m.NameOf).ToArray();

    [Fact]
    public void ListsTheShelvesThenTheSettings()
    {
        CustomizeModel m = Model();
        Assert.Equal(["Series", "X-Men", "Young", "Zed"], Names(m));
        Assert.Equal((4, 5, 6), (m.OpensInIndex, m.ResetIndex, m.Count));
        Assert.True(m.SeveralPacks);
        Assert.Equal("grid", m.OpensIn);
        Assert.Equal("shelves", Model(packView: "shelves").OpensIn);
    }

    [Fact]
    public void APicksUpUpDownMovesWithinThePackAPutsDown()
    {
        CustomizeModel m = Model();
        m.Apply(NavCommand.Down);                                    // X-Men
        Assert.Equal(CustomizeAction.None, m.Apply(NavCommand.Select));
        Assert.True(m.Carrying);
        Assert.Equal(CustomizeAction.Changed, m.Apply(NavCommand.Up));
        Assert.Equal(["X-Men", "Series", "Young", "Zed"], Names(m));
        Assert.Equal(0, m.Index);                                     // the selection follows the shelf
        Assert.Equal(CustomizeAction.None, m.Apply(NavCommand.Up));  // already first in its pack
        m.Apply(NavCommand.Down);
        m.Apply(NavCommand.Down);
        Assert.Equal(["Series", "Young", "X-Men", "Zed"], Names(m));
        Assert.Equal(CustomizeAction.None, m.Apply(NavCommand.Down)); // never into the next pack
        m.Apply(NavCommand.Select);
        Assert.False(m.Carrying);
        Assert.Equal(["series", "collection:y", "collection:x"], m.Layout.For("a").Order);
    }

    [Fact]
    public void YHidesAndShowsAndXAsksForAName()
    {
        CustomizeModel m = Model();
        m.Apply(NavCommand.Down);
        Assert.Equal(CustomizeAction.Changed, m.Apply(NavCommand.Y));
        Assert.True(m.IsHidden(m.CurrentShelf!));
        Assert.Equal(["collection:x"], m.Layout.For("a").Hidden);
        Assert.Equal(CustomizeAction.Changed, m.Apply(NavCommand.Y));
        Assert.False(m.Layout.Packs.ContainsKey("a"));                // nothing left: no layout for the pack

        Assert.Equal(CustomizeAction.Rename, m.Apply(NavCommand.X));
        Assert.Equal(CustomizeAction.Changed, m.Rename("Mutants"));
        Assert.Equal("Mutants", m.NameOf(m.CurrentShelf!));
        m.Rename("  ");
        Assert.Equal("X-Men", m.NameOf(m.CurrentShelf!));             // blank: the pack's name again
        Assert.True(m.Layout.IsEmpty);
    }

    [Fact]
    public void OpensInSwitchesAndResetAsksOnce()
    {
        var layout = new VaultLayout();
        layout.Edit("a").SetHidden("series", true);
        CustomizeModel m = Model(layout);
        m.Apply(NavCommand.Up);
        m.Apply(NavCommand.Up);                                       // Opens in (wrapped from the top)
        Assert.Equal(m.OpensInIndex, m.Index);
        Assert.Equal(CustomizeAction.Changed, m.Apply(NavCommand.Right));
        Assert.Equal("shelves", m.Layout.OpensIn);
        m.Apply(NavCommand.Select);
        Assert.Equal("grid", m.Layout.OpensIn);

        m.Apply(NavCommand.Down);                                     // Reset
        Assert.Equal(CustomizeAction.None, m.Apply(NavCommand.Select));
        Assert.True(m.ResetArmed);
        Assert.Equal(CustomizeAction.None, m.Apply(NavCommand.Back)); // B cancels the question, not the screen
        Assert.False(m.ResetArmed);
        m.Apply(NavCommand.Select);
        Assert.Equal(CustomizeAction.Changed, m.Apply(NavCommand.Select));
        Assert.True(m.Layout.IsEmpty);
        Assert.Equal(CustomizeAction.Done, m.Apply(NavCommand.Back));
    }

    [Fact]
    public void BPutsACarriedShelfDownBeforeLeaving()
    {
        CustomizeModel m = Model();
        m.Apply(NavCommand.Select);
        Assert.Equal(CustomizeAction.None, m.Apply(NavCommand.Back));
        Assert.False(m.Carrying);
        Assert.Equal(CustomizeAction.Done, m.Apply(NavCommand.Back));
    }

    [Theory]
    [InlineData("", "STREET LEVEL", "Street Level")]
    [InlineData("Street", " ", "Street ")]
    [InlineData("Street ", " ", "Street ")]  // one space at a time
    [InlineData("", " ", "")]                // no leading space
    [InlineData("Mcu", "2", "Mcu2")]
    public void TypedNamesStartEachWordInCapitals(string name, string typed, string expected)
    {
        Assert.Equal(expected, OnScreenKeys.TypeName(name, typed));
    }

    [Fact]
    public void TheRenameKeyboardHasDone()
    {
        Assert.Equal(["SPACE", "DELETE", "CLEAR", "DONE"], OnScreenKeys.Layout(done: true)[^1]);
        Assert.Equal(["SPACE", "DELETE", "CLEAR"], OnScreenKeys.Layout(done: false)[^1]);
    }

    [Fact]
    public void AReadOnlyVaultCantBeCustomized()
    {
        using var vault = new TempVault();
        string path = vault.Paths.ConfigPath;
        Assert.Null(VaultLayout.CanSave(path));
        VaultConfig.LoadOrCreate(path);
        File.SetAttributes(path, FileAttributes.ReadOnly);
        try
        {
            Assert.Equal("its settings file is read-only", VaultLayout.CanSave(path));
        }
        finally
        {
            File.SetAttributes(path, FileAttributes.Normal);
        }
        Assert.False(File.Exists(Path.Combine(vault.Paths.DataDir, ".write-check.tmp")));
    }
}
