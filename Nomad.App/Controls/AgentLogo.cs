using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Nomad.Core.Agents;

namespace Nomad.App.Controls;

/// <summary>
/// The logo of the agent a session runs on (<see cref="AgentBackends"/>), from the 16×16 geometries in
/// Theme/Icons.axaml: Claude's spark in its orange, OpenCode's framed block and Codex's terminal prompt in the text
/// colours (so they follow the theme).
/// </summary>
public sealed class AgentLogo : Control
{
    public static readonly StyledProperty<string?> BackendProperty =
        AvaloniaProperty.Register<AgentLogo, string?>(nameof(Backend));

    public static readonly StyledProperty<double> SizeProperty =
        AvaloniaProperty.Register<AgentLogo, double>(nameof(Size), 12);

    /// <summary>
    /// Alpha applied directly to the logo's fill brushes (avoids a compositor SaveLayer from <see cref="Visual.Opacity"/>).
    /// </summary>
    public static readonly StyledProperty<double> FillOpacityProperty =
        AvaloniaProperty.Register<AgentLogo, double>(nameof(FillOpacity), 1.0);

    private (Geometry Geometry, IBrush Brush)[]? _parts;

    static AgentLogo()
    {
        AffectsRender<AgentLogo>(BackendProperty, FillOpacityProperty);
        AffectsMeasure<AgentLogo>(SizeProperty);
        VerticalAlignmentProperty.OverrideDefaultValue<AgentLogo>(Avalonia.Layout.VerticalAlignment.Center);
        HorizontalAlignmentProperty.OverrideDefaultValue<AgentLogo>(Avalonia.Layout.HorizontalAlignment.Center);
    }

    public AgentLogo()
    {
        // Its brushes are looked up while drawing: a theme or colour change redraws it.
        ResourcesChanged += (_, _) => InvalidateParts();
        ActualThemeVariantChanged += (_, _) => InvalidateParts();
    }

    public string? Backend
    {
        get => GetValue(BackendProperty);
        set => SetValue(BackendProperty, value);
    }

    /// <summary>Rendered size in pixels.</summary>
    public double Size
    {
        get => GetValue(SizeProperty);
        set => SetValue(SizeProperty, value);
    }

    public double FillOpacity
    {
        get => GetValue(FillOpacityProperty);
        set => SetValue(FillOpacityProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == BackendProperty || change.Property == FillOpacityProperty)
        {
            _parts = null;
        }
    }

    private void InvalidateParts()
    {
        _parts = null;
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize) => new(Size, Size);

    public override void Render(DrawingContext context)
    {
        var parts = _parts ??= ResolveParts();
        if (parts.Length == 0)
        {
            return;
        }

        var scale = Size / 16.0;
        var offset = new Point((Bounds.Width - Size) / 2, (Bounds.Height - Size) / 2);
        using (context.PushTransform(Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(offset.X, offset.Y)))
        {
            foreach (var (geometry, brush) in parts)
            {
                context.DrawGeometry(brush, null, geometry);
            }
        }
    }

    private (Geometry Geometry, IBrush Brush)[] ResolveParts()
    {
        var backend = AgentBackends.Normalize(Backend);
        if (backend == AgentBackends.OpenCode)
        {
            return Collect(Part("IconOpenCodeBlock", "TextMutedBrush"), Part("IconOpenCodeFrame", "TextPrimaryBrush"));
        }

        if (backend == AgentBackends.Codex)
        {
            return Collect(Part("IconCodexFrame", "TextMutedBrush"), Part("IconCodexPrompt", "TextPrimaryBrush"));
        }

        if (backend == AgentBackends.Antigravity)
        {
            return Collect(Part("IconAntigravity", "TextPrimaryBrush"));
        }

        return Collect(Part("IconClaude", "ClaudeBrandBrush"));
    }

    private (Geometry Geometry, IBrush Brush)? Part(string geometry, string brush)
    {
        if (this.TryFindResource(geometry, out var g) && g is Geometry data
            && this.TryFindResource(brush, ActualThemeVariant, out var b) && b is IBrush fill)
        {
            var alpha = FillOpacity;
            if (alpha < 1.0 && fill is ISolidColorBrush solid)
            {
                fill = new ImmutableSolidColorBrush(solid.Color, solid.Opacity * Math.Clamp(alpha, 0, 1));
            }

            return (data, fill);
        }

        return null;
    }

    private static (Geometry Geometry, IBrush Brush)[] Collect(params (Geometry Geometry, IBrush Brush)?[] items)
    {
        var count = 0;
        foreach (var item in items)
        {
            if (item.HasValue) count++;
        }

        if (count == 0)
        {
            return [];
        }

        var result = new (Geometry Geometry, IBrush Brush)[count];
        var i = 0;
        foreach (var item in items)
        {
            if (item.HasValue) result[i++] = item.Value;
        }

        return result;
    }
}
