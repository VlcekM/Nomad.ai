using Avalonia.Input.Platform;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Styling;

namespace Nomad.App.Markdown;

/// <summary>
/// A markdown paragraph. Inline code is plain text in it (so a selection can start, end and copy inside it), and
/// this draws the rounded pill behind each code range before the text.
/// </summary>
public sealed class MarkdownTextBlock : SelectableTextBlock
{
    private static readonly ConditionalWeakTable<InlineCollection, List<(int Start, int Length)>> CodeRanges = new();

    /// <summary>The thin space either side of a code pill: drawn as a gap, left out of copied text.</summary>
    public const string PillGap = " ";

    private ThemeVariant? _resolvedTheme;
    private double _resolvedCodeSize;
    private IBrush? _background;
    private Pen? _border;
    private double _pillHeight;
    private TextLayout? _cachedLayout;
    private List<Rect>? _cachedPills;

    public MarkdownTextBlock()
    {
        CopyingToClipboard += async (_, e) =>
        {
            // A selection over several blocks is copied whole by SelectionAssist.
            if (!Controls.SelectionAssist.IsSpanning(this) && SelectedText is { } text && text.Contains(PillGap, StringComparison.Ordinal) && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
            {
                e.Handled = true;
                await clipboard.SetTextAsync(text.Replace(PillGap, "", StringComparison.Ordinal));
            }
        };
    }

    protected override Type StyleKeyOverride => typeof(SelectableTextBlock);

    public static void AddCodeRange(InlineCollection inlines, int start, int length) =>
        CodeRanges.GetValue(inlines, static _ => []).Add((start, length));

    protected override void RenderTextLayout(DrawingContext context, Point origin)
    {
        if (Inlines is { } inlines && CodeRanges.TryGetValue(inlines, out var ranges) && ranges.Count > 0)
        {
            var theme = ActualThemeVariant;
            var codeSize = MarkdownStyle.Current.CodeSize;
            if (_background is null || _resolvedTheme != theme || _resolvedCodeSize != codeSize)
            {
                _background = Brush("BgRaisedBrush", "#1F1F1F");
                _border = new Pen(Brush("InlineCodeBorderBrush", "#393939"), 1);
                _pillHeight = Math.Round(codeSize + 6);
                _resolvedTheme = theme;
                _resolvedCodeSize = codeSize;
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

    private static IBrush Brush(string key, string fallback) =>
        Application.Current is { } app && app.TryGetResource(key, app.ActualThemeVariant, out var value) && value is IBrush brush ? brush : new SolidColorBrush(Color.Parse(fallback));
}
