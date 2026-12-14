using System.Text.Json;
using Vault.Core;
using Vault.Library;
using Vault.Packs;

namespace Vault.Master;

/// <summary>A pack of a vault, with the colours of its first palette (the vault's colours in the master).</summary>
public sealed record SnapshotPack(string Id, string Name, string? Accent, string? Accent2, string? Tint);

/// <summary>A title as the master remembers it, so it shows and can be searched while its drive is unplugged.</summary>
public sealed record SnapshotTitle(
    string PackId,
    string EntryId,
    string Title,
    int? Year,
    PackEntryKind Kind,
    string? Era,
    string? Overview,
    IReadOnlyList<string> Genres,
    string? Poster,
    bool InVault);

/// <summary>
/// A Continue Watching tile. <see cref="RelativePath"/> (relative to the pack folder) is the file to play, so the master
/// can resume it and write progress back to the vault.
/// </summary>
public sealed record SnapshotContinue(
    string PackId,
    string EntryId,
    string Title,
    string? Subtitle,
    double? Progress,
    string? RelativePath,
    DateTime UpdatedUtc,
    string? Poster);

/// <summary>
/// What the master keeps of one vault: Master\vaults\&lt;id&gt;.json. Image paths are relative to the master's art folder,
/// where small copies are kept, so they work when the vault's drive is gone.
/// </summary>
public sealed class VaultSnapshot
{
    public const int CurrentFormat = 1;

    public int Format { get; set; } = CurrentFormat;
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;

    /// <summary>Where the vault was last found ("G:\the-movie-vault-app\Movies\standalone-vault-app").</summary>
    public string LastRoot { get; set; } = string.Empty;
    public string DriveLetter { get; set; } = string.Empty;
    public string DriveKind { get; set; } = string.Empty;
    public string? VolumeLabel { get; set; }
    public DateTime LastSeenUtc { get; set; }
    public int? DatabaseSchema { get; set; }

    /// <summary>The vault's hero backdrop (art-relative), for its card and the hub's full-bleed hero.</summary>
    public string? Backdrop { get; set; }

    public List<SnapshotPack> Packs { get; set; } = [];
    public List<SnapshotTitle> Titles { get; set; } = [];
    public List<SnapshotContinue> Continue { get; set; } = [];

    /// <summary>The vault's colour: its first pack's first palette.</summary>
    public string? Accent => Packs.Select(p => p.Accent).FirstOrDefault(a => a is not null);

    /// <summary>True when the database is older than this build reads best: the vault should be republished.</summary>
    public bool NeedsRepublish => DatabaseSchema is { } schema && schema < LibraryDb.SchemaVersion;
}

/// <summary>Builds a <see cref="VaultSnapshot"/> from an open vault and copies its art into the master.</summary>
public static class SnapshotBuilder
{
    /// <summary>Poster copies are the 420-pixel ones the vault app makes ("sized"), else the original.</summary>
    private const string SizedPoster = "poster-420.jpg";
    private const string SizedBackdrop = "backdrop-1920.jpg";

    public static VaultSnapshot Build(FoundVault vault, Catalog catalog, int? schema, MasterPaths master)
    {
        string id = vault.Identity.Id;
        var snapshot = new VaultSnapshot
        {
            Id = id,
            Name = vault.Identity.Name,
            LastRoot = vault.Root,
            DriveLetter = vault.Drive.DriveLetter,
            DriveKind = vault.Drive.DriveKind,
            VolumeLabel = vault.Drive.VolumeLabel,
            LastSeenUtc = DateTime.UtcNow,
            DatabaseSchema = schema,
        };

        var eras = new Dictionary<string, PackThemes>();
        foreach (LoadedPack pack in catalog.Packs)
        {
            PackThemes? themes = PackExtras.LoadThemes(pack).Value;
            if (themes is not null)
                eras[pack.Manifest!.Id] = themes;
            EraTheme? first = themes?.Eras.Values.FirstOrDefault();
            snapshot.Packs.Add(new SnapshotPack(pack.Manifest!.Id, pack.Manifest.Name, first?.Accent, first?.Accent2, first?.Tint));
        }

        foreach (TitleCard card in catalog.Titles)
        {
            string? poster = CopyArt(master, id, card, card.PosterPath, "poster", SizedPoster);
            snapshot.Titles.Add(new SnapshotTitle(card.PackId, card.EntryId, card.Title, card.Year, card.Kind, card.Entry.Era,
                card.Overview, card.Genres, poster, card.InVault));
        }

        TitleCard? hero = catalog.Titles.FirstOrDefault(t => t.InVault && t.BackdropPath is not null);
        if (hero is not null)
            snapshot.Backdrop = CopyArt(master, id, hero, hero.BackdropPath, "backdrop", SizedBackdrop);

        if (catalog.Shelves.FirstOrDefault(s => s.Id == "continue") is { } shelf)
        {
            foreach (ShelfItem item in shelf.Items)
            {
                WatchProgress? progress = item.Version?.Progress ?? item.Episode?.Progress ?? Latest(item.Card);
                string? file = item.Version?.RelativePath ?? item.Episode?.RelativePath;
                string? poster = snapshot.Titles.FirstOrDefault(t => t.PackId == item.Card.PackId && t.EntryId == item.Card.EntryId)?.Poster;
                snapshot.Continue.Add(new SnapshotContinue(item.Card.PackId, item.Card.EntryId, item.Card.Title, item.Subtitle,
                    item.Progress, file, progress?.UpdatedUtc ?? DateTime.MinValue, poster));
            }
        }
        return snapshot;
    }

    public static VaultSnapshot? Load(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<VaultSnapshot>(File.ReadAllText(path), VaultConfig.JsonOptions) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public static void Save(VaultSnapshot snapshot, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        AtomicFile.WriteAllText(path, JsonSerializer.Serialize(snapshot, VaultConfig.JsonOptions));
    }

    private static WatchProgress? Latest(TitleCard card) =>
        card.Seasons.SelectMany(s => s.Episodes).Select(e => e.Progress)
            .Concat(card.Versions.Select(v => v.Progress))
            .Where(p => p is not null).MaxBy(p => p!.UpdatedUtc);

    /// <summary>
    /// Copies one image into Master\art\&lt;vault&gt;\&lt;pack&gt;\&lt;entry&gt;-&lt;kind&gt;.jpg, preferring the vault app's sized copy.
    /// Skipped when the copy is already there and up to date. Returns the art-relative path, or null without art.
    /// </summary>
    private static string? CopyArt(MasterPaths master, string vaultId, TitleCard card, string? source, string kind, string sizedName)
    {
        if (source is null)
            return null;
        string sized = Path.Combine(Path.GetDirectoryName(source)!, "sized", sizedName);
        string from = File.Exists(sized) ? sized : source;
        string relative = $"{vaultId}/{card.PackId}/{card.EntryId}-{kind}{Path.GetExtension(from)}";
        string target = master.ArtPath(relative);
        try
        {
            if (!File.Exists(target) || File.GetLastWriteTimeUtc(target) < File.GetLastWriteTimeUtc(from)
                || new FileInfo(target).Length != new FileInfo(from).Length)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(from, target, overwrite: true);
            }
            return relative;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return File.Exists(target) ? relative : null;
        }
    }
}
