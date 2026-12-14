using System.Text.Json;
using System.Text.Json.Serialization;
using Vault.Core;
using Vault.Library;
using Vault.Packs;

namespace Vault.Master;

/// <summary>
/// What the Vault TV app reads from the master, as JSON (docs/tv-api.md). Every URL in the JSON is a path on the
/// master's TV server ("/tv/v1/..."); the app puts its base address in front. Files can only be reached through these
/// URLs, and only files the vault's own catalog lists.
/// </summary>
public static class TvApi
{
    public const int Version = 1;
    public const string Prefix = "/tv/v1";

    /// <summary>Version 2 (Phase 102): everything of version 1, plus snapshots, catalogs and browser playback.</summary>
    public const int Version2 = 2;
    public const string Prefix2 = "/tv/v2";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static string Serialize(object value) => JsonSerializer.Serialize(value, Json);

    // --- URLs --------------------------------------------------------------------------------------

    public static string Escape(string segment) => Uri.EscapeDataString(segment);

    private static string EscapePath(string relative) => string.Join('/', relative.Replace('\\', '/').Split('/').Select(Escape));

    public static string? ArtUrl(string? artRelative) => artRelative is null ? null : $"{Prefix}/art/{EscapePath(artRelative)}";

    /// <summary>
    /// A file's URL. The relative path goes in as an opaque id (base64url, then the file's extension) because it can
    /// start with "../.." (packs whose media sits beside the vault), which players would tidy away.
    /// </summary>
    public static string StreamUrl(string vaultId, string packId, string relativePath) =>
        $"{Prefix}/stream/{Escape(vaultId)}/{Escape(packId)}/{FileId(relativePath)}";

    public static string FileId(string relativePath)
    {
        string normalized = relativePath.Replace('\\', '/');
        string id = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(normalized)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return id + Path.GetExtension(normalized).ToLowerInvariant();
    }

    /// <summary>The relative path inside a file id, or null when it is not one.</summary>
    public static string? RelativePathOf(string fileId)
    {
        int dot = fileId.IndexOf('.');
        string b64 = (dot < 0 ? fileId : fileId[..dot]).Replace('-', '+').Replace('_', '/');
        if (b64.Length == 0 || b64.Length > 2000)
            return null;
        b64 = b64.PadRight(b64.Length + (4 - b64.Length % 4) % 4, '=');
        try
        {
            return System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(b64));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// The playback plan for a file as JSON. Direct: the file's own URL (seek with ranges). Remux or transcode: a
    /// converted stream; the TV adds "&amp;start=&lt;seconds&gt;" to start (or seek) at a time, and asks for a new plan with
    /// "?a=&lt;index&gt;" to switch audio track.
    /// </summary>
    /// <remarks>
    /// With <paramref name="hls"/> (a browser's caps say "hls") a converted stream's URL starts an HLS session instead
    /// (<c>/tv/v2/hls/...</c>, answered with the playlist's URL), and <c>hls</c> is true. Text subtitle tracks are listed
    /// with their WebVTT URL. File (phase 128): <c>/tv/v2/file/...</c>, asked until it answers with the finished MP4's
    /// URL, which is played and seeked like a direct file.
    /// </remarks>
    public static object PlanJson(string vaultId, string packId, string fileId, TvPlan plan, bool hls = false)
    {
        string url;
        string where = $"{Escape(vaultId)}/{Escape(packId)}/{fileId}";
        bool converted = plan.Mode is TvPlayMode.Remux or TvPlayMode.Transcode;
        if (plan.Mode == TvPlayMode.Direct)
        {
            url = $"{Prefix}/stream/{where}";
        }
        else if (plan.Mode == TvPlayMode.File)
        {
            bool copyAudio = plan.Audio.FirstOrDefault(t => t.Index == plan.AudioIndex) is { Playable: true };
            url = $"{Prefix2}/file/{where}?a={plan.AudioIndex}" + (copyAudio ? "&ac=copy" : "");
        }
        else
        {
            bool copyAudio = plan.Mode == TvPlayMode.Remux && plan.Audio.FirstOrDefault(t => t.Index == plan.AudioIndex) is { Playable: true };
            url = (hls ? $"{Prefix2}/hls/{where}" : $"{Prefix}/remux/{where}") + $"?a={plan.AudioIndex}" +
                  (plan.Mode == TvPlayMode.Transcode ? "&v=h264" : "&v=copy") + (copyAudio ? "&ac=copy" : "") +
                  (plan.MaxKbps > 0 ? $"&kbps={plan.MaxKbps}" : "");
        }
        return new
        {
            Mode = plan.Mode.ToString().ToLowerInvariant(),
            plan.Reason,
            Url = url,
            Hls = hls && converted ? true : (bool?)null,
            Seekable = plan.Mode is TvPlayMode.Direct or TvPlayMode.File,
            plan.DurationMs,
            plan.AudioIndex,
            Audio = plan.Audio.Select(t => new { t.Index, t.Label, t.Codec, t.Playable }),
            Subtitles = plan.Subtitles is { Count: > 0 } subs
                ? subs.Select(s => new { s.Index, s.Label, s.Language, Url = $"{Prefix2}/subs/{where}?s={s.Index}" })
                : null,
        };
    }

    public static string ImageUrl(string vaultId, string packId, string entryId, string kind) =>
        $"{Prefix}/image/{Escape(vaultId)}/{Escape(packId)}/{Escape(entryId)}/{kind}";

    // --- JSON documents ------------------------------------------------------------------------------

    public static object Info(string name, bool paired, string id = "") =>
        new { App = "vault-master", Api = Version, Apis = new[] { Version, Version2 }, Name = name, Id = id, Paired = paired };

    public static object Vaults(MasterLibrary master) => master.Vaults.Select(v => new
    {
        v.Id,
        v.Name,
        v.Online,
        v.ReadOnly,
        v.Snapshot.Accent,
        Backdrop = ArtUrl(v.Snapshot.Backdrop),
        TitleCount = v.Snapshot.Titles.Count(t => t.InVault),
        Packs = v.Snapshot.Packs.Select(p => new { p.Id, p.Name }),
    }).ToList();

    /// <summary>Every title of a vault (from its saved catalog, so it also works while the drive is unplugged).</summary>
    public static object? Titles(MasterLibrary master, string vaultId)
    {
        if (Find(master, vaultId) is not { } vault)
            return null;
        return vault.Snapshot.Titles.Select(t => new
        {
            Pack = t.PackId,
            Entry = t.EntryId,
            t.Title,
            t.Year,
            Kind = Kind(t.Kind),
            t.Era,
            t.Genres,
            Poster = ArtUrl(t.Poster),
            t.InVault,
        }).ToList();
    }

    /// <summary>One title with its files (an online vault only; null when the vault or title is unknown or offline).</summary>
    public static object? Title(MasterLibrary master, string vaultId, string packId, string entryId)
    {
        if (Find(master, vaultId) is not { Online: true, Catalog: { } catalog } vault || catalog.Find(packId, entryId) is not { } card)
            return null;
        return TitleJson(vault.Id, card);
    }

    private static object TitleJson(string id, TitleCard card) =>
        new
        {
            Vault = id,
            Pack = card.PackId,
            Entry = card.EntryId,
            card.Title,
            card.Year,
            Kind = Kind(card.Kind),
            card.Tagline,
            card.Overview,
            card.RuntimeMinutes,
            card.Certification,
            card.Rating,
            card.Genres,
            Poster = card.PosterPath is null ? null : ImageUrl(id, card.PackId, card.EntryId, "poster"),
            Backdrop = card.BackdropPath is null ? null : ImageUrl(id, card.PackId, card.EntryId, "backdrop"),
            Logo = card.LogoPath is null ? null : ImageUrl(id, card.PackId, card.EntryId, "logo"),
            Versions = card.Versions.Select(v => new
            {
                v.Label,
                File = StreamUrl(id, card.PackId, v.RelativePath),
                Progress = Progress(v.Progress),
            }),
            Seasons = card.Seasons.Select(s => new
            {
                s.Number,
                s.Name,
                Episodes = s.Episodes.Select(e => new
                {
                    e.Season,
                    e.Number,
                    e.Code,
                    e.Title,
                    e.Overview,
                    e.RuntimeMinutes,
                    File = e.RelativePath is null ? null : StreamUrl(id, card.PackId, e.RelativePath),
                    Progress = Progress(e.Progress),
                    Parts = e.Parts.Count == 0 ? null : e.Parts.Select(p => new
                    {
                        p.Number,
                        File = StreamUrl(id, card.PackId, p.RelativePath),
                        Progress = Progress(p.Progress),
                    }),
                }),
            }),
        };

    // --- version 2: what the master in client mode needs ------------------------------------------------

    /// <summary>
    /// A vault's saved snapshot (Master\vaults\&lt;id&gt;.json), the same one the master builds its hub tiles, eras and
    /// search from, with whether the vault is online now. Art paths in it are relative to <c>artBase</c>.
    /// </summary>
    public static object? Snapshot(MasterLibrary master, string vaultId)
    {
        if (Find(master, vaultId) is not { } vault)
            return null;
        return new { ArtBase = $"{Prefix}/art/", vault.Online, vault.ReadOnly, Snapshot = vault.Snapshot };
    }

    /// <summary>
    /// The URL of one of a title's images (poster, backdrop, logo, a season's poster, an episode's still) for clients:
    /// the image's path relative to the vault folder, as an opaque id like a file's.
    /// </summary>
    public static string TitleImageUrl(string vaultId, string packId, string entryId, VaultPaths vault, string fullPath) =>
        $"{Prefix2}/img/{Escape(vaultId)}/{Escape(packId)}/{Escape(entryId)}/{FileId(Path.GetRelativePath(vault.Root, fullPath))}";

    /// <summary>The full path of a title image a client may fetch (one the title's card names), or null.</summary>
    /// <remarks>
    /// With <paramref name="width"/> 420 or 1920 the vault app's small copy (<c>sized\&lt;name&gt;-&lt;width&gt;.jpg</c>
    /// beside the image) when it has made one and it is up to date, else the image itself.
    /// </remarks>
    public static string? TitleImagePath(MasterLibrary master, string vaultId, string packId, string entryId, string imageId, int? width = null)
    {
        if (Find(master, vaultId) is not { Online: true, Catalog: { } catalog, Paths: { } paths } || catalog.Find(packId, entryId) is not { } card
            || RelativePathOf(imageId) is not { } wanted)
            return null;
        string? image = CatalogWire.ImagesOf(card).FirstOrDefault(p => Same(Path.GetRelativePath(paths.Root, p), wanted));
        if (image is null || width is not (CatalogWire.PosterWidth or CatalogWire.BackdropWidth))
            return image;
        string sized = Path.Combine(Path.GetDirectoryName(image)!, "sized", $"{Path.GetFileNameWithoutExtension(image)}-{width}.jpg");
        try
        {
            return File.Exists(sized) && File.GetLastWriteTimeUtc(sized) >= File.GetLastWriteTimeUtc(image) ? sized : image;
        }
        catch (IOException)
        {
            return image;
        }
    }

    /// <summary>Reads a JSON answer of this API (camelCase, enums as names).</summary>
    public static T? Deserialize<T>(string json) => JsonSerializer.Deserialize<T>(json, ReadJson);

    private static readonly JsonSerializerOptions ReadJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    /// <summary>Continue Watching from every vault, most recent first. Files and positions only for online vaults.</summary>
    public static object Continue(MasterLibrary master) => master.ContinueWatching().Select(c =>
    {
        string? file = null;
        long? positionMs = null;
        if (c.Vault is { Online: true, Catalog: { } catalog } && c.Item.RelativePath is { } relative)
        {
            if (FindFile(catalog, c.Item.PackId, relative) is { } found)
            {
                file = StreamUrl(c.Vault.Id, c.Item.PackId, relative);
                positionMs = found.Progress?.PositionMs;
            }
        }
        return new
        {
            Vault = c.Vault.Id,
            Pack = c.Item.PackId,
            Entry = c.Item.EntryId,
            c.Item.Title,
            c.Item.Subtitle,
            c.Item.Progress,
            File = file,
            PositionMs = positionMs,
            Poster = ArtUrl(c.Item.Poster),
            c.Item.UpdatedUtc,
        };
    }).ToList();

    // --- files ---------------------------------------------------------------------------------------

    /// <summary>
    /// A playable file the catalog lists (a film version, an episode or one of its parts): its full path, its path
    /// relative to the pack as the catalog spells it (the key progress is saved under), and its progress.
    /// </summary>
    public sealed record CatalogFile(string FullPath, string RelativePath, WatchProgress? Progress);

    public static CatalogFile? FindFile(Catalog catalog, string packId, string relativePath)
    {
        string wanted = relativePath.Replace('\\', '/');
        foreach (TitleCard card in catalog.Titles)
        {
            if (card.PackId != packId)
                continue;
            foreach (FilmVersion v in card.Versions)
            {
                if (Same(v.RelativePath, wanted))
                    return new CatalogFile(v.FullPath, v.RelativePath, v.Progress);
            }
            foreach (EpisodeInfo e in card.Seasons.SelectMany(s => s.Episodes))
            {
                foreach (EpisodePart p in e.Parts)
                {
                    if (Same(p.RelativePath, wanted))
                        return new CatalogFile(p.FullPath, p.RelativePath, p.Progress);
                }
                if (e.RelativePath is { } rel && e.FullPath is { } full && Same(rel, wanted))
                    return new CatalogFile(full, rel, e.Progress);
            }
        }
        return null;
    }

    /// <summary>The full path of a file the TV may stream, or null.</summary>
    public static string? StreamPath(MasterLibrary master, string vaultId, string packId, string relativePath) =>
        Find(master, vaultId) is { Online: true, Catalog: { } catalog } ? FindFile(catalog, packId, relativePath)?.FullPath : null;

    /// <summary>A title's poster, backdrop or logo on the vault's drive (the 420/1920-pixel copy when there is one).</summary>
    public static string? ImagePath(MasterLibrary master, string vaultId, string packId, string entryId, string kind)
    {
        if (Find(master, vaultId) is not { Online: true, Catalog: { } catalog } || catalog.Find(packId, entryId) is not { } card)
            return null;
        (string? path, string? sized) = kind switch
        {
            "poster" => (card.PosterPath, "poster-420.jpg"),
            "backdrop" => (card.BackdropPath, "backdrop-1920.jpg"),
            "logo" => (card.LogoPath, null),
            _ => (null, null),
        };
        if (path is null)
            return null;
        if (sized is not null && Path.Combine(Path.GetDirectoryName(path)!, "sized", sized) is var small && File.Exists(small))
            return small;
        return path;
    }

    /// <summary>A file in the master's art folder (never outside it), or null.</summary>
    public static string? ArtFile(MasterPaths paths, string artRelative)
    {
        if (artRelative.Length == 0 || artRelative.Contains(':') || artRelative.Contains('\0'))
            return null;
        string full = paths.ArtPath(artRelative);
        string root = Path.GetFullPath(paths.ArtDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return full.StartsWith(root, StringComparison.OrdinalIgnoreCase) && File.Exists(full) ? full : null;
    }

    public static string ContentType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".mkv" => "video/x-matroska",
        ".mp4" or ".m4v" => "video/mp4",
        ".avi" => "video/x-msvideo",
        ".webm" => "video/webm",
        ".ts" or ".m2ts" => "video/mp2t",
        ".mov" => "video/quicktime",
        ".wmv" => "video/x-ms-wmv",
        ".mpg" or ".mpeg" => "video/mpeg",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".png" => "image/png",
        ".webp" => "image/webp",
        ".m4s" => "video/iso.segment",
        _ => "application/octet-stream",
    };

    private static MasterVault? Find(MasterLibrary master, string vaultId) =>
        master.Vaults.FirstOrDefault(v => v.Id.Equals(vaultId, StringComparison.OrdinalIgnoreCase));

    private static bool Same(string relative, string wanted) => relative.Replace('\\', '/').Equals(wanted, StringComparison.OrdinalIgnoreCase);

    private static string Kind(PackEntryKind kind) => kind.ToString().ToLowerInvariant();

    private static object? Progress(WatchProgress? p) =>
        p is null ? null : new { p.PositionMs, p.DurationMs, p.Watched };
}
