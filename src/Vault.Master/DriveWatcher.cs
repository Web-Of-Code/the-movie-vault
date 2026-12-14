namespace Vault.Master;

/// <summary>What a refresh started by the drive watcher changed: vaults that came online and vaults that went offline.</summary>
public sealed record DriveChange(IReadOnlyList<MasterVault> CameOnline, IReadOnlyList<MasterVault> WentOffline)
{
    public bool Any => CameOnline.Count > 0 || WentOffline.Count > 0;
}

/// <summary>
/// Keeps the master live while drives are plugged in and pulled out. Every few seconds it compares
/// <see cref="MasterLibrary.DriveSignature"/> (the drives and whether each vault's folder is there) with the last one;
/// when it differs it refreshes the master and reports which vaults came and went. Polling, not device messages: it
/// needs no window, sees SD cards and network drives the same way, and the check touches no folder contents.
/// </summary>
public sealed class DriveWatcher(MasterLibrary master, TimeSpan? interval = null) : IDisposable
{
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromSeconds(2);

    private readonly TimeSpan _interval = interval ?? DefaultInterval;
    private Timer? _timer;
    private string? _signature;
    private int _checking;

    /// <summary>Raised on a worker thread after a refresh the watcher started, with what changed.</summary>
    public event Action<DriveChange>? Refreshed;

    /// <summary>Raised on a worker thread when a refresh the watcher started failed.</summary>
    public event Action<Exception>? Failed;

    /// <summary>Takes the current drives as the starting point (call after the first refresh) and starts checking.</summary>
    public void Start()
    {
        _signature = master.DriveSignature();
        _timer ??= new Timer(_ => Tick(), null, _interval, _interval);
    }

    /// <summary>
    /// Compares the drives with the last check and refreshes the master when they differ. Returns what changed, or null
    /// when nothing did (or a check is already running). Public so tests can step it without the timer.
    /// </summary>
    public DriveChange? Check()
    {
        if (Interlocked.Exchange(ref _checking, 1) == 1)
            return null;
        try
        {
            string now = master.DriveSignature();
            if (_signature is null)
            {
                _signature = now;
                return null;
            }
            if (now == _signature)
                return null;
            var before = master.Vaults.Where(v => v.Online).Select(v => v.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            master.Refresh();
            _signature = master.DriveSignature(); // after the refresh: new vaults' folders are part of it now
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

    private void Tick()
    {
        try
        {
            Check();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or OperationCanceledException)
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
