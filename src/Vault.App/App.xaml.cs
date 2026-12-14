using Microsoft.UI.Xaml;
using Vault.App.Services;
using Vault.Core;

namespace Vault.App;

public partial class App : Application
{
    private MainWindow? _window;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) => CrashLog.Write(e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => { if (e.ExceptionObject is Exception ex) CrashLog.Write(ex); };
        TaskScheduler.UnobservedTaskException += (_, e) => CrashLog.Write(e.Exception);
    }

    public static AppOptions Options { get; private set; } = new(null, null, false, null);
    public static VaultSession Session { get; private set; } = null!;

    /// <summary>The master vault (started with --master), or null for a single vault.</summary>
    public static Vault.Master.MasterLibrary? Master { get; private set; }

    public static bool IsMaster => Master is not null;

    /// <summary>Master mode: the vault whose wing is open becomes the session every page reads.</summary>
    public static void UseSession(VaultSession session) => Session = session;

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        Options = AppOptions.Parse(Environment.GetCommandLineArgs().Skip(1).ToList());
        if (Options.Master)
        {
            var masterPaths = Vault.Master.MasterPaths.Resolve(Options.MasterRoot);
            Func<IReadOnlyList<Vault.Master.SearchRoot>>? roots = Options.MasterSearch is { Count: > 0 } folders
                ? () => [.. folders.Select(Vault.Master.SearchRoot.ForFolder)]
                : null;
            Master = new Vault.Master.MasterLibrary(masterPaths, roots);
            // A stand-in until a wing is opened: the master's own folder, with default settings and no packs.
            Session = new VaultSession(new VaultPaths(masterPaths.Root));
        }
        else
        {
            Session = new VaultSession(VaultPaths.Resolve(Options.Root));
        }
        _window = new MainWindow();
        _window.Activate();
        // --minimized (a client started at sign-in): to the taskbar once shown; opening it gives the maximized window.
        if (Options.Minimized && _window.AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter)
            presenter.Minimize();
        if (!string.Equals(Session.Config.PlaybackEngine, "windows", StringComparison.OrdinalIgnoreCase))
            Services.Playback.LibVlcEngine.WarmUp();
    }
}

public static class CrashLog
{
    /// <summary>Appends an unhandled exception to crash.log next to the app.</summary>
    public static void Write(Exception exception)
    {
        try
        {
            File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "crash.log"), $"[{DateTime.Now:O}] {exception}\n\n");
        }
        catch (IOException)
        {
        }
    }
}
