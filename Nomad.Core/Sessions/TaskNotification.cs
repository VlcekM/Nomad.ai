using System.Text.RegularExpressions;

namespace Nomad.Core.Sessions;

/// <summary>
/// The CLI tells Claude a background task (a subagent, a background command) ended with a
/// <c>&lt;task-notification&gt;</c> message in the user's place. It is not a prompt: the transcript shows its
/// summary as a notice instead of a bubble.
/// </summary>
public static partial class TaskNotification
{
    public static bool TryParse(string? text, out string summary)
    {
        summary = "";
        if (text is null || !text.TrimStart().StartsWith("<task-notification>", StringComparison.Ordinal))
        {
            return false;
        }

        var match = SummaryTag().Match(text);
        summary = match.Success ? match.Groups[1].Value.Trim() : "Background task finished";
        return true;
    }

    /// <summary>The tool-use id of the task it reports on (a background subagent's Agent call), if given.</summary>
    public static string? ToolUseId(string text) => ToolUseIdTag().Match(text) is { Success: true } m ? m.Groups[1].Value.Trim() : null;

    /// <summary>The task's own id ("b1x2…" for a background command), if given.</summary>
    public static string? TaskId(string text) => TaskIdTag().Match(text) is { Success: true } m ? m.Groups[1].Value.Trim() : null;

    /// <summary>"completed", "failed", "killed": how it ended, lower-case; null when not given.</summary>
    public static string? Status(string text) => StatusTag().Match(text) is { Success: true } m ? m.Groups[1].Value.Trim().ToLowerInvariant() : null;

    /// <summary>The task id a background command or Monitor call returned ("Command running in background with ID: b1x2…", "Monitor started (task b1x2…, …)").</summary>
    public static string? LaunchedTaskId(string result) => LaunchedId().Match(result) is { Success: true } m
        ? (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value)
        : null;

    /// <summary>
    /// True for a live Monitor event delivered while the watch is still armed (no <c>&lt;status&gt;</c> tag and not an expiry notice).
    /// </summary>
    public static bool IsInterimMonitorEvent(string? text)
    {
        if (text is null || !TryParse(text, out var summary) || Status(text) is not null
            || !summary.StartsWith("Monitor event:", StringComparison.Ordinal))
        {
            return false;
        }

        var ev = EventTag().Match(text);
        return !ev.Success || !ev.Groups[1].Value.TrimStart().StartsWith("[Monitor expired", StringComparison.OrdinalIgnoreCase);
    }

    [GeneratedRegex(@"<task-id>(.*?)</task-id>", RegexOptions.Singleline)]
    private static partial Regex TaskIdTag();

    [GeneratedRegex(@"<status>(.*?)</status>", RegexOptions.Singleline)]
    private static partial Regex StatusTag();

    [GeneratedRegex(@"<event>(.*?)</event>", RegexOptions.Singleline)]
    private static partial Regex EventTag();

    // "Command running in background with ID: …", "Command was manually backgrounded by user with ID: …", or "Monitor started (task …)".
    [GeneratedRegex(@"(?:in background|backgrounded by user) with ID:\s*([\w-]+)|Monitor started \(task\s+([\w-]+)", RegexOptions.IgnoreCase)]
    private static partial Regex LaunchedId();

    [GeneratedRegex(@"<summary>(.*?)</summary>", RegexOptions.Singleline)]
    private static partial Regex SummaryTag();

    [GeneratedRegex(@"<tool-use-id>(.*?)</tool-use-id>", RegexOptions.Singleline)]
    private static partial Regex ToolUseIdTag();
}
