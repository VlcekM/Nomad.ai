using System.Collections;
using Avalonia;
using Avalonia.Controls;
using Nomad.App.ViewModels;

namespace Nomad.App.Controls;

/// <summary>
/// Animates sidebar chat list changes (FLIP): rows and headers that move glide from their previous position to their new
/// one, and newly appearing rows fade and slide into place. Runs on render frames via <see cref="Glide"/> and retargets
/// cleanly when another update arrives mid-flight.
/// </summary>
internal sealed class SidebarMotion
{
    /// <summary>
    /// Duration of each glide or entrance animation, in milliseconds.
    /// </summary>
    private const double DurationMs = 220;

    /// <summary>
    /// Vertical slide distance, in pixels, for a newly appearing row or header.
    /// </summary>
    private const double EnterOffset = 6;

    /// <summary>
    /// Minimum movement, in pixels, worth animating.
    /// </summary>
    private const double MinDelta = 0.5;

    /// <summary>
    /// The scroll viewer hosting both sidebar lists; positions are measured in its coordinate space so scroll clamping is
    /// accounted for.
    /// </summary>
    private readonly ScrollViewer _scroll;

    /// <summary>
    /// The Alive section header.
    /// </summary>
    private readonly Control _aliveHeader;

    /// <summary>
    /// The panel wrapping <see cref="_aliveList"/>; raised in z-order while a row glides up into it from Idle.
    /// </summary>
    private readonly Control _alivePanel;

    /// <summary>
    /// The Alive sessions list.
    /// </summary>
    private readonly ItemsControl _aliveList;

    /// <summary>
    /// The Idle section header.
    /// </summary>
    private readonly Control _idleHeader;

    /// <summary>
    /// The Idle sessions list.
    /// </summary>
    private readonly ItemsControl _idleList;

    /// <summary>
    /// Number of active upward glides in <see cref="_aliveList"/> keeping <see cref="_alivePanel"/> above Idle.
    /// </summary>
    private int _aliveOverlayCount;

    /// <summary>
    /// Creates a motion coordinator for the sidebar's Alive and Idle lists and hooks container cleanup for recycling.
    /// </summary>
    public SidebarMotion(
        ScrollViewer scroll,
        Control aliveHeader,
        Control alivePanel,
        ItemsControl aliveList,
        Control idleHeader,
        ItemsControl idleList)
    {
        _scroll = scroll;
        _aliveHeader = aliveHeader;
        _alivePanel = alivePanel;
        _aliveList = aliveList;
        _idleHeader = idleHeader;
        _idleList = idleList;

        _aliveList.ContainerClearing += OnContainerClearing;
        _idleList.ContainerClearing += OnContainerClearing;
    }

    /// <summary>
    /// Runs <paramref name="apply"/> and animates any visible sidebar rows and section headers that moved or appeared.
    /// </summary>
    public void Animate(Action apply)
    {
        if (!CanAnimate())
        {
            apply();
            return;
        }

        var prevItems = SnapshotItems();
        var before = CapturePositions();

        apply();
        _scroll.UpdateLayout();

        AnimateHeader(_aliveHeader, before);
        AnimateHeader(_idleHeader, before);
        AnimateList(_aliveList, before, prevItems, isAliveList: true);
        AnimateList(_idleList, before, prevItems, isAliveList: false);
    }

    /// <summary>
    /// Whether the sidebar is laid out on a visible window so render frames will run.
    /// </summary>
    private bool CanAnimate() =>
        TopLevel.GetTopLevel(_scroll) is { IsVisible: true } top
        && top is not Window { WindowState: WindowState.Minimized }
        && _scroll.IsEffectivelyVisible
        && _scroll.Bounds.Width > 0
        && _scroll.Bounds.Height > 0;

    /// <summary>
    /// Collects every item currently listed in Alive or Idle so genuinely new items can be distinguished from off-screen
    /// ones entering the viewport.
    /// </summary>
    private HashSet<object> SnapshotItems()
    {
        var items = new HashSet<object>(ReferenceEqualityComparer.Instance);
        AddItems(items, _aliveList.ItemsSource);
        AddItems(items, _idleList.ItemsSource);
        return items;
    }

    /// <summary>
    /// Adds every non-null element of <paramref name="source"/> to <paramref name="items"/>.
    /// </summary>
    private static void AddItems(HashSet<object> items, IEnumerable? source)
    {
        if (source is null) return;

        foreach (var item in source)
        {
            if (item is not null) items.Add(item);
        }
    }

    /// <summary>
    /// Captures the current visual position of each visible header and realized row, then clears in-flight transforms so
    /// post-update layout positions are exact.
    /// </summary>
    private Dictionary<object, Point> CapturePositions()
    {
        var before = new Dictionary<object, Point>(ReferenceEqualityComparer.Instance);

        CaptureControl(_aliveHeader, _aliveHeader, before);
        CaptureControl(_idleHeader, _idleHeader, before);
        CaptureList(_aliveList, before);
        CaptureList(_idleList, before);

        _aliveOverlayCount = 0;
        _alivePanel.ZIndex = 0;

        return before;
    }

    /// <summary>
    /// Captures and resets every realized container in <paramref name="list"/>.
    /// </summary>
    private void CaptureList(ItemsControl list, Dictionary<object, Point> before)
    {
        foreach (var container in list.GetRealizedContainers())
        {
            if (container.DataContext is { } item) CaptureControl(item, container, before);
        }
    }

    /// <summary>
    /// Records <paramref name="control"/>'s current visual position under <paramref name="key"/> and resets any active glide.
    /// </summary>
    private void CaptureControl(object key, Control control, Dictionary<object, Point> before)
    {
        if (control.IsEffectivelyVisible && control.Bounds.Height > 0 && control.TranslatePoint(default, _scroll) is { } pos)
        {
            before[key] = pos;
        }

        ResetContainer(control);
    }

    /// <summary>
    /// Glides a section header from its prior position, or fades it in if it just became visible.
    /// </summary>
    private void AnimateHeader(Control header, Dictionary<object, Point> before)
    {
        if (!header.IsEffectivelyVisible || header.Bounds.Height <= 0 || header.TranslatePoint(default, _scroll) is not { } to)
        {
            return;
        }

        if (before.TryGetValue(header, out var from))
        {
            var delta = from - to;
            if (Math.Abs(delta.Y) > MinDelta || Math.Abs(delta.X) > MinDelta)
            {
                Glide.Play(header, delta, DurationMs);
            }
        }
        else
        {
            Glide.Play(header, new Vector(0, -EnterOffset), DurationMs, fade: true);
        }
    }

    /// <summary>
    /// Glides moved rows to their new positions and fades in rows that just appeared in <paramref name="list"/>.
    /// </summary>
    private void AnimateList(ItemsControl list, Dictionary<object, Point> before, HashSet<object> prevItems, bool isAliveList)
    {
        if (!list.IsEffectivelyVisible) return;

        foreach (var container in list.GetRealizedContainers())
        {
            if (container.DataContext is not { } item
                || !container.IsEffectivelyVisible
                || container.Bounds.Height <= 0
                || container.TranslatePoint(default, _scroll) is not { } to)
            {
                continue;
            }

            if (before.TryGetValue(item, out var from))
            {
                var delta = from - to;
                if (Math.Abs(delta.Y) > MinDelta || Math.Abs(delta.X) > MinDelta)
                {
                    PlayMove(container, delta, isAliveList);
                }
            }
            else if (item is not SessionListItemViewModel { IsLeaving: true })
            {
                // Newly created items drop gently into place; off-screen items entering the viewport rise gently.
                var offset = prevItems.Contains(item) ? EnterOffset : -EnterOffset;
                Glide.Play(container, new Vector(0, offset), DurationMs, fade: true);
            }
        }
    }

    /// <summary>
    /// Glides a moved container into place, raising upward movers (and the Alive panel when needed) so they pass cleanly over
    /// rows shifting aside.
    /// </summary>
    private void PlayMove(Control container, Vector delta, bool isAliveList)
    {
        var movingUp = delta.Y > 0;
        var raiseAlive = isAliveList && movingUp;

        if (movingUp) container.ZIndex = 2;

        if (raiseAlive)
        {
            _aliveOverlayCount++;
            _alivePanel.ZIndex = 1;
        }

        Glide.Play(container, delta, DurationMs, done: () =>
        {
            container.ZIndex = 0;
            if (raiseAlive && --_aliveOverlayCount <= 0)
            {
                _aliveOverlayCount = 0;
                _alivePanel.ZIndex = 0;
            }
        });
    }

    /// <summary>
    /// Clears any transform, opacity, or z-index left on a container before <see cref="VirtualizingStackPanel"/> recycles it.
    /// </summary>
    private static void OnContainerClearing(object? sender, ContainerClearingEventArgs e) => ResetContainer(e.Container);

    /// <summary>
    /// Restores a container's transform, opacity, and z-index to their resting values.
    /// </summary>
    private static void ResetContainer(Control container)
    {
        container.RenderTransform = null;
        container.Opacity = 1;
        container.ZIndex = 0;
    }
}
