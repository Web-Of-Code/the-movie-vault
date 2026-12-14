using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace Vault.Master;

/// <summary>
/// Vault Mobile's own files (phase 107): the web app in <c>src/Vault.Master/mobile/</c>, built into this assembly and
/// served by the TV server at <c>/app/</c>. They need no token: they hold no data, only the app that asks for it.
/// </summary>
public static class MobileApp
{
    public const string Prefix = "/app/";

    /// <summary>The text that <see cref="Version"/> replaces in the app's files (the service worker's cache name).</summary>
    public const string VersionMarker = "__VAULT_MOBILE_VERSION__";

    private const string ResourcePrefix = "mobile/";

    private static readonly Lazy<(Dictionary<string, byte[]> Files, string Version)> Loaded = new(Load);

    /// <summary>The app's version: the first 12 hex digits of a SHA-256 over every file (a new build, a new version).</summary>
    public static string Version => Loaded.Value.Version;

    /// <summary>The app's file names ("index.html", "icons/icon-192.png", ...).</summary>
    public static IReadOnlyCollection<string> Names => Loaded.Value.Files.Keys;

    /// <summary>
    /// A file of the app for a request path under <c>/app/</c> ("" or a folder: index.html). Null when there is no
    /// such file.
    /// </summary>
    public static (byte[] Body, string ContentType)? Find(string name)
    {
        if (name.Length == 0 || name.EndsWith('/'))
            name += "index.html";
        if (!Loaded.Value.Files.TryGetValue(name, out byte[]? body))
            return null;
        return (body, ContentType(name));
    }

    public static string ContentType(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".html" => "text/html; charset=utf-8",
        ".js" => "text/javascript; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        ".webmanifest" => "application/manifest+json",
        ".json" => "application/json; charset=utf-8",
        ".png" => "image/png",
        ".svg" => "image/svg+xml",
        ".ico" => "image/x-icon",
        _ => "application/octet-stream",
    };

    private static (Dictionary<string, byte[]>, string) Load()
    {
        Assembly assembly = typeof(MobileApp).Assembly;
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (string resource in assembly.GetManifestResourceNames().Order(StringComparer.Ordinal))
        {
            string name = resource.Replace('\\', '/');
            if (!name.StartsWith(ResourcePrefix, StringComparison.Ordinal))
                continue;
            using Stream stream = assembly.GetManifestResourceStream(resource)!;
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            files[name[ResourcePrefix.Length..]] = copy.ToArray();
        }
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach ((string name, byte[] body) in files.OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            hash.AppendData(Encoding.UTF8.GetBytes(name));
            hash.AppendData(body);
        }
        string version = Convert.ToHexString(hash.GetHashAndReset())[..12].ToLowerInvariant();
        byte[] marker = Encoding.UTF8.GetBytes(VersionMarker);
        foreach (string name in files.Keys.Where(n => n.EndsWith(".js", StringComparison.Ordinal) || n.EndsWith(".html", StringComparison.Ordinal)).ToList())
        {
            if (files[name].AsSpan().IndexOf(marker) >= 0)
                files[name] = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(files[name]).Replace(VersionMarker, version));
        }
        return (files, version);
    }
}
