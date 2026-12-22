using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using SkiaSharp;

namespace Nomad.App.Infrastructure;

/// <summary>A decoded animated GIF or WebP: its frames (at the shown image's size) and how long each stays up.</summary>
internal sealed record AnimationFrames(IReadOnlyList<Bitmap> Frames, IReadOnlyList<TimeSpan> Durations, TimeSpan Total);

/// <summary>
/// The animated GIFs and WebPs behind shown images: <see cref="Register"/> keeps such an image's bytes beside the still made from it
/// (its first frame), and <see cref="FramesOf"/> decodes the frames once, off the UI thread, for every control that shows that image.
/// </summary>
internal static class AnimatedImages
{
    /// <summary>Frames past this many bytes in all (width × height × 4 × frames) are not decoded: the image stays still.</summary>
    private const long MaxDecodedBytes = 256L * 1024 * 1024;

    private static readonly ConditionalWeakTable<Bitmap, Lazy<Task<AnimationFrames?>>> Gifs = new();

    /// <summary>
    /// Remembers that <paramref name="still"/> shows <paramref name="data"/> when that is an animated GIF or WebP (it reads only the
    /// header); any other image is left alone. Nothing is decoded yet.
    /// </summary>
    public static void Register(Bitmap still, byte[] data)
    {
        if (!IsAnimated(data))
        {
            return;
        }

        var size = still.PixelSize;
        Gifs.AddOrUpdate(still, new Lazy<Task<AnimationFrames?>>(() => Task.Run(() => Decode(data, size))));
    }

    /// <summary>The frames of the image <paramref name="still"/> shows, or null when it is not animated (or too large to animate).</summary>
    public static Task<AnimationFrames?>? FramesOf(Bitmap? still) =>
        still is not null && Gifs.TryGetValue(still, out var frames) ? frames.Value : null;

    /// <summary>A GIF or WebP (by its signature) with more than one frame.</summary>
    private static bool IsAnimated(byte[] data)
    {
        var span = data.AsSpan();
        var gif = span.StartsWith("GIF8"u8);
        var webp = span.Length >= 12 && span.StartsWith("RIFF"u8) && span[8..12].SequenceEqual("WEBP"u8);
        if (!gif && !webp)
        {
            return false;
        }

        try
        {
            using var codec = SKCodec.Create(new MemoryStream(data));
            return codec is { FrameCount: > 1 };
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or ExternalException)
        {
            return false;
        }
    }

    private static AnimationFrames? Decode(byte[] data, PixelSize size)
    {
        try
        {
            using var codec = SKCodec.Create(new MemoryStream(data));
            if (codec is null || codec.FrameCount < 2)
            {
                return null;
            }

            var infos = codec.FrameInfo;
            if ((long)size.Width * size.Height * 4 * infos.Length > MaxDecodedBytes)
            {
                return null;
            }

            var full = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            var shown = new SKImageInfo(size.Width, size.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            var canvases = new SKBitmap?[infos.Length];
            var frames = new List<Bitmap>(infos.Length);
            var durations = new List<TimeSpan>(infos.Length);
            try
            {
                for (var i = 0; i < infos.Length; i++)
                {
                    // A frame drawn over an earlier one starts from that one's pixels.
                    var canvas = new SKBitmap(full);
                    var required = infos[i].RequiredFrame;
                    if (required >= 0 && canvases[required] is { } prior)
                    {
                        prior.CopyTo(canvas);
                    }
                    else
                    {
                        canvas.Erase(SKColors.Transparent);
                        required = -1;
                    }

                    var result = codec.GetPixels(full, canvas.GetPixels(), new SKCodecOptions(i, required));
                    if (result is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
                    {
                        canvas.Dispose();
                        return null;
                    }

                    canvases[i] = canvas;
                    frames.Add(ToBitmap(canvas, shown));

                    // As browsers do: a frame of 10 ms or less (often 0 in GIFs) stays up 100 ms.
                    durations.Add(TimeSpan.FromMilliseconds(infos[i].Duration <= 10 ? 100 : infos[i].Duration));
                }
            }
            finally
            {
                foreach (var canvas in canvases)
                {
                    canvas?.Dispose();
                }
            }

            return new AnimationFrames(frames, durations, TimeSpan.FromTicks(durations.Sum(d => d.Ticks)));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or OutOfMemoryException or ExternalException)
        {
            return null;
        }
    }

    /// <summary>A frame as an Avalonia bitmap at the shown image's size.</summary>
    private static Bitmap ToBitmap(SKBitmap frame, SKImageInfo shown)
    {
        using var scaled = shown.Width == frame.Width && shown.Height == frame.Height
            ? null
            : frame.Resize(shown, new SKSamplingOptions(SKCubicResampler.Mitchell));
        var source = scaled ?? frame;
        return new Bitmap(PixelFormat.Bgra8888, AlphaFormat.Premul, source.GetPixels(), new PixelSize(source.Width, source.Height),
            new Vector(96, 96), source.RowBytes);
    }
}
