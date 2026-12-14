using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Vault.Core.Metadata;

/// <summary>A search hit: enough to pick the right title.</summary>
public sealed record TmdbSearchHit(int Id, string Title, string? OriginalTitle, int? Year);

public sealed class TmdbException(string message, HttpStatusCode? status = null) : Exception(message)
{
    public HttpStatusCode? Status { get; } = status;
}

/// <summary>
/// Minimal TMDB client. Returns raw JSON so the vault can keep TMDB's own readable files on disk.
/// Accepts a v3 API key (sent as a query parameter) or a v4 read access token (sent as a bearer token).
/// </summary>
public sealed class TmdbClient
{
    public const string ApiBase = "https://api.themoviedb.org/3/";
    public const string ImageBase = "https://image.tmdb.org/t/p/";

    private readonly HttpClient _http;
    private readonly string _key;
    private readonly string _language;
    private readonly bool _isBearer;

    public TmdbClient(HttpClient http, string apiKeyOrToken, string language = "en-US")
    {
        if (string.IsNullOrWhiteSpace(apiKeyOrToken))
            throw new ArgumentException("A TMDB API key or read access token is required.", nameof(apiKeyOrToken));
        _http = http;
        _key = apiKeyOrToken.Trim();
        _language = language;
        _isBearer = _key.StartsWith("eyJ", StringComparison.Ordinal);
    }

    public Task<string> GetMovieJsonAsync(int id, CancellationToken ct = default) =>
        GetStringAsync($"movie/{id}", "append_to_response=credits,images,release_dates&include_image_language=en,null", ct);

    public Task<string> GetTvJsonAsync(int id, CancellationToken ct = default) =>
        GetStringAsync($"tv/{id}", "append_to_response=aggregate_credits,images,content_ratings&include_image_language=en,null", ct);

    public Task<string> GetSeasonJsonAsync(int tvId, int season, CancellationToken ct = default) =>
        GetStringAsync($"tv/{tvId}/season/{season}", "append_to_response=credits", ct);

    public async Task<IReadOnlyList<TmdbSearchHit>> SearchMovieAsync(string title, int? year, CancellationToken ct = default)
    {
        string query = "query=" + Uri.EscapeDataString(title) + (year is { } y ? $"&year={y}" : string.Empty);
        return ParseHits(await GetStringAsync("search/movie", query, ct), "title", "original_title", "release_date");
    }

    public async Task<IReadOnlyList<TmdbSearchHit>> SearchTvAsync(string title, int? year, CancellationToken ct = default)
    {
        string query = "query=" + Uri.EscapeDataString(title) + (year is { } y ? $"&first_air_date_year={y}" : string.Empty);
        return ParseHits(await GetStringAsync("search/tv", query, ct), "name", "original_name", "first_air_date");
    }

    /// <summary>Downloads an image by its TMDB file path (e.g. "/abc.jpg") at a size such as "w500" or "original".</summary>
    public async Task<byte[]> GetImageAsync(string filePath, string size, CancellationToken ct = default)
    {
        using HttpResponseMessage response = await _http.GetAsync(ImageBase + size + filePath, ct);
        if (!response.IsSuccessStatusCode)
            throw new TmdbException($"Image {filePath} returned {(int)response.StatusCode}.", response.StatusCode);
        return await response.Content.ReadAsByteArrayAsync(ct);
    }

    /// <summary>The year from a TMDB date such as "2000-07-13", or null.</summary>
    public static int? YearOf(string? date) =>
        date is { Length: >= 4 } && int.TryParse(date.AsSpan(0, 4), out int year) ? year : null;

    private async Task<string> GetStringAsync(string path, string query, CancellationToken ct)
    {
        string url = $"{ApiBase}{path}?language={Uri.EscapeDataString(_language)}&{query}";
        if (!_isBearer)
            url += "&api_key=" + Uri.EscapeDataString(_key);

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (_isBearer)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _key);

        for (int attempt = 0; ; attempt++)
        {
            using HttpResponseMessage response = await _http.SendAsync(CloneIfRetry(request, attempt), ct);
            if (response.StatusCode == HttpStatusCode.TooManyRequests && attempt < 3)
            {
                TimeSpan wait = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(1 + attempt);
                await Task.Delay(wait, ct);
                continue;
            }
            if (response.StatusCode == HttpStatusCode.Unauthorized)
                throw new TmdbException("TMDB rejected the API key (401). Check tmdbApiKey in Vault\\config.json.", response.StatusCode);
            if (!response.IsSuccessStatusCode)
                throw new TmdbException($"TMDB {path} returned {(int)response.StatusCode}.", response.StatusCode);
            return await response.Content.ReadAsStringAsync(ct);
        }
    }

    private static HttpRequestMessage CloneIfRetry(HttpRequestMessage original, int attempt)
    {
        if (attempt == 0)
            return original;
        var copy = new HttpRequestMessage(original.Method, original.RequestUri);
        foreach (var header in original.Headers)
            copy.Headers.TryAddWithoutValidation(header.Key, header.Value);
        return copy;
    }

    private static List<TmdbSearchHit> ParseHits(string json, string titleField, string originalField, string dateField)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        var hits = new List<TmdbSearchHit>();
        if (!document.RootElement.TryGetProperty("results", out JsonElement results))
            return hits;
        foreach (JsonElement result in results.EnumerateArray())
        {
            hits.Add(new TmdbSearchHit(
                result.GetProperty("id").GetInt32(),
                result.TryGetProperty(titleField, out JsonElement t) ? t.GetString() ?? string.Empty : string.Empty,
                result.TryGetProperty(originalField, out JsonElement o) ? o.GetString() : null,
                YearOf(result.TryGetProperty(dateField, out JsonElement d) ? d.GetString() : null)));
        }
        return hits;
    }
}
