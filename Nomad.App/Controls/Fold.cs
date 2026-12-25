using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Nomad.App.Controls;

/// <summary>
/// <c>c:Fold.IsOpen</c>: instead of popping in and out like <c>IsVisible</c>, the control unfolds its height from 0
/// and fades in, sliding down a little, and folds away the same way (200 ms, cubic ease-out). A change mid-flight
/// retargets from where it is. Runs on render frames, only while moving.
/// </summary>
public static class Fold
{
    public static readonly AttachedProperty<bool> IsOpenProperty =
        AvaloniaProperty.RegisterAttached<Control, bool>("IsOpen", typeof(Fold));

    private const double DurationMs = 200;
    private const double Slide = 4;

    // A frame longer than this (rows being built as a list unfolds) counts as one ordinary frame, so the fold pauses
    // through the stall instead of jumping most of the way in a single frame.
    private static readonly TimeSpan LongFrame = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan Frame = TimeSpan.FromMilliseconds(16);

    private sealed class Run
    {
        public bool Open;
        public bool WasClipped;
        public double FromHeight;
        public double ToHeight;
        public double FromOpacity;
        public TimeSpan? Start;
        public TimeSpan Last;
    }

    private static readonly Dictionary<Control, Run> Runs = [];

    static Fold()
    {
        IsOpenProperty.Changed.AddClassHandler<Control>((control, e) => Begin(control, e.GetNewValue<bool>()));
    }

    public static bool GetIsOpen(Control control) => control.GetValue(IsOpenProperty);

    public static void SetIsOpen(Control control, bool value) => control.SetValue(IsOpenProperty, value);

    private static void Begin(Control control, bool open)
    {
        // Not laid out yet (a template being built, a list loading), or not on screen (the window in the tray or minimized,
        // where no frame may come): take the state at once.
        if (TopLevel.GetTopLevel(control) is not { } top || !IsOnScreen(top) || (!control.IsVisible && !open)
            || (control.Parent as Control)?.Bounds.Width is null or <= 0)
        {
            Runs.Remove(control);
            control.IsVisible = open;
            return;
        }

        var wasClipped = Runs.TryGetValue(control, out var previous) ? previous.WasClipped : control.ClipToBounds;
        var from = control.IsVisible ? control.Bounds.Height : 0;
        var opacity = control.IsVisible ? control.Opacity : 0;
        control.ClipToBounds = true;
        control.IsVisible = true;

        double to = 0;
        if (open)
        {
            // Its natural height at the width it will get.
            var width = control.Bounds.Width > 0 ? control.Bounds.Width : ((Control)control.Parent!).Bounds.Width - control.Margin.Left - control.Margin.Right;
            control.Height = double.NaN;
            control.Measure(new Size(Math.Max(0, width), double.PositiveInfinity));
            to = Math.Max(0, control.DesiredSize.Height - control.Margin.Top - control.Margin.Bottom);
        }

        control.Height = from;
        control.Opacity = opacity;

        // Each change asks a frame of its own: one asked earlier may never come (the window hidden meanwhile), and waiting on
        // it would leave the control folded at 0 for good. A frame of a run since replaced does nothing.
        var run = new Run { Open = open, WasClipped = wasClipped, FromHeight = from, ToHeight = to, FromOpacity = opacity };
        Runs[control] = run;
        top.RequestAnimationFrame(t => Step(control, run, t));
    }

    /// <summary>
    /// Whether the window shows, so render frames come.
    /// </summary>
    private static bool IsOnScreen(TopLevel top) => top.IsVisible && top is not Window { WindowState: WindowState.Minimized };

    private static void Step(Control control, Run run, TimeSpan time)
    {
        if (!Runs.TryGetValue(control, out var current) || !ReferenceEquals(current, run)) return;

        run.Start ??= time;
        if (time - run.Last > LongFrame && run.Last > TimeSpan.Zero)
        {
            run.Start += time - run.Last - Frame;
        }

        run.Last = time;
        var progress = Math.Clamp((time - run.Start.Value).TotalMilliseconds / DurationMs, 0, 1);
        var eased = 1 - Math.Pow(1 - progress, 3);

        control.Height = run.FromHeight + ((run.ToHeight - run.FromHeight) * eased);
        control.Opacity = run.FromOpacity + (((run.Open ? 1 : 0) - run.FromOpacity) * eased);
        var transform = control.RenderTransform as TranslateTransform ?? new TranslateTransform();
        transform.Y = run.Open ? -Slide * (1 - eased) : -Slide * eased;
        control.RenderTransform = transform;

        if (progress < 1 && TopLevel.GetTopLevel(control) is { } top)
        {
            top.RequestAnimationFrame(t => Step(control, run, t));
            return;
        }

        // Settled: give the height back to layout (the content may still grow), or hide.
        Runs.Remove(control);
        control.IsVisible = run.Open;
        control.ClipToBounds = run.WasClipped;
        control.Height = double.NaN;
        control.Opacity = 1;
        transform.Y = 0;
    }
}
