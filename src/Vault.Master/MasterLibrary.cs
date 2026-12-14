using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Vault.Core;
using Vault.Library;
using Vault.Packs;

namespace Vault.Master;

/// <summary>One vault in the master: its saved catalog always, and the open vault while its drive is plugged in.</summary>
public sealed class MasterVault
{
    public required VaultSnapshot Snapshot { get; init; }
    public string Id => Snapshot.Id;
    public string Name => Snapshot.Name;

    /// <summary>
    /// The drive is plugged in and the vault was opened by the last refresh; for a client's vault, the server answered
    /// and says the vault is online there.
    /// </summary>
    public bool Online => Paths is not null || RemoteOnline;

    /// <summary>The vault lives on the server this computer is a client of (no Paths, Db or Catalog here).</summary>
    public bool IsRemote { get; init; }

    /// <summary>A client's vault: the server answered the last refresh and has the vault's drive plugged in.</summary>
    public bool RemoteOnline { get; init; }

    /// <summary>The vault's database could only be opened read-only (a write-protected card): progress is not saved.</summary>
    public bool ReadOnly { get; init; }

    public VaultPaths? Paths { get; init; }
    public LibraryDb? Db { get; init; }
    public Catalog? Catalog { get; init; }
}

public sealed record ContinueItem(MasterVault Vault, SnapshotContinue Item);

public sealed record SearchHit(MasterVault Vault, SnapshotTitle Title);

/// <summary>Master\master.json.</summary>
public sealed class MasterSettings
{
    /// <summary>
    /// This computer's name in the master ("Vault PC", "Laptop"): what Vault TV, clients and the server's list
    /// of paired devices show. Empty means the Windows computer name.
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The name to show: <see cref="Name"/>, else the Windows computer name.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string DisplayName => Name.Trim() is { Length: > 0 } name ? name : Environment.MachineName;

    /// <summary>
    /// This master's permanent id as a server (phase 121), made on the TV server's first start. Clients keep it, so
    /// they can find the same server again when its address changes.
    /// </summary>
    public string ServerId { get; set; } = string.Empty;

    /// <summary>Folders where vaults were last found, checked first on the next start (a quick look before the drive scan).</summary>
    public List<string> KnownRoots { get; set; } = [];

    /// <summary>A TMDB key for the master; vaults keep their own.</summary>
    public string TmdbApiKey { get; set; } = string.Empty;

    /// <summary>The phone remote starts with the master once it has been switched on (from the hub's Menu button).</summary>
    public bool PhoneRemote { get; set; }

    public int PhoneRemotePort { get; set; } = 8765;

    /// <summary>The server for the Vault TV app (streams the vaults to a TV on the home network). On by default.</summary>
    public bool TvServer { get; set; } = true;

    public int TvServerPort { get; set; } = 8766;

    /// <summary>Devices paired with the master: TVs, computers and browsers (only a hash of each token is kept).</summary>
    public List<TvDevice> TvDevices { get; set; } = [];

    /// <summary>
    /// The tallest video sent to any device (TV, computer, phone): a taller file is converted to this height as it
    /// plays. 1080 by default (owner, 2026-12-07: never 4K).
    /// </summary>
    public int MaxHeight { get; set; } = TvPlayback.DefaultMaxHeight;

    /// <summary>
    /// Away access (phase 106, default off): the TV server accepts requests that <c>tailscale serve</c> forwards from
    /// the owner's phone and tablet (they arrive from loopback with Tailscale's "Tailscale-User-Login" header). Off,
    /// those get 403. Tokens are still needed.
    /// </summary>
    public bool AwayAccess { get; set; }

    /// <summary>
    /// Client mode (phase 103): the master whose vaults this computer shows. Null (the default) means this computer
    /// holds vaults itself. The token is the one pairing gave, kept as it is in this computer's own Master folder.
    /// </summary>
    public RemoteServerSettings? Server { get; set; }

    /// <summary>
    /// Fewer animations for a slower PC: no slow push-in on the hub's backdrop, and a shorter curtain with no zoom
    /// when a wing opens. Off by default; set it in Master\master.json.
    /// </summary>
    public bool ReduceMotion { get; set; }

    public static MasterSettings Load(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<MasterSettings>(File.ReadAllText(path), VaultConfig.JsonOptions) ?? new() : new();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return new();
        }
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        AtomicFile.WriteAllText(path, JsonSerializer.Serialize(this, VaultConfig.JsonOptions));
    }
}

/// <summary>
/// The master's view of every vault. <see cref="LoadSaved"/> shows the saved catalogs at once (every vault offline);
/// <see cref="Refresh"/> then looks for the drives, opens each vault found and updates its saved catalog. Vaults whose
/// drive is gone stay listed from their saved catalog. Watch progress is written back to each vault's own database.
/// </summary>
public sealed class MasterLibrary(MasterPaths paths, Func<IReadOnlyList<SearchRoot>>? searchRoots = null)
{
    private readonly object _gate = new();
    private readonly SemaphoreSlim _refreshing = new(1, 1);
    private readonly Func<IReadOnlyList<SearchRoot>> _searchRoots = searchRoots ?? SearchRoot.AllDrives;
    private IReadOnlyList<MasterVault> _vaults = [];
    private IReadOnlyList<string> _problems = [];

    public MasterPaths Paths { get; } = paths;
    public MasterSettings Settings { get; private set; } = MasterSettings.Load(paths.SettingsPath);
    public IReadOnlyList<MasterVault> Vaults => _vaults;

    private RemoteMaster? _remote;

    /// <summary>Client mode: the server this computer shows the vaults of (from master.json "server"), else null.</summary>
    public RemoteMaster? Remote => _remote ??= Settings.Server is { Address.Length: > 0, Token.Length: > 0 } server ? new RemoteMaster(Paths, server) : null;

    /// <summary>This computer is a client: it holds no vaults, scans no drives and only shows the server's.</summary>
    public bool IsClient => Remote is not null;

    /// <summary>Makes this computer a client of <paramref name="server"/> (after pairing) and saves master.json.</summary>
    public void Connect(RemoteServerSettings server)
    {
        lock (_gate)
        {
            _remote?.Dispose();
            _remote = null;
            Settings.Server = server;
        }
        SaveSettings();
    }

    /// <summary>Stops being a client (back to holding vaults itself) and saves master.json.</summary>
    public void Disconnect()
    {
        lock (_gate)
        {
            _remote?.Dispose();
            _remote = null;
            Settings.Server = null;
        }
        SaveSettings();
    }

    /// <summary>What the last refresh could not do (an unreadable vault, a vault-id.json that could not be written).</summary>
    public IReadOnlyList<string> Problems => _problems;

    /// <summary>Raised (on the refreshing thread) after the vault list changed.</summary>
    public event Action? Changed;

    /// <summary>Lists every vault from its saved catalog, all offline. Fast: no drive is touched.</summary>
    public void LoadSaved()
    {
        var vaults = new List<MasterVault>();
        if (Directory.Exists(Paths.SnapshotsDir))
        {
            foreach (string file in Directory.EnumerateFiles(Paths.SnapshotsDir, "*.json"))
            {
                if (file.EndsWith(".catalog.json", StringComparison.OrdinalIgnoreCase))
                    continue; // a client's kept catalog, not a snapshot
                if (SnapshotBuilder.Load(file) is { Id.Length: > 0 } snapshot)
                    vaults.Add(new MasterVault { Snapshot = snapshot, IsRemote = IsClient });
            }
        }
        lock (_gate)
            _vaults = Ordered(vaults);
        Changed?.Invoke();
    }

    public Task RefreshAsync(CancellationToken cancellationToken = default) => Task.Run(() => Refresh(cancellationToken), cancellationToken);

    /// <summary>Finds the vaults on every drive, opens them and saves their catalogs. Slow on big drives: run it off the UI thread.</summary>
    public void Refresh(CancellationToken cancellationToken = default)
    {
        _refreshing.Wait(cancellationToken); // one refresh at a time (the first start and the drive watcher)
        try
        {
            RefreshLocked(cancellationToken);
        }
        finally
        {
            _refreshing.Release();
        }
    }

    /// <summary>
    /// What the drive watcher compares to notice a drive coming or going: every search root (with its volume label)
    /// and whether each vault's last folder is there. Cheap: no folder is walked.
    /// </summary>
    public string DriveSignature()
    {
        if (IsClient)
            return "client"; // a client watches its server, not drives (RemoteWatcher)
        var parts = new List<string>();
        foreach (SearchRoot root in _searchRoots())
            parts.Add($"{root.Path}|{root.VolumeLabel}|{Directory.Exists(root.Path)}");
        foreach (MasterVault vault in _vaults)
            parts.Add($"{vault.Id}|{vault.Snapshot.LastRoot}|{vault.Snapshot.LastRoot.Length > 0 && File.Exists(VaultIdentity.PathFor(vault.Snapshot.LastRoot))}");
        parts.Sort(StringComparer.OrdinalIgnoreCase);
        return string.Join('\n', parts);
    }

    private void RefreshLocked(CancellationToken cancellationToken)
    {
        if (Remote is { } remote)
        {
            RefreshRemoteLocked(remote, cancellationToken);
            return;
        }
        var problems = new List<string>();
        IReadOnlyList<MasterVault> before = _vaults;
        IEnumerable<string> known = Settings.KnownRoots.Concat(before.Select(v => v.Snapshot.LastRoot)).Where(r => r.Length > 0);
        IReadOnlyList<FoundVault> found = VaultDiscovery.Find(_searchRoots(), known, VaultDiscovery.DefaultMaxDepth, problems, cancellationToken);

        var vaults = new List<MasterVault>();
        foreach (FoundVault vault in found)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Open(vault, problems) is { } opened)
                vaults.Add(opened);
        }
        var online = vaults.Select(v => v.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (MasterVault old in before.Where(v => !online.Contains(v.Id)))
            vaults.Add(new MasterVault { Snapshot = old.Snapshot }); // drive unplugged: keep the saved catalog
        foreach (string file in Directory.Exists(Paths.SnapshotsDir) ? Directory.EnumerateFiles(Paths.SnapshotsDir, "*.json") : [])
        {
            if (!vaults.Any(v => v.Id.Equals(Path.GetFileNameWithoutExtension(file), StringComparison.OrdinalIgnoreCase))
                && SnapshotBuilder.Load(file) is { Id.Length: > 0 } saved)
                vaults.Add(new MasterVault { Snapshot = saved });
        }

        lock (_gate)
        {
            _vaults = Ordered(vaults);
            _problems = problems;
            Settings.KnownRoots = [.. _vaults.Select(v => v.Snapshot.LastRoot).Where(r => r.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)];
            TrySave(() => Settings.Save(Paths.SettingsPath), problems);
        }
        Changed?.Invoke();
    }

    /// <summary>
    /// Client mode: the server's vaults and snapshots (copied into this computer's Master folder), then any watch
    /// positions kept while it was away. When the server cannot be reached every vault stays listed from its saved
    /// snapshot, offline.
    /// </summary>
    private void RefreshRemoteLocked(RemoteMaster remote, CancellationToken cancellationToken)
    {
        IReadOnlyList<RemoteMaster.RemoteVault>? found = remote.FetchAsync(cancellationToken).GetAwaiter().GetResult();
        var vaults = new List<MasterVault>();
        var problems = new List<string>();
        if (found is not null)
        {
            vaults.AddRange(found.Select(v => new MasterVault { Snapshot = v.Snapshot, IsRemote = true, RemoteOnline = v.Online, ReadOnly = v.ReadOnly }));
            remote.FlushPendingAsync(cancellationToken).GetAwaiter().GetResult();
        }
        else
        {
            string name = remote.Server.Name is { Length: > 0 } n ? n : remote.Server.Address;
            problems.Add(remote.Unpaired ? $"{name} no longer knows this computer: pair again." : $"{name} is off: showing its saved catalog.");
        }
        var listed = vaults.Select(v => v.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (string file in Directory.Exists(Paths.SnapshotsDir) ? Directory.EnumerateFiles(Paths.SnapshotsDir, "*.json") : [])
        {
            string id = Path.GetFileNameWithoutExtension(file);
            if (id.EndsWith(".catalog", StringComparison.OrdinalIgnoreCase) || listed.Contains(id))
                continue;
            if (SnapshotBuilder.Load(file) is { Id.Length: > 0 } saved && listed.Add(saved.Id))
                vaults.Add(new MasterVault { Snapshot = saved, IsRemote = true });
        }
        lock (_gate)
        {
            _vaults = Ordered(vaults);
            _problems = problems;
        }
        Changed?.Invoke();
    }

    /// <summary>
    /// Client mode: sends a watch position through the server (which writes the vault's own database), on a pool
    /// thread so a caller on the UI thread may wait for it. Kept and sent again when the server is away. True when the
    /// server took it.
    /// </summary>
    public Task<bool> SaveRemoteProgressAsync(MasterVault vault, string packId, string relativePath, long positionMs, long durationMs) =>
        Remote is { } remote && durationMs > 0
            ? Task.Run(() => remote.SaveProgressAsync(vault.Id, packId, relativePath, positionMs, durationMs))
            : Task.FromResult(false);

    /// <summary>
    /// Client mode: a vault's catalog from the server (or the kept copy while the server is away), for its wing's
    /// pages. Null for a local master or when there is neither.
    /// </summary>
    public Task<Catalog?> LoadRemoteCatalogAsync(string vaultId, CancellationToken cancellationToken = default) =>
        Remote is { } remote ? remote.LoadCatalogAsync(vaultId, cancellationToken) : Task.FromResult<Catalog?>(null);

    /// <summary>Writes Master\master.json (after a setting such as the phone remote changed). False if it cannot be written.</summary>
    public bool SaveSettings()
    {
        lock (_gate)
        {
            var problems = new List<string>();
            TrySave(() => Settings.Save(Paths.SettingsPath), problems);
            return problems.Count == 0;
        }
    }

    /// <summary>
    /// Saves a playback position into the vault's own database (so the vault's own app sees it too), then updates the
    /// master's saved catalog of that vault. False when the vault is offline or read-only.
    /// </summary>
    public bool SaveProgress(MasterVault vault, string packId, string relativePath, long positionMs, long durationMs)
    {
        if (vault.IsRemote)
        {
            if (Remote is null || durationMs <= 0)
                return false;
            _ = SaveRemoteProgressAsync(vault, packId, relativePath, positionMs, durationMs);
            return true;
        }
        lock (_gate)
        {
            MasterVault? current = _vaults.FirstOrDefault(v => v.Id == vault.Id);
            if (current is not { Online: true, ReadOnly: false, Db: not null, Paths: not null } || durationMs <= 0)
                return false;
            try
            {
                current.Db.SaveProgress(packId, relativePath, positionMs, durationMs);
            }
            catch (SqliteException)
            {
                return false; // The drive went away or turned read-only mid-play.
            }
            ReloadLocked(current);
        }
        Changed?.Invoke();
        return true;
    }

    /// <summary>
    /// Rebuilds one online vault's catalog and saved snapshot from its database (after its own pages played something
    /// or changed it). False when the vault is offline.
    /// </summary>
    public bool Reload(string vaultId)
    {
        lock (_gate)
        {
            if (_vaults.FirstOrDefault(v => v.Id == vaultId) is not { Online: true } current)
                return false;
            ReloadLocked(current);
        }
        Changed?.Invoke();
        return true;
    }

    private void ReloadLocked(MasterVault current)
    {
        var problems = new List<string>(_problems);
        var found = new FoundVault(current.Paths!.Root, VaultIdentity.TryLoad(current.Paths.Root) ?? Identity(current), DriveOf(current));
        MasterVault? reopened = Open(found, problems, current.Db);
        if (reopened is not null)
            _vaults = Ordered(_vaults.Select(v => v.Id == current.Id ? reopened : v));
        _problems = problems;
    }

    /// <summary>Every vault's Continue Watching tiles together, most recent first (offline vaults from their saved catalog).</summary>
    public IReadOnlyList<ContinueItem> ContinueWatching() =>
        _vaults.SelectMany(v => v.Snapshot.Continue.Select(c => new ContinueItem(v, c)))
            .OrderByDescending(c => c.Item.UpdatedUtc).ToList();

    /// <summary>
    /// Titles in every vault (or one) whose title holds every word of <paramref name="query"/>, ignoring case, accents and
    /// punctuation ("spiderman" finds "Spider-Man"). Titles starting with the query come first in each vault.
    /// </summary>
    public IReadOnlyList<SearchHit> Search(string query, string? vaultId = null)
    {
        var words = Normalize(query).Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(w => w.Replace(" ", "")).ToList();
        if (words.Count == 0)
            return [];
        string collapsedQuery = string.Concat(words);
        var hits = new List<SearchHit>();
        foreach (MasterVault vault in _vaults.Where(v => vaultId is null || v.Id == vaultId))
        {
            hits.AddRange(vault.Snapshot.Titles
                .Select(t => (Title: t, Text: Normalize(t.Title)))
                .Select(x => (x.Title, x.Text, Collapsed: x.Text.Replace(" ", "")))
                .Where(x => words.All(w => x.Collapsed.Contains(w, StringComparison.Ordinal)))
                .OrderBy(x => x.Collapsed.StartsWith(collapsedQuery, StringComparison.Ordinal) ? 0 : 1)
                .ThenBy(x => x.Title.Year ?? int.MaxValue).ThenBy(x => x.Title.Title, StringComparer.OrdinalIgnoreCase)
                .Select(x => new SearchHit(vault, x.Title)));
        }
        return hits;
    }

    /// <summary>Lower case, accents dropped, everything but letters and digits turned into single spaces.</summary>
    public static string Normalize(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (char c in text.Normalize(NormalizationForm.FormD))
        {
            UnicodeCategory category = CharUnicodeInfo.GetUnicodeCategory(c);
            if (category == UnicodeCategory.NonSpacingMark || c == '\'' || c == '’')
                continue;
            builder.Append(char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : ' ');
        }
        return string.Join(' ', builder.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>Opens a found vault, builds its catalog and saves its snapshot. Null when it cannot be read.</summary>
    private MasterVault? Open(FoundVault vault, List<string> problems, LibraryDb? openDb = null)
    {
        var vaultPaths = new VaultPaths(vault.Root);
        try
        {
            bool readOnly = false;
            LibraryDb? db = openDb;
            if (db is null)
            {
                bool scanNeeded = !File.Exists(vaultPaths.DatabasePath);
                try
                {
                    db = new LibraryDb(vaultPaths.DatabasePath);
                    if (scanNeeded)
                        PackIndexer.ScanAll(vaultPaths, db); // never opened by its own app: index it once
                }
                catch (Exception e) when (e is SqliteException or IOException or UnauthorizedAccessException && !scanNeeded)
                {
                    db = new LibraryDb(vaultPaths.DatabasePath, readOnly: true);
                    readOnly = true;
                }
            }
            Catalog catalog = CatalogBuilder.Build(vaultPaths, db, VaultLayout.Load(vaultPaths.ConfigPath));
            VaultSnapshot snapshot = SnapshotBuilder.Build(vault, catalog, LibraryDb.ReadSchemaVersion(vaultPaths.DatabasePath), Paths);
            TrySave(() => SnapshotBuilder.Save(snapshot, Paths.SnapshotPath(snapshot.Id)), problems);
            return new MasterVault { Snapshot = snapshot, Paths = vaultPaths, Db = db, Catalog = catalog, ReadOnly = readOnly || (openDb is not null && IsReadOnly(vault.Identity.Id)) };
        }
        catch (Exception e) when (e is SqliteException or IOException or UnauthorizedAccessException or JsonException)
        {
            problems.Add($"{vault.Root}: could not be opened ({e.Message}).");
            return null;
        }
    }

    private bool IsReadOnly(string id) => _vaults.FirstOrDefault(v => v.Id == id)?.ReadOnly ?? false;

    private static VaultIdentity Identity(MasterVault vault) => new()
    {
        Id = vault.Id,
        Name = vault.Name,
        Packs = [.. vault.Snapshot.Packs.Select(p => new VaultPackRef(p.Id, p.Name))],
    };

    private static SearchRoot DriveOf(MasterVault vault) =>
        new(vault.Snapshot.LastRoot, vault.Snapshot.DriveLetter, vault.Snapshot.DriveKind, vault.Snapshot.VolumeLabel);

    private static IReadOnlyList<MasterVault> Ordered(IEnumerable<MasterVault> vaults) =>
        [.. vaults.OrderBy(v => v.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(v => v.Id, StringComparer.Ordinal)];

    private static void TrySave(Action save, List<string> problems)
    {
        try
        {
            save();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            problems.Add($"Master folder not writable: {e.Message}");
        }
    }
}
