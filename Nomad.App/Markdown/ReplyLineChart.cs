using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Rendering;

namespace Nomad.App.Markdown;

/// <summary>
/// Interactive line and area chart for ordered numeric series in a <see cref="ReplyVisualView"/>.
/// Renders horizontal gridlines, a shaded area under the curve, data markers and a hover readout.
/// </summary>
internal sealed class ReplyLineChart : Control, ICustomHitTest
{
    /// <summary>
    /// Top inset reserved for the hover readout pill and top marker halo.
    /// </summary>
    private const double TopPadding = 14;

    /// <summary>
    /// Bottom inset reserved for X-axis labels.
    /// </summary>
    private const double BottomPadding = 24;

    /// <summary>
    /// Right inset so the final point's marker never clips.
    /// </summary>
    private const double RightPadding = 10;

    /// <summary>
    /// Minimum horizontal spacing between rendered X-axis labels.
    /// </summary>
    private const double MinLabelSpacing = 54;

    /// <summary>
    /// Ordered series rows to plot.
    /// </summary>
    private readonly List<ReplyRow> _rows;

    /// <summary>
    /// Primary accent color for the line, points and gradient fill.
    /// </summary>
    private readonly Color _accent;

    /// <summary>
    /// Font settings captured when the visual was constructed.
    /// </summary>
    private readonly MarkdownStyle _style;

    /// <summary>
    /// Minimum data value across the series.
    /// </summary>
    private readonly double _minValue;

    /// <summary>
    /// Maximum data value across the series.
    /// </summary>
    private readonly double _maxValue;

    /// <summary>
    /// Currently hovered point index, or null when the pointer is outside.
    /// </summary>
    private int? _hoveredIndex;

    /// <summary>
    /// Create a line chart for the given rows and accent color.
    /// </summary>
    public ReplyLineChart(List<ReplyRow> rows, Color accent, MarkdownStyle style)
    {
        _rows = rows;
        _accent = accent;
        _style = style;
        _minValue = rows.Min(row => (double)row.Number);
        _maxValue = rows.Max(row => (double)row.Number);
        Height = 168;
        Cursor = new Cursor(StandardCursorType.Cross);
        Classes.Add("tap");
    }

    /// <summary>
    /// Repaint when the active theme changes so gridlines and labels follow the palette.
    /// </summary>
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ActualThemeVariantChanged += OnThemeChanged;
    }

    /// <summary>
    /// Detach the theme listener when unloaded.
    /// </summary>
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ActualThemeVariantChanged -= OnThemeChanged;
        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>
    /// Track the nearest data point while the pointer moves across the plot.
    /// </summary>
    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_rows.Count < 2 || Bounds.Width <= 40) return;

        var plot = PlotRect(ResolveLeftPadding());
        if (plot.Width <= 0) return;

        var t = Math.Clamp((e.GetPosition(this).X - plot.Left) / plot.Width, 0, 1);
        var nearest = (int)Math.Round(t * (_rows.Count - 1));
        if (nearest == _hoveredIndex) return;

        _hoveredIndex = nearest;
        InvalidateVisual();
    }

    /// <summary>
    /// Clear the hover crosshair when the pointer leaves the chart.
    /// </summary>
    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_hoveredIndex is null) return;

        _hoveredIndex = null;
        InvalidateVisual();
    }

    /// <summary>
    /// Accept pointer hit-tests anywhere inside the chart bounds so hovering above or below the curve tracks points.
    /// </summary>
    public bool HitTest(Point point) => new Rect(Bounds.Size).Contains(point);

    /// <summary>
    /// Paint gridlines, area fill, polyline, markers, axis labels and optional hover readout.
    /// </summary>
    public override void Render(DrawingContext context)
    {
        if (_rows.Count < 2 || Bounds.Width < 60 || Bounds.Height < 60) return;

        var (low, high) = AxisBounds();
        var axisBrush = ThemeBrush("TextSecondaryBrush", "#A9A9A5");
        var lineBrush = ThemeBrush("ReplyLineBrush", "#424242");
        var surfaceBrush = ThemeBrush("ReplySurfaceBrush", "#303030");
        var primaryBrush = ThemeBrush("TextPrimaryBrush", "#F0F0EE");

        var leftPadding = ResolveLeftPadding(low, high, axisBrush);
        var plot = PlotRect(leftPadding);
        if (plot.Width <= 8 || plot.Height <= 8) return;

        var points = ComputePoints(plot, low, high);
        DrawGrid(context, plot, low, high, lineBrush, axisBrush);
        DrawAreaAndLine(context, plot, points);
        DrawMarkers(context, points, surfaceBrush);
        DrawXAxisLabels(context, plot, points, axisBrush);

        if (_hoveredIndex is { } hovered && hovered >= 0 && hovered < points.Length)
            DrawHoverOverlay(context, plot, points[hovered], _rows[hovered], lineBrush, surfaceBrush, primaryBrush);
    }

    /// <summary>
    /// Trigger a redraw when the theme changes.
    /// </summary>
    private void OnThemeChanged(object? sender, EventArgs e) => InvalidateVisual();

    /// <summary>
    /// Compute padded vertical axis bounds so flat series stay centered and extremes have breathing room.
    /// </summary>
    private (double Low, double High) AxisBounds()
    {
        var span = _maxValue - _minValue;
        if (span < 1e-9)
        {
            var pad = Math.Max(1.0, Math.Abs(_maxValue) * 0.2);
            return (_minValue - pad, _maxValue + pad);
        }

        var margin = span * 0.1;
        var low = _minValue >= 0 ? Math.Max(0, _minValue - margin) : _minValue - margin;
        var high = _maxValue <= 0 ? Math.Min(0, _maxValue + margin) : _maxValue + margin;
        return (low, high);
    }

    /// <summary>
    /// Estimate the left margin required for Y-axis labels.
    /// </summary>
    private double ResolveLeftPadding()
    {
        var (low, high) = AxisBounds();
        return ResolveLeftPadding(low, high, ThemeBrush("TextSecondaryBrush", "#A9A9A5"));
    }

    /// <summary>
    /// Measure the widest Y-axis label to keep the plot aligned without clipping text.
    /// </summary>
    private double ResolveLeftPadding(double low, double high, IBrush axisBrush)
    {
        var mid = (low + high) / 2;
        var width = Math.Max(
            MeasureText(FormatAxis(high), axisBrush).Width,
            Math.Max(MeasureText(FormatAxis(mid), axisBrush).Width, MeasureText(FormatAxis(low), axisBrush).Width));
        return Math.Clamp(Math.Ceiling(width) + 10, 34, 72);
    }

    /// <summary>
    /// Compute the inner plot rectangle inside the control bounds.
    /// </summary>
    private Rect PlotRect(double leftPadding) => new(
        leftPadding,
        TopPadding,
        Math.Max(0, Bounds.Width - leftPadding - RightPadding),
        Math.Max(0, Bounds.Height - TopPadding - BottomPadding));

    /// <summary>
    /// Map each data row to its pixel coordinate inside the plot area.
    /// </summary>
    private Point[] ComputePoints(Rect plot, double low, double high)
    {
        var span = Math.Max(1e-9, high - low);
        var points = new Point[_rows.Count];
        for (var i = 0; i < _rows.Count; i++)
        {
            var x = plot.Left + (plot.Width * i / (_rows.Count - 1));
            var ratio = ((double)_rows[i].Number - low) / span;
            var y = plot.Bottom - (plot.Height * Math.Clamp(ratio, 0, 1));
            points[i] = new Point(x, y);
        }

        return points;
    }

    /// <summary>
    /// Draw top, middle and bottom horizontal gridlines, a stronger zero baseline if crossed, and Y-axis ticks.
    /// </summary>
    private void DrawGrid(DrawingContext context, Rect plot, double low, double high, IBrush lineBrush, IBrush axisBrush)
    {
        var gridPen = new Pen(new SolidColorBrush(ResolveColor(lineBrush)) { Opacity = 0.65 }, 1);
        var ticks = new[] { (1.0, high), (0.5, (low + high) / 2), (0.0, low) };
        foreach (var (fraction, value) in ticks)
        {
            var y = plot.Bottom - (plot.Height * fraction);
            context.DrawLine(gridPen, new Point(plot.Left, y), new Point(plot.Right, y));

            var label = MeasureText(FormatAxis(value), axisBrush);
            var lx = Math.Max(0, plot.Left - label.Width - 8);
            var ly = y - (label.Height / 2);
            context.DrawText(label, new Point(lx, ly));
        }

        if (low < 0 && high > 0)
        {
            var zeroRatio = (0 - low) / (high - low);
            var zeroY = plot.Bottom - (plot.Height * zeroRatio);
            var zeroPen = new Pen(lineBrush, 1.25);
            context.DrawLine(zeroPen, new Point(plot.Left, zeroY), new Point(plot.Right, zeroY));
        }
    }

    /// <summary>
    /// Paint the translucent gradient fill under the series and the crisp stroke along the points.
    /// </summary>
    private void DrawAreaAndLine(DrawingContext context, Rect plot, Point[] points)
    {
        var area = new StreamGeometry();
        using (var gc = area.Open())
        {
            gc.BeginFigure(new Point(points[0].X, plot.Bottom), true);
            foreach (var point in points)
            {
                gc.LineTo(point);
            }

            gc.LineTo(new Point(points[^1].X, plot.Bottom));
            gc.EndFigure(true);
        }

        var fill = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(68, _accent.R, _accent.G, _accent.B), 0),
                new GradientStop(Color.FromArgb(0, _accent.R, _accent.G, _accent.B), 1),
            },
        };
        context.DrawGeometry(fill, null, area);

        var stroke = new StreamGeometry();
        using (var gc = stroke.Open())
        {
            gc.BeginFigure(points[0], false);
            for (var i = 1; i < points.Length; i++)
            {
                gc.LineTo(points[i]);
            }

            gc.EndFigure(false);
        }

        var linePen = new Pen(new SolidColorBrush(_accent), 2.2, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        context.DrawGeometry(null, linePen, stroke);
    }

    /// <summary>
    /// Draw circular markers at every data point, or emphasize the hovered point.
    /// </summary>
    private void DrawMarkers(DrawingContext context, Point[] points, IBrush surfaceBrush)
    {
        var accentBrush = new SolidColorBrush(_accent);
        var ringPen = new Pen(surfaceBrush, 1.5);
        var showAll = points.Length <= 14;
        for (var i = 0; i < points.Length; i++)
        {
            var isHovered = _hoveredIndex == i;
            if (!showAll && !isHovered && i != 0 && i != points.Length - 1) continue;

            var radius = isHovered ? 4.8 : 3.2;
            context.DrawEllipse(accentBrush, ringPen, points[i], radius, radius);
        }
    }

    /// <summary>
    /// Draw non-overlapping X-axis labels underneath the plot.
    /// </summary>
    private void DrawXAxisLabels(DrawingContext context, Rect plot, Point[] points, IBrush axisBrush)
    {
        var maxLabels = Math.Max(2, (int)(plot.Width / MinLabelSpacing) + 1);
        var step = Math.Max(1, (int)Math.Ceiling((double)(_rows.Count - 1) / (maxLabels - 1)));
        var lastRight = double.NegativeInfinity;

        for (var i = 0; i < _rows.Count; i++)
        {
            var isLast = i == _rows.Count - 1;
            if (i % step != 0 && !isLast) continue;

            var text = MeasureText(_rows[i].Label, axisBrush);
            var x = isLast
                ? Math.Min(plot.Right - text.Width, points[i].X - (text.Width / 2))
                : Math.Max(plot.Left, points[i].X - (text.Width / 2));

            if (!isLast && x < lastRight + 8) continue;
            if (isLast && x < lastRight + 6) continue;

            context.DrawText(text, new Point(x, plot.Bottom + 6));
            lastRight = x + text.Width;
        }
    }

    /// <summary>
    /// Draw a vertical crosshair line and a compact floating readout pill for the hovered point.
    /// </summary>
    private void DrawHoverOverlay(
        DrawingContext context,
        Rect plot,
        Point point,
        ReplyRow row,
        IBrush lineBrush,
        IBrush surfaceBrush,
        IBrush primaryBrush)
    {
        var guidePen = new Pen(lineBrush, 1, new DashStyle([3, 3], 0));
        context.DrawLine(guidePen, new Point(point.X, plot.Top), new Point(point.X, plot.Bottom));

        var readout = MeasureText($"{row.Label}: {row.Value}", primaryBrush, FontWeight.SemiBold);
        var pillW = readout.Width + 14;
        var pillH = readout.Height + 6;
        var pillX = Math.Clamp(point.X - (pillW / 2), plot.Left, Math.Max(plot.Left, plot.Right - pillW));
        var pillY = point.Y - pillH - 10;
        if (pillY < 2) pillY = Math.Min(plot.Bottom - pillH - 4, point.Y + 10);

        var rect = new Rect(pillX, pillY, pillW, pillH);
        context.DrawRectangle(surfaceBrush, new Pen(new SolidColorBrush(_accent), 1), new RoundedRect(rect, 6));
        context.DrawText(readout, new Point(pillX + 7, pillY + 3));
    }

    /// <summary>
    /// Format a Y-axis tick cleanly without redundant trailing zeros.
    /// </summary>
    private static string FormatAxis(double value)
    {
        var abs = Math.Abs(value);
        if (abs >= 1_000_000) return $"{value / 1_000_000:0.#}M";
        if (abs >= 10_000) return $"{value / 1_000:0.#}k";
        if (abs >= 100) return Math.Round(value).ToString("0", CultureInfo.InvariantCulture);

        return value.ToString("0.##", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Build a formatted text run using the chat's current body font at a compact chart label size.
    /// </summary>
    private FormattedText MeasureText(string text, IBrush brush, FontWeight weight = FontWeight.Normal) => new(
        text,
        CultureInfo.InvariantCulture,
        FlowDirection.LeftToRight,
        new Typeface(_style.BodyFont, FontStyle.Normal, weight),
        Math.Max(10, _style.BodySize - 3),
        brush);

    /// <summary>
    /// Look up a brush from the active theme dictionary with a safe fallback.
    /// </summary>
    private IBrush ThemeBrush(string key, string fallback) =>
        Application.Current is { } app && app.TryGetResource(key, ActualThemeVariant, out var value) && value is IBrush brush
            ? brush
            : new SolidColorBrush(Color.Parse(fallback));

    /// <summary>
    /// Extract a concrete color from a theme brush when deriving semi-transparent pens.
    /// </summary>
    private static Color ResolveColor(IBrush brush) =>
        brush is ISolidColorBrush solid ? solid.Color : Color.Parse("#424242");
}
