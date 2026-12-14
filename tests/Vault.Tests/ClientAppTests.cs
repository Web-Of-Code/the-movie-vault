using Vault.Core.Probe;
using Vault.Library;
using Vault.Master;

namespace Vault.Tests;

/// <summary>Phase 104: the client app's logic without its screens (Connect steps, wording, the computer's caps).</summary>
public class ClientAppTests
{
    [Fact]
    public void FirstStartOffersBothChoices()
    {
        var flow = new ConnectFlow();
        Assert.Equal(ConnectStep.Choose, flow.Step);
        Assert.Equal(["This computer holds vaults", "Connect to The Movie Vault on another computer"], flow.Rows);
        Assert.Equal(ConnectAction.HoldVaults, flow.Apply(NavCommand.Select));
        flow.Apply(NavCommand.Down);
        Assert.Equal(ConnectAction.Discover, flow.Apply(NavCommand.Select));
        Assert.Equal(ConnectStep.Find, flow.Step);
        flow.Apply(NavCommand.Back);
        Assert.Equal(ConnectStep.Choose, flow.Step);
    }

    [Fact]
    public void AFoundServerThenTheCodeByController()
    {
        var flow = new ConnectFlow();
        flow.Apply(NavCommand.Down);
        flow.Apply(NavCommand.Select);
        flow.Searched(true);
        flow.Searched(false, [new FoundServer("Vault PC", "192.168.1.20:8766")]);
        // Phase 121: the only server found goes straight to its code; Back shows the list.
        Assert.Equal(ConnectStep.Code, flow.Step);
        flow.Apply(NavCommand.Back);
        Assert.Equal(["Vault PC  ·  192.168.1.20:8766", "Type an address"], flow.Rows);
        flow.Apply(NavCommand.Select);
        Assert.Equal(ConnectStep.Code, flow.Step);
        Assert.Equal("192.168.1.20:8766", flow.Address);

        // 4 8 2 9 1 3 with the D-pad: Up raises a digit, Down lowers it (9 below 0), Right moves on.
        int[] code = [4, 8, 2, 9, 1, 3];
        foreach (int digit in code)
        {
            for (int i = 0; i < digit; i++)
                flow.Apply(NavCommand.Up);
            flow.Apply(NavCommand.Right);
        }
        Assert.Equal("482913", flow.Code);
        flow.Apply(NavCommand.Down);
        flow.Apply(NavCommand.Down);
        flow.Apply(NavCommand.Down);
        flow.Apply(NavCommand.Down); // 3 → 9
        Assert.Equal("482919", flow.Code);
        Assert.Equal(ConnectAction.Pair, flow.Apply(NavCommand.Select));
        Assert.Equal(ConnectStep.Pairing, flow.Step);

        flow.PairFailed("Wrong code");
        Assert.Equal(ConnectStep.Code, flow.Step);
        Assert.Equal("", flow.Code);
        Assert.Equal(ConnectAction.None, flow.Apply(NavCommand.Select)); // not six digits yet
        flow.Apply(NavCommand.Back);
        Assert.Equal(ConnectStep.Find, flow.Step);
    }

    [Fact]
    public void ATypedAddressAndCodeByKeyboard()
    {
        var flow = new ConnectFlow();
        flow.Apply(NavCommand.Down);
        flow.Apply(NavCommand.Select);
        flow.Searched(false, []);
        Assert.Equal(["Type an address"], flow.Rows);
        flow.Apply(NavCommand.Select);
        Assert.Equal(ConnectStep.Address, flow.Step);
        Assert.Equal(ConnectAction.None, flow.Apply(NavCommand.Select)); // nothing typed
        flow.Type("VAULT-PX");
        Assert.True(flow.Backspace());
        flow.Type("C:8766");
        Assert.Equal("vault-pc:8766", flow.Address);
        flow.Apply(NavCommand.Select);
        flow.Type("12a34 5678");
        Assert.Equal("123456", flow.Code); // digits only, six at most
        Assert.True(flow.Backspace());
        Assert.Equal("12345", flow.Code);
        flow.Apply(NavCommand.Back);
        Assert.Equal(ConnectStep.Address, flow.Step); // typed, so back to the address
    }

    [Fact]
    public void PairingAgainCanLeaveOrUseThisComputersVaults()
    {
        var flow = new ConnectFlow(pairAgain: true);
        Assert.Equal(ConnectStep.Find, flow.Step);
        Assert.Equal(["Type an address", "Use this computer's own vaults instead"], flow.Rows);
        flow.Apply(NavCommand.Down);
        Assert.Equal(ConnectAction.UseOwnVaults, flow.Apply(NavCommand.Select));
        Assert.Equal(ConnectAction.Leave, flow.Apply(NavCommand.Back));
    }

    [Fact]
    public void TheComputerPlaysEveryFileAsItIsUpTo1080p()
    {
        TvCaps computer = TvCaps.Parse(TvCaps.Computer);
        ProbeResult File(string codec, int height, params ProbedStream[] audio) =>
            new("x", 100, [new(0, "video", codec, null, null, null, true, StreamSupport.Native, height), .. audio]);
        ProbedStream A(int i, string codec, bool def = false) => new(i, "audio", codec, null, "eng", 6, def, StreamSupport.Native);

        // DTS in an AVI, and a default track that is not the first: LibVLC handles both itself.
        Assert.Equal(TvPlayMode.Direct, TvPlayback.Plan(File("vc1", 1080, A(1, "dts")), computer, ".avi", maxHeight: 1080).Mode);
        Assert.Equal(TvPlayMode.Direct, TvPlayback.Plan(File("h264", 720, A(1, "ac3"), A(2, "truehd", def: true)), computer, ".mkv", maxHeight: 1080).Mode);
        Assert.Equal(TvPlayMode.Direct, TvPlayback.Plan(File("mpeg2video", 576, A(1, "mp2")), computer, ".mpg", maxHeight: 1080).Mode);
        Assert.Equal(TvPlayMode.Direct, TvPlayback.Plan(File("h264", 1080, A(1, "pcm_s16le")), computer, ".mov", maxHeight: 1080).Mode);
        TvPlan uhd = TvPlayback.Plan(File("hevc", 2160, A(1, "truehd")), computer, ".mkv", maxHeight: 1080);
        Assert.Equal(TvPlayMode.Transcode, uhd.Mode);
        Assert.StartsWith("4K video converted to 1080p", uhd.Reason);
    }
}
