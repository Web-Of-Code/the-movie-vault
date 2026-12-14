namespace Vault.Master;

/// <summary>
/// Watch progress reported by the Vault TV app, written into the vault's own database through
/// <see cref="MasterLibrary.SaveProgress"/> (so the vault's own app, the master hub and the TV all see it). The TV
/// reports about every 10 seconds while playing; each save also rebuilds the vault's catalog, so periodic reports are
/// held back: at most one save per file per <see cref="Window"/>, and the latest held position is saved when the window
/// ends. Events (pause, stop, end, seek) are saved at once.
/// </summary>
public sealed class TvProgress : IDisposable
{
    public static readonly TimeSpan DefaultWindow = TimeSpan.FromSeconds(30);
    private static readonly long MaxDurationMs = (long)TimeSpan.FromDays(2).TotalMilliseconds;

    public enum Outcome
    {
        Saved,
        Held,
        Invalid,
        UnknownVault,
        Offline,
        ReadOnly,
        NotInCatalog,
        Failed,
    }

    private sealed record Report(MasterVault Vault, string PackId, string RelativePath, long PositionMs, long DurationMs);

    private sealed class FileState
    {
        public long LastSaved = long.MinValue / 2;
        public Report? Pending;
        public Timer? Timer;
    }

    private readonly MasterLibrary _master;
    private readonly object _gate = new();
    private readonly Dictionary<string, FileState> _files = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    public TvProgress(MasterLibrary master, TimeSpan? window = null)
    {
        _master = master;
        Window = window ?? DefaultWindow;
    }

    /// <summary>The shortest time between two periodic saves of one file.</summary>
    public TimeSpan Window { get; }

    /// <summary>
    /// Takes one report from the TV. <paramref name="now"/> true (pause, stop, end, seek) saves at once; otherwise the
    /// report may be held for up to <see cref="Window"/>. Only files the vault's catalog lists are saved.
    /// </summary>
    public Outcome Save(string vaultId, string packId, string relativePath, long positionMs, long durationMs, bool now)
    {
        if (durationMs <= 0 || durationMs > MaxDurationMs || positionMs < 0)
            return Outcome.Invalid;
        MasterVault? vault = _master.Vaults.FirstOrDefault(v => v.Id.Equals(vaultId, StringComparison.OrdinalIgnoreCase));
        if (vault is null)
            return Outcome.UnknownVault;
        if (!vault.Online || vault.Catalog is null)
            return Outcome.Offline;
        if (vault.ReadOnly)
            return Outcome.ReadOnly;
        // The catalog's own spelling of the path, as the vault's app saves it.
        if (TvApi.FindFile(vault.Catalog, packId, relativePath) is not { } file)
            return Outcome.NotInCatalog;
        var report = new Report(vault, packId, file.RelativePath, Math.Min(positionMs, durationMs), durationMs);
        string key = vault.Id + "|" + packId + "|" + file.RelativePath.Replace('\\', '/');

        lock (_gate)
        {
            if (_disposed)
                return Outcome.Failed;
            if (!_files.TryGetValue(key, out FileState? state))
                _files[key] = state = new FileState();
            long clock = Environment.TickCount64;
            long windowMs = (long)Window.TotalMilliseconds;
            if (!now && clock - state.LastSaved < windowMs)
            {
                state.Pending = report;
                state.Timer ??= new Timer(_ => FlushOne(key), null, Math.Max(1, state.LastSaved + windowMs - clock), Timeout.Infinite);
                return Outcome.Held;
            }
            state.Pending = null;
            state.LastSaved = clock;
            Prune(clock, windowMs);
            return Write(report) ? Outcome.Saved : Outcome.Failed;
        }
    }

    /// <summary>Saves every held report now (the master is closing).</summary>
    public void Flush()
    {
        lock (_gate)
        {
            foreach (FileState state in _files.Values)
            {
                state.Timer?.Dispose();
                state.Timer = null;
                if (state.Pending is { } pending)
                {
                    state.Pending = null;
                    state.LastSaved = Environment.TickCount64;
                    Write(pending);
                }
            }
        }
    }

    public void Dispose()
    {
        Flush();
        lock (_gate)
            _disposed = true;
    }

    private void FlushOne(string key)
    {
        lock (_gate)
        {
            if (_disposed || !_files.TryGetValue(key, out FileState? state))
                return;
            state.Timer?.Dispose();
            state.Timer = null;
            if (state.Pending is not { } pending)
                return;
            state.Pending = null;
            state.LastSaved = Environment.TickCount64;
            Write(pending);
        }
    }

    private bool Write(Report r) => _master.SaveProgress(r.Vault, r.PackId, r.RelativePath, r.PositionMs, r.DurationMs);

    /// <summary>Forgets files not reported for a long while (nothing held).</summary>
    private void Prune(long clock, long windowMs)
    {
        if (_files.Count < 64)
            return;
        foreach (string key in _files.Where(f => f.Value.Pending is null && clock - f.Value.LastSaved > windowMs * 20).Select(f => f.Key).ToList())
            _files.Remove(key);
    }
}
