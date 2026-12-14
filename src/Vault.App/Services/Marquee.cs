using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Vault.Master;
using Windows.UI;

namespace Vault.App.Services;

/// <summary>The master's Marquee look (Phase 41, direction B), shared by the hub and search pages.</summary>
public static class Marquee
{
    public static readonly Color Gold = Color.FromArgb(255, 0xD9, 0xB4, 0x4A);
    public static readonly Color Text = Color.FromArgb(255, 0xF5, 0xEF, 0xE0);
    public static readonly Color Muted = Color.FromArgb(255, 0xB5, 0xAD, 0x98);
    public static readonly Color Dim = Color.FromArgb(255, 0x8E, 0x84, 0x70);

    /// <summary>Windows' own Bahnschrift, used bold and condensed for headings (no font to bundle).</summary>
    public static FontFamily DisplayFont { get; } = new("Bahnschrift");

    /// <summary>The gold focus ring FocusRows shows on the focused element (a Border tagged "ring").</summary>
    public static Border Ring(double radius) => new()
    {
        Tag = "ring",
        Opacity = 0,
        BorderThickness = new Thickness(3),
        BorderBrush = new SolidColorBrush(Gold),
        CornerRadius = new CornerRadius(radius),
        IsHitTestVisible = false,
        OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(140) },
    };

    public static Color AccentOf(MasterVault vault) =>
        vault.Snapshot.Accent is { Length: 7 } hex && hex[0] == '#' ? EraPalette.Hex(hex) : Gold;

    public static Color Darken(Color color, double amount) => EraPalette.Mix(color, Colors.Black, amount);

    /// <summary>A brush from "#AARRGGBB".</summary>
    public static SolidColorBrush Brush(string argb) => new(Color.FromArgb(
        Convert.ToByte(argb.Substring(1, 2), 16), Convert.ToByte(argb.Substring(3, 2), 16),
        Convert.ToByte(argb.Substring(5, 2), 16), Convert.ToByte(argb.Substring(7, 2), 16)));

    /// <summary>Wing numbers on the hub and the wing curtain (WING II).</summary>
    public static string Roman(int n)
    {
        (int Value, string Numeral)[] numerals = [(1000, "M"), (900, "CM"), (500, "D"), (400, "CD"), (100, "C"), (90, "XC"), (50, "L"), (40, "XL"), (10, "X"), (9, "IX"), (5, "V"), (4, "IV"), (1, "I")];
        var result = new System.Text.StringBuilder();
        foreach (var (value, numeral) in numerals)
        {
            while (n >= value)
            {
                result.Append(numeral);
                n -= value;
            }
        }
        return result.ToString();
    }

    public static Style TileStyle => (Style)Application.Current.Resources["TileButtonStyle"];
}
