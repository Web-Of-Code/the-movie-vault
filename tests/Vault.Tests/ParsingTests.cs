using Vault.Core;

namespace Vault.Tests;

public class ParsingTests
{
    [Theory]
    [InlineData("X-Men: The Last Stand", "x men the last stand")]
    [InlineData("X-Men.The.Last.Stand", "x men the last stand")]
    [InlineData("X-Men '97", "x men 97")]
    [InlineData("X-Men ’97", "x men 97")]
    [InlineData("Deadpool & Wolverine", "deadpool and wolverine")]
    [InlineData("Deadpool and Wolverine", "deadpool and wolverine")]
    [InlineData("  Pokémon:  The Movie ", "pokemon the movie")]
    [InlineData("", "")]
    public void Normalize(string input, string expected) => Assert.Equal(expected, TitleText.Normalize(input));

    [Theory]
    [InlineData("X-Men (2000).mkv", "X-Men", 2000)]
    [InlineData("X-Men (2000)/X-Men (2000).mkv", "X-Men", 2000)]
    [InlineData("X2.2003.1080p.BluRay.x264.mkv", "X2", 2003)]
    [InlineData("X-Men.Days.of.Future.Past.2014.2160p.UHD.mkv", "X-Men Days of Future Past", 2014)]
    [InlineData("X-Men The Last Stand (2006)/movie.mkv", "X-Men The Last Stand", 2006)]
    [InlineData("Blade Runner 2049 (2017).mkv", "Blade Runner 2049", 2017)]
    [InlineData("Logan.mkv", "Logan", null)]
    [InlineData("Logan.1080p.WEB-DL.mkv", "Logan", null)]
    [InlineData("Deadpool & Wolverine (2024).mp4", "Deadpool & Wolverine", 2024)]
    public void ParseFilm(string path, string title, int? year)
    {
        ParsedName parsed = FilenameParser.Parse(path);
        Assert.False(parsed.IsEpisode);
        Assert.Equal(title, parsed.Title);
        Assert.Equal(year, parsed.Year);
    }

    [Fact]
    public void ParseEdition()
    {
        ParsedName parsed = FilenameParser.Parse("X-Men Days of Future Past (2014) {edition-Rogue Cut}.mkv");
        Assert.Equal("X-Men Days of Future Past", parsed.Title);
        Assert.Equal(2014, parsed.Year);
        Assert.Equal("Rogue Cut", parsed.Edition);
    }

    [Theory]
    [InlineData("X-Men '97/Season 01/X-Men '97 - S01E01 - To Me, My X-Men.mkv", "X-Men '97", 1, 1, null)]
    [InlineData("X-Men '97 (2024)/Season 1/S01E03.mkv", "X-Men '97", 1, 3, null)]
    [InlineData("X-Men.97.S01E09E10.1080p.mkv", "X-Men 97", 1, 9, 10)]
    [InlineData("X-Men '97/Season 02/05 - Title.mkv", "X-Men '97", 2, 5, null)]
    [InlineData("X-Men '97/X-Men '97 1x04.mkv", "X-Men '97", 1, 4, null)]
    [InlineData("X-Men '97/Specials/X-Men '97 - S00E01.mkv", "X-Men '97", 0, 1, null)]
    public void ParseEpisode(string path, string show, int season, int episode, int? end)
    {
        ParsedName parsed = FilenameParser.Parse(path);
        Assert.True(parsed.IsEpisode);
        Assert.Equal(show, parsed.Title);
        Assert.Equal(season, parsed.Season);
        Assert.Equal(episode, parsed.Episode);
        Assert.Equal(end, parsed.EpisodeEnd);
    }

    [Fact]
    public void RootIsFoundFromTheAppAndToolsFolders()
    {
        string vault = Path.Combine(Path.GetTempPath(), "vault-root-" + Guid.NewGuid().ToString("N")[..6]);
        try
        {
            Directory.CreateDirectory(Path.Combine(vault, "App"));
            Directory.CreateDirectory(Path.Combine(vault, "Tools"));
            Assert.Equal(vault, VaultPaths.FindRoot(Path.Combine(vault, "App")));      // by folder name, before Packs exists
            Directory.CreateDirectory(Path.Combine(vault, "Packs"));
            Assert.Equal(vault, VaultPaths.FindRoot(Path.Combine(vault, "App") + Path.DirectorySeparatorChar));
            Assert.Equal(vault, VaultPaths.FindRoot(Path.Combine(vault, "Tools")));
            Assert.Equal(vault, VaultPaths.FindRoot(vault));
        }
        finally
        {
            Directory.Delete(vault, recursive: true);
        }
    }

    [Fact]
    public void StoredPathsAreRelativeWithForwardSlashes()
    {
        string root = Path.Combine(Path.GetTempPath(), "vault-root");
        string full = Path.Combine(root, "Packs", "xmen", "Films", "X2 (2003).mkv");
        string stored = VaultPaths.ToStored(root, full);
        Assert.Equal("Packs/xmen/Films/X2 (2003).mkv", stored);
        Assert.Equal(full, VaultPaths.FromStored(root, stored));
    }
}
