using Vault.Core;
using Vault.Packs;

namespace Vault.Tests;

public class PackTests
{
    [Fact]
    public void XmenPackLoadsWithoutErrors()
    {
        LoadedPack pack = PackLoader.Load(Path.Combine(TempVault.RepoPacks, "xmen"));
        Assert.Empty(pack.Errors);
        Assert.True(pack.IsValid);
        PackManifest manifest = pack.Manifest!;
        Assert.Equal("xmen", manifest.Id);
        Assert.Equal(15, manifest.Entries.Count);
        Assert.Contains(manifest.Entries, e => e.Kind == PackEntryKind.Series && e.Id == "xmen-97");

        // Every entry is in release order, and positions are unique within each ordering.
        Assert.All(manifest.Entries, e => Assert.True(e.Order.ContainsKey("release"), e.Id));
        foreach (PackOrdering ordering in manifest.Orderings)
        {
            var positions = manifest.Entries.Where(e => e.Order.ContainsKey(ordering.Id)).Select(e => e.Order[ordering.Id]).ToList();
            Assert.Equal(positions.Count, positions.Distinct().Count());
        }
    }

    [Fact]
    public void ValidationCatchesBrokenManifests()
    {
        var manifest = new PackManifest
        {
            Id = "Bad Id",
            Name = "",
            Orderings = [new PackOrdering { Id = "release", Name = "Release" }],
            Entries =
            [
                new PackEntry { Id = "a", Kind = PackEntryKind.Film, Title = "Same", Year = 2000, Order = new() { ["nope"] = 1 } },
                new PackEntry { Id = "a", Kind = PackEntryKind.Film, Title = "Same", Year = 2000 },
            ],
        };
        List<string> errors = PackLoader.Validate(manifest);
        Assert.Contains(errors, e => e.Contains("Pack id"));
        Assert.Contains(errors, e => e.Contains("name is missing"));
        Assert.Contains(errors, e => e.Contains("unknown ordering"));
        Assert.Contains(errors, e => e.Contains("used twice"));
    }

    [Fact]
    public void BrokenJsonIsReportedNotThrown()
    {
        using var vault = new TempVault();
        string other = Path.Combine(vault.Paths.PacksDir, "broken");
        Directory.CreateDirectory(other);
        File.WriteAllText(Path.Combine(other, "pack.json"), "{ not json");
        IReadOnlyList<LoadedPack> packs = PackLoader.LoadAll(vault.Paths);
        Assert.Equal(2, packs.Count);
        Assert.Single(packs, p => !p.IsValid);
        Assert.Single(packs, p => p.IsValid && p.Manifest!.Id == "xmen");
    }

    [Fact]
    public void ScanMatchesFilesToEntries()
    {
        using var vault = new TempVault();
        vault.AddMedia("Films/X-Men (2000)/X-Men (2000).mkv");
        vault.AddMedia("Films/X2.2003.1080p.BluRay.x264.mkv");
        vault.AddMedia("Films/X-Men 3 The Last Stand (2006).mkv");
        vault.AddMedia("Films/X-Men Origins Wolverine (2009).mp4");
        vault.AddMedia("Films/X-Men First Class (2011).mkv");
        vault.AddMedia("Films/The Wolverine (2013).mkv");
        vault.AddMedia("Films/X-Men Days of Future Past (2014)/X-Men Days of Future Past (2014).mkv");
        vault.AddMedia("Films/X-Men Days of Future Past (2014)/X-Men Days of Future Past (2014) {edition-Rogue Cut}.mkv");
        vault.AddMedia("Films/X-Men Apocalypse (2016).mkv");
        vault.AddMedia("Films/Logan (2017).mkv");
        vault.AddMedia("Films/Dark Phoenix (2019).mkv");
        vault.AddMedia("Films/Deadpool and Wolverine (2024).mkv");
        vault.AddMedia("Films/Wolverine (2000).mkv");              // not in the pack
        vault.AddMedia("Films/Logan (1999).mkv");                  // right name, wrong year
        vault.AddMedia("Films/Logan (2017)/Logan-sample.mkv");     // sample clips are skipped
        vault.AddMedia("Films/notes.txt");                         // not a video
        vault.AddMedia(".cache/art/xmen/trailer.mp4");             // pack cache is never scanned
        for (int e = 1; e <= 10; e++)
            vault.AddMedia($"Series/X-Men '97/Season 01/X-Men '97 - S01E{e:00}.mkv");

        var db = new LibraryDb(vault.Paths.DatabasePath);
        PackScanReport report = Assert.Single(PackIndexer.ScanAll(vault.Paths, db));

        Assert.Equal(22, report.Items.Count);
        Assert.Equal(2, report.Unmatched.Count);
        Assert.Contains(report.Unmatched, u => u.RelativePath == "Films/Wolverine (2000).mkv");
        Assert.Contains(report.Unmatched, u => u.RelativePath == "Films/Logan (1999).mkv" && u.Reason.Contains("not from 1999"));

        Assert.Equal("last-stand", Entry(report, "Films/X-Men 3 The Last Stand (2006).mkv"));
        Assert.Equal("x2", Entry(report, "Films/X2.2003.1080p.BluRay.x264.mkv"));
        Assert.Equal("deadpool-wolverine", Entry(report, "Films/Deadpool and Wolverine (2024).mkv"));
        Assert.Equal(2, report.Items.Count(i => i.EntryId == "dofp"));
        Assert.Contains(report.Items, i => i.EntryId == "dofp" && i.Edition == "Rogue Cut");
        Assert.Equal(10, report.Items.Count(i => i.EntryId == "xmen-97" && i.Kind == MediaKind.Episode && i.Season == 1));

        // Only non-optional entries count as missing: the original X-Men film is here, so nothing is.
        Assert.Empty(report.MissingEntries);
        Assert.Equal(22, db.GetItems("xmen").Count);
        Assert.Equal(2, db.GetUnmatched("xmen").Count);
    }

    [Fact]
    public void RescanTracksChangesAndKeepsProgress()
    {
        using var vault = new TempVault();
        string logan = vault.AddMedia("Films/Logan (2017).mkv");
        vault.AddMedia("Films/X2 (2003).mkv");
        var db = new LibraryDb(vault.Paths.DatabasePath);

        PackScanReport first = PackIndexer.ScanAll(vault.Paths, db)[0];
        Assert.Equal(new SyncResult(2, 0, 0, 0), first.Sync);
        Assert.Contains(first.MissingEntries, e => e.Id == "xmen");
        Assert.DoesNotContain(first.MissingEntries, e => e.Id == "deadpool"); // optional

        db.SaveProgress("xmen", "Films/Logan (2017).mkv", positionMs: 60_000, durationMs: 8_220_000);

        // Unchanged rescan touches nothing.
        Assert.Equal(new SyncResult(0, 0, 0, 0), PackIndexer.ScanAll(vault.Paths, db)[0].Sync);

        // Removing the file drops it from the index but keeps its progress.
        File.Delete(logan);
        Assert.Equal(new SyncResult(0, 0, 1, 0), PackIndexer.ScanAll(vault.Paths, db)[0].Sync);
        Assert.Single(db.GetItems("xmen"));
        Assert.Equal(60_000, db.GetProgress("xmen", "Films/Logan (2017).mkv")!.PositionMs);

        // Putting it back restores it, and the progress is still there.
        vault.AddMedia("Films/Logan (2017).mkv");
        Assert.Equal(new SyncResult(1, 0, 0, 0), PackIndexer.ScanAll(vault.Paths, db)[0].Sync);
        Assert.False(db.GetProgress("xmen", "Films/Logan (2017).mkv")!.Watched);
    }

    [Fact]
    public void RemovingAPackForgetsItsIndexButNotItsProgress()
    {
        using var vault = new TempVault();
        vault.AddMedia("Films/X2 (2003).mkv");
        var db = new LibraryDb(vault.Paths.DatabasePath);
        PackIndexer.ScanAll(vault.Paths, db);
        db.SaveProgress("xmen", "Films/X2 (2003).mkv", 7_000_000, 7_200_000);

        string parked = Path.Combine(vault.Paths.Root, "parked-xmen"); // outside Packs
        Directory.Move(vault.PackDir, parked);
        Assert.Empty(PackIndexer.ScanAll(vault.Paths, db));
        Assert.Empty(db.GetItems("xmen"));

        Directory.Move(parked, vault.PackDir);
        PackIndexer.ScanAll(vault.Paths, db);
        Assert.Single(db.GetItems("xmen"));
        Assert.True(db.GetProgress("xmen", "Films/X2 (2003).mkv")!.Watched);
    }

    [Fact]
    public void VaultMovesToAnotherFolder()
    {
        using var vault = new TempVault();
        vault.AddMedia("Films/X2 (2003).mkv");
        PackIndexer.ScanAll(vault.Paths, new LibraryDb(vault.Paths.DatabasePath));
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

        // Copy the whole vault somewhere else: nothing stored points at the old location.
        string moved = vault.Paths.Root + "-moved";
        CopyDirectory(vault.Paths.Root, moved);
        try
        {
            var paths = new VaultPaths(moved);
            var db = new LibraryDb(paths.DatabasePath);
            LoadedPack pack = PackLoader.LoadAll(paths).Single();
            LibraryItem item = db.GetItems("xmen").Single();
            Assert.True(File.Exists(VaultPaths.FromStored(pack.Directory, item.RelativePath)));
            Assert.Equal(new SyncResult(0, 0, 0, 0), PackIndexer.Scan(pack, db).Sync);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(moved, recursive: true);
        }
    }

    private static string Entry(PackScanReport report, string relativePath) =>
        report.Items.Single(i => i.RelativePath == relativePath).EntryId;

    private static void CopyDirectory(string source, string target)
    {
        foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            string destination = Path.Combine(target, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination);
            File.SetLastWriteTimeUtc(destination, File.GetLastWriteTimeUtc(file));
        }
    }
}
