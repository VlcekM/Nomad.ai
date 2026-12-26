using System.Globalization;
using System.Text.RegularExpressions;

namespace Nomad.App.Markdown;

/// <summary>
/// A small, bounded data format for inline visuals. Images are limited to local PNGs or HTTPS PNG URLs.
/// </summary>
internal sealed partial record ReplyVisual(string Kind, string Title, string Highlight, string Subtitle, List<ReplyRow> Rows, Uri? Source)
{
    /// <summary>
    /// Full-size illustration or header thumbnail, loaded by the regular chat viewer.
    /// </summary>
    public string? Image { get; init; }

    /// <summary>
    /// Reject incomplete or ambiguous input so the original text remains available in a normal code block.
    /// </summary>
    public static ReplyVisual? Parse(string text)
    {
        if (text.Length > 12000) return null;

        var lines = text.Trim().Split('\n');
        if (lines.Length > 26) return null;

        var header = Fields(lines[0]);
        if (header.Length is < 2 or > 4 || header[1].Length == 0) return null;

        var kind = header[0].ToLowerInvariant();
        if (lines.Length == 1) return SingleLine(kind, header);

        if (kind is not ("card" or "list" or "chart" or "flow" or "exchange" or "branches")) return null;

        Uri? source = null;
        var rows = new List<ReplyRow>();
        for (var i = 1; i < lines.Length; i++)
        {
            var fields = Fields(lines[i]);
            if (fields.Length is < 2 or > 4 || fields[0].Length == 0 || fields[1].Length == 0) return null;

            if (kind == "card" && fields[0] == "link" && i == lines.Length - 1)
            {
                if (fields.Length != 2 || !Uri.TryCreate(fields[1], UriKind.Absolute, out source)) return null;
                if (source.Scheme != "https" || source.UserInfo.Length != 0 || source.Host.Length == 0) return null;

                continue;
            }

            var number = 0m;
            if (kind == "chart" && !decimal.TryParse(fields[1], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out number))
                return null;

            var image = fields.ElementAtOrDefault(3);
            if (image is not null && !IsPng(image)) return null;

            rows.Add(new ReplyRow(fields[0], fields[1], fields.ElementAtOrDefault(2), number, image));
        }

        if (kind == "branches" && rows.Count is < 4 or > 8) return null;
        if (rows.Count is < 1 or > 24 || (kind == "exchange" && rows.Count != 2)) return null;

        return new ReplyVisual(kind, header[1], header.ElementAtOrDefault(2) ?? "", header.ElementAtOrDefault(3) ?? "", rows, source);
    }

    /// <summary>
    /// A header takes a built-in icon or a PNG. A standalone illustration always needs a PNG.
    /// </summary>
    private static ReplyVisual? SingleLine(string kind, string[] fields)
    {
        if (fields.Length < 3 || kind is not ("header" or "image")) return null;

        var icon = fields[2];
        var builtIn = kind == "header" && icon is "gear" or "globe" or "branch" or "file";
        if (!builtIn && !IsPng(icon)) return null;

        return new ReplyVisual(kind, fields[1], builtIn ? icon : "", fields.ElementAtOrDefault(3) ?? "", [], null)
        {
            Image = builtIn ? null : icon,
        };
    }

    /// <summary>
    /// Accept local paths relative to the chat or absolute on disk, and HTTPS URLs with optional query strings.
    /// </summary>
    private static bool IsPng(string source)
    {
        if (Uri.TryCreate(source, UriKind.Absolute, out var uri) && !uri.IsFile)
            return uri.Scheme == "https" && uri.UserInfo.Length == 0 && uri.AbsolutePath.EndsWith(".png", StringComparison.OrdinalIgnoreCase);

        if (uri is { IsFile: true, Host.Length: > 0 }) return false;

        var path = Infrastructure.ImageHeader.LocalPath(source, null);
        return !path.Replace('\\', '/').StartsWith("//", StringComparison.Ordinal) && path.EndsWith(".png", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Preserve empty optional fields, including a subtitle without a highlight.
    /// </summary>
    private static string[] Fields(string line) => line.Split('|', StringSplitOptions.TrimEntries);

    /// <summary>
    /// Split a highlight line into colored spans written as <c>[color:text]</c>.
    /// Returns <see langword="null"/> when no valid span is present so plain highlights keep their default accent.
    /// </summary>
    public static List<ReplyHighlightSpan>? ParseHighlight(string text)
    {
        var matches = HighlightSpanRegex().Matches(text);
        if (matches.Count == 0) return null;

        var spans = new List<ReplyHighlightSpan>();
        var cursor = 0;
        foreach (Match match in matches)
        {
            if (match.Index > cursor)
                spans.Add(new ReplyHighlightSpan(text[cursor..match.Index], null));

            spans.Add(new ReplyHighlightSpan(match.Groups[2].Value, match.Groups[1].Value.ToLowerInvariant()));
            cursor = match.Index + match.Length;
        }

        if (cursor < text.Length)
            spans.Add(new ReplyHighlightSpan(text[cursor..], null));

        return spans;
    }

    /// <summary>
    /// Matches inline <c>[color:text]</c> spans for known palette colors.
    /// </summary>
    [GeneratedRegex(@"\[(blue|green|purple|orange|red|gray):([^\]\r\n]+)\]", RegexOptions.IgnoreCase)]
    private static partial Regex HighlightSpanRegex();
}

/// <summary>
/// A segment of header highlight text with an optional palette color name.
/// </summary>
internal sealed record ReplyHighlightSpan(string Text, string? Color);

/// <summary>
/// Plain text label and value, optional palette name, and a validated magnitude for bar charts.
/// </summary>
internal sealed record ReplyRow(string Label, string Value, string? Color, decimal Number, string? Image);
