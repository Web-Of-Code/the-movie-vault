using System.Collections.Concurrent;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Media.Imaging;
using Vault.Library;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace Vault.App.Services;

/// <summary>
/// Smaller copies of the cached TMDB artwork, so moving around never reads a 4K backdrop from a slow (USB) drive.
/// Copies live next to the originals in a "sized" subfolder of the pack's art cache (pack data only, never media):
/// <c>.cache/art/&lt;entry&gt;/sized/backdrop-1920.jpg</c>. A copy is used once it exists and is newer than its source;
/// until then the original is used and a copy is made in the background.
/// Decoded hero backdrops are also kept in a small in-memory cache, decoded off the screen before they are shown.
/// </summary>
public static class ArtCache
{
    public const int BackdropWidth = 1920, PosterWidth = 420, SeasonWidth = 420;

    private const int MemoryLimit = 14;

    private static readonly ConcurrentDictionary<string, byte> Pending = new(StringComparer.OrdinalIgnoreCase);
    private static readonly SemaphoreSlim OneAtATime = new(1, 1);
    private static readonly Dictionary<string, Task<BitmapImage?>> Decoded = new(StringComparer.OrdinalIgnoreCase);
    private static readonly LinkedList<string> DecodedOrder = new();

    /// <summary>
    /// A client's wing (phase 104): the server URL of an image this computer does not have yet, and how to download
    /// it. Null outside a client's wing.
    /// </summary>
    public static Vault.Master.RemoteMaster? Remote { get; set; }

    /// <summary>
    /// Where to show an image from: the local file, or (a client's wing, not downloaded yet) its URL on the server,
    /// while the file is downloaded in the background for next time.
    /// </summary>
    public static Uri Source(string path)
    {
        if (Remote is { } remote && !File.Exists(path) && remote.ImageUrlFor(path) is { } url)
        {
            _ = Task.Run(() => remote.FetchImageAsync(path));
            return new Uri(url);
        }
        return new Uri(path);
    }

    /// <summary>The sized copy of <paramref name="source"/> if it is ready, else the original (and a copy is queued).</summary>
    public static string For(string source, int width)
    {
        string sized = SizedPath(source, width);
        try
        {
            if (File.Exists(sized) && File.GetLastWriteTimeUtc(sized) >= File.GetLastWriteTimeUtc(source))
                return sized;
        }
        catch (IOException)
        {
            return source;
        }
        Queue(source, width);
        return source;
    }

    /// <summary>Makes every missing copy for the catalog in the background (first run after a fetch).</summary>
    public static Task WarmAsync(Catalog catalog) => Task.Run(async () =>
    {
        var jobs = new List<(string, int)>();
        foreach (TitleCard card in catalog.Titles)
        {
            if (card.BackdropPath is { } b) jobs.Add((b, BackdropWidth));
            if (card.PosterPath is { } p) jobs.Add((p, PosterWidth));
            foreach (SeasonInfo season in card.Seasons)
                if (season.PosterPath is { } s) jobs.Add((s, SeasonWidth));
        }
        foreach ((string source, int width) in jobs)
            await MakeAsync(source, width);
    });

    /// <summary>
    /// A hero backdrop, decoded before it is shown. Repeated and neighbouring requests share one decode;
    /// the last <see cref="MemoryLimit"/> stay in memory. Must be called on the UI thread.
    /// </summary>
    public static Task<BitmapImage?> BackdropAsync(string source)
    {
        if (Remote is { } remote && !File.Exists(source))
            return FetchThenDecodeAsync(remote, source);
        string path = For(source, BackdropWidth);
        if (Decoded.TryGetValue(path, out Task<BitmapImage?>? existing))
        {
            DecodedOrder.Remove(path);
            DecodedOrder.AddFirst(path);
            return existing;
        }
        Task<BitmapImage?> task = DecodeAsync(path, BackdropWidth);
        Decoded[path] = task;
        DecodedOrder.AddFirst(path);
        while (DecodedOrder.Count > MemoryLimit)
        {
            Decoded.Remove(DecodedOrder.Last!.Value);
            DecodedOrder.RemoveLast();
        }
        return task;
    }

    /// <summary>Forgets decoded backdrops (after a rescan or refetch may have changed the files).</summary>
    public static void ClearMemory()
    {
        Decoded.Clear();
        DecodedOrder.Clear();
    }

    /// <summary>A client's backdrop not downloaded yet: download it (the server sends its 1920-pixel copy), then decode.</summary>
    private static async Task<BitmapImage?> FetchThenDecodeAsync(Vault.Master.RemoteMaster remote, string source) =>
        await Task.Run(() => remote.FetchImageAsync(source)) ? await BackdropAsync(source) : null;

    private static async Task<BitmapImage?> DecodeAsync(string path, int width)
    {
        try
        {
            // The file is read off the UI thread; the decode itself runs on XAML's own decoder threads.
            byte[] bytes = await Task.Run(() => File.ReadAllBytes(path));
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(bytes.AsBuffer());
            stream.Seek(0);
            var bitmap = new BitmapImage { DecodePixelWidth = width, DecodePixelType = DecodePixelType.Logical };
            await bitmap.SetSourceAsync(stream);
            return bitmap;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }

    private static string SizedPath(string source, int width) =>
        Path.Combine(Path.GetDirectoryName(source)!, "sized", $"{Path.GetFileNameWithoutExtension(source)}-{width}.jpg");

    private static void Queue(string source, int width)
    {
        if (Pending.TryAdd(SizedPath(source, width), 0))
            _ = Task.Run(() => MakeAsync(source, width));
    }

    /// <summary>Writes the sized copy if it is missing or older than its source. Never throws.</summary>
    private static async Task MakeAsync(string source, int width)
    {
        string sized = SizedPath(source, width);
        await OneAtATime.WaitAsync();
        try
        {
            if (!File.Exists(source))
                return;
            if (File.Exists(sized) && File.GetLastWriteTimeUtc(sized) >= File.GetLastWriteTimeUtc(source))
                return;
            byte[] bytes = await File.ReadAllBytesAsync(source);
            using var input = new InMemoryRandomAccessStream();
            await input.WriteAsync(bytes.AsBuffer());
            input.Seek(0);
            BitmapDecoder decoder = await BitmapDecoder.CreateAsync(input);
            if (decoder.PixelWidth <= width)
                return; // Already small: the original is used as it is.
            uint height = (uint)Math.Round(decoder.PixelHeight * (double)width / decoder.PixelWidth);
            SoftwareBitmap pixels = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore,
                new BitmapTransform { ScaledWidth = (uint)width, ScaledHeight = height, InterpolationMode = BitmapInterpolationMode.Fant },
                ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage);

            using var output = new InMemoryRandomAccessStream();
            var options = new BitmapPropertySet { ["ImageQuality"] = new BitmapTypedValue(0.88, Windows.Foundation.PropertyType.Single) };
            BitmapEncoder encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, output, options);
            encoder.SetSoftwareBitmap(pixels);
            await encoder.FlushAsync();

            byte[] result = new byte[output.Size];
            output.Seek(0);
            await output.ReadAsync(result.AsBuffer(), (uint)output.Size, InputStreamOptions.None);
            Directory.CreateDirectory(Path.GetDirectoryName(sized)!);
            string temp = sized + ".tmp";
            await File.WriteAllBytesAsync(temp, result);
            File.Move(temp, sized, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException or ArgumentException)
        {
            // A bad or locked file keeps using its original.
        }
        finally
        {
            OneAtATime.Release();
            Pending.TryRemove(sized, out _);
        }
    }
}
