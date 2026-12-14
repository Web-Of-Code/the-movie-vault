using System.Net;
using System.Text;
using Vault.Core.Metadata;
using Vault.Packs;

namespace Vault.Tests;

/// <summary>Fetcher tests against a fake TMDB, so they run offline and never need a key.</summary>
public class MetadataTests
{
    private sealed class FakeTmdb : HttpMessageHandler
    {
        public readonly List<string> Requests = [];
        public Func<Uri, (HttpStatusCode, string)?>? Override;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uri uri = request.RequestUri!;
            Requests.Add(uri.AbsolutePath + uri.Query);
            (HttpStatusCode status, string body) = Override?.Invoke(uri) ?? Route(uri);
            var response = new HttpResponseMessage(status)
            {
                Content = uri.Host == "image.tmdb.org"
                    ? new ByteArrayContent(Encoding.ASCII.GetBytes("IMG" + uri.AbsolutePath))
                    : new StringContent(body, Encoding.UTF8, "application/json"),
            };
            return Task.FromResult(response);
        }

        /// <summary>The real pack's entries, so the fake answers each TMDB id with its pack title and year.</summary>
        private static readonly List<PackEntry> PackEntries =
            PackLoader.Load(Path.Combine(TempVault.RepoPacks, "xmen")).Manifest!.Entries;

        private static (HttpStatusCode, string) Route(Uri uri)
        {
            string path = uri.AbsolutePath;
            if (uri.Host == "image.tmdb.org")
                return (HttpStatusCode.OK, "");
            if (path.EndsWith("/movie/36658"))   // pack id for X2 points at the wrong film here
                return (HttpStatusCode.OK, Movie(36658, "Some Other Film", "1999-01-01"));
            if (path.EndsWith("/search/movie"))
                return (HttpStatusCode.OK, """{"results":[{"id":999,"title":"X2","original_title":"X2","release_date":"2003-04-24"}]}""");
            if (path.Contains("/movie/"))
            {
                int id = int.Parse(path[(path.LastIndexOf('/') + 1)..]);
                if (id == 999)
                    return (HttpStatusCode.OK, Movie(999, "X2", "2003-04-24"));
                PackEntry? entry = PackEntries.FirstOrDefault(e => e.TmdbId == id);
                return entry is null
                    ? (HttpStatusCode.NotFound, "{}")
                    : (HttpStatusCode.OK, Movie(id, entry.Title, $"{entry.Year}-06-01"));
            }
            if (path.EndsWith("/tv/138502"))
                return (HttpStatusCode.OK, """
                    {"id":138502,"name":"X-Men '97","original_name":"X-Men '97","first_air_date":"2024-03-20",
                     "poster_path":"/p97.jpg","backdrop_path":"/b97.jpg",
                     "images":{"logos":[{"file_path":"/fr.png","iso_639_1":"fr","vote_average":9},{"file_path":"/en.svg","iso_639_1":"en","vote_average":5},{"file_path":"/en.png","iso_639_1":"en","vote_average":4}]},
                     "seasons":[{"season_number":0},{"season_number":1}]}
                    """);
            if (path.EndsWith("/tv/138502/season/1"))
                return (HttpStatusCode.OK, """{"season_number":1,"poster_path":"/s1.jpg","episodes":[{"episode_number":1,"still_path":"/e1.jpg"},{"episode_number":2,"still_path":null}]}""");
            return (HttpStatusCode.NotFound, "{}");
        }

        private static string Movie(int id, string title, string date) =>
            System.Text.Json.JsonSerializer.Serialize(new
            {
                id, title, original_title = title, release_date = date,
                poster_path = $"/p{id}.jpg", backdrop_path = $"/b{id}.jpg", images = new { logos = Array.Empty<object>() },
            });
    }

    private static (PackMetadataFetcher Fetcher, FakeTmdb Fake) Create(string key = "v3key")
    {
        var fake = new FakeTmdb();
        var client = new TmdbClient(new HttpClient(fake), key);
        return (new PackMetadataFetcher(client), fake);
    }

    [Fact]
    public async Task FetchWritesReadableMetadataAndArt()
    {
        using var vault = new TempVault();
        LoadedPack pack = PackLoader.LoadAll(vault.Paths).Single();
        var (fetcher, fake) = Create();

        IReadOnlyList<FetchReport> reports = await fetcher.FetchAsync(pack);

        Assert.Equal(15, reports.Count);
        Assert.DoesNotContain(reports, r => r.Status == FetchStatus.Failed);

        // The wrong TMDB id for X2 was noticed and corrected through search.
        FetchReport x2 = reports.Single(r => r.EntryId == "x2");
        Assert.Equal(FetchStatus.Corrected, x2.Status);
        Assert.Equal(999, x2.TmdbId);

        Assert.True(File.Exists(Path.Combine(pack.MetadataDir, "x2.json")));
        Assert.Contains("\"title\": \"X2\"", File.ReadAllText(Path.Combine(pack.MetadataDir, "x2.json")));
        Assert.True(File.Exists(Path.Combine(pack.ArtDir, "x2", "poster.jpg")));
        Assert.True(File.Exists(Path.Combine(pack.ArtDir, "x2", "backdrop.jpg")));

        // Series: show record, one file per real season (specials skipped), stills, English PNG logo preferred.
        Assert.True(File.Exists(Path.Combine(pack.MetadataDir, "xmen-97.json")));
        Assert.True(File.Exists(Path.Combine(pack.MetadataDir, "xmen-97", "season-01.json")));
        Assert.False(File.Exists(Path.Combine(pack.MetadataDir, "xmen-97", "season-00.json")));
        Assert.True(File.Exists(Path.Combine(pack.ArtDir, "xmen-97", "s01e01.jpg")));
        Assert.False(File.Exists(Path.Combine(pack.ArtDir, "xmen-97", "s01e02.jpg")));
        Assert.Equal("IMG/t/p/w500/en.png", File.ReadAllText(Path.Combine(pack.ArtDir, "xmen-97", "logo.png")));

        // The v3 key goes in the query string.
        Assert.All(fake.Requests.Where(r => r.StartsWith("/3/")), r => Assert.Contains("api_key=v3key", r));
    }

    [Fact]
    public async Task SecondFetchUsesCacheAndRefreshDownloadsAgain()
    {
        using var vault = new TempVault();
        LoadedPack pack = PackLoader.LoadAll(vault.Paths).Single();
        var (fetcher, fake) = Create();
        await fetcher.FetchAsync(pack);
        int requests = fake.Requests.Count;

        IReadOnlyList<FetchReport> again = await fetcher.FetchAsync(pack);
        Assert.All(again, r => Assert.Equal(FetchStatus.Cached, r.Status));
        Assert.Equal(requests, fake.Requests.Count);

        IReadOnlyList<FetchReport> refreshed = await fetcher.FetchAsync(pack, refresh: true);
        Assert.DoesNotContain(refreshed, r => r.Status == FetchStatus.Cached);
    }

    [Fact]
    public async Task BadKeyStopsAfterFirstFailure()
    {
        using var vault = new TempVault();
        LoadedPack pack = PackLoader.LoadAll(vault.Paths).Single();
        var (fetcher, fake) = Create("eyJbearer");
        fake.Override = _ => (HttpStatusCode.Unauthorized, "{}");

        IReadOnlyList<FetchReport> reports = await fetcher.FetchAsync(pack);
        FetchReport only = Assert.Single(reports);
        Assert.Equal(FetchStatus.Failed, only.Status);
        Assert.Contains("401", only.Message);
        // A v4 token is sent as a header, never in the URL.
        Assert.DoesNotContain(fake.Requests, r => r.Contains("api_key"));
    }

    [Theory]
    [InlineData("X-Men '97", 2024, true)]
    [InlineData("X-Men 97", 2025, true)]
    [InlineData("X-Men '97", 1992, false)]
    [InlineData("X-Men", 2024, false)]
    public void AgreesChecksTitleAndYear(string title, int year, bool expected)
    {
        var entry = new PackEntry { Id = "xmen-97", Title = "X-Men '97", Year = 2024 };
        Assert.Equal(expected, PackMetadataFetcher.Agrees(entry, title, null, year));
    }

    [Fact]
    public async Task SearchRetriesWithoutTheYearWhenTheFileYearIsOff()
    {
        var (fetcher, fake) = Create();
        fake.Override = uri => uri.AbsolutePath.EndsWith("/search/movie")
            ? (HttpStatusCode.OK, uri.Query.Contains("year=")
                ? """{"results":[{"id":5,"title":"Some Other Film","original_title":"Some Other Film","release_date":"1973-01-01"}]}"""
                : """{"results":[{"id":7,"title":"Ziggy Stardust and the Spiders from Mars","original_title":"Ziggy Stardust and the Spiders from Mars","release_date":"1979-12-23"}]}""")
            : null;
        var entry = new PackEntry { Id = "ziggy", Kind = PackEntryKind.Film, Title = "Ziggy Stardust and the Spiders from Mars", Year = 1973 };

        var method = typeof(PackMetadataFetcher).GetMethod("SearchAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var hit = await (Task<TmdbSearchHit>)method.Invoke(fetcher, [entry, CancellationToken.None, false])!;
        Assert.Equal(7, hit.Id);
        Assert.Equal(2, fake.Requests.Count(r => r.StartsWith("/3/search/movie")));
    }

    [Fact]
    public async Task SearchWithoutTheYearTakesTheSameTitleNearestTheFileYear()
    {
        // "The Toxic Avenger (2023)": TMDB dates the remake 2025, so the year search finds nothing and the search
        // without a year lists the 1984 original first.
        var (fetcher, fake) = Create();
        fake.Override = uri => uri.AbsolutePath.EndsWith("/search/movie")
            ? (HttpStatusCode.OK, uri.Query.Contains("year=")
                ? """{"results":[]}"""
                : """{"results":[{"id":15239,"title":"The Toxic Avenger","original_title":"The Toxic Avenger","release_date":"1984-04-11"},{"id":42,"title":"The Toxic Avenger","original_title":"The Toxic Avenger","release_date":"2025-08-29"},{"id":43,"title":"The Toxic Avenger Part II","original_title":"The Toxic Avenger Part II","release_date":"2023-01-01"}]}""")
            : null;
        var entry = new PackEntry { Id = "the-toxic-avenger", Kind = PackEntryKind.Film, Title = "The Toxic Avenger", Year = 2023 };

        var method = typeof(PackMetadataFetcher).GetMethod("SearchAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var hit = await (Task<TmdbSearchHit>)method.Invoke(fetcher, [entry, CancellationToken.None, false])!;
        Assert.Equal(42, hit.Id);
    }
}
