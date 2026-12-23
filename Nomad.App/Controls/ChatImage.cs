using System.Net.Http;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace Nomad.App.Controls;

/// <summary>A transcript image, loaded off the UI thread. Local files, data URLs and web images share the same viewer.</summary>
public sealed class ChatImage : Border
{
    public static readonly StyledProperty<string?> SourceProperty =
        AvaloniaProperty.Register<ChatImage, string?>(nameof(Source));

    public static readonly StyledProperty<string?> CaptionProperty =
        AvaloniaProperty.Register<ChatImage, string?>(nameof(Caption));

    public static readonly AttachedProperty<string?> BaseDirectoryProperty =
        AvaloniaProperty.RegisterAttached<ChatImage, Control, string?>("BaseDirectory", inherits: true);

    public static string? GetBaseDirectory(Control control) => control.GetValue(BaseDirectoryProperty);
    public static void SetBaseDirectory(Control control, string? value) => control.SetValue(BaseDirectoryProperty, value);

    public static readonly RoutedEvent<RoutedEventArgs> PreviewRequestedEvent =
        RoutedEvent.Register<ChatImage, RoutedEventArgs>("PreviewRequested", RoutingStrategies.Bubble);

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };
    private const int MaxBytes = 32 * 1024 * 1024;
    /// <summary>
    /// The tallest an image is shown in the transcript; a click opens it whole.
    /// </summary>
    private const double MaxImageHeight = 400;

    /// <summary>
    /// Web image sizes kept before the list starts over.
    /// </summary>
    private const int MaxRememberedSizes = 256;

    /// <summary>
    /// Web images' sizes once loaded, so a row built again for one keeps its height from the start.
    /// </summary>
    private static readonly Dictionary<string, PixelSize> WebSizes = [];

    private readonly AnimatedImage _image = new()
    {
        Stretch = Stretch.Uniform,
        MaxHeight = MaxImageHeight,
        IsVisible = false,
        VerticalAlignment = VerticalAlignment.Top,
    };

    /// <summary>
    /// Under the image, blank and sized as the image will be (when its size can be read before it loads), so the row
    /// doesn't grow when it arrives: rows of a long transcript are measured before they scroll in, and a row that grows
    /// afterwards moves the view.
    /// </summary>
    private readonly Image _room = new()
    {
        Stretch = Stretch.Uniform,
        MaxHeight = MaxImageHeight,
        IsHitTestVisible = false,
        VerticalAlignment = VerticalAlignment.Top,
    };

    private readonly TextBlock _status = new()
    {
        Text = "Loading image…",
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(12),
        VerticalAlignment = VerticalAlignment.Top,
    };
    private CancellationTokenSource? _loading;
    private bool _attached;

    /// <summary>
    /// Whether the shown bitmap has been handed out (for preview, copy, or save), so another control or async action may still use it.
    /// </summary>
    private bool _bitmapShared;

    /// <summary>
    /// Use short status indicators in a fixed-size thumbnail.
    /// </summary>
    private readonly bool _thumbnail;

    /// <summary>
    /// Fit a rich illustration to the reply column without reserving empty space beside a portrait image.
    /// </summary>
    private readonly bool _illustration;

    /// <summary>
    /// Use the image itself as the frame for a rich response, with the caption available in the viewer.
    /// </summary>
    internal ChatImage(string source, string caption) : this()
    {
        _illustration = true;
        MaxWidth = double.PositiveInfinity;
        _image.MaxHeight = 720;
        _room.MaxHeight = 720;
        BorderThickness = default;
        CornerRadius = new CornerRadius(14);
        Caption = caption;
        Source = source;
    }

    /// <summary>
    /// Compact rich response icons share the chat preview, copy and save actions without a full loading label.
    /// </summary>
    internal ChatImage(int size) : this()
    {
        Width = size;
        Height = size;
        HorizontalAlignment = HorizontalAlignment.Center;
        VerticalAlignment = VerticalAlignment.Center;
        BorderThickness = default;
        CornerRadius = new CornerRadius(4);
        _status.Margin = default;
        _status.HorizontalAlignment = HorizontalAlignment.Center;
        _status.VerticalAlignment = VerticalAlignment.Center;
        _image.VerticalAlignment = VerticalAlignment.Center;
        _room.VerticalAlignment = VerticalAlignment.Center;
        _thumbnail = true;
    }

    /// <summary>
    /// Build a chat image with shared preview and context menu actions.
    /// </summary>
    public ChatImage()
    {
        Classes.Add("tap"); // The transcript's text-selection helper leaves image clicks alone.
        MaxWidth = 560;
        HorizontalAlignment = HorizontalAlignment.Left;
        CornerRadius = new CornerRadius(8);
        ClipToBounds = true;
        BorderThickness = new Thickness(1);
        this.Bind(BorderBrushProperty, this.GetResourceObservable("BorderCardBrush"));
        _status.Classes.Add("muted");
        var panel = new Panel();
        panel.Children.Add(_room);
        panel.Children.Add(_status);
        panel.Children.Add(_image);
        Child = panel;
        Fold.SetIsOpen(_status, true);
        Tapped += (_, e) =>
        {
            if (ShownBitmap is not null)
            {
                RaiseEvent(new RoutedEventArgs(PreviewRequestedEvent));
                e.Handled = true;
            }
        };

        // Right-click: copy it, or save the original file.
        var copy = new MenuItem { Header = "Copy image" };
        copy.Click += (_, _) =>
        {
            if (Bitmap is { } bitmap)
            {
                Infrastructure.PromptImages.CopyImage(bitmap, TopLevel.GetTopLevel(this));
            }
        };
        var save = new MenuItem { Header = "Save image as…" };
        save.Click += async (_, _) =>
        {
            if (Savable is { } image)
            {
                await Infrastructure.ImageSaving.SaveAsync(TopLevel.GetTopLevel(this), image);
            }
        };
        ContextMenu = new ContextMenu { Items = { copy, save } };
        ContextRequested += (_, e) => e.Handled = ShownBitmap is null; // nothing to offer until it has loaded
    }

    public string? Source { get => GetValue(SourceProperty); set => SetValue(SourceProperty, value); }
    public string? Caption { get => GetValue(CaptionProperty); set => SetValue(CaptionProperty, value); }

    /// <summary>
    /// The decoded image, once loaded. Reading it marks the bitmap as shared so <see cref="ChatImage"/> leaves its disposal to the GC.
    /// </summary>
    public Bitmap? Bitmap
    {
        get
        {
            var bitmap = ShownBitmap;
            if (bitmap is not null) _bitmapShared = true;
            return bitmap;
        }
    }

    /// <summary>
    /// The bitmap currently shown by the inner <see cref="Image"/>, for internal checks that do not hand it out.
    /// </summary>
    private Bitmap? ShownBitmap => _image.Source as Bitmap;

    // The file as it came (the shown bitmap is scaled down to 1600 pixels wide), and its extension.
    private byte[]? _bytes;
    private string? _extension;

    /// <summary>The image with its original bytes, for saving; null until it has loaded.</summary>
    public Infrastructure.SavableImage? Savable => Bitmap is { } bitmap
        ? new(bitmap, string.IsNullOrWhiteSpace(Caption) ? NameOf(_loadedSource) : Caption!, _bytes, _extension)
        : null;

    private static string NameOf(string? source)
    {
        if (string.IsNullOrWhiteSpace(source) || source.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            return "image";
        }

        var path = Uri.TryCreate(source, UriKind.Absolute, out var uri) ? uri.IsFile ? uri.LocalPath : uri.AbsolutePath : source;
        var name = Path.GetFileName(path.TrimEnd('/', '\\'));
        return string.IsNullOrWhiteSpace(name) ? "image" : name;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var measured = base.MeasureOverride(availableSize);
        if (_illustration) return measured;

        return new Size(Math.Min(560, availableSize.Width), measured.Height);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != SourceProperty && change.Property != BaseDirectoryProperty) return;

        // Detaching from the visual tree clears the inherited BaseDirectory; keep the decoded image until re-attach.
        if (change.Property == BaseDirectoryProperty && GetBaseDirectory(this) is null && ShownBitmap is not null) return;

        ShowLoading();
        if (_attached) _ = LoadAsync();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        if (ShownBitmap is not null && !IsLoaded(Source, GetBaseDirectory(this))) ShowLoading();
        _ = LoadAsync();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        CancelLoading();
        // Keep the decoded image while the transcript container is measured or temporarily detached.
        base.OnDetachedFromVisualTree(e);
    }

    private string? _loadedSource;
    private string? _loadedDirectory;

    /// <summary>
    /// Whether the shown image is the one the source and folder name.
    /// </summary>
    private bool IsLoaded(string? source, string? directory) =>
        ShownBitmap is not null && _loadedSource == source && _loadedDirectory == directory;

    /// <summary>
    /// Drops the image of an earlier source and shows the loading line, in the room the new image will take.
    /// </summary>
    private void ShowLoading()
    {
        var source = Source;
        var directory = GetBaseDirectory(this);
        if (IsLoaded(source, directory)) return;

        CancelLoading();
        var previous = ShownBitmap;
        var previousShared = _bitmapShared;
        _bitmapShared = false;
        _image.IsVisible = false;
        Fold.SetIsOpen(_image, false); // hidden first, so a fold still running stops at once
        _image.Transitions = null;
        _image.Height = double.NaN;
        _image.Opacity = 1;
        _image.Source = null;
        if (!previousShared) previous?.Dispose();
        (_bytes, _extension, _loadedSource, _loadedDirectory) = (null, null, null, null);

        var size = SizeBeforeLoading(source, directory);
        _room.Source = size is { } known ? new Blank(new Size(known.Width, known.Height)) : null;
        _status.Text = _thumbnail ? "…" : "Loading image…";
        Fold.SetIsOpen(_status, true);
        Cursor = null;
        ToolTip.SetTip(this, null);
    }

    /// <summary>
    /// The image's size, if it can be known before loading it: from its header, or a web image's earlier load.
    /// </summary>
    private static PixelSize? SizeBeforeLoading(string? source, string? directory)
    {
        if (source is not null && WebSizes.TryGetValue(source, out var size)) return size;

        return Infrastructure.ImageHeader.TryReadSize(source, directory);
    }

    /// <summary>
    /// Stops a load still running; its image is never shown.
    /// </summary>
    private void CancelLoading()
    {
        _loading?.Cancel();
        _loading?.Dispose();
        _loading = null;
    }

    private async Task LoadAsync()
    {
        var source = Source;
        var directory = GetBaseDirectory(this);
        if (string.IsNullOrWhiteSpace(source) || IsLoaded(source, directory)) return;

        CancelLoading();
        var loading = _loading = new CancellationTokenSource();
        var token = loading.Token;
        try
        {
            var (bitmap, bytes, extension) = await Task.Run(() => ReadAsync(source, directory, token, _thumbnail), token);
            if (token.IsCancellationRequested)
            {
                bitmap.Dispose();
                return;
            }

            ShowLoaded(bitmap, bytes, extension, source, directory);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
            {
                _room.Source = null; // no image is coming: the row is just the line saying so
                _status.Text = _thumbnail ? "?" : "Image unavailable";
                if (!_thumbnail && !string.IsNullOrWhiteSpace(Caption)) _status.Text += $": {Caption}";
                ToolTip.SetTip(this, ex.Message);
            }
        }
    }

    /// <summary>
    /// Shows the loaded image, folding the loading line away: faded in over its room when that already held its height,
    /// unfolded when it didn't.
    /// </summary>
    private void ShowLoaded(Bitmap bitmap, byte[] bytes, string? extension, string source, string? directory)
    {
        _bitmapShared = false;
        (_bytes, _extension, _loadedSource, _loadedDirectory) = (bytes, extension, source, directory);
        var roomKnown = _room.Source is not null;
        Infrastructure.AnimatedImages.Register(bitmap, bytes); // plays an animated GIF or WebP
        _image.Source = bitmap;
        _room.Source = new Blank(bitmap.Size); // the size as decoded, should the header have told it otherwise
        RememberWebSize(source, bitmap.PixelSize);

        Fold.SetIsOpen(_status, false);
        if (roomKnown)
        {
            FadeIn();
        }
        else
        {
            Fold.SetIsOpen(_image, true);
        }

        Cursor = new Cursor(StandardCursorType.Hand);
        ToolTip.SetTip(this, string.IsNullOrWhiteSpace(Caption) ? "Open image" : Caption);
    }

    /// <summary>
    /// Fades the image in where it stands (its room already holds its height, so nothing moves).
    /// </summary>
    private void FadeIn()
    {
        _image.Opacity = 0;
        _image.IsVisible = true;
        _image.Transitions =
        [
            new DoubleTransition { Property = OpacityProperty, Duration = TimeSpan.FromMilliseconds(200), Easing = new CubicEaseOut() },
        ];
        _image.Opacity = 1;
    }

    /// <summary>
    /// Keeps a web image's size for a row built for it again (a local or inline image's header gives it anyway).
    /// </summary>
    private static void RememberWebSize(string source, PixelSize size)
    {
        if (!source.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return;

        if (WebSizes.Count >= MaxRememberedSizes) WebSizes.Clear();
        WebSizes[source] = size;
    }

    /// <summary>
    /// Stands in for the image in its room: draws nothing, but an <see cref="Image"/> showing it measures as it will with
    /// the image.
    /// </summary>
    private sealed class Blank(Size size) : IImage
    {
        public Size Size { get; } = size;

        public void Draw(DrawingContext context, Rect sourceRect, Rect destRect)
        {
        }
    }

    /// <summary>
    /// Retain the original bytes for saving and a display bitmap for the chat and its viewer.
    /// </summary>
    private static async Task<(Bitmap Bitmap, byte[] Bytes, string? Extension)> ReadAsync(
        string source, string? directory, CancellationToken token, bool thumbnail)
    {
        byte[] bytes;
        string? extension;
        if (source.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
        {
            var comma = source.IndexOf(',');
            if (comma < 0 || !source[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase) || source.Length - comma > MaxBytes * 4L / 3 + 4)
            {
                throw new InvalidDataException("Invalid image data URL.");
            }

            bytes = Convert.FromBase64String(source[(comma + 1)..]);
            extension = ExtensionOf(source["data:image/".Length..source.IndexOfAny([';', ','])]);
        }
        else if (Uri.TryCreate(source, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
        {
            using var response = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > MaxBytes)
            {
                throw new InvalidDataException("The image is too large to preview.");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(token);
            bytes = await ReadBytesAsync(stream, token);
            extension = response.Content.Headers.ContentType?.MediaType is { } type && type.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
                ? ExtensionOf(type["image/".Length..]) : Path.GetExtension(uri.AbsolutePath);
        }
        else
        {
            var path = Infrastructure.ImageHeader.LocalPath(source, directory);
            await using var stream = File.OpenRead(path);
            bytes = await ReadBytesAsync(stream, token);
            extension = Path.GetExtension(path);
        }

        token.ThrowIfCancellationRequested();
        using var data = new MemoryStream(bytes);
        var width = thumbnail ? ThumbnailDecodeWidth(bytes) : 1600;
        return (Avalonia.Media.Imaging.Bitmap.DecodeToWidth(data, width, BitmapInterpolationMode.HighQuality), bytes,
            string.IsNullOrEmpty(extension) ? null : extension);
    }

    /// <summary>
    /// A list can contain many small PNGs. Keep their native pixels up to preview size instead of upscaling each to 1600 px.
    /// </summary>
    private static int ThumbnailDecodeWidth(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        using var codec = SkiaSharp.SKCodec.Create(stream);
        if (codec is null || codec.EncodedFormat != SkiaSharp.SKEncodedImageFormat.Png)
            throw new InvalidDataException("Expected a PNG image.");

        var size = codec.Info;
        if (size.Width <= 0 || size.Height <= 0) throw new InvalidDataException("Invalid PNG size.");

        var scale = Math.Min(1, 1024d / Math.Max(size.Width, size.Height));
        return Math.Max(1, (int)(size.Width * scale));
    }

    /// <summary>A file extension for an image media subtype ("png", "jpeg", "svg+xml").</summary>
    private static string ExtensionOf(string subtype) => subtype.ToLowerInvariant() switch
    {
        "jpeg" or "pjpeg" => ".jpg",
        "svg+xml" => ".svg",
        "x-icon" or "vnd.microsoft.icon" => ".ico",
        var other => "." + other,
    };

    private static async Task<byte[]> ReadBytesAsync(Stream stream, CancellationToken token)
    {
        using var data = new MemoryStream();
        var buffer = new byte[81920];
        int count;
        while ((count = await stream.ReadAsync(buffer, token)) > 0)
        {
            if (data.Length + count > MaxBytes)
            {
                throw new InvalidDataException("The image is too large to preview.");
            }

            await data.WriteAsync(buffer.AsMemory(0, count), token);
        }

        return data.ToArray();
    }
}
