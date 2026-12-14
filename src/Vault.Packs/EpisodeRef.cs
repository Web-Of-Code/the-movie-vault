using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Vault.Packs;

/// <summary>
/// A TMDB episode named in a pack's <c>episodeMap</c>: a bare number (4, an episode in the same season) or a season and
/// episode ("s01e12").
/// </summary>
[JsonConverter(typeof(EpisodeRefConverter))]
public readonly partial record struct EpisodeRef(int? Season, int Episode)
{
    public static implicit operator EpisodeRef(int episode) => new(null, episode);

    /// <summary>Reads "s01e12" (any case).</summary>
    public static bool TryParse(string? text, out EpisodeRef value)
    {
        Match m = Pattern().Match(text ?? string.Empty);
        value = m.Success
            ? new EpisodeRef(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture))
            : default;
        return m.Success;
    }

    public override string ToString() => Season is { } s ? $"s{s:00}e{Episode:00}" : Episode.ToString(CultureInfo.InvariantCulture);

    [GeneratedRegex("^[sS]([0-9]{1,3})[eE]([0-9]{1,3})$")]
    private static partial Regex Pattern();
}

/// <summary>Reads and writes an <see cref="EpisodeRef"/> as a JSON number or an "s01e12" string.</summary>
public sealed class EpisodeRefConverter : JsonConverter<EpisodeRef>
{
    public override EpisodeRef Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.TokenType switch
    {
        JsonTokenType.Number => new EpisodeRef(null, reader.GetInt32()),
        JsonTokenType.String when EpisodeRef.TryParse(reader.GetString(), out EpisodeRef value) => value,
        _ => throw new JsonException("An episodeMap value is an episode number (4) or a season and episode (\"s01e12\")."),
    };

    public override void Write(Utf8JsonWriter writer, EpisodeRef value, JsonSerializerOptions options)
    {
        if (value.Season is null)
            writer.WriteNumberValue(value.Episode);
        else
            writer.WriteStringValue(value.ToString());
    }
}
