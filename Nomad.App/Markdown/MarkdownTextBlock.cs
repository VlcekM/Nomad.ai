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
/// A markdown paragraph. Inline code and <c>&lt;kbd&gt;</c> shortcuts are plain text in it (so selection and copy work
/// naturally), and this draws rounded pills, color swatches and keycap borders behind those ranges before the text.
/// </summary>
public sealed class MarkdownTextBlock : SelectableTextBlock
{
    /// <summary>
    /// Character ranges rendered as inline code pills per inline collection.
    /// </summary>
    private static readonly ConditionalWeakTable<InlineCollection, List<(int Start, int Length)>> CodeRanges = new();

    /// <summary>
    /// Character ranges rendered as tactile keyboard keycaps (<c>&lt;kbd&gt;</c>) per inline collection.
    /// </summary>
    private static readonly ConditionalWeakTable<InlineCollection, List<(int Start, int Length)>> KeyRanges = new();

    /// <summary>
    /// Spacer ranges inside hex color code pills where a tiny color swatch square is painted.
    /// </summary>
    private static readonly ConditionalWeakTable<InlineCollection, List<(int Start, int Length, Color Color)>> SwatchRanges = new();

    /// <summary>
    /// How far, in pixels, the pointer may move after a code double-click and still keep its selection.
    /// </summary>
    private const double JitterDistance = 3;

    /// <summary>
    /// The thin space either side of a code pill: drawn as a gap, left out of copied text.
    /// </summary>
    public const string PillGap = " ";

    /// <summary>
    /// Leading non-copied gap inside a hex color pill reserved for painting the color swatch square.
    /// </summary>
    public const string SwatchGap = "     ";

    /// <summary>
    /// Where the press that selected a whole code range happened, until the pointer moves away from it.
    /// </summary>
    private Point? _codeDoubleClick;

    /// <summary>
    /// Theme variant used when cached brushes were resolved.
    /// </summary>
    private ThemeVariant? _resolvedTheme;

    /// <summary>
    /// Code font size used when cached pill metrics were computed.
    /// </summary>
    private double _resolvedCodeSize;

    /// <summary>
    /// Fill brush for inline code pills.
    /// </summary>
    private IBrush? _background;

    /// <summary>
    /// Border pen for inline code pills.
    /// </summary>
    private Pen? _border;

    /// <summary>
    /// Fill brush for keyboard keycap pills.
    /// </summary>
    private IBrush? _keyBackground;

    /// <summary>
    /// Outline pen for keyboard keycap pills.
    /// </summary>
    private Pen? _keyBorder;

    /// <summary>
    /// Bottom bevel brush for keyboard keycap pills.
    /// </summary>
    private IBrush? _keyShadow;

    /// <summary>
    /// Border pen around inline hex color swatches so dark and light colors stay visible.
    /// </summary>
    private Pen? _swatchBorder;

    /// <summary>
    /// Vertical height of inline code and keycap pills.
    /// </summary>
    private double _pillHeight;

    /// <summary>
    /// Last formatted layout for which pill hit-test rectangles were cached.
    /// </summary>
    private TextLayout? _cachedLayout;

    /// <summary>
    /// Cached code pill rectangles for <see cref="_cachedLayout"/>.
    /// </summary>
    private List<Rect>? _cachedPills;

    /// <summary>
    /// Cached keycap rectangles for <see cref="_cachedLayout"/>.
    /// </summary>
    private List<Rect>? _cachedKeys;

    /// <summary>
    /// Cached color swatch rectangles and colors for <see cref="_cachedLayout"/>.
    /// </summary>
    private List<(Rect Rect, Color Color)>? _cachedSwatches;

    /// <summary>
    /// Initialize clipboard filtering so synthetic pill spacing characters are stripped on copy.
    /// </summary>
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

    /// <summary>
    /// Reuse <see cref="SelectableTextBlock"/> styling for selection brushes and cursor behavior.
    /// </summary>
    protected override Type StyleKeyOverride => typeof(SelectableTextBlock);

    /// <summary>
    /// Register an inline code character range to be painted with a pill background.
    /// </summary>
    public static void AddCodeRange(InlineCollection inlines, int start, int length) =>
        CodeRanges.GetValue(inlines, static _ => []).Add((start, length));

    /// <summary>
    /// Register an inline <c>&lt;kbd&gt;</c> character range to be painted with a keycap background.
    /// </summary>
    public static void AddKeyRange(InlineCollection inlines, int start, int length) =>
        KeyRanges.GetValue(inlines, static _ => []).Add((start, length));

    /// <summary>
    /// Register a leading spacer range inside a hex color pill where a color swatch is painted.
    /// </summary>
    public static void AddSwatchRange(InlineCollection inlines, int start, int length, Color color) =>
        SwatchRanges.GetValue(inlines, static _ => []).Add((start, length, color));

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
    /// Paint cached code pills, keycaps and hex color swatches behind the formatted text runs.
    /// </summary>
    protected override void RenderTextLayout(DrawingContext context, Point origin)
    {
        if (Inlines is { } inlines && HasDecorations(inlines))
        {
            EnsureBrushes();
            EnsureGeometry(inlines);

            if (_cachedPills is not null)
            {
                foreach (var pill in _cachedPills)
                {
                    context.DrawRectangle(_background, _border, new RoundedRect(pill.Translate(origin), 4));
                }
            }

            if (_cachedSwatches is not null)
            {
                foreach (var (rect, color) in _cachedSwatches)
                {
                    context.DrawRectangle(new SolidColorBrush(color), _swatchBorder, new RoundedRect(rect.Translate(origin), 2.5));
                }
            }

            if (_cachedKeys is not null)
            {
                foreach (var key in _cachedKeys)
                {
                    var placed = key.Translate(origin);
                    var shadow = new Rect(placed.X, placed.Y + 1.5, placed.Width, placed.Height);
                    context.DrawRectangle(_keyShadow, null, new RoundedRect(shadow, 4));
                    context.DrawRectangle(_keyBackground, _keyBorder, new RoundedRect(placed, 4));
                }
            }
        }

        base.RenderTextLayout(context, origin);
    }

    /// <summary>
    /// Whether this inline collection has any pills, swatches or keycaps to paint.
    /// </summary>
    private static bool HasDecorations(InlineCollection inlines) =>
        (CodeRanges.TryGetValue(inlines, out var code) && code.Count > 0)
        || (KeyRanges.TryGetValue(inlines, out var keys) && keys.Count > 0)
        || (SwatchRanges.TryGetValue(inlines, out var swatches) && swatches.Count > 0);

    /// <summary>
    /// Resolve theme brushes and metrics whenever the theme or code font size changes.
    /// </summary>
    private void EnsureBrushes()
    {
        var theme = ActualThemeVariant;
        var codeSize = MarkdownStyle.Current.CodeSize;
        if (_background is not null && _resolvedTheme == theme && _resolvedCodeSize == codeSize) return;

        var outline = Brush("InlineCodeBorderBrush", "#393939");
        var inBubble = this.GetVisualAncestors().OfType<Border>().Any(b => b.Classes.Contains("bubble"));
        _background = inBubble ? Brush("BgInputBrush", "#161617") : outline;
        _border = new Pen(outline, 1);
        _keyBackground = Brush("BgRaisedBrush", "#1B1B1D");
        var keyOutline = Brush("BorderInputBrush", "#333336");
        _keyBorder = new Pen(keyOutline, 1);
        _keyShadow = keyOutline;
        _swatchBorder = new Pen(Brush("BorderSubtleBrush", "#44FFFFFF"), 1);
        _pillHeight = Math.Round(codeSize + 6);
        _resolvedTheme = theme;
        _resolvedCodeSize = codeSize;
        _cachedLayout = null;
    }

    /// <summary>
    /// Recompute hit-tested pill, swatch and keycap rectangles whenever the text layout changes.
    /// </summary>
    private void EnsureGeometry(InlineCollection inlines)
    {
        var layout = TextLayout;
        if (ReferenceEquals(layout, _cachedLayout)) return;

        _cachedPills = BuildRangeRects(layout, CodeRanges, inlines, horizontalPad: 3);
        _cachedKeys = BuildRangeRects(layout, KeyRanges, inlines, horizontalPad: 4);
        _cachedSwatches = BuildSwatchRects(layout, inlines);
        _cachedLayout = layout;
    }

    /// <summary>
    /// Hit-test each character range into line-aligned rounded rectangles.
    /// </summary>
    private List<Rect>? BuildRangeRects(
        TextLayout layout,
        ConditionalWeakTable<InlineCollection, List<(int Start, int Length)>> table,
        InlineCollection inlines,
        double horizontalPad)
    {
        if (!table.TryGetValue(inlines, out var ranges) || ranges.Count == 0) return null;

        var rects = new List<Rect>(ranges.Count);
        foreach (var (start, length) in ranges)
        {
            foreach (var rect in layout.HitTestTextRange(start, length))
            {
                var y = rect.Y + ((rect.Height - _pillHeight) / 2) + 1;
                rects.Add(new Rect(rect.X - horizontalPad, y, rect.Width + (horizontalPad * 2), _pillHeight).Deflate(0.5));
            }
        }

        return rects;
    }

    /// <summary>
    /// Hit-test each hex color spacer into a centered square swatch inside its parent pill.
    /// </summary>
    private List<(Rect Rect, Color Color)>? BuildSwatchRects(TextLayout layout, InlineCollection inlines)
    {
        if (!SwatchRanges.TryGetValue(inlines, out var ranges) || ranges.Count == 0) return null;

        var size = Math.Clamp(Math.Round(_resolvedCodeSize * 0.72), 8, 11);
        var rects = new List<(Rect Rect, Color Color)>(ranges.Count);
        foreach (var (start, length, color) in ranges)
        {
            var hit = layout.HitTestTextRange(start, length).FirstOrDefault();
            if (hit.Width <= 0 && hit.Height <= 0) continue;

            var y = hit.Y + ((hit.Height - size) / 2) + 1;
            var x = hit.X + Math.Max(0, (hit.Width - size) / 2) - 1;
            rects.Add((new Rect(x, y, size, size), color));
        }

        return rects;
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

    /// <summary>
    /// Look up a brush from the active theme dictionary with a safe fallback.
    /// </summary>
    private IBrush Brush(string key, string fallback) =>
        Application.Current is { } app && app.TryGetResource(key, ActualThemeVariant, out var value) && value is IBrush brush
            ? brush
            : new SolidColorBrush(Color.Parse(fallback));
}
