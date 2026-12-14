using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Vault.Library;
using Windows.UI;

namespace Vault.App.Controls;

/// <summary>
/// Comic-book style character cards: halftone dots, a slanted caption bar in the era's glow, a stamp
/// ("CLASSIFIED" unless the pack's labels say otherwise).
/// Small cards line up on pause; the big one opens with A.
/// </summary>
public static class DossierCards
{
    public const double CardWidth = 270, CardHeight = 168;

    private static string HalftonePath => Path.Combine(AppContext.BaseDirectory, "Assets", "Halftone.png");

    public static Button Card(DossierMatch match)
    {
        var grid = new Grid { Width = CardWidth, Height = CardHeight };
        grid.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = new SolidColorBrush(Color.FromArgb(0xF0, 0x10, 0x13, 0x1E)),
            BorderBrush = Tiles.Res("VaultGlowBrush"),
            BorderThickness = new Thickness(3),
            Child = Halftone(0.10),
        });

        var body = new StackPanel { Margin = new Thickness(16, 14, 16, 12), Spacing = 6 };
        body.Children.Add(Caption(match.Dossier.Codename, 21, CardWidth - 32));
        if (match.Dossier.RealName is { } real)
            body.Children.Add(Tiles.Text(real, 17, FontWeights.SemiBold, "VaultTextBrush"));
        body.Children.Add(Tiles.Text(match.Actors.Count > 0 ? $"{match.Labels.PlayedBy} {string.Join(", ", match.Actors)}" : match.Labels.InThisStory, 15, FontWeights.Normal, "VaultMutedBrush"));
        if (match.Dossier.Powers.Count > 0)
            body.Children.Add(Tiles.Text(string.Join(" · ", match.Dossier.Powers.Take(2)), 15, FontWeights.Normal, "VaultMutedBrush"));
        grid.Children.Add(body);

        if (match.ImagePath is { } image)
        {
            grid.Children.Add(new Border
            {
                Width = 64, Height = 64, CornerRadius = new CornerRadius(32), Margin = new Thickness(0, 12, 12, 0),
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
                BorderBrush = Tiles.Res("VaultGlowBrush"), BorderThickness = new Thickness(2),
                Child = Tiles.Image(image, 128),
            });
        }

        grid.Children.Add(new Border
        {
            Tag = "ring", CornerRadius = new CornerRadius(11), BorderThickness = new Thickness(3), Margin = new Thickness(-5),
            BorderBrush = new SolidColorBrush(Colors.White), Opacity = 0, IsHitTestVisible = false,
        });

        var button = new Button { Style = (Style)Application.Current.Resources["TileButtonStyle"], Content = grid };
        AutomationProperties.SetName(button, $"Dossier {match.Dossier.Codename}");
        return button;
    }

    /// <summary>The full dossier: picture or monogram on the left, everything known on the right.</summary>
    public static UIElement Detail(DossierMatch match, int index, int count)
    {
        var d = match.Dossier;
        var labels = match.Labels;
        var root = new Grid { Width = 1240, Height = 600 };
        root.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(14),
            Background = new SolidColorBrush(Color.FromArgb(0xF7, 0x0D, 0x10, 0x1A)),
            BorderBrush = Tiles.Res("VaultGlowBrush"),
            BorderThickness = new Thickness(4),
            Child = Halftone(0.08),
        });

        var columns = new Grid { Margin = new Thickness(44), ColumnSpacing = 48 };
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(360) });
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // Left: the picture, else a big monogram in a halftone disc.
        var portrait = new Grid { Width = 340, Height = 340, VerticalAlignment = VerticalAlignment.Top };
        portrait.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(170), Background = Tiles.Res("VaultGlowBrush"), Opacity = 0.9,
        });
        portrait.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(170), Margin = new Thickness(8),
            Background = new SolidColorBrush(Color.FromArgb(0xFF, 0x0D, 0x10, 0x1A)),
            Child = match.ImagePath is { } image
                ? Tiles.Image(image, 680)
                : new Grid
                {
                    Children =
                    {
                        Halftone(0.22),
                        new TextBlock
                        {
                            Text = Monogram(d.Codename), FontSize = 190, FontWeight = FontWeights.Black,
                            FontFamily = (FontFamily)Application.Current.Resources["VaultDisplayFont"],
                            Foreground = Tiles.Res("VaultGlowBrush"),
                            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                        },
                    },
                },
        });
        columns.Children.Add(portrait);

        var info = new StackPanel { Spacing = 12 };
        // The info column is 764 wide; a long name stops short of the stamp in the top right corner.
        double stampWidth = string.IsNullOrWhiteSpace(labels.Stamp) ? 0 : labels.Stamp.Length * 20 + 60;
        info.Children.Add(Caption(d.Codename, 50, 764 - stampWidth));
        if (d.RealName is { } real)
            info.Children.Add(Tiles.Text(real, 28, FontWeights.SemiBold, "VaultTextBrush"));
        if (match.Actors.Count > 0)
            info.Children.Add(Tiles.Text($"{labels.PlayedBy} {string.Join(", ", match.Actors)}", 20, FontWeights.Normal, "VaultMutedBrush"));

        var chips = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Margin = new Thickness(0, 6, 0, 0) };
        foreach (string power in d.Powers.Take(4))
        {
            chips.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(16), BorderThickness = new Thickness(2), BorderBrush = Tiles.Res("VaultGlowBrush"),
                Padding = new Thickness(14, 5, 14, 6), Child = Tiles.Text(power, 17, FontWeights.SemiBold, "VaultTextBrush"),
            });
        }
        info.Children.Add(chips);
        if (d.Affiliations.Count > 0)
            info.Children.Add(Tiles.Text($"{labels.Affiliations}: " + string.Join(", ", d.Affiliations), 18, FontWeights.Normal, "VaultMutedBrush"));
        if (d.Bio is { } bio)
            info.Children.Add(Tiles.Text(bio, 21, FontWeights.Normal, "VaultTextBrush", maxLines: 4, margin: new Thickness(0, 8, 0, 0)));
        if (d.FirstAppearance is { } first)
            info.Children.Add(Tiles.Text($"{labels.FirstAppearance}: " + first, 17, FontWeights.Normal, "VaultMutedBrush"));
        Grid.SetColumn(info, 1);
        columns.Children.Add(info);
        root.Children.Add(columns);

        // The stamp and the pager.
        if (!string.IsNullOrWhiteSpace(labels.Stamp))
        {
            root.Children.Add(new Border
            {
                Margin = new Thickness(0, 36, 44, 0), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
                BorderBrush = new SolidColorBrush(Color.FromArgb(0xCC, 0xE0, 0x3A, 0x3E)), BorderThickness = new Thickness(3),
                Padding = new Thickness(14, 4, 14, 6), RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5),
                RenderTransform = new RotateTransform { Angle = -10 },
                Child = new TextBlock
                {
                    Text = labels.Stamp.ToUpperInvariant(), FontSize = 22, FontWeight = FontWeights.Black, CharacterSpacing = 200,
                    Foreground = new SolidColorBrush(Color.FromArgb(0xCC, 0xE0, 0x3A, 0x3E)),
                },
            });
        }
        var pager = Tiles.Text($"{index + 1} / {count}   ·   ◀ ▶ more   ·   B close", 17, FontWeights.Normal, "VaultMutedBrush");
        pager.HorizontalAlignment = HorizontalAlignment.Right;
        pager.VerticalAlignment = VerticalAlignment.Bottom;
        pager.Margin = new Thickness(0, 0, 44, 26);
        root.Children.Add(pager);
        return root;
    }

    /// <summary>
    /// A comic caption: the codename in capitals on a slanted glow bar. A name too long for <paramref name="maxWidth"/>
    /// shrinks to fit instead of being cut off.
    /// </summary>
    private static UIElement Caption(string text, double size, double maxWidth) => new Border
    {
        HorizontalAlignment = HorizontalAlignment.Left,
        MaxWidth = maxWidth,
        Background = Tiles.Res("VaultGlowBrush"),
        Padding = new Thickness(size * 0.45, size * 0.08, size * 0.45, size * 0.12),
        RenderTransform = new SkewTransform { AngleX = -10 },
        Child = new Viewbox
        {
            Stretch = Stretch.Uniform,
            StretchDirection = StretchDirection.DownOnly,
            HorizontalAlignment = HorizontalAlignment.Left,
            Height = size * 1.3,
            Child = new TextBlock
            {
                Text = text.ToUpperInvariant(), FontSize = size, FontWeight = FontWeights.Black, CharacterSpacing = 40,
                FontFamily = (FontFamily)Application.Current.Resources["VaultDisplayFont"],
                Foreground = new SolidColorBrush(Color.FromArgb(0xFF, 0x0A, 0x0C, 0x14)),
                RenderTransform = new SkewTransform { AngleX = 10 },
            },
        },
    };

    /// <summary>The first letter or digit of a name ("\"Macho Man\" Randy Savage" → "M").</summary>
    private static string Monogram(string name) =>
        name.FirstOrDefault(char.IsLetterOrDigit) is var c and not ' ' ? char.ToUpperInvariant(c).ToString() : "?";

    private static Image Halftone(double opacity) => new()
    {
        Source = new BitmapImage(new Uri(HalftonePath)) { DecodePixelWidth = 900 },
        Stretch = Stretch.UniformToFill,
        Opacity = opacity,
        IsHitTestVisible = false,
    };
}
