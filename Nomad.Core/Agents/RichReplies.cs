namespace Nomad.Core.Agents;

/// <summary>
/// Optional desktop response format shared by the agent backends.
/// </summary>
internal static class RichReplies
{
    /// <summary>
    /// A readable text fallback keeps the same replies useful on clients without the desktop renderer.
    /// </summary>
    private const string Guide = """
        When a visual helps explain an answer, use a top-level Markdown code fence named nomad, like this:
        ```nomad
        card | Build machine | €73/month | Before tax
        CPU | 8 cores
        RAM | 32 GB
        ```
        First line: type | title | optional highlight | optional subtitle. Then 1-24 rows: label | value | optional color.
        Types: card (specs), list (colored items), stats (1-8 KPI tiles; use "value · note" for subtext),
        checks (status rows; 3rd field: pass, warn, fail, skip or info),
        chart (horizontal bars, signed decimals allowed, same unit in title),
        stack (part-of-whole proportion bar, nonnegative decimals),
        line (2-24 ordered points, trend line with area fill),
        compare (paired before/after bars: label | before | after | optional color),
        flow (steps with details, top to bottom), branches (first row splits into 2-6 parallel rows that rejoin at the last row),
        exchange (exactly two rows, each value labels the arrow to the other node).
        For a compact illustrated section header use a single line: header | title | gear, globe, branch or file | short subtitle.
        To show a PNG, use a single line: image | title | path.png | optional caption. A PNG can also replace a header icon
        or be the fourth field on a data row: label | value | color | path.png. Use existing local files (absolute or relative
        to this chat folder) or known HTTPS PNG URLs. Never guess image paths.
        Colors: blue, green, purple, orange, red, gray. Plain text only, no pipes inside fields.
        A highlight can mix colors with [color:text], e.g. [red:17.0] to [green:7.0 ms].
        A card can end with "link | https://..." for a relevant source. Never invent data, URLs or verification claims.
        """;

    /// <summary>
    /// Preserve existing workspace instructions and leave non-desktop sessions alone.
    /// </summary>
    public static string Append(string instructions, bool enabled)
    {
        if (!enabled) return instructions;

        return instructions.Length == 0 ? Guide : instructions + "\n\n" + Guide;
    }
}
