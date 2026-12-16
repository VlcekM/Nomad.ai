using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Styling;
using Avalonia.VisualTree;

namespace Nomad.Mobile.Markdown;

/// <summary>
/// A Markdown paragraph that draws the desktop's rounded pill behind each inline code range before the text (Nomad.App's
/// MarkdownTextBlock, on a plain <see cref="TextBlock"/>: transcript text isn't selectable on the phone, so a drag on it scrolls).
/// </summary>
public sealed class CodePillTextBlock : TextBlock
{
    private static readonly ConditionalWeakTable<InlineCollection, List<(int Start, int Length)>> CodeRanges = new();

    /// <summary>The thin space either side of a code pill, which keeps it off its neighbors.</summary>
    public const string PillGap = " ";

    private IBrush? _background;
    private Pen? _border;
    private double _pillHeight;
    private bool _resourcesResolved;
    private ThemeVariant? _resolvedTheme;
    private TextLayout? _cachedLayout;
    private List<Rect>? _cachedPills;

    protected override Type StyleKeyOverride => typeof(TextBlock);

    public CodePillTextBlock()
    {
        ActualThemeVariantChanged += (_, _) => _resourcesResolved = false;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_resolvedTheme != ActualThemeVariant)
        {
            _resourcesResolved = false;
        }
    }

    public static void AddCodeRange(InlineCollection inlines, int start, int length) =>
        CodeRanges.GetValue(inlines, static _ => []).Add((start, length));

    protected override void RenderTextLayout(DrawingContext context, Point origin)
    {
        if (Inlines is { } inlines && CodeRanges.TryGetValue(inlines, out var ranges) && ranges.Count > 0)
        {
            if (!_resourcesResolved)
            {
                var inBubble = this.GetVisualAncestors().OfType<Border>().Any(b => b.Classes.Contains("userbubble"));
                _background = inBubble ? Brush("BgInputBrush", "#161617") : Brush("BgRaisedBrush", "#1B1B1D");
                _border = new Pen(Brush("InlineCodeBorderBrush", "#2E2E30"), 1);
                var codeSize = this.TryFindResource("CodeFontSize", out var size) && size is double d ? d : 13;
                _pillHeight = Math.Round(codeSize + 6);
                _resolvedTheme = ActualThemeVariant;
                _resourcesResolved = true;
                _cachedLayout = null;
            }

            var layout = TextLayout;
            if (!ReferenceEquals(layout, _cachedLayout) || _cachedPills is null)
            {
                _cachedPills ??= [];
                _cachedPills.Clear();
                foreach (var (start, length) in ranges)
                {
                    // One rect per line the range covers (a long code span can wrap).
                    foreach (var rect in layout.HitTestTextRange(start, length))
                    {
                        var y = rect.Y + ((rect.Height - _pillHeight) / 2) + 1;
                        _cachedPills.Add(new Rect(rect.X - 3, y, rect.Width + 6, _pillHeight).Deflate(0.5));
                    }
                }

                _cachedLayout = layout;
            }

            foreach (var pill in _cachedPills)
            {
                context.DrawRectangle(_background, _border, new RoundedRect(pill.Translate(origin), 4));
            }
        }

        base.RenderTextLayout(context, origin);
    }

    private IBrush Brush(string key, string fallback) =>
        this.TryFindResource(key, ActualThemeVariant, out var value) && value is IBrush brush ? brush : new SolidColorBrush(Color.Parse(fallback));
}
