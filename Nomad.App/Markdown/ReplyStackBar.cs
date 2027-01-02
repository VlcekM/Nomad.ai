using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Nomad.App.Markdown;

/// <summary>
/// A rounded horizontal stacked proportion bar with subtle gaps between segments.
/// </summary>
internal sealed class ReplyStackBar : Control
{
    /// <summary>
    /// Horizontal gap in pixels separating adjacent segments.
    /// </summary>
    private const double SegmentGap = 2;

    /// <summary>
    /// Minimum drawn width for any non-zero segment so small shares remain visible.
    /// </summary>
    private const double MinSegmentWidth = 4;

    /// <summary>
    /// Ordered share fractions and brushes for each positive segment.
    /// </summary>
    private readonly List<(double Share, IBrush Brush)> _segments;

    /// <summary>
    /// Create a stacked proportion bar for the given segments.
    /// </summary>
    public ReplyStackBar(List<(double Share, IBrush Brush)> segments)
    {
        _segments = segments;
        Height = 14;
    }

    /// <summary>
    /// Draw all segments inside a pill-shaped clip with thin separators between them.
    /// </summary>
    public override void Render(DrawingContext context)
    {
        var width = Bounds.Width;
        var height = Bounds.Height;
        if (width <= 2 || height <= 2 || _segments.Count == 0) return;

        var clip = new RoundedRect(new Rect(0, 0, width, height), height / 2);
        using (context.PushClip(clip))
        {
            var totalGap = SegmentGap * Math.Max(0, _segments.Count - 1);
            var usable = Math.Max(0, width - totalGap);
            var widths = new double[_segments.Count];
            var sum = 0.0;
            for (var i = 0; i < _segments.Count; i++)
            {
                widths[i] = Math.Max(MinSegmentWidth, _segments[i].Share * usable);
                sum += widths[i];
            }

            if (sum > usable && sum > 0)
            {
                var scale = usable / sum;
                for (var i = 0; i < widths.Length; i++)
                {
                    widths[i] *= scale;
                }
            }

            var x = 0.0;
            for (var i = 0; i < _segments.Count; i++)
            {
                var segmentWidth = i == _segments.Count - 1 ? Math.Max(0, width - x) : widths[i];
                if (segmentWidth > 0.5)
                    context.FillRectangle(_segments[i].Brush, new Rect(x, 0, segmentWidth, height));

                x += segmentWidth + SegmentGap;
            }
        }
    }
}
