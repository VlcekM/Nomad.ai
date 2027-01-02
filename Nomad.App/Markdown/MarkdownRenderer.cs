using Avalonia.Input.Platform;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.VisualTree;
using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Extensions.TaskLists;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using MdInline = Markdig.Syntax.Inlines.Inline;

namespace Nomad.App.Markdown;

/// <summary>
/// Turns a Markdig syntax tree into Avalonia controls: paragraphs and headings become
/// <see cref="SelectableTextBlock"/>s with inlines, lists become two-column grids, fenced code
/// becomes a scrollable mono box, tables become simple grids.
/// </summary>
public static partial class MarkdownRenderer
{
    public static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UsePreciseSourceLocation()
        .UsePipeTables()
        .UseEmphasisExtras()
        .UseTaskLists()
        .UseAutoLinks()
        .Build();

    private static IBrush Brush(string key, Color fallback) =>
        Application.Current is { } app && app.TryGetResource(key, app.ActualThemeVariant, out var value) && value is IBrush b ? b : new SolidColorBrush(fallback);

    private static IBrush TextPrimary => Brush("TextPrimaryBrush", Color.Parse("#EEEDE8"));
    private static IBrush TextSecondary => Brush("TextSecondaryBrush", Color.Parse("#A8A6A0"));
    private static IBrush TextMuted => Brush("TextMutedBrush", Color.Parse("#8A8883"));
    private static IBrush BorderLine => Brush("BorderBrush", Color.Parse("#363636"));
    private static IBrush SubtleLine => Brush("BorderSubtleBrush", Color.Parse("#10FFFFFF"));
    private static IBrush CodeBg => Brush("BgCodeBrush", Color.Parse("#1A1A19"));
    private static IBrush RaisedBg => Brush("BgRaisedBrush", Color.Parse("#1F1F1F"));
    private static IBrush InlineCode => Brush("InlineCodeBrush", Color.Parse("#DE8F73"));
    private static IBrush Link => Brush("LinkBrush", Color.Parse("#6FA2EA"));

    /// <summary>Renders one top-level block. <paramref name="isFirst"/> drops the heading top margin.</summary>
    public static Control RenderBlock(Block block, bool isFirst, bool quoted = false, bool highlight = true)
    {
        var style = MarkdownStyle.Current;
        switch (block)
        {
            case HeadingBlock heading:
            {
                var size = heading.Level switch { 1 => style.H1, 2 => style.H2, _ => style.H3 };
                var tb = RenderInlines(heading.Inline, size, Math.Round(size * 1.35), quoted ? TextSecondary : TextPrimary, FontWeight.SemiBold);
                tb.Margin = new Thickness(0, isFirst ? 0 : 8, 0, 0);
                return tb;
            }

            case ParagraphBlock paragraph:
                return RenderInlines(paragraph.Inline, style.BodySize, style.LineHeight, quoted ? TextSecondary : TextPrimary);

            case ListBlock list:
                return RenderList(list, quoted, highlight);

            case FencedCodeBlock fenced:
                return RenderCode(CodeText(fenced), fenced.Info, highlight);

            case CodeBlock code:
                return RenderCode(CodeText(code), null, highlight);

            case QuoteBlock quote:
                return TryRenderCallout(quote, highlight) ?? RenderQuote(quote, highlight);

            case ThematicBreakBlock:
                return new Border { Height = 1, Background = BorderLine, Margin = new Thickness(0, 6) };

            case Table table:
                return RenderTable(table);

            case HtmlBlock html:
            {
                var tb = NewTextBlock(style.BodySize, style.LineHeight, TextSecondary);
                tb.Text = html.Lines.ToString().TrimEnd();
                return tb;
            }

            case LinkReferenceDefinitionGroup:
                return new Panel();

            case ContainerBlock container:
            {
                var panel = new StackPanel { Spacing = style.ParagraphSpacing };
                var first = true;
                foreach (var child in container)
                {
                    panel.Children.Add(RenderBlock(child, first, quoted, highlight));
                    first = false;
                }

                return panel;
            }

            case LeafBlock leaf:
            {
                var tb = NewTextBlock(style.BodySize, style.LineHeight, TextPrimary);
                tb.Text = leaf.Lines.ToString();
                return tb;
            }

            default:
                return new Panel();
        }
    }

    private static Control RenderInlines(ContainerInline? container, double size, double lineHeight, IBrush foreground, FontWeight weight = default)
    {
        MarkdownTextBlock NewBlock()
        {
            var block = NewTextBlock(size, lineHeight, foreground);
            block.FontWeight = weight == default ? FontWeight.Normal : weight;
            return block;
        }

        var text = NewBlock();
        if (container is null || !HasImages(container))
        {
            AddInlines(text, container, default);
            return text;
        }

        // Split at images, including those inside emphasis or links. Controls embedded in selectable text
        // do not reliably reserve their height while an image loads.
        var panel = new StackPanel { Spacing = MarkdownStyle.Current.ParagraphSpacing };
        foreach (var (inline, style) in Flatten(container, default))
        {
            if (inline is LinkInline { IsImage: true } image)
            {
                FlushText();
                panel.Children.Add(new Controls.ChatImage { Source = image.GetDynamicUrl?.Invoke() ?? image.Url, Caption = PlainText(image) });
            }
            else
            {
                var inlines = text.Inlines ??= new InlineCollection();
                AddInlines(inlines, LinkSupport.GetLinks(text), container, style, inline, inline.NextSibling);
            }
        }

        FlushText();
        return panel;

        void FlushText()
        {
            if (text.Inlines is { Count: > 0 })
            {
                panel.Children.Add(text);
                text = NewBlock();
            }
        }
    }

    private static bool HasImages(ContainerInline container) => container.Any(i =>
        i is LinkInline { IsImage: true } || i is ContainerInline nested && HasImages(nested));

    private static IEnumerable<(MdInline Inline, InlineStyle Style)> Flatten(ContainerInline container, InlineStyle style)
    {
        foreach (var inline in container)
        {
            if (inline is EmphasisInline emphasis)
            {
                var next = emphasis.DelimiterChar switch
                {
                    '*' or '_' when emphasis.DelimiterCount >= 2 => style with { Bold = true },
                    '*' or '_' => style with { Italic = true },
                    '~' => style with { Strike = true },
                    _ => style,
                };
                foreach (var part in Flatten(emphasis, next)) yield return part;
            }
            else if (inline is ContainerInline nested && inline is not LinkInline { IsImage: true } && HasImages(nested))
            {
                foreach (var part in Flatten(nested, style)) yield return part;
            }
            else
            {
                yield return (inline, style);
            }
        }
    }

    private static MarkdownTextBlock NewTextBlock(double size, double lineHeight, IBrush foreground)
    {
        var tb = new MarkdownTextBlock
        {
            FontSize = size,
            LineHeight = lineHeight,
            Foreground = foreground,
            FontFamily = MarkdownStyle.Current.BodyFont,
            TextWrapping = TextWrapping.Wrap,
        };
        LinkSupport.Attach(tb);
        return tb;
    }

    // ------------------------------------------------------------------ inlines

    private readonly record struct InlineStyle(bool Bold, bool Italic, bool Strike);

    private static void AddInlines(SelectableTextBlock target, ContainerInline? container, InlineStyle style)
    {
        if (container is null)
        {
            return;
        }

        var inlines = target.Inlines ??= new InlineCollection();
        var links = LinkSupport.GetLinks(target);
        AddInlines(inlines, links, container, style);
    }

    /// <summary>
    /// Sets plain text (not Markdown) on a text block, with its bare web addresses as blue, clickable links.
    /// </summary>
    public static void SetLinkedText(SelectableTextBlock target, string? text)
    {
        var links = LinkSupport.GetLinks(target);
        links.Clear();
        var inlines = new InlineCollection();
        AppendText(inlines, links, text ?? "", default);
        target.Inlines = inlines;
    }

    private static void AddInlines(InlineCollection target, List<LinkRange> links, ContainerInline container, InlineStyle style,
        MdInline? first = null, MdInline? end = null)
    {
        for (var inline = first ?? container.FirstChild; inline is not null && inline != end; inline = inline.NextSibling)
        {
            switch (inline)
            {
                case LiteralInline literal:
                    // Markdig may split one stretch of text into several literals, so a URL is looked for across them.
                    var text = new StringBuilder(literal.Content.ToString());
                    while (inline.NextSibling is LiteralInline next && next != end)
                    {
                        text.Append(next.Content.ToString());
                        inline = next;
                    }

                    AppendText(target, links, text.ToString(), style);
                    break;
                case EmphasisInline emphasis:
                    var s = style;
                    if (emphasis.DelimiterChar is '*' or '_')
                    {
                        s = emphasis.DelimiterCount >= 2 ? s with { Bold = true } : s with { Italic = true };
                    }
                    else if (emphasis.DelimiterChar == '~')
                    {
                        s = s with { Strike = true };
                    }

                    AddInlines(target, links, emphasis, s);
                    break;
                case CodeInline code:
                    AppendCode(target, links, code.Content);
                    break;
                case LinkInline { IsImage: true } image:
                    AppendLink(target, links, PlainText(image), image.Url, style);
                    break;
                case LinkInline { IsAutoLink: true } auto when PlainText(auto) is var address && LinkSupport.TrimUrlEnd(address) is var trimmed
                                                               && trimmed.Length < address.Length && trimmed.Length > 0:
                    // Markdig's bare autolinks keep a trailing ';' (or the like) that ends the sentence, not the address.
                    var cut = address[trimmed.Length..];
                    var url = auto.Url is { } u && u.EndsWith(cut, StringComparison.Ordinal) ? u[..^cut.Length] : auto.Url;
                    AppendLink(target, links, trimmed, url, style);
                    Append(target, cut, style);
                    break;
                case LinkInline link:
                    AppendLink(target, links, PlainText(link), link.Url, style);
                    break;
                case AutolinkInline auto:
                    AppendLink(target, links, auto.Url, auto.IsEmail ? "mailto:" + auto.Url : auto.Url, style);
                    break;
                case LineBreakInline:
                    // Soft breaks too: Claude's replies use single newlines as line breaks (lists of
                    // numbers, addresses, short poems), and the original app shows them that way.
                    Append(target, "\n", style);
                    break;
                case HtmlEntityInline entity:
                    Append(target, entity.Transcoded.ToString(), style);
                    break;
                case HtmlInline html:
                    if (TryConsumeKeycap(ref inline, end, out var keyText))
                    {
                        AppendKeycap(target, keyText);
                    }
                    else
                    {
                        Append(target, html.Tag, style);
                    }

                    break;
                case TaskList task:
                    Append(target, task.Checked ? "☑ " : "☐ ", style);
                    break;
                case ContainerInline nested:
                    AddInlines(target, links, nested, style);
                    break;
                default:
                    Append(target, inline.ToString() ?? "", style);
                    break;
            }
        }
    }

    private static void Append(InlineCollection target, string text, InlineStyle style)
    {
        if (text.Length == 0)
        {
            return;
        }

        target.Add(MakeRun(text, style));
        LinkSupport.Advance(target, text.Length);
    }

    // Plain text with its bare web addresses as links: Markdig's autolinks skip hosts without a dot
    // (http://localhost:4321), so they are found here.
    private static void AppendText(InlineCollection target, List<LinkRange> links, string text, InlineStyle style)
    {
        var at = 0;
        foreach (var url in LinkSupport.FindUrls(text))
        {
            Append(target, text[at..url.Start], style);
            var address = text.Substring(url.Start, url.Length);
            AppendLink(target, links, address, address.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? "https://" + address : address, style);
            at = url.Start + url.Length;
        }

        Append(target, text[at..], style);
    }

    private static Run MakeRun(string text, InlineStyle style)
    {
        var run = new Run(text);
        if (style.Bold)
        {
            run.FontWeight = FontWeight.SemiBold;
        }

        if (style.Italic)
        {
            run.FontStyle = FontStyle.Italic;
        }

        if (style.Strike)
        {
            run.TextDecorations = TextDecorations.Strikethrough;
        }

        return run;
    }

    private static void AppendLink(InlineCollection target, List<LinkRange> links, string text, string? url, InlineStyle style)
    {
        if (text.Length == 0)
        {
            text = url ?? "";
        }

        var start = LinkSupport.Position(target);
        var run = MakeRun(text, style);
        run.Foreground = Link;
        run.TextDecorations = TextDecorations.Underline;
        target.Add(run);
        LinkSupport.Advance(target, text.Length);
        if (!string.IsNullOrEmpty(url))
        {
            links.Add(new LinkRange(start, start + text.Length, url));
        }
    }

    // Real text, so its letters select like the rest; MarkdownTextBlock draws the pill behind it. A URL, a file path or
    // a name declared in the session's code in it can be opened (LinkSupport: a click on a URL or a name, Ctrl+click
    // or right-click on a path).
    private static void AppendCode(InlineCollection target, List<LinkRange> links, string code)
    {
        if (code.Length == 0)
        {
            return;
        }

        // A thin space each side keeps the pill off its neighbours (and comes out again on copy).
        target.Add(new Run(MarkdownTextBlock.PillGap));
        LinkSupport.Advance(target, 1);
        var style = MarkdownStyle.Current;
        var pillStart = LinkSupport.Position(target);
        if (TryParseHexColor(code, out var swatchColor))
        {
            var swatchRun = new Run(MarkdownTextBlock.SwatchGap)
            {
                FontFamily = style.CodeFont,
                FontSize = style.CodeSize,
            };
            target.Add(swatchRun);
            MarkdownTextBlock.AddSwatchRange(target, pillStart, MarkdownTextBlock.SwatchGap.Length, swatchColor);
            LinkSupport.Advance(target, MarkdownTextBlock.SwatchGap.Length);
        }

        var start = LinkSupport.Position(target);
        var run = new Run(code)
        {
            FontFamily = style.CodeFont,
            FontSize = style.CodeSize,
            FontWeight = FontWeight.Normal,
            Foreground = InlineCode,
        };
        target.Add(run);
        LinkSupport.Advance(target, code.Length);
        if (LinkSupport.CodeTarget(code) is { } kind)
        {
            var prefix = kind == CodeLinkKind.Url ? "" : LinkSupport.PathPrefix;
            links.Add(new LinkRange(start, start + code.Length, prefix + code.Trim()));
            if (kind is CodeLinkKind.Url or CodeLinkKind.AbsolutePath)
            {
                run.TextDecorations = TextDecorations.Underline;
            }
        }

        MarkdownTextBlock.AddCodeRange(target, pillStart, LinkSupport.Position(target) - pillStart);
        target.Add(new Run(MarkdownTextBlock.PillGap));
        LinkSupport.Advance(target, 1);
    }

    private static string PlainText(ContainerInline container)
    {
        var sb = new StringBuilder();
        for (var inline = container.FirstChild; inline is not null; inline = inline.NextSibling)
        {
            switch (inline)
            {
                case LiteralInline literal:
                    sb.Append(literal.Content.ToString());
                    break;
                case CodeInline code:
                    sb.Append(code.Content);
                    break;
                case ContainerInline nested:
                    sb.Append(PlainText(nested));
                    break;
            }
        }

        return sb.ToString();
    }

    // ------------------------------------------------------------------ lists

    private static Control RenderList(ListBlock list, bool quoted, bool highlight = true)
    {
        var style = MarkdownStyle.Current;
        var panel = new StackPanel { Spacing = 2 };
        var number = 1;
        if (list.IsOrdered && int.TryParse(list.OrderedStart, out var start))
        {
            number = start;
        }

        foreach (var child in list)
        {
            if (child is not ListItemBlock item)
            {
                continue;
            }

            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("31,*") };
            var marker = new TextBlock
            {
                Text = list.IsOrdered ? $"{number}." : "•",
                FontSize = style.BodySize,
                LineHeight = style.LineHeight,
                Foreground = quoted ? TextSecondary : TextPrimary,
                FontFamily = style.BodyFont,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 0, list.IsOrdered ? 8 : 17, 0),
            };
            grid.Children.Add(marker);

            var content = new StackPanel { Spacing = 6 };
            var first = true;
            foreach (var block in item)
            {
                content.Children.Add(RenderBlock(block, first, quoted, highlight));
                first = false;
            }

            Grid.SetColumn(content, 1);
            grid.Children.Add(content);
            panel.Children.Add(grid);
            number++;
        }

        return panel;
    }

    // ------------------------------------------------------------------ code

    private static string CodeText(LeafBlock block)
    {
        var lines = block.Lines;
        var sb = new StringBuilder();
        for (var i = 0; i < lines.Count; i++)
        {
            if (i > 0)
            {
                sb.Append('\n');
            }

            sb.Append(lines.Lines[i].Slice.ToString());
        }

        return sb.ToString();
    }

    /// <summary>A long block (or one past the time it may take) is colored only so far; the rest stays plain.</summary>
    private const int HighlightLimit = 60_000;

    private static readonly TimeSpan HighlightBudget = TimeSpan.FromMilliseconds(30);

    /// <summary>
    /// Code in its language's syntax colors (the theme's CodeKeywordBrush and so on), as runs;
    /// null when the language has no grammar.
    /// </summary>
    private static InlineCollection? Highlight(string code, string? language)
    {
        if (code.Length > HighlightLimit || Highlighter.ForLanguage(language) is not { } grammar)
        {
            return null;
        }

        var inlines = new InlineCollection();
        var lines = code.Split('\n');
        var started = Stopwatch.GetTimestamp();
        TextMateSharp.Grammars.IStateStack? state = null;
        for (var i = 0; i < lines.Length; i++)
        {
            if (i > 0)
            {
                inlines.Add(new LineBreak());
            }

            // The first line doesn't count: a grammar compiles its patterns there the first time.
            var line = lines[i].TrimEnd('\r');
            if (i == 1)
            {
                started = Stopwatch.GetTimestamp();
            }

            if (i > 0 && Stopwatch.GetElapsedTime(started) > HighlightBudget)
            {
                inlines.Add(new Run(string.Join('\n', lines[i..]).Replace("\r", "")));
                break;
            }

            (var spans, state) = Highlighter.Tokenize(grammar, line, state);
            var at = 0;
            foreach (var span in spans)
            {
                if (span.Start > at)
                {
                    inlines.Add(new Run(line[at..span.Start]));
                }

                inlines.Add(new Run(line.Substring(span.Start, span.Length))
                {
                    [!TextElement.ForegroundProperty] = new DynamicResourceExtension($"Code{span.Kind}Brush"),
                });
                at = span.Start + span.Length;
            }

            if (at < line.Length)
            {
                inlines.Add(new Run(line[at..]));
            }
        }

        return inlines;
    }

    public static Control RenderCode(string code, string? language, bool highlight = true)
    {
        var style = MarkdownStyle.Current;
        Control text = IsDiffLanguage(language)
            ? BuildDiffText(code, style)
            : BuildCodeText(code, language, style, highlight);
        var scroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = text,
        };

        var grid = new Grid();
        grid.Children.Add(scroll);

        var label = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(language) ? "" : language.Trim(),
            [!TextBlock.FontSizeProperty] = new DynamicResourceExtension("UiFontSizeTiny"),
            Foreground = TextMuted,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 7, 10, 0),
            IsHitTestVisible = false,
        };
        grid.Children.Add(label);

        var copy = new Button
        {
            Content = new TextBlock { Text = "Copy", [!TextBlock.FontSizeProperty] = new DynamicResourceExtension("UiFontSizeSmall") },
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 4, 6, 0),
            Padding = new Thickness(8, 2),
            Opacity = 0,
        };
        if (Application.Current?.TryGetResource("SecondaryButton", null, out var theme) == true && theme is Avalonia.Styling.ControlTheme ct)
        {
            copy.Theme = ct;
            copy.Height = 24;
        }

        copy.Click += async (_, _) =>
        {
            var clipboard = TopLevel.GetTopLevel(copy)?.Clipboard;
            if (clipboard is not null)
            {
                await clipboard.SetTextAsync(code);
                if (copy.Content is TextBlock t)
                {
                    t.Text = "Copied";
                }
            }
        };
        grid.Children.Add(copy);
        grid.PointerEntered += (_, _) =>
        {
            copy.Opacity = 1;
            label.Opacity = 0;
        };
        grid.PointerExited += (_, _) =>
        {
            copy.Opacity = 0;
            label.Opacity = 1;
            if (copy.Content is TextBlock t)
            {
                t.Text = "Copy";
            }
        };

        return new Border
        {
            Background = CodeBg,
            BorderBrush = BorderLine,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            ClipToBounds = true,
            Child = grid,
        };
    }

    // ------------------------------------------------------------------ tables

    private static Control RenderTable(Table table)
    {
        var style = MarkdownStyle.Current;
        var columns = table.ColumnDefinitions.Count;
        if (columns == 0)
        {
            columns = table.OfType<TableRow>().Select(r => r.Count).DefaultIfEmpty(1).Max();
        }

        var grid = new Grid();
        for (var c = 0; c < columns; c++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        }

        var rowIndex = 0;
        foreach (var rowBlock in table)
        {
            if (rowBlock is not TableRow row)
            {
                continue;
            }

            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var col = 0;
            foreach (var cellBlock in row)
            {
                if (cellBlock is not TableCell cell || col >= columns)
                {
                    continue;
                }

                var content = new StackPanel { MaxWidth = 420, Spacing = style.ParagraphSpacing };
                foreach (var para in cell.OfType<ParagraphBlock>())
                {
                    content.Children.Add(RenderInlines(para.Inline, style.BodySize - 1, style.LineHeight - 2,
                        TextPrimary, row.IsHeader ? FontWeight.SemiBold : FontWeight.Normal));
                }

                var border = new Border
                {
                    Padding = new Thickness(10, 6),
                    BorderBrush = row.IsHeader ? BorderLine : SubtleLine,
                    BorderThickness = new Thickness(0, 0, 0, 1),
                    Background = row.IsHeader ? RaisedBg : Brushes.Transparent,
                    Child = content,
                };
                Grid.SetRow(border, rowIndex);
                Grid.SetColumn(border, col);
                grid.Children.Add(border);
                col++;
            }

            rowIndex++;
        }

        return new Border
        {
            BorderBrush = BorderLine,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            ClipToBounds = true,
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = new ScrollViewer
            {
                HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
                Content = grid,
            },
        };
    }

    // ------------------------------------------------------------------ callouts, diffs, keycaps, swatches

    /// <summary>
    /// Matches a GitHub-style alert marker at the start of a blockquote paragraph.
    /// </summary>
    [GeneratedRegex(@"^\[!(NOTE|TIP|IMPORTANT|WARNING|CAUTION)\](?:[ \t]+|$)", RegexOptions.IgnoreCase)]
    private static partial Regex CalloutMarkerRegex();

    /// <summary>
    /// Matches a CSS/Avalonia hex color literal with 3, 6 or 8 hex digits.
    /// </summary>
    [GeneratedRegex(@"^#(?:[0-9a-fA-F]{3}|[0-9a-fA-F]{6}|[0-9a-fA-F]{8})$")]
    private static partial Regex HexColorRegex();

    /// <summary>
    /// Render a standard blockquote with a left hairline and muted foreground.
    /// </summary>
    private static Control RenderQuote(QuoteBlock quote, bool highlight)
    {
        var style = MarkdownStyle.Current;
        var panel = new StackPanel { Spacing = style.ParagraphSpacing };
        var first = true;
        foreach (var child in quote)
        {
            panel.Children.Add(RenderBlock(child, first, quoted: true, highlight: highlight));
            first = false;
        }

        return new Border
        {
            BorderBrush = BorderLine,
            BorderThickness = new Thickness(2, 0, 0, 0),
            Padding = new Thickness(12, 2, 0, 2),
            Child = panel,
        };
    }

    /// <summary>
    /// Render a GitHub-style alert blockquote (<c>[!NOTE]</c>, <c>[!TIP]</c>, <c>[!IMPORTANT]</c>,
    /// <c>[!WARNING]</c> or <c>[!CAUTION]</c>) as a tinted callout box, or null for an ordinary quote.
    /// </summary>
    private static Control? TryRenderCallout(QuoteBlock quote, bool highlight)
    {
        if (quote.Count == 0 || quote[0] is not ParagraphBlock firstParagraph || firstParagraph.Inline is not { } inline)
            return null;

        // Markdig splits '[' into its own LiteralInline when checking for links, so merge leading literals.
        var prefix = new StringBuilder();
        var cursor = inline.FirstChild;
        var literalCount = 0;
        while (cursor is LiteralInline literal && prefix.Length < 24)
        {
            prefix.Append(literal.Content.ToString());
            literalCount++;
            cursor = cursor.NextSibling;
        }

        if (literalCount == 0) return null;

        var prefixText = prefix.ToString();
        var match = CalloutMarkerRegex().Match(prefixText);
        if (!match.Success) return null;

        var (title, iconKey, brushKey, accentHex) = CalloutAppearance(match.Groups[1].Value);
        var accentColor = Color.Parse(accentHex);
        var style = MarkdownStyle.Current;

        var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
        header.Children.Add(new Controls.Icon
        {
            Size = 15,
            StrokeThickness = 1.5,
            [!Controls.Icon.DataProperty] = new DynamicResourceExtension(iconKey),
            [!Controls.Icon.StrokeProperty] = new DynamicResourceExtension(brushKey),
        });
        header.Children.Add(new TextBlock
        {
            Text = title,
            FontFamily = style.BodyFont,
            FontSize = style.BodySize,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            [!TextBlock.ForegroundProperty] = new DynamicResourceExtension(brushKey),
        });

        var body = new StackPanel { Spacing = style.ParagraphSpacing };
        body.Children.Add(header);

        var remainder = RenderCalloutFirstParagraph(inline, cursor, prefixText[match.Length..], style);
        if (remainder is not null) body.Children.Add(remainder);

        for (var i = 1; i < quote.Count; i++)
        {
            body.Children.Add(RenderBlock(quote[i], isFirst: false, quoted: false, highlight: highlight));
        }

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("3,*") };
        var bar = new Border { [!Border.BackgroundProperty] = new DynamicResourceExtension(brushKey) };
        grid.Children.Add(bar);

        var content = new Border { Padding = new Thickness(13, 10, 14, 11), Child = body };
        Grid.SetColumn(content, 1);
        grid.Children.Add(content);

        return new Border
        {
            CornerRadius = new CornerRadius(9),
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(accentColor) { Opacity = 0.28 },
            Background = new SolidColorBrush(accentColor) { Opacity = 0.08 },
            ClipToBounds = true,
            Child = grid,
        };
    }

    /// <summary>
    /// Render the remainder of a callout's opening paragraph after stripping its <c>[!TYPE]</c> marker.
    /// </summary>
    private static Control? RenderCalloutFirstParagraph(
        ContainerInline container,
        MdInline? afterPrefix,
        string trailingLiteral,
        MarkdownStyle style)
    {
        var next = afterPrefix;
        if (trailingLiteral.Length == 0 && next is LineBreakInline)
        {
            next = next.NextSibling;
        }

        if (trailingLiteral.Length == 0 && next is null) return null;

        var block = NewTextBlock(style.BodySize, style.LineHeight, TextPrimary);
        var inlines = block.Inlines ??= new InlineCollection();
        var links = LinkSupport.GetLinks(block);
        if (trailingLiteral.Length > 0)
        {
            AppendText(inlines, links, trailingLiteral, default);
        }

        if (next is not null)
        {
            AddInlines(inlines, links, container, default, next);
        }

        return inlines.Count > 0 ? block : null;
    }

    /// <summary>
    /// Map a callout keyword to its display title, vector icon resource, text brush resource and tint hex color.
    /// </summary>
    private static (string Title, string IconKey, string BrushKey, string AccentHex) CalloutAppearance(string kind) =>
        kind.ToUpperInvariant() switch
        {
            "TIP" => ("Tip", "IconThought", "ReplyHighlightBrush", "#16A34A"),
            "IMPORTANT" => ("Important", "IconImportant", "ReplyHighlightPurpleBrush", "#A855F7"),
            "WARNING" => ("Warning", "IconWarning", "ReplyHighlightOrangeBrush", "#ECA735"),
            "CAUTION" => ("Caution", "IconCaution", "ReplyHighlightRedBrush", "#EB7169"),
            _ => ("Note", "IconInfo", "ReplyHighlightBlueBrush", "#3B82F6"),
        };

    /// <summary>
    /// Whether a fenced code block language should render with styled diff line highlights.
    /// </summary>
    private static bool IsDiffLanguage(string? language) =>
        language?.Trim().ToLowerInvariant() is "diff" or "patch";

    /// <summary>
    /// Build a regular syntax-highlighted selectable code block.
    /// </summary>
    private static SelectableTextBlock BuildCodeText(string code, string? language, MarkdownStyle style, bool highlight)
    {
        var text = new SelectableTextBlock
        {
            FontFamily = style.CodeFont,
            FontSize = style.CodeSize,
            LineHeight = Math.Round(style.CodeSize * 1.5),
            Foreground = TextPrimary,
            TextWrapping = TextWrapping.NoWrap,
            Margin = new Thickness(12, 11, 12, 11),
        };
        if (highlight && Highlight(code, language) is { } inlines)
        {
            text.Inlines = inlines;
        }
        else
        {
            text.Inlines!.Add(new Run(code));
        }

        return text;
    }

    /// <summary>
    /// Build a selectable diff block with theme-aware foregrounds and full-width line highlight bands.
    /// </summary>
    private static DiffTextBlock BuildDiffText(string code, MarkdownStyle style)
    {
        var rawLines = code.Split('\n');
        var kinds = new List<DiffLineKind>(rawLines.Length);
        var inlines = new InlineCollection();

        for (var i = 0; i < rawLines.Length; i++)
        {
            if (i > 0) inlines.Add(new LineBreak());

            var line = rawLines[i].TrimEnd('\r');
            var kind = ClassifyDiffLine(line);
            kinds.Add(kind);

            var run = new Run(line);
            run[!TextElement.ForegroundProperty] = new DynamicResourceExtension(kind switch
            {
                DiffLineKind.Add => "DiffAddBrush",
                DiffLineKind.Remove => "DiffDelBrush",
                DiffLineKind.Hunk => "LinkBrush",
                DiffLineKind.Header => "TextSecondaryBrush",
                _ => "TextPrimaryBrush",
            });
            if (kind == DiffLineKind.Header) run.FontWeight = FontWeight.SemiBold;

            inlines.Add(run);
        }

        return new DiffTextBlock(kinds)
        {
            FontFamily = style.CodeFont,
            FontSize = style.CodeSize,
            LineHeight = Math.Round(style.CodeSize * 1.5),
            TextWrapping = TextWrapping.NoWrap,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, 8, 0, 8),
            Padding = new Thickness(12, 0, 12, 0),
            Inlines = inlines,
        };
    }

    /// <summary>
    /// Classify a unified diff line as added, removed, hunk header, file header or context.
    /// </summary>
    private static DiffLineKind ClassifyDiffLine(string line)
    {
        if (line.StartsWith("@@", StringComparison.Ordinal)) return DiffLineKind.Hunk;
        if (line.StartsWith("+++", StringComparison.Ordinal)
            || line.StartsWith("---", StringComparison.Ordinal)
            || line.StartsWith("diff ", StringComparison.Ordinal)
            || line.StartsWith("index ", StringComparison.Ordinal))
        {
            return DiffLineKind.Header;
        }

        if (line.StartsWith('+')) return DiffLineKind.Add;
        if (line.StartsWith('-')) return DiffLineKind.Remove;

        return DiffLineKind.Context;
    }

    /// <summary>
    /// Consume a matched <c>&lt;kbd&gt;...&lt;/kbd&gt;</c> inline sequence and extract its plain key label.
    /// </summary>
    private static bool TryConsumeKeycap(ref MdInline inline, MdInline? end, out string text)
    {
        text = "";
        if (inline is not HtmlInline open || !string.Equals(open.Tag, "<kbd>", StringComparison.OrdinalIgnoreCase))
            return false;

        var sb = new StringBuilder();
        var cursor = open.NextSibling;
        while (cursor is not null && cursor != end)
        {
            if (cursor is HtmlInline close && string.Equals(close.Tag, "</kbd>", StringComparison.OrdinalIgnoreCase))
            {
                text = sb.ToString().Trim();
                if (text.Length == 0) return false;

                inline = close;
                return true;
            }

            if (cursor is LiteralInline literal) sb.Append(literal.Content.ToString());
            else if (cursor is HtmlEntityInline entity) sb.Append(entity.Transcoded.ToString());
            else return false;

            cursor = cursor.NextSibling;
        }

        return false;
    }

    /// <summary>
    /// Append a styled keyboard shortcut run registered for keycap rendering in <see cref="MarkdownTextBlock"/>.
    /// </summary>
    private static void AppendKeycap(InlineCollection target, string text)
    {
        target.Add(new Run(MarkdownTextBlock.PillGap));
        LinkSupport.Advance(target, 1);
        var style = MarkdownStyle.Current;
        var start = LinkSupport.Position(target);
        var run = new Run(text)
        {
            FontFamily = style.CodeFont,
            FontSize = Math.Max(11, style.CodeSize - 0.5),
            FontWeight = FontWeight.SemiBold,
            Foreground = TextPrimary,
        };
        target.Add(run);
        LinkSupport.Advance(target, text.Length);
        MarkdownTextBlock.AddKeyRange(target, start, text.Length);
        target.Add(new Run(MarkdownTextBlock.PillGap));
        LinkSupport.Advance(target, 1);
    }

    /// <summary>
    /// Parse a strict 3-, 6- or 8-digit hex color code for inline color swatch decoration.
    /// </summary>
    private static bool TryParseHexColor(string code, out Color color)
    {
        var trimmed = code.Trim();
        if (!HexColorRegex().IsMatch(trimmed))
        {
            color = default;
            return false;
        }

        return Color.TryParse(trimmed, out color);
    }
}

/// <summary>A clickable range of a text block's text.</summary>
public sealed record LinkRange(int Start, int End, string Url);

/// <summary>What an inline code span may point at.</summary>
public enum CodeLinkKind
{
    Url,
    AbsolutePath,
    RelativePath,
}

/// <summary>
/// Links are ordinary underlined runs; clicks are mapped back to them by hit-testing the text
/// layout, so long links wrap like the rest of the paragraph.
/// </summary>
public static partial class LinkSupport
{
    private static readonly AttachedProperty<List<LinkRange>?> LinksProperty =
        AvaloniaProperty.RegisterAttached<SelectableTextBlock, SelectableTextBlock, List<LinkRange>?>("Links");

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<InlineCollection, StrongBox> Positions = new();

    private sealed class StrongBox
    {
        public int Value;
    }

    /// <summary>
    /// Plain text shown with its web addresses as links (<see cref="MarkdownRenderer.SetLinkedText"/>): the user's messages.
    /// </summary>
    public static readonly AttachedProperty<string?> LinkedTextProperty =
        AvaloniaProperty.RegisterAttached<SelectableTextBlock, SelectableTextBlock, string?>("LinkedText");

    static LinkSupport()
    {
        LinkedTextProperty.Changed.AddClassHandler<SelectableTextBlock>(OnLinkedTextChanged);
    }

    public static string? GetLinkedText(SelectableTextBlock block) => block.GetValue(LinkedTextProperty);

    public static void SetLinkedText(SelectableTextBlock block, string? value) => block.SetValue(LinkedTextProperty, value);

    private static void OnLinkedTextChanged(SelectableTextBlock block, AvaloniaPropertyChangedEventArgs e)
    {
        // Click handling is attached once, the first time the block gets text.
        if (block.GetValue(LinksProperty) is null)
        {
            Attach(block);
        }

        MarkdownRenderer.SetLinkedText(block, e.NewValue as string);
    }

    public static List<LinkRange> GetLinks(SelectableTextBlock block)
    {
        var links = block.GetValue(LinksProperty);
        if (links is null)
        {
            links = [];
            block.SetValue(LinksProperty, links);
        }

        return links;
    }

    public static int Position(InlineCollection inlines) => Positions.GetValue(inlines, static _ => new StrongBox()).Value;

    public static void Advance(InlineCollection inlines, int length) => Positions.GetValue(inlines, static _ => new StrongBox()).Value += length;

    /// <summary>Marks a link that is a file path from inline code (opened in Explorer, not the browser).</summary>
    public const string PathPrefix = "path:";

    // What a link opens: a web address or an existing file or folder.
    private readonly record struct LinkTarget(string? Url, string? Path);

    /// <summary>
    /// Resolves a link to its URL or existing path. Returns null for a missing path.
    /// </summary>
    private static LinkTarget? Resolve(SelectableTextBlock block, LinkRange link)
    {
        if (link.Url.StartsWith(PathPrefix, StringComparison.Ordinal))
        {
            return ResolvePath(block, link.Url) is { } path ? new LinkTarget(null, path) : null;
        }

        if (Uri.TryCreate(link.Url, UriKind.Absolute, out var uri))
        {
            if (!uri.IsFile) return new LinkTarget(link.Url, null);

            if (link.Url.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            {
                return ResolvePath(block, PathPrefix + uri.LocalPath) is { } filePath
                    ? new LinkTarget(null, filePath)
                    : null;
            }
        }

        // Implicit file URIs treat the fragment as part of the filename. Split it for raw Markdown paths.
        var hash = link.Url.IndexOf('#');
        var rawPath = hash >= 0 ? link.Url[..hash] : link.Url;
        var decodedPath = Uri.UnescapeDataString(rawPath);

        return ResolvePath(block, PathPrefix + decodedPath) is { } markdownPath
            ? new LinkTarget(null, markdownPath)
            : null;
    }

    private static Nomad.App.ViewModels.SessionViewModel? Session(Control block) =>
        block.FindAncestorOfType<Nomad.App.Views.SessionView>()?.DataContext as Nomad.App.ViewModels.SessionViewModel;

    public static void Attach(SelectableTextBlock block)
    {
        // Seen on the way down (before the text block starts a selection) and whether or not it handled them.
        Point? pressedAt = null;
        string? ctrlPath = null;

        // The path tip says how to open it; it is the only tip on the text, so it can come up quickly.
        ToolTip.SetShowDelay(block, 150);
        block.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            pressedAt = e.GetPosition(block);
            ctrlPath = null;

            // Ctrl on a path: the click is the link's, so no selection starts (and nothing gets selected).
            if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.GetCurrentPoint(block).Properties.IsLeftButtonPressed &&
                Hit(block, pressedAt.Value) is { } link && Resolve(block, link) is { Path: { } path })
            {
                ctrlPath = path;
                block.ClearSelection();
                e.Handled = true;
            }
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        block.AddHandler(InputElement.PointerReleasedEvent, (_, e) =>
        {
            var at = e.GetPosition(block);
            var moved = pressedAt is not { } p || Math.Abs(p.X - at.X) > 3 || Math.Abs(p.Y - at.Y) > 3;
            var path = ctrlPath;
            pressedAt = null;
            ctrlPath = null;
            if (path is not null)
            {
                // The text block's own press handler runs even so (it extends a selection on a modified click).
                block.ClearSelection();
                ShowInExplorer(path);
                e.Handled = true;
                return;
            }

            // A plain click (not a drag that selects) opens a URL or a path with its app; Ctrl+click shows a path in Explorer.
            if (!moved && e.InitialPressMouseButton == MouseButton.Left && Hit(block, at) is { } link && Resolve(block, link) is { } target)
            {
                block.ClearSelection();
                OpenTarget(target);
                e.Handled = true;
            }
        }, Avalonia.Interactivity.RoutingStrategies.Bubble, handledEventsToo: true);
        block.PointerMoved += (_, e) =>
        {
            var links = block.GetValue(LinksProperty);
            if (links is null || links.Count == 0)
            {
                return;
            }

            var target = Hit(block, e.GetPosition(block)) is { } link ? Resolve(block, link) : null;
            block.Cursor = target is not null ? new Cursor(StandardCursorType.Hand) : new Cursor(StandardCursorType.Ibeam);
            var tip = target is { Path: not null } ? "Click to open · Ctrl+click to show in Explorer · right-click for more" : null;
            if (!Equals(ToolTip.GetTip(block), tip))
            {
                ToolTip.SetTip(block, tip);
            }
        };

        // Right-click on a path or URL in inline code: open it, show it in Explorer, copy it.
        block.ContextRequested += (_, e) =>
        {
            if (!e.TryGetPosition(block, out var at) || Hit(block, at) is not { } link || Resolve(block, link) is not { } target)
            {
                return;
            }

            var menu = new ContextMenu();
            if (target.Path is { } path)
            {
                menu.Items.Add(Item("Show in Explorer", () => ShowInExplorer(path)));
                menu.Items.Add(Item(Directory.Exists(path) ? "Open folder" : "Open", () => OpenWithShell(path)));
                menu.Items.Add(Item("Copy path", () => _ = TopLevel.GetTopLevel(block)?.Clipboard?.SetTextAsync(path)));
            }
            else
            {
                menu.Items.Add(Item("Open link", () => Open(link.Url)));
                menu.Items.Add(Item("Copy link", () => _ = TopLevel.GetTopLevel(block)?.Clipboard?.SetTextAsync(link.Url)));
            }

            menu.Open(block);
            e.Handled = true;
        };
    }

    private static void OpenTarget(LinkTarget target)
    {
        if (target.Url is { } url) Open(url);
        else if (target.Path is { } path) OpenWithShell(path);
    }

    private static MenuItem Item(string header, Action action)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => action();
        return item;
    }

    /// <summary>
    /// Whether inline code looks like something to open: a web URL, an absolute path (<c>/home/user/x</c>, <c>R:\x</c>,
    /// <c>\\server\x</c>, <c>~/x</c>, <c>%APPDATA%\x</c>), or a relative path with a folder or an extension (<c>src/App.cs</c>). Paths
    /// are only opened once they turn out to exist.
    /// </summary>
    public static CodeLinkKind? CodeTarget(string code)
    {
        var text = code.Trim();
        if (text.Length < 3 || text.Length > 400 || text.Contains('\n'))
        {
            return null;
        }

        if (text.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || text.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return text.Contains(' ') ? null : CodeLinkKind.Url;
        }

        if ((char.IsAsciiLetter(text[0]) && text[1] == ':' && text[2] is '\\' or '/') || text.StartsWith(@"\\", StringComparison.Ordinal)
            || (!OperatingSystem.IsWindows() && text.StartsWith('/')) || text.StartsWith("~/", StringComparison.Ordinal)
            || text.StartsWith(@"~\", StringComparison.Ordinal) || text.StartsWith('%'))
        {
            return CodeLinkKind.AbsolutePath;
        }

        // Commands and code ("git push", "a = b", "Foo()") are not paths.
        if (text.IndexOfAny([' ', '(', ')', '=', '<', '>', '|', '"', '*', '?', ';']) >= 0)
        {
            return null;
        }

        return text.Contains('/') || text.Contains('\\') || Path.HasExtension(text) ? CodeLinkKind.RelativePath : null;
    }

    /// <summary>
    /// The existing file or folder a path link names: environment variables and <c>~</c> expanded, a trailing
    /// <c>:line</c> or <c>:line:column</c> dropped, a relative path taken from the session's folder. Null otherwise.
    /// </summary>
    private static string? ResolvePath(Control block, string url)
    {
        var text = Environment.ExpandEnvironmentVariables(url[PathPrefix.Length..].Trim().TrimEnd('.', ',', ';'));
        if (text.StartsWith('~'))
        {
            text = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + text[1..];
        }

        text = LineSuffix().Replace(text, "");
        if (OperatingSystem.IsWindows())
        {
            // Codex emits absolute Markdown paths with a slash before the drive, e.g. /R:/repo/file.cs.
            if (text.Length >= 4 && text[0] == '/' && char.IsAsciiLetter(text[1]) && text[2] == ':' && text[3] == '/')
            {
                text = text[1..];
            }

            text = text.Replace('/', '\\');
        }

        try
        {
            if (!Path.IsPathRooted(text))
            {
                var folder = Session(block)?.Folder;
                if (folder is null)
                {
                    return null;
                }

                text = Path.Combine(folder, text);
            }

            var full = Path.GetFullPath(text);
            return File.Exists(full) || Directory.Exists(full) ? Path.TrimEndingDirectorySeparator(full) : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException)
        {
            return null;
        }
    }

    [System.Text.RegularExpressions.GeneratedRegex(@":(\d+)(?::\d+)?$")]
    private static partial System.Text.RegularExpressions.Regex LineSuffix();

    [System.Text.RegularExpressions.GeneratedRegex(@"(?<![\w@/.])(?:https?://|www\.)[^\s<>""'`]+", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex BareUrl();

    /// <summary>
    /// The web addresses in plain text (<c>http://</c>, <c>https://</c>, <c>www.</c>), without the punctuation that
    /// ends a sentence after them or a closing bracket they did not open.
    /// </summary>
    public static string TrimUrlEnd(string url)
    {
        while (url.Length > 0)
        {
            var last = url[^1];
            var unopened = last switch
            {
                ')' => url.Count(c => c == ')') > url.Count(c => c == '('),
                ']' => url.Count(c => c == ']') > url.Count(c => c == '['),
                '}' => url.Count(c => c == '}') > url.Count(c => c == '{'),
                _ => false,
            };
            if (!unopened && last is not ('.' or ',' or ';' or ':' or '!' or '?' or '*' or '_' or '~'))
            {
                return url;
            }

            url = url[..^1];
        }

        return url;
    }

    /// <summary>The web addresses in plain text (see <see cref="TrimUrlEnd"/> for where one ends).</summary>
    public static IEnumerable<(int Start, int Length)> FindUrls(string text)
    {
        foreach (System.Text.RegularExpressions.Match match in BareUrl().Matches(text))
        {
            var url = TrimUrlEnd(match.Value);
            if (url.Length > (url.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? 4 : url.IndexOf("://", StringComparison.Ordinal) + 3))
            {
                yield return (match.Index, url.Length);
            }
        }
    }

    /// <summary>Opens Explorer on the item's folder with the item selected.</summary>
    public static void ShowInExplorer(string path)
    {
        // A screenshot run stays invisible: it only says what it would open.
        if (Program.Dev.ScreenshotPath is not null)
        {
            Console.Error.WriteLine($"ShowInExplorer {path}");
            return;
        }

        Infrastructure.PlatformShell.RevealInFileManager(path);
    }

    private static void OpenWithShell(string path)
    {
        if (Program.Dev.ScreenshotPath is not null)
        {
            Console.Error.WriteLine($"Open {path}");
            return;
        }

        Infrastructure.PlatformShell.OpenWithShell(path);
    }

    private static LinkRange? Hit(SelectableTextBlock block, Point point)
    {
        var links = block.GetValue(LinksProperty);
        if (links is null || links.Count == 0)
        {
            return null;
        }

        // Against the rectangles the link covers, one per line (as the code pills are drawn): a text position from
        // HitTestPoint is unreliable on the later lines of a wrapped path, which has no spaces to break at.
        // Each rectangle is stretched to its whole line: the range's rectangle only covers the glyphs, and with the
        // LineHeight larger than the font the leading above them was left out of the link.
        var local = point - new Point(block.Padding.Left, block.Padding.Top);
        var layout = block.TextLayout;
        return links.FirstOrDefault(l => layout.HitTestTextRange(l.Start, l.End - l.Start)
            .Any(rect => ToLine(layout, rect).Inflate(new Thickness(3, 1)).Contains(local)));
    }

    private static Rect ToLine(TextLayout layout, Rect rect)
    {
        var top = 0.0;
        var middle = rect.Center.Y;
        foreach (var line in layout.TextLines)
        {
            if (middle < top + line.Height)
            {
                return new Rect(rect.X, top, rect.Width, line.Height);
            }

            top += line.Height;
        }

        return rect;
    }

    /// <summary>Opens web and mail links in the default browser; other schemes are ignored.</summary>
    public static void Open(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https" or "mailto"))
        {
            return;
        }

        if (Program.Dev.ScreenshotPath is not null)
        {
            Console.Error.WriteLine($"OpenUrl {uri.AbsoluteUri}");
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception)
        {
            // No browser registered: nothing sensible to do.
        }
    }
}
