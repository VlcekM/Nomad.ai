using Avalonia;
using SkiaSharp;

namespace Nomad.App.Infrastructure;

/// <summary>
/// An image's pixel size read from its header alone, without decoding it, so a transcript image can take its room
/// before it has loaded.
/// </summary>
internal static class ImageHeader
{
    /// <summary>
    /// Base64 characters decoded for a data URL's header: 48 KB of image, past the EXIF block a JPEG's size usually follows.
    /// </summary>
    private const int DataUrlPrefix = 64 * 1024;

    /// <summary>
    /// Past this many base64 characters, a data URL whose start didn't give its size isn't decoded whole on the UI thread.
    /// </summary>
    private const int DataUrlWhole = 1024 * 1024;

    /// <summary>
    /// The pixel size of a data URL's or local file's image; null for web images, formats Skia can't read, and anything
    /// unreadable.
    /// </summary>
    public static PixelSize? TryReadSize(string? source, string? directory)
    {
        if (string.IsNullOrWhiteSpace(source)) return null;

        try
        {
            return ReadSize(source, directory);
        }
        catch (Exception)
        {
            return null; // this runs on the UI thread while a row is built: any trouble is the load's to report
        }
    }

    /// <summary>
    /// The file a non-web image source names: a file URL's path, or an escaped path, relative ones taken from the directory.
    /// </summary>
    public static string LocalPath(string source, string? directory)
    {
        var path = Uri.TryCreate(source, UriKind.Absolute, out var file) && file.IsFile
            ? file.LocalPath
            : Uri.UnescapeDataString(source);
        return !Path.IsPathRooted(path) && directory is not null ? Path.Combine(directory, path) : path;
    }

    /// <summary>
    /// The size from a data URL or a local file; null for web images, and for files on another machine (they could stall
    /// the UI thread: those wait for their load).
    /// </summary>
    private static PixelSize? ReadSize(string source, string? directory)
    {
        if (source.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)) return FromDataUrl(source);
        if (Uri.TryCreate(source, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https") return null;

        var path = LocalPath(source, directory);
        if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal)) return null;

        using var stream = File.OpenRead(path);
        using var codec = SKCodec.Create(stream);
        return SizeOf(codec);
    }

    /// <summary>
    /// A base64 data URL's size, from the start of its data, or from all of it when the start doesn't hold the header.
    /// </summary>
    private static PixelSize? FromDataUrl(string source)
    {
        var comma = source.IndexOf(',');
        if (comma < 0 || !source.AsSpan(0, comma).EndsWith(";base64", StringComparison.OrdinalIgnoreCase)) return null;

        var payload = source.AsSpan(comma + 1);
        var prefix = payload[..(Math.Min(payload.Length, DataUrlPrefix) & ~3)];
        var decodeWhole = prefix.Length < payload.Length && payload.Length <= DataUrlWhole;
        return FromBase64(prefix) ?? (decodeWhole ? FromBase64(payload) : null);
    }

    /// <summary>
    /// The size of the image in base64 data; null when it isn't valid base64 or the header isn't all there.
    /// </summary>
    private static PixelSize? FromBase64(ReadOnlySpan<char> base64)
    {
        var bytes = new byte[base64.Length / 4 * 3 + 3];
        if (!Convert.TryFromBase64Chars(base64, bytes, out var count)) return null;

        using var data = SKData.CreateCopy(bytes.AsSpan(0, count));
        using var codec = SKCodec.Create(data);
        return SizeOf(codec);
    }

    /// <summary>
    /// The codec's image size, or null without a codec or with an empty image.
    /// </summary>
    private static PixelSize? SizeOf(SKCodec? codec) =>
        codec?.Info is { Width: > 0, Height: > 0 } info ? new PixelSize(info.Width, info.Height) : null;
}
