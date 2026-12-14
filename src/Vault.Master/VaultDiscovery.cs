using Vault.Core;
using Vault.Packs;

namespace Vault.Master;

/// <summary>A place to look for vaults: a drive's root folder (or any folder) and what kind of drive it is on.</summary>
public sealed record SearchRoot(string Path, string DriveLetter, string DriveKind, string? VolumeLabel)
{
    /// <summary>A folder, described by the drive it is on (used by tests and for remembered vault folders).</summary>
    public static SearchRoot ForFolder(string path)
    {
        string full = System.IO.Path.GetFullPath(path);
        string letter = System.IO.Path.GetPathRoot(full)?.TrimEnd('\\', '/') ?? string.Empty;
        try
        {
            var drive = new DriveInfo(full);
            return new SearchRoot(full, letter, KindOf(drive.DriveType), drive.IsReady ? NullIfEmpty(drive.VolumeLabel) : null);
        }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return new SearchRoot(full, letter, "unknown", null);
        }
    }

    /// <summary>
    /// Every ready drive that can hold a vault: internal and external drives, USB sticks and SD cards, network drives.
    /// Note that many external USB hard drives report themselves as fixed, so "fixed" does not mean internal.
    /// </summary>
    public static IReadOnlyList<SearchRoot> AllDrives()
    {
        var roots = new List<SearchRoot>();
        foreach (DriveInfo drive in DriveInfo.GetDrives())
        {
            try
            {
                if (!drive.IsReady || drive.DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Network))
                    continue;
                roots.Add(new SearchRoot(drive.RootDirectory.FullName, drive.Name.TrimEnd('\\'), KindOf(drive.DriveType), NullIfEmpty(drive.VolumeLabel)));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // A drive that went away while listing.
            }
        }
        return roots;
    }

    internal static string KindOf(DriveType type) => type switch
    {
        DriveType.Fixed => "fixed",
        DriveType.Removable => "removable",
        DriveType.Network => "network",
        _ => "unknown",
    };

    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;
}

/// <summary>A vault found on a drive.</summary>
public sealed record FoundVault(string Root, VaultIdentity Identity, SearchRoot Drive);

/// <summary>
/// Finds vaults by their vault-id.json, never by drive letter. A folder with Packs\ and Vault\library.db but no
/// vault-id.json (a vault published before Phase 40) gets one written, so older vaults are found too.
/// </summary>
public static class VaultDiscovery
{
    /// <summary>How many folders deep to look below each root ("D:\The Movie Vault\mcu-vault-app" is 2).</summary>
    public const int DefaultMaxDepth = 4;

    private static readonly HashSet<string> SkippedFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "$Recycle.Bin", "System Volume Information", "Windows", "Program Files", "Program Files (x86)", "ProgramData",
        "AppData", "Recovery", "PerfLogs", "node_modules", ".git", "bin", "obj",
    };

    private static readonly EnumerationOptions Folders = new()
    {
        IgnoreInaccessible = true,
        RecurseSubdirectories = false,
        AttributesToSkip = FileAttributes.System | FileAttributes.ReparsePoint,
    };

    /// <summary>
    /// Looks for vaults: first in <paramref name="knownRoots"/> (where vaults were last seen, a quick check), then
    /// under each search root. A vault found twice (the same id in two places) is reported once, the first place wins.
    /// </summary>
    public static IReadOnlyList<FoundVault> Find(
        IEnumerable<SearchRoot> roots,
        IEnumerable<string>? knownRoots = null,
        int maxDepth = DefaultMaxDepth,
        ICollection<string>? problems = null,
        CancellationToken cancellationToken = default)
    {
        var found = new List<FoundVault>();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string folder, SearchRoot drive)
        {
            if (TryRead(folder, problems) is { } identity && ids.Add(identity.Id))
                found.Add(new FoundVault(Path.GetFullPath(folder), identity, drive));
        }

        foreach (string known in knownRoots ?? [])
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Directory.Exists(known) && visited.Add(Path.GetFullPath(known)))
                Add(known, SearchRoot.ForFolder(known));
        }

        foreach (SearchRoot root in roots)
        {
            if (!Directory.Exists(root.Path))
                continue;
            var queue = new Queue<(string Folder, int Depth)>();
            queue.Enqueue((root.Path, 0));
            while (queue.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (folder, depth) = queue.Dequeue();
                if (IsVault(folder))
                {
                    if (visited.Add(Path.GetFullPath(folder)))
                        Add(folder, root);
                    continue; // A vault's own folders (App, Packs, media) are not searched.
                }
                if (depth >= maxDepth)
                    continue;
                IEnumerable<string> children;
                try
                {
                    children = Directory.EnumerateDirectories(folder, "*", Folders).ToList();
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    continue;
                }
                foreach (string child in children)
                {
                    if (!SkippedFolders.Contains(Path.GetFileName(child)))
                        queue.Enqueue((child, depth + 1));
                }
            }
        }
        return found;
    }

    /// <summary>A vault folder: it has vault-id.json, or Packs\ and Vault\library.db.</summary>
    public static bool IsVault(string folder) =>
        File.Exists(VaultIdentity.PathFor(folder))
        || (Directory.Exists(Path.Combine(folder, "Packs")) && File.Exists(Path.Combine(folder, "Vault", "library.db")));

    private static VaultIdentity? TryRead(string folder, ICollection<string>? problems)
    {
        if (VaultIdentity.TryLoad(folder) is { } identity)
            return identity;
        try
        {
            var paths = new VaultPaths(folder);
            var packs = PackLoader.LoadAll(paths).Where(p => p.IsValid)
                .Select(p => new VaultPackRef(p.Manifest!.Id, p.Manifest.Name)).ToList();
            if (packs.Count == 0)
            {
                problems?.Add($"{folder}: no valid packs, skipped.");
                return null;
            }
            return VaultIdentity.Ensure(paths, packs);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            problems?.Add($"{folder}: has no vault-id.json and it could not be written ({e.Message}). Open or republish the vault once.");
            return null;
        }
    }
}
