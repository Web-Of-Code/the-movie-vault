using System.Text.RegularExpressions;

namespace Vault.Core;

/// <summary>What a media file's name and folders say about it.</summary>
public sealed record ParsedName(
    string Title,
    int? Year,
    int? Season,
    int? Episode,
    int? EpisodeEnd,
    string? Edition)
{
    public bool IsEpisode => Episode is not null;

    /// <summary>
    /// For an episode named by its folder, the show name the file name itself gives (the text before SxxEyy),
    /// tried when the folder name does not match.
    /// </summary>
    public string? FileTitle { get; init; }

    /// <summary>The episode's own title in the file name ("The.Blues.S01E02.The.Soul.Of.A.Man" → "The Soul Of A Man"), if any.</summary>
    public string? EpisodeTitle { get; init; }

    /// <summary>
    /// Part number when one episode is split over several files ("The.Eighties.S01E01.Part1.mp4" → 1); null otherwise.
    /// </summary>
    public int? Part { get; init; }

    /// <summary>
    /// An extra episode that shares a number with the one before it, marked by a trailing "E"
    /// ("Kitchen Nightmares USA S04E03E - Revisited No. 4.avi"). Never a part of that episode.
    /// </summary>
    public bool Extra { get; init; }

    /// <summary>The key a pack's <c>episodeMap</c> uses for this file ("s04e03", "s04e03e"); null for a film.</summary>
    public string? EpisodeKey => IsEpisode ? $"s{Season ?? 0:00}e{Episode:00}{(Extra ? "e" : "")}" : null;
}

/// <summary>
/// Reads titles, years, seasons, episodes and editions from file and folder names. Understands Plex-style names
/// ("X-Men (2000).mkv", "X-Men '97/Season 01/X-Men '97 - S01E01.mkv", "Movie (2014) {edition-Rogue Cut}.mkv")
/// and common release names ("X2.2003.1080p.BluRay.x264.mkv").
/// </summary>
public static partial class FilenameParser
{
    public static readonly IReadOnlySet<string> VideoExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".mkv", ".mp4", ".m4v", ".avi", ".mov", ".wmv", ".ts", ".m2ts", ".webm", ".mpg", ".mpeg",
    };

    public static bool IsVideo(string path) => VideoExtensions.Contains(Path.GetExtension(path));

    /// <summary>Parses a path relative to a media folder (Films or Series), using '/' or '\' separators.</summary>
    public static ParsedName Parse(string relativePath)
    {
        string[] segments = relativePath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        string fileName = StripImdbLinks(Path.GetFileNameWithoutExtension(segments[^1]));
        string[] folders = segments[..^1].Select(StripImdbLinks).Where(f => f.Length > 0).ToArray();

        string? edition = null;
        Match editionMatch = EditionTag().Match(fileName);
        if (editionMatch.Success)
        {
            edition = editionMatch.Groups[1].Value.Trim();
            fileName = fileName.Remove(editionMatch.Index, editionMatch.Length);
        }

        if (TryParseEpisode(fileName, folders, out ParsedName? episode))
            return WithPart(episode!) with { Edition = edition };

        ParsedName film = ParseFilm(fileName);
        if (film.Year is null && folders.Length > 0)
        {
            // "X-Men (2000)/movie.mkv": the folder carries the title and year.
            ParsedName fromFolder = ParseFilm(folders[^1]);
            if (fromFolder.Year is not null)
                film = fromFolder;
        }
        return film with { Edition = edition };
    }

    private static bool TryParseEpisode(string fileName, string[] folders, out ParsedName? parsed)
    {
        parsed = null;
        int? folderSeason = null;
        foreach (string folder in folders)
        {
            Match seasonFolder = SeasonFolder().Match(folder);
            if (seasonFolder.Success)
                folderSeason = int.Parse(seasonFolder.Groups[1].Value);
            else if (folder.Equals("Specials", StringComparison.OrdinalIgnoreCase))
                folderSeason = 0;
        }

        // The show is named by the first folder that is not a season folder, else by the text before SxxEyy.
        // Season markers on a show folder ("Ironheart - Season 1", "Ms.Marvel.S01", "Daredevil (2015) S01-S03") are dropped.
        string? showFolder = folders.FirstOrDefault(f => !SeasonFolder().IsMatch(f) && !f.Equals("Specials", StringComparison.OrdinalIgnoreCase));
        if (showFolder is not null)
        {
            showFolder = StripSeasonMarker(showFolder);
            if (showFolder.Length == 0)
                showFolder = null;
        }

        Match sxe = SeasonEpisode().Match(fileName);
        if (sxe.Success)
        {
            int season = int.Parse(sxe.Groups["s"].Value);
            int episode = int.Parse(sxe.Groups["e"].Value);
            int? end = sxe.Groups["e2"].Success ? int.Parse(sxe.Groups["e2"].Value) : null;
            string before = CleanTitle(fileName[..sxe.Index]);
            string title = showFolder is not null ? StripYear(showFolder) : before;
            if (string.IsNullOrEmpty(title))
                title = before;
            parsed = new ParsedName(title, null, season, episode, end, null)
            {
                FileTitle = before.Length > 0 && !before.Equals(title, StringComparison.OrdinalIgnoreCase) ? before : null,
                EpisodeTitle = EpisodeTitleFrom(fileName[(sxe.Index + sxe.Length)..]),
                Extra = sxe.Groups["x"].Success,
            };
            return true;
        }

        // "Jazz - A Film By Ken Burns/01 Gumbo—Beginnings.avi": a numbered file in a show folder with no year is season 1.
        // A folder with a year ("Film (2000)") is a film's folder, so its numbered files stay films, and so is a file
        // named like its folder ("10 Things I Hate About You/10.Things.I.Hate.About.You.mkv"), and so is a file that ends
        // in a year in brackets, the usual film name, in a genre folder ("Comedy/10 Things I Hate About You (1999).mp4").
        if (folderSeason is null && showFolder is not null && !Year().IsMatch(showFolder) && !FilmYearAtEnd().IsMatch(fileName)
            && !TitleText.Normalize(fileName).StartsWith(TitleText.Normalize(showFolder), StringComparison.Ordinal))
        {
            Match numbered = NumberedEpisode().Match(fileName);
            if (numbered.Success)
            {
                parsed = new ParsedName(showFolder, null, 1, int.Parse(numbered.Groups[1].Value), null, null)
                {
                    EpisodeTitle = EpisodeTitleFrom(fileName[numbered.Length..]),
                };
                return true;
            }
        }

        // "Planet Earth 2006/Planet Earth E01.mp4", "Attenborough's Life in Colour 2021/E01.Seeing.in.Colour.mkv": an
        // episode marked with "E" and no season, named by its show folder (which may carry the show's year), is season 1.
        // Only when the text before the marker is empty or is the show's own name, so films are never taken for episodes.
        if (folderSeason is null && showFolder is not null)
        {
            Match marked = MarkedEpisode().Match(fileName);
            string show = StripYear(showFolder);
            if (marked.Success && show.Length > 0)
            {
                string before = CleanTitle(fileName[..marked.Groups["m"].Index]);
                if (before.Length == 0 || TitleText.Normalize(before) == TitleText.Normalize(show))
                {
                    parsed = new ParsedName(show, null, 1, int.Parse(marked.Groups["e"].Value), null, null)
                    {
                        EpisodeTitle = EpisodeTitleFrom(fileName[(marked.Groups["e"].Index + marked.Groups["e"].Length)..]),
                    };
                    return true;
                }
            }
        }

        // "Dragon Ball Z (1989)/Dragon Ball Z 101 The Legendary Super Saiyan.mkv": the show's own name, then a two- or
        // three-digit episode number counted from the first episode with no season, is season 1. Only when the text
        // before the number is the show folder's name, so a film in its own folder ("Rocky (1976)/Rocky 2.mkv") stays a film.
        if (folderSeason is null && showFolder is not null && !FilmYearAtEnd().IsMatch(fileName))
        {
            Match named = NamedNumberedEpisode().Match(fileName);
            string show = StripYear(showFolder);
            if (named.Success && show.Length > 0
                && TitleText.Normalize(CleanTitle(named.Groups["before"].Value)) == TitleText.Normalize(show))
            {
                parsed = new ParsedName(show, null, 1, int.Parse(named.Groups["e"].Value), null, null)
                {
                    EpisodeTitle = EpisodeTitleFrom(fileName[(named.Groups["e"].Index + named.Groups["e"].Length)..]),
                };
                return true;
            }
        }

        if (folderSeason is not null)
        {
            Match bare = BareEpisode().Match(fileName);
            if (bare.Success)
            {
                int episode = int.Parse(bare.Groups[1].Value);
                parsed = new ParsedName(showFolder is not null ? StripYear(showFolder) : string.Empty, null, folderSeason, episode, null, null)
                {
                    EpisodeTitle = EpisodeTitleFrom(fileName[bare.Length..]),
                };
                return true;
            }
        }
        return false;
    }

    private static ParsedName ParseFilm(string name)
    {
        // The last year in the name wins, so "Blade Runner 2049 (2017)" keeps 2049 in the title.
        Match? yearMatch = null;
        foreach (Match m in Year().Matches(name))
        {
            if (m.Index > 0)
                yearMatch = m;
        }

        if (yearMatch is not null)
        {
            string title = CleanTitle(name[..yearMatch.Index]);
            return new ParsedName(title, int.Parse(yearMatch.Groups[1].Value), null, null, null, null);
        }

        // "American.The.Bill.Hicks.Story2009": a year stuck to the last word, at the very end only.
        Match glued = GluedYear().Match(name);
        if (glued.Success)
            return new ParsedName(CleanTitle(name[..glued.Groups[1].Index]), int.Parse(glued.Groups[1].Value), null, null, null, null);

        Match junk = ReleaseJunk().Match(name);
        string cut = junk.Success && junk.Index > 0 ? name[..junk.Index] : name;
        return new ParsedName(CleanTitle(cut), null, null, null, null, null);
    }

    /// <summary>An episode title that is only a part marker ("Part1", "Part 2", "Pt.2", "CD1") becomes the part number.</summary>
    private static ParsedName WithPart(ParsedName parsed)
    {
        if (parsed.EpisodeTitle is not { } title)
            return parsed;
        Match part = PartMarker().Match(title);
        return part.Success ? parsed with { Part = int.Parse(part.Groups[1].Value), EpisodeTitle = null } : parsed;
    }

    /// <summary>The text after an episode number, without release junk ("1080p.WEB-DL…"); null when nothing is left.</summary>
    private static string? EpisodeTitleFrom(string rest)
    {
        Match junk = ReleaseJunk().Match(" " + rest);
        if (junk.Success)
            rest = rest[..Math.Max(0, junk.Index - 1)];
        string title = CleanTitle(rest);
        return title.Length > 0 ? title : null;
    }

    /// <summary>
    /// Removes IMDb links that downloads leave in names, with or without brackets and punctuation:
    /// "808.2015 (Httpswww.Imdb.Comtitlett2268622)", "Metal Evolution (https://www.imdb.com/title/tt1978940/)".
    /// </summary>
    public static string StripImdbLinks(string name)
    {
        string stripped = ImdbLink().Replace(name, " ");
        return stripped == name ? name : MultiSpace().Replace(stripped, " ").Trim(' ', '.', '_', '-');
    }

    /// <summary>Removes trailing season markers from a show folder name, repeatedly ("Moon Knight (2022) Season 1 S01").</summary>
    public static string StripSeasonMarker(string folder)
    {
        string current = folder.Trim();
        while (true)
        {
            Match m = TrailingSeasonMarker().Match(current);
            if (!m.Success || m.Index == 0)
                return current;
            current = current[..m.Index].TrimEnd(' ', '.', '_', '-');
        }
    }

    private static string StripYear(string folder)
    {
        ParsedName parsed = ParseFilm(folder);
        return parsed.Title;
    }

    /// <summary>Turns separators into spaces and trims leftover brackets and dashes.</summary>
    private static string CleanTitle(string raw)
    {
        string spaced = DotsOrUnderscores().Replace(raw, " ");
        spaced = MultiSpace().Replace(spaced, " ");
        return spaced.Trim(' ', '-', '(', '[', '.', '_', ',');
    }

    [GeneratedRegex(@"\{edition-([^}]+)\}", RegexOptions.IgnoreCase)]
    private static partial Regex EditionTag();

    [GeneratedRegex(@"^(?:Season|Series|S)[ ._-]*(\d{1,3})$", RegexOptions.IgnoreCase)]
    private static partial Regex SeasonFolder();

    [GeneratedRegex(@"[ ._-]+(?:Season[ ._-]*\d{1,3}|Complete(?:[ ._-]+Series)?|S\d{1,3}(?:[ ._]*-[ ._]*S?\d{1,3})?)$", RegexOptions.IgnoreCase)]
    private static partial Regex TrailingSeasonMarker();

    [GeneratedRegex(@"(?:\b|_)(?:S(?<s>\d{1,3})[ ._-]*E(?<e>\d{1,3})(?:[ ._-]*-?E(?<e2>\d{1,3}))?(?<x>E)?|(?<s>\d{1,2})x(?<e>\d{2,3}))(?:\b|_)", RegexOptions.IgnoreCase)]
    private static partial Regex SeasonEpisode();

    [GeneratedRegex(@"^(?:E|Ep|Episode)?[ ._-]*(\d{1,3})(?:\b|_)", RegexOptions.IgnoreCase)]
    private static partial Regex BareEpisode();

    [GeneratedRegex(@"(?:^|[ ._-])(?<m>(?:E|Ep)[ ._-]?(?<e>\d{1,3}))(?:[ ._-]|$)", RegexOptions.IgnoreCase)]
    private static partial Regex MarkedEpisode();

    [GeneratedRegex(@"^(\d{1,3})(?:[ ._]+-?[ ._]*|[ ._]*-[ ._]*)(?=\p{L})")]
    private static partial Regex NumberedEpisode();

    [GeneratedRegex(@"[\(\[](?:19|20)\d{2}[\)\]](?:\.\w{2,4})?$")]
    private static partial Regex FilmYearAtEnd();

    [GeneratedRegex(@"^(?<before>.+?)[ ._-]+(?<e>\d{2,3})(?=[ ._-]|$)")]
    private static partial Regex NamedNumberedEpisode();

    [GeneratedRegex(@"[ ._-]*[\(\[]?\s*(?:https?:?/*)?(?:www\.?)?imdb[ .]?com[/._-]*(?:title[/._-]*)?tt\d+/?\s*[\)\]]?", RegexOptions.IgnoreCase)]
    private static partial Regex ImdbLink();

    [GeneratedRegex(@"[\(\[ ._-]((?:19|20)\d{2})(?:[\)\] ._-]|$)")]
    private static partial Regex Year();

    [GeneratedRegex(@"[ ._-](?:2160p|1080p|720p|480p|4k|uhd|bluray|blu-ray|bdrip|brrip|web-?dl|webrip|hdtv|dvdrip|remux|x264|x265|h\.?264|h\.?265|hevc|hdr|10bit|proper|repack|extended|unrated)(?:\b|_|$)", RegexOptions.IgnoreCase)]
    private static partial Regex ReleaseJunk();

    [GeneratedRegex(@"(?<=\S)[._]+(?=\S)")]
    private static partial Regex DotsOrUnderscores();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex MultiSpace();

    [GeneratedRegex(@"^(?:Part|Pt|CD|Disc)[ .]*(\d{1,2})$", RegexOptions.IgnoreCase)]
    private static partial Regex PartMarker();

    [GeneratedRegex(@"\p{Ll}((?:19|20)\d{2})$")]
    private static partial Regex GluedYear();
}
