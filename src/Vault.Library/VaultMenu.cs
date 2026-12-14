namespace Vault.Library;

/// <summary>A choice the vault menu steps through: an id (null for "All") and what it is called.</summary>
public sealed record MenuChoice(string? Id, string Name);

/// <summary>What a vault menu line is.</summary>
public enum VaultMenuLine
{
    Order,
    Show,
    View,
    Timeline,
    Phone,
    Customize,
}

/// <summary>What the vault menu asks the home page to do.</summary>
public enum VaultMenuAction
{
    None,
    Close,
    Order,
    Show,
    View,
    Timeline,
    Phone,
    Customize,
}

/// <summary>One line of the vault menu: its kind, its label, the value it shows (Order, Show, View) and the timeline's pack.</summary>
public sealed record VaultMenuItem(VaultMenuLine Line, string Label, string? Value = null, string? PackId = null, bool Enabled = true, string? Note = null);

/// <summary>
/// The vault menu (Phase 114), on the controller's Menu button: Order (the packs' orderings), Show (all, or one shelf),
/// Grid or Shelves, a Timeline line per pack that has one, Phone &amp; TV, and Customize this vault. It moves like the
/// Guide menu: Up/Down pick (wrapping), Left/Right step a value, A steps it forward or does the line, B or Menu closes.
/// A value changes at once (the page redraws behind the menu). Pure logic, tested without a window.
/// </summary>
public sealed class VaultMenuModel
{
    private readonly IReadOnlyList<MenuChoice> _orders;
    private readonly IReadOnlyList<MenuChoice> _shows;
    private readonly IReadOnlyList<MenuChoice> _timelines;
    private readonly string? _customizeNote;
    private int _order, _show;
    private bool _grid;

    public VaultMenuModel(IReadOnlyList<MenuChoice> orders, string? order, IReadOnlyList<MenuChoice> shows, string? show,
        bool grid, IReadOnlyList<MenuChoice> timelines, bool customize = false, string? customizeNote = null)
    {
        _orders = orders;
        _shows = shows;
        _timelines = timelines;
        _order = Math.Max(0, orders.ToList().FindIndex(o => o.Id == order));
        _show = Math.Max(0, shows.ToList().FindIndex(s => s.Id == show));
        _grid = grid;
        Customize = customize;
        _customizeNote = customizeNote;
        Items = BuildItems();
    }

    /// <summary>Whether the Customize line is offered (Phase 115).</summary>
    public bool Customize { get; }

    public IReadOnlyList<VaultMenuItem> Items { get; private set; }
    public int Index { get; private set; }
    public VaultMenuItem Current => Items[Index];

    public string? Order => _orders.ElementAtOrDefault(_order)?.Id;
    public string? Show => _shows.ElementAtOrDefault(_show)?.Id;
    public bool Grid => _grid;

    private List<VaultMenuItem> BuildItems()
    {
        var items = new List<VaultMenuItem>();
        if (_orders.Count > 1)
            items.Add(new(VaultMenuLine.Order, "Order", _orders[_order].Name));
        if (_shows.Count > 1)
            items.Add(new(VaultMenuLine.Show, "Show", _shows[_show].Name));
        items.Add(new(VaultMenuLine.View, "View", _grid ? "Grid" : "Shelves"));
        foreach (MenuChoice timeline in _timelines)
            items.Add(new(VaultMenuLine.Timeline, timeline.Name, PackId: timeline.Id));
        items.Add(new(VaultMenuLine.Phone, "Phone & TV"));
        if (Customize)
            items.Add(new(VaultMenuLine.Customize, "Customize this vault", Enabled: _customizeNote is null, Note: _customizeNote));
        return items;
    }

    /// <summary>A click on a row (phase 123): that row is chosen and A pressed on it (a value row steps to its next value).</summary>
    public VaultMenuAction Pick(int index)
    {
        if (index < 0 || index >= Items.Count)
            return VaultMenuAction.None;
        Index = index;
        return Apply(NavCommand.Select);
    }

    /// <summary>Applies one command; the action says what the page should do (the new value is in Order, Show or Grid).</summary>
    public VaultMenuAction Apply(NavCommand command)
    {
        switch (command)
        {
            case NavCommand.Up:
            case NavCommand.Down:
                Index = (Index + (command == NavCommand.Down ? 1 : -1) + Items.Count) % Items.Count;
                return VaultMenuAction.None;
            case NavCommand.Back:
            case NavCommand.Menu:
                return VaultMenuAction.Close;
            case NavCommand.Left:
            case NavCommand.Right:
                return Step(command == NavCommand.Right ? 1 : -1);
            case NavCommand.Select:
                return Current.Line switch
                {
                    VaultMenuLine.Order or VaultMenuLine.Show or VaultMenuLine.View => Step(1),
                    VaultMenuLine.Timeline => VaultMenuAction.Timeline,
                    VaultMenuLine.Phone => VaultMenuAction.Phone,
                    VaultMenuLine.Customize when Current.Enabled => VaultMenuAction.Customize,
                    _ => VaultMenuAction.None,
                };
            default:
                return VaultMenuAction.None;
        }
    }

    private VaultMenuAction Step(int by)
    {
        VaultMenuAction action;
        switch (Current.Line)
        {
            case VaultMenuLine.Order:
                _order = (_order + by + _orders.Count) % _orders.Count;
                action = VaultMenuAction.Order;
                break;
            case VaultMenuLine.Show:
                _show = (_show + by + _shows.Count) % _shows.Count;
                action = VaultMenuAction.Show;
                break;
            case VaultMenuLine.View:
                _grid = !_grid;
                action = VaultMenuAction.View;
                break;
            default:
                return VaultMenuAction.None;
        }
        Items = BuildItems();
        return action;
    }
}
