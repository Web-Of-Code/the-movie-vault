using Microsoft.UI.Dispatching;
using Vault.Packs;

namespace Vault.App.Services;

/// <summary>
/// Watches the vault's Incoming\ folder. Whenever something lands there it waits for the copy to finish, runs
/// <see cref="Ingest"/>, rescans the packs, fetches metadata for new titles (when a TMDB key is set) and tells the
/// window what happened. Checks every few seconds while files are pending, and once at start-up.
/// </summary>
public sealed class IncomingWatcher : IDisposable
{
    private readonly VaultSession _session;
    private readonly DispatcherQueueTimer _timer;
    private readonly DispatcherQueue _dispatcher;
    private readonly HashSet<string> _reported = new(StringComparer.OrdinalIgnoreCase);
    private FileSystemWatcher? _watcher;
    private bool _running;

    public IncomingWatcher(VaultSession session, DispatcherQueue dispatcher)
    {
        _session = session;
        _dispatcher = dispatcher;
        _timer = dispatcher.CreateTimer();
        _timer.Interval = TimeSpan.FromSeconds(3);
        _timer.Tick += async (_, _) => await CheckAsync();
    }

    /// <summary>Raised on the UI thread after files were added: one message per file, newest catalog already built.</summary>
    public event Action<IReadOnlyList<IngestResult>>? Ingested;

    public void Start()
    {
        Directory.CreateDirectory(_session.Paths.IncomingDir);
        _watcher = new FileSystemWatcher(_session.Paths.IncomingDir)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.LastWrite | NotifyFilters.DirectoryName,
            EnableRaisingEvents = true,
        };
        _watcher.Created += (_, _) => Wake();
        _watcher.Changed += (_, _) => Wake();
        _watcher.Renamed += (_, _) => Wake();
        _timer.Start(); // also picks up whatever was dropped while the app was closed
    }

    private void Wake() => _dispatcher.TryEnqueue(() => _timer.Start());

    private async Task CheckAsync()
    {
        if (_running)
            return;
        _running = true;
        try
        {
            IReadOnlyList<IngestResult> results = await Task.Run(() => Ingest.Run(_session.Paths));
            bool pending = results.Any(r => r.Status == IngestStatus.NotReady);
            if (!pending)
                _timer.Stop();

            var moved = results.Where(r => r.Status == IngestStatus.Moved).ToList();
            if (moved.Count > 0)
                await _session.RescanAsync(fetchFor: moved.Select(r => r.PackId!).Distinct().ToList());

            // Report each problem file once, not every few seconds.
            var news = results.Where(r => r.Status == IngestStatus.Moved
                || (r.Status is IngestStatus.Unmatched or IngestStatus.Duplicate or IngestStatus.Failed && _reported.Add(r.Source))).ToList();
            if (news.Count > 0)
                Ingested?.Invoke(news);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            CrashLog.Write(ex);
        }
        finally
        {
            _running = false;
        }
    }

    public void Dispose()
    {
        _timer.Stop();
        _watcher?.Dispose();
    }
}
