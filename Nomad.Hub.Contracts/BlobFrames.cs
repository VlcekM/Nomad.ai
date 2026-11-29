using System.Buffers.Binary;
using System.Text;

namespace Nomad.Hub.Contracts;

/// <summary>
/// One blob in a <c>POST /api/blobs/upload</c> body: its hash, the blob whose first <see cref="Offset"/> bytes it continues (null for
/// a whole file), and how many bytes follow the header.
/// </summary>
public sealed record UploadFrame(string Hash, string? BaseHash, long Offset, long Length);

/// <summary>
/// The binary framing of the bulk blob requests (docs/hub.md §12), so many blobs travel in one request. An upload frame is the hash
/// (64 ASCII hex), the base's hash (or 64 dashes), the offset and the length (little-endian int64), then the bytes. A download
/// frame is the hash and the length (-1: the hub doesn't have it), then the bytes; one frame per asked hash, in order.
/// </summary>
public static class BlobFrames
{
    /// <summary>
    /// The length of a hash on the wire (SHA-256, lowercase hex).
    /// </summary>
    public const int HashLength = 64;

    /// <summary>
    /// The length of an upload frame's header.
    /// </summary>
    public const int UploadHeaderLength = HashLength * 2 + 16;

    /// <summary>
    /// The length of a download frame's header.
    /// </summary>
    public const int DownloadHeaderLength = HashLength + 8;

    /// <summary>
    /// A download frame's length for a blob the hub doesn't have.
    /// </summary>
    public const long Missing = -1;

    /// <summary>
    /// What stands in an upload frame's base hash when it has none.
    /// </summary>
    private static readonly string NoBase = new('-', HashLength);

    /// <summary>
    /// An upload frame's header.
    /// </summary>
    public static byte[] UploadHeader(UploadFrame frame)
    {
        var header = new byte[UploadHeaderLength];
        WriteHash(header.AsSpan(0, HashLength), frame.Hash);
        WriteHash(header.AsSpan(HashLength, HashLength), frame.BaseHash ?? NoBase);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(HashLength * 2), frame.Offset);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(HashLength * 2 + 8), frame.Length);
        return header;
    }

    /// <summary>
    /// The next upload frame's header; null at the end of the body. A body cut off inside a header throws <see cref="EndOfStreamException"/>.
    /// </summary>
    public static async Task<UploadFrame?> ReadUploadHeaderAsync(Stream body, CancellationToken ct)
    {
        var header = new byte[UploadHeaderLength];
        var read = await body.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, ct).ConfigureAwait(false);
        if (read == 0) return null;
        if (read < header.Length) throw new EndOfStreamException("The upload ended inside a frame's header.");

        var hash = Encoding.ASCII.GetString(header, 0, HashLength);
        var baseHash = Encoding.ASCII.GetString(header, HashLength, HashLength);
        var offset = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(HashLength * 2));
        var length = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(HashLength * 2 + 8));
        if (length < 0) throw new InvalidDataException("An upload frame has a negative length.");

        return new UploadFrame(hash, baseHash == NoBase ? null : baseHash, offset, length);
    }

    /// <summary>
    /// A download frame's header; <paramref name="length"/> is <see cref="Missing"/> for a blob the hub doesn't have.
    /// </summary>
    public static byte[] DownloadHeader(string hash, long length)
    {
        var header = new byte[DownloadHeaderLength];
        WriteHash(header.AsSpan(0, HashLength), hash);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(HashLength), length);
        return header;
    }

    /// <summary>
    /// The next download frame's header. A response cut off inside it throws <see cref="EndOfStreamException"/>.
    /// </summary>
    public static async Task<(string Hash, long Length)> ReadDownloadHeaderAsync(Stream body, CancellationToken ct)
    {
        var header = new byte[DownloadHeaderLength];
        await body.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        return (Encoding.ASCII.GetString(header, 0, HashLength), BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(HashLength)));
    }

    /// <summary>
    /// Writes a hash's ASCII; throws when it isn't <see cref="HashLength"/> ASCII characters.
    /// </summary>
    private static void WriteHash(Span<byte> target, string hash)
    {
        if (hash.Length != HashLength || Encoding.ASCII.GetBytes(hash, target) != HashLength)
            throw new ArgumentException($"Not a {HashLength}-character hash: {hash}", nameof(hash));
    }
}

/// <summary>
/// A read-only window of the next <paramref name="length"/> bytes of a stream: one frame's bytes, or the part of a file to send. The
/// stream ending first throws <see cref="EndOfStreamException"/>, so a window cut short is never taken for the whole.
/// </summary>
public sealed class LimitedStream(Stream inner, long length) : Stream
{
    /// <summary>
    /// The window's length.
    /// </summary>
    private readonly long _length = length;

    /// <summary>
    /// The bytes of the window not read yet.
    /// </summary>
    private long _left = length;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => _length;

    public override long Position { get => _length - _left; set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count)
    {
        var n = inner.Read(buffer, offset, (int)Math.Min(count, _left));
        return Advance(n, count);
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var n = await inner.ReadAsync(buffer[..(int)Math.Min(buffer.Length, _left)], cancellationToken).ConfigureAwait(false);
        return Advance(n, buffer.Length);
    }

    /// <summary>
    /// Reads past what is left of the window, so the stream stands at the next frame. Throws when the stream ends first.
    /// </summary>
    public async Task SkipRestAsync(CancellationToken ct)
    {
        var buffer = new byte[81920];
        while (_left > 0)
        {
            await ReadAsync(buffer, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Counts <paramref name="read"/> bytes as read; nothing read while bytes were asked for and are left means the stream ended early.
    /// </summary>
    private int Advance(int read, int asked)
    {
        if (read == 0 && asked > 0 && _left > 0) throw new EndOfStreamException("The stream ended inside a frame.");

        _left -= read;
        return read;
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
