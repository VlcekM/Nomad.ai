using System.Text;

namespace Nomad.Core.Files;

/// <summary>How a sent file can be shown inside Nomad without leaving the app or downloading it first.</summary>
public enum FilePreviewKind
{
    /// <summary>Not previewable inside Nomad (binary archives, documents, media, packages).</summary>
    None,

    /// <summary>A raster image Nomad can decode and show full-screen.</summary>
    Image,

    /// <summary>A Markdown document rendered natively with Nomad's Markdown viewer.</summary>
    Markdown,

    /// <summary>Plain text, structured data, or source code shown in a monospaced reader.</summary>
    Text,
}

/// <summary>
/// Shared classification and safe decoding for Nomad's built-in file viewer across desktop, mobile, and browser.
/// </summary>
public static class FilePreview
{
    /// <summary>Largest text or Markdown file loaded into the in-app reader (512 KB).</summary>
    public const long MaxTextBytes = 512L * 1024;

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp",
    };

    private static readonly HashSet<string> MarkdownExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".md", ".markdown",
    };

    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".log", ".json", ".jsonl", ".csv", ".tsv", ".xml", ".yaml", ".yml",
        ".toml", ".ini", ".cfg", ".conf", ".env", ".gitignore", ".gitattributes", ".editorconfig",
        ".cs", ".csproj", ".sln", ".slnx", ".axaml", ".xaml", ".fs", ".vb",
        ".py", ".pyw", ".js", ".mjs", ".cjs", ".ts", ".tsx", ".jsx",
        ".html", ".htm", ".css", ".scss", ".less", ".sql",
        ".sh", ".bash", ".zsh", ".ps1", ".psm1", ".bat", ".cmd",
        ".c", ".h", ".cpp", ".hpp", ".cc", ".rs", ".go", ".java", ".kt", ".rb", ".php", ".swift", ".lua", ".r",
        ".tex", ".diff", ".patch", ".props", ".targets", ".config", ".svg",
    };

    private static readonly HashSet<string> KnownTextNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "README", "LICENSE", "CHANGELOG", "Makefile", "Dockerfile",
    };

    /// <summary>Returns how <paramref name="name"/> should be previewed inside Nomad, or <see cref="FilePreviewKind.None"/>.</summary>
    public static FilePreviewKind KindOf(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return FilePreviewKind.None;
        }

        var ext = Path.GetExtension(name);
        if (ext.Length == 0)
        {
            return KnownTextNames.Contains(Path.GetFileName(name)) ? FilePreviewKind.Text : FilePreviewKind.None;
        }

        if (ImageExtensions.Contains(ext))
        {
            return FilePreviewKind.Image;
        }

        if (MarkdownExtensions.Contains(ext))
        {
            return FilePreviewKind.Markdown;
        }

        return TextExtensions.Contains(ext) ? FilePreviewKind.Text : FilePreviewKind.None;
    }

    /// <summary>
    /// Decodes UTF-8 or BOM-marked UTF-16 text from <paramref name="bytes"/> if it fits within <see cref="MaxTextBytes"/> and
    /// does not appear to be binary.
    /// </summary>
    public static bool TryDecodeText(ReadOnlySpan<byte> bytes, out string text)
    {
        text = "";
        if (bytes.Length > MaxTextBytes)
        {
            return false;
        }

        // PowerShell 5.1 Out-File / redirection writes UTF-16 LE with BOM.
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            if ((bytes.Length - 2) % 2 != 0)
            {
                return false;
            }

            text = Encoding.Unicode.GetString(bytes[2..]);
            return text.IndexOf('\0') < 0;
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            if ((bytes.Length - 2) % 2 != 0)
            {
                return false;
            }

            text = Encoding.BigEndianUnicode.GetString(bytes[2..]);
            return text.IndexOf('\0') < 0;
        }

        if (bytes.IndexOf((byte)0) >= 0)
        {
            return false;
        }

        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            bytes = bytes[3..];
        }

        text = Encoding.UTF8.GetString(bytes);
        return true;
    }

    /// <summary>
    /// Reads a local text or Markdown file into memory for desktop preview, enforcing <see cref="MaxTextBytes"/> and binary checks.
    /// </summary>
    public static bool TryReadTextFile(string path, out string text, out string? error)
    {
        text = "";
        error = null;

        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                error = "The file is no longer on disk.";
                return false;
            }

            if (info.Length > MaxTextBytes)
            {
                error = $"This file is larger than {MaxTextBytes / 1024} KB. Open it in the default app instead.";
                return false;
            }

            var limit = (int)MaxTextBytes + 1;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var copy = new MemoryStream((int)Math.Min(info.Length, MaxTextBytes));
            var buffer = new byte[16384];
            int read;
            while ((read = stream.Read(buffer, 0, Math.Min(buffer.Length, limit - (int)copy.Length))) > 0)
            {
                copy.Write(buffer, 0, read);
                if (copy.Length > MaxTextBytes)
                {
                    error = $"This file is larger than {MaxTextBytes / 1024} KB. Open it in the default app instead.";
                    return false;
                }
            }

            if (!TryDecodeText(copy.GetBuffer().AsSpan(0, (int)copy.Length), out text))
            {
                error = "This file doesn't look like plain text. Open it in the default app instead.";
                return false;
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = "Couldn't read the file: " + ex.Message;
            return false;
        }
    }
}
