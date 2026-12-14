using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Vault.Core;
using Vault.Library;

namespace Vault.App.Pages;

/// <summary>
/// Customize this vault (Phase 115), from the vault menu. The list and its rules are <see cref="CustomizeModel"/>; this
/// page draws it, saves the layout in the vault's own Vault\config.json after every change (so the master and the
/// vault's own app agree), and rebuilds the catalog so the home page shows it at once. X on a shelf opens the
/// on-screen keyboard for its name: A types a key, X deletes, Y (or DONE) keeps the name, B cancels; a physical
/// keyboard types too. B leaves.
/// </summary>
public sealed partial class CustomizePage : Page, INavPage, ITextEntryPage
{
    private static readonly string[][] KeyLayout = OnScreenKeys.Layout(done: true);

    private CustomizeModel? _model;
    private string? _renaming;          // the name being typed, or null when not renaming
    private (int Row, int Column) _key;

    public CustomizePage() => InitializeComponent();

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        Catalog catalog = App.Session.Catalog!;
        VaultName.Text = App.Session.Name is { Length: > 0 } name
            ? name
            : string.Join("  ·  ", catalog.Packs.Select(p => p.Manifest!.Name));
        var shelves = catalog.LayoutShelves.Select(s => new CustomizeShelf(s.PackId, s.ShelfId, s.PackName, s.PackTitle)).ToList();
        // Edit a copy read fresh from the file, so a change made by the master meanwhile is not lost.
        VaultLayout layout = VaultLayout.Load(App.Session.Paths.ConfigPath);
        _model = new CustomizeModel(layout, shelves, catalog.Packs.Select(p => p.Manifest!.HomeView).FirstOrDefault(v => v is not null));
        _renaming = null;
        Render();
    }

    public bool Handle(NavCommand command)
    {
        if (_model is not { } model)
            return false;
        if (_renaming is not null)
        {
            HandleKeys(command);
            return true;
        }
        switch (model.Apply(command))
        {
            case CustomizeAction.Done:
                return false; // the window goes back to the home page, which redraws from the new catalog
            case CustomizeAction.Changed:
                Save();
                break;
            case CustomizeAction.Rename:
                _renaming = model.NameOf(model.CurrentShelf!);
                _key = (0, 0);
                break;
        }
        Render();
        return true;
    }

    public string Describe()
    {
        if (_model is not { } m)
            return "customize (empty)";
        if (_renaming is not null)
            return $"customize rename \"{_renaming}\" key {KeyLayout[_key.Row][_key.Column]}";
        string line = m.CurrentShelf is { } s ? $"shelf \"{m.NameOf(s)}\"{(m.IsHidden(s) ? " hidden" : "")}"
            : m.Index == m.OpensInIndex ? $"opens in {m.OpensIn}" : m.ResetArmed ? "reset (armed)" : "reset";
        string order = string.Join(" | ", m.Shelves.Select(x => (m.IsHidden(x) ? "-" : "") + m.NameOf(x)));
        return $"customize {m.Index}: {line}{(m.Carrying ? " carrying" : "")} | {order}";
    }

    // ---- Typing (physical keyboard while renaming) ----

    /// <summary>Only while renaming: otherwise the X and Y keys rename and hide, like the controller (phase 123).</summary>
    public bool TakesTyping => _renaming is not null;

    public void TypeText(string text)
    {
        if (_renaming is null)
            return;
        _renaming = OnScreenKeys.TypeName(_renaming, text);
        Render();
    }

    public bool Backspace()
    {
        if (_renaming is null)
            return false;
        if (_renaming.Length > 0)
            _renaming = _renaming[..^1];
        Render();
        return true;
    }

    private void HandleKeys(NavCommand command)
    {
        int rows = KeyLayout.Length;
        switch (command)
        {
            case NavCommand.Up:
            case NavCommand.Down:
                int row = Math.Clamp(_key.Row + (command == NavCommand.Down ? 1 : -1), 0, rows - 1);
                // Keep roughly the same place across rows of different widths.
                double at = (_key.Column + 0.5) / KeyLayout[_key.Row].Length;
                _key = (row, Math.Clamp((int)(at * KeyLayout[row].Length), 0, KeyLayout[row].Length - 1));
                break;
            case NavCommand.Left:
            case NavCommand.Right:
                _key = (_key.Row, Math.Clamp(_key.Column + (command == NavCommand.Right ? 1 : -1), 0, KeyLayout[_key.Row].Length - 1));
                break;
            case NavCommand.Select:
                Press(KeyLayout[_key.Row][_key.Column]);
                return;
            case NavCommand.X:
                Backspace();
                return;
            case NavCommand.Y:
                FinishRename(keep: true);
                return;
            case NavCommand.Back:
                FinishRename(keep: false);
                return;
        }
        Render();
    }

    private void Press(string key)
    {
        switch (key)
        {
            case OnScreenKeys.Space:
                TypeText(" ");
                break;
            case OnScreenKeys.Delete:
                Backspace();
                break;
            case OnScreenKeys.Clear:
                _renaming = "";
                Render();
                break;
            case OnScreenKeys.Done:
                FinishRename(keep: true);
                break;
            default:
                TypeText(key);
                break;
        }
    }

    private void FinishRename(bool keep)
    {
        if (keep && _model is { } model && model.Rename(_renaming?.Trim()) == CustomizeAction.Changed)
            Save();
        _renaming = null;
        Render();
    }

    /// <summary>Saves the layout in the vault's config.json and rebuilds the catalog; says why when it can't.</summary>
    private async void Save()
    {
        if (_model is null)
            return;
        if (VaultLayout.TrySave(App.Session.Paths.ConfigPath, _model.Layout) is { } problem)
        {
            MainWindow.Instance.ShowToast(problem);
            return;
        }
        App.Session.Config.Layout = _model.Layout;
        App.Session.ViewThisVisit = null; // "Opens in" shows at once
        await App.Session.RefreshAsync();
    }

    // ---- Drawing ----

    private void Render()
    {
        if (_model is not { } m)
            return;
        bool renaming = _renaming is not null;
        ListScroll.Visibility = renaming ? Visibility.Collapsed : Visibility.Visible;
        Rename.Visibility = renaming ? Visibility.Visible : Visibility.Collapsed;
        if (renaming)
        {
            RenderKeys(m);
            return;
        }

        List.Children.Clear();
        var shelves = m.Shelves;
        for (int i = 0; i < m.Count; i++)
        {
            bool selected = i == m.Index;
            string text;
            string? note = null;
            bool dim = false;
            if (i < shelves.Count)
            {
                CustomizeShelf shelf = shelves[i];
                string name = m.NameOf(shelf);
                text = (selected && m.Carrying ? "▲▼  " : "") + (m.SeveralPacks ? $"{shelf.PackTitle} · {name}" : name);
                dim = m.IsHidden(shelf);
                var notes = new List<string>();
                if (name != shelf.PackName)
                    notes.Add($"was {shelf.PackName}");
                if (dim)
                    notes.Add("hidden");
                note = notes.Count > 0 ? string.Join(" · ", notes) : null;
            }
            else if (i == m.OpensInIndex)
            {
                text = $"Opens in   ◀  {(m.OpensIn == VaultLayout.Grid ? "Grid" : "Shelves")}  ▶";
            }
            else
            {
                text = m.ResetArmed ? "Press A again to reset: the pack's own order and names, every shelf shown, opens in the grid." : "Reset to default";
            }
            if (i == shelves.Count)
                List.Children.Add(new Border { Height = 18 }); // a gap between the shelves and the settings
            List.Children.Add(Line(text, note, selected, dim, selected && m.Carrying));
        }
        if (m.Index < List.Children.Count)
            DispatcherQueue.TryEnqueue(() => (List.Children[m.Index + (m.Index >= shelves.Count ? 1 : 0)] as FrameworkElement)?.StartBringIntoView());

        Hints.Text = m.Carrying ? "▲▼ move the shelf    Ⓐ put it down"
            : m.CurrentShelf is not null ? "Ⓐ pick up and move    Ⓨ hide or show    Ⓧ rename    Ⓑ done"
            : m.Index == m.OpensInIndex ? "Ⓐ or ◀ ▶ switch    Ⓑ done"
            : m.ResetArmed ? "Ⓐ reset    Ⓑ cancel" : "Ⓐ reset    Ⓑ done";
    }

    private static Border Line(string text, string? note, bool selected, bool dim, bool carrying)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 18 };
        panel.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = 28,
            FontWeight = selected ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
            Foreground = Brush(selected ? "VaultTextBrush" : "VaultMutedBrush"),
            TextWrapping = TextWrapping.WrapWholeWords,
        });
        if (note is not null)
            panel.Children.Add(new TextBlock { Text = note, FontSize = 20, VerticalAlignment = VerticalAlignment.Center, Foreground = Brush("VaultMutedBrush") });
        return new Border
        {
            Padding = new Thickness(26, 14, 26, 14),
            CornerRadius = new CornerRadius(16),
            BorderThickness = new Thickness(2),
            BorderBrush = selected ? Brush("VaultGlowBrush") : null,
            Background = new SolidColorBrush(carrying ? Windows.UI.Color.FromArgb(0x55, 0xD9, 0xB4, 0x4A)
                : selected ? Windows.UI.Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF) : Windows.UI.Color.FromArgb(0, 0, 0, 0)),
            Opacity = dim ? 0.5 : 1,
            Child = panel,
        };
    }

    private void RenderKeys(CustomizeModel m)
    {
        CustomizeShelf shelf = m.CurrentShelf!;
        RenameLabel.Text = $"Rename the shelf \"{shelf.PackName}\". Leave it blank to give back that name.";
        RenameText.Text = _renaming!.Length > 0 ? _renaming + "_" : "_";
        Keys.Children.Clear();
        const double unit = 84, gap = 10;
        for (int r = 0; r < KeyLayout.Length; r++)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = gap };
            double width = (6 * unit + 5 * gap - (KeyLayout[r].Length - 1) * gap) / KeyLayout[r].Length;
            for (int c = 0; c < KeyLayout[r].Length; c++)
            {
                string label = KeyLayout[r][c];
                bool selected = (r, c) == _key;
                row.Children.Add(new Border
                {
                    Width = width,
                    Height = 72,
                    CornerRadius = new CornerRadius(10),
                    BorderThickness = new Thickness(2),
                    BorderBrush = selected ? Brush("VaultGlowBrush") : new SolidColorBrush(Windows.UI.Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF)),
                    Background = new SolidColorBrush(selected ? Windows.UI.Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF) : Windows.UI.Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF)),
                    Child = new TextBlock
                    {
                        Text = label,
                        FontSize = label.Length > 1 ? 18 : 30,
                        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                        Foreground = Brush("VaultTextBrush"),
                    },
                });
            }
            Keys.Children.Add(row);
        }
        Hints.Text = "Ⓐ type    Ⓧ delete    Ⓨ or DONE keep the name    Ⓑ cancel    or type on a keyboard";
    }

    private static Brush Brush(string key) => (Brush)Application.Current.Resources[key];
}
