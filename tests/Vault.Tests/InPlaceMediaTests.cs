using System.Text.Json;
using Vault.Core;
using Vault.Packs;

namespace Vault.Tests;

/// <summary>Packs that read the user's existing media folders where they are (Phase 7).</summary>
public class InPlaceMediaTests
{
    private const string Manifest = """
    {
      "schema": 1, "id": "mcu", "name": "MCU",
      "media": { "films": ["../../Movies", "../../xmen-vault-app"], "series": "../../TV Shows" },
      "orderings": [ { "id": "release", "name": "Release order" } ],
      "entries": [
        { "id": "thor", "kind": "Film", "title": "Thor", "year": 2011, "order": { "release": 1 } },
        { "id": "logan", "kind": "Film", "title": "Logan", "year": 2017, "order": { "release": 2 } },
        { "id": "ironheart", "kind": "Series", "title": "Ironheart", "year": 2025, "order": { "release": 3 } },
        { "id": "defenders", "kind": "Series", "title": "The Defenders", "year": 2017, "aliases": ["Marvel's The Defenders"], "order": { "release": 4 } }
      ]
    }
    """;

    [Fact]
    public void MediaOutsideThePackIsIndexedInPlaceAndNeverChanged()
    {
        using var vault = new TempVault();
        string packDir = Path.Combine(vault.Paths.PacksDir, "mcu");
        Directory.CreateDirectory(packDir);
        File.WriteAllText(Path.Combine(packDir, "pack.json"), Manifest);

        string[] media =
        [
            "Movies/Thor.2011.mkv",
            "xmen-vault-app/Logan.2017.mkv",
            "TV Shows/Ironheart - Season 1/Ironheart - S01E01 - Take Me Home.mkv",
            "TV Shows/Marvels.The.Defenders.S01/marvels.the.defenders.s01e01.mp4",
        ];
        var before = new Dictionary<string, (long, DateTime)>();
        foreach (string relative in media)
        {
            string full = Path.Combine(vault.Paths.Root, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllBytes(full, new byte[32]);
            File.SetLastWriteTimeUtc(full, new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            before[full] = (32, File.GetLastWriteTimeUtc(full));
        }

        var db = new LibraryDb(vault.Paths.DatabasePath);
        var reports = PackIndexer.ScanAll(vault.Paths, db);
        PackScanReport report = Assert.Single(reports, r => r.PackId == "mcu");

        Assert.Empty(report.Unmatched);
        Assert.Equal(4, report.Items.Count);
        Assert.Contains(report.Items, i => i.RelativePath == "../../Movies/Thor.2011.mkv" && i.EntryId == "thor");
        Assert.Contains(report.Items, i => i.RelativePath == "../../xmen-vault-app/Logan.2017.mkv" && i.EntryId == "logan");
        Assert.Contains(report.Items, i => i.EntryId == "ironheart" && i.Season == 1 && i.Episode == 1);
        Assert.Contains(report.Items, i => i.EntryId == "defenders" && i.Episode == 1);

        LoadedPack pack = PackLoader.LoadAll(vault.Paths).Single(p => p.Manifest?.Id == "mcu");
        foreach (LibraryItem item in report.Items)
            Assert.True(File.Exists(VaultPaths.FromStored(pack.Directory, item.RelativePath)), item.RelativePath);

        // Scanning reads only: every file keeps its size and time, and no folders appear next to the media.
        foreach (var (full, (size, time)) in before)
        {
            Assert.Equal(size, new FileInfo(full).Length);
            Assert.Equal(time, File.GetLastWriteTimeUtc(full));
        }
        Assert.False(Directory.Exists(Path.Combine(packDir, "Films")));
        Assert.False(Directory.Exists(Path.Combine(packDir, "Series")));
    }

    [Fact]
    public void StoredPathsSurviveMovingTheVault()
    {
        using var vault = new TempVault();
        string packDir = Path.Combine(vault.Paths.PacksDir, "mcu");
        Directory.CreateDirectory(packDir);
        File.WriteAllText(Path.Combine(packDir, "pack.json"), Manifest);
        string file = Path.Combine(vault.Paths.Root, "Movies", "Thor.2011.mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, new byte[8]);

        LoadedPack pack = PackLoader.Load(packDir);
        string stored = VaultPaths.ToStored(pack.Directory, file);
        Assert.Equal("../../Movies/Thor.2011.mkv", stored);

        // The same stored path resolves under any other vault root.
        string elsewhere = Path.Combine(Path.GetTempPath(), "moved-vault", "Packs", "mcu");
        Assert.Equal(Path.Combine(Path.GetTempPath(), "moved-vault", "Movies", "Thor.2011.mkv"), VaultPaths.FromStored(elsewhere, stored));
    }

    [Fact]
    public void MediaFoldersMustBeRelativeAndInsideTheVault()
    {
        var manifest = JsonSerializer.Deserialize<PackManifest>(Manifest, VaultConfig.JsonOptions)!;
        Assert.Equal(["../../Movies", "../../xmen-vault-app"], manifest.Media.Films);
        Assert.Equal(["../../TV Shows"], manifest.Media.Series);
        Assert.Empty(PackLoader.Validate(manifest));

        manifest.Media.Films = [@"D:\Movies"];
        Assert.Contains(PackLoader.Validate(manifest), e => e.Contains("must be relative"));

        using var vault = new TempVault();
        string packDir = Path.Combine(vault.Paths.PacksDir, "mcu");
        Directory.CreateDirectory(packDir);
        File.WriteAllText(Path.Combine(packDir, "pack.json"), Manifest.Replace("../../Movies", "../../../Movies"));
        LoadedPack pack = PackLoader.LoadAll(vault.Paths).Single(p => p.Manifest?.Id == "mcu");
        Assert.False(pack.IsValid);
        Assert.Contains(pack.Errors, e => e.Contains("outside the vault"));
    }

    [Fact]
    public void OldSingleFolderManifestsStillLoad()
    {
        LoadedPack pack = PackLoader.Load(Path.Combine(TempVault.RepoPacks, "xmen"));
        Assert.Equal(["Films"], pack.Manifest!.Media.Films);
        Assert.Equal(Path.Combine(pack.Directory, "Films"), pack.FilmsDir);
        Assert.Single(pack.SeriesDirs);
    }

    // The user's real show folder layouts: nested and flat seasons, season markers on show folders, mixed case.
    [Theory]
    [InlineData("Agatha All Along - Season 1/Agatha All Along - S01E09 - Maiden Mother Crone.mkv", "Agatha All Along", 1, 9)]
    [InlineData("Daredevil (2015) S01-S03/Daredevil (2015) S02/Daredevil (2015) - S02E11 - .380 (1080p DSNP WEB-DL x265 Ghost).mkv", "Daredevil", 2, 11)]
    [InlineData("Daredevil.Born.Again.S01/Daredevil.Born.Again.S01E03.1080p.DSNP.WEB-DL.H264-NTB.mkv", "Daredevil Born Again", 1, 3)]
    [InlineData("Eyes of Wakanda - Season 1/Eyes of Wakanda - S01E02 - Legends and Lies.mkv", "Eyes of Wakanda", 1, 2)]
    [InlineData("Hawkeye (2021) Season 1/Hawkeye.S01E04.Partners,.Am.I.Right.2160p.10bit.DSNP.WEB-DL.DDP5.1.HEVC-Vyndros.mkv", "Hawkeye", 1, 4)]
    [InlineData("Ironheart - Season 1/Ironheart - S01E03 - We in Danger, Girl.mkv", "Ironheart", 1, 3)]
    [InlineData("Loki/Loki (2021) Season 2 S02/Loki (2021) - S02E03 - 1893 (1080p DSNP WEB-DL x265 Silence).mkv", "Loki", 2, 3)]
    [InlineData("Marvels.The.Defenders.S01/marvels.the.defenders.s01e07.mp4", "Marvels The Defenders", 1, 7)]
    [InlineData("Moon Knight (2022) Season 1 S01/Moon Knight (2022) - S01E06 - Gods and Monsters (1080p BluRay x265 Silence).mkv", "Moon Knight", 1, 6)]
    [InlineData("Ms.Marvel.S01/Ms.Marvel.S01E05.mp4", "Ms Marvel", 1, 5)]
    [InlineData("She-Hulk.Attorney.at.Law.S01/She-Hulk.Attorney.At.Law.S01E09.mp4", "She-Hulk Attorney at Law", 1, 9)]
    [InlineData("The Falcon and The Winter Soldier (2021) Season 1 S01/The Falcon and The Winter Soldier (2021) - S01E02 - The Star-Spangled Man (1080p BluRay x265 Silence).mkv", "The Falcon and The Winter Soldier", 1, 2)]
    [InlineData("The Punisher (2017)/The Punisher (2017) S02/The Punisher (2017) - S02E13 - The Whirlwind (1080p DSNP WEB-DL x265 Ghost).mkv", "The Punisher", 2, 13)]
    [InlineData("WandaVision (2021)/WandaVision (2021) - S01E09 - The Series Finale (1080p DSNP WEB-DL x265 Silence).mkv", "WandaVision", 1, 9)]
    [InlineData("Wonder Man - Season 1/Wonder Man - S01E08 - Yucca Valley.mkv", "Wonder Man", 1, 8)]
    public void RealShowFoldersParse(string path, string show, int season, int episode)
    {
        ParsedName parsed = FilenameParser.Parse(path);
        Assert.Equal(show, parsed.Title);
        Assert.Equal(season, parsed.Season);
        Assert.Equal(episode, parsed.Episode);
    }

    [Theory]
    [InlineData("A.Marvel.Television.Special.Presentation.The.Punisher.One.Last.Kill.2026.mkv", "A Marvel Television Special Presentation The Punisher One Last Kill", 2026)]
    [InlineData("Captain America Brave New World 2025.mkv", "Captain America Brave New World", 2025)]
    [InlineData("Iron.Man.2008.REMASTERED.mkv", "Iron Man", 2008)]
    [InlineData("Spider-Man.2.2004.mp4", "Spider-Man 2", 2004)]
    [InlineData("Werewolf.By.Night.In.Color.2023.mkv", "Werewolf By Night In Color", 2023)]
    [InlineData("X Men Dark Phoenix 2019.mkv", "X Men Dark Phoenix", 2019)]
    [InlineData("x2.x-men.united.2003.mkv", "x2 x-men united", 2003)]
    public void RealFilmNamesParse(string path, string title, int year)
    {
        ParsedName parsed = FilenameParser.Parse(path);
        Assert.Null(parsed.Episode);
        Assert.Equal(title, parsed.Title);
        Assert.Equal(year, parsed.Year);
    }
}
