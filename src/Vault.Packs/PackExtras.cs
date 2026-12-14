using System.Text.Json;
using System.Text.RegularExpressions;
using Vault.Core;

namespace Vault.Packs;

/// <summary>timeline.json: lanes (branches) and the titles placed on them by story year.</summary>
public sealed class PackTimeline
{
    public int Schema { get; set; } = 1;
    public List<TimelineBranch> Branches { get; set; } = [];
    public List<TimelineEvent> Events { get; set; } = [];
}

public sealed class TimelineBranch
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }

    /// <summary>"#RRGGBB".</summary>
    public string? Color { get; set; }

    /// <summary>The branch this one splits off, and the story year where it does.</summary>
    public string? From { get; set; }
    public int? ForkYear { get; set; }

    /// <summary>The branch this one joins, and the story year where it does (No Way Home brings the older Spider-Men in).</summary>
    public string? Into { get; set; }
    public int? MergeYear { get; set; }

    /// <summary>The title in the joined branch where the merge lands ("no-way-home"); default: the start of the merge year.</summary>
    public string? MergeEntry { get; set; }
}

public sealed class TimelineEvent
{
    public string Entry { get; set; } = string.Empty;

    /// <summary>Lane; defaults to the entry's "branch" in pack.json.</summary>
    public string? Branch { get; set; }

    public int StoryYear { get; set; }
    public string? Label { get; set; }
    public string? Note { get; set; }
}

/// <summary>themes.json: era palettes, keyed by the "era" of pack entries.</summary>
public sealed class PackThemes
{
    public int Schema { get; set; } = 1;
    public Dictionary<string, EraTheme> Eras { get; set; } = [];
}

public sealed class EraTheme
{
    public string Name { get; set; } = string.Empty;
    public string Accent { get; set; } = string.Empty;
    public string Accent2 { get; set; } = string.Empty;
    public string? Tint { get; set; }
}

/// <summary>dossiers/characters.json: character cards shown when playback is paused.</summary>
public sealed class PackDossiers
{
    public int Schema { get; set; } = 1;

    /// <summary>The words the cards use. Leave out for the comic-book defaults ("Played by", "CLASSIFIED").</summary>
    public DossierLabels Labels { get; set; } = new();

    public List<Dossier> Characters { get; set; } = [];
}

/// <summary>
/// The pack's wording on character cards, so a music pack can say "Bands" and "Debut" where a superhero pack says
/// "Affiliations" and "First appearance". Every field has a default; a pack sets only what it changes.
/// </summary>
public sealed class DossierLabels
{
    /// <summary>Before the actors who play the character: "Played by Hugh Jackman".</summary>
    public string PlayedBy { get; set; } = "Played by";

    /// <summary>Shown on a card with no actor: the character is listed in appearsIn, or appears as themself.</summary>
    public string InThisStory { get; set; } = "In this story";

    public string Affiliations { get; set; } = "Affiliations";
    public string FirstAppearance { get; set; } = "First appearance";

    /// <summary>The stamp on the big card. Empty: no stamp.</summary>
    public string Stamp { get; set; } = "CLASSIFIED";
}

public sealed class Dossier
{
    public string Id { get; set; } = string.Empty;
    public string Codename { get; set; } = string.Empty;
    public string? RealName { get; set; }

    /// <summary>Names to look for in a title's cast list ("Logan", "Charles Xavier").</summary>
    public List<string> Matches { get; set; } = [];

    /// <summary>Titles the character is in regardless of cast data: entry ids, or "entry:s01e03" for one episode.</summary>
    public List<string> AppearsIn { get; set; } = [];

    /// <summary>
    /// Entry ids whose cast lists may match this card by name; empty means every title. For a variant who carries a
    /// mantle in one film only ("Batman / Kirk Langstrom" in Gods and Monsters), so the name does not match elsewhere.
    /// </summary>
    public List<string> OnlyIn { get; set; } = [];

    public List<string> Powers { get; set; } = [];
    public List<string> Affiliations { get; set; } = [];
    public string? FirstAppearance { get; set; }
    public string? Bio { get; set; }

    /// <summary>Optional picture file inside the dossiers folder.</summary>
    public string? Image { get; set; }
}

public sealed record Loaded<T>(T? Value, IReadOnlyList<string> Errors) where T : class;

/// <summary>
/// Optional pack files besides pack.json. A pack without them still works: no timeline map, default colours.
/// Problems are reported, never thrown, so a typo in one file cannot stop the app.
/// </summary>
public static partial class PackExtras
{
    public const string TimelineFileName = "timeline.json";
    public const string ThemesFileName = "themes.json";

    public static Loaded<PackTimeline> LoadTimeline(LoadedPack pack)
    {
        var (timeline, errors) = Read<PackTimeline>(Path.Combine(pack.Directory, TimelineFileName));
        if (timeline is not null && pack.Manifest is not null)
            errors.AddRange(Validate(timeline, pack.Manifest));
        return new Loaded<PackTimeline>(timeline, errors);
    }

    public static Loaded<PackThemes> LoadThemes(LoadedPack pack)
    {
        var (themes, errors) = Read<PackThemes>(Path.Combine(pack.Directory, ThemesFileName));
        if (themes is not null && pack.Manifest is not null)
            errors.AddRange(Validate(themes, pack.Manifest));
        return new Loaded<PackThemes>(themes, errors);
    }

    public const string DossiersFolder = "dossiers";
    public const string DossiersFileName = "characters.json";

    public static Loaded<PackDossiers> LoadDossiers(LoadedPack pack)
    {
        string folder = Path.Combine(pack.Directory, DossiersFolder);
        var (dossiers, errors) = Read<PackDossiers>(Path.Combine(folder, DossiersFileName));
        if (dossiers is not null && pack.Manifest is not null)
            errors.AddRange(Validate(dossiers, pack.Manifest, folder));
        return new Loaded<PackDossiers>(dossiers, errors);
    }

    public static List<string> Validate(PackDossiers dossiers, PackManifest manifest, string? folder = null)
    {
        var errors = new List<string>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var entries = manifest.Entries.Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
        foreach (Dossier d in dossiers.Characters)
        {
            if (!ids.Add(d.Id))
                errors.Add($"characters.json: \"{d.Id}\" is listed twice.");
            if (string.IsNullOrWhiteSpace(d.Codename))
                errors.Add($"characters.json: \"{d.Id}\" has no codename.");
            foreach (string place in d.AppearsIn.Where(a => !entries.Contains(a.Split(':')[0])))
                errors.Add($"characters.json: \"{d.Id}\" appears in unknown entry \"{place}\".");
            if (d.Image is { } image && folder is not null && !File.Exists(Path.Combine(folder, image)))
                errors.Add($"characters.json: \"{d.Id}\" image \"{image}\" is missing.");
        }
        return errors;
    }

    public static List<string> Validate(PackTimeline timeline, PackManifest manifest)
    {
        var errors = new List<string>();
        var branches = new HashSet<string>(StringComparer.Ordinal);
        foreach (TimelineBranch branch in timeline.Branches)
        {
            if (!branches.Add(branch.Id))
                errors.Add($"timeline.json: branch \"{branch.Id}\" is listed twice.");
            if (branch.Color is { } color && !HexColor().IsMatch(color))
                errors.Add($"timeline.json: branch \"{branch.Id}\" colour \"{color}\" is not #RRGGBB.");
        }
        foreach (TimelineBranch branch in timeline.Branches.Where(b => b.Into is not null))
        {
            if (!branches.Contains(branch.Into!))
                errors.Add($"timeline.json: branch \"{branch.Id}\" joins unknown branch \"{branch.Into}\".");
            else if (branch.Into == branch.Id)
                errors.Add($"timeline.json: branch \"{branch.Id}\" joins itself.");
            if (branch.MergeEntry is { } at && !manifest.Entries.Any(e => e.Id == at))
                errors.Add($"timeline.json: branch \"{branch.Id}\" joins at unknown entry \"{at}\".");
            if (branch.MergeYear is null)
                errors.Add($"timeline.json: branch \"{branch.Id}\" joins \"{branch.Into}\" but has no mergeYear.");
        }
        foreach (TimelineBranch branch in timeline.Branches.Where(b => b.From is not null))
        {
            if (!branches.Contains(branch.From!))
                errors.Add($"timeline.json: branch \"{branch.Id}\" splits off unknown branch \"{branch.From}\".");
        }

        var entries = manifest.Entries.ToDictionary(e => e.Id, StringComparer.Ordinal);
        foreach (TimelineEvent e in timeline.Events)
        {
            if (!entries.TryGetValue(e.Entry, out PackEntry? entry))
            {
                errors.Add($"timeline.json: unknown entry \"{e.Entry}\".");
                continue;
            }
            string? lane = e.Branch ?? entry.Branch;
            if (lane is null || !branches.Contains(lane))
                errors.Add($"timeline.json: \"{e.Entry}\" is on unknown branch \"{lane}\".");
        }
        return errors;
    }

    public static List<string> Validate(PackThemes themes, PackManifest manifest)
    {
        var errors = new List<string>();
        foreach ((string id, EraTheme era) in themes.Eras)
        {
            foreach ((string field, string? value) in new[] { ("accent", era.Accent), ("accent2", era.Accent2), ("tint", era.Tint) })
            {
                if (value is not null && !HexColor().IsMatch(value))
                    errors.Add($"themes.json: era \"{id}\" {field} \"{value}\" is not #RRGGBB.");
            }
        }
        foreach (PackEntry entry in manifest.Entries.Where(e => e.Era is not null && !themes.Eras.ContainsKey(e.Era)))
            errors.Add($"themes.json: no era \"{entry.Era}\" (used by \"{entry.Id}\").");
        return errors;
    }

    private static (T?, List<string>) Read<T>(string path) where T : class
    {
        if (!File.Exists(path))
            return (null, []);
        try
        {
            return (JsonSerializer.Deserialize<T>(File.ReadAllText(path), VaultConfig.JsonOptions), []);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return (null, [$"{Path.GetFileName(path)} could not be read: {ex.Message}"]);
        }
    }

    [GeneratedRegex("^#[0-9A-Fa-f]{6}$")]
    private static partial Regex HexColor();
}
