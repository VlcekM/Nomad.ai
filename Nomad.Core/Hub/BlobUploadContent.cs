using System.Net;
using System.Net.Http.Headers;
using Nomad.Hub.Contracts;

namespace Nomad.Core.Hub;

/// <summary>
/// One blob to send in a bulk upload: its frame, and the file whose bytes from <paramref name="Start"/> on (the frame's length of
/// them) are its content.
/// </summary>
public sealed record BlobUpload(UploadFrame Frame, string FullPath, long Start);

/// <summary>
/// A <c>POST /api/blobs/upload</c> body: each blob's frame header then its bytes, read from the files as they are sent.
/// </summary>
internal sealed class BlobUploadContent : HttpContent
{
    /// <summary>
    /// The blobs, in the order they are sent.
    /// </summary>
    private readonly IReadOnlyList<BlobUpload> _uploads;

    /// <summary>
    /// A body that sends these blobs in this order.
    /// </summary>
    public BlobUploadContent(IReadOnlyList<BlobUpload> uploads)
    {
        _uploads = uploads;
        Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
    }

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        foreach (var upload in _uploads)
        {
            await WriteAsync(upload, stream, cancellationToken).ConfigureAwait(false);
        }
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override bool TryComputeLength(out long length)
    {
        length = _uploads.Sum(u => BlobFrames.UploadHeaderLength + u.Frame.Length);
        return true;
    }

    /// <summary>
    /// Writes one frame. A file that shrank since it was hashed throws (<see cref="LimitedStream"/>), as the frame's length can't be kept.
    /// </summary>
    private static async Task WriteAsync(BlobUpload upload, Stream stream, CancellationToken ct)
    {
        await stream.WriteAsync(BlobFrames.UploadHeader(upload.Frame), ct).ConfigureAwait(false);

        var share = FileShare.ReadWrite | FileShare.Delete;
        await using var file = new FileStream(upload.FullPath, FileMode.Open, FileAccess.Read, share, 81920, useAsync: true);
        file.Position = upload.Start;
        var content = new LimitedStream(file, upload.Frame.Length);
        await content.CopyToAsync(stream, ct).ConfigureAwait(false);
    }
}
