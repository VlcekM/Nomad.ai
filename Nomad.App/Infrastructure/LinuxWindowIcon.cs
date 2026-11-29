using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Platform;
using SkiaSharp;

namespace Nomad.App.Infrastructure;

/// <summary>
/// Publishes every tailored icon size from <c>nomad.ico</c> into X11's <c>_NET_WM_ICON</c> property.
/// Avalonia's X11 backend only writes a single 128x128 bitmap, forcing window managers to downscale it
/// for 16-48 px taskbars and discarding the small-size frames with the wider tent gap.
/// </summary>
internal static class LinuxWindowIcon
{
    private const int PropModeReplace = 0;

    public static void Apply(Window window, bool goldTint)
    {
        if (!OperatingSystem.IsLinux()) return;
        if (window.TryGetPlatformHandle() is not { HandleDescriptor: "XID", Handle: var xid } || xid == IntPtr.Zero)
            return;

        try
        {
            var payload = BuildNetWmIconPayload(goldTint);
            if (payload.Length == 0) return;

            var display = XOpenDisplay(IntPtr.Zero);
            if (display == IntPtr.Zero) return;
            try
            {
                var netWmIcon = XInternAtom(display, "_NET_WM_ICON", false);
                var cardinal = XInternAtom(display, "CARDINAL", false);
                if (netWmIcon == IntPtr.Zero || cardinal == IntPtr.Zero) return;

                XChangeProperty(display, xid, netWmIcon, cardinal, 32, PropModeReplace, payload, payload.Length);
                XFlush(display);
            }
            finally
            {
                _ = XCloseDisplay(display);
            }
        }
        catch (Exception)
        {
            // Avalonia already set a fallback _NET_WM_ICON.
        }
    }

    private static nint[] BuildNetWmIconPayload(bool goldTint)
    {
        using var stream = AssetLoader.Open(new Uri("avares://Nomad.ai/Assets/nomad.ico"));
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        var ico = copy.GetBuffer().AsSpan(0, (int)copy.Length);
        if (ico.Length < 6) return [];

        var type = BinaryPrimitives.ReadUInt16LittleEndian(ico[2..]);
        var count = BinaryPrimitives.ReadUInt16LittleEndian(ico[4..]);
        if (type != 1 || count == 0 || ico.Length < 6 + count * 16) return [];

        var output = new List<nint>();
        for (var i = 0; i < count; i++)
        {
            var entry = ico.Slice(6 + i * 16, 16);
            var size = (int)BinaryPrimitives.ReadUInt32LittleEndian(entry[8..]);
            var offset = (int)BinaryPrimitives.ReadUInt32LittleEndian(entry[12..]);
            if (offset < 0 || size <= 0 || offset + size > ico.Length) continue;

            var blob = ico.Slice(offset, size);
            if (blob.Length >= 8 && blob[0] == 0x89 && blob[1] == (byte)'P' && blob[2] == (byte)'N' && blob[3] == (byte)'G')
            {
                AppendPngFrame(blob, goldTint, output);
            }
            else
            {
                AppendDibFrame(blob, goldTint, output);
            }
        }

        return [.. output];
    }

    private static void AppendPngFrame(ReadOnlySpan<byte> png, bool goldTint, List<nint> output)
    {
        using var data = SKData.CreateCopy(png);
        using var codec = SKCodec.Create(data);
        if (codec is null) return;

        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul);
        using var converted = new SKBitmap(info);
        if (codec.GetPixels(info, converted.GetPixels()) is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
            return;

        var w = converted.Width;
        var h = converted.Height;
        output.Add(w);
        output.Add(h);
        var pixels = converted.GetPixelSpan();
        var rowBytes = converted.RowBytes;
        for (var y = 0; y < h; y++)
        {
            var row = pixels.Slice(y * rowBytes, w * 4);
            for (var x = 0; x < w; x++)
            {
                var p = x * 4;
                var b = row[p];
                var g = row[p + 1];
                var r = row[p + 2];
                var a = row[p + 3];
                if (goldTint) DebugIcon.TintPixel(ref r, ref g, ref b, a, premultiplied: false, x, y, w, h);
                output.Add(unchecked((nint)(uint)((a << 24) | (r << 16) | (g << 8) | b)));
            }
        }
    }

    private static void AppendDibFrame(ReadOnlySpan<byte> dib, bool goldTint, List<nint> output)
    {
        if (dib.Length < 40) return;

        var headerSize = BinaryPrimitives.ReadInt32LittleEndian(dib[0..]);
        var w = BinaryPrimitives.ReadInt32LittleEndian(dib[4..]);
        var rawH = BinaryPrimitives.ReadInt32LittleEndian(dib[8..]);
        var bpp = BinaryPrimitives.ReadUInt16LittleEndian(dib[14..]);
        var compression = BinaryPrimitives.ReadUInt32LittleEndian(dib[16..]);
        if (headerSize < 40 || w <= 0 || rawH <= 0 || bpp != 32 || compression != 0) return;

        // ICO DIB height covers both the XOR color bitmap and the 1bpp AND mask.
        var h = rawH / 2;
        var pixelBytes = w * h * 4;
        if (headerSize + pixelBytes > dib.Length) return;

        output.Add(w);
        output.Add(h);
        var xor = dib.Slice(headerSize, pixelBytes);
        for (var y = 0; y < h; y++)
        {
            var srcY = h - 1 - y; // DIB rows are bottom-up
            var row = xor.Slice(srcY * w * 4, w * 4);
            for (var x = 0; x < w; x++)
            {
                var p = x * 4;
                var b = row[p];
                var g = row[p + 1];
                var r = row[p + 2];
                var a = row[p + 3];
                if (goldTint) DebugIcon.TintPixel(ref r, ref g, ref b, a, premultiplied: false, x, y, w, h);
                output.Add(unchecked((nint)(uint)((a << 24) | (r << 16) | (g << 8) | b)));
            }
        }
    }

    [DllImport("libX11.so.6")]
    private static extern IntPtr XOpenDisplay(IntPtr displayName);

    [DllImport("libX11.so.6")]
    private static extern int XCloseDisplay(IntPtr display);

    [DllImport("libX11.so.6")]
    private static extern int XFlush(IntPtr display);

    [DllImport("libX11.so.6", CharSet = CharSet.Ansi)]
    private static extern IntPtr XInternAtom(IntPtr display, string atomName, [MarshalAs(UnmanagedType.Bool)] bool onlyIfExists);

    [DllImport("libX11.so.6")]
    private static extern int XChangeProperty(
        IntPtr display,
        IntPtr window,
        IntPtr property,
        IntPtr type,
        int format,
        int mode,
        nint[] data,
        int nelements);
}
