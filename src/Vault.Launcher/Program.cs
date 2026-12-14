using System.Diagnostics;
using System.Runtime.InteropServices;

// Starts the app that lives in App\ next to this launcher, with this folder as the vault root (or, named
// "The Movie Vault Master.exe", as the master's folder).
// Any arguments (such as --fullscreen) are passed on.
string root = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
string app = Path.Combine(root, "App", "TheMovieVault.exe");
if (!File.Exists(app))
{
    MessageBoxW(IntPtr.Zero, $"The app is missing:\n{app}\n\nCopy the whole The Movie Vault folder again.", "The Movie Vault", 0x10);
    return 1;
}

var start = new ProcessStartInfo(app) { UseShellExecute = false, WorkingDirectory = Path.Combine(root, "App") };
start.ArgumentList.Add("--root");
start.ArgumentList.Add(root);
// The master vault's launcher is the same program named "The Movie Vault Master.exe": it opens the hub of every vault
// on every drive, with this folder as the master's own folder.
if (Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? "").Contains("Master", StringComparison.OrdinalIgnoreCase))
{
    start.ArgumentList.Add("--master-root");
    start.ArgumentList.Add(root);
}
foreach (string arg in args)
    start.ArgumentList.Add(arg);
Process.Start(start);
return 0;

[DllImport("user32.dll", CharSet = CharSet.Unicode)]
static extern int MessageBoxW(IntPtr owner, string text, string caption, uint type);
