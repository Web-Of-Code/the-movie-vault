using Vault.Core;

namespace Vault.Packs;

public sealed record PackScanReport(
    string PackId,
    SyncResult Sync,
    IReadOnlyList<LibraryItem> Items,
    IReadOnlyList<UnmatchedFile> Unmatched,
    IReadOnlyList<PackEntry> MissingEntries);

/// <summary>Scans each pack's media folders, matches files to entries and stores the result in the vault database.</summary>
public static class PackIndexer
{
    public static IReadOnlyList<PackScanReport> ScanAll(VaultPaths paths, LibraryDb db)
    {
        IReadOnlyList<LoadedPack> packs = PackLoader.LoadAll(paths);
        var reports = packs.Where(p => p.IsValid).Select(p => Scan(p, db)).ToList();
        db.ForgetPacksExcept(reports.Select(r => r.PackId).ToHashSet(StringComparer.Ordinal));
        return reports;
    }

    public static PackScanReport Scan(LoadedPack pack, LibraryDb db)
    {
        PackManifest manifest = pack.Manifest ?? throw new ArgumentException("The pack has no usable pack.json.", nameof(pack));
        var matcher = new PackMatcher(manifest);
        var items = new List<LibraryItem>();
        var unmatched = new List<UnmatchedFile>();

        // Folders may overlap (a film folder inside a series folder); each file is indexed once.
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string dir in pack.FilmDirs)
            Collect(pack, dir, MediaKind.Film, matcher, manifest.Id, items, unmatched, seen);
        foreach (string dir in pack.SeriesDirs)
            Collect(pack, dir, MediaKind.Episode, matcher, manifest.Id, items, unmatched, seen);

        SyncResult sync = db.SyncPack(manifest.Id, items, unmatched);

        var present = items.Select(i => i.EntryId).ToHashSet(StringComparer.Ordinal);
        var missing = manifest.Entries.Where(e => !e.Optional && !present.Contains(e.Id)).ToList();
        return new PackScanReport(manifest.Id, sync, items, unmatched, missing);
    }

    private static void Collect(
        LoadedPack pack, string mediaDir, MediaKind kind, PackMatcher matcher, string packId,
        List<LibraryItem> items, List<UnmatchedFile> unmatched, HashSet<string> seen)
    {
        // A media folder that is the vault root (films loose next to the launcher, "films": "../..") holds this pack's
        // own Packs folder: the app's folders there (App, Packs, Tools, Vault, Incoming) are not media.
        bool isVaultRoot = PackLoader.IsInside(Path.Combine(mediaDir, "Packs"), pack.Directory);
        foreach (ScannedFile file in MediaScanner.Scan(mediaDir, isVaultRoot ? VaultPaths.AppFolderNames : null))
        {
            if (!seen.Add(file.FullPath))
                continue;
            // Stored relative to the pack folder ("Films/X2 (2003)/X2 (2003).mkv", or "../../Movies/Thor.2011.mkv"
            // for media outside it), so the whole vault can move.
            string relative = VaultPaths.ToStored(pack.Directory, file.FullPath);
            MatchResult match = kind == MediaKind.Film ? matcher.MatchFilm(file.Parsed) : matcher.MatchEpisode(file.Parsed);
            if (match.Entry is null)
            {
                unmatched.Add(new UnmatchedFile(packId, relative, match.Reason ?? "No match."));
                continue;
            }

            ParsedName p = file.Parsed;
            items.Add(new LibraryItem(packId, relative, match.Entry.Id, kind, p.Season, p.Episode, p.EpisodeEnd, p.Edition, file.Size, file.ModifiedUtc));
        }
    }
}
