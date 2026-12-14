using System.Globalization;
using Vault.Packs;

namespace Vault.Library;

/// <summary>What to play: one file of a title, from a position.</summary>
public sealed record PlayRequest(
    string PackId,
    string EntryId,
    string RelativePath,
    string FullPath,
    long StartMs,
    string Title,
    string? Subtitle,
    int? Season = null,
    int? Episode = null,
    int? Part = null)
{
    public static PlayRequest ForFilm(TitleCard card, FilmVersion version, long startMs) =>
        new(card.PackId, card.EntryId, version.RelativePath, version.FullPath, startMs, card.Title,
            card.Versions.Count > 1 ? version.Label : card.Year?.ToString());

    public static PlayRequest ForEpisode(TitleCard card, EpisodeInfo episode, long startMs) =>
        ForPart(card, episode, episode.Parts.FirstOrDefault(p => p.RelativePath == episode.RelativePath), startMs);

    /// <summary>One part of an episode split over several files (null part: the episode's own file).</summary>
    public static PlayRequest ForPart(TitleCard card, EpisodeInfo episode, EpisodePart? part, long startMs) =>
        new(card.PackId, card.EntryId, part?.RelativePath ?? episode.RelativePath!, part?.FullPath ?? episode.FullPath!, startMs,
            card.Title,
            $"{episode.Code}  ·  {episode.Title}" + (part is null ? "" : $"  ·  Part {part.Number} of {episode.Parts.Count}"),
            episode.Season, episode.Number, part?.Number);
}

public static class PlaybackPlanner
{
    /// <summary>Seconds before the end at which a start position counts as "finished": start from the beginning instead.</summary>
    public const double FinishedFraction = 0.95;

    /// <summary>
    /// The next episode in the vault after the one in <paramref name="current"/> (crossing into the next season),
    /// or null for films and for the last episode.
    /// </summary>
    public static PlayRequest? Next(Catalog catalog, PlayRequest current)
    {
        if (current.Season is null || current.Episode is null)
            return null;
        if (catalog.Find(current.PackId, current.EntryId) is not { Kind: PackEntryKind.Series } show)
            return null;

        // The next part of the same episode comes first.
        EpisodeInfo? same = show.Seasons.FirstOrDefault(s => s.Number == current.Season)?.Episodes
            .FirstOrDefault(e => e.Number == current.Episode);
        if (same is { Parts.Count: > 1 })
        {
            int index = same.Parts.ToList().FindIndex(p => p.RelativePath == current.RelativePath);
            if (index >= 0 && index < same.Parts.Count - 1)
                return PlayRequest.ForPart(show, same, same.Parts[index + 1], 0);
        }

        EpisodeInfo? next = show.Seasons
            .Where(s => s.Number > 0)
            .OrderBy(s => s.Number)
            .SelectMany(s => s.Episodes.OrderBy(e => e.Number))
            .Where(e => e.InVault)
            .FirstOrDefault(e => e.Season > current.Season || (e.Season == current.Season && e.Number > current.Episode));
        if (next is null)
            return null;
        long start = next.Progress is { InProgress: true } p ? p.PositionMs : 0;
        return PlayRequest.ForEpisode(show, next, start);
    }

    /// <summary>True when <paramref name="next"/> is the following part of the episode in <paramref name="current"/>.</summary>
    public static bool IsNextPart(PlayRequest current, PlayRequest next) =>
        next.Part is > 1 && next.EntryId == current.EntryId && next.PackId == current.PackId
        && next.Season == current.Season && next.Episode == current.Episode;

    /// <summary>Where to start: the saved position, unless it is almost at the end (then from the start).</summary>
    public static long StartPosition(long savedMs, long durationMs) =>
        durationMs > 0 && savedMs >= durationMs * FinishedFraction ? 0 : Math.Max(0, savedMs);

    /// <summary>A seek target clamped to the file.</summary>
    public static long Seek(long positionMs, long deltaMs, long durationMs) =>
        Math.Clamp(positionMs + deltaMs, 0, Math.Max(0, durationMs - 1000));

    /// <summary>The position under a point on the seek bar: <paramref name="x"/> pixels into a bar <paramref name="width"/> wide.</summary>
    public static long PositionAt(double x, double width, long durationMs) =>
        width <= 0 || durationMs <= 0 ? 0 : Seek(0, (long)(Math.Clamp(x / width, 0, 1) * durationMs), durationMs);

    /// <summary>"1:02:03" or "2:03".</summary>
    public static string Clock(long ms)
    {
        var t = TimeSpan.FromMilliseconds(Math.Max(0, ms));
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";
    }
}

/// <summary>Language codes in files are "en", "eng", "en-US" or a name. These compare and display them.</summary>
public static class Languages
{
    /// <summary>A comparison key: the two-letter ISO code when known, else the lower-cased input.</summary>
    public static string Key(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
            return "";
        string trimmed = code.Trim();
        // A player's track label such as "Track 1 - [Italian]" names the language in brackets.
        if (System.Text.RegularExpressions.Regex.Match(trimmed, @"\[([^\]]+)\]\s*$") is { Success: true } bracket)
            trimmed = bracket.Groups[1].Value.Trim();
        if (trimmed.Equals("und", StringComparison.OrdinalIgnoreCase))
            return "";
        CultureInfo? culture = Find(trimmed);
        return culture?.TwoLetterISOLanguageName ?? trimmed.ToLowerInvariant();
    }

    public static bool Same(string? a, string? b) => Key(a) is { Length: > 0 } ka && ka == Key(b);

    /// <summary>
    /// The audio language to start a file in: the pack's own (a pack that always starts in one language), else the
    /// last one picked in the player.
    /// </summary>
    public static string? StartLanguage(string? packLanguage, string? remembered) =>
        Key(packLanguage) is { Length: > 0 } ? packLanguage : remembered;

    /// <summary>
    /// The subtitle language to start a file with, null for off: the pack's own ("off" or a code), else the last one
    /// picked in the player (null when subtitles were turned off).
    /// </summary>
    public static string? StartSubtitles(string? packSubtitles, string? remembered) => packSubtitles switch
    {
        "off" => null,
        { } code when Key(code).Length > 0 => code,
        _ => remembered,
    };

    /// <summary>The subtitle track to show for a start language (null: off): its track if the file has one, else -1.</summary>
    public static int StartingSubtitle(IReadOnlyList<(int Index, string? Language)> tracks, string? language) =>
        language is { } wanted && tracks.FirstOrDefault(t => Same(t.Language, wanted)) is { Language: not null } match ? match.Index : -1;

    /// <summary>Two-letter codes to start audio on, best first: the remembered language, then the vault's ("en-US").</summary>
    public static IReadOnlyList<string> Preferred(string? remembered, string? vaultLanguage) =>
        new[] { remembered, vaultLanguage }.Select(Key).Where(k => k.Length == 2).Distinct().ToList();

    /// <summary>
    /// The audio track to start on: the remembered language if the file has it; else, when the file's default track is
    /// in another language, a track in the viewer's own language (some releases default to a dub, such as Italian
    /// ahead of English); else null, keeping the file's default.
    /// </summary>
    public static int? StartingAudio(IReadOnlyList<(int Index, string? Language)> tracks, int selected, string? remembered, string viewerLanguage)
    {
        if (remembered is { Length: > 0 } && tracks.FirstOrDefault(t => Same(t.Language, remembered)) is { Language: not null } wanted)
            return wanted.Index;
        // Before the player has picked a track (selected is -1), the file's first track is the one it will play.
        string? current = (tracks.Any(t => t.Index == selected) ? tracks.First(t => t.Index == selected) : tracks.FirstOrDefault()).Language;
        if (Key(current) is { Length: > 0 } && !Same(current, viewerLanguage)
            && tracks.FirstOrDefault(t => Same(t.Language, viewerLanguage)) is { Language: not null } own)
            return own.Index;
        return null;
    }

    /// <summary>"English", "Spanish"… or the code itself when unknown; "Unknown" when empty.</summary>
    public static string Display(string? code)
    {
        if (string.IsNullOrWhiteSpace(code) || code.Equals("und", StringComparison.OrdinalIgnoreCase))
            return "Unknown";
        CultureInfo? culture = Find(code.Trim());
        if (culture is null)
            return code;
        return culture.IsNeutralCulture ? culture.EnglishName : culture.Parent.EnglishName;
    }

    // ISO 639-2/B codes (common in MKV files) that differ from the /T codes .NET knows.
    private static readonly Dictionary<string, string> Bibliographic = new(StringComparer.OrdinalIgnoreCase)
    {
        ["fre"] = "fra", ["ger"] = "deu", ["chi"] = "zho", ["cze"] = "ces", ["dut"] = "nld", ["gre"] = "ell",
        ["per"] = "fas", ["rum"] = "ron", ["slo"] = "slk", ["ice"] = "isl", ["arm"] = "hye", ["baq"] = "eus",
        ["bur"] = "mya", ["geo"] = "kat", ["mac"] = "mkd", ["mao"] = "mri", ["may"] = "msa", ["tib"] = "bod",
        ["wel"] = "cym", ["alb"] = "sqi",
    };

    private static CultureInfo? Find(string code)
    {
        if (Bibliographic.TryGetValue(code, out string? terminology))
            code = terminology;
        if (code.Length == 2 || code.Contains('-'))
        {
            try
            {
                var culture = CultureInfo.GetCultureInfo(code);
                if (culture.Name.Length > 0 && !culture.EnglishName.StartsWith("Unknown", StringComparison.Ordinal))
                    return culture;
            }
            catch (CultureNotFoundException)
            {
            }
        }
        // Three-letter codes (ISO 639-2) and names: look them up among neutral cultures.
        return CultureInfo.GetCultures(CultureTypes.NeutralCultures).FirstOrDefault(c =>
            c.Name.Length > 0 &&
            (c.ThreeLetterISOLanguageName.Equals(code, StringComparison.OrdinalIgnoreCase)
             || c.EnglishName.Equals(code, StringComparison.OrdinalIgnoreCase)));
    }
}
