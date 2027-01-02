using System.Globalization;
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
    /// Palette rotation used when a multi-segment chart omits explicit row colors.
    /// </summary>
    private static readonly string[] AutoPalette = ["blue", "green", "purple", "orange", "red", "gray"];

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

        AddContent(body, visual);

        if (visual.Source is { } link) body.Children.Add(SourceButton(link));

        var card = StyleCard(new Border { Child = body });
        var slot = new CappedSlot { Child = card };
        slot[!CappedSlot.CapWidthProperty] = new DynamicResourceExtension("ReplyChartMaxWidth");
        Child = slot;
    }

    #region Layout Dispatch

    /// <summary>
    /// Add the body controls corresponding to the visual kind.
    /// </summary>
    private void AddContent(StackPanel body, ReplyVisual visual)
    {
        switch (visual.Kind)
        {
            case "exchange":
                body.Children.Add(Exchange(visual.Rows));
                break;
            case "branches":
                AddBranches(body, visual.Rows);
                break;
            case "chart":
                body.Children.Add(Chart(visual.Rows));
                break;
            case "stack":
                body.Children.Add(Stack(visual.Rows));
                break;
            case "line":
                body.Children.Add(LineChart(visual.Rows));
                break;
            case "compare":
                body.Children.Add(Compare(visual.Rows));
                break;
            case "stats":
                body.Children.Add(Stats(visual.Rows));
                break;
            case "checks":
                body.Children.Add(Checks(visual.Rows));
                break;
            default:
                AddRows(body, visual);
                break;
        }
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

    #endregion

    #region Single-Line Visuals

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

    #endregion

    #region Charts

    /// <summary>
    /// Render horizontal bars, switching to a zero-anchored diverging layout when any value is negative.
    /// </summary>
    private Control Chart(List<ReplyRow> rows)
    {
        if (rows.Any(row => row.Number < 0)) return DivergingChart(rows);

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
    /// Render signed bars extending left or right from a shared proportional zero axis.
    /// </summary>
    private Control DivergingChart(List<ReplyRow> rows)
    {
        var negMax = Math.Abs(rows.Min(row => Math.Min(0m, row.Number)));
        var posMax = rows.Max(row => Math.Max(0m, row.Number));
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("1*,5*,Auto"), ColumnSpacing = 10, RowSpacing = 12 };
        grid.ColumnDefinitions[0].MinWidth = _style.BodySize * 5;
        grid.ColumnDefinitions[2].MaxWidth = _style.BodySize * 8;

        for (var i = 0; i < rows.Count; i++)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var row = rows[i];
            var label = RowLabel(row, Label(row.Label, size: _style.BodySize - 1), false);
            var bar = DivergingBar(row, negMax, posMax, isFirst: i == 0, isLast: i == rows.Count - 1);
            var valueBrush = HighlightBrushKey(row.Color ?? (row.Number < 0 ? "red" : "green"));
            var value = Label(row.Value, bold: true, resource: valueBrush);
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
    /// A single diverging bar row split at the zero baseline.
    /// </summary>
    private static Control DivergingBar(ReplyRow row, decimal negMax, decimal posMax, bool isFirst, bool isLast)
    {
        var negWeight = negMax > 0 ? (double)negMax : 0.001;
        var posWeight = posMax > 0 ? (double)posMax : 0.001;
        var track = new Grid
        {
            Height = 18,
            VerticalAlignment = VerticalAlignment.Center,
            ColumnDefinitions =
            {
                new ColumnDefinition(negWeight, GridUnitType.Star),
                new ColumnDefinition(1, GridUnitType.Pixel),
                new ColumnDefinition(posWeight, GridUnitType.Star),
            },
        };

        var axis = new Border
        {
            Width = 1,
            Margin = new Thickness(0, isFirst ? 0 : -6, 0, isLast ? 0 : -6),
            [!BackgroundProperty] = new DynamicResourceExtension("ReplyLineBrush"),
        };
        Grid.SetColumn(axis, 1);
        track.Children.Add(axis);

        var tint = Tint(row.Color ?? (row.Number < 0 ? "red" : "green"));
        if (row.Number < 0 && negMax > 0)
        {
            var share = (double)(Math.Abs(row.Number) / negMax);
            var left = new Grid
            {
                ColumnDefinitions =
                {
                    new ColumnDefinition(1 - share, GridUnitType.Star),
                    new ColumnDefinition(share, GridUnitType.Star),
                },
            };
            var fill = new Border { Background = tint, CornerRadius = new CornerRadius(5, 1, 1, 5) };
            Grid.SetColumn(fill, 1);
            left.Children.Add(fill);
            track.Children.Add(left);
        }
        else if (row.Number > 0 && posMax > 0)
        {
            var share = (double)(row.Number / posMax);
            var right = new Grid
            {
                ColumnDefinitions =
                {
                    new ColumnDefinition(share, GridUnitType.Star),
                    new ColumnDefinition(1 - share, GridUnitType.Star),
                },
            };
            right.Children.Add(new Border { Background = tint, CornerRadius = new CornerRadius(1, 5, 5, 1) });
            Grid.SetColumn(right, 2);
            track.Children.Add(right);
        }

        return track;
    }

    /// <summary>
    /// Render a single segmented proportion bar with a compact legend showing values and shares.
    /// </summary>
    private Control Stack(List<ReplyRow> rows)
    {
        var total = rows.Sum(row => row.Number);
        var segments = new List<(double Share, IBrush Brush)>();
        var legend = new StackPanel { Spacing = 8 };

        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            var color = row.Color ?? AutoPalette[i % AutoPalette.Length];
            var brush = Tint(color);
            var share = total > 0 ? (double)(row.Number / total) : 0;
            if (share > 0) segments.Add((share, brush));

            var grid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"),
                ColumnSpacing = 12,
            };
            var label = RowLabel(row with { Color = color }, Label(row.Label, size: _style.BodySize - 1), marker: true);
            label.VerticalAlignment = VerticalAlignment.Center;
            grid.Children.Add(label);

            var value = Label(row.Value, bold: true, size: _style.BodySize - 1);
            value.VerticalAlignment = VerticalAlignment.Center;
            value.TextAlignment = TextAlignment.Right;
            Grid.SetColumn(value, 1);
            grid.Children.Add(value);

            var percent = Label($"{Math.Round(share * 100):0}%", size: _style.BodySize - 1, resource: "TextSecondaryBrush");
            percent.MinWidth = _style.BodySize * 2.6;
            percent.VerticalAlignment = VerticalAlignment.Center;
            percent.TextAlignment = TextAlignment.Right;
            Grid.SetColumn(percent, 2);
            grid.Children.Add(percent);

            legend.Children.Add(grid);
        }

        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(new ReplyStackBar(segments));
        panel.Children.Add(legend);
        return panel;
    }

    /// <summary>
    /// Render an interactive trend line chart using the first row's color or default blue.
    /// </summary>
    private Control LineChart(List<ReplyRow> rows)
    {
        var accent = Tint(rows[0].Color).Color;
        return new ReplyLineChart(rows, accent, _style);
    }

    /// <summary>
    /// Render paired before/after horizontal bars with automatic percentage delta pills.
    /// </summary>
    private Control Compare(List<ReplyRow> rows)
    {
        var maximum = rows.Max(row => Math.Max(row.Number, row.SecondNumber ?? 0m));
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("1*,4*,Auto"), ColumnSpacing = 10, RowSpacing = 14 };
        grid.ColumnDefinitions[0].MinWidth = _style.BodySize * 5;

        for (var i = 0; i < rows.Count; i++)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var row = rows[i];
            var after = row.SecondNumber ?? 0m;
            var label = Label(row.Label, size: _style.BodySize - 1);
            label.VerticalAlignment = VerticalAlignment.Center;

            var bars = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
            bars.Children.Add(ScaledBar(row.Number, maximum, Tint("gray"), height: 7));
            bars.Children.Add(ScaledBar(after, maximum, Tint(row.Color), height: 10));

            var readout = CompareReadout(row, after);
            readout.VerticalAlignment = VerticalAlignment.Center;

            Grid.SetRow(label, i);
            Grid.SetRow(bars, i);
            Grid.SetRow(readout, i);
            Grid.SetColumn(bars, 1);
            Grid.SetColumn(readout, 2);
            grid.Children.Add(label);
            grid.Children.Add(bars);
            grid.Children.Add(readout);
        }

        return grid;
    }

    /// <summary>
    /// Build the right-hand before/after value text and percentage change badge for a comparison row.
    /// </summary>
    private Control CompareReadout(ReplyRow row, decimal after)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        var values = Label($"{row.Value} → {row.SecondValue}", bold: true, size: _style.BodySize - 1);
        values.VerticalAlignment = VerticalAlignment.Center;
        panel.Children.Add(values);

        if (row.Number > 0)
        {
            var delta = (double)((after - row.Number) / row.Number) * 100;
            var sign = delta > 0 ? "+" : "";
            var text = $"{sign}{Math.Round(delta).ToString("0", CultureInfo.InvariantCulture)}%";
            var brushKey = HighlightBrushKey(row.Color ?? (delta < 0 ? "green" : delta > 0 ? "orange" : "gray"));
            var badge = new Border
            {
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(6, 2),
                VerticalAlignment = VerticalAlignment.Center,
                [!BackgroundProperty] = new DynamicResourceExtension("BgChipBrush"),
                Child = Label(text, bold: true, size: Math.Max(11, _style.BodySize - 3), resource: brushKey),
            };
            panel.Children.Add(badge);
        }

        return panel;
    }

    /// <summary>
    /// A proportional fill using star widths so resizing does not require measuring the labels again.
    /// </summary>
    private static Control Bar(ReplyRow row, decimal maximum) => ScaledBar(row.Number, maximum, Tint(row), height: 18);

    /// <summary>
    /// Build a single proportional horizontal bar of the requested height and fill brush.
    /// </summary>
    private static Control ScaledBar(decimal value, decimal maximum, IBrush fill, double height)
    {
        var share = maximum == 0 ? 0 : (double)(value / maximum);
        var radius = height >= 14 ? 5 : 3.5;
        var track = new Grid
        {
            Height = height,
            VerticalAlignment = VerticalAlignment.Center,
            ColumnDefinitions =
            {
                new ColumnDefinition(share, GridUnitType.Star),
                new ColumnDefinition(1 - share, GridUnitType.Star),
            },
        };
        if (share > 0) track.Children.Add(new Border { Background = fill, CornerRadius = new CornerRadius(radius) });

        return track;
    }

    #endregion

    #region Structured Cards And Diagrams

    /// <summary>
    /// Render responsive KPI metric tiles that wrap cleanly as the chat column narrows.
    /// </summary>
    private Control Stats(List<ReplyRow> rows)
    {
        var grid = new Avalonia.Controls.Primitives.UniformGrid { Columns = Math.Min(rows.Count, 4) };
        foreach (var row in rows)
        {
            grid.Children.Add(StatTile(row));
        }

        grid.SizeChanged += (_, e) =>
        {
            var columns = (int)(e.NewSize.Width / (_style.BodySize * 9.5));
            grid.Columns = Math.Clamp(columns, 1, Math.Min(rows.Count, 4));
        };

        return grid;
    }

    /// <summary>
    /// Build one elevated metric tile with a muted label, large figure and optional note.
    /// </summary>
    private Border StatTile(ReplyRow row)
    {
        var parts = row.Value.Split(" · ", 2, StringSplitOptions.TrimEntries);
        var stack = new StackPanel { Spacing = 4 };
        stack.Children.Add(Label(row.Label, size: Math.Max(11, _style.BodySize - 2), resource: "TextSecondaryBrush"));

        var valueBrush = row.Color is { Length: > 0 } ? HighlightBrushKey(row.Color) : "TextPrimaryBrush";
        stack.Children.Add(Label(parts[0], bold: true, size: _style.H1 + 1, resource: valueBrush));

        if (parts.Length > 1 && parts[1].Length > 0)
            stack.Children.Add(Label(parts[1], size: Math.Max(11, _style.BodySize - 2), resource: "TextMutedBrush"));

        var accent = row.Color is { Length: > 0 } ? Tint(row.Color) : null;
        var tile = new Border
        {
            Margin = new Thickness(4),
            Padding = new Thickness(12, 10),
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Child = stack,
        };
        if (accent is not null)
        {
            tile.BorderBrush = new SolidColorBrush(accent.Color) { Opacity = 0.45 };
            tile.Background = new SolidColorBrush(accent.Color) { Opacity = 0.08 };
        }
        else
        {
            tile[!BorderBrushProperty] = new DynamicResourceExtension("ReplyLineBrush");
            tile[!BackgroundProperty] = new DynamicResourceExtension("BgRaisedBrush");
        }

        return tile;
    }

    /// <summary>
    /// Render semantic status rows with crisp icons for pass, warn, fail, skip and info states.
    /// </summary>
    private Control Checks(List<ReplyRow> rows)
    {
        var panel = new StackPanel { Spacing = 10 };
        foreach (var row in rows)
        {
            var (iconKey, colorName) = CheckAppearance(row.Color);
            var tint = Tint(colorName);
            var badge = new Border
            {
                Width = 22,
                Height = 22,
                CornerRadius = new CornerRadius(11),
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 1, 0, 0),
                Background = new SolidColorBrush(tint.Color) { Opacity = 0.16 },
                Child = new Controls.Icon
                {
                    Size = 13,
                    StrokeThickness = 1.6,
                    Stroke = tint,
                    [!Controls.Icon.DataProperty] = new DynamicResourceExtension(iconKey),
                },
            };

            var text = new StackPanel { Spacing = 2 };
            text.Children.Add(Label(row.Label, bold: true));
            text.Children.Add(Label(row.Value, size: _style.BodySize - 1, resource: "TextSecondaryBrush"));

            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 10 };
            grid.Children.Add(badge);
            Grid.SetColumn(text, 1);
            grid.Children.Add(text);
            panel.Children.Add(grid);
        }

        return panel;
    }

    /// <summary>
    /// Map a check status keyword or palette name to its icon key and palette color.
    /// </summary>
    private static (string IconKey, string ColorName) CheckAppearance(string? status) => status?.ToLowerInvariant() switch
    {
        "pass" or "ok" or "done" or "green" => ("IconCheck", "green"),
        "warn" or "warning" or "orange" => ("IconWarning", "orange"),
        "fail" or "error" or "red" => ("IconClose", "red"),
        "skip" or "skipped" or "gray" => ("IconMinus", "gray"),
        _ => ("IconInfo", "blue"),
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

    #endregion

    #region Shared Helpers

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
    private static SolidColorBrush Tint(ReplyRow row) => Tint(row.Color);

    /// <summary>
    /// Resolve a named palette color to its decoration brush.
    /// </summary>
    private static SolidColorBrush Tint(string? color) => SolidColorBrush.Parse(color?.ToLowerInvariant() switch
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

    #endregion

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

        /// <summary>
        /// Measure the child within the configured width cap.
        /// </summary>
        protected override Size MeasureOverride(Size availableSize)
        {
            var child = Child;
            if (child is null) return default;

            var limit = double.IsFinite(CapWidth) ? Math.Min(availableSize.Width, CapWidth) : availableSize.Width;
            child.Measure(new Size(limit, availableSize.Height));
            var width = double.IsFinite(limit) ? limit : child.DesiredSize.Width;

            return new Size(width, child.DesiredSize.Height);
        }

        /// <summary>
        /// Arrange the child left-aligned up to the configured width cap.
        /// </summary>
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
