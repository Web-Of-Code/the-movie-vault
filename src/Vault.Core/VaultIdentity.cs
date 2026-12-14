using System.Text.Json;

namespace Vault.Core;

/// <summary>A pack installed in a vault, as recorded in <see cref="VaultIdentity"/>.</summary>
public sealed record VaultPackRef(string Id, string Name);

/// <summary>
/// The vault's identity card: vault-id.json in the vault root. The master app finds vaults by this file on any drive,
/// so it never depends on a drive letter (removable drives and SD cards change letters between PCs and plug-ins).
/// The id is made once and never changes; the name may be edited by hand and is kept.
/// </summary>
public sealed class VaultIdentity
{
    public const string FileName = "vault-id.json";
    public const int CurrentFormat = 1;

    public int Format { get; set; } = CurrentFormat;

    /// <summary>Stable id (a GUID, "N" format). Copies of a vault share it; the master treats them as one vault.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>The name the master shows for this vault.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The packs installed when the vault was last opened.</summary>
    public List<VaultPackRef> Packs { get; set; } = [];

    public static string PathFor(string vaultRoot) => System.IO.Path.Combine(vaultRoot, FileName);

    /// <summary>Reads a vault's identity, or null when there is none or it cannot be read.</summary>
    public static VaultIdentity? TryLoad(string vaultRoot)
    {
        string path = PathFor(vaultRoot);
        if (!File.Exists(path))
            return null;
        try
        {
            VaultIdentity? identity = JsonSerializer.Deserialize<VaultIdentity>(File.ReadAllText(path), VaultConfig.JsonOptions);
            return identity is { Id.Length: > 0 } ? identity : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Makes sure the vault has an identity listing <paramref name="packs"/>: creates one when missing (named after the
    /// only pack, else the vault folder), or updates the pack list. The id and the name are never changed.
    /// Writes only when something changed, so a read-only drive is not touched when the file is up to date.
    /// </summary>
    public static VaultIdentity Ensure(VaultPaths paths, IReadOnlyList<VaultPackRef> packs)
    {
        VaultIdentity? existing = TryLoad(paths.Root);
        VaultIdentity identity = existing ?? new VaultIdentity
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = packs.Count == 1 && packs[0].Name.Length > 0 ? packs[0].Name : System.IO.Path.GetFileName(paths.Root),
        };
        bool changed = existing is null || !identity.Packs.SequenceEqual(packs) || identity.Format != CurrentFormat;
        if (changed)
        {
            identity.Packs = [.. packs];
            identity.Format = CurrentFormat;
            AtomicFile.WriteAllText(PathFor(paths.Root), JsonSerializer.Serialize(identity, VaultConfig.JsonOptions));
        }
        return identity;
    }
}
