namespace Vault.Master;

/// <summary>
/// Client mode's counterpart of <see cref="DriveWatcher"/>: keeps the client's view of the server live. Every 30 s
/// it refreshes from the server; while the server is away it asks every 5 s whether it is back (a quick /info) and
/// refreshes as soon as it answers. Reports which vaults came online and went offline, like the drive watcher.
/// Phase 121: while the server is away it also looks for it on the home network every 30 s; the same server (by its
/// id) at a new address is followed there and master.json saved. A client paired before servers had ids learns it.
/// </summary>
public sealed class RemoteWatcher(MasterLibrary master, TimeSpan? refreshEvery = null, TimeSpan? checkEvery = null,
    Func<CancellationToken, Task<IReadOnlyList<FoundServer>>>? find = null, TimeSpan? searchEvery = null) : IDisposable
{
    public static readonly TimeSpan DefaultRefreshEvery = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan DefaultCheckEvery = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan DefaultSearchEvery = TimeSpan.FromSeconds(30);

    private readonly TimeSpan _refreshEvery = refreshEvery ?? DefaultRefreshEvery;
    private readonly TimeSpan _checkEvery = checkEvery ?? DefaultCheckEvery;
    private readonly TimeSpan _searchEvery = searchEvery ?? DefaultSearchEvery;
    private readonly Func<CancellationToken, Task<IReadOnlyList<FoundServer>>> _find =
        find ?? (ct => RemoteMaster.FindAsync(RemoteMaster.ParseAddress(master.Remote?.Server.Address ?? "x").Port, ct: ct));
    private Timer? _timer;
    private DateTime _lastRefreshUtc = DateTime.UtcNow;
    private DateTime _lastSearchUtc = DateTime.MinValue;
    private int _checking;

    /// <summary>Raised on a worker thread when the server was found at a new address (the new address).</summary>
    public event Action<string>? Moved;

    /// <summary>Raised on a worker thread after a refresh the watcher started, with what changed.</summary>
    public event Action<DriveChange>? Refreshed;

    /// <summary>Raised on a worker thread when a refresh the watcher started failed.</summary>
    public event Action<Exception>? Failed;

    /// <summary>Starts checking (call after the first refresh).</summary>
    public void Start()
    {
        _lastRefreshUtc = DateTime.UtcNow;
        _timer ??= new Timer(_ => Tick(), null, _checkEvery, _checkEvery);
    }

    /// <summary>
    /// Refreshes when it is time (or when the server has come back). Returns what changed, or null when no refresh ran.
    /// Public so tests can step it without the timer; <paramref name="force"/> refreshes whatever the time.
    /// </summary>
    public DriveChange? Check(bool force = false)
    {
        if (master.Remote is not { } remote || Interlocked.Exchange(ref _checking, 1) == 1)
            return null;
        try
        {
            bool due = force || DateTime.UtcNow - _lastRefreshUtc >= _refreshEvery;
            if (!due && !remote.Reachable)
            {
                due = remote.PingAsync().GetAwaiter().GetResult(); // back: refresh at once
                if (!due)
                    due = Follow(remote);
            }
            if (!due)
                return null;
            var before = master.Vaults.Where(v => v.Online).Select(v => v.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            master.Refresh();
            _lastRefreshUtc = DateTime.UtcNow;
            if (remote.Reachable && remote.Server.Id.Length == 0 && remote.ServerIdAsync().GetAwaiter().GetResult() is { Length: > 0 } id)
            {
                remote.Server.Id = id;
                master.SaveSettings();
            }
            var after = master.Vaults;
            var change = new DriveChange(
                [.. after.Where(v => v.Online && !before.Contains(v.Id))],
                [.. after.Where(v => !v.Online && before.Contains(v.Id))]);
            Refreshed?.Invoke(change);
            return change;
        }
        finally
        {
            Volatile.Write(ref _checking, 0);
        }
    }

    /// <summary>
    /// Looks for the server on the home network (at most every 30 s) and follows it when it answers at a new address
    /// with the same id. True when it moved (refresh now).
    /// </summary>
    private bool Follow(RemoteMaster remote)
    {
        if (remote.Server.Id.Length == 0 || DateTime.UtcNow - _lastSearchUtc < _searchEvery)
            return false;
        _lastSearchUtc = DateTime.UtcNow;
        IReadOnlyList<FoundServer> found = _find(CancellationToken.None).GetAwaiter().GetResult();
        if (found.FirstOrDefault(f => f.Id.Equals(remote.Server.Id, StringComparison.OrdinalIgnoreCase)) is not { } same
            || same.Address.Equals(remote.Server.Address, StringComparison.OrdinalIgnoreCase))
            return false;
        remote.MoveTo(same.Address);
        master.SaveSettings();
        Moved?.Invoke(remote.Server.Address);
        return remote.PingAsync().GetAwaiter().GetResult();
    }

    private void Tick()
    {
        try
        {
            Check();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or OperationCanceledException or HttpRequestException)
        {
            Failed?.Invoke(e);
        }
    }

    public void Dispose()
    {
        _timer?.Dispose();
        _timer = null;
    }
}
