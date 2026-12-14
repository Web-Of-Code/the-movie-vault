using Vault.Packs;

namespace Vault.Library;

/// <summary>A title on the map: its lane (branch), its column, and what to say about it.</summary>
public sealed record TimelineNode(int Lane, int Column, TitleCard Card, int StoryYear, string Label, string? Note);

/// <summary>
/// One branch drawn as a horizontal lane. A forked lane starts at <see cref="ForkColumn"/> of <see cref="ParentLane"/>;
/// a merging lane runs on until <see cref="MergeColumn"/> and joins <see cref="MergeLane"/> there.
/// </summary>
public sealed record TimelineLane(
    int Index, TimelineBranch Branch, IReadOnlyList<TimelineNode> Nodes, int? ParentLane, int? ForkColumn,
    int? MergeLane = null, int? MergeColumn = null);

/// <summary>
/// The timeline map, laid out on a grid: lanes top to bottom, story years left to right. Years are ordinal
/// (each distinct year gets its own columns), so 1943 and 2028 fit without empty decades. A year is as many
/// columns wide as the most titles any one lane has in that year, so a busy year like 2024 spreads out.
/// </summary>
public sealed class TimelineMap
{
    public required string PackId { get; init; }

    /// <summary>The distinct story years, in order.</summary>
    public required IReadOnlyList<int> Years { get; init; }

    /// <summary>The first column of each year in <see cref="Years"/>.</summary>
    public required IReadOnlyList<int> YearStarts { get; init; }

    /// <summary>How many columns each year in <see cref="Years"/> spans.</summary>
    public required IReadOnlyList<int> YearWidths { get; init; }

    public required IReadOnlyList<TimelineLane> Lanes { get; init; }

    public int ColumnCount => YearStarts.Count == 0 ? 0 : YearStarts[^1] + YearWidths[^1];

    /// <summary>The first column of <paramref name="year"/>, or of the next year on the map when it is not on it.</summary>
    public int ColumnOf(int year)
    {
        int i = Years.ToList().BinarySearch(year);
        if (i < 0)
            i = ~i;
        return i < YearStarts.Count ? YearStarts[i] : ColumnCount;
    }
}

public static class TimelineLayout
{
    public static TimelineMap Build(string packId, PackTimeline timeline, Catalog catalog)
    {
        var branchIds = timeline.Branches.Select(b => b.Id).ToHashSet(StringComparer.Ordinal);
        var placed = timeline.Events
            .Select((e, order) => (Event: e, Order: order, Card: catalog.Find(packId, e.Entry)))
            .Where(x => x.Card is not null)
            .Select(x => (x.Event, x.Order, Card: x.Card!, Lane: x.Event.Branch ?? x.Card!.Entry.Branch))
            .Where(x => x.Lane is not null && branchIds.Contains(x.Lane))
            .ToList();

        // Only branches that have titles, or lead to (or are joined by) branches that do, are drawn.
        var used = placed.Select(p => p.Lane!).ToHashSet(StringComparer.Ordinal);
        bool changed = true;
        while (changed)
        {
            changed = false;
            foreach (TimelineBranch b in timeline.Branches.Where(b => used.Contains(b.Id)))
            {
                if (b.From is not null && branchIds.Contains(b.From))
                    changed |= used.Add(b.From);
                if (b.Into is not null && branchIds.Contains(b.Into))
                    changed |= used.Add(b.Into);
            }
        }
        var branches = timeline.Branches.Where(b => used.Contains(b.Id)).ToList();

        var years = placed.Select(p => p.Event.StoryYear)
            .Concat(branches.Where(b => b.ForkYear is not null).Select(b => b.ForkYear!.Value))
            .Concat(branches.Where(b => b.Into is not null && b.MergeYear is not null).Select(b => b.MergeYear!.Value))
            .Distinct().Order().ToList();

        // Each year is as wide as the busiest lane in it; titles in one lane and year sit side by side in file order.
        var widths = years.Select(y => Math.Max(1, placed.Where(p => p.Event.StoryYear == y).GroupBy(p => p.Lane).Select(g => g.Count()).DefaultIfEmpty(1).Max())).ToList();
        var starts = new List<int>(years.Count);
        int next = 0;
        foreach (int w in widths)
        {
            starts.Add(next);
            next += w;
        }
        int Start(int year) => starts[years.BinarySearch(year)];

        var laneIndex = branches.Select((b, i) => (b.Id, i)).ToDictionary(x => x.Id, x => x.i, StringComparer.Ordinal);
        var laneNodes = branches.Select((branch, index) => placed
                .Where(p => p.Lane == branch.Id)
                .GroupBy(p => p.Event.StoryYear)
                .SelectMany(g => g.OrderBy(p => p.Order).Select((p, slot) => new TimelineNode(index, Start(g.Key) + slot, p.Card,
                    p.Event.StoryYear, p.Event.Label ?? p.Event.StoryYear.ToString(), p.Event.Note)))
                .OrderBy(n => n.Column)
                .ToList())
            .ToList();
        var lanes = branches.Select((branch, index) =>
        {
            var nodes = laneNodes[index];
            int? parent = branch.From is { } from && laneIndex.TryGetValue(from, out int p) ? p : null;
            int? fork = parent is not null && branch.ForkYear is { } y ? Start(y) : null;
            int? mergeLane = branch.Into is { } into && laneIndex.TryGetValue(into, out int m) ? m : null;
            int? merge = mergeLane is not null && branch.MergeYear is { } my ? Start(my) : null;
            // Land on the title that causes the merge, when it is on the joined lane.
            if (mergeLane is { } ml && branch.MergeEntry is { } at && laneNodes[ml].FirstOrDefault(n => n.Card.EntryId == at) is { } landing)
                merge = landing.Column;
            return new TimelineLane(index, branch, nodes, parent, fork, mergeLane, merge);
        }).ToList();

        return new TimelineMap { PackId = packId, Years = years, YearStarts = starts, YearWidths = widths, Lanes = lanes };
    }
}
