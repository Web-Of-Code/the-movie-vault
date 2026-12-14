namespace Vault.Library;

/// <summary>The home screen's grid view: how many posters fit in a row, and the rows themselves. Pure logic, tested without a UI.</summary>
public static class HomeGrid
{
    public const string Shelves = "shelves";
    public const string Grid = "grid";

    /// <summary>
    /// The view to show: <paramref name="picked"/> if valid (the view picked this visit, else the vault's "Opens in"),
    /// else the first pack default that is valid, else the grid (Phase 113: every vault opens in the grid).
    /// </summary>
    public static string ViewFor(string? picked, IEnumerable<string?> packDefaults) =>
        picked is Shelves or Grid ? picked
            : packDefaults.FirstOrDefault(d => d is Shelves or Grid) ?? Grid;

    /// <summary>The view a vault opens in: <see cref="VaultLayout.OpensIn"/>, else the pack defaults, else the grid.</summary>
    public static string OpensIn(Vault.Core.VaultLayout layout, IEnumerable<string?> packDefaults) =>
        ViewFor(layout.OpensIn, packDefaults);

    /// <summary>
    /// The grid's titles (Phase 114): one flat list of every title, no shelves. The chosen ordering's pack comes first in
    /// that ordering; each other pack follows in its ordering of the same id ("release"), else its first.
    /// </summary>
    public static IReadOnlyList<ShelfItem> FlatGrid(Catalog catalog, string? orderingShelfId)
    {
        string? chosenPack = orderingShelfId?.Split(':', 2)[0];
        string? chosenOrdering = orderingShelfId?.Split(':', 2).ElementAtOrDefault(1);
        var packs = catalog.Packs.Select(p => p.Manifest!)
            .OrderBy(m => m.Id == chosenPack ? 0 : 1)
            .ToList();
        var items = new List<ShelfItem>();
        foreach (var manifest in packs)
        {
            var shelves = manifest.Orderings
                .Select(o => catalog.Shelves.FirstOrDefault(s => s.Id == $"{manifest.Id}:{o.Id}"))
                .OfType<Shelf>()
                .ToList();
            Shelf? shelf = shelves.FirstOrDefault(s => s.Id == $"{manifest.Id}:{chosenOrdering}") ?? shelves.FirstOrDefault();
            if (shelf is not null)
                items.AddRange(shelf.Items);
        }
        return items;
    }

    /// <summary>How many tiles of <paramref name="tileWidth"/> with <paramref name="spacing"/> between them fit between the edges (at least one).</summary>
    public static int Columns(double width, double edge, double tileWidth, double spacing) =>
        Math.Max(1, (int)Math.Floor((width - 2 * edge + spacing) / (tileWidth + spacing)));

    /// <summary>The items in rows of <paramref name="columns"/>, in order; the last row may be shorter.</summary>
    public static IReadOnlyList<IReadOnlyList<T>> Rows<T>(IReadOnlyList<T> items, int columns) =>
        items.Chunk(Math.Max(1, columns)).Select(chunk => (IReadOnlyList<T>)chunk).ToList();
}
