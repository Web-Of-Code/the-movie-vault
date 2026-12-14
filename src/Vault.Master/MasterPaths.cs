namespace Vault.Master;

/// <summary>
/// The master app's own folder layout. Like a vault it is portable: everything lives under <see cref="Root"/>.
/// <code>
///   Master\master.json        settings (TMDB key, remembered vault folders)
///   Master\vaults\&lt;id&gt;.json  the saved catalog of each vault (shown while its drive is unplugged)
///   Master\art\&lt;id&gt;\...      small copies of each vault's posters and its hero backdrop
/// </code>
/// </summary>
public sealed class MasterPaths(string root)
{
    public const string RootEnvironmentVariable = "MOVIEVAULT_MASTER_ROOT";

    public string Root { get; } = Path.GetFullPath(root);
    public string DataDir => Path.Combine(Root, "Master");
    public string SettingsPath => Path.Combine(DataDir, "master.json");
    public string SnapshotsDir => Path.Combine(DataDir, "vaults");
    public string ArtDir => Path.Combine(DataDir, "art");

    public string SnapshotPath(string vaultId) => Path.Combine(SnapshotsDir, vaultId + ".json");

    /// <summary>The full path of an art-relative path from a snapshot.</summary>
    public string ArtPath(string relative) => Path.GetFullPath(Path.Combine(ArtDir, relative.Replace('/', Path.DirectorySeparatorChar)));

    /// <summary>An explicit folder, else MOVIEVAULT_MASTER_ROOT, else the folder above the app (portable, like a vault).</summary>
    public static MasterPaths Resolve(string? explicitRoot = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitRoot))
            return new MasterPaths(explicitRoot);
        if (Environment.GetEnvironmentVariable(RootEnvironmentVariable) is { Length: > 0 } fromEnvironment)
            return new MasterPaths(fromEnvironment);
        string app = Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar);
        return new MasterPaths(Path.GetFileName(app).Equals("App", StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(app)! : app);
    }
}
