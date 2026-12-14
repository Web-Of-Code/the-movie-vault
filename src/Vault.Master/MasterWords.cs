namespace Vault.Master;

/// <summary>
/// What the hub, search and toasts say about where vaults are, for a master that holds its vaults (drives) and for a
/// client (phase 104: "From Vault PC", "Vault PC is off", "its drive is unplugged on Vault PC").
/// </summary>
public static class MasterWords
{
    /// <summary>The server's name for a client ("Vault PC"), else null.</summary>
    public static string? ServerName(MasterLibrary master) =>
        master.Settings.Server is { } server && master.IsClient ? (server.Name.Length > 0 ? server.Name : server.Address) : null;

    /// <summary>The hub's top bar: drives and vaults, or the server and its vaults.</summary>
    public static string Status(MasterLibrary master, bool refreshing)
    {
        int online = master.Vaults.Count(v => v.Online), offline = master.Vaults.Count - online;
        string counts = $"{online} {(online == 1 ? "vault" : "vaults")} online" + (offline > 0 ? $" · {offline} offline" : "");
        if (ServerName(master) is { } server)
        {
            if (master.Remote is { Unpaired: true })
                return $"{server} no longer knows this computer · pair again";
            if (refreshing)
                return $"Asking {server}…";
            return master.Remote is { Reachable: true } ? $"From {server} · {counts}" : $"{server} is off · showing its saved catalog";
        }
        int drives = master.Vaults.Where(v => v.Online).Select(v => v.Snapshot.DriveLetter).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        string text = $"{drives} {(drives == 1 ? "drive" : "drives")} · {online} online" + (offline > 0 ? $" · {offline} offline" : "");
        return refreshing ? "Looking for your drives…  ·  " + text : text;
    }

    /// <summary>Where a vault is, for the hub's eyebrow and the wing curtain: "G: DRIVE" or "FROM VAULT PC".</summary>
    public static string Where(MasterLibrary master, MasterVault vault) =>
        ServerName(master) is { } server ? $"FROM {server.ToUpperInvariant()}"
        : vault.Snapshot.DriveLetter.Length > 0 ? $"{vault.Snapshot.DriveLetter.TrimEnd(':')}: DRIVE" : "DRIVE";

    /// <summary>The hub's button on an offline vault: "PLUG IN G: DRIVE TO OPEN", "VAULT PC IS OFF", "UNPLUGGED ON VAULT PC".</summary>
    public static string OfflineButton(MasterLibrary master, MasterVault vault)
    {
        if (ServerName(master) is { } server)
            return (master.Remote is { Reachable: true } ? $"Unplugged on {server}" : $"{server} is off").ToUpperInvariant();
        return $"PLUG IN {Where(master, vault)} TO OPEN";
    }

    /// <summary>Why an offline vault cannot open, as a sentence for a toast.</summary>
    public static string Offline(MasterLibrary master, MasterVault vault, string? title = null)
    {
        string what = title is null ? $"{vault.Name} is" : $"{title} is on {vault.Name}, which is";
        if (ServerName(master) is { } server)
            return master.Remote is { Reachable: true }
                ? $"{what} offline: its drive is unplugged on {server}."
                : $"{what} on {server}, which is off. Turn it on to watch.";
        string drive = vault.Snapshot.DriveLetter is { Length: > 0 } letter ? $" ({letter})" : "";
        return $"{what} offline. Plug in its drive{drive} to {(title is null ? "open it" : "watch")}.";
    }

    /// <summary>The hub with no vaults: a title and a line.</summary>
    public static (string Title, string Detail) Empty(MasterLibrary master, bool refreshing)
    {
        if (ServerName(master) is { } server)
            return refreshing
                ? ($"ASKING {server.ToUpperInvariant()}", $"Getting the vaults from {server}.")
                : ($"NO VAULTS ON {server.ToUpperInvariant()}", master.Remote is { Reachable: true }
                    ? $"{server} has no vaults yet. Plug a drive with a vault into it."
                    : $"{server} is off or not on this network. Turn it on, or check this computer is on the same network.");
        return (refreshing ? "LOOKING FOR VAULTS" : "PLUG IN A DRIVE",
            "Vaults are found on every drive by their vault-id.json. Plug in a drive with a vault on it.");
    }
}
