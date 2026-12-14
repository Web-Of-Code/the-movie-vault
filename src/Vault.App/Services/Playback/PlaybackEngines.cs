using Microsoft.UI.Dispatching;

namespace Vault.App.Services.Playback;

/// <summary>Picks the player from the "playbackEngine" setting.</summary>
public static class PlaybackEngines
{
    /// <summary>
    /// LibVLC unless the setting says "windows". If the bundled LibVLC cannot load (App\libvlc missing or damaged),
    /// Windows' own player is used instead, so the vault still plays what the PC can decode.
    /// </summary>
    public static IPlaybackEngine Create(string? setting, DispatcherQueue dispatcher)
    {
        if (string.Equals(setting, "windows", StringComparison.OrdinalIgnoreCase))
            return new WindowsMediaEngine(dispatcher);
        try
        {
            return new LibVlcEngine(dispatcher);
        }
        catch (Exception ex)
        {
            CrashLog.Write(ex);
            return new WindowsMediaEngine(dispatcher);
        }
    }
}
