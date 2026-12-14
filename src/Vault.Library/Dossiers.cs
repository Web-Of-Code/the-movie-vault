using Vault.Core;
using Vault.Packs;

namespace Vault.Library;

/// <summary>A character card for a title: the dossier, who plays them here, and the picture file if the pack has one.</summary>
public sealed record DossierMatch(Dossier Dossier, IReadOnlyList<string> Actors, string? ImagePath)
{
    /// <summary>The pack's wording for the card.</summary>
    public DossierLabels Labels { get; init; } = new();
}

/// <summary>
/// Finds the characters in a film or episode: its cast list (TMDB character names such as "Logan / X-24" or
/// "Jean Grey (voice)") matched against each dossier's names, plus dossiers that list the title in "appearsIn".
/// Order follows the cast billing, so the leads come first.
/// </summary>
public static class DossierMatcher
{
    public static IReadOnlyList<DossierMatch> For(PackDossiers dossiers, string dossierFolder, TitleCard card, EpisodeInfo? episode = null)
    {
        var cast = (episode?.Cast ?? []).Concat(card.Cast).ToList();
        var found = new List<(Dossier Dossier, List<string> Actors)>();
        string? episodeKey = episode is null ? null : $"{card.EntryId}:s{episode.Season:00}e{episode.Number:00}";

        // A card tied to particular episodes of this show ("kitchen-nightmares:s06e16") shows only on those, even when
        // TMDB credits the person for the whole show (Amy Bouzaglo is in Kitchen Nightmares' series cast).
        bool OtherEpisodesOnly(Dossier d) => episodeKey is not null
            && d.AppearsIn.Any(a => a.StartsWith(card.EntryId + ":", StringComparison.OrdinalIgnoreCase))
            && !d.AppearsIn.Any(a => a.Equals(episodeKey, StringComparison.OrdinalIgnoreCase));

        // Cards limited to other titles ("onlyIn") take no credits here; appearsIn still adds them below.
        var candidates = dossiers.Characters
            .Where(d => d.OnlyIn.Count == 0 || d.OnlyIn.Any(o => o.Equals(card.EntryId, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        foreach (CastMember member in cast)
        {
            // In documentaries people play themselves ("Self", "Himself (archive footage)"): match the person's name,
            // and list no actor, so the card does not say "Played by Bob Dylan".
            bool self = IsSelfCredit(member.Character);
            Dossier? dossier = self ? Best(candidates, member.Name) : Best(candidates, member.Character);
            if (dossier is null || OtherEpisodesOnly(dossier))
                continue;
            var existing = found.FirstOrDefault(f => f.Dossier == dossier);
            if (existing.Dossier is null)
                found.Add((dossier, self ? [] : [member.Name]));
            else if (!self && !existing.Actors.Contains(member.Name))
                existing.Actors.Add(member.Name);
        }

        foreach (Dossier d in dossiers.Characters.Where(d => found.All(f => f.Dossier != d)))
        {
            if (d.AppearsIn.Any(a => a.Equals(card.EntryId, StringComparison.OrdinalIgnoreCase)
                                     || (episodeKey is not null && a.Equals(episodeKey, StringComparison.OrdinalIgnoreCase))))
                found.Add((d, []));
        }

        return found.Select(f => new DossierMatch(f.Dossier, f.Actors,
            f.Dossier.Image is { } image && File.Exists(Path.Combine(dossierFolder, image)) ? Path.Combine(dossierFolder, image) : null)
        {
            Labels = dossiers.Labels ?? new DossierLabels(),
        }).ToList();
    }

    /// <summary>True for a credit where the person plays themself: "Self", "Himself", "Herself - Narrator", "Self (archive footage)".</summary>
    public static bool IsSelfCredit(string? character)
    {
        if (string.IsNullOrWhiteSpace(character))
            return false;
        string first = TitleText.Normalize(System.Text.RegularExpressions.Regex.Replace(character, @"\([^)]*\)", " "))
            .Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
        return first is "self" or "himself" or "herself" or "themselves" or "themself" or "narrator";
    }

    /// <summary>
    /// The dossier a cast credit belongs to. The credit's parts are tried in order, so the name given first wins:
    /// "Steve Rogers / Captain America" is Steve and "Sam Wilson / Captain America" is Sam, although both carry the shield.
    /// </summary>
    /// <remarks>
    /// A codename that several cards carry (Robin for Damian Wayne, Tim Drake and Carrie Kelley) names a mantle, not a
    /// person, so a credit's other names are tried first: "Robin / Carrie Kelley" is Carrie. Only when no other name in
    /// the credit matches does the shared codename decide, and then the first such card wins.
    /// </remarks>
    public static Dossier? Best(IReadOnlyList<Dossier> dossiers, string? character)
    {
        if (string.IsNullOrWhiteSpace(character))
            return null;
        string withoutNotes = System.Text.RegularExpressions.Regex.Replace(character, @"\([^)]*\)", " ");
        string[] parts = withoutNotes.Split(['/', ','], StringSplitOptions.RemoveEmptyEntries);

        var shared = dossiers.Select(d => TitleText.Normalize(d.Codename)).Where(c => c.Length > 0)
            .GroupBy(c => c).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        if (shared.Count > 0)
        {
            foreach (string part in parts)
            {
                if (dossiers.FirstOrDefault(d => Matches(d, part, shared)) is { } person)
                    return person;
            }
        }
        foreach (string part in parts)
        {
            if (dossiers.FirstOrDefault(d => Matches(d, part)) is { } found)
                return found;
        }
        return null;
    }

    /// <summary>
    /// True when a cast credit names this character. The credit is split on "/" and "," and stripped of "(voice)"-style
    /// notes. A one-word name must equal a whole part ("Logan" matches "Logan / X-24", not "Logan's Son");
    /// longer names may sit inside a part ("Charles Xavier" matches "Professor Charles Xavier").
    /// </summary>
    public static bool Matches(Dossier dossier, string? character) => Matches(dossier, character, null);

    /// <summary>As <see cref="Matches(Dossier, string?)"/>, leaving out the names in <paramref name="skip"/> (normalized).</summary>
    private static bool Matches(Dossier dossier, string? character, IReadOnlySet<string>? skip)
    {
        if (string.IsNullOrWhiteSpace(character))
            return false;
        string withoutNotes = System.Text.RegularExpressions.Regex.Replace(character, @"\([^)]*\)", " ");
        var parts = withoutNotes.Split(['/', ','], StringSplitOptions.RemoveEmptyEntries)
            .Select(p => TitleText.Normalize(p).Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Where(p => p.Length > 0)
            .ToList();

        foreach (string name in dossier.Matches.Append(dossier.Codename))
        {
            string normalized = TitleText.Normalize(name);
            if (skip is not null && skip.Contains(normalized))
                continue;
            string[] alias = normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (alias.Length == 0)
                continue;
            foreach (string[] part in parts)
            {
                if (alias.Length == 1 ? part.Length == 1 && part[0] == alias[0] : ContainsRun(part, alias))
                    return true;
            }
        }
        return false;
    }

    private static bool ContainsRun(string[] haystack, string[] needle)
    {
        for (int i = 0; i + needle.Length <= haystack.Length; i++)
        {
            if (needle.Select((t, j) => haystack[i + j] == t).All(x => x))
                return true;
        }
        return false;
    }
}
