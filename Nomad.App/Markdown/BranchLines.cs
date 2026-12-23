using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Nomad.App.Markdown;

/// <summary>
/// Connect the common node to the centers of the occupied columns, even on a partially filled final row.
/// </summary>
internal sealed class BranchLines : Control
{
    /// <summary>
    /// The common node's outline color.
    /// </summary>
    private readonly Pen _pen;

    /// <summary>
    /// Draw the common stem below the branches when they rejoin.
    /// </summary>
    private readonly bool _join;

    /// <summary>
    /// How many branches meet the horizontal line.
    /// </summary>
    private int _count;

    /// <summary>
    /// Total columns including any empty ones.
    /// </summary>
    private int _columns;

    /// <summary>
    /// Reserve a small gap for the two levels of connectors.
    /// </summary>
    public BranchLines(IBrush brush, bool join)
    {
        _pen = new Pen(brush, 1.5);
        _join = join;
        Height = 30;
    }

    /// <summary>
    /// Follow the neighboring grid when it wraps.
    /// </summary>
    public void SetBranches(int count, int? columns = null)
    {
        _count = count;
        _columns = columns ?? count;
        InvalidateVisual();
    }

    /// <summary>
    /// Span all occupied branch centers and the common stem.
    /// </summary>
    public override void Render(DrawingContext context)
    {
        if (_columns == 0) return;

        var center = Bounds.Width / 2;
        var step = Bounds.Width / _columns;
        var mid = Bounds.Height / 2;
        var common = _join ? Bounds.Height : 0;
        var ends = _join ? -3 : Bounds.Height + 3;
        var last = Math.Max(center, step * (_count - 0.5));

        context.DrawLine(_pen, new Point(center, common), new Point(center, mid));
        context.DrawLine(_pen, new Point(step / 2, mid), new Point(last, mid));
        for (var i = 0; i < _count; i++)
        {
            var x = step * (i + 0.5);
            context.DrawLine(_pen, new Point(x, mid), new Point(x, ends));
        }
    }
}
