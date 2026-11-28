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
    /// Inserts <see cref="HistoryHookContext"/> entries read from Antigravity's <c>transcript.jsonl</c> right after each
    /// matching user message, so reopened chats show the same folded hook context as live turns.
    /// </summary>
    internal static void MergeHookContext(List<HistoryItem> items, string? transcriptPath)
    {
        if (string.IsNullOrWhiteSpace(transcriptPath) || !File.Exists(transcriptPath)) return;

        var buckets = new List<(string UserText, List<string> Hooks)>();
        List<string>? pendingBeforeFirstUser = null;

        try
        {
            using var stream = new FileStream(transcriptPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            while (reader.ReadLine() is { } rawLine)
            {
                var line = rawLine.Trim();
                if (line.Length == 0) continue;

                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var step = doc.RootElement;
                    var type = CodexJson.Str(step, "type");
                    var source = CodexJson.Str(step, "source");
                    var content = CodexJson.Str(step, "content");
                    if (string.IsNullOrEmpty(content)) continue;

                    if (type == "USER_INPUT" && source == "USER_EXPLICIT")
                    {
                        var hooks = pendingBeforeFirstUser ?? [];
                        pendingBeforeFirstUser = null;
                        buckets.Add((ExtractUserRequest(content), hooks));
                    }
                    else if ((type == "SYSTEM_MESSAGE" || source == "SYSTEM")
                        && AntigravityBackgroundWork.TryExtractHookContext(content, out var hookText))
                    {
                        if (buckets.Count > 0)
                            buckets[^1].Hooks.Add(hookText);
                        else
                            (pendingBeforeFirstUser ??= []).Add(hookText);
                    }
                }
                catch (JsonException)
                {
                }
            }
        }
        catch (IOException)
        {
            return;
        }
        catch (UnauthorizedAccessException)
        {
            return;
        }

        var searchFrom = 0;
        foreach (var (userText, hooks) in buckets)
        {
            var matchIndex = -1;
            for (var i = searchFrom; i < items.Count; i++)
            {
                if (items[i] is HistoryUserMessage user && string.Equals(user.Text.Trim(), userText, StringComparison.Ordinal))
                {
                    matchIndex = i;
                    break;
                }
            }

            if (matchIndex < 0) continue;

            for (var h = 0; h < hooks.Count; h++)
            {
                items.Insert(matchIndex + 1 + h, new HistoryHookContext(hooks[h]));
            }

            searchFrom = matchIndex + 1 + hooks.Count;
        }
    }

    private static string ExtractUserRequest(string content)
    {
        const string open = "<USER_REQUEST>";
        const string close = "</USER_REQUEST>";
        var start = content.IndexOf(open, StringComparison.Ordinal);
        if (start < 0) return content.Trim();

        var end = content.IndexOf(close, start + open.Length, StringComparison.Ordinal);
        return (end >= 0 ? content[(start + open.Length)..end] : content[(start + open.Length)..]).Trim();
    }
}
