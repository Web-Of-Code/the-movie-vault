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
/// Builds the focusable tiles. All sizes are for a 1920x1080 reference screen; MainWindow scales the whole UI.
/// Every tile has a hidden Border tagged "ring" that FocusRows lights up on focus.
/// </summary>
public static class Tiles
{
    public const double PosterWidth = 210, PosterHeight = 315;
    public const double StillWidth = 368, StillHeight = 207;

    public static Brush Res(string key) => (Brush)Application.Current.Resources[key];

    /// <summary>Poster tiles whose artwork waits for <see cref="LoadArt"/> (shelves far off screen stay unloaded).</summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Button, Image> LazyArt = new();

    /// <summary>A poster tile. With <paramref name="lazy"/> the artwork loads only when <see cref="LoadArt"/> is called.</summary>
    public static Button Poster(ShelfItem item, bool lazy = false)
    {
        TitleCard card = item.Card;
        bool continueTile = item.Episode is not null || item.Version is not null;
        var art = new Grid { Width = PosterWidth, Height = PosterHeight };
        var frame = new Border
        {
            CornerRadius = new CornerRadius(10),
            Background = FallbackFor(card),
        };
        Image? lazyImage = null;
        if (item.PosterPath is { } poster)
        {
            string path = Services.ArtCache.For(poster, Services.ArtCache.PosterWidth);
            if (lazy)
            {
                lazyImage = Image(path, 420);
                lazyImage.Source = null; // No bitmap yet: nothing is read until LoadArt.
                lazyImage.Tag = path;
                frame.Child = lazyImage;
            }
            else
            {
                frame.Child = Image(path, 420);
            }
        }
        else
        {
            frame.Child = FallbackLabel(card.Title, card.Year);
        }
        if (!card.InVault)
            frame.Opacity = 0.38;
        art.Children.Add(frame);
        if (item.Progress is { } progress)
            art.Children.Add(ProgressBar(progress, PosterWidth, new Thickness(10, 0, 10, 10)));
        art.Children.Add(Ring(12));

        var stack = new StackPanel { Spacing = 4, Width = PosterWidth };
        stack.Children.Add(art);
        stack.Children.Add(Text(continueTile ? card.Title : card.Title, 18, FontWeights.SemiBold, "VaultTextBrush", margin: new Thickness(2, 8, 2, 0)));
        if (item.Subtitle is { Length: > 0 } subtitle)
            stack.Children.Add(Text(subtitle, 15, FontWeights.Normal, "VaultMutedBrush", margin: new Thickness(2, 0, 2, 0)));

        Button button = Wrap(stack, card.Title + (item.Subtitle is { } s ? $", {s}" : ""));
        if (lazyImage is not null)
            LazyArt.Add(button, lazyImage);
        return button;
    }

    /// <summary>Loads a lazy poster tile's artwork (once).</summary>
    public static void LoadArt(Button tile)
    {
        if (LazyArt.TryGetValue(tile, out Image? image))
        {
            if (image.Tag is string path)
                image.Source = Bitmap(path, 420);
            image.Tag = null;
            LazyArt.Remove(tile);
        }
    }

    public static Button Episode(TitleCard show, EpisodeInfo episode)
    {
        var art = new Grid { Width = StillWidth, Height = StillHeight };
        var frame = new Border
        {
            CornerRadius = new CornerRadius(10),
            Background = FallbackFor(show),
            Child = episode.StillPath is { } still ? Image(still, 640) : FallbackLabel(episode.Code, null),
        };
        if (!episode.InVault)
            frame.Opacity = 0.38;
        art.Children.Add(frame);
        if (episode.Progress is { InProgress: true, DurationMs: > 0 } inProgress)
        {
            art.Children.Add(ProgressBar((double)inProgress.PositionMs / inProgress.DurationMs, StillWidth, new Thickness(10, 0, 10, 10)));
        }
        else if (episode.Progress is { Watched: true })
        {
            art.Children.Add(new Border
            {
                Width = 34, Height = 34, CornerRadius = new CornerRadius(17), Margin = new Thickness(10),
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
                Background = Res("VaultGlowBrush"),
                Child = new FontIcon { Glyph = "", FontSize = 16, Foreground = new SolidColorBrush(Colors.White) },
            });
        }
        art.Children.Add(Ring(12));

        var stack = new StackPanel { Spacing = 2, Width = StillWidth };
        stack.Children.Add(art);
        stack.Children.Add(Text($"{episode.Number}. {episode.Title}", 19, FontWeights.SemiBold, "VaultTextBrush", margin: new Thickness(2, 10, 2, 0)));
        string meta = episode.InVault
            ? episode.RuntimeMinutes is { } m ? TitleCard.FormatRuntime(m) : episode.Code
            : "Not in vault";
        stack.Children.Add(Text(meta, 15, FontWeights.Normal, "VaultMutedBrush", margin: new Thickness(2, 0, 2, 0)));
        return Wrap(stack, $"{episode.Code} {episode.Title}");
    }

    /// <summary>A rounded action button ("Play", "Season 1"). <paramref name="primary"/> fills it with the glow.</summary>
    public static Button Pill(string label, string? glyph, bool primary)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, VerticalAlignment = VerticalAlignment.Center };
        if (glyph is not null)
            content.Children.Add(new FontIcon { Glyph = glyph, FontSize = 20, Foreground = Res("VaultTextBrush") });
        content.Children.Add(Text(label, 21, FontWeights.SemiBold, "VaultTextBrush"));

        var grid = new Grid { MinWidth = 120, Height = 58 };
        grid.Children.Add(new Border
        {
            Tag = "fill",
            CornerRadius = new CornerRadius(29),
            Background = primary ? Res("VaultGlowBrush") : new SolidColorBrush(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF)),
            Padding = new Thickness(30, 0, 30, 0),
            Child = content,
        });
        grid.Children.Add(Ring(32));
        return Wrap(grid, label);
    }

    /// <summary>
    /// A round ‹ or › button for mouse users at the end of a shelf. It never takes focus (the controller never lands on
    /// it) and is hidden until the mouse is over the shelf.
    /// </summary>
    public static Button Arrow(bool right)
    {
        var face = new Border
        {
            Width = 64, Height = 64, CornerRadius = new CornerRadius(32),
            Background = new SolidColorBrush(Color.FromArgb(0xE0, 0x14, 0x18, 0x26)),
            BorderBrush = Res("VaultGlowBrush"), BorderThickness = new Thickness(2),
            Child = new FontIcon { Glyph = right ? "\uE76C" : "\uE76B", FontSize = 26, Foreground = Res("VaultTextBrush") },
        };
        var button = new Button
        {
            Style = (Style)Application.Current.Resources["TileButtonStyle"],
            Content = face,
            IsTabStop = false,
            AllowFocusOnInteraction = false,
            Opacity = 0,
            IsHitTestVisible = false,
            OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(150) },
        };
        AutomationProperties.SetName(button, right ? "Scroll right" : "Scroll left");
        return button;
    }

    /// <summary>Changes a pill's label and icon in place (focus and position stay).</summary>
    public static void SetPill(Button pill, string label, string? glyph)
    {
        if (pill.Content is not Grid { Children: [Border { Child: StackPanel content }, ..] })
            return;
        foreach (UIElement child in content.Children)
        {
            if (child is TextBlock text)
                text.Text = label;
            else if (child is FontIcon icon && glyph is not null)
                icon.Glyph = glyph;
        }
        AutomationProperties.SetName(pill, label);
    }

    /// <summary>Marks a pill as the selected one in its group (the current season).</summary>
    public static void SetSelected(Button pill, bool selected)
    {
        if (pill.Content is Grid { Children: [Border fill, ..] })
            fill.Background = selected ? Res("VaultGlowBrush") : new SolidColorBrush(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF));
    }

    public static Image Image(string path, int decodeWidth) => new()
    {
        Source = Bitmap(path, decodeWidth),
        Stretch = Stretch.UniformToFill,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
    };

    public static BitmapImage Bitmap(string path, int decodeWidth) =>
        new(Services.ArtCache.Source(path)) { DecodePixelWidth = decodeWidth, DecodePixelType = DecodePixelType.Logical };

    /// <summary>Placeholder colours for a title: its era's palette when the pack has themes, else a brand gradient.</summary>
    public static Brush FallbackFor(TitleCard card) =>
        Services.EraPalette.FallbackFor(card) is { } c ? Gradient(c.Top, c.Bottom) : Fallback(card.EntryId);

    private static LinearGradientBrush Gradient(Color top, Color bottom) => new()
    {
        StartPoint = new Windows.Foundation.Point(0, 0),
        EndPoint = new Windows.Foundation.Point(1, 1),
        GradientStops = { new GradientStop { Color = top, Offset = 0 }, new GradientStop { Color = bottom, Offset = 1 } },
    };

    /// <summary>A steel-to-glow gradient picked from the id, so placeholder posters differ but stay on brand.</summary>
    public static Brush Fallback(string id)
    {
        Color[][] palettes =
        [
            [Color.FromArgb(255, 0x1C, 0x2A, 0x4A), Color.FromArgb(255, 0x3A, 0x1E, 0x5E)],
            [Color.FromArgb(255, 0x14, 0x2B, 0x52), Color.FromArgb(255, 0x0E, 0x14, 0x24)],
            [Color.FromArgb(255, 0x2B, 0x1B, 0x4F), Color.FromArgb(255, 0x10, 0x16, 0x2A)],
            [Color.FromArgb(255, 0x23, 0x2C, 0x3F), Color.FromArgb(255, 0x1A, 0x3A, 0x6E)],
            [Color.FromArgb(255, 0x33, 0x20, 0x55), Color.FromArgb(255, 0x15, 0x30, 0x5C)],
        ];
        int hash = 0;
        foreach (char c in id)
            hash = unchecked(hash * 31 + c);
        Color[] pair = palettes[(hash & 0x7FFFFFFF) % palettes.Length];
        return new LinearGradientBrush
        {
            StartPoint = new Windows.Foundation.Point(0, 0),
            EndPoint = new Windows.Foundation.Point(1, 1),
            GradientStops = { new GradientStop { Color = pair[0], Offset = 0 }, new GradientStop { Color = pair[1], Offset = 1 } },
        };
    }

    public static TextBlock Text(string text, double size, Windows.UI.Text.FontWeight weight, string brushKey,
        int maxLines = 1, Thickness margin = default) => new()
    {
        Text = text,
        FontSize = size,
        FontWeight = weight,
        Foreground = Res(brushKey),
        TextTrimming = TextTrimming.CharacterEllipsis,
        TextWrapping = maxLines > 1 ? TextWrapping.WrapWholeWords : TextWrapping.NoWrap,
        MaxLines = maxLines,
        Margin = margin,
    };

    private static UIElement FallbackLabel(string title, int? year)
    {
        var grid = new Grid { Padding = new Thickness(18) };
        grid.Children.Add(new Image
        {
            Source = new BitmapImage(new Uri(Path.Combine(AppContext.BaseDirectory, "Assets", "Logo.png"))) { DecodePixelWidth = 128 },
            Width = 54, Opacity = 0.55,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
        });
        var label = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom, Spacing = 4 };
        label.Children.Add(new TextBlock
        {
            Text = title, FontSize = 24, FontWeight = FontWeights.Bold, TextWrapping = TextWrapping.WrapWholeWords,
            FontFamily = (FontFamily)Application.Current.Resources["VaultDisplayFont"], Foreground = Res("VaultTextBrush"),
        });
        if (year is { } y)
            label.Children.Add(Text(y.ToString(), 16, FontWeights.Normal, "VaultMutedBrush"));
        grid.Children.Add(label);
        return grid;
    }

    private static Border ProgressBar(double fraction, double width, Thickness margin)
    {
        double inner = width - margin.Left - margin.Right;
        return new Border
        {
            Height = 6, CornerRadius = new CornerRadius(3), Margin = margin, VerticalAlignment = VerticalAlignment.Bottom,
            Background = new SolidColorBrush(Color.FromArgb(0x66, 0, 0, 0)),
            Child = new Border
            {
                Width = Math.Clamp(fraction, 0, 1) * inner, HorizontalAlignment = HorizontalAlignment.Left,
                CornerRadius = new CornerRadius(3), Background = Res("VaultGlowBrush"),
            },
        };
    }

    private static Border Ring(double radius) => new()
    {
        Tag = "ring",
        CornerRadius = new CornerRadius(radius),
        BorderThickness = new Thickness(3),
        BorderBrush = Res("VaultGlowBrush"),
        Margin = new Thickness(-4),
        Opacity = 0,
        IsHitTestVisible = false,
        OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(120) },
    };

    private static Button Wrap(UIElement content, string name)
    {
        var button = new Button { Style = (Style)Application.Current.Resources["TileButtonStyle"], Content = content };
        AutomationProperties.SetName(button, name);
        return button;
    }
}
