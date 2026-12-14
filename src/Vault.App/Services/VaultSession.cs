using Vault.Core;
using Vault.Library;
using Vault.Packs;

namespace Vault.App.Services;

/// <summary>
/// The open vault: its folders, settings, database and the catalog the pages show. On a client (phase 104) the vault
/// lives on the server: the catalog comes from it, files play from it, and progress goes to it; <see cref="Paths"/> is
/// then a folder of this computer's own (Master\remote\&lt;vault&gt;) that keeps only this computer's view settings.
/// </summary>
public sealed class VaultSession(VaultPaths paths)
{
    public VaultPaths Paths { get; } = paths;

    /// <summary>A client's wing: the master and the vault it shows from the server, else null.</summary>
    public Vault.Master.MasterLibrary? RemoteMaster { get; private init; }

    public Vault.Master.MasterVault? RemoteVault { get; private init; }

    public bool IsRemote => RemoteVault is not null;

    /// <summary>A client's wing of <paramref name="vault"/>, shown from <paramref name="master"/>'s server.</summary>
    public static VaultSession ForRemote(Vault.Master.MasterLibrary master, Vault.Master.MasterVault vault) =>
        new(new VaultPaths(Path.Combine(master.Paths.DataDir, "remote", vault.Id))) { RemoteMaster = master, RemoteVault = vault };

    /// <summary>The vault's name: from its vault-id.json, or the server's for a client's wing.</summary>
    public string? Name => RemoteVault?.Name ?? VaultIdentity.TryLoad(Paths.Root)?.Name;

    private Task<bool>? _lastRemoteSave;
    public VaultConfig Config { get; private set; } = new();
    public LibraryDb? Db { get; private set; }

    /// <summary>"grid" or "shelves" when the viewer switched views on this visit; null: the vault's "Opens in".</summary>
    public string? ViewThisVisit { get; set; }
    public Catalog? Catalog { get; private set; }
    public string? LoadError { get; private set; }

    /// <summary>Each pack's themes.json and timeline.json (when it has them), by pack id.</summary>
    public Dictionary<string, PackThemes> Themes { get; } = [];
    public Dictionary<string, PackTimeline> Timelines { get; } = [];

    /// <summary>Each pack's character dossiers and the folder their pictures are in, by pack id.</summary>
    public Dictionary<string, (PackDossiers Dossiers, string Folder)> Dossiers { get; } = [];

    /// <summary>Each pack's intros.json (episode intros found by <see cref="Intros"/>), by pack id.</summary>
    public Dictionary<string, Dictionary<string, IntroMark>> IntroMarks { get; } = [];

    /// <summary>Problems in optional pack files, shown once on the home screen.</summary>
    public List<string> PackWarnings { get; } = [];

    private static int s_lastVersion;

    /// <summary>
    /// Changes each time the catalog is rebuilt, so cached pages know to redraw. Unique across sessions, so a page
    /// cached for one vault redraws when the master opens another.
    /// </summary>
    public int Version { get; private set; }

    private void NextVersion() => Version = Interlocked.Increment(ref s_lastVersion);

    /// <summary>Scans the packs and builds the catalog (a client's wing: fetches it from the server). Runs off the UI thread.</summary>
    public Task LoadAsync() => IsRemote ? LoadRemoteAsync() : Task.Run(() =>
    {
        try
        {
            if (!Directory.Exists(Paths.PacksDir))
            {
                LoadError = $"No Packs folder in {Paths.Root}.";
                return;
            }
            Directory.CreateDirectory(Paths.DataDir);
            Config = VaultConfig.LoadOrCreate(Paths.ConfigPath);
            Db = new LibraryDb(Paths.DatabasePath);
            PackIndexer.ScanAll(Paths, Db);
            Catalog = CatalogBuilder.Build(Paths, Db, Config.Layout);
            FillPackExtras();
            EnsureIdentity();
            NextVersion();
            if (Catalog.Packs.Count == 0)
                LoadError = $"No packs found in {Paths.PacksDir}.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException or System.Text.Json.JsonException)
        {
            LoadError = ex.Message;
        }
    });

    private Task LoadRemoteAsync() => Task.Run(async () =>
    {
        try
        {
            Directory.CreateDirectory(Paths.DataDir);
            Config = VaultConfig.LoadOrCreate(Paths.ConfigPath);
            Catalog = await RemoteMaster!.LoadRemoteCatalogAsync(RemoteVault!.Id);
            if (Catalog is null)
            {
                LoadError = $"could not be read from {RemoteMaster.Settings.Server?.Name ?? "the server"}.";
                return;
            }
            FillPackExtras();
            NextVersion();
            if (Catalog.Packs.Count == 0)
                LoadError = "has no packs.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            LoadError = ex.Message;
        }
    });

    private void FillPackExtras()
    {
        Themes.Clear();
        Timelines.Clear();
        Dossiers.Clear();
        IntroMarks.Clear();
        PackWarnings.Clear();
        foreach (LoadedPack pack in Catalog!.Packs)
        {
            Loaded<PackThemes> themes = PackExtras.LoadThemes(pack);
            Loaded<PackTimeline> timeline = PackExtras.LoadTimeline(pack);
            Loaded<PackDossiers> dossiers = PackExtras.LoadDossiers(pack);
            if (dossiers.Value is not null)
                Dossiers[pack.Manifest!.Id] = (dossiers.Value, Path.Combine(pack.Directory, PackExtras.DossiersFolder));
            if (themes.Value is not null)
                Themes[pack.Manifest!.Id] = themes.Value;
            if (timeline.Value is not null)
                Timelines[pack.Manifest!.Id] = timeline.Value;
            IntroMarks[pack.Manifest!.Id] = Intros.Load(pack);
            PackWarnings.AddRange(themes.Errors.Concat(timeline.Errors).Concat(dossiers.Errors).Select(e => $"{pack.Manifest!.Id}: {e}"));
        }
    }

    /// <summary>
    /// Rescans the packs (after new files arrived), fetches TMDB metadata for new titles in the given packs when a key
    /// is set (already-cached titles are skipped), then rebuilds the catalog.
    /// </summary>
    public Task RescanAsync(IReadOnlyCollection<string> fetchFor) => Task.Run(async () =>
    {
        if (Db is null)
            return;
        PackIndexer.ScanAll(Paths, Db);
        if (Config.EffectiveTmdbKey is { Length: > 0 } key && fetchFor.Count > 0)
        {
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
                http.DefaultRequestHeaders.UserAgent.ParseAdd("TheMovieVault/0.1");
                var fetcher = new PackMetadataFetcher(new Vault.Core.Metadata.TmdbClient(http, key, Config.Language));
                foreach (LoadedPack pack in PackLoader.LoadAll(Paths).Where(p => p.IsValid && fetchFor.Contains(p.Manifest!.Id)))
                    await fetcher.FetchAsync(pack);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
            {
                CrashLog.Write(ex); // Offline is fine: the title shows with placeholder art until the next fetch.
            }
        }
        Catalog = CatalogBuilder.Build(Paths, Db, Config.Layout);
        NextVersion();
    });

    /// <summary>
    /// Looks for intros in seasons not checked yet, in the background (needs ffmpeg with Chromaprint, bundled in Tools\
    /// or on PATH). Each new season is ready for "Skip intro" as soon as it is done.
    /// </summary>
    public Task DetectIntrosAsync() => Task.Run(async () =>
    {
        if (Db is null || Catalog is null || Vault.Core.Probe.ToolLocator.Find("ffmpeg", Paths) is not { } ffmpeg)
            return;
        foreach (LoadedPack pack in Catalog.Packs)
        {
            try
            {
                await Intros.ScanAsync(pack, Db, ffmpeg);
                IntroMarks[pack.Manifest!.Id] = Intros.Load(pack);
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
            {
                CrashLog.Write(ex);
            }
        }
    });

    /// <summary>The vault's vault-id.json (how the master app finds this vault on any drive), or null if unwritable.</summary>
    public VaultIdentity? Identity { get; private set; }

    private void EnsureIdentity()
    {
        if (Catalog is null || Catalog.Packs.Count == 0)
            return;
        try
        {
            Identity = VaultIdentity.Ensure(Paths, [.. Catalog.Packs.Select(p => new VaultPackRef(p.Manifest!.Id, p.Manifest.Name))]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            CrashLog.Write(ex); // A write-protected drive still plays; the master just cannot find this vault yet.
        }
    }

    /// <summary>The intro of the file a request plays, if one was found.</summary>
    public (double Start, double End)? IntroFor(Vault.Library.PlayRequest request)
    {
        if (!IntroMarks.TryGetValue(request.PackId, out var marks))
            return null;
        if (IsRemote) // the server checked the marks against its files when it found them
            return marks.TryGetValue(request.RelativePath, out IntroMark? mark) && mark is { Start: { } s, End: { } e } ? (s, e) : null;
        if (Db is null)
            return null;
        LibraryItem? item = Db.GetItems(request.PackId).FirstOrDefault(i => i.RelativePath == request.RelativePath);
        return item is null ? null : Intros.For(marks, item);
    }

    /// <summary>
    /// Rebuilds the catalog from the database (after playback changed progress). No rescan. A client's wing waits (up to
    /// three seconds) for its last position to reach the server, then fetches the catalog again; the kept one stays
    /// when the server does not answer. Call it from the UI thread: the work runs off it (never blocking the window),
    /// and the new catalog is set back on it, so pages never see it change halfway.
    /// </summary>
    public async Task RefreshAsync()
    {
        if (IsRemote)
        {
            // A slow server: stop waiting after three seconds; the catalog still arrives (on this thread) when it answers.
            Task load = _refreshing = LoadRemoteCatalogAsync();
            await Task.WhenAny(load, Task.Delay(TimeSpan.FromSeconds(3)));
            return;
        }
        if (Db is null)
            return;
        Task build = _refreshing = BuildLocalCatalogAsync(Db, Config.Layout);
        await build;
    }

    /// <summary>The last <see cref="RefreshAsync"/>'s work, done or not: a page shown meanwhile redraws once it ends.</summary>
    public Task Refreshing => _refreshing ?? Task.CompletedTask;
    private Task? _refreshing;

    private async Task BuildLocalCatalogAsync(LibraryDb db, VaultLayout? layout)
    {
        Catalog = await Task.Run(() => CatalogBuilder.Build(Paths, db, layout));
        NextVersion();
    }

    private async Task LoadRemoteCatalogAsync()
    {
        try
        {
            if (_lastRemoteSave is { } save)
                await save;
            if (await RemoteMaster!.LoadRemoteCatalogAsync(RemoteVault!.Id) is { } catalog)
            {
                Catalog = catalog;
                FillPackExtras();
                NextVersion();
            }
        }
        catch (Exception ex)
        {
            CrashLog.Write(ex); // the kept catalog stays
        }
    }

    public void SaveProgress(PlayRequest request, long positionMs, long durationMs)
    {
        if (IsRemote && durationMs > 0)
        {
            // Off the UI thread, so a slow server never stalls the player; kept and sent again if it is away.
            _lastRemoteSave = RemoteMaster!.SaveRemoteProgressAsync(RemoteVault!, request.PackId, request.RelativePath, positionMs, durationMs);
            return;
        }
        if (Db is null || durationMs <= 0)
            return;
        try
        {
            Db.SaveProgress(request.PackId, request.RelativePath, positionMs, durationMs);
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex)
        {
            CrashLog.Write(ex); // A read-only or full drive should not stop playback.
        }
    }

    /// <summary>
    /// What the player opens for a request: the file itself, or for a client's wing the server's plan for it (the file
    /// with this computer's token, or a converted stream for a file taller than the server's limit).
    /// </summary>
    public async Task<Vault.Master.RemotePlay> ResolveAsync(string fullPath)
    {
        if (!IsRemote || RemoteMaster?.Remote is not { } remote)
            return new Vault.Master.RemotePlay(fullPath, Converted: false, DurationMs: 0, Reason: null);
        return await Task.Run(() => remote.PlanAsync(fullPath));
    }

    public void SaveConfig()
    {
        try
        {
            Config.Save(Paths.ConfigPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            CrashLog.Write(ex);
        }
    }
}
