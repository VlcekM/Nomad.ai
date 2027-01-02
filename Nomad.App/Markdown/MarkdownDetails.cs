using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Markdig.Syntax;
using Nomad.App.Controls;

namespace Nomad.App.Markdown;

/// <summary>
/// A top-level unit of a parsed Markdown document: either an ordinary block or a grouped collapsible <c>&lt;details&gt;</c> section.
/// </summary>
internal abstract record MarkdownSegment;

/// <summary>
/// A single ordinary top-level Markdig block.
/// </summary>
internal sealed record BlockSegment(Block Block) : MarkdownSegment;

/// <summary>
/// A grouped <c>&lt;details&gt;</c> block with its summary label, initial state, inner Markdown blocks and source span.
/// </summary>
internal sealed record DetailsSegment(string Summary, bool InitiallyOpen, List<Block> InnerBlocks, int Start, int End) : MarkdownSegment;

/// <summary>
/// Groups HTML <c>&lt;details&gt;&lt;summary&gt;</c> sections in a Markdig syntax tree and renders them as
/// animated collapsible disclosure cards.
/// </summary>
internal static partial class MarkdownDetails
{
    /// <summary>
    /// Matches an opening <c>&lt;details&gt;</c> tag and captures whether the <c>open</c> attribute is present.
    /// </summary>
    [GeneratedRegex(@"^\s*<details(?<attrs>\s[^>]*)?>", RegexOptions.IgnoreCase)]
    private static partial Regex DetailsOpenRegex();

    /// <summary>
    /// Matches a closing <c>&lt;/details&gt;</c> tag anywhere inside an HTML block.
    /// </summary>
    [GeneratedRegex(@"</details>\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex DetailsCloseRegex();

    /// <summary>
    /// Matches a <c>&lt;summary&gt;...&lt;/summary&gt;</c> element and captures its inner text.
    /// </summary>
    [GeneratedRegex(@"<summary\b[^>]*>(?<text>[\s\S]*?)</summary>", RegexOptions.IgnoreCase)]
    private static partial Regex SummaryRegex();

    /// <summary>
    /// Matches any HTML tag so plain summary labels can be extracted cleanly.
    /// </summary>
    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex HtmlTagRegex();

    /// <summary>
    /// Group top-level blocks into ordinary blocks and collapsible <c>&lt;details&gt;</c> sections.
    /// </summary>
    public static List<MarkdownSegment> Group(MarkdownDocument document)
    {
        var blocks = document.ToList();
        var result = new List<MarkdownSegment>(blocks.Count);

        for (var i = 0; i < blocks.Count; i++)
        {
            if (blocks[i] is HtmlBlock html && TryGroupDetails(blocks, ref i, html) is { } details)
            {
                result.Add(details);
                continue;
            }

            result.Add(new BlockSegment(blocks[i]));
        }

        return result;
    }

    /// <summary>
    /// Render a collapsible disclosure card with a smoothly rotating chevron and folded body.
    /// </summary>
    public static Control Render(DetailsSegment details, bool allowVisuals, bool highlight)
    {
        var style = MarkdownStyle.Current;
        var isOpen = details.InitiallyOpen;

        var rotation = new RotateTransform(isOpen ? 90 : 0)
        {
            Transitions =
            [
                new DoubleTransition
                {
                    Property = RotateTransform.AngleProperty,
                    Duration = TimeSpan.FromMilliseconds(160),
                    Easing = new CubicEaseOut(),
                },
            ],
        };

        var chevron = new Icon
        {
            Size = 14,
            RenderTransform = rotation,
            RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
            [!Icon.DataProperty] = new DynamicResourceExtension("IconChevronRight"),
            [!Icon.StrokeProperty] = new DynamicResourceExtension("TextSecondaryBrush"),
        };

        var title = new TextBlock
        {
            Text = details.Summary,
            FontFamily = style.BodyFont,
            FontSize = style.BodySize,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            [!TextBlock.ForegroundProperty] = new DynamicResourceExtension("TextPrimaryBrush"),
        };

        var headerGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 8 };
        headerGrid.Children.Add(chevron);
        Grid.SetColumn(title, 1);
        headerGrid.Children.Add(title);

        var header = new Border
        {
            Padding = new Thickness(12, 9),
            Background = Brushes.Transparent,
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = headerGrid,
        };
        header.Classes.Add("tap");
        header.PointerEntered += (_, _) => header[!Border.BackgroundProperty] = new DynamicResourceExtension("BgHoverBrush");
        header.PointerExited += (_, _) => header.Background = Brushes.Transparent;

        var inner = new StackPanel { Spacing = style.ParagraphSpacing };
        for (var i = 0; i < details.InnerBlocks.Count; i++)
        {
            inner.Children.Add(RenderInnerBlock(details.InnerBlocks[i], i == 0, allowVisuals, highlight));
        }

        var divider = new Border
        {
            Height = 1,
            [!Border.BackgroundProperty] = new DynamicResourceExtension("BorderDividerBrush"),
        };

        var bodyStack = new StackPanel();
        bodyStack.Children.Add(divider);
        bodyStack.Children.Add(new Border { Padding = new Thickness(12, 10), Child = inner });

        var bodyHost = new Border
        {
            Child = bodyStack,
            IsVisible = isOpen,
        };
        Fold.SetIsOpen(bodyHost, isOpen);

        header.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(header).Properties.IsLeftButtonPressed) return;

            isOpen = !isOpen;
            rotation.Angle = isOpen ? 90 : 0;
            Fold.SetIsOpen(bodyHost, isOpen);
            e.Handled = true;
        };

        var stack = new StackPanel();
        stack.Children.Add(header);
        stack.Children.Add(bodyHost);

        var card = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            Child = stack,
        };
        card[!Border.BackgroundProperty] = new DynamicResourceExtension("BgCardBrush");
        card[!Border.BorderBrushProperty] = new DynamicResourceExtension("BorderBrush");

        return card;
    }

    /// <summary>
    /// Try to extract either a single-block or multi-block <c>&lt;details&gt;</c> section starting at <paramref name="index"/>.
    /// </summary>
    private static DetailsSegment? TryGroupDetails(List<Block> blocks, ref int index, HtmlBlock opening)
    {
        var openText = opening.Lines.ToString();
        var openMatch = DetailsOpenRegex().Match(openText);
        if (!openMatch.Success) return null;

        var initiallyOpen = HasOpenAttribute(openMatch.Groups["attrs"].Value);
        var afterOpen = openText[openMatch.Length..];

        // Case 1: entire <details>...</details> landed in a single HtmlBlock.
        var closeInSelf = DetailsCloseRegex().Match(afterOpen);
        if (closeInSelf.Success)
        {
            var body = afterOpen[..closeInSelf.Index];
            var (summary, remainder) = ExtractSummary(body);
            var parsed = ParseInnerMarkdown(remainder);
            return new DetailsSegment(summary, initiallyOpen, parsed, opening.Span.Start, opening.Span.End);
        }

        // Case 2: multi-block <details> spanning subsequent Markdig blocks until a closing </details> HtmlBlock.
        var closeIndex = FindClosingBlock(blocks, index + 1);
        if (closeIndex < 0) return null;

        var (multiSummary, leadingRemainder) = ExtractSummary(afterOpen);
        var innerBlocks = new List<Block>();
        if (!string.IsNullOrWhiteSpace(leadingRemainder))
            innerBlocks.AddRange(ParseInnerMarkdown(leadingRemainder));

        for (var j = index + 1; j < closeIndex; j++)
        {
            innerBlocks.Add(blocks[j]);
        }

        var closing = (HtmlBlock)blocks[closeIndex];
        var closingText = closing.Lines.ToString();
        var closeMatch = DetailsCloseRegex().Match(closingText);
        if (closeMatch.Success && closeMatch.Index > 0)
        {
            var trailing = closingText[..closeMatch.Index];
            if (!string.IsNullOrWhiteSpace(trailing))
                innerBlocks.AddRange(ParseInnerMarkdown(trailing));
        }

        index = closeIndex;
        return new DetailsSegment(multiSummary, initiallyOpen, innerBlocks, opening.Span.Start, closing.Span.End);
    }

    /// <summary>
    /// Locate the matching closing <c>&lt;/details&gt;</c> block while respecting nested <c>&lt;details&gt;</c> tags.
    /// </summary>
    private static int FindClosingBlock(List<Block> blocks, int start)
    {
        var depth = 1;
        for (var i = start; i < blocks.Count; i++)
        {
            if (blocks[i] is not HtmlBlock html) continue;

            var text = html.Lines.ToString();
            var opens = DetailsOpenRegex().IsMatch(text);
            var closes = DetailsCloseRegex().IsMatch(text);
            if (opens && !closes) depth++;
            else if (closes && !opens)
            {
                depth--;
                if (depth == 0) return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// Extract the summary caption and return the remaining body text after <c>&lt;/summary&gt;</c>.
    /// </summary>
    private static (string Summary, string Remainder) ExtractSummary(string content)
    {
        var match = SummaryRegex().Match(content);
        if (!match.Success) return ("Details", content);

        var raw = HtmlTagRegex().Replace(match.Groups["text"].Value, "").Trim();
        var summary = System.Net.WebUtility.HtmlDecode(raw);
        if (string.IsNullOrWhiteSpace(summary)) summary = "Details";

        var remainder = content[(match.Index + match.Length)..];
        return (summary, remainder);
    }

    /// <summary>
    /// Check whether an opening <c>&lt;details&gt;</c> attribute string specifies <c>open</c>.
    /// </summary>
    private static bool HasOpenAttribute(string attrs) =>
        Regex.IsMatch(attrs, @"(?:^|\s)open(?:\s|=|$)", RegexOptions.IgnoreCase);

    /// <summary>
    /// Parse Markdown text captured inside an HTML block into regular Markdig blocks.
    /// </summary>
    private static List<Block> ParseInnerMarkdown(string markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return [];

        return Markdig.Markdown.Parse(markdown.Trim(), MarkdownRenderer.Pipeline).ToList();
    }

    /// <summary>
    /// Render one block inside a disclosure card, supporting nested rich visuals when enabled.
    /// </summary>
    private static Control RenderInnerBlock(Block block, bool isFirst, bool allowVisuals, bool highlight)
    {
        if (allowVisuals && block is FencedCodeBlock { Info: "nomad", ClosingFencedCharCount: > 0 } fence
            && ReplyVisual.Parse(fence.Lines.ToString()) is { } visual)
        {
            return new ReplyVisualView(visual);
        }

        return MarkdownRenderer.RenderBlock(block, isFirst, highlight: highlight);
    }
}
