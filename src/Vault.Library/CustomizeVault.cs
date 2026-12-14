using Vault.Core;

namespace Vault.Library;

/// <summary>A shelf in the Customize list: which pack, its id there, the pack's own name for it, and the pack's name.</summary>
public sealed record CustomizeShelf(string PackId, string ShelfId, string PackName, string PackTitle);

/// <summary>What the Customize screen asks the page to do.</summary>
public enum CustomizeAction
{
    None,
    /// <summary>The layout changed: save it now and redraw.</summary>
    Changed,
    /// <summary>X on a shelf: open the on-screen keyboard for its name.</summary>
    Rename,
    /// <summary>B: leave the screen.</summary>
    Done,
}

/// <summary>
/// "Customize this vault" (Phase 115): the vault's shelves (Series and the collections, in the owner's order), then
/// "Opens in" and "Reset to default". Up/Down picks; A picks a shelf up, Up/Down then moves it within its pack, A puts
/// it down; Y hides or shows it; X renames it. A or Left/Right on "Opens in" switches Grid and Shelves. "Reset to
/// default" asks once (A, then A again). B puts a carried shelf down or cancels the reset question, else leaves.
/// Every change edits <see cref="Layout"/> at once; the page saves it. Pure logic, tested without a window.
/// </summary>
public sealed class CustomizeModel
{
    private readonly IReadOnlyList<CustomizeShelf> _shelves;
    private readonly string _packDefaultView;

    public CustomizeModel(VaultLayout layout, IReadOnlyList<CustomizeShelf> shelves, string? packDefaultView)
    {
        Layout = layout;
        _shelves = shelves;
        _packDefaultView = packDefaultView is VaultLayout.Shelves ? VaultLayout.Shelves : VaultLayout.Grid;
    }

    public VaultLayout Layout { get; private set; }
    public int Index { get; private set; }
    public bool Carrying { get; private set; }
    public bool ResetArmed { get; private set; }

    /// <summary>Whether the vault has more than one pack: shelf lines then say which pack they belong to.</summary>
    public bool SeveralPacks => _shelves.Select(s => s.PackId).Distinct().Count() > 1;

    /// <summary>The shelves in the owner's order, pack by pack (in the order the packs come).</summary>
    public IReadOnlyList<CustomizeShelf> Shelves =>
        _shelves.Select(s => s.PackId).Distinct()
            .SelectMany(pack =>
            {
                var own = _shelves.Where(s => s.PackId == pack).ToList();
                return VaultLayout.Arrange(Layout.For(pack), own.Select(s => s.ShelfId).ToList())
                    .Select(id => own.First(s => s.ShelfId == id));
            })
            .ToList();

    public int OpensInIndex => _shelves.Count;
    public int ResetIndex => _shelves.Count + 1;
    public int Count => _shelves.Count + 2;

    /// <summary>The selected shelf, or null on the settings lines.</summary>
    public CustomizeShelf? CurrentShelf => Index < _shelves.Count ? Shelves[Index] : null;

    /// <summary>"grid" or "shelves": the owner's choice, else the pack's homeView, else the grid.</summary>
    public string OpensIn => Layout.OpensIn ?? _packDefaultView;

    public bool IsHidden(CustomizeShelf shelf) => Layout.For(shelf.PackId).IsHidden(shelf.ShelfId);

    public string NameOf(CustomizeShelf shelf) => Layout.For(shelf.PackId).NameOf(shelf.ShelfId, shelf.PackName);

    public CustomizeAction Apply(NavCommand command)
    {
        if (Carrying)
            return Carry(command);
        switch (command)
        {
            case NavCommand.Up:
            case NavCommand.Down:
                Index = (Index + (command == NavCommand.Down ? 1 : -1) + Count) % Count;
                ResetArmed = false;
                return CustomizeAction.None;
            case NavCommand.Back when ResetArmed:
                ResetArmed = false;
                return CustomizeAction.None;
            case NavCommand.Back:
                return CustomizeAction.Done;
            case NavCommand.Left or NavCommand.Right when Index == OpensInIndex:
            case NavCommand.Select when Index == OpensInIndex:
                Layout.OpensIn = OpensIn == VaultLayout.Grid ? VaultLayout.Shelves : VaultLayout.Grid;
                return CustomizeAction.Changed;
            case NavCommand.Select when Index == ResetIndex:
                if (!ResetArmed)
                {
                    ResetArmed = true;
                    return CustomizeAction.None;
                }
                ResetArmed = false;
                Layout = new VaultLayout();
                return CustomizeAction.Changed;
            case NavCommand.Select when CurrentShelf is not null:
                Carrying = true;
                return CustomizeAction.None;
            case NavCommand.Y when CurrentShelf is { } shelf:
                Layout.Edit(shelf.PackId).SetHidden(shelf.ShelfId, !IsHidden(shelf));
                Tidy(shelf.PackId);
                return CustomizeAction.Changed;
            case NavCommand.X when CurrentShelf is not null:
                return CustomizeAction.Rename;
            default:
                return CustomizeAction.None;
        }
    }

    /// <summary>Renames the selected shelf; a blank name gives back the pack's name.</summary>
    public CustomizeAction Rename(string? name)
    {
        if (CurrentShelf is not { } shelf)
            return CustomizeAction.None;
        Layout.Edit(shelf.PackId).Rename(shelf.ShelfId, name);
        Tidy(shelf.PackId);
        return CustomizeAction.Changed;
    }

    private CustomizeAction Carry(NavCommand command)
    {
        CustomizeShelf shelf = CurrentShelf!;
        switch (command)
        {
            case NavCommand.Up:
            case NavCommand.Down:
                var ids = Shelves.Where(s => s.PackId == shelf.PackId).Select(s => s.ShelfId).ToList();
                int before = ids.IndexOf(shelf.ShelfId);
                Layout.Edit(shelf.PackId).Move(shelf.ShelfId, command == NavCommand.Down ? 1 : -1, ids);
                int after = VaultLayout.Arrange(Layout.For(shelf.PackId), ids).ToList().IndexOf(shelf.ShelfId);
                if (after == before)
                    return CustomizeAction.None; // at the end of its pack: it stays
                Index += after - before;
                return CustomizeAction.Changed;
            case NavCommand.Select:
            case NavCommand.Back:
                Carrying = false;
                return CustomizeAction.None;
            default:
                return CustomizeAction.None;
        }
    }

    /// <summary>An empty pack layout is dropped, so a vault set back by hand leaves nothing in config.json.</summary>
    private void Tidy(string packId)
    {
        if (Layout.Packs.TryGetValue(packId, out PackLayout? pack) && pack.IsEmpty)
            Layout.Packs.Remove(packId);
    }
}

/// <summary>
/// The on-screen keyboard's keys (master search and renaming a shelf), and what a key does to the text. Letters typed
/// into a name start each word in capitals ("street level" → "Street Level").
/// </summary>
public static class OnScreenKeys
{
    public const string Space = "SPACE", Delete = "DELETE", Clear = "CLEAR", Done = "DONE";

    /// <summary>A to Z and the digits six to a row, then the wide keys.</summary>
    public static string[][] Layout(bool done) =>
    [
        ["A", "B", "C", "D", "E", "F"],
        ["G", "H", "I", "J", "K", "L"],
        ["M", "N", "O", "P", "Q", "R"],
        ["S", "T", "U", "V", "W", "X"],
        ["Y", "Z", "1", "2", "3", "4"],
        ["5", "6", "7", "8", "9", "0"],
        done ? [Space, Delete, Clear, Done] : [Space, Delete, Clear],
    ];

    /// <summary>The name after typing <paramref name="typed"/> (a key's letter or a physical key's), in word capitals.</summary>
    public static string TypeName(string name, string typed)
    {
        foreach (char c in typed)
        {
            if (c == ' ')
            {
                if (name.Length > 0 && !name.EndsWith(' '))
                    name += " ";
                continue;
            }
            bool start = name.Length == 0 || name.EndsWith(' ');
            name += start ? char.ToUpperInvariant(c) : char.ToLowerInvariant(c);
        }
        return name.Length > 40 ? name[..40] : name;
    }
}
