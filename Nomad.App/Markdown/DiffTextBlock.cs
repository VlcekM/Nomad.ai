using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Nomad.App.Markdown;

/// <summary>
/// Semantic role of one line inside a fenced <c>diff</c> or <c>patch</c> code block.
/// </summary>
internal enum DiffLineKind
{
    /// <summary>
    /// Unchanged context line.
    /// </summary>
    Context,

    /// <summary>
    /// Added line starting with <c>+</c>.
    /// </summary>
    Add,

    /// <summary>
    /// Removed line starting with <c>-</c>.
    /// </summary>
    Remove,

    /// <summary>
    /// Hunk header line starting with <c>@@</c>.
    /// </summary>
    Hunk,

    /// <summary>
    /// File or patch metadata header (<c>diff</c>, <c>index</c>, <c>---</c>, <c>+++</c>).
    /// </summary>
    Header,
}

/// <summary>
/// Selectable code block that paints full-width theme-aware diff highlights behind each line
/// while keeping multi-line text selection and clipboard copy intact.
/// </summary>
internal sealed class DiffTextBlock : SelectableTextBlock
{
    /// <summary>
    /// Ordered diff classification matching each line in <see cref="TextBlock.Inlines"/>.
    /// </summary>
    private readonly IReadOnlyList<DiffLineKind> _lines;

    /// <summary>
    /// Create a diff code text block with the classified lines.
    /// </summary>
    public DiffTextBlock(IReadOnlyList<DiffLineKind> lines)
    {
        _lines = lines;
    }

    /// <summary>
    /// Reuse <see cref="SelectableTextBlock"/> styling so selection highlights match regular prose and code.
    /// </summary>
    protected override Type StyleKeyOverride => typeof(SelectableTextBlock);

    /// <summary>
    /// Paint edge-to-edge diff backgrounds and left accent strips before drawing the text layout.
    /// </summary>
    protected override void RenderTextLayout(DrawingContext context, Point origin)
    {
        if (_lines.Count > 0 && Bounds.Width > 0)
        {
            var addBg = ThemeBrush("DiffAddBgBrush", "#1B3B20");
            var addAccent = ThemeBrush("DiffAddBrush", "#52C664");
            var delBg = ThemeBrush("DiffDelBgBrush", "#431B20");
            var delAccent = ThemeBrush("DiffDelBrush", "#E0485E");
            var hunkBg = ThemeBrush("LinkSubtleBrush", "#263B78C8");

            var textLines = TextLayout.TextLines;
            var y = origin.Y;
            var count = Math.Min(_lines.Count, textLines.Count);
            for (var i = 0; i < count; i++)
            {
                var height = textLines[i].Height;
                var band = new Rect(0, y, Bounds.Width, height);
                switch (_lines[i])
                {
                    case DiffLineKind.Add:
                        context.FillRectangle(addBg, band);
                        context.FillRectangle(addAccent, new Rect(0, y, 2.5, height));
                        break;
                    case DiffLineKind.Remove:
                        context.FillRectangle(delBg, band);
                        context.FillRectangle(delAccent, new Rect(0, y, 2.5, height));
                        break;
                    case DiffLineKind.Hunk:
                        context.FillRectangle(hunkBg, band);
                        break;
                }

                y += height;
            }
        }

        base.RenderTextLayout(context, origin);
    }

    /// <summary>
    /// Look up a brush from the active theme dictionary with a safe fallback.
    /// </summary>
    private IBrush ThemeBrush(string key, string fallback) =>
        Application.Current is { } app && app.TryGetResource(key, ActualThemeVariant, out var value) && value is IBrush brush
            ? brush
            : new SolidColorBrush(Color.Parse(fallback));
}
