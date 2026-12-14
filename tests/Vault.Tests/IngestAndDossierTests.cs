using Vault.Core;
using Vault.Library;
using Vault.Packs;

namespace Vault.Tests;

public class IngestTests
{
    private static string Drop(TempVault vault, string relative, int bytes = 16)
    {
        string full = Path.Combine(vault.Paths.IncomingDir, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, new byte[bytes]);
        return full;
    }

    [Theory]
    [InlineData("X-Men: The Last Stand", "X-Men - The Last Stand")]
    [InlineData("X-Men '97", "X-Men '97")]
    [InlineData("What? <Really>.", "What Really")]
    public void SafeName(string title, string expected) => Assert.Equal(expected, Ingest.SafeName(title));

    [Fact]
    public void FilmsAndEpisodesAreRenamedIntoTheirPack()
    {
        using var vault = new TempVault();
        Drop(vault, "X-Men.The.Last.Stand.2006.1080p.BluRay.x264.mkv");
        Drop(vault, "X-Men.The.Last.Stand.2006.1080p.BluRay.x264.en.srt");
        Drop(vault, "X-Men.The.Last.Stand.2006.1080p.BluRay.x264.spa.forced.srt");
        Drop(vault, "Days of Future Past (2014) {edition-Rogue Cut}.MP4");
        Drop(vault, "X-Men.97.S01E09E10.WEB.mkv");
        Drop(vault, "X-Men '97/Season 01/03.mkv");
        Drop(vault, "notes.txt");

        var results = Ingest.Run(vault.Paths, _ => true);

        Assert.All(results, r => Assert.Equal(IngestStatus.Moved, r.Status));
        Assert.Equal(4, results.Count);
        string films = Path.Combine(vault.PackDir, "Films");
        string series = Path.Combine(vault.PackDir, "Series", "X-Men '97", "Season 01");
        Assert.True(File.Exists(Path.Combine(films, "X-Men - The Last Stand (2006)", "X-Men - The Last Stand (2006).mkv")));
        Assert.True(File.Exists(Path.Combine(films, "X-Men - The Last Stand (2006)", "X-Men - The Last Stand (2006).en.srt")));
        Assert.True(File.Exists(Path.Combine(films, "X-Men - The Last Stand (2006)", "X-Men - The Last Stand (2006).spa.forced.srt")));
        Assert.True(File.Exists(Path.Combine(films, "X-Men - Days of Future Past (2014)", "X-Men - Days of Future Past (2014) {edition-Rogue Cut}.mp4")));
        Assert.True(File.Exists(Path.Combine(series, "X-Men '97 - S01E09-E10.mkv")));
        Assert.True(File.Exists(Path.Combine(series, "X-Men '97 - S01E03.mkv")));
        Assert.Equal(["notes.txt"], Directory.GetFiles(vault.Paths.IncomingDir).Select(Path.GetFileName));
        Assert.Empty(Directory.GetDirectories(vault.Paths.IncomingDir)); // emptied folders are tidied away

        // The renamed files scan back to the right entries.
        var db = new LibraryDb(vault.Paths.DatabasePath);
        PackScanReport scan = PackIndexer.ScanAll(vault.Paths, db).Single();
        Assert.Empty(scan.Unmatched);
        Assert.Equal(["dofp", "last-stand", "xmen-97", "xmen-97"], scan.Items.Select(i => i.EntryId).Order());
        Assert.Contains(scan.Items, i => i is { EntryId: "xmen-97", Episode: 9, EpisodeEnd: 10 });
    }

    [Fact]
    public void UnknownDuplicateAndBusyFilesStayInIncoming()
    {
        using var vault = new TempVault();
        vault.AddMedia("Films/Logan (2017)/Logan (2017).mkv");
        string dup = Drop(vault, "Logan.2017.mkv");
        string unknown = Drop(vault, "Blade Runner (1982).mkv");
        string busy = Drop(vault, "X2 (2003).mkv");

        var results = Ingest.Run(vault.Paths, f => f != busy);

        Assert.Equal(IngestStatus.Duplicate, results.Single(r => r.Source == dup).Status);
        Assert.Equal(IngestStatus.Unmatched, results.Single(r => r.Source == unknown).Status);
        Assert.Contains("Blade Runner", results.Single(r => r.Source == unknown).Message);
        Assert.Equal(IngestStatus.NotReady, results.Single(r => r.Source == busy).Status);
        Assert.True(File.Exists(dup) && File.Exists(unknown) && File.Exists(busy));
    }

    [Fact]
    public void FreshFilesAreNotReady()
    {
        using var vault = new TempVault();
        string file = Drop(vault, "X2 (2003).mkv");
        Assert.False(Ingest.IsReady(file)); // just written
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow - TimeSpan.FromMinutes(1));
        Assert.True(Ingest.IsReady(file));
        using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.False(Ingest.IsReady(file)); // still open in the copying program
    }
}

public class DossierTests
{
    [Fact]
    public void XmenDossiersLoadCleanly()
    {
        LoadedPack pack = PackLoader.Load(Path.Combine(TempVault.RepoPacks, "xmen"));
        Loaded<PackDossiers> dossiers = PackExtras.LoadDossiers(pack);
        Assert.Empty(dossiers.Errors);
        Assert.True(dossiers.Value!.Characters.Count >= 25);
    }

    [Theory]
    [InlineData("Logan / X-24", "wolverine")]
    [InlineData("Logan", "wolverine")]
    [InlineData("Professor Charles Xavier", "professor-x")]
    [InlineData("Jean Grey (voice)", "jean-grey")]
    [InlineData("Raven / Mystique", "mystique")]
    [InlineData("Ororo Munroe / Storm (voice)", "storm")]
    [InlineData("Peter Rasputin / Colossus", "colossus")]
    [InlineData("Angel Salvadore", null)]   // a different mutant: one-word names must match a whole part
    [InlineData("Logan's Driver", null)]
    [InlineData("", null)]
    public void CastCreditsMatchDossiers(string character, string? expected)
    {
        PackDossiers dossiers = PackExtras.LoadDossiers(PackLoader.Load(Path.Combine(TempVault.RepoPacks, "xmen"))).Value!;
        Dossier? match = dossiers.Characters.FirstOrDefault(d => DossierMatcher.Matches(d, character));
        Assert.Equal(expected, match?.Id);
    }

    [Fact]
    public void TitleDossiersFollowBillingAndAppearsIn()
    {
        using var vault = new TempVault();
        vault.AddMedia("Films/Logan (2017).mkv");
        vault.AddMedia("Series/X-Men '97/Season 01/X-Men '97 - S01E01.mkv");
        string meta = Path.Combine(vault.PackDir, ".cache", "metadata");
        Directory.CreateDirectory(Path.Combine(meta, "xmen-97"));
        File.WriteAllText(Path.Combine(meta, "logan.json"), """
            {"title":"Logan","credits":{"cast":[
              {"name":"Actor A","character":"Logan / X-24"},{"name":"Actor B","character":"Charles"},
              {"name":"Actor C","character":"Laura"},{"name":"Actor D","character":"X-24"},{"name":"Actor E","character":"Caliban"}]}}
            """);
        File.WriteAllText(Path.Combine(meta, "xmen-97", "season-01.json"), """
            {"season_number":1,"credits":{"cast":[{"name":"Voice A","character":"Storm (voice)"}]},
             "episodes":[{"episode_number":1,"name":"One","guest_stars":[{"name":"Voice B","character":"Bishop (voice)"}]}]}
            """);
        var db = new LibraryDb(vault.Paths.DatabasePath);
        PackIndexer.ScanAll(vault.Paths, db);
        Catalog catalog = CatalogBuilder.Build(vault.Paths, db);
        PackDossiers dossiers = PackExtras.LoadDossiers(PackLoader.Load(Path.Combine(TempVault.RepoPacks, "xmen"))).Value!;

        TitleCard logan = catalog.Find("xmen", "logan")!;
        var forLogan = DossierMatcher.For(dossiers, "", logan);
        Assert.Equal(["wolverine", "x-23"], forLogan.Select(m => m.Dossier.Id)); // "Charles" alone is not a dossier name
        Assert.Equal(["Actor A", "Actor D"], forLogan[0].Actors);               // both Wolverines

        TitleCard show = catalog.Find("xmen", "xmen-97")!;
        var forEpisode = DossierMatcher.For(dossiers, "", show, show.Seasons[0].Episodes[0]);
        Assert.Equal(["bishop", "storm", "morph"], forEpisode.Select(m => m.Dossier.Id)); // guest, regular, then appearsIn
        Assert.Empty(forEpisode[2].Actors);
    }

    [Fact]
    public void ASharedCodenameGivesWayToThePersonNamedInTheSameCredit()
    {
        Dossier Card(string id, string codename, params string[] matches) => new() { Id = id, Codename = codename, Matches = [.. matches] };
        var dossiers = new List<Dossier> { Card("damian", "Robin", "Damian Wayne"), Card("carrie", "Robin", "Carrie Kelley"), Card("bruce", "Batman", "Bruce Wayne") };
        Assert.Equal("carrie", DossierMatcher.Best(dossiers, "Robin / Carrie Kelley (voice)")?.Id);
        Assert.Equal("damian", DossierMatcher.Best(dossiers, "Robin (voice)")?.Id);
        Assert.Equal("damian", DossierMatcher.Best(dossiers, "Damian Wayne / Robin")?.Id);
        // A codename only one card carries still wins in credit order, as before.
        Assert.Equal("bruce", DossierMatcher.Best(dossiers, "Batman / Carrie Kelley")?.Id);
    }

    [Fact]
    public void ACardLimitedToSomeTitlesTakesCreditsOnlyThere()
    {
        var variant = new Dossier { Id = "gm-batman", Codename = "Batman", Matches = ["Kirk Langstrom"], OnlyIn = ["gods"], AppearsIn = ["gods"] };
        var bruce = new Dossier { Id = "bruce", Codename = "Batman", Matches = ["Bruce Wayne"] };
        var dossiers = new PackDossiers { Characters = [bruce, variant] };
        TitleCard Film(string id) => new()
        {
            PackId = "p", Entry = new PackEntry { Id = id, Title = id }, Title = id,
            Cast = [new CastMember("Actor", "Batman / Kirk Langstrom (voice)")],
        };
        Assert.Equal(["gm-batman"], DossierMatcher.For(dossiers, "", Film("gods")).Select(m => m.Dossier.Id));
        Assert.Equal(["bruce"], DossierMatcher.For(dossiers, "", Film("other")).Select(m => m.Dossier.Id));
    }
}
