using Windows.Graphics;

namespace Vault.App.Services;

/// <summary>
/// Command-line options.
///   --root &lt;folder&gt;         vault folder (default: MOVIEVAULT_ROOT, then the app's own folder)
///   --window x,y,w,h         window position and size in screen pixels (for test runs on a chosen display)
///   --fullscreen             start full screen
///   --minimized              start minimized to the taskbar (a client started at sign-in, phase 121)
///   --test-pipe &lt;name&gt;      accept simulated input and screenshot requests on a named pipe (tests only)
///   --master                 run as the master vault: every vault on every drive, in one hub
///   --master-root &lt;folder&gt;  the master's own folder (default: MOVIEVAULT_MASTER_ROOT, then the folder above App\)
///   --master-search &lt;a;b&gt;   look for vaults only in these folders instead of every drive (tests)
/// </summary>
public sealed record AppOptions(string? Root, RectInt32? Window, bool FullScreen, string? TestPipe, bool Master = false, string? MasterRoot = null,
    IReadOnlyList<string>? MasterSearch = null, bool Minimized = false)
{
    public static AppOptions Parse(IReadOnlyList<string> args)
    {
        string? root = null, pipe = null, masterRoot = null;
        bool master = false;
        List<string>? masterSearch = null;
        RectInt32? window = null;
        bool fullScreen = false, minimized = false;
        for (int i = 0; i < args.Count; i++)
        {
            string arg = args[i];
            string? Next() => i + 1 < args.Count ? args[++i] : null;
            switch (arg)
            {
                case "--root":
                    root = Next();
                    break;
                case "--test-pipe":
                    pipe = Next();
                    break;
                case "--master":
                    master = true;
                    break;
                case "--master-root":
                    masterRoot = Next();
                    master = true;
                    break;
                case "--master-search":
                    masterSearch = [.. (Next() ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
                    master = true;
                    break;
                case "--minimized":
                    minimized = true;
                    break;
                case "--fullscreen":
                    fullScreen = true;
                    break;
                case "--window":
                    int[] n = (Next() ?? "").Split(',').Select(s => int.TryParse(s, out int v) ? v : -1).ToArray();
                    if (n.Length == 4 && n[2] > 0 && n[3] > 0)
                        window = new RectInt32(n[0], n[1], n[2], n[3]);
                    break;
            }
        }
        return new AppOptions(root, window, fullScreen, pipe, master, masterRoot, masterSearch, minimized);
    }
}
