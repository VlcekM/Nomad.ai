using System.Text;
using System.Text.Json;

namespace Nomad.Core.Antigravity;

/// <summary>
/// How full an Antigravity chat's context is, read from its <c>transcript.jsonl</c>: every model reply there records the tokens it
/// read (<c>input_tokens</c> new, <c>cache_read_tokens</c> reused), and their sum on the latest reply is the context in use. A
/// compaction is a <c>CHECKPOINT</c> row, whose counts are still the size before it; the size after shows only on the next reply.
/// </summary>
public static class AntigravityContext
{
    /// <summary>
    /// How much of the file's end is read: far more than the last few rows ever take.
    /// </summary>
    private const int TailBytes = 512 * 1024;

    /// <summary>
    /// The context in use after the transcript's latest reply, or <c>Compacted</c> when a compaction came after it (its new size
    /// is not known yet); null when the file can't be read or has no reply yet.
    /// </summary>
    public static (long Tokens, bool Compacted)? Read(string? transcriptPath)
    {
        if (string.IsNullOrEmpty(transcriptPath)) return null;

        return ReadTail(transcriptPath) is { } tail ? Parse(tail) : null;
    }

    /// <summary>
    /// The same reading over transcript lines already in hand.
    /// </summary>
    public static (long Tokens, bool Compacted)? Parse(string lines)
    {
        foreach (var line in lines.Split('\n').Reverse())
        {
            if (ParseRow(line.Trim()) is { } reading) return reading;
        }

        return null;
    }

    /// <summary>
    /// The file's last <see cref="TailBytes"/>, from the first whole line in them; null when it can't be read.
    /// </summary>
    private static string? ReadTail(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var start = Math.Max(0, stream.Length - TailBytes);
            stream.Seek(start, SeekOrigin.Begin);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var tail = reader.ReadToEnd();

            return start > 0 && tail.IndexOf('\n') is var cut and >= 0 ? tail[(cut + 1)..] : tail;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// One transcript row's reading: a compaction, or a reply with its tokens; null for any other row.
    /// </summary>
    private static (long Tokens, bool Compacted)? ParseRow(string text)
    {
        var mayCount = text.Contains("\"PLANNER_RESPONSE\"", StringComparison.Ordinal)
                       || text.Contains("\"CHECKPOINT\"", StringComparison.Ordinal);
        if (!mayCount) return null;

        try
        {
            using var doc = JsonDocument.Parse(text);
            var row = doc.RootElement;
            var type = row.TryGetProperty("type", out var t) ? t.GetString() : null;
            if (type == "CHECKPOINT") return (0, true);
            if (type != "PLANNER_RESPONSE") return null;

            var tokens = Number(row, "input_tokens") + Number(row, "cache_read_tokens");
            return tokens > 0 ? (tokens, false) : null;
        }
        catch (JsonException)
        {
            // A line still being written: the one before it says the same.
            return null;
        }
    }

    /// <summary>
    /// A token count, written as a number or a string; 0 when missing.
    /// </summary>
    private static long Number(JsonElement row, string name) =>
        !row.TryGetProperty(name, out var value) ? 0
        : value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var n) ? n
        : value.ValueKind == JsonValueKind.String && long.TryParse(value.GetString(), out var s) ? s
        : 0;
}
