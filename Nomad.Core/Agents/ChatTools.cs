using System.Text.Json;
using System.Text.Json.Nodes;
using Nomad.Core.Settings;
using static Nomad.Core.Agents.NomadSessionServer;

namespace Nomad.Core.Agents;

/// <summary>
/// One chat another chat can message: its id, title, agent, folder and what it is doing.
/// </summary>
public sealed record ChatInfo(string Id, string Title, string Agent, string? Folder, string State);

/// <summary>
/// Parameters for starting a new Nomad-managed chat from another chat.
/// </summary>
public sealed record StartChatRequest(
    string Prompt,
    string? Backend = null,
    string? Model = null,
    string? Effort = null,
    string? Folder = null,
    string? Mode = null,
    string? Title = null);

/// <summary>
/// The chats open in Nomad, as the chat tools see them. The app implements it; <paramref name="callerKey"/> is the calling chat's
/// <see cref="AgentStartOptions.ChatKey"/>.
/// </summary>
public interface IChatDirectory
{
    /// <summary>
    /// The open chats other than the caller's.
    /// </summary>
    Task<IReadOnlyList<ChatInfo>> ListAsync(string? callerKey);

    /// <summary>
    /// Delivers a message; returns what to tell the sender, or throws <see cref="ChatMessageException"/>.
    /// </summary>
    Task<string> SendAsync(string? callerKey, string target, string message);

    /// <summary>
    /// Starts a new chat on the requested backend and sends it the first prompt; returns what to tell the caller,
    /// or throws <see cref="ChatMessageException"/>.
    /// </summary>
    Task<string> StartAsync(string? callerKey, StartChatRequest request);
}

/// <summary>
/// A message that could not be delivered, with the reason for the sender.
/// </summary>
public sealed class ChatMessageException(string message) : Exception(message);

/// <summary>
/// The tools that let one chat list the others, message one, or start a new Nomad-managed chat: <c>list_chats</c>,
/// <c>send_to_chat</c> and <c>start_chat</c>. Claude Code reaches them on the in-process nomad_session server; Antigravity
/// and Codex through <see cref="ChatBridge"/>.
/// </summary>
public static class ChatTools
{
    /// <summary>
    /// The listing tool's name on the server.
    /// </summary>
    public const string ListName = "list_chats";

    /// <summary>
    /// The sending tool's name on the server.
    /// </summary>
    public const string SendName = "send_to_chat";

    /// <summary>
    /// The chat-spawning tool's name on the server.
    /// </summary>
    public const string StartName = "start_chat";

    /// <summary>
    /// The app's chats; null until the app sets it (the tools then answer that no chats are reachable).
    /// </summary>
    public static IChatDirectory? Directory { get; set; }

    /// <summary>
    /// Appended to Claude's system prompt.
    /// </summary>
    public const string Instructions = "Other chats open in Nomad (Claude Code, Codex, Antigravity or OpenCode) can be listed with " +
        "mcp__nomad_session__list_chats, messaged with mcp__nomad_session__send_to_chat, and spawned with " +
        "mcp__nomad_session__start_chat. Use start_chat when the user asks you to spawn another agent or model (e.g. Codex or " +
        "Antigravity/Gemini) instead of launching CLI agents via shell commands, so the chat shows up live in Nomad's sidebar. " +
        "A message you receive from another chat starts with \"Message from chat\"; reply with send_to_chat only when a reply " +
        "is asked for or clearly needed, never just to acknowledge.";

    /// <summary>
    /// Whether <paramref name="name"/> is one of the chat tools, as the server names them.
    /// </summary>
    public static bool Owns(string? name) => name is ListName or SendName or StartName;

    /// <summary>
    /// The tools as tools/list describes them.
    /// </summary>
    public static JsonNode[] Descriptors() =>
    [
        JsonNode.Parse("""
            {"name":"list_chats","description":"List the other chats open in Nomad that can be messaged with send_to_chat: id, title, agent, folder and state (working, idle, stopped).","inputSchema":{"type":"object","properties":{},"additionalProperties":false}}
            """)!,
        JsonNode.Parse("""
            {"name":"send_to_chat","description":"Send a message to another chat open in Nomad. It arrives there as a prompt from you (with your chat's id and title): right away when that chat is idle; while it works, a Claude Code chat reads it at its next step and other agents get it after their current turn. Returns once delivered; it does not wait for an answer. Any reply comes back as a new prompt in this chat.","inputSchema":{"type":"object","properties":{"chat":{"type":"string","description":"The chat's id from list_chats, or its exact title."},"message":{"type":"string","description":"The message, self-contained: the other chat knows nothing of this conversation."}},"required":["chat","message"],"additionalProperties":false}}
            """)!,
        JsonNode.Parse("""
            {"name":"start_chat","description":"Start a new Nomad-managed chat on any agent backend (claude-code, codex, antigravity, opencode) and send it its first prompt. Use this instead of launching CLI agents (agy, codex, claude) via shell commands so the spawned chat appears live in Nomad's sidebar, can be inspected by the user, and can be messaged with send_to_chat. Returns once started with the new chat's id; does not wait for it to finish.","inputSchema":{"type":"object","properties":{"prompt":{"type":"string","description":"The first prompt for the new chat, self-contained: the new chat knows nothing of this conversation."},"backend":{"type":"string","description":"Agent backend: claude-code, codex, antigravity (or agy/gemini), or opencode. Defaults to this chat's backend."},"model":{"type":"string","description":"Model id or short name for that backend (e.g. gemini-helium, gpt-6.3-astra, claude-opus-5-6). Defaults to that backend's configured model."},"effort":{"type":"string","description":"Reasoning/thinking effort level (e.g. low, medium, high, xhigh). Defaults to Nomad's configured default."},"folder":{"type":"string","description":"Working directory for the new chat. Defaults to this chat's folder."},"mode":{"type":"string","description":"Permission mode: default, acceptEdits, plan, or bypassPermissions. Defaults to this chat's mode."},"title":{"type":"string","description":"Optional short title for the new chat."}},"required":["prompt"],"additionalProperties":false}}
            """)!,
    ];

    /// <summary>
    /// Runs one tool call for the chat with <paramref name="callerKey"/>.
    /// </summary>
    public static async Task<JsonObject> CallAsync(string? name, JsonElement parameters, string? callerKey)
    {
        if (Directory is not { } directory) return ToolResult("No other chats are reachable from here.", error: true);

        try
        {
            if (name == ListName)
            {
                var chats = await directory.ListAsync(callerKey).ConfigureAwait(false);
                var list = chats.Count == 0 ? "No other chats are open in Nomad." : string.Join("\n", chats.Select(Describe));
                return ToolResult(list);
            }

            var input = parameters.TryGetProperty("arguments", out var arguments) ? arguments : default;
            if (name == StartName)
            {
                if (Str(input, "prompt") is not { Length: > 0 } prompt)
                {
                    return ToolResult("Give a non-empty prompt for the new chat.", error: true);
                }

                var request = new StartChatRequest(
                    prompt,
                    Backend: Str(input, "backend"),
                    Model: Str(input, "model"),
                    Effort: Str(input, "effort"),
                    Folder: Str(input, "folder"),
                    Mode: Str(input, "mode"),
                    Title: Str(input, "title"));
                return ToolResult(await directory.StartAsync(callerKey, request).ConfigureAwait(false));
            }

            if (Str(input, "chat") is not { Length: > 0 } target || Str(input, "message") is not { Length: > 0 } message)
            {
                return ToolResult("Give the chat (an id from list_chats, or its title) and the message.", error: true);
            }

            return ToolResult(await directory.SendAsync(callerKey, target, message).ConfigureAwait(false));
        }
        catch (ChatMessageException ex)
        {
            return ToolResult(ex.Message, error: true);
        }
    }

    /// <summary>
    /// One line of the list: the chat's id, title, agent, state and folder.
    /// </summary>
    private static string Describe(ChatInfo chat)
    {
        var folder = chat.Folder is { Length: > 0 } path ? " in " + path : "";
        return $"- id {chat.Id}: \"{chat.Title}\" ({chat.Agent}, {chat.State}){folder}";
    }

    /// <summary>
    /// The prompt the receiving chat gets.
    /// </summary>
    public static string Envelope(ChatInfo? sender, string message)
    {
        if (sender is null) return $"Message from another chat, sent with Nomad's send_to_chat (it cannot be answered).\n\n{message}";

        return $"Message from chat \"{sender.Title}\" ({sender.Agent}, id {sender.Id}), sent with Nomad's send_to_chat. Reply " +
            $"with send_to_chat to that id only if a reply is asked for or needed, not to acknowledge.\n\n{message}";
    }

    /// <summary>
    /// The initial prompt a chat spawned with <c>start_chat</c> gets, carrying the parent's id so it can report back.
    /// </summary>
    public static string SpawnEnvelope(ChatInfo? sender, string prompt)
    {
        if (sender is null) return $"Message from another chat, sent with Nomad's start_chat (it cannot be answered).\n\n{prompt}";

        return $"Message from chat \"{sender.Title}\" ({sender.Agent}, id {sender.Id}), sent with Nomad's start_chat. Reply " +
            $"with send_to_chat to that id only if a reply is asked for or needed, not to acknowledge.\n\n{prompt}";
    }

    /// <summary>
    /// Resolves a backend name or alias (<c>claude</c>, <c>codex</c>, <c>antigravity</c>, <c>agy</c>, <c>gemini</c>,
    /// <c>opencode</c>) to its canonical id, or throws <see cref="ChatMessageException"/> if unknown.
    /// </summary>
    public static string ResolveBackend(string? requested, string fallback)
    {
        if (string.IsNullOrWhiteSpace(requested)) return AgentBackends.Normalize(fallback);

        return requested.Trim().ToLowerInvariant() switch
        {
            "claude" or "claude-code" or "claudecode" or "claude code" => AgentBackends.ClaudeCode,
            "codex" or "openai" => AgentBackends.Codex,
            "antigravity" or "agy" or "gemini" => AgentBackends.Antigravity,
            "opencode" or "open-code" or "open code" => AgentBackends.OpenCode,
            _ => throw new ChatMessageException(
                $"Unknown backend \"{requested}\". Valid backends are: claude-code, codex, antigravity, opencode."),
        };
    }

    /// <summary>
    /// Resolves a requested model id or short name for <paramref name="backend"/> against the cached models in
    /// <paramref name="settings"/>, falling back to that backend's default when omitted.
    /// </summary>
    public static string? ResolveModel(string backend, string? requested, NomadSettings settings)
    {
        if (string.IsNullOrWhiteSpace(requested)) return DefaultModelFor(backend, settings);

        var needle = requested.Trim();
        var known = KnownModelsFor(backend, settings);

        var exact = known.FirstOrDefault(m =>
            string.Equals(m.Id, needle, StringComparison.OrdinalIgnoreCase)
            || string.Equals(m.Name, needle, StringComparison.OrdinalIgnoreCase));
        if (exact.Id is not null) return exact.Id;

        var partial = known
            .Where(m => m.Id.Contains(needle, StringComparison.OrdinalIgnoreCase)
                || m.Name.Contains(needle, StringComparison.OrdinalIgnoreCase))
            .ToList();
        return partial.Count == 1 ? partial[0].Id : needle;
    }

    /// <summary>
    /// Normalizes a permission mode alias to Nomad's canonical mode name, or throws <see cref="ChatMessageException"/>.
    /// </summary>
    public static string NormalizeMode(string? requested, string fallback)
    {
        if (string.IsNullOrWhiteSpace(requested)) return string.IsNullOrWhiteSpace(fallback) ? "default" : fallback;

        return requested.Trim().ToLowerInvariant() switch
        {
            "default" or "ask" => "default",
            "acceptedits" or "accept-edits" or "accept_edits" => "acceptEdits",
            "auto" => "auto",
            "plan" => "plan",
            "bypasspermissions" or "bypass-permissions" or "bypass_permissions" or "bypass" => "bypassPermissions",
            _ => throw new ChatMessageException(
                $"Unknown permission mode \"{requested}\". Valid modes are: default, acceptEdits, plan, bypassPermissions."),
        };
    }

    /// <summary>
    /// The default model configured in <paramref name="settings"/> for <paramref name="backend"/>.
    /// </summary>
    public static string? DefaultModelFor(string backend, NomadSettings settings) => backend switch
    {
        AgentBackends.ClaudeCode => settings.DefaultModel,
        AgentBackends.Codex => settings.CodexModel,
        AgentBackends.Antigravity => settings.AntigravityModel,
        AgentBackends.OpenCode => settings.OpenCodeModel,
        _ => null,
    };

    /// <summary>
    /// Known (id, display name) model pairs cached in <paramref name="settings"/> for <paramref name="backend"/>.
    /// </summary>
    private static List<(string Id, string Name)> KnownModelsFor(string backend, NomadSettings settings)
    {
        var result = new List<(string Id, string Name)>();
        switch (backend)
        {
            case AgentBackends.Antigravity:
                foreach (var m in settings.AntigravityCatalog)
                {
                    if (!string.IsNullOrWhiteSpace(m.Id)) result.Add((m.Id, m.Name ?? ""));
                }

                foreach (var id in settings.AntigravityModels)
                {
                    if (!string.IsNullOrWhiteSpace(id) && !result.Any(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase)))
                        result.Add((id, ""));
                }

                break;
            case AgentBackends.Codex:
                foreach (var m in settings.CodexModels)
                {
                    if (!string.IsNullOrWhiteSpace(m.Id)) result.Add((m.Id, m.Name ?? ""));
                }

                break;
            case AgentBackends.ClaudeCode:
                foreach (var m in settings.ClaudeModels)
                {
                    if (!string.IsNullOrWhiteSpace(m.Id)) result.Add((m.Id, m.Name ?? ""));
                }

                break;
        }

        return result;
    }

    /// <summary>
    /// A minimal MCP server over JSON-RPC messages, offering the chat tools and <see cref="AgentTools"/>: what Antigravity and
    /// Codex get through the bridge. Every call runs here, in the Nomad window's process, not in the bridge process.
    /// </summary>
    public static async Task<JsonObject?> HandleAsync(JsonElement message, string? callerKey, CancellationToken cancellationToken = default)
    {
        if (message.ValueKind != JsonValueKind.Object || !message.TryGetProperty("id", out var id)) return null;

        var method = Str(message, "method");
        var parameters = message.TryGetProperty("params", out var p) ? p : default;
        JsonNode? result = method switch
        {
            "initialize" => new JsonObject
            {
                ["protocolVersion"] = Str(parameters, "protocolVersion") ?? "2024-11-05",
                ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                ["serverInfo"] = new JsonObject { ["name"] = "nomad_chats", ["version"] = "1.0.0" },
            },
            "ping" => new JsonObject(),
            "tools/list" => new JsonObject { ["tools"] = new JsonArray([.. Descriptors(), .. AgentTools.Descriptors()]) },
            "tools/call" when AgentTools.Owns(Str(parameters, "name")) =>
                await AgentTools.CallAsync(Str(parameters, "name"), parameters, callerKey, cancellationToken).ConfigureAwait(false),
            "tools/call" => await CallAsync(Str(parameters, "name"), parameters, callerKey).ConfigureAwait(false),
            _ => null,
        };

        var response = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = JsonNode.Parse(id.GetRawText()) };
        if (result is null)
        {
            response["error"] = new JsonObject { ["code"] = -32601, ["message"] = "Unknown MCP method." };
        }
        else
        {
            response["result"] = result;
        }

        return response;
    }
}
