using System.Text.Json;
using Microsoft.Data.Sqlite;
using Vault.Core;
using Vault.Packs;

namespace Vault.Tests;

/// <summary>Phase 40: how the master app will find vaults on any drive and read their databases.</summary>
public class VaultIdentityTests
{
    private static readonly VaultPackRef XMen = new("xmen", "X-Men");

    [Fact]
    public void FirstEnsureCreatesIdentityNamedAfterTheOnlyPack()
    {
        using var vault = new TempVault();

        VaultIdentity identity = VaultIdentity.Ensure(vault.Paths, [XMen]);

        Assert.True(File.Exists(vault.Paths.IdentityPath));
        Assert.Equal(32, identity.Id.Length);
        Assert.Equal("X-Men", identity.Name);
        Assert.Equal([XMen], identity.Packs);
        Assert.Equal(identity.Id, VaultIdentity.TryLoad(vault.Paths.Root)!.Id);
    }

    [Fact]
    public void IdAndEditedNameAreKeptWhenPacksChange()
    {
        using var vault = new TempVault();
        string id = VaultIdentity.Ensure(vault.Paths, [XMen]).Id;
        VaultIdentity edited = VaultIdentity.TryLoad(vault.Paths.Root)!;
        edited.Name = "Marvel Shelf";
        File.WriteAllText(vault.Paths.IdentityPath, JsonSerializer.Serialize(edited, VaultConfig.JsonOptions));

        VaultIdentity updated = VaultIdentity.Ensure(vault.Paths, [XMen, new VaultPackRef("mcu", "MCU")]);

        Assert.Equal(id, updated.Id);
        Assert.Equal("Marvel Shelf", updated.Name);
        Assert.Equal(["xmen", "mcu"], updated.Packs.Select(p => p.Id));
    }

    [Fact]
    public void UpToDateIdentityIsNotRewritten()
    {
        using var vault = new TempVault();
        VaultIdentity.Ensure(vault.Paths, [XMen]);
        File.SetAttributes(vault.Paths.IdentityPath, FileAttributes.ReadOnly);
        try
        {
            VaultIdentity again = VaultIdentity.Ensure(vault.Paths, [XMen]); // would throw if it tried to write
            Assert.Equal("X-Men", again.Name);
        }
        finally
        {
            File.SetAttributes(vault.Paths.IdentityPath, FileAttributes.Normal);
        }
    }

    [Fact]
    public void MultiPackVaultIsNamedAfterItsFolderAndBrokenFilesReadAsNone()
    {
        using var vault = new TempVault();
        File.WriteAllText(vault.Paths.IdentityPath, "{ not json");
        Assert.Null(VaultIdentity.TryLoad(vault.Paths.Root));

        VaultIdentity identity = VaultIdentity.Ensure(vault.Paths, [XMen, new VaultPackRef("mcu", "MCU")]);

        Assert.Equal(Path.GetFileName(vault.Paths.Root), identity.Name);
    }

    [Fact]
    public void SchemaVersionIsReadWithoutChangingTheDatabase()
    {
        using var vault = new TempVault();
        Assert.Null(LibraryDb.ReadSchemaVersion(vault.Paths.DatabasePath));
        Assert.False(File.Exists(vault.Paths.DatabasePath)); // reading never creates one

        _ = new LibraryDb(vault.Paths.DatabasePath);

        Assert.Equal(LibraryDb.SchemaVersion, LibraryDb.ReadSchemaVersion(vault.Paths.DatabasePath));
    }

    [Fact]
    public void AnotherVaultsDatabaseOpensReadOnlyFromAnotherFolder()
    {
        using var vault = new TempVault();
        vault.AddMedia("Films/Logan (2017).mkv");
        var db = new LibraryDb(vault.Paths.DatabasePath);
        PackIndexer.ScanAll(vault.Paths, db);
        string logan = db.GetItems("xmen").Single().RelativePath;
        db.SaveProgress("xmen", logan, 60_000, 8_000_000);
        string id = VaultIdentity.Ensure(vault.Paths, [XMen]).Id;
        SqliteConnection.ClearAllPools();

        // The vault moves (another drive letter, another PC): copy the whole folder somewhere else.
        using var moved = new TempFolder();
        CopyTree(vault.Paths.Root, moved.Path);
        var movedPaths = new VaultPaths(moved.Path);
        File.SetAttributes(movedPaths.DatabasePath, FileAttributes.ReadOnly); // a write-protected card

        try
        {
            Assert.Equal(id, VaultIdentity.TryLoad(movedPaths.Root)!.Id);
            var readOnly = new LibraryDb(movedPaths.DatabasePath, readOnly: true);
            Assert.Equal(logan, Assert.Single(readOnly.GetItems("xmen")).RelativePath);
            Assert.Equal(60_000, readOnly.GetProgress("xmen", logan)!.PositionMs);
            Assert.Throws<SqliteException>(() => readOnly.SaveProgress("xmen", logan, 1, 2));
            Assert.Throws<FileNotFoundException>(() => new LibraryDb(Path.Combine(moved.Path, "missing.db"), readOnly: true));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.SetAttributes(movedPaths.DatabasePath, FileAttributes.Normal);
        }
    }

    private static void CopyTree(string source, string target)
    {
        foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            string destination = Path.Combine(target, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination);
        }
    }

    private sealed class TempFolder : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "movievault-moved-" + Guid.NewGuid().ToString("N")[..8]);

        public TempFolder() => Directory.CreateDirectory(Path);

        public void Dispose()
        {
            try
            {
                foreach (string file in Directory.EnumerateFiles(Path, "*", SearchOption.AllDirectories))
                    File.SetAttributes(file, FileAttributes.Normal);
                Directory.Delete(Path, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}
