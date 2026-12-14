namespace Vault.Core;

/// <summary>
/// The portable folder layout. Every path the app stores is relative to <see cref="Root"/>, so the whole
/// vault (app, packs, media, database) can be moved to another drive or PC and keep working.
/// </summary>
public sealed class VaultPaths
{
    public const string RootEnvironmentVariable = "MOVIEVAULT_ROOT";

    public VaultPaths(string root)
    {
        Root = Path.GetFullPath(root);
    }

    public string Root { get; }
    public string PacksDir => Path.Combine(Root, "Packs");
    public string DataDir => Path.Combine(Root, "Vault");
    public string DatabasePath => Path.Combine(DataDir, "library.db");
    public string ConfigPath => Path.Combine(DataDir, "config.json");
    public string IncomingDir => Path.Combine(Root, "Incoming");
    public string ToolsDir => Path.Combine(Root, "Tools");
    public string IdentityPath => VaultIdentity.PathFor(Root);

    /// <summary>
    /// The app's own folders in the vault root. When a pack's media folder is the vault root itself (films loose next
    /// to the launcher), these are not scanned for media.
    /// </summary>
    public static readonly IReadOnlyList<string> AppFolderNames = ["App", "Incoming", "Packs", "Tools", "Vault"];

    /// <summary>
    /// Picks the vault root: an explicit path first, then the MOVIEVAULT_ROOT environment variable,
    /// then the folder the app runs from (the normal portable case).
    /// </summary>
    public static VaultPaths Resolve(string? explicitRoot = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitRoot))
            return new VaultPaths(explicitRoot);
        if (Environment.GetEnvironmentVariable(RootEnvironmentVariable) is { Length: > 0 } fromEnvironment)
            return new VaultPaths(fromEnvironment);
        return new VaultPaths(FindRoot(AppContext.BaseDirectory));
    }

    /// <summary>
    /// The vault folder for a program running from <paramref name="programDir"/>. In the portable layout the app
    /// lives in App\ and the tools in Tools\, one level below the vault: the first of the folder and its parent
    /// that has a Packs folder wins; else App\ and Tools\ count as one level down; else the folder itself.
    /// </summary>
    public static string FindRoot(string programDir)
    {
        string dir = Path.GetFullPath(programDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string? parent = Path.GetDirectoryName(dir);
        if (Directory.Exists(Path.Combine(dir, "Packs")))
            return dir;
        if (parent is not null && Directory.Exists(Path.Combine(parent, "Packs")))
            return parent;
        string name = Path.GetFileName(dir);
        if (parent is not null && (name.Equals("App", StringComparison.OrdinalIgnoreCase) || name.Equals("Tools", StringComparison.OrdinalIgnoreCase)))
            return parent;
        return dir;
    }

    /// <summary>Creates the standard folders if they are missing.</summary>
    public void EnsureLayout()
    {
        Directory.CreateDirectory(PacksDir);
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(IncomingDir);
    }

    /// <summary>A path relative to <paramref name="baseDir"/>, always with forward slashes, as stored in the database.</summary>
    public static string ToStored(string baseDir, string fullPath) =>
        Path.GetRelativePath(baseDir, fullPath).Replace('\\', '/');

    /// <summary>The full path for a stored relative path.</summary>
    public static string FromStored(string baseDir, string storedPath) =>
        Path.GetFullPath(Path.Combine(baseDir, storedPath.Replace('/', Path.DirectorySeparatorChar)));
}
