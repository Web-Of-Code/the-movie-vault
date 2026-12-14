using System.Security.Cryptography;
using System.Text;

namespace Vault.Master;

/// <summary>A device paired with the master (Master\master.json). Only a hash of its token is kept.</summary>
public sealed class TvDevice
{
    public const string TvKind = "tv";
    public const string ComputerKind = "computer";
    public const string BrowserKind = "browser";

    /// <summary>A short id to remove the device by (made on load for devices paired before Phase 102).</summary>
    public string Id { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    /// <summary>"tv" (Vault TV), "computer" (the master in client mode) or "browser" (Vault Mobile).</summary>
    public string Kind { get; set; } = TvKind;

    public string TokenHash { get; set; } = string.Empty;
    public DateTime PairedUtc { get; set; }

    /// <summary>When the device last used its token (saved at most once an hour).</summary>
    public DateTime? LastSeenUtc { get; set; }
}

/// <summary>
/// Pairing for the Vault TV app. The master shows a 6-digit code (on the phone panel); the TV app sends it once with
/// its name and gets a long random token back, which it sends with every request from then on. The code changes after
/// every pairing, at every start, and after five wrong tries (which also lock pairing for a minute).
/// Times are passed in for tests.
/// </summary>
public sealed class TvPairing
{
    public const int MaxWrongTries = 5;
    public static readonly TimeSpan LockTime = TimeSpan.FromMinutes(1);

    private readonly object _gate = new();
    /// <summary>How stale a saved "last seen" may get before a request saves it again.</summary>
    public static readonly TimeSpan LastSeenSaveEvery = TimeSpan.FromHours(1);

    private readonly List<TvDevice> _devices;
    private readonly Action _save;
    private int _wrong;
    private DateTime _lockedUntilUtc;

    /// <param name="devices">The saved devices (the list in <see cref="MasterSettings.TvDevices"/>; changed in place).</param>
    /// <param name="save">Saves the devices after a pairing.</param>
    public TvPairing(List<TvDevice> devices, Action save, string? code = null)
    {
        _devices = devices;
        _save = save;
        Code = code ?? NewCode();
        foreach (TvDevice device in _devices)
        {
            if (device.Id.Length == 0)
                device.Id = NewId();
            if (device.Kind is not (TvDevice.TvKind or TvDevice.ComputerKind or TvDevice.BrowserKind))
                device.Kind = TvDevice.TvKind;
        }
    }

    /// <summary>The code to show on the master's screen.</summary>
    public string Code { get; private set; }

    /// <summary>The code as shown: "482 913".</summary>
    public string DisplayCode => Code.Length == 6 ? $"{Code[..3]} {Code[3..]}" : Code;

    public int DeviceCount
    {
        get
        {
            lock (_gate)
                return _devices.Count;
        }
    }

    /// <summary>A copy of the paired devices, oldest first.</summary>
    public IReadOnlyList<TvDevice> Devices
    {
        get
        {
            lock (_gate)
                return _devices.Select(d => new TvDevice { Id = d.Id, Name = d.Name, Kind = d.Kind, TokenHash = d.TokenHash, PairedUtc = d.PairedUtc, LastSeenUtc = d.LastSeenUtc }).ToList();
        }
    }

    /// <summary>A device paired (its name). Raised on the server's thread.</summary>
    public event Action<string>? Paired;

    public enum Result { Paired, WrongCode, Locked }

    /// <summary>
    /// Checks the code; on success saves the device and returns its new token. <paramref name="kind"/> is "tv" (also
    /// when missing or unknown), "computer" or "browser".
    /// </summary>
    public (Result Result, string? Token) Pair(string? code, string? deviceName, DateTime nowUtc, string? kind = null, string? model = null)
    {
        string name;
        string token;
        lock (_gate)
        {
            if (nowUtc < _lockedUntilUtc)
                return (Result.Locked, null);
            string given = (code ?? "").Replace(" ", "");
            if (given.Length != Code.Length || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(given), Encoding.ASCII.GetBytes(Code)))
            {
                if (++_wrong >= MaxWrongTries)
                {
                    _wrong = 0;
                    _lockedUntilUtc = nowUtc + LockTime;
                    Code = NewCode();
                    return (Result.Locked, null);
                }
                return (Result.WrongCode, null);
            }
            _wrong = 0;
            Code = NewCode();
            string k = kind is TvDevice.ComputerKind or TvDevice.BrowserKind ? kind : TvDevice.TvKind;
            name = Unique(Clean(deviceName, k), model);
            token = NewToken();
            _devices.Add(new TvDevice { Id = NewId(), Name = name, Kind = k, TokenHash = Hash(token), PairedUtc = nowUtc, LastSeenUtc = nowUtc });
        }
        _save();
        Paired?.Invoke(name);
        return (Result.Paired, token);
    }

    /// <summary>True when the token belongs to a paired device.</summary>
    public bool IsValid(string? token) => Device(token, null) is not null;

    /// <summary>
    /// The paired device a token belongs to (a copy), or null. With <paramref name="nowUtc"/> it also notes when the
    /// device was last seen, saving master.json when the saved time is more than an hour old.
    /// </summary>
    public TvDevice? Device(string? token, DateTime? nowUtc)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 200)
            return null;
        byte[] hash = Encoding.ASCII.GetBytes(Hash(token));
        TvDevice? copy = null;
        bool save = false;
        lock (_gate)
        {
            TvDevice? found = _devices.FirstOrDefault(d => CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(d.TokenHash), hash));
            if (found is null)
                return null;
            if (nowUtc is { } now && (found.LastSeenUtc is not { } seen || now - seen >= LastSeenSaveEvery))
            {
                found.LastSeenUtc = now;
                save = true;
            }
            copy = new TvDevice { Id = found.Id, Name = found.Name, Kind = found.Kind, TokenHash = found.TokenHash, PairedUtc = found.PairedUtc, LastSeenUtc = found.LastSeenUtc };
        }
        if (save)
            _save();
        return copy;
    }

    /// <summary>Forgets one device (its token stops working at once). False when no device has that id.</summary>
    public bool Remove(string id)
    {
        int removed;
        lock (_gate)
            removed = _devices.RemoveAll(d => d.Id == id);
        if (removed > 0)
            _save();
        return removed > 0;
    }

    /// <summary>Forgets every paired device.</summary>
    public void Forget()
    {
        lock (_gate)
            _devices.Clear();
        _save();
    }

    public static string NewCode() => RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("000000");

    private static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();

    private static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private static string NewId() => Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();

    /// <summary>Names a new device may not take as they are: the server's own name and Windows name.</summary>
    public IReadOnlyList<string> ReservedNames { get; set; } = [];

    /// <summary>
    /// <paramref name="name"/> when no paired device or reserved name has it; else with the device's model added
    /// ("DESKTOP-1 (Laptop X1)"), then a number ("DESKTOP-1 2"). Call inside the lock.
    /// </summary>
    private string Unique(string name, string? model)
    {
        bool Taken(string n) => ReservedNames.Any(r => r.Equals(n, StringComparison.OrdinalIgnoreCase))
                                || _devices.Any(d => d.Name.Equals(n, StringComparison.OrdinalIgnoreCase));
        if (!Taken(name))
            return name;
        string cleanModel = new string((model ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (cleanModel.Length > 0 && !cleanModel.Equals(name, StringComparison.OrdinalIgnoreCase))
        {
            string withModel = $"{name} ({cleanModel})";
            withModel = withModel.Length > 60 ? withModel[..60] : withModel;
            if (!Taken(withModel))
                return withModel;
            name = withModel;
        }
        for (int n = 2; ; n++)
        {
            string numbered = $"{name} {n}";
            if (!Taken(numbered))
                return numbered;
        }
    }

    private static string Clean(string? name, string kind)
    {
        string text = new string((name ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
        string fallback = kind switch { TvDevice.ComputerKind => "Computer", TvDevice.BrowserKind => "Phone or tablet", _ => "TV" };
        return text.Length == 0 ? fallback : text.Length > 40 ? text[..40] : text;
    }
}
