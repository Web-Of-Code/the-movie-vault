using Vault.Core;

namespace Vault.Tests;

/// <summary>A throwaway vault folder with the repo's X-Men pack data installed. Deleted on dispose.</summary>
public sealed class TempVault : IDisposable
{
    public TempVault()
    {
        Paths = new VaultPaths(Path.Combine(Path.GetTempPath(), "movievault-test-" + Guid.NewGuid().ToString("N")[..8]));
        Paths.EnsureLayout();
        PackDir = Path.Combine(Paths.PacksDir, "xmen");
        Directory.CreateDirectory(PackDir);
        File.Copy(Path.Combine(RepoPacks, "xmen", "pack.json"), Path.Combine(PackDir, "pack.json"));
    }

    /// <summary>The packs folder copied next to the test assembly from the repo.</summary>
    public static string RepoPacks => Path.Combine(AppContext.BaseDirectory, "packs");

    public VaultPaths Paths { get; }
    public string PackDir { get; }

    /// <summary>Creates a small placeholder file at a path relative to the pack folder.</summary>
    public string AddMedia(string relativeToPack, int bytes = 16)
    {
        string full = Path.Combine(PackDir, relativeToPack.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, new byte[bytes]);
        return full;
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(Paths.Root, recursive: true);
        }
        catch (IOException)
        {
            // A file still open on Windows; the temp folder is cleaned eventually.
        }
    }
}
