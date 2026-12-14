using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Vault.Library;
using Vault.Packs;
using Windows.UI;

namespace Vault.App.Services;

/// <summary>
/// Era-reactive theming. The glow gradient (focus rings, primary buttons, progress) and the page tint are shared
/// brushes in App.xaml; this blends them to the focused title's era palette from its pack's themes.json.
/// Titles without an era, or packs without themes.json, use the vault's own blue-violet.
/// </summary>
public static class EraPalette
{
    private static readonly Color DefaultAccent = Hex("#2F80FF"), DefaultAccent2 = Hex("#A23CFF"), DefaultTint = Hex("#0E1222");
    private static readonly TimeSpan BlendTime = TimeSpan.FromMilliseconds(380);

    private static DispatcherQueueTimer? _timer;
    private static (Color A, Color B, Color T) _from, _to, _now = (DefaultAccent, DefaultAccent2, DefaultTint);
    private static DateTime _started;

    /// <summary>The era currently shown (for the test pipe).</summary>
    public static string Current { get; private set; } = "default";

    /// <summary>Blends to the palette of the title's era.</summary>
    public static void Apply(TitleCard? card)
    {
        var (accent, accent2, tint, name) = PaletteFor(card);
        Current = name;
        StartBlend((accent, accent2, tint));
    }

    /// <summary>The era palette for a title, or the vault default.</summary>
    public static (Color Accent, Color Accent2, Color Tint, string Name) PaletteFor(TitleCard? card)
    {
        if (card?.Entry.Era is { } era
            && App.Session.Themes.TryGetValue(card.PackId, out PackThemes? themes)
            && themes.Eras.TryGetValue(era, out EraTheme? theme))
        {
            return (Hex(theme.Accent), Hex(theme.Accent2), theme.Tint is { } t ? Hex(t) : DefaultTint, era);
        }
        return (DefaultAccent, DefaultAccent2, DefaultTint, "default");
    }

    /// <summary>Placeholder poster colours for a title: its era's tint into a darkened accent.</summary>
    public static (Color Top, Color Bottom)? FallbackFor(TitleCard card)
    {
        var (accent, _, tint, name) = PaletteFor(card);
        if (name == "default")
            return null;
        return (Mix(accent, Colors.Black, 0.55), tint);
    }

    public static Color Hex(string hex) => Color.FromArgb(255,
        Convert.ToByte(hex.Substring(1, 2), 16), Convert.ToByte(hex.Substring(3, 2), 16), Convert.ToByte(hex.Substring(5, 2), 16));

    public static Color Mix(Color a, Color b, double t) => Color.FromArgb(255,
        (byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));

    private static void StartBlend((Color, Color, Color) target)
    {
        if (target == _to && _timer?.IsRunning == true)
            return;
        _from = _now;
        _to = target;
        _started = DateTime.UtcNow;
        if (_timer is null)
        {
            _timer = DispatcherQueue.GetForCurrentThread().CreateTimer();
            _timer.Interval = TimeSpan.FromMilliseconds(16);
            _timer.Tick += (_, _) => Step();
        }
        _timer.Start();
    }

    private static void Step()
    {
        double t = Math.Clamp((DateTime.UtcNow - _started) / BlendTime, 0, 1);
        double eased = 1 - Math.Pow(1 - t, 3);
        _now = (Mix(_from.A, _to.A, eased), Mix(_from.B, _to.B, eased), Mix(_from.T, _to.T, eased));

        var glow = (LinearGradientBrush)Application.Current.Resources["VaultGlowBrush"];
        glow.GradientStops[0].Color = _now.A;
        glow.GradientStops[1].Color = _now.B;
        ((SolidColorBrush)Application.Current.Resources["VaultTintBrush"]).Color = _now.T;
        if (t >= 1)
            _timer!.Stop();
    }
}
