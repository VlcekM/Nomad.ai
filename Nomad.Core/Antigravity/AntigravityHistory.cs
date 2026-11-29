using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nomad.Core.Agents;
using Nomad.Core.Codex;
using Nomad.Core.Sessions;

namespace Nomad.Core.Antigravity;

/// <summary>
/// Reconstructs a saved chat from the ACP session/load replay.
/// </summary>
public static class AntigravityHistory
{
    /// <summary>
    /// Reads a saved conversation without submitting a prompt.
    /// </summary>
    public static async Task<SessionHistory> LoadAsync(string id, string cwd)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var items = new List<HistoryItem>();
        var user = new StringBuilder();
        var images = new List<HistoryImage>();
        var turn = new AntigravityTurn(null, e => Append(items, e));
        await using var connection = new AcpConnection(AntigravityBackend.ExecutablePath, cwd, Receive, (_, _) => { });
        await connection.CallAsync("initialize", AntigravityBackend.InitializeParameters(), timeout.Token).ConfigureAwait(false);
        var result = await connection.CallAsync("session/load", new JsonObject
        {
            ["sessionId"] = id,
            ["cwd"] = cwd,
            ["mcpServers"] = new JsonArray(),
        }, timeout.Token).ConfigureAwait(false);

        FlushUser();
        turn.FinishBlock();
        MergeHookContext(items, AntigravityBackgroundWork.TranscriptPathFor(id));
        return new SessionHistory
        {
            SessionId = id,
            WorkingDirectory = cwd,
            Model = CodexJson.Str(AntigravityBackend.ModelOption(result), "currentValue"),
            Items = items,
        };

        Task Receive(JsonElement message)
        {
            var update = CodexJson.Obj(CodexJson.Obj(message, "params"), "update");
            switch (CodexJson.Str(update, "sessionUpdate"))
            {
                case "user_message_chunk":
                    turn.FinishBlock();
                    var content = CodexJson.Obj(update, "content");
                    user.Append(CodexJson.Str(content, "text"));
                    if (CodexJson.Str(content, "mimeType") is { } mime && CodexJson.Str(content, "data") is { } data)
                        images.Add(new HistoryImage(mime, data));
                    break;
                case "agent_message_chunk":
                case "agent_thought_chunk":
                case "tool_call":
                case "tool_call_update":
                    FlushUser();
                    turn.Update(update);
                    break;
            }

            return Task.CompletedTask;
        }

        void FlushUser()
        {
            if (user.Length == 0 && images.Count == 0) return;

            items.Add(new HistoryUserMessage(user.ToString()) { Images = images.ToArray() });
            user.Clear();
            images.Clear();
            turn = new AntigravityTurn(null, e => Append(items, e));
        }
    }

    /// <summary>
    /// Saves completed blocks and tool events from the replay in display order.
    /// </summary>
    private static void Append(List<HistoryItem> items, AgentEvent e)
    {
        var item = e switch
        {
            BlockCompletedEvent { Kind: AgentBlockKind.Text, Text: { } text } block => (HistoryItem)new HistoryAssistantText(block.MessageId, text),
            BlockCompletedEvent { Kind: AgentBlockKind.Thinking, Text: { } text } => new HistoryThinking(text),
            ToolCallEvent call => new HistoryToolCall(call.ToolUseId, call.Name, call.Input),
            ToolResultEvent result => new HistoryToolResult(result.ToolUseId, result.IsError, result.Text, result.Structured),
            _ => null,
        };
        if (item is not null) items.Add(item);
    }

    /// <summary>
    /// Inserts <see cref="HistoryHookContext"/> entries read from Antigravity's <c>transcript.jsonl</c> right after each matching
    /// user message, so reopened chats show the same folded hook context as live turns.
    /// </summary>
    internal static void MergeHookContext(List<HistoryItem> items, string? transcriptPath)
    {
        if (string.IsNullOrWhiteSpace(transcriptPath) || !File.Exists(transcriptPath)) return;

        var prompts = ReadPromptHooks(transcriptPath);
        if (prompts is null) return;

        InsertHookContext(items, prompts);
    }

    /// <summary>
    /// Reads a transcript's user prompts in order, each with the hook context added to it; null when the file can't be read.
    /// </summary>
    private static List<PromptHooks>? ReadPromptHooks(string transcriptPath)
    {
        var prompts = new List<PromptHooks>();
        var beforeFirstPrompt = new List<string>();

        try
        {
            using var stream = new FileStream(transcriptPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            while (reader.ReadLine() is { } line)
                ReadTranscriptLine(line, prompts, beforeFirstPrompt);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        return prompts;
    }

    /// <summary>
    /// Files one <c>transcript.jsonl</c> line under <paramref name="prompts"/>, skipping blank and malformed lines.
    /// </summary>
    private static void ReadTranscriptLine(string line, List<PromptHooks> prompts, List<string> beforeFirstPrompt)
    {
        if (string.IsNullOrWhiteSpace(line)) return;

        try
        {
            using var doc = JsonDocument.Parse(line);
            ReadTranscriptStep(doc.RootElement, prompts, beforeFirstPrompt);
        }
        catch (JsonException)
        {
        }
    }

    /// <summary>
    /// A user prompt starts a new entry, taking any hook context written before the first prompt; hook context joins the latest
    /// prompt.
    /// </summary>
    private static void ReadTranscriptStep(JsonElement step, List<PromptHooks> prompts, List<string> beforeFirstPrompt)
    {
        var type = CodexJson.Str(step, "type");
        var source = CodexJson.Str(step, "source");
        var content = CodexJson.Str(step, "content");
        if (string.IsNullOrEmpty(content)) return;

        if (type == "USER_INPUT" && source == "USER_EXPLICIT")
        {
            List<string> hooks = prompts.Count == 0 ? [.. beforeFirstPrompt] : [];
            prompts.Add(new PromptHooks(ExtractUserRequest(content), hooks));
            return;
        }

        var isSystemMessage = type == "SYSTEM_MESSAGE" || source == "SYSTEM";
        if (!isSystemMessage || !AntigravityBackgroundWork.TryExtractHookContext(content, out var hookText)) return;

        var target = prompts.Count > 0 ? prompts[^1].Hooks : beforeFirstPrompt;
        target.Add(hookText);
    }

    /// <summary>
    /// Inserts each prompt's hook context right after the next history user message with the same text, matching in order so
    /// repeated prompts pair up one by one; a prompt with no match is skipped.
    /// </summary>
    private static void InsertHookContext(List<HistoryItem> items, List<PromptHooks> prompts)
    {
        var searchFrom = 0;
        foreach (var prompt in prompts)
        {
            var matchIndex = FindUserMessage(items, prompt.UserText, searchFrom);
            if (matchIndex < 0) continue;

            items.InsertRange(matchIndex + 1, prompt.Hooks.Select(hook => new HistoryHookContext(hook)));
            searchFrom = matchIndex + 1 + prompt.Hooks.Count;
        }
    }

    /// <summary>
    /// Index of the first user message at or after <paramref name="start"/> whose trimmed text is <paramref name="text"/>, or -1.
    /// </summary>
    private static int FindUserMessage(List<HistoryItem> items, string text, int start)
    {
        for (var i = start; i < items.Count; i++)
        {
            if (items[i] is HistoryUserMessage user && string.Equals(user.Text.Trim(), text, StringComparison.Ordinal)) return i;
        }

        return -1;
    }

    /// <summary>
    /// The user's own words from a transcript <c>USER_INPUT</c> entry: the text inside <c>&lt;USER_REQUEST&gt;</c> when present
    /// (leaving out the metadata Antigravity appends), else the whole content, trimmed.
    /// </summary>
    private static string ExtractUserRequest(string content)
    {
        const string open = "<USER_REQUEST>";
        const string close = "</USER_REQUEST>";
        var start = content.IndexOf(open, StringComparison.Ordinal);
        if (start < 0) return content.Trim();

        var bodyStart = start + open.Length;
        var end = content.IndexOf(close, bodyStart, StringComparison.Ordinal);
        var body = end >= 0 ? content[bodyStart..end] : content[bodyStart..];
        return body.Trim();
    }

    /// <summary>
    /// A user prompt's text from <c>transcript.jsonl</c> and the hook context Antigravity added to it, in order.
    /// </summary>
    private sealed record PromptHooks(string UserText, List<string> Hooks);
}
