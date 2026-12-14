using Vault.Library;

namespace Vault.Tests;

/// <summary>The Guide menu (Phase 109): the Guide button and its View + Menu fallback, the menu, volume steps, streams.</summary>
public class GuideMenuTests
{
    private static HashSet<NavCommand> Held(params NavCommand[] commands) => [.. commands];

    [Fact]
    public void GuideFiresOncePerPress()
    {
        var gate = new GuideGate();
        Assert.Equal([NavCommand.Guide], gate.Update(Held(NavCommand.Guide), 0).Fire);
        Assert.Empty(gate.Update(Held(NavCommand.Guide), 16).Fire);   // held
        Assert.Empty(gate.Update(Held(), 32).Fire);
        Assert.Equal([NavCommand.Guide], gate.Update(Held(NavCommand.Guide), 600).Fire);
    }

    [Fact]
    public void ViewAndMenuTogetherOpenTheGuideMenuAndNothingElse()
    {
        var gate = new GuideGate();
        Assert.Empty(gate.Update(Held(NavCommand.View), 0).Fire);       // View alone waits for its release
        Assert.Equal([NavCommand.Guide], gate.Update(Held(NavCommand.View, NavCommand.Menu), 40).Fire);
        Assert.Empty(gate.Update(Held(NavCommand.Menu), 90).Fire);      // View let go first: no full screen
        Assert.Empty(gate.Update(Held(), 120).Fire);                    // Menu let go: no page menu
    }

    [Fact]
    public void ViewAndMenuAloneFireWhenLetGo()
    {
        var gate = new GuideGate();
        var (fire, held) = gate.Update(Held(NavCommand.Menu, NavCommand.Down), 0);
        Assert.Empty(fire);
        Assert.Equal(Held(NavCommand.Down), held);                      // the rest goes on to the repeat gate
        Assert.Equal([NavCommand.Menu], gate.Update(Held(), 50).Fire);
        gate.Update(Held(NavCommand.View), 400);
        Assert.Equal([NavCommand.View], gate.Update(Held(), 450).Fire);
    }

    [Fact]
    public void AStreamThatTurnsTheChordIntoGuideIsStillOnePress()
    {
        // Moonlight may send the chord, then Guide in its place, with a short gap between.
        var gate = new GuideGate();
        Assert.Equal([NavCommand.Guide], gate.Update(Held(NavCommand.View, NavCommand.Menu), 0).Fire);
        Assert.Empty(gate.Update(Held(), 16).Fire);
        Assert.Empty(gate.Update(Held(NavCommand.Guide), 100).Fire);
        Assert.Empty(gate.Update(Held(NavCommand.Guide, NavCommand.View, NavCommand.Menu), 116).Fire);
        Assert.Empty(gate.Update(Held(), 300).Fire);
        Assert.Equal([NavCommand.Guide], gate.Update(Held(NavCommand.Guide), 900).Fire); // a new press later
    }

    [Fact]
    public void MenuLinesInOrderWithTheHubOnlyInsideAWing()
    {
        Assert.Equal(["Resume", "Volume", "Mute", "Back to all vaults", "Phone & TV", "Turn off the screen", "Exit The Movie Vault"],
            new GuideMenuModel(hub: true, screenOff: true).Items.Select(i => i.Label));
        Assert.DoesNotContain(new GuideMenuModel(hub: false, screenOff: true).Items, i => i.Action == GuideAction.Hub);
        Assert.Equal("Black screen (the stream stays on)",
            new GuideMenuModel(false, true, "Black screen (the stream stays on)").Items.Single(i => i.Action == GuideAction.ScreenOff).Label);
    }

    [Fact]
    public void UpAndDownWrapAndAResumes()
    {
        var menu = new GuideMenuModel(hub: false, screenOff: true);
        Assert.Equal((GuideAction.Close, 0), menu.Apply(NavCommand.Select)); // Resume is first
        menu.Apply(NavCommand.Up);
        Assert.Equal(GuideAction.Exit, menu.Current.Action);                 // wraps to the bottom
        menu.Apply(NavCommand.Down);
        Assert.Equal(GuideAction.Close, menu.Current.Action);
        Assert.Equal((GuideAction.Close, 0), menu.Apply(NavCommand.Back));
        Assert.Equal((GuideAction.Close, 0), menu.Apply(NavCommand.Guide));
    }

    [Fact]
    public void VolumeStepsWithLeftAndRightAndAMutes()
    {
        var menu = new GuideMenuModel(hub: false, screenOff: true);
        Assert.Equal((GuideAction.None, 0), menu.Apply(NavCommand.Right)); // not on Volume
        menu.Apply(NavCommand.Down);
        Assert.Equal((GuideAction.Volume, 5), menu.Apply(NavCommand.Right));
        Assert.Equal((GuideAction.Volume, -5), menu.Apply(NavCommand.Left));
        Assert.Equal((GuideAction.Mute, 0), menu.Apply(NavCommand.Select));
        menu.Apply(NavCommand.Down);
        Assert.Equal((GuideAction.Mute, 0), menu.Apply(NavCommand.Select));
    }

    [Theory]
    [InlineData(33, 5, 35)]
    [InlineData(33, -5, 30)]
    [InlineData(35, 5, 40)]
    [InlineData(35, -5, 30)]
    [InlineData(98, 5, 100)]
    [InlineData(100, 5, 100)]
    [InlineData(2, -5, 0)]
    [InlineData(0, -5, 0)]
    public void VolumeLandsOnTheFivePointGrid(int volume, int delta, int expected)
    {
        Assert.Equal(expected, GuideMenuModel.Step(volume, delta));
    }

    [Fact]
    public void ExitTakesATwiceAndMovingAwayOrBCancels()
    {
        var menu = new GuideMenuModel(hub: true, screenOff: true);
        menu.Apply(NavCommand.Up); // Exit
        Assert.Equal((GuideAction.None, 0), menu.Apply(NavCommand.Select));
        Assert.True(menu.ExitArmed);
        Assert.Equal((GuideAction.None, 0), menu.Apply(NavCommand.Back)); // B only disarms
        Assert.False(menu.ExitArmed);
        menu.Apply(NavCommand.Select);
        menu.Apply(NavCommand.Up);
        Assert.False(menu.ExitArmed);
        menu.Apply(NavCommand.Down);
        menu.Apply(NavCommand.Select);
        Assert.Equal((GuideAction.Exit, 0), menu.Apply(NavCommand.Select));
    }

    [Fact]
    public void BatteryTextOnlyForWirelessLevels()
    {
        Assert.Equal("Controller battery: low", GuideMenuModel.BatteryText(1));
        Assert.Null(GuideMenuModel.BatteryText(null));
    }

    [Fact]
    public void SunshineStreamStateFromItsLog()
    {
        Assert.Equal(SunshineStream.State.None, SunshineStream.From(false, "CLIENT CONNECTED"));
        Assert.Equal(SunshineStream.State.Unknown, SunshineStream.From(true, null));
        Assert.Equal(SunshineStream.State.Idle, SunshineStream.From(true, "[2026-12-07] Info: Sunshine version: 2025.1\n"));
        Assert.Equal(SunshineStream.State.Streaming, SunshineStream.From(true, "Info: CLIENT DISCONNECTED\nInfo: CLIENT CONNECTED\n"));
        Assert.Equal(SunshineStream.State.Idle, SunshineStream.From(true, "Info: CLIENT CONNECTED\nInfo: CLIENT DISCONNECTED\n"));
    }

    [Fact]
    public void AClickOnARowDoesWhatAOnItDoes()
    {
        // Phase 123: the mouse. Resume closes, Phone & TV opens the code panel, Exit needs a second click.
        var menu = new GuideMenuModel(hub: false, screenOff: true);
        Assert.Equal((GuideAction.Close, 0), menu.Pick(0));
        Assert.Equal((GuideAction.Mute, 0), menu.Pick(1));             // Volume: mutes, like A
        Assert.Equal((GuideAction.Phone, 0), menu.Pick(menu.Items.ToList().FindIndex(i => i.Action == GuideAction.Phone)));
        int exit = menu.Items.Count - 1;
        Assert.Equal((GuideAction.None, 0), menu.Pick(exit));
        Assert.True(menu.ExitArmed);
        Assert.Equal((GuideAction.Exit, 0), menu.Pick(exit));
        menu.Pick(exit - 1);                                           // another row disarms Exit
        Assert.False(menu.ExitArmed);
        Assert.Equal((GuideAction.None, 0), menu.Pick(exit));
        Assert.Equal((GuideAction.None, 0), menu.Pick(99));            // no such row: nothing
        Assert.Equal((GuideAction.None, 0), menu.Pick(-1));
    }
}
