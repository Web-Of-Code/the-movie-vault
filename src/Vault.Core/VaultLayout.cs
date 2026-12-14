using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Vault.Core;

/// <summary>
/// The owner's layout of a vault, set in the app with "Customize this vault" and saved under "layout" in the vault's
/// own Vault\config.json, so it travels with the drive and the master and the vault's own app read the same thing.
/// Pack files are never written: a pack update does not undo it. Shelf ids are the pack's own ("series",
/// "collection:annabelle"); ids the pack no longer has are ignored, and shelves the layout does not list keep the
/// pack's order after the ones it does.
/// </summary>
public sealed class VaultLayout
{
    public const string Grid = "grid";
    public const string Shelves = "shelves";

    /// <summary>How the vault opens: "grid" or "shelves". Null: the pack's homeView, else the grid.</summary>
    public string? OpensIn { get; set; }

    /// <summary>The shelf layout of each pack, by pack id.</summary>
    public Dictionary<string, PackLayout> Packs { get; set; } = [];

    /// <summary>True when nothing is set, so "Reset to default" leaves no layout in config.json.</summary>
    [JsonIgnore]
    public bool IsEmpty => OpensIn is null && Packs.Values.All(p => p.IsEmpty);

    /// <summary>The layout of one pack, or an empty one (not stored) when the owner has not changed it.</summary>
    public PackLayout For(string packId) => Packs.TryGetValue(packId, out PackLayout? layout) ? layout : new PackLayout();

    /// <summary>The layout of one pack, added when it has none yet, for changing it.</summary>
    public PackLayout Edit(string packId)
    {
        if (!Packs.TryGetValue(packId, out PackLayout? layout))
            Packs[packId] = layout = new PackLayout();
        return layout;
    }

    /// <summary>
    /// The shelves in the owner's order: the listed ids the pack still has, then the rest in the pack's order.
    /// </summary>
    public static IReadOnlyList<string> Arrange(PackLayout layout, IReadOnlyList<string> packShelves)
    {
        var known = new HashSet<string>(packShelves, StringComparer.Ordinal);
        var ordered = layout.Order.Where(known.Contains).Distinct(StringComparer.Ordinal).ToList();
        ordered.AddRange(packShelves.Where(id => !ordered.Contains(id, StringComparer.Ordinal)));
        return ordered;
    }

    /// <summary>
    /// Forgets shelves the pack no longer has and adds new ones at the end of the owner's order, so the saved layout
    /// matches the pack. Returns true when anything changed.
    /// </summary>
    public static bool Tidy(PackLayout layout, IReadOnlyList<string> packShelves)
    {
        var known = new HashSet<string>(packShelves, StringComparer.Ordinal);
        bool changed = false;
        if (layout.Order.Count > 0)
        {
            var arranged = Arrange(layout, packShelves).ToList();
            changed |= !arranged.SequenceEqual(layout.Order, StringComparer.Ordinal);
            layout.Order = arranged;
        }
        changed |= layout.Hidden.RemoveAll(id => !known.Contains(id)) > 0;
        foreach (string gone in layout.Names.Keys.Where(id => !known.Contains(id)).ToList())
            changed |= layout.Names.Remove(gone);
        return changed;
    }

    /// <summary>
    /// Reads the layout from a vault's config.json. A missing file, a missing or unreadable "layout": an empty layout.
    /// </summary>
    public static VaultLayout Load(string configPath)
    {
        try
        {
            if (File.Exists(configPath) && JsonNode.Parse(File.ReadAllText(configPath), documentOptions: Document)?["layout"] is JsonObject node)
                return node.Deserialize<VaultLayout>(VaultConfig.JsonOptions) ?? new VaultLayout();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
        }
        return new VaultLayout();
    }

    /// <summary>
    /// Writes the layout into a vault's config.json in one step (temporary file, then rename), keeping every other
    /// setting in it; an empty layout removes "layout". Returns null when saved, else why not (a write-protected card
    /// or a read-only file), so the caller can show it.
    /// </summary>
    public static string? TrySave(string configPath, VaultLayout layout)
    {
        try
        {
            JsonObject root = File.Exists(configPath)
                ? JsonNode.Parse(File.ReadAllText(configPath), documentOptions: Document) as JsonObject ?? []
                : [];
            if (layout.IsEmpty)
                root.Remove("layout");
            else
                root["layout"] = JsonSerializer.SerializeToNode(layout, VaultConfig.JsonOptions);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(configPath))!);
            if (File.Exists(configPath) && File.GetAttributes(configPath).HasFlag(FileAttributes.ReadOnly))
                return "This vault's settings file is read-only.";
            AtomicFile.WriteAllText(configPath, root.ToJsonString(VaultConfig.JsonOptions));
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            TryDelete(configPath + ".tmp");
            return "This vault can't be changed: its drive or card is write-protected.";
        }
        catch (JsonException)
        {
            return "This vault's settings file could not be read.";
        }
    }

    /// <summary>
    /// Null when the layout can be saved in <paramref name="configPath"/>, else why not (shown greyed beside
    /// "Customize this vault"): a read-only settings file, or a folder that can't be written (a write-protected card).
    /// Checked by writing and deleting a small file next to it.
    /// </summary>
    public static string? CanSave(string configPath)
    {
        string folder = Path.GetDirectoryName(Path.GetFullPath(configPath))!;
        if (File.Exists(configPath) && File.GetAttributes(configPath).HasFlag(FileAttributes.ReadOnly))
            return "its settings file is read-only";
        string probe = Path.Combine(folder, ".write-check.tmp");
        try
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            TryDelete(probe);
            return "its drive or card is write-protected";
        }
    }

    private static readonly JsonDocumentOptions Document = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>One pack's shelves as the owner set them.</summary>
public sealed class PackLayout
{
    /// <summary>Shelf ids in the owner's order. Empty: the pack's order.</summary>
    public List<string> Order { get; set; } = [];

    /// <summary>Shelves the owner hid. They stay listed in Customize, dimmed.</summary>
    public List<string> Hidden { get; set; } = [];

    /// <summary>The owner's names for shelves, by shelf id. A shelf not listed keeps the pack's name.</summary>
    public Dictionary<string, string> Names { get; set; } = [];

    [JsonIgnore]
    public bool IsEmpty => Order.Count == 0 && Hidden.Count == 0 && Names.Count == 0;

    public bool IsHidden(string shelfId) => Hidden.Contains(shelfId, StringComparer.Ordinal);

    /// <summary>The owner's name for a shelf, else <paramref name="packName"/>.</summary>
    public string NameOf(string shelfId, string packName) =>
        Names.TryGetValue(shelfId, out string? name) && !string.IsNullOrWhiteSpace(name) ? name.Trim() : packName;

    /// <summary>Hides or shows a shelf.</summary>
    public void SetHidden(string shelfId, bool hidden)
    {
        Hidden.RemoveAll(id => id == shelfId);
        if (hidden)
            Hidden.Add(shelfId);
    }

    /// <summary>Renames a shelf; a blank name gives back the pack's name.</summary>
    public void Rename(string shelfId, string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            Names.Remove(shelfId);
        else
            Names[shelfId] = name.Trim();
    }

    /// <summary>Moves a shelf up (negative) or down (positive) by <paramref name="by"/> places among <paramref name="packShelves"/>.</summary>
    public void Move(string shelfId, int by, IReadOnlyList<string> packShelves)
    {
        var order = VaultLayout.Arrange(this, packShelves).ToList();
        int from = order.IndexOf(shelfId);
        if (from < 0)
            return;
        int to = Math.Clamp(from + by, 0, order.Count - 1);
        order.RemoveAt(from);
        order.Insert(to, shelfId);
        Order = order;
    }
}
