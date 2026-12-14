using Microsoft.Data.Sqlite;
using Vault.Core;
using Vault.Master;
using Vault.Packs;

namespace Vault.Tests;

/// <summary>Phase 42: the master engine over vaults on several "drives" (temporary folders standing in for drives).</summary>
public sealed class MasterLibraryTests : IDisposable
{
    private readonly string _base = Path.Combine(Path.GetTempPath(), "movievault-master-" + Guid.NewGuid().ToString("N")[..8]);

    private string DriveD => Path.Combine(_base, "D");
    private string DriveG => Path.Combine(_base, "G");
    private string MasterRoot => Path.Combine(_base, "MasterApp");

    public MasterLibraryTests()
    {
        Directory.CreateDirectory(DriveD);
        Directory.CreateDirectory(DriveG);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            foreach (string file in Directory.EnumerateFiles(_base, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(_base, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>A vault with the X-Men pack, a few films and poster art, scanned, with a vault-id.json.</summary>
    private static VaultPaths MakeVault(string root, string? name = null, bool identity = true, params string[] films)
    {
        var paths = new VaultPaths(root);
        paths.EnsureLayout();
        string pack = Path.Combine(paths.PacksDir, "xmen");
        Directory.CreateDirectory(pack);
        File.Copy(Path.Combine(TempVault.RepoPacks, "xmen", "pack.json"), Path.Combine(pack, "pack.json"));
        File.Copy(Path.Combine(TempVault.RepoPacks, "xmen", "themes.json"), Path.Combine(pack, "themes.json"));
        foreach (string film in films.Length > 0 ? films : ["Logan (2017).mkv", "X-Men Days of Future Past (2014).mkv"])
        {
            string file = Path.Combine(pack, "Films", film);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllBytes(file, new byte[16]);
        }
        string art = Path.Combine(pack, ".cache", "art", "logan");
        Directory.CreateDirectory(Path.Combine(art, "sized"));
        File.WriteAllBytes(Path.Combine(art, "poster.jpg"), new byte[400]);
        File.WriteAllBytes(Path.Combine(art, "sized", "poster-420.jpg"), new byte[40]);
        File.WriteAllBytes(Path.Combine(art, "backdrop.jpg"), new byte[500]);
        var db = new LibraryDb(paths.DatabasePath);
        PackIndexer.ScanAll(paths, db);
        if (identity)
        {
            VaultIdentity created = VaultIdentity.Ensure(paths, [new VaultPackRef("xmen", "X-Men")]);
            if (name is not null)
            {
                created.Name = name;
                File.WriteAllText(paths.IdentityPath, System.Text.Json.JsonSerializer.Serialize(created, VaultConfig.JsonOptions));
            }
        }
        return paths;
    }

    private MasterLibrary NewMaster(params string[] drives) =>
        new(new MasterPaths(MasterRoot), () => [.. drives.Select(SearchRoot.ForFolder)]);

    [Fact]
    public void DiscoveryFindsVaultsByIdAtAnyDepthAndOnlyOnce()
    {
        VaultPaths mcu = MakeVault(Path.Combine(DriveD, "The Movie Vault", "mcu-vault-app"), "MCU");
        MakeVault(Path.Combine(DriveG, "the-movie-vault-app", "Movies", "standalone-vault-app"), "Standalone");
        MakeVault(Path.Combine(DriveG, "a", "b", "c", "d", "too-deep"), "Too deep");
        // A copy of the MCU vault (same id) elsewhere is the same vault.
        Directory.CreateDirectory(Path.Combine(DriveG, "backup", "mcu-copy"));
        File.Copy(mcu.IdentityPath, Path.Combine(DriveG, "backup", "mcu-copy", VaultIdentity.FileName));

        var found = VaultDiscovery.Find([SearchRoot.ForFolder(DriveD), SearchRoot.ForFolder(DriveG)]);

        Assert.Equal(["MCU", "Standalone"], found.Select(f => f.Identity.Name).Order());
        Assert.Equal(Path.GetFullPath(DriveD), found.Single(f => f.Identity.Name == "MCU").Drive.Path);
    }

    [Fact]
    public void OlderVaultWithoutIdGetsOneWhenFound()
    {
        VaultPaths legacy = MakeVault(Path.Combine(DriveD, "biopics-vault-app"), identity: false);
        Assert.False(File.Exists(legacy.IdentityPath));

        FoundVault vault = Assert.Single(VaultDiscovery.Find([SearchRoot.ForFolder(DriveD)]));

        Assert.True(File.Exists(legacy.IdentityPath));
        Assert.Equal("X-Men", vault.Identity.Name);
    }

    [Fact]
    public void RefreshSavesEachVaultsCatalogAndArtForOfflineUse()
    {
        MakeVault(Path.Combine(DriveD, "The Movie Vault", "mcu-vault-app"), "MCU");
        MakeVault(Path.Combine(DriveG, "standalone-vault-app"), "Standalone");
        MasterLibrary master = NewMaster(DriveD, DriveG);

        master.Refresh();

        Assert.Equal(["MCU", "Standalone"], master.Vaults.Select(v => v.Name));
        Assert.All(master.Vaults, v => Assert.True(v.Online));
        MasterVault mcu = master.Vaults[0];
        Assert.Equal("#3D7BFF", mcu.Snapshot.Accent, ignoreCase: true);
        SnapshotTitle logan = mcu.Snapshot.Titles.Single(t => t.EntryId == "logan");
        Assert.True(logan.InVault);
        Assert.NotNull(logan.Poster);
        Assert.Equal(40, new FileInfo(master.Paths.ArtPath(logan.Poster!)).Length); // the sized copy, not the original
        Assert.NotNull(mcu.Snapshot.Backdrop);
        Assert.Equal(LibraryDb.SchemaVersion, mcu.Snapshot.DatabaseSchema);
        Assert.False(mcu.Snapshot.NeedsRepublish);

        // Next start, nothing plugged in yet: the saved catalogs show at once, offline.
        var next = new MasterLibrary(new MasterPaths(MasterRoot), () => []);
        next.LoadSaved();
        Assert.Equal(["MCU", "Standalone"], next.Vaults.Select(v => v.Name));
        Assert.All(next.Vaults, v => Assert.False(v.Online));
        Assert.Contains(next.Vaults[0].Snapshot.Titles, t => t.EntryId == "logan");
    }

    [Fact]
    public void UnpluggedVaultStaysListedOfflineAndComesBackUnderANewLetter()
    {
        string onG = Path.Combine(DriveG, "standalone-vault-app");
        MakeVault(onG, "Standalone");
        MakeVault(Path.Combine(DriveD, "mcu-vault-app"), "MCU");
        string driveH = Path.Combine(_base, "H");
        Directory.CreateDirectory(driveH);
        MasterLibrary master = NewMaster(DriveD, DriveG, driveH);
        master.Refresh();
        string id = master.Vaults.Single(v => v.Name == "Standalone").Id;

        // Unplug the card: the folder is gone.
        string unplugged = Path.Combine(_base, "unplugged");
        Directory.Move(onG, unplugged);
        master.Refresh();
        MasterVault offline = master.Vaults.Single(v => v.Id == id);
        Assert.False(offline.Online);
        Assert.Contains(offline.Snapshot.Titles, t => t.EntryId == "logan");
        Assert.True(master.Vaults.Single(v => v.Name == "MCU").Online);

        // Plug it back in on another PC, where it gets another letter.
        string onH = Path.Combine(driveH, "standalone-vault-app");
        Directory.Move(unplugged, onH);
        master.Refresh();
        MasterVault back = master.Vaults.Single(v => v.Id == id);
        Assert.True(back.Online);
        Assert.Equal(Path.GetFullPath(onH), back.Snapshot.LastRoot);
        Assert.Contains(Path.GetFullPath(onH), master.Settings.KnownRoots);
    }

    [Fact]
    public void ProgressIsWrittenBackToEachVaultAndContinueWatchingMergesThem()
    {
        VaultPaths mcuPaths = MakeVault(Path.Combine(DriveD, "mcu-vault-app"), "MCU");
        MakeVault(Path.Combine(DriveG, "standalone-vault-app"), "Standalone");
        MasterLibrary master = NewMaster(DriveD, DriveG);
        master.Refresh();
        MasterVault mcu = master.Vaults.Single(v => v.Name == "MCU");
        MasterVault standalone = master.Vaults.Single(v => v.Name == "Standalone");
        string logan = mcu.Db!.GetItems("xmen").Single(i => i.EntryId == "logan").RelativePath;
        string dofp = standalone.Db!.GetItems("xmen").Single(i => i.EntryId == "dofp").RelativePath;

        Assert.True(master.SaveProgress(mcu, "xmen", logan, 600_000, 8_000_000));
        Thread.Sleep(20);
        Assert.True(master.SaveProgress(standalone, "xmen", dofp, 900_000, 7_000_000));

        // The vault's own database has it, so the vault's own app resumes there too.
        Assert.Equal(600_000, new LibraryDb(mcuPaths.DatabasePath).GetProgress("xmen", logan)!.PositionMs);
        var tiles = master.ContinueWatching();
        Assert.Equal(["Standalone", "MCU"], tiles.Select(t => t.Vault.Name));
        Assert.Equal(logan, tiles[1].Item.RelativePath);
        Assert.NotNull(tiles[1].Item.Poster);

        // Saved catalogs keep Continue Watching for the next start, before any drive is found.
        var next = new MasterLibrary(new MasterPaths(MasterRoot), () => []);
        next.LoadSaved();
        Assert.Equal(["Standalone", "MCU"], next.ContinueWatching().Select(t => t.Vault.Name));
        Assert.False(next.SaveProgress(next.Vaults[0], "xmen", logan, 1, 2)); // offline: nothing to write to
    }

    [Fact]
    public void WriteProtectedVaultOpensReadOnlyAndRefusesProgress()
    {
        VaultPaths paths = MakeVault(Path.Combine(DriveG, "standalone-vault-app"), "Standalone");
        SqliteConnection.ClearAllPools();
        File.SetAttributes(paths.DatabasePath, FileAttributes.ReadOnly);
        MasterLibrary master = NewMaster(DriveG);

        master.Refresh();

        MasterVault vault = Assert.Single(master.Vaults);
        Assert.True(vault.Online);
        Assert.True(vault.ReadOnly);
        Assert.Contains(vault.Snapshot.Titles, t => t.EntryId == "logan" && t.InVault);
        string logan = vault.Db!.GetItems("xmen").Single(i => i.EntryId == "logan").RelativePath;
        Assert.False(master.SaveProgress(vault, "xmen", logan, 1_000, 2_000));
    }

    [Fact]
    public void SearchFindsTitlesAcrossVaultsIgnoringPunctuation()
    {
        MakeVault(Path.Combine(DriveD, "mcu-vault-app"), "MCU");
        MakeVault(Path.Combine(DriveG, "standalone-vault-app"), "Standalone");
        MasterLibrary master = NewMaster(DriveD, DriveG);
        master.Refresh();

        var hits = master.Search("days future");
        Assert.Equal(["MCU", "Standalone"], hits.Select(h => h.Vault.Name));
        Assert.All(hits, h => Assert.Equal("dofp", h.Title.EntryId));

        Assert.Contains(master.Search("xmen"), h => h.Title.EntryId == "xmen");
        Assert.All(master.Search("x-men", master.Vaults[1].Id), h => Assert.Equal("Standalone", h.Vault.Name));
        Assert.Empty(master.Search("  -- "));
        Assert.Equal("spider man no way home", MasterLibrary.Normalize("Spider-Man: No Way Home"));
        Assert.Equal("amelie", MasterLibrary.Normalize("Amélie"));
    }

    [Fact]
    public void DriveWatcherRefreshesWhenADriveComesOrGoes()
    {
        string onG = Path.Combine(DriveG, "standalone-vault-app");
        MakeVault(onG, "Standalone");
        MakeVault(Path.Combine(DriveD, "mcu-vault-app"), "MCU");
        var drives = new List<string> { DriveD, DriveG };
        var master = new MasterLibrary(new MasterPaths(MasterRoot), () => [.. drives.Select(SearchRoot.ForFolder)]);
        master.Refresh();
        using var watcher = new DriveWatcher(master, TimeSpan.FromHours(1));
        watcher.Start();
        var reported = new List<DriveChange>();
        watcher.Refreshed += reported.Add;

        Assert.Null(watcher.Check()); // nothing changed: no refresh

        // The card is pulled out.
        string unplugged = Path.Combine(_base, "unplugged");
        Directory.Move(onG, unplugged);
        DriveChange gone = Assert.IsType<DriveChange>(watcher.Check());
        Assert.Equal(["Standalone"], gone.WentOffline.Select(v => v.Name));
        Assert.Empty(gone.CameOnline);
        Assert.False(master.Vaults.Single(v => v.Name == "Standalone").Online);
        Assert.Null(watcher.Check());

        // It comes back as a new drive (another letter).
        string driveH = Path.Combine(_base, "H");
        Directory.CreateDirectory(driveH);
        Directory.Move(unplugged, Path.Combine(driveH, "standalone-vault-app"));
        drives.Add(driveH);
        DriveChange back = Assert.IsType<DriveChange>(watcher.Check());
        Assert.Equal(["Standalone"], back.CameOnline.Select(v => v.Name));
        Assert.True(master.Vaults.Single(v => v.Name == "Standalone").Online);
        Assert.Equal(2, reported.Count);
    }

    [Fact]
    public void DriveWatcherFindsAVaultOnANewlyPluggedDrive()
    {
        MakeVault(Path.Combine(DriveD, "mcu-vault-app"), "MCU");
        var drives = new List<string> { DriveD };
        var master = new MasterLibrary(new MasterPaths(MasterRoot), () => [.. drives.Select(SearchRoot.ForFolder)]);
        master.Refresh();
        using var watcher = new DriveWatcher(master, TimeSpan.FromHours(1));
        watcher.Start();

        MakeVault(Path.Combine(DriveG, "kitchen-vault-app"), "Kitchen Nightmares");
        drives.Add(DriveG);
        DriveChange change = Assert.IsType<DriveChange>(watcher.Check());

        Assert.Equal(["Kitchen Nightmares"], change.CameOnline.Select(v => v.Name));
        Assert.Equal(["Kitchen Nightmares", "MCU"], master.Vaults.Select(v => v.Name));
    }
}
