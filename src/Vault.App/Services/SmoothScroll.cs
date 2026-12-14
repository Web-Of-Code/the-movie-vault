using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace Vault.App.Services;

/// <summary>
/// Animated scrolling that always ends where it was last asked to. ScrollViewer.ChangeView can drop a request made
/// while an earlier animation is just starting, and a jump made during an animation gets the rest of that animation
/// added on top; both left fast controller moves a shelf off. This remembers the last target per ScrollViewer and,
/// when a scroll comes to rest anywhere else soon after, scrolls on to it.
/// </summary>
public static class SmoothScroll
{
    private sealed class Target
    {
        public double? X, Y;
        public long SetAtMs, MovedAtMs;
        public Microsoft.UI.Dispatching.DispatcherQueueTimer? Check;
    }

    /// <summary>A scroll that has not moved for this long while off target was dropped: it is asked for again.</summary>
    private const long StalledMs = 150;

    /// <summary>A scroll that rests off target this long after the request was the user's (touch, scrollbar): kept.</summary>
    private const long CorrectWithinMs = 1500;

    private static readonly System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew();

    private static readonly ConditionalWeakTable<ScrollViewer, Target> Targets = new();

    /// <summary>Scrolls to the given offsets (null keeps that axis as it is), animated.</summary>
    public static void To(ScrollViewer viewer, double? x, double? y)
    {
        if (!Targets.TryGetValue(viewer, out Target? target))
        {
            target = new Target();
            Targets.Add(viewer, target);
            viewer.ViewChanged += (_, e) =>
            {
                target.MovedAtMs = Clock.ElapsedMilliseconds;
                if (!e.IsIntermediate && OffTarget(viewer, target) && Clock.ElapsedMilliseconds - target.SetAtMs < CorrectWithinMs)
                    viewer.ChangeView(target.X, target.Y, null, disableAnimation: false);
            };
            // Dragging a scrollbar is the user's: the view then stays where they leave it.
            viewer.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) => Release(viewer)), handledEventsToo: true);
        }
        if (x is { } nx) target.X = Math.Clamp(nx, 0, Math.Max(0, viewer.ScrollableWidth));
        if (y is { } ny) target.Y = Math.Clamp(ny, 0, Math.Max(0, viewer.ScrollableHeight));
        target.SetAtMs = target.MovedAtMs = Clock.ElapsedMilliseconds;
        if (!OffTarget(viewer, target))
            return;
        viewer.ChangeView(target.X, target.Y, null, disableAnimation: false);

        // A request can be dropped without any ViewChanged; a short check restarts a scroll that is not moving.
        if (target.Check is null)
        {
            target.Check = viewer.DispatcherQueue.CreateTimer();
            target.Check.Interval = TimeSpan.FromMilliseconds(100);
            target.Check.Tick += (timer, _) =>
            {
                long now = Clock.ElapsedMilliseconds;
                if (!OffTarget(viewer, target) || now - target.SetAtMs >= CorrectWithinMs)
                    timer.Stop();
                else if (now - target.MovedAtMs > StalledMs)
                {
                    target.MovedAtMs = now;
                    viewer.ChangeView(target.X, target.Y, null, disableAnimation: false);
                }
            };
        }
        target.Check.Start();
    }

    /// <summary>Jumps straight to the offsets (no animation) and makes them the target, so nothing scrolls back.</summary>
    public static void JumpTo(ScrollViewer viewer, double? x, double? y)
    {
        To(viewer, x, y);
        viewer.ChangeView(x, y, null, disableAnimation: true);
    }

    /// <summary>
    /// Scrolls a sideways strip only as much as needed to keep <paramref name="tile"/> and a little of its neighbours
    /// (<paramref name="lead"/>) inside <paramref name="edge"/> of either side. The first tile scrolls fully left.
    /// </summary>
    public static void KeepInView(ScrollViewer strip, FrameworkElement tile, double edge, double lead, bool first)
    {
        double left = tile.TransformToVisual((UIElement)strip.Content).TransformPoint(default).X;
        double right = left + tile.ActualWidth;
        double view = strip.ViewportWidth, offset = Targets.TryGetValue(strip, out Target? t) && t.X is { } x ? x : strip.HorizontalOffset;
        double target = offset;
        if (first)
            target = 0;
        else if (left - lead < offset + edge)
            target = left - edge - lead;
        else if (right + lead > offset + view - edge)
            target = right + lead + edge - view;
        To(strip, Math.Max(0, target), null);
    }

    /// <summary>Scrolls a two-way view so <paramref name="element"/> sits at its centre.</summary>
    public static void CenterOn(ScrollViewer viewer, FrameworkElement element)
    {
        var at = element.TransformToVisual((UIElement)viewer.Content).TransformPoint(default);
        To(viewer, at.X + element.ActualWidth / 2 - viewer.ViewportWidth / 2, at.Y + element.ActualHeight / 2 - viewer.ViewportHeight / 2);
    }

    /// <summary>Lets the wheel scroll this view freely: a wheel turn releases the target so nothing scrolls back.</summary>
    public static void ReleaseOnWheel(ScrollViewer viewer) =>
        viewer.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler((_, _) => Release(viewer)), handledEventsToo: true);

    /// <summary>
    /// True when the view is no longer being driven here: the target was released (scrollbar) or was set long enough
    /// ago that any other position is the user's own (touch, touchpad).
    /// </summary>
    public static bool IsUserPositioned(ScrollViewer viewer) =>
        !Targets.TryGetValue(viewer, out Target? target)
        || (target.X is null && target.Y is null)
        || Clock.ElapsedMilliseconds - target.SetAtMs >= CorrectWithinMs;

    /// <summary>Forgets the target (the user scrolled by hand, so the view stays where they left it).</summary>
    public static void Release(ScrollViewer viewer)
    {
        if (Targets.TryGetValue(viewer, out Target? target))
            target.X = target.Y = null;
    }

    private static bool OffTarget(ScrollViewer viewer, Target target) =>
        (target.X is { } x && Math.Abs(viewer.HorizontalOffset - x) > 0.5)
        || (target.Y is { } y && Math.Abs(viewer.VerticalOffset - y) > 0.5);
}
