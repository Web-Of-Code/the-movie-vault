using System.Text.Json;
using System.Text.Json.Serialization;

namespace Vault.Core;

/// <summary>Settings stored in Vault\config.json, inside the portable folder.</summary>
public sealed class VaultConfig
{
    public const string TmdbKeyEnvironmentVariable = "TMDB_API_KEY";

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>A TMDB v3 API key, or a v4 read access token (starts with "eyJ"). Either works.</summary>
    public string TmdbApiKey { get; set; } = string.Empty;

    /// <summary>TMDB language for titles and overviews, e.g. "en-US".</summary>
    public string Language { get; set; } = "en-US";

    /// <summary>Preferred audio language (e.g. "en"); the last one picked in the player. Null: the file's default.</summary>
    public string? AudioLanguage { get; set; }

    /// <summary>Preferred subtitle language; the last one picked in the player. Null: subtitles off.</summary>
    public string? SubtitleLanguage { get; set; }

    /// <summary>
    /// The player: "vlc" (default; LibVLC bundled with the app, plays every codec on any PC) or "windows"
    /// (Windows' own media stack, which depends on the codecs installed on the PC).
    /// </summary>
    public string PlaybackEngine { get; set; } = "vlc";

    /// <summary>
    /// Phone as a controller: true once it has been switched on (Phone, on the home top bar), so the small home-network
    /// server starts with the app from then on. False: nothing listens on the network.
    /// </summary>
    public bool PhoneRemote { get; set; }

    /// <summary>The first port the phone remote tries (the next nine are tried if it is taken).</summary>
    public int PhoneRemotePort { get; set; } = 8765;

    /// <summary>The collection the home screen is filtered to ("mcu:xmen"). Null: everything.</summary>
    public string? HomeCollection { get; set; }

    /// <summary>The ordering shelf shown on the home screen ("xmen:release"). Null: each pack's first ordering.</summary>
    public string? HomeOrdering { get; set; }

    /// <summary>
    /// The home screen view the viewer last picked with "View" (before Phase 113). No longer read: the vault opens in
    /// <see cref="VaultLayout.OpensIn"/>. Kept so old config files load and round-trip.
    /// </summary>
    public string? HomeView { get; set; }

    /// <summary>
    /// The owner's shelf layout and opening view ("Customize this vault"). Never null; saved as "layout" only when
    /// something is set.
    /// </summary>
    [JsonIgnore]
    public VaultLayout Layout { get; set; } = new();

    [JsonPropertyName("layout")]
    [JsonInclude]
    private VaultLayout? LayoutJson
    {
        get => Layout.IsEmpty ? null : Layout;
        set => Layout = value ?? new VaultLayout();
    }

    /// <summary>The key from a <see cref="SharedSettings"/> file above the vault, if there is one. Never saved here.</summary>
    [JsonIgnore]
    public string? SharedTmdbKey { get; set; }

    /// <summary>
    /// The key to use: the TMDB_API_KEY environment variable (for development), else this vault's own key,
    /// else the master app's shared key.
    /// </summary>
    [JsonIgnore]
    public string EffectiveTmdbKey =>
        Environment.GetEnvironmentVariable(TmdbKeyEnvironmentVariable) is { Length: > 0 } fromEnvironment
            ? fromEnvironment
            : TmdbApiKey is { Length: > 0 } ? TmdbApiKey : SharedTmdbKey ?? string.Empty;

    /// <summary>
    /// Loads the config, writing a default file first if there is none. The vault root is the folder above the
    /// config's folder; the shared key is looked up from there.
    /// </summary>
    public static VaultConfig LoadOrCreate(string path)
    {
        VaultConfig config;
        if (File.Exists(path))
        {
            config = JsonSerializer.Deserialize<VaultConfig>(File.ReadAllText(path), JsonOptions) ?? new VaultConfig();
        }
        else
        {
            config = new VaultConfig();
            config.Save(path);
        }

        string? root = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(path)));
        if (root is not null)
            config.SharedTmdbKey = SharedSettings.FindTmdbKey(root)?.Key;
        return config;
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        AtomicFile.WriteAllText(path, JsonSerializer.Serialize(this, JsonOptions));
    }
}

/// <summary>
/// Settings shared by every vault of the master app: a vault-shared.json file in any folder above a vault root
/// (for example "D:\The Movie Vault\vault-shared.json" serves every vault in "D:\The Movie Vault").
/// The nearest file wins. Unreadable files are skipped.
/// </summary>
public static class SharedSettings
{
    public const string FileName = "vault-shared.json";

    private sealed class SharedFile
    {
        public string TmdbApiKey { get; set; } = string.Empty;
    }

    /// <summary>The nearest shared TMDB key above <paramref name="vaultRoot"/> and the file it came from, or null.</summary>
    public static (string Key, string Path)? FindTmdbKey(string vaultRoot)
    {
        for (DirectoryInfo? folder = Directory.GetParent(Path.GetFullPath(vaultRoot)); folder is not null; folder = folder.Parent)
        {
            string file = Path.Combine(folder.FullName, FileName);
            if (!File.Exists(file))
                continue;
            try
            {
                if (JsonSerializer.Deserialize<SharedFile>(File.ReadAllText(file), VaultConfig.JsonOptions) is { TmdbApiKey.Length: > 0 } shared)
                    return (shared.TmdbApiKey.Trim(), file);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            {
            }
        }
        return null;
    }
}

public static class AtomicFile
{
    /// <summary>Writes to a temporary file and then renames it, so a crash never leaves a half-written file.</summary>
    public static void WriteAllText(string path, string contents)
    {
        string temp = path + ".tmp";
        File.WriteAllText(temp, contents);
        File.Move(temp, path, overwrite: true);
    }

    public static async Task WriteAllBytesAsync(string path, byte[] bytes, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        string temp = path + ".tmp";
        await File.WriteAllBytesAsync(temp, bytes, cancellationToken);
        File.Move(temp, path, overwrite: true);
    }
}
