using System.Globalization;

namespace Nomad.App.Markdown;

/// <summary>
/// A small, bounded data format for inline visuals. No markup, executable content or automatic resource loads.
/// </summary>
internal sealed record ReplyVisual(string Kind, string Title, string Highlight, string Subtitle, List<ReplyRow> Rows, Uri? Source)
{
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
        if (kind == "header" && lines.Length == 1 && header.Length == 4 && header[2] is "gear" or "globe" or "branch" or "file")
            return new ReplyVisual(kind, header[1], header[2], header[3], [], null);

        if (kind is not ("card" or "list" or "chart" or "flow" or "exchange" or "branches")) return null;

        Uri? source = null;
        var rows = new List<ReplyRow>();
        for (var i = 1; i < lines.Length; i++)
        {
            var fields = Fields(lines[i]);
            if (fields.Length is < 2 or > 3 || fields[0].Length == 0 || fields[1].Length == 0) return null;

            if (kind == "card" && fields[0] == "link" && i == lines.Length - 1)
            {
                if (fields.Length != 2 || !Uri.TryCreate(fields[1], UriKind.Absolute, out source)) return null;
                if (source.Scheme != "https" || source.UserInfo.Length != 0 || source.Host.Length == 0) return null;

                continue;
            }

            var number = 0m;
            if (kind == "chart" && !decimal.TryParse(fields[1], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out number))
                return null;

            rows.Add(new ReplyRow(fields[0], fields[1], fields.ElementAtOrDefault(2), number));
        }

        if (kind == "branches" && rows.Count is < 4 or > 8) return null;
        if (rows.Count is < 1 or > 24 || (kind == "exchange" && rows.Count != 2)) return null;

        return new ReplyVisual(kind, header[1], header.ElementAtOrDefault(2) ?? "", header.ElementAtOrDefault(3) ?? "", rows, source);
    }

    /// <summary>
    /// Preserve empty optional fields, including a subtitle without a highlight.
    /// </summary>
    private static string[] Fields(string line) => line.Split('|', StringSplitOptions.TrimEntries);
}

/// <summary>
/// Plain text label and value, optional palette name, and a validated magnitude for bar charts.
/// </summary>
internal sealed record ReplyRow(string Label, string Value, string? Color, decimal Number);
