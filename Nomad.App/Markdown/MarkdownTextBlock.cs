using Avalonia.Input.Platform;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Styling;
using Avalonia.VisualTree;

namespace Nomad.App.Markdown;

/// <summary>
/// A markdown paragraph. Inline code is plain text in it (so a selection can start, end and copy inside it), and
/// this draws the rounded pill behind each code range before the text.
/// </summary>
public sealed class MarkdownTextBlock : SelectableTextBlock
{
    private static readonly ConditionalWeakTable<InlineCollection, List<(int Start, int Length)>> CodeRanges = new();

    /// <summary>
    /// How far, in pixels, the pointer may move after a code double-click and still keep its selection.
    /// </summary>
    private const double JitterDistance = 3;

    /// <summary>
    /// Where the press that selected a whole code range happened, until the pointer moves away from it.
    /// </summary>
    private Point? _codeDoubleClick;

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

    /// <summary>
    /// Selects a whole code range on a left double-click inside it, instead of the word under the pointer.
    /// </summary>
    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        _codeDoubleClick = null;
        var press = e.GetPosition(this);

        // Hit-test before the base handler: it invalidates the formatted layout when it changes the selection.
        var code = FindDoubleClickedCode(e, press);
        base.OnPointerPressed(e);
        if (code.Length == 0) return;

        _codeDoubleClick = press;
        SetCurrentValue(SelectionStartProperty, code.Start);
        SetCurrentValue(SelectionEndProperty, code.Start + code.Length);
    }

    /// <summary>
    /// Keeps a double-clicked code selection while the pointer jitters during the second click, so it doesn't turn back
    /// into a word selection.
    /// </summary>
    protected override void OnPointerMoved(PointerEventArgs e)
    {
        if (_codeDoubleClick is { } press && e.Pointer.Captured == this && IsJitter(e.GetPosition(this) - press)) return;

        _codeDoubleClick = null;
        base.OnPointerMoved(e);
    }

    /// <summary>
    /// The code range a left double-click landed in, or an empty range when it isn't one.
    /// </summary>
    private (int Start, int Length) FindDoubleClickedCode(PointerPressedEventArgs e, Point press)
    {
        var kind = e.GetCurrentPoint(this).Properties.PointerUpdateKind;
        if (e.ClickCount != 2 || kind != PointerUpdateKind.LeftButtonPressed) return default;
        if (Inlines is not { } inlines || !CodeRanges.TryGetValue(inlines, out var ranges)) return default;

        var position = TextLayout.HitTestPoint(press - new Point(Padding.Left, Padding.Top)).TextPosition;
        return ranges.Find(range => position >= range.Start && position < range.Start + range.Length);
    }

    /// <summary>
    /// Whether a pointer offset is small enough to count as jitter rather than a drag.
    /// </summary>
    private static bool IsJitter(Vector offset) => Math.Abs(offset.X) <= JitterDistance && Math.Abs(offset.Y) <= JitterDistance;

    protected override void RenderTextLayout(DrawingContext context, Point origin)
    {
        if (Inlines is { } inlines && CodeRanges.TryGetValue(inlines, out var ranges) && ranges.Count > 0)
        {
            var theme = ActualThemeVariant;
            var codeSize = MarkdownStyle.Current.CodeSize;
            if (_background is null || _resolvedTheme != theme || _resolvedCodeSize != codeSize)
            {
                var outline = Brush("InlineCodeBorderBrush", "#393939");
                var inBubble = this.GetVisualAncestors().OfType<Border>().Any(b => b.Classes.Contains("bubble"));
                _background = inBubble
                    ? Brush("BgInputBrush", "#161617")
                    : outline;
                _border = new Pen(outline, 1);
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
