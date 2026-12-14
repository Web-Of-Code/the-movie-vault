using Vault.Core;
using Vault.Core.Metadata;
using Vault.Core.Probe;
using Vault.Packs;

// The Movie Vault command-line tool. Works on a vault folder (--root, MOVIEVAULT_ROOT, or the tool's own folder).
//   vault init                     create Packs\, Vault\, Incoming\ and a default Vault\config.json
//   vault add-pack <source dir>    copy a pack's data files (pack.json and friends, no media) into Packs\<id>
//   vault packs                    list packs and pack.json problems
//   vault scan                     index every pack's media into Vault\library.db
//   vault fetch [--refresh]        download TMDB metadata and artwork into each pack's .cache
//   vault probe [--pack <id>]      check every indexed file's codecs against the Windows media stack
//   vault intros [--refresh]       find intros in every series season (ffmpeg with Chromaprint), cached per pack
//   vault id                       create or update vault-id.json (how the master app finds this vault) and show it
//   vault ingest                   move recognised videos (and their subtitles) from Incoming\ into their packs, then scan

var arguments = args.ToList();
string? root = TakeOption(arguments, "--root");
bool refresh = arguments.Remove("--refresh");
string? onlyPack = TakeOption(arguments, "--pack");
string command = arguments.Count > 0 ? arguments[0] : "help";

VaultPaths paths = VaultPaths.Resolve(root);
try
{
    return command switch
    {
        "init" => Init(),
        "add-pack" => AddPack(arguments.ElementAtOrDefault(1)),
        "packs" => ListPacks(),
        "scan" => Scan(),
        "fetch" => await FetchAsync(),
        "probe" => await ProbeAsync(),
        "ingest" => RunIngest(),
        "id" => Identity(),
        "intros" => await IntrosAsync(),
        _ => Help(),
    };
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
{
    Console.Error.WriteLine($"error: {ex.Message}");
    return 1;
}

int Help()
{
    Console.WriteLine("usage: vault [--root <vault folder>] <init | add-pack <dir> | packs | scan | fetch [--refresh] | probe [--pack <id>] | ingest | intros [--refresh] | id>");
    return command == "help" ? 0 : 2;
}

int Identity()
{
    var packs = PackLoader.LoadAll(paths).Where(p => p.IsValid).Select(p => new VaultPackRef(p.Manifest!.Id, p.Manifest.Name)).ToList();
    if (packs.Count == 0)
    {
        Console.Error.WriteLine($"error: no valid packs in {paths.PacksDir}");
        return 1;
    }
    VaultIdentity identity = VaultIdentity.Ensure(paths, packs);
    int? schema = LibraryDb.ReadSchemaVersion(paths.DatabasePath);
    Console.WriteLine($"{identity.Name}  id {identity.Id}  packs {string.Join(", ", identity.Packs.Select(p => p.Id))}  database schema {schema?.ToString() ?? "none yet"}");
    return 0;
}

int Init()
{
    paths.EnsureLayout();
    VaultConfig.LoadOrCreate(paths.ConfigPath);
    Console.WriteLine($"vault ready: {paths.Root}");
    return 0;
}

int AddPack(string? source)
{
    if (source is null || !File.Exists(Path.Combine(source, PackLoader.ManifestFileName)))
    {
        Console.Error.WriteLine("error: add-pack needs a folder that contains pack.json");
        return 2;
    }
    LoadedPack pack = PackLoader.Load(source);
    if (!pack.IsValid)
    {
        foreach (string error in pack.Errors)
            Console.Error.WriteLine($"error: {error}");
        return 1;
    }

    paths.EnsureLayout();
    string target = Path.Combine(paths.PacksDir, pack.Manifest!.Id);
    int copied = 0;
    foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
    {
        string relative = Path.GetRelativePath(source, file);
        if (FilenameParser.IsVideo(file) || relative.StartsWith(".cache", StringComparison.OrdinalIgnoreCase))
            continue; // Data files only: media and caches stay where they are.
        string destination = Path.Combine(target, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.Copy(file, destination, overwrite: true);
        copied++;
    }
    // Create the pack's own media folders; folders outside it (the user's existing media) are left alone.
    foreach (string folder in pack.Manifest.Media.Films.Concat(pack.Manifest.Media.Series))
    {
        string dir = Path.GetFullPath(Path.Combine(target, folder));
        if (PackLoader.IsInside(target, dir))
            Directory.CreateDirectory(dir);
    }
    Console.WriteLine($"pack {pack.Manifest.Id}: {copied} data file(s) copied to {target}");
    return 0;
}

int ListPacks()
{
    IReadOnlyList<LoadedPack> packs = PackLoader.LoadAll(paths);
    if (packs.Count == 0)
        Console.WriteLine($"no packs in {paths.PacksDir}");
    foreach (LoadedPack pack in packs)
    {
        string name = pack.Manifest is { } m ? $"{m.Id} ({m.Name}, {m.Entries.Count} entries)" : Path.GetFileName(pack.Directory);
        Console.WriteLine($"{(pack.IsValid ? "ok " : "BAD")} {name}");
        foreach (string error in pack.Errors)
            Console.WriteLine($"    {error}");
        if (pack.IsValid)
        {
            var extras = PackExtras.LoadTimeline(pack).Errors.Concat(PackExtras.LoadThemes(pack).Errors)
                .Concat(PackExtras.LoadDossiers(pack).Errors).ToList();
            foreach (string warning in extras)
                Console.WriteLine($"    warning: {warning}");
        }
    }
    return packs.All(p => p.IsValid) ? 0 : 1;
}

int Scan()
{
    var db = new LibraryDb(paths.DatabasePath);
    IReadOnlyList<PackScanReport> reports = PackIndexer.ScanAll(paths, db);
    if (reports.Count == 0)
        Console.WriteLine("no valid packs to scan");
    foreach (PackScanReport report in reports)
    {
        int entries = report.Items.Select(i => i.EntryId).Distinct().Count();
        int episodes = report.Items.Count(i => i.Kind == MediaKind.Episode);
        Console.WriteLine($"{report.PackId}: {report.Items.Count} file(s), {entries} entr(ies), {episodes} episode(s); +{report.Sync.Added} ~{report.Sync.Updated} -{report.Sync.Removed}");
        foreach (UnmatchedFile file in report.Unmatched)
            Console.WriteLine($"  unmatched {file.RelativePath}: {file.Reason}");
        foreach (PackEntry missing in report.MissingEntries)
            Console.WriteLine($"  missing   {missing.Title} ({missing.Year})");
    }
    return 0;
}

async Task<int> IntrosAsync()
{
    string ffmpeg = ToolLocator.Find("ffmpeg", paths) ?? throw new InvalidOperationException("ffmpeg not found in Tools\\ or on PATH.");
    var db = new LibraryDb(paths.DatabasePath);
    PackIndexer.ScanAll(paths, db);
    var progress = new Progress<string>(message => Console.WriteLine($"  {message}"));
    foreach (LoadedPack pack in PackLoader.LoadAll(paths).Where(p => p.IsValid && (onlyPack is null || p.Manifest!.Id == onlyPack)))
    {
        Console.WriteLine($"{pack.Manifest!.Id}:");
        if (!pack.Manifest.SkipIntro)
        {
            Console.WriteLine("  skip intro is off for this pack (\"skipIntro\": false): nothing to scan");
            continue;
        }
        foreach (IntroScanReport r in await Intros.ScanAsync(pack, db, ffmpeg, refresh, progress))
        {
            string intro = r.Mark.Start is { } s ? $"{s:0.0}s - {r.Mark.End:0.0}s" : "no intro found";
            Console.WriteLine($"  {(r.Cached ? "cached" : "found "),-6} {r.RelativePath}: {intro}");
        }
    }
    return 0;
}

int RunIngest()
{
    IReadOnlyList<IngestResult> results = Ingest.Run(paths);
    if (results.Count == 0)
        Console.WriteLine($"nothing in {paths.IncomingDir}");
    foreach (IngestResult r in results)
    {
        Console.WriteLine($"{r.Status,-9} {Path.GetFileName(r.Source)}: {r.Message}");
        if (r.Target is not null && r.Status == IngestStatus.Moved)
            Console.WriteLine($"          -> {Path.GetRelativePath(paths.Root, r.Target)}");
    }
    return results.Any(r => r.Status == IngestStatus.Moved) ? Scan() : 0;
}

async Task<int> FetchAsync()
{
    VaultConfig config = VaultConfig.LoadOrCreate(paths.ConfigPath);
    if (string.IsNullOrWhiteSpace(config.EffectiveTmdbKey))
    {
        Console.Error.WriteLine($"error: no TMDB key. Put your key in \"tmdbApiKey\" in {paths.ConfigPath}, or in a {SharedSettings.FileName} in a folder above the vault (or set TMDB_API_KEY).");
        return 2;
    }

    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
    http.DefaultRequestHeaders.UserAgent.ParseAdd("TheMovieVault/0.1");
    var fetcher = new PackMetadataFetcher(new TmdbClient(http, config.EffectiveTmdbKey, config.Language));
    bool anyFailed = false;
    foreach (LoadedPack pack in PackLoader.LoadAll(paths).Where(p => p.IsValid && (onlyPack is null || p.Manifest!.Id == onlyPack)))
    {
        Console.WriteLine($"{pack.Manifest!.Id}:");
        foreach (FetchReport report in await fetcher.FetchAsync(pack, refresh))
        {
            anyFailed |= report.Status == FetchStatus.Failed;
            Console.WriteLine($"  {report.Status,-9} {report.EntryId,-20} tmdb {report.TmdbId?.ToString() ?? "-",-7} {report.Message}");
        }
    }
    return anyFailed ? 1 : 0;
}

async Task<int> ProbeAsync()
{
    string ffprobe = MediaProbe.FindFfprobe(paths) ?? throw new InvalidOperationException("ffprobe not found in Tools\\ or on PATH.");
    var db = new LibraryDb(paths.DatabasePath);
    var counts = new Dictionary<StreamSupport, int>();
    int files = 0;
    foreach (LoadedPack pack in PackLoader.LoadAll(paths).Where(p => p.IsValid && (onlyPack is null || p.Manifest!.Id == onlyPack)))
    {
        foreach (LibraryItem item in db.GetItems(pack.Manifest!.Id))
        {
            files++;
            ProbeResult result = await MediaProbe.ProbeAsync(ffprobe, VaultPaths.FromStored(pack.Directory, item.RelativePath));
            string streams = string.Join(", ", result.Streams.Select(s => $"{s.Type[0]}:{s.Codec}{(s.Language is { } l ? "/" + l : "")}"));
            Console.WriteLine($"{item.RelativePath}  [{TimeSpan.FromSeconds(result.DurationSeconds):h\\:mm\\:ss}]  {streams}");
            foreach (ProbedStream problem in result.Problems)
            {
                Console.WriteLine($"    {problem.Support}: #{problem.Index} {problem.Type} {problem.Codec} {problem.Language}");
                counts[problem.Support] = counts.GetValueOrDefault(problem.Support) + 1;
            }
        }
    }
    Console.WriteLine($"probed {files} file(s). unsupported streams: {counts.GetValueOrDefault(StreamSupport.Unsupported)}, " +
        $"need codec extension: {counts.GetValueOrDefault(StreamSupport.NeedsExtension)}, uncertain: {counts.GetValueOrDefault(StreamSupport.Unknown)}");
    return 0;
}

static string? TakeOption(List<string> list, string name)
{
    int index = list.IndexOf(name);
    if (index < 0 || index + 1 >= list.Count)
        return null;
    string value = list[index + 1];
    list.RemoveRange(index, 2);
    return value;
}
