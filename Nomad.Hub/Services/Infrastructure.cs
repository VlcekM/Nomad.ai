using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Nomad.Hub.Contracts;
using Nomad.Hub.Data;

namespace Nomad.Hub.Services;

public sealed class HubOptions
{
    /// <summary>
    /// Where <c>hub.db</c>, <c>blobs/</c> and <c>backup/</c> live (the Docker volume).
    /// </summary>
    public string DataPath { get; set; } = "/data";

    /// <summary>
    /// Phase 2's live relay; off, other PCs see snapshots only.
    /// </summary>
    public bool RelayEnabled { get; set; } = true;

    /// <summary>
    /// How many versions of each session the hub keeps (their blobs with them).
    /// </summary>
    public int KeepVersions { get; set; } = 1;

    /// <summary>
    /// Nightly database snapshots kept in <c>backup/</c>.
    /// </summary>
    public int KeepBackups { get; set; } = 7;
}

public static class Secrets
{
    public static string NewToken(int bytes = 32) =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(bytes)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static string Hash(string secret) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));
}

/// <summary>
/// The hub is one process on one SQLite file: writes go one at a time through this gate, which also numbers them
/// for the change feed and tells connected PCs once they are saved.
/// </summary>
public sealed class ChangeLog(IHubContext<NomadHub> hub)
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<T> WriteAsync<T>(HubDb db, Func<Func<Task<long>>, Task<T>> work, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        long? moved = null;
        T result;
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            Counter? counter = null;
            result = await work(async () =>
            {
                counter ??= await db.Counters.SingleAsync(c => c.Name == Counter.Seq, ct);
                counter.Value++;
                return counter.Value;
            });
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            moved = counter?.Value;
        }
        finally
        {
            _gate.Release();
        }

        if (moved is { } seq)
        {
            await hub.Clients.All.SendAsync(HubNames.Changed, seq, CancellationToken.None);
        }

        return result;
    }

    public static async Task<long> CurrentAsync(HubDb db, CancellationToken ct = default) =>
        (await db.Counters.AsNoTracking().SingleAsync(c => c.Name == Counter.Seq, ct)).Value;
}

/// <summary>Which devices have a live connection, and how many.</summary>
public sealed class Presence
{
    private readonly ConcurrentDictionary<Guid, int> _connections = new();

    public void Connected(Guid device) => _connections.AddOrUpdate(device, 1, (_, n) => n + 1);

    public void Disconnected(Guid device) => _connections.AddOrUpdate(device, 0, (_, n) => Math.Max(0, n - 1));

    public bool IsOnline(Guid device) => _connections.TryGetValue(device, out var n) && n > 0;
}

/// <summary>
/// Content-addressed files under <c>blobs/ab/</c>, named by their SHA-256. Compressible files are stored with a
/// <c>.z</c> suffix (12-byte <c>NMZ1</c> + uncompressed length header followed by gzip bytes); small or incompressible
/// files stay raw.
/// </summary>
public sealed class BlobStore
{
    #region Fields

    /// <summary>
    /// Suffix appended to compressed blob files on disk.
    /// </summary>
    private const string CompressedSuffix = ".z";

    /// <summary>
    /// Magic prefix identifying a compressed blob header.
    /// </summary>
    private static readonly byte[] Magic = "NMZ1"u8.ToArray();

    /// <summary>
    /// Byte length of the compressed blob header (4-byte magic + 8-byte uncompressed length).
    /// </summary>
    private const int HeaderLength = 12;

    /// <summary>
    /// Minimum uncompressed size required before a blob is stored compressed.
    /// </summary>
    private const long MinCompressBytes = 1024;

    /// <summary>
    /// Root directory containing sharded blob folders.
    /// </summary>
    private readonly string _root;

    /// <summary>
    /// Raw blob hashes already found to be incompressible in this process, so hourly sweeps skip them.
    /// </summary>
    private readonly ConcurrentDictionary<string, byte> _incompressible = new(StringComparer.Ordinal);

    #endregion

    #region Lookup

    /// <summary>
    /// Initializes the store under <c>blobs/</c> inside <see cref="HubOptions.DataPath"/>.
    /// </summary>
    public BlobStore(HubOptions options)
    {
        _root = Path.Combine(options.DataPath, "blobs");
        Directory.CreateDirectory(_root);
    }

    /// <summary>
    /// Whether <paramref name="hash"/> is a 64-character lowercase SHA-256 hex digest.
    /// </summary>
    public static bool IsHash(string hash) => hash.Length == 64 && hash.All(char.IsAsciiHexDigitLower);

    /// <summary>
    /// Disk path of an uncompressed blob.
    /// </summary>
    public string PathOf(string hash) => Path.Combine(_root, hash[..2], hash);

    /// <summary>
    /// Disk path of a compressed blob.
    /// </summary>
    private string CompressedPathOf(string hash) => Path.Combine(_root, hash[..2], hash + CompressedSuffix);

    /// <summary>
    /// Whether a blob with <paramref name="hash"/> is stored (compressed or raw).
    /// </summary>
    public bool Exists(string hash) =>
        IsHash(hash) && (File.Exists(CompressedPathOf(hash)) || File.Exists(PathOf(hash)));

    /// <summary>
    /// Uncompressed byte length of the blob, or null when it does not exist.
    /// </summary>
    public long? LengthOf(string hash)
    {
        if (!IsHash(hash)) return null;

        if (TryReadCompressedLength(CompressedPathOf(hash), out var length)) return length;

        try
        {
            var info = new FileInfo(PathOf(hash));
            return info.Exists ? info.Length : null;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>
    /// Opens a blob for sequential reading of its uncompressed bytes, with its exact uncompressed length.
    /// </summary>
    public (Stream Stream, long Length)? OpenRead(string hash)
    {
        if (!IsHash(hash)) return null;

        if (TryOpenCompressed(CompressedPathOf(hash)) is { } compressed) return compressed;

        try
        {
            var file = new FileStream(PathOf(hash), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 81920, useAsync: true);
            return (file, file.Length);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>
    /// Reads the uncompressed length from a compressed blob header.
    /// </summary>
    private static bool TryReadCompressedLength(string path, out long length)
    {
        length = 0;
        if (!File.Exists(path)) return false;

        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return TryReadHeader(file, out length);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or IOException)
        {
            return false;
        }
    }

    /// <summary>
    /// Opens a compressed blob and wraps it in a decompressing stream positioned after the header.
    /// </summary>
    private static (Stream Stream, long Length)? TryOpenCompressed(string path)
    {
        if (!File.Exists(path)) return null;

        FileStream? file = null;
        try
        {
            file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 81920, useAsync: true);
            if (!TryReadHeader(file, out var length))
            {
                file.Dispose();
                return null;
            }

            return (new GZipStream(file, CompressionMode.Decompress, leaveOpen: false), length);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            file?.Dispose();
            return null;
        }
        catch
        {
            file?.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Reads and validates the 12-byte compressed blob header.
    /// </summary>
    private static bool TryReadHeader(Stream stream, out long length)
    {
        length = 0;
        Span<byte> header = stackalloc byte[HeaderLength];
        if (stream.ReadAtLeast(header, HeaderLength, throwOnEndOfStream: false) < HeaderLength) return false;
        if (!header[..Magic.Length].SequenceEqual(Magic)) return false;

        length = BinaryPrimitives.ReadInt64LittleEndian(header[Magic.Length..]);
        return length >= 0;
    }

    /// <summary>
    /// Writes the 12-byte compressed blob header at the start of <paramref name="stream"/>.
    /// </summary>
    private static void WriteHeader(Stream stream, long uncompressedLength)
    {
        Span<byte> header = stackalloc byte[HeaderLength];
        Magic.CopyTo(header);
        BinaryPrimitives.WriteInt64LittleEndian(header[Magic.Length..], uncompressedLength);
        stream.Position = 0;
        stream.Write(header);
    }

    #endregion

    #region Write

    /// <summary>
    /// Stores <paramref name="content"/>, appended to the first <paramref name="baseLength"/> bytes of
    /// <paramref name="baseHash"/> when given, and keeps it only if the result hashes to <paramref name="hash"/>.
    /// </summary>
    public async Task<bool> WriteAsync(string hash, Stream content, string? baseHash, long baseLength, CancellationToken ct)
    {
        if (!IsHash(hash)) return false;
        if (Exists(hash)) return true;

        var tempZ = Path.Combine(_root, $".upload-{Guid.NewGuid():N}{CompressedSuffix}");
        string? tempRaw = null;
        try
        {
            var result = await WriteCompressedTempAsync(tempZ, hash, content, baseHash, baseLength, ct);
            if (!result.Valid) return false;

            if (ShouldKeepCompressed(result.UncompressedLength, result.CompressedLength))
            {
                MoveIntoPlace(tempZ, CompressedPathOf(hash));
                return true;
            }

            tempRaw = Path.Combine(_root, $".upload-{Guid.NewGuid():N}");
            await DecompressToFileAsync(tempZ, tempRaw, ct);
            MoveIntoPlace(tempRaw, PathOf(hash));
            return true;
        }
        finally
        {
            DeleteIfExists(tempZ);
            if (tempRaw is not null) DeleteIfExists(tempRaw);
        }
    }

    /// <summary>
    /// Streams the base prefix and incoming content into a temporary compressed file while hashing the raw bytes.
    /// </summary>
    private async Task<(bool Valid, long UncompressedLength, long CompressedLength)> WriteCompressedTempAsync(
        string tempZ, string expectedHash, Stream content, string? baseHash, long baseLength, CancellationToken ct)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long totalLength = 0;

        await using (var file = new FileStream(tempZ, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, useAsync: true))
        {
            // Reserve space for the 12-byte header written once the uncompressed length is known.
            file.Position = HeaderLength;
            var buffer = new byte[81920];

            await using (var gzip = new GZipStream(file, CompressionLevel.Optimal, leaveOpen: true))
            {
                if (baseHash is not null)
                {
                    if (OpenRead(baseHash) is not { } baseBlob || baseLength < 0 || baseLength > baseBlob.Length) return (false, 0, 0);

                    await using var source = baseBlob.Stream;
                    var copied = await CopyPrefixAsync(source, gzip, sha, buffer, baseLength, ct);
                    if (!copied) return (false, 0, 0);

                    totalLength += baseLength;
                }

                int read;
                while ((read = await content.ReadAsync(buffer, ct)) > 0)
                {
                    sha.AppendData(buffer, 0, read);
                    await gzip.WriteAsync(buffer.AsMemory(0, read), ct);
                    totalLength += read;
                }
            }

            if (Convert.ToHexStringLower(sha.GetHashAndReset()) != expectedHash) return (false, 0, 0);

            WriteHeader(file, totalLength);
            await file.FlushAsync(ct);
            return (true, totalLength, file.Length);
        }
    }

    /// <summary>
    /// Copies exactly <paramref name="length"/> bytes from <paramref name="source"/> into <paramref name="target"/> and <paramref name="sha"/>.
    /// </summary>
    private static async Task<bool> CopyPrefixAsync(Stream source, Stream target, IncrementalHash sha, byte[] buffer, long length, CancellationToken ct)
    {
        var left = length;
        while (left > 0)
        {
            var read = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, left)), ct);
            if (read == 0) return false;

            sha.AppendData(buffer, 0, read);
            await target.WriteAsync(buffer.AsMemory(0, read), ct);
            left -= read;
        }

        return true;
    }

    /// <summary>
    /// Decompresses a temporary compressed blob into a raw file when compression did not save enough space.
    /// </summary>
    private static async Task DecompressToFileAsync(string tempZ, string tempRaw, CancellationToken ct)
    {
        await using var source = new FileStream(tempZ, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        source.Position = HeaderLength;
        await using var gzip = new GZipStream(source, CompressionMode.Decompress, leaveOpen: false);
        await using var target = new FileStream(tempRaw, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        await gzip.CopyToAsync(target, ct);
    }

    /// <summary>
    /// Whether storing a blob compressed saves at least 10% over its raw length.
    /// </summary>
    private static bool ShouldKeepCompressed(long uncompressedLength, long compressedLength) =>
        uncompressedLength >= MinCompressBytes && compressedLength * 10 < uncompressedLength * 9;

    /// <summary>
    /// Creates the target shard directory and atomically moves a staged blob into place.
    /// </summary>
    private static void MoveIntoPlace(string tempPath, string targetPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
        File.Move(tempPath, targetPath, overwrite: true);
    }

    #endregion

    #region Maintenance

    /// <summary>
    /// Every stored hash with its newest last-write time (for the sweep).
    /// </summary>
    public IEnumerable<(string Hash, DateTime WrittenUtc)> All()
    {
        var seen = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        foreach (var path in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
        {
            if (!TryParseFileName(Path.GetFileName(path), out var hash, out _)) continue;

            var written = File.GetLastWriteTimeUtc(path);
            if (!seen.TryGetValue(hash, out var existing) || written > existing)
            {
                seen[hash] = written;
            }
        }

        return seen.Select(kv => (kv.Key, kv.Value));
    }

    /// <summary>
    /// Every stored hash with its on-disk byte length (for storage accounting).
    /// </summary>
    public IEnumerable<(string Hash, long Length)> AllSizes()
    {
        var sizes = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var path in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
        {
            if (!TryParseFileName(Path.GetFileName(path), out var hash, out _)) continue;

            try
            {
                var length = new FileInfo(path).Length;
                sizes[hash] = sizes.GetValueOrDefault(hash) + length;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
            }
        }

        return sizes.Select(kv => (kv.Key, kv.Value));
    }

    /// <summary>
    /// Deletes a blob (compressed, raw, or both).
    /// </summary>
    public void Delete(string hash)
    {
        if (!IsHash(hash)) return;

        _incompressible.TryRemove(hash, out _);
        DeleteIfExists(CompressedPathOf(hash));
        DeleteIfExists(PathOf(hash));
    }

    /// <summary>
    /// Compresses legacy uncompressed blobs in place and removes stale upload/compression temp files.
    /// </summary>
    public async Task<(int Compressed, long BytesSaved)> CompressExistingAsync(CancellationToken ct)
    {
        SweepTempFiles(DateTime.UtcNow.AddHours(-1));

        var compressed = 0;
        long saved = 0;

        foreach (var path in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories).ToList())
        {
            ct.ThrowIfCancellationRequested();
            if (!TryParseFileName(Path.GetFileName(path), out var hash, out var isCompressed) || isCompressed) continue;

            var delta = await TryCompressRawAsync(hash, path, ct);
            if (delta > 0)
            {
                compressed++;
                saved += delta;
            }
        }

        return (compressed, saved);
    }

    /// <summary>
    /// Compresses one legacy raw blob into a <c>.z</c> file if doing so saves at least 10%.
    /// </summary>
    private async Task<long> TryCompressRawAsync(string hash, string rawPath, CancellationToken ct)
    {
        var zPath = CompressedPathOf(hash);
        if (File.Exists(zPath))
        {
            TryDeleteBusy(rawPath);
            return 0;
        }

        if (_incompressible.ContainsKey(hash)) return 0;

        FileInfo info;
        try
        {
            info = new FileInfo(rawPath);
            if (!info.Exists || info.Length < MinCompressBytes) return 0;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return 0;
        }

        var rawLength = info.Length;
        var writtenUtc = info.LastWriteTimeUtc;
        var tempZ = Path.Combine(_root, $".compress-{Guid.NewGuid():N}{CompressedSuffix}");
        try
        {
            await using var source = new FileStream(rawPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 81920, useAsync: true);
            var head = new byte[16];
            var headRead = await source.ReadAsync(head, ct);
            if (LooksIncompressible(head.AsSpan(0, headRead)))
            {
                _incompressible[hash] = 0;
                return 0;
            }

            long compressedLength;
            await using (var target = new FileStream(tempZ, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, useAsync: true))
            {
                target.Position = HeaderLength;
                await using (var gzip = new GZipStream(target, CompressionLevel.Optimal, leaveOpen: true))
                {
                    if (headRead > 0) await gzip.WriteAsync(head.AsMemory(0, headRead), ct);

                    await source.CopyToAsync(gzip, ct);
                }

                WriteHeader(target, rawLength);
                await target.FlushAsync(ct);
                compressedLength = target.Length;
            }

            if (!ShouldKeepCompressed(rawLength, compressedLength))
            {
                _incompressible[hash] = 0;
                return 0;
            }

            File.SetLastWriteTimeUtc(tempZ, writtenUtc);
            MoveIntoPlace(tempZ, zPath);
            TryDeleteBusy(rawPath);
            return rawLength - compressedLength;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or IOException or UnauthorizedAccessException)
        {
            return 0;
        }
        finally
        {
            DeleteIfExists(tempZ);
        }
    }

    /// <summary>
    /// Removes abandoned staging files in the blob root older than <paramref name="cutoffUtc"/>.
    /// </summary>
    private void SweepTempFiles(DateTime cutoffUtc)
    {
        foreach (var path in Directory.EnumerateFiles(_root, ".*", SearchOption.TopDirectoryOnly))
        {
            var name = Path.GetFileName(path);
            if (!name.StartsWith(".upload-", StringComparison.Ordinal) && !name.StartsWith(".compress-", StringComparison.Ordinal)) continue;

            if (File.GetLastWriteTimeUtc(path) < cutoffUtc) TryDeleteBusy(path);
        }
    }

    /// <summary>
    /// Parses a blob filename into its SHA-256 hash and whether it uses compressed storage.
    /// </summary>
    private static bool TryParseFileName(string fileName, out string hash, out bool compressed)
    {
        if (fileName.EndsWith(CompressedSuffix, StringComparison.Ordinal) && fileName.Length == 64 + CompressedSuffix.Length)
        {
            var stem = fileName[..64];
            if (IsHash(stem))
            {
                hash = stem;
                compressed = true;
                return true;
            }
        }

        if (IsHash(fileName))
        {
            hash = fileName;
            compressed = false;
            return true;
        }

        hash = "";
        compressed = false;
        return false;
    }

    /// <summary>
    /// Detects already-compressed media or archive formats from their leading magic bytes.
    /// </summary>
    private static bool LooksIncompressible(ReadOnlySpan<byte> head)
    {
        if (head.Length >= 8 && head[..8].SequenceEqual((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A])) return true;
        if (head.Length >= 3 && head[0] == 0xFF && head[1] == 0xD8 && head[2] == 0xFF) return true;
        if (head.Length >= 4 && head[..4].SequenceEqual("GIF8"u8)) return true;
        if (head.Length >= 12 && head[..4].SequenceEqual("RIFF"u8) && head[8..12].SequenceEqual("WEBP"u8)) return true;
        if (head.Length >= 2 && head[0] == 0x1F && head[1] == 0x8B) return true;
        if (head.Length >= 4 && head[0] == 0x28 && head[1] == 0xB5 && head[2] == 0x2F && head[3] == 0xFD) return true;
        if (head.Length >= 4 && head[0] == 0x50 && head[1] == 0x4B && head[2] == 0x03 && head[3] == 0x04) return true;
        if (head.Length >= 8 && head[4..8].SequenceEqual("ftyp"u8)) return true;

        return false;
    }

    /// <summary>
    /// Deletes a file when it exists.
    /// </summary>
    private static void DeleteIfExists(string path)
    {
        if (File.Exists(path)) File.Delete(path);
    }

    /// <summary>
    /// Deletes a file, ignoring locks so an active reader can finish and the next sweep cleans it up.
    /// </summary>
    private static void TryDeleteBusy(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    #endregion
}
