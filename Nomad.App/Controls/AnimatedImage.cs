using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Nomad.App.Infrastructure;

namespace Nomad.App.Controls;

/// <summary>
/// An image that also plays animated GIFs and WebPs (<see cref="AnimatedImages"/>): sized and drawn as <see cref="Image"/> is, its still first
/// frame at once, the animation once the frames are decoded, on the window's render frames and only while it is on screen.
/// </summary>
public sealed class AnimatedImage : Control
{
    public static readonly StyledProperty<IImage?> SourceProperty = Image.SourceProperty.AddOwner<AnimatedImage>();

    public static readonly StyledProperty<Stretch> StretchProperty = Image.StretchProperty.AddOwner<AnimatedImage>();

    public static readonly StyledProperty<StretchDirection> StretchDirectionProperty =
        Image.StretchDirectionProperty.AddOwner<AnimatedImage>();

    private readonly FrameLoop _loop;
    private AnimationFrames? _gif;
    private TimeSpan? _start;
    private int _frame;
    private int _generation;

    static AnimatedImage()
    {
        AffectsRender<AnimatedImage>(SourceProperty, StretchProperty, StretchDirectionProperty);
        AffectsMeasure<AnimatedImage>(SourceProperty, StretchProperty, StretchDirectionProperty);
    }

    public AnimatedImage()
    {
        _loop = new FrameLoop(this, OnFrame);
    }

    public IImage? Source
    {
        get => GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    public Stretch Stretch
    {
        get => GetValue(StretchProperty);
        set => SetValue(StretchProperty, value);
    }

    public StretchDirection StretchDirection
    {
        get => GetValue(StretchDirectionProperty);
        set => SetValue(StretchDirectionProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SourceProperty)
        {
            _ = LoadAsync(Source as Bitmap);
        }
        else if (change.Property == IsVisibleProperty)
        {
            _loop.Update(_gif is not null && IsEffectivelyVisible);
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _start = null;
        _loop.Update(_gif is not null && IsEffectivelyVisible);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _loop.Stop();
    }

    protected override Size MeasureOverride(Size availableSize) =>
        Source is { } source ? Stretch.CalculateSize(availableSize, source.Size, StretchDirection) : default;

    protected override Size ArrangeOverride(Size finalSize) =>
        Source is { } source ? Stretch.CalculateSize(finalSize, source.Size) : default;

    private async Task LoadAsync(Bitmap? still)
    {
        var generation = ++_generation;
        _gif = null;
        _frame = 0;
        _start = null;
        _loop.Stop();
        if (AnimatedImages.FramesOf(still) is not { } decoding)
        {
            return;
        }

        var gif = await decoding;
        if (generation != _generation || gif is null)
        {
            return; // Shows another image by now, or no animation.
        }

        _gif = gif;
        _loop.Update(IsEffectivelyVisible);
    }

    private void OnFrame(TimeSpan time)
    {
        if (_gif is not { } gif)
        {
            _loop.Stop();
            return;
        }

        _start ??= time;
        var at = TimeSpan.FromTicks((time - _start.Value).Ticks % Math.Max(1, gif.Total.Ticks));
        var frame = 0;
        for (; frame < gif.Durations.Count - 1 && at >= gif.Durations[frame]; frame++)
        {
            at -= gif.Durations[frame];
        }

        if (frame != _frame)
        {
            _frame = frame;
            InvalidateVisual();
        }
    }

    /// <summary>Draws the source, or the animation's current frame in its place (the frames have the still's size), as Image does.</summary>
    public override void Render(DrawingContext context)
    {
        if (Source is not { } source || Bounds.Width <= 0 || Bounds.Height <= 0)
        {
            return;
        }

        IImage shown = _gif is { } gif ? gif.Frames[Math.Min(_frame, gif.Frames.Count - 1)] : source;
        var viewPort = new Rect(Bounds.Size);
        var sourceSize = source.Size;
        var scale = Stretch.CalculateScaling(Bounds.Size, sourceSize, StretchDirection);
        var scaledSize = sourceSize * scale;
        var destRect = viewPort.CenterRect(new Rect(scaledSize)).Intersect(viewPort);
        var sourceRect = new Rect(sourceSize).CenterRect(new Rect(destRect.Size / scale));
        context.DrawImage(shown, sourceRect, destRect);
    }
}
