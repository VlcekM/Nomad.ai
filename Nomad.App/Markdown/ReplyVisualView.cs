using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Markup.Xaml.MarkupExtensions;

namespace Nomad.App.Markdown;

/// <summary>
/// Native, selectable explanations that inherit the chat's type size and theme.
/// </summary>
internal sealed class ReplyVisualView : Border
{
    /// <summary>
    /// The font settings used when this block was built.
    /// </summary>
    private readonly MarkdownStyle _style = MarkdownStyle.Current;

    /// <summary>
    /// Create a compact header and the layout appropriate to the data.
    /// </summary>
    public ReplyVisualView(ReplyVisual visual)
    {
        if (visual.Kind == "header")
        {
            Child = Header(visual);
            return;
        }

        if (visual.Kind == "image" && visual.Image is { } source)
        {
            Child = Illustration(visual, source);
            return;
        }

        var body = new StackPanel { Spacing = 10 };
        body.Children.Add(Label(visual.Title, bold: true, size: _style.H2));
        if (visual.Highlight.Length > 0) body.Children.Add(HighlightLabel(visual.Highlight));
        if (visual.Subtitle.Length > 0) body.Children.Add(Label(visual.Subtitle, resource: "TextSecondaryBrush"));

        if (visual.Kind == "exchange") body.Children.Add(Exchange(visual.Rows));
        else if (visual.Kind == "branches") AddBranches(body, visual.Rows);
        else if (visual.Kind == "chart") body.Children.Add(Chart(visual.Rows));
        else AddRows(body, visual);

        if (visual.Source is { } link) body.Children.Add(SourceButton(link));

        if (visual.Kind == "chart")
        {
            var card = StyleCard(new Border { Child = body });
            var slot = new CappedSlot { Child = card };
            slot[!CappedSlot.CapWidthProperty] = new DynamicResourceExtension("ReplyChartMaxWidth");
            Child = slot;
            return;
        }

        StyleCard(this);
        Child = body;
    }

    /// <summary>
    /// Apply the shared rounded card surface, border and padding to a rich visual container.
    /// </summary>
    private static Border StyleCard(Border card)
    {
        card.CornerRadius = new CornerRadius(16);
        card.BorderThickness = new Thickness(1);
        card.Padding = new Thickness(16);
        card[!BorderBrushProperty] = new DynamicResourceExtension("ReplyLineBrush");
        card[!BackgroundProperty] = new DynamicResourceExtension("ReplySurfaceBrush");

        return card;
    }

    /// <summary>
    /// Align the title, image edge and optional caption with surrounding prose.
    /// </summary>
    private Control Illustration(ReplyVisual visual, string source)
    {
        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(Label(visual.Title, true));
        body.Children.Add(new Controls.ChatImage(source, visual.Title));

        if (visual.Subtitle.Length > 0)
            body.Children.Add(Label(visual.Subtitle, size: _style.BodySize - 1, resource: "TextSecondaryBrush"));

        return body;
    }

    /// <summary>
    /// A heading illustrated with a local vector icon.
    /// </summary>
    private Control Header(ReplyVisual visual)
    {
        var key = visual.Highlight switch
        {
            "branch" => "IconGitBranch",
            "gear" => "IconGear",
            "globe" => "IconGlobe",
            _ => "IconFile",
        };
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 9 };
        Control icon = visual.Image is { } path
            ? Thumbnail(path, visual.Title, 24)
            : new Controls.Icon
            {
                Size = _style.H2 + 2,
                [!Controls.Icon.DataProperty] = new DynamicResourceExtension(key),
                [!Controls.Icon.StrokeProperty] = new DynamicResourceExtension("ReplyIconBrush"),
            };
        icon.VerticalAlignment = VerticalAlignment.Top;
        grid.Children.Add(icon);

        var caption = new StackPanel { Spacing = 3 };
        caption.Children.Add(Label(visual.Title, true, _style.H2));
        if (visual.Subtitle.Length > 0) caption.Children.Add(Label(visual.Subtitle, resource: "TextSecondaryBrush"));
        Grid.SetColumn(caption, 1);
        grid.Children.Add(caption);

        return grid;
    }

    /// <summary>
    /// Fixed-size thumbnails keep text aligned while the file is loading.
    /// </summary>
    private static Controls.ChatImage Thumbnail(string path, string caption, int size) => new(size)
    {
        Caption = caption,
        Source = path,
    };

    /// <summary>
    /// A common input feeds independent branches which converge on a single output.
    /// </summary>
    private void AddBranches(StackPanel body, List<ReplyRow> rows)
    {
        var paths = new Avalonia.Controls.Primitives.UniformGrid { Columns = rows.Count - 2 };
        for (var i = 1; i < rows.Count - 1; i++)
        {
            var branch = Node(rows[i], true);
            branch.Margin = new Thickness(3);
            paths.Children.Add(branch);
        }

        var split = new BranchLines(Tint(rows[0]), false);
        var join = new BranchLines(Tint(rows[^1]), true);

        // Wrap parallel paths as the column narrows, including when a side panel opens.
        paths.SizeChanged += (_, e) =>
        {
            var columns = (int)(e.NewSize.Width / (_style.BodySize * 7.5));
            paths.Columns = Math.Clamp(columns, 1, paths.Children.Count);
            split.SetBranches(paths.Columns);
            join.SetBranches((paths.Children.Count - 1) % paths.Columns + 1, paths.Columns);
        };

        var diagram = new StackPanel();
        diagram.Children.Add(Node(rows[0], true));
        diagram.Children.Add(split);
        diagram.Children.Add(paths);
        diagram.Children.Add(join);
        diagram.Children.Add(Node(rows[^1], true));
        body.Children.Add(diagram);
    }

    /// <summary>
    /// A visible destination and an explicit click are required to leave the chat.
    /// </summary>
    private static Button SourceButton(Uri uri)
    {
        var button = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Content = new TextBlock { Text = $"Open {uri.IdnHost}  ↗", TextTrimming = TextTrimming.CharacterEllipsis },
        };
        ToolTip.SetTip(button, uri.AbsoluteUri);
        button.Click += (_, _) => LinkSupport.Open(uri.AbsoluteUri);

        return button;
    }

    /// <summary>
    /// Render a list, specification card or sequence of steps.
    /// </summary>
    private void AddRows(StackPanel body, ReplyVisual visual)
    {
        for (var i = 0; i < visual.Rows.Count; i++)
        {
            var row = visual.Rows[i];
            if (visual.Kind == "flow")
            {
                if (i > 0) body.Children.Add(Centered("↓", true));
                body.Children.Add(Node(row, details: true));
                continue;
            }

            if (visual.Kind == "card") body.Children.Add(Line());

            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions(visual.Kind == "card" ? "2*,3*" : "3*,2*"), ColumnSpacing = 12 };
            var label = Label(row.Label, resource: visual.Kind == "card" ? "TextSecondaryBrush" : "TextPrimaryBrush");
            grid.Children.Add(RowLabel(row, label, visual.Kind == "list"));
            var value = Label(row.Value, bold: true);
            value.VerticalAlignment = VerticalAlignment.Center;
            if (visual.Kind != "card") value.TextAlignment = TextAlignment.Right;

            Grid.SetColumn(value, 1);
            grid.Children.Add(value);
            body.Children.Add(grid);
        }
    }

    /// <summary>
    /// Keep the scale aligned across rows, including rows with different numbers of digits.
    /// </summary>
    private Control Chart(List<ReplyRow> rows)
    {
        var maximum = rows.Max(row => row.Number);
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("1*,5*,Auto"), ColumnSpacing = 10, RowSpacing = 12 };
        grid.ColumnDefinitions[0].MinWidth = _style.BodySize * 5;
        grid.ColumnDefinitions[2].MaxWidth = _style.BodySize * 8;
        for (var i = 0; i < rows.Count; i++)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var row = rows[i];
            var label = RowLabel(row, Label(row.Label, size: _style.BodySize - 1), false);
            var bar = Bar(row, maximum);
            var value = Label(row.Value, bold: true);
            value.TextAlignment = TextAlignment.Right;
            value.VerticalAlignment = VerticalAlignment.Center;
            label.VerticalAlignment = VerticalAlignment.Center;

            Grid.SetRow(label, i);
            Grid.SetRow(bar, i);
            Grid.SetRow(value, i);
            Grid.SetColumn(bar, 1);
            Grid.SetColumn(value, 2);
            grid.Children.Add(label);
            grid.Children.Add(bar);
            grid.Children.Add(value);
        }

        return grid;
    }

    /// <summary>
    /// Keep a list's color marker alongside its optional item picture.
    /// </summary>
    private static Control RowLabel(ReplyRow row, Control label, bool marker)
    {
        if (!marker && row.Image is null) return label;

        var line = new DockPanel { HorizontalSpacing = 9 };
        if (row.Image is { } image) line.Children.Add(Thumbnail(image, row.Label, 28));
        if (marker) line.Children.Add(Dot(row));

        label.VerticalAlignment = VerticalAlignment.Center;
        line.Children.Add(label);

        return line;
    }

    /// <summary>
    /// A proportional fill using star widths so resizing does not require measuring the labels again.
    /// </summary>
    private static Control Bar(ReplyRow row, decimal maximum)
    {
        var share = maximum == 0 ? 0 : (double)(row.Number / maximum);
        var track = new Grid
        {
            Height = 18,
            VerticalAlignment = VerticalAlignment.Center,
            ColumnDefinitions =
            {
                new ColumnDefinition(share, GridUnitType.Star),
                new ColumnDefinition(1 - share, GridUnitType.Star),
            },
        };
        if (share > 0) track.Children.Add(new Border { Background = Tint(row), CornerRadius = new CornerRadius(5) });

        return track;
    }

    /// <summary>
    /// Each label describes the outgoing arrow from its node.
    /// </summary>
    private Control Exchange(List<ReplyRow> rows)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,1.25*,*"), ColumnSpacing = 8 };
        var arrows = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 8) };
        arrows.Children.Add(Centered(rows[0].Value));
        arrows.Children.Add(Arrow(rows[0], false));
        arrows.Children.Add(Arrow(rows[1], true));
        arrows.Children.Add(Centered(rows[1].Value));

        var right = Node(rows[1], false);
        Grid.SetColumn(arrows, 1);
        Grid.SetColumn(right, 2);
        grid.Children.Add(Node(rows[0], false));
        grid.Children.Add(arrows);
        grid.Children.Add(right);

        return grid;
    }

    /// <summary>
    /// Stretch the shaft independently so the arrowhead keeps its shape.
    /// </summary>
    private static Control Arrow(ReplyRow row, bool reverse)
    {
        var color = Tint(row);
        var arrow = new Grid { Height = 18 };
        arrow.Children.Add(new Border { Height = 2, Background = color });
        arrow.Children.Add(new TextBlock
        {
            Text = reverse ? "◀" : "▶",
            FontSize = 14,
            Foreground = color,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = reverse ? HorizontalAlignment.Left : HorizontalAlignment.Right,
        });

        return arrow;
    }

    /// <summary>
    /// A flow step or a terminal in a two-way exchange.
    /// </summary>
    private Border Node(ReplyRow row, bool details)
    {
        var panel = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        if (row.Image is { } image) panel.Children.Add(Thumbnail(image, row.Label, 40));

        panel.Children.Add(Centered(row.Label, true));
        if (details) panel.Children.Add(Centered(row.Value.Replace(" · ", "\n", StringComparison.Ordinal)));

        var tint = Tint(row);
        return new Border
        {
            BorderBrush = tint,
            Background = new SolidColorBrush(tint.Color) { Opacity = 0.09 },
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(8, 12),
            Child = panel,
        };
    }

    /// <summary>
    /// Draw a list marker independently of the font's emoji support.
    /// </summary>
    private static Border Dot(ReplyRow row) => new()
    {
        Width = 9,
        Height = 9,
        HorizontalAlignment = HorizontalAlignment.Left,
        CornerRadius = new CornerRadius(5),
        Background = Tint(row),
    };

    /// <summary>
    /// Theme-aware hairline between specifications.
    /// </summary>
    private static Border Line() => new()
    {
        Height = 1,
        [!BackgroundProperty] = new DynamicResourceExtension("ReplyLineBrush"),
    };

    /// <summary>
    /// Restrict model-selected colors to non-text decorations.
    /// </summary>
    private static SolidColorBrush Tint(ReplyRow row) => SolidColorBrush.Parse(row.Color?.ToLowerInvariant() switch
    {
        "green" => "#16A34A",
        "purple" => "#A855F7",
        "orange" => "#ECA735",
        "red" => "#EB7169",
        "gray" => "#93969F",
        _ => "#3B82F6",
    });

    /// <summary>
    /// Center the lines in a diagram.
    /// </summary>
    private SelectableTextBlock Centered(string text, bool bold = false)
    {
        var label = Label(text, bold);
        label.TextAlignment = TextAlignment.Center;

        return label;
    }

    /// <summary>
    /// Render the header highlight as a single accent line or as inline colored spans.
    /// </summary>
    private SelectableTextBlock HighlightLabel(string text)
    {
        var spans = ReplyVisual.ParseHighlight(text);
        if (spans is null) return Label(text, true, _style.H1 + 3, "ReplyHighlightBrush");

        var block = new SelectableTextBlock
        {
            FontFamily = _style.BodyFont,
            FontSize = _style.H1 + 3,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            Inlines = new InlineCollection(),
        };
        foreach (var span in spans)
        {
            var run = new Run(span.Text);
            run[!TextElement.ForegroundProperty] = new DynamicResourceExtension(HighlightBrushKey(span.Color));
            block.Inlines.Add(run);
        }

        return block;
    }

    /// <summary>
    /// Map a highlight span's palette name to its theme-aware text brush.
    /// </summary>
    private static string HighlightBrushKey(string? color) => color switch
    {
        "green" => "ReplyHighlightBrush",
        "blue" => "ReplyHighlightBlueBrush",
        "purple" => "ReplyHighlightPurpleBrush",
        "orange" => "ReplyHighlightOrangeBrush",
        "red" => "ReplyHighlightRedBrush",
        "gray" => "ReplyHighlightGrayBrush",
        _ => "TextSecondaryBrush",
    };

    /// <summary>
    /// Plain selectable text with wrapping in narrow chats.
    /// </summary>
    private SelectableTextBlock Label(string text, bool bold = false, double? size = null, string resource = "TextPrimaryBrush") => new()
    {
        Text = text,
        FontFamily = _style.BodyFont,
        FontSize = size ?? _style.BodySize,
        FontWeight = bold ? FontWeight.SemiBold : FontWeight.Normal,
        TextWrapping = TextWrapping.Wrap,
        [!TextBlock.ForegroundProperty] = new DynamicResourceExtension(resource),
    };

    /// <summary>
    /// Stretches a visual card up to <see cref="CapWidth"/> while keeping it left-aligned with surrounding prose.
    /// </summary>
    private sealed class CappedSlot : Decorator
    {
        /// <summary>
        /// Maximum rendered width of the child card.
        /// </summary>
        public static readonly StyledProperty<double> CapWidthProperty =
            AvaloniaProperty.Register<CappedSlot, double>(nameof(CapWidth), double.PositiveInfinity);

        /// <summary>
        /// Maximum rendered width of the child card.
        /// </summary>
        public double CapWidth
        {
            get => GetValue(CapWidthProperty);
            set => SetValue(CapWidthProperty, value);
        }

        static CappedSlot() => AffectsMeasure<CappedSlot>(CapWidthProperty);

        /// <summary>
        /// Enable transitions only after initial layout so newly rendered charts do not animate into place.
        /// </summary>
        public CappedSlot()
        {
            Loaded += (_, _) => Transitions =
            [
                new DoubleTransition
                {
                    Property = CapWidthProperty,
                    Duration = TimeSpan.FromMilliseconds(220),
                    Easing = new CubicEaseOut(),
                },
            ];
            Unloaded += (_, _) => Transitions = null;
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            var child = Child;
            if (child is null) return default;

            var limit = double.IsFinite(CapWidth) ? Math.Min(availableSize.Width, CapWidth) : availableSize.Width;
            child.Measure(new Size(limit, availableSize.Height));
            var width = double.IsFinite(limit) ? limit : child.DesiredSize.Width;

            return new Size(width, child.DesiredSize.Height);
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            var child = Child;
            if (child is null) return finalSize;

            var width = double.IsFinite(CapWidth) ? Math.Min(finalSize.Width, CapWidth) : finalSize.Width;
            child.Arrange(new Rect(0, 0, width, finalSize.Height));

            return finalSize;
        }
    }
}
