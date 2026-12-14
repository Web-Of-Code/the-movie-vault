namespace Vault.Core;

public enum MediaKind
{
    Film = 0,
    Episode = 1,
}

/// <summary>A video file found on disk. <see cref="RelativePath"/> is relative to the folder that was scanned.</summary>
public sealed record ScannedFile(
    string RelativePath,
    string FullPath,
    long Size,
    DateTime ModifiedUtc,
    ParsedName Parsed);

public static class MediaScanner
{
    /// <summary>
    /// Every video file under <paramref name="folder"/>, skipping hidden folders (such as a pack's .cache)
    /// and sample clips. Folders named in <paramref name="skipTopFolders"/> directly under <paramref name="folder"/>
    /// are left out too. Returns nothing when the folder does not exist.
    /// </summary>
    public static IReadOnlyList<ScannedFile> Scan(string folder, IReadOnlyCollection<string>? skipTopFolders = null)
    {
        var results = new List<ScannedFile>();
        if (!Directory.Exists(folder))
            return results;

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System,
        };

        foreach (string path in Directory.EnumerateFiles(folder, "*", options))
        {
            if (!FilenameParser.IsVideo(path))
                continue;
            string relative = VaultPaths.ToStored(folder, path);
            string[] segments = relative.Split('/');
            if (segments.Any(segment => segment.StartsWith('.')))
                continue;
            if (skipTopFolders is not null && segments.Length > 1
                && skipTopFolders.Contains(segments[0], StringComparer.OrdinalIgnoreCase))
                continue;
            if (IsSample(path))
                continue;

            var info = new FileInfo(path);
            results.Add(new ScannedFile(relative, path, info.Length, info.LastWriteTimeUtc, FilenameParser.Parse(relative)));
        }

        results.Sort((a, b) => string.CompareOrdinal(a.RelativePath, b.RelativePath));
        return results;
    }

    private static bool IsSample(string path)
    {
        string name = Path.GetFileNameWithoutExtension(path);
        return name.Equals("sample", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith("-sample", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".sample", StringComparison.OrdinalIgnoreCase);
    }
}
