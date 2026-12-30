using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nomad.Core.Agents;
using Nomad.Core.Codex;
using Nomad.Core.Process;
using Nomad.Core.Protocol;

namespace Nomad.Core.Antigravity;

/// <summary>
/// Runs an Antigravity coding session through its ACP server.
/// </summary>
public sealed class AntigravityBackend : IAgentBackend, ISteerableBackend
{
    #region Session

    /// <summary>
    /// The default account model requested for a new Antigravity session.
    /// </summary>
    public const string DefaultModel = "gemini-4-neon";

    /// <summary>
    /// The running ACP process.
    /// </summary>
    private AcpConnection? _connection;

    /// <summary>
    /// The session's current model option, if the server offers one.
    /// </summary>
    private string? _modelOption;

    /// <summary>
    /// Model IDs the CLI offers to this signed-in account.
    /// </summary>
    private HashSet<string> _availableModels = [];

    /// <summary>
    /// The CLI's thinking-level selector for the selected model.
    /// </summary>
    private JsonElement _thinkingLevel;

    /// <summary>
    /// The CLI's execution-mode selector and its current value.
    /// </summary>
    private JsonElement _executionMode;

    /// <summary>
    /// Appended to Antigravity's system prompt when prompt suggestions are enabled.
    /// </summary>
    internal const string PromptSuggestionInstruction =
        "At the very end of your final response, if there is an obvious next step the user would type, append a short, specific follow-up prompt (2-8 words, imperative/casual user phrasing like \"run the tests\" or \"commit these changes\") wrapped in <nomad-suggestion>...</nomad-suggestion> with nothing after it. Never suggest generic replies (like \"thanks\" or \"sounds good\"); omit the tag if no clear next step fits.";

    /// <summary>
    /// Whether this process was launched with approval prompts bypassed.
    /// </summary>
    private bool _bypassPermissions;

    /// <summary>
    /// Whether follow-up prompt suggestions are enabled for this session.
    /// </summary>
    private bool _promptSuggestions;

    /// <summary>
    /// The model associated with streamed messages.
    /// </summary>
    private string? _model;

    /// <summary>
    /// The parent's replies between prompts and the subagents they report on.
    /// </summary>
    private readonly AntigravityBackgroundWork _background;

    /// <summary>
    /// Creates a backend whose process starts with <see cref="StartAsync"/>.
    /// </summary>
    public AntigravityBackend() => _background = new AntigravityBackgroundWork(Raise, () => _model);

    /// <summary>
    /// The agent's name in Nomad.
    /// </summary>
    public string DisplayName => "Antigravity";

    /// <summary>
    /// Delivers transcript and session updates to Nomad.
    /// </summary>
    public event Action<AgentEvent>? EventReceived;

    /// <summary>
    /// The agent's persistent session identifier.
    /// </summary>
    public string? SessionId { get; private set; }

    /// <summary>
    /// Whether initialization has completed and the process is running.
    /// </summary>
    public bool IsProcessRunning => SessionId is not null && _connection?.IsRunning == true;

    /// <summary>
    /// Initializes ACP and opens or loads a session in the selected workspace.
    /// </summary>
    public async Task StartAsync(AgentStartOptions options, CancellationToken cancellationToken = default)
    {
        if (options.ForkSession || options.ResumeSessionAt is not null)
            throw new InvalidOperationException("Antigravity does not support forking or rewinding in Nomad.");

        try
        {
            _bypassPermissions = options.PermissionMode == "bypassPermissions";
            _connection = new AcpConnection(ExecutablePath, options.WorkingDirectory, ReceiveAsync, ProcessExited,
                options.AdditionalDirectories, _bypassPermissions);
        }
        catch (Win32Exception ex)
        {
            throw new InvalidOperationException("Could not start Antigravity. Install Antigravity CLI and run agy acp --login.", ex);
        }

        using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        startup.CancelAfter(TimeSpan.FromSeconds(45));
        try
        {
            await OpenSessionAsync(options, startup.Token).ConfigureAwait(false);
        }
        catch
        {
            await StopAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Shuts down the session's subprocess.
    /// </summary>
    public async Task StopAsync()
    {
        CancelPendingQuestion();
        if (Interlocked.Exchange(ref _connection, null) is { } connection)
            await connection.DisposeAsync().ConfigureAwait(false);

        _background.Stop();
    }

    /// <summary>
    /// Releases process resources.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _background.Dispose();
    }

    /// <summary>
    /// Changes the model using the session's advertised config option.
    /// </summary>
    public async Task<bool> SetModelAsync(string model, CancellationToken cancellationToken = default)
    {
        if (_model == model) return true;
        if (_availableModels.Count > 0 && !_availableModels.Contains(model))
            throw new InvalidOperationException($"Antigravity does not offer {model} for the signed-in account.");

        if (_modelOption is null || IsPromptRunning) return false;

        var args = SessionParameters();
        args["configId"] = _modelOption;
        args["value"] = model;
        var result = await Connection.CallAsync("session/set_config_option", args, cancellationToken).ConfigureAwait(false);
        ReadThinkingLevel(result);

        _model = model;
        Raise(new ModelChangedEvent(model));
        return true;
    }

    /// <summary>
    /// The live transport, required for RPC calls.
    /// </summary>
    private AcpConnection Connection => _connection ?? throw new InvalidOperationException("Antigravity is not running.");

    /// <summary>
    /// Negotiates the ACP version and selects the requested model.
    /// </summary>
    private async Task OpenSessionAsync(AgentStartOptions options, CancellationToken cancellationToken)
    {
        var hello = await Connection.CallAsync("initialize", InitializeParameters(), cancellationToken).ConfigureAwait(false);
        if (CodexJson.Long(hello, "protocolVersion") != 1) throw new InvalidOperationException("Antigravity needs a different ACP version.");

        var capabilities = CodexJson.Obj(hello, "agentCapabilities");
        var antigravityMeta = CodexJson.Obj(CodexJson.Obj(capabilities, "_meta"), "antigravity");
        var canAppend = CodexJson.Bool(CodexJson.Obj(antigravityMeta, "systemPrompt"), "append") == true;
        _promptSuggestions = options.PromptSuggestions && canAppend;

        // The chat tools, through a bridge process: Antigravity takes only command-line MCP servers.
        var servers = new JsonArray();
        if (options.ChatKey is { } chatKey && ChatBridge.AcpServer(chatKey) is { } bridge)
        {
            servers.Add((JsonNode)bridge);
        }

        var args = new JsonObject { ["cwd"] = options.WorkingDirectory, ["mcpServers"] = servers };
        if (canAppend && (_promptSuggestions || options.RichResponses))
        {
            args["_meta"] = new JsonObject
            {
                ["antigravity"] = new JsonObject
                {
                    ["systemPrompt"] = new JsonObject
                    {
                        ["append"] = RichReplies.Append(_promptSuggestions ? PromptSuggestionInstruction : "", options.RichResponses),
                    },
                },
            };
        }

        var method = "session/new";
        if (options.ResumeSessionId is { } id)
        {
            var sessionCapabilities = CodexJson.Obj(capabilities, "sessionCapabilities");
            method = CodexJson.Obj(sessionCapabilities, "resume").ValueKind == JsonValueKind.Object ? "session/resume" : "session/load";
            args["sessionId"] = id;
        }

        var session = await Connection.CallAsync(method, args, cancellationToken).ConfigureAwait(false);
        ReadThinkingLevel(session);
        _executionMode = ConfigOption(session, "mode");
        SessionId = options.ResumeSessionId ?? CodexJson.Str(session, "sessionId")
            ?? throw new InvalidOperationException("Antigravity did not return a session ID.");
        _background.AttachSession(SessionId);
        RaiseContext();

        var model = ModelOption(session);
        _modelOption = CodexJson.Str(model, "id");
        var advertised = CodexJson.Arr(model, "options")
            .Select(option => new ModelInfo { Value = CodexJson.Str(option, "value"), DisplayName = CodexJson.Str(option, "name") })
            .Where(option => !string.IsNullOrEmpty(option.Value))
            .ToList();
        _availableModels = [.. advertised.Select(option => option.Value!)];
        _model = CodexJson.Str(model, "currentValue");
        if (advertised.Count > 0)
        {
            Raise(new AccountInfoEvent(null, null, advertised));
        }
        var requested = string.IsNullOrWhiteSpace(options.Model) ? DefaultModel : options.Model;
        if (!await SetModelAsync(requested, cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException("Antigravity did not expose model selection. Update the CLI and check your Google sign-in.");

        if (options.Effort is { Length: > 0 } effort && !await SetEffortAsync(effort, cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException("Antigravity did not expose thinking-level selection. Update the CLI.");

        var mode = options.PermissionMode ?? "default";
        if (!await SetPermissionModeAsync(mode, cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException("Antigravity could not apply the selected execution mode.");

        Raise(new SessionStartedEvent(SessionId, _model, options.WorkingDirectory, mode, [], DisplayName));
    }

    /// <summary>
    /// Creates the shared parameters for session-scoped requests.
    /// </summary>
    private JsonObject SessionParameters() => new() { ["sessionId"] = SessionId };

    /// <summary>The configured path or command name (Settings); "agy" when empty.</summary>
    public static string? CliPath { get; set; }

    /// <summary>Whether Antigravity looks installed (its executable resolves); cheap, no process started.</summary>
    public static bool IsInstalled => ResolveExecutable(CliPath) is not null;

    /// <summary>
    /// Finds the CLI at the configured path, on PATH, or at Google's default Windows installation.
    /// </summary>
    public static string? ResolveExecutable(string? configured)
    {
        var name = string.IsNullOrWhiteSpace(configured) ? "agy" : configured.Trim();
        var resolved = CliLocator.Resolve(name);
        if (resolved is not null) return resolved;

        if ((string.IsNullOrWhiteSpace(configured) || string.Equals(name, "agy", StringComparison.OrdinalIgnoreCase))
            && OperatingSystem.IsWindows())
        {
            var installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "agy", "bin", "agy.exe");
            if (File.Exists(installed)) return installed;
        }

        return null;
    }

    /// <summary>
    /// Finds the CLI at the configured path, Google's default Windows installation, or on PATH.
    /// </summary>
    internal static string ExecutablePath => ResolveExecutable(CliPath) ?? "agy";

    /// <summary>
    /// The ACP version and capabilities supported by Nomad.
    /// </summary>
    internal static JsonObject InitializeParameters() => new()
    {
        ["protocolVersion"] = 1,
        ["clientCapabilities"] = new JsonObject(),
        ["clientInfo"] = new JsonObject { ["name"] = "nomad", ["title"] = "Nomad" },
    };

    /// <summary>
    /// Finds the model selector in the session's advertised configuration.
    /// </summary>
    internal static JsonElement ModelOption(JsonElement session) => ConfigOption(session, "model");

    /// <summary>
    /// Finds a configuration selector by its ACP category.
    /// </summary>
    private static JsonElement ConfigOption(JsonElement session, string category) =>
        CodexJson.Arr(session, "configOptions").FirstOrDefault(option => CodexJson.Str(option, "category") == category);

    /// <summary>
    /// Propagates unexpected exits to the session view.
    /// </summary>
    private void ProcessExited(int code, bool expected)
    {
        CancelPendingQuestion();
        _background.Stop();
        Raise(new ProcessExitedEvent(code, expected, expected ? "" : "Antigravity CLI stopped. Check agy acp --login."));
    }

    /// <summary>
    /// Publishes a backend-neutral event.
    /// </summary>
    private void Raise(AgentEvent e) => EventReceived?.Invoke(e);

    #endregion

    #region Turns

    /// <summary>
    /// The current prompt's streaming state.
    /// </summary>
    private AntigravityTurn? _turn;

    /// <summary>
    /// Whether a prompt is still running, or the agent is replying by itself (a subagent finished).
    /// </summary>
    public bool IsTurnRunning => Volatile.Read(ref _turn) is not null || _background.IsReplying;

    /// <summary>
    /// Whether a prompt Nomad sent is still running (settings can't change under it).
    /// </summary>
    private bool IsPromptRunning => Volatile.Read(ref _turn) is not null;

    /// <summary>
    /// Sends prompt content and streams updates in the background until the agent returns its stop reason.
    /// </summary>
    public async Task SendPromptAsync(string text, string? uuid = null, IReadOnlyList<PromptImage>? images = null,
        CancellationToken cancellationToken = default)
    {
        var connection = Connection;
        _background.EndReply();
        var turn = new AntigravityTurn(_model, Raise, OnAskQuestion);
        if (Interlocked.CompareExchange(ref _turn, turn, null) is not null)
            throw new InvalidOperationException("Antigravity is already working on a prompt.");

        _background.BeginTurn(uuid);
        var start = Stopwatch.GetTimestamp();
        Raise(new TurnStartedEvent(text));
        Task<JsonElement> pendingReply;
        await _steerGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            var parameters = SessionParameters();
            parameters["prompt"] = PromptContent(text, images);
            pendingReply = await connection.StartCallAsync("session/prompt", parameters, cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _latestReply, pendingReply);
        }
        catch
        {
            Volatile.Write(ref _turn, null);
            throw;
        }
        finally
        {
            _steerGate.Release();
        }

        _ = CompleteTurnAsync(turn, pendingReply, start);
    }

    /// <summary>The reply that ends the running turn: a prompt sent into it takes over from the one before.</summary>
    private Task<JsonElement>? _latestReply;

    /// <summary>Held while a prompt goes into the running turn, so the turn cannot end between the check and the send.</summary>
    private readonly SemaphoreSlim _steerGate = new(1, 1);

    public bool CanSteer => IsProcessRunning && IsPromptRunning;

    /// <summary>
    /// Sends a prompt while one runs. Antigravity then ends the running prompt's call at once and carries on the same work in
    /// the new one, with the new message taken in, so to the chat it is still one turn. Throws when no prompt runs any more,
    /// so the caller queues it.
    /// </summary>
    public async Task SteerAsync(string text, IReadOnlyList<PromptImage>? images, string uuid, CancellationToken cancellationToken = default)
    {
        var connection = Connection;
        await _steerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!IsPromptRunning) throw new InvalidOperationException("Antigravity is not working on a prompt.");

            var pendingQuestion = Interlocked.Exchange(ref _pendingQuestion, null);
            if (pendingQuestion is not null)
            {
                Raise(new PermissionCancelledEvent(pendingQuestion.RequestId));
                Raise(new ToolResultEvent(pendingQuestion.ToolCallId, false, text, default, null));
                Volatile.Read(ref _turn)?.ResumeAfterQuestion();
            }

            _background.SteerTurn(uuid);
            var parameters = SessionParameters();
            parameters["prompt"] = PromptContent(text, images);
            var pendingReply = await connection.StartCallAsync("session/prompt", parameters, cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _latestReply, pendingReply);
            pendingQuestion?.Decision.TrySetCanceled();
        }
        finally
        {
            _steerGate.Release();
        }

        Raise(new PromptTakenEvent(uuid));
    }

    /// <summary>
    /// Waits for the in-flight prompt RPC to finish and emits the turn completion event. A prompt sent into the turn meanwhile
    /// ends the call early; the turn then lasts until that prompt's call finishes.
    /// </summary>
    private async Task CompleteTurnAsync(AntigravityTurn turn, Task<JsonElement> pendingReply, long start)
    {
        var result = new TurnResult();
        var gateHeld = false;
        try
        {
            while (true)
            {
                try
                {
                    var reply = await pendingReply.ConfigureAwait(false);
                    var reason = CodexJson.Str(reply, "stopReason") ?? "end_turn";
                    result = new TurnResult { Subtype = reason, Interrupted = reason == "cancelled" };
                }
                catch (OperationCanceledException)
                {
                    await InterruptAsync().ConfigureAwait(false);
                    result = new TurnResult { Subtype = "cancelled", Interrupted = true };
                }
                catch (Exception ex)
                {
                    result = new TurnResult { Subtype = "error", IsError = true, ErrorMessage = ex.Message };
                }

                // Held until the turn is marked over below, so a prompt can't slip into a turn that is ending.
                await _steerGate.WaitAsync().ConfigureAwait(false);
                gateHeld = true;
                if (Volatile.Read(ref _latestReply) is { } next && next != pendingReply)
                {
                    pendingReply = next;
                    _steerGate.Release();
                    gateHeld = false;
                    continue;
                }

                if (!result.Interrupted && !result.IsError && Volatile.Read(ref _pendingQuestion) is { } question)
                {
                    _steerGate.Release();
                    gateHeld = false;
                    var continued = await ContinueAfterQuestionAsync(turn, question, pendingReply).ConfigureAwait(false);
                    if (continued.NextReply is { } nextReply)
                    {
                        pendingReply = nextReply;
                        continue;
                    }

                    if (continued.Result is { } questionResult) result = questionResult;
                    break;
                }

                break;
            }
        }
        finally
        {
            turn.FinishBlock();
            CancelPendingQuestion();
            foreach (var id in _permissions.Keys)
            {
                if (_permissions.TryRemove(id, out _)) Raise(new PermissionCancelledEvent(id));
            }

            Volatile.Write(ref _turn, null);
            Volatile.Write(ref _latestReply, null);
            if (gateHeld) _steerGate.Release();
            _background.EndTurn(promote: !result.Interrupted && !result.IsError);
            RaiseContext();

            Raise(new TurnCompletedEvent(result with { DurationMs = (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds }));
            if (_promptSuggestions && !result.Interrupted && !result.IsError && turn.Suggestion is { Length: > 0 } suggestion)
            {
                Raise(new PromptSuggestionEvent(suggestion));
            }
        }
    }

    /// <summary>
    /// The chat's context size from its transcript, for the status ring and Compact at the end of a turn.
    /// </summary>
    private void RaiseContext()
    {
        switch (AntigravityContext.Read(_background.TranscriptPath))
        {
            case { Compacted: true }:
                Raise(new ContextCompactedEvent());
                break;
            case { Tokens: > 0 } reading:
                Raise(new ContextUsageEvent(reading.Tokens));
                break;
        }
    }

    /// <summary>
    /// Asks the agent to stop the current prompt.
    /// </summary>
    public async Task InterruptAsync(CancellationToken cancellationToken = default)
    {
        if (!IsTurnRunning || _connection is not { IsRunning: true } connection) return;

        // A prompt being sent into the turn goes first, so the cancel stops it too rather than arriving before it.
        await _steerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        _steerGate.Release();
        if (!IsTurnRunning) return;

        // An unprompted reply has no prompt for the cancel to end: it stops showing as running here.
        _background.EndReply();
        CancelPendingQuestion();
        await connection.NotifyAsync("session/cancel", SessionParameters(), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Encodes text and image attachments as ACP content blocks.
    /// </summary>
    private static JsonArray PromptContent(string text, IReadOnlyList<PromptImage>? images)
    {
        var content = new JsonArray();
        if (text.Length > 0) content.Add((JsonNode)new JsonObject { ["type"] = "text", ["text"] = text });

        foreach (var image in images ?? [])
        {
            content.Add((JsonNode)new JsonObject { ["type"] = "image", ["mimeType"] = image.MediaType, ["data"] = Convert.ToBase64String(image.Data) });
        }

        return content;
    }

    #endregion

    #region Agent requests

    /// <summary>
    /// ACP requests awaiting the user's approval decision.
    /// </summary>
    private readonly ConcurrentDictionary<string, JsonElement> _permissions = new();

    /// <summary>
    /// The active <c>ask_question</c> card awaiting the user's selection, if any.
    /// </summary>
    private PendingQuestion? _pendingQuestion;

    /// <summary>
    /// An interactive <c>ask_question</c> prompt waiting for the user's selection before continuing the turn.
    /// </summary>
    private sealed record PendingQuestion(
        string RequestId,
        string ToolCallId,
        JsonElement Input,
        TaskCompletionSource<PermissionDecision> Decision);

    /// <summary>
    /// Outcome of awaiting an interactive <c>ask_question</c> card: either the continuation prompt reply or a terminal turn result.
    /// </summary>
    private readonly record struct QuestionContinuation(Task<JsonElement>? NextReply, TurnResult? Result);

    /// <summary>
    /// Selects the permission option the agent offered for the user's decision.
    /// </summary>
    public Task RespondAsync(PermissionRequest request, PermissionDecision decision, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _pendingQuestion) is { } pending && pending.RequestId == request.RequestId)
        {
            if (Interlocked.CompareExchange(ref _pendingQuestion, null, pending) == pending)
            {
                pending.Decision.TrySetResult(decision);
            }

            return Task.CompletedTask;
        }

        if (!_permissions.TryRemove(request.RequestId, out var message)) return Task.CompletedTask;

        var kind = decision.Choice switch
        {
            PermissionChoice.Allow => "allow_once",
            PermissionChoice.AllowForSession => "allow_once",
            _ => "reject_once",
        };
        var option = CodexJson.Arr(CodexJson.Obj(message, "params"), "options")
            .FirstOrDefault(o => CodexJson.Str(o, "kind") == kind);
        var optionId = CodexJson.Str(option, "optionId");
        var outcome = optionId is null
            ? new JsonObject { ["outcome"] = "cancelled" }
            : new JsonObject { ["outcome"] = "selected", ["optionId"] = optionId };

        return Connection.ReplyAsync(CodexJson.Any(message, "id"), new JsonObject { ["outcome"] = outcome }, cancellationToken);
    }

    /// <summary>
    /// Routes live updates and permission requests from the subprocess.
    /// </summary>
    private Task ReceiveAsync(JsonElement message)
    {
        var method = CodexJson.Str(message, "method");
        var parameters = CodexJson.Obj(message, "params");
        var id = CodexJson.Any(message, "id");
        if (method == "session/update")
        {
            var update = CodexJson.Obj(parameters, "update");
            var turn = Volatile.Read(ref _turn);
            if (turn is not null)
            {
                turn.Update(update);
                _background.Track(update, inTurn: true);
            }
            else
            {
                _background.Update(update);
                _background.Track(update, inTurn: false);
            }
        }
        else if (method == "session/request_permission" && IsTurnRunning)
        {
            RequestPermission(message, id, parameters);
        }
        else if (id.ValueKind != JsonValueKind.Undefined && _connection is { IsRunning: true } connection)
        {
            return connection.UnsupportedAsync(id);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Converts the permission prompt to a Nomad approval card.
    /// </summary>
    private void RequestPermission(JsonElement message, JsonElement id, JsonElement parameters)
    {
        var key = id.GetRawText();
        var tool = CodexJson.Obj(parameters, "toolCall");
        var title = CodexJson.Str(tool, "title") ?? "Antigravity action";
        _permissions[key] = message.Clone();
        Raise(new PermissionRequestedEvent(new PermissionRequest
        {
            RequestId = key,
            ToolUseId = CodexJson.Str(tool, "toolCallId"),
            ToolName = CodexJson.Str(tool, "kind") ?? "Antigravity",
            Title = title,
            Description = title,
            Input = CodexJson.Keep(CodexJson.Any(tool, "rawInput")),
            SuppressAllowForSession = true,
        }));
    }

    /// <summary>
    /// Publishes an <c>AskUserQuestion</c> card when Antigravity pauses on <c>ask_question</c>.
    /// </summary>
    private void OnAskQuestion(string toolCallId, JsonElement input)
    {
        if (!IsPromptRunning) return;

        var requestId = "ask-" + toolCallId;
        if (Volatile.Read(ref _pendingQuestion)?.RequestId == requestId) return;

        var pending = new PendingQuestion(
            requestId,
            toolCallId,
            input.Clone(),
            new TaskCompletionSource<PermissionDecision>(TaskCreationOptions.RunContinuationsAsynchronously));
        if (Interlocked.Exchange(ref _pendingQuestion, pending) is { } previous)
        {
            previous.Decision.TrySetCanceled();
            Raise(new PermissionCancelledEvent(previous.RequestId));
        }

        Raise(new PermissionRequestedEvent(new PermissionRequest
        {
            RequestId = requestId,
            ToolUseId = toolCallId,
            ToolName = "AskUserQuestion",
            Title = "Question",
            Input = pending.Input.Clone(),
            SuppressAllowForSession = true,
        }));
    }

    /// <summary>
    /// Waits for the user's answer to a pending <c>ask_question</c> card and sends it as the next ACP prompt in the same turn.
    /// </summary>
    private async Task<QuestionContinuation> ContinueAfterQuestionAsync(
        AntigravityTurn turn,
        PendingQuestion question,
        Task<JsonElement> previousReply)
    {
        PermissionDecision decision;
        try
        {
            decision = await question.Decision.Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await _steerGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref _latestReply) is { } steered && steered != previousReply)
                    return new QuestionContinuation(steered, null);
            }
            finally
            {
                _steerGate.Release();
            }

            return new QuestionContinuation(null, new TurnResult { Subtype = "cancelled", Interrupted = true });
        }

        var denied = decision.Choice == PermissionChoice.Deny;
        var answerText = denied
            ? decision.DenyMessage ?? "The user skipped the question without answering."
            : AntigravityTurn.FormatQuestionAnswers(question.Input, decision.UpdatedInput);
        if (string.IsNullOrWhiteSpace(answerText))
            answerText = "The user skipped the question without answering.";

        Raise(new ToolResultEvent(question.ToolCallId, denied, answerText, decision.UpdatedInput ?? default, null));
        turn.ResumeAfterQuestion();

        await _steerGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_connection is not { IsRunning: true } connection)
                return new QuestionContinuation(null, new TurnResult { Subtype = "error", IsError = true, ErrorMessage = "Antigravity CLI has stopped." });

            var parameters = SessionParameters();
            parameters["prompt"] = PromptContent(answerText, null);
            var nextReply = await connection.StartCallAsync("session/prompt", parameters, CancellationToken.None).ConfigureAwait(false);
            Volatile.Write(ref _latestReply, nextReply);
            return new QuestionContinuation(nextReply, null);
        }
        catch (Exception ex)
        {
            return new QuestionContinuation(null, new TurnResult { Subtype = "error", IsError = true, ErrorMessage = ex.Message });
        }
        finally
        {
            _steerGate.Release();
        }
    }

    /// <summary>
    /// Cancels any active <c>ask_question</c> wait and withdraws its card from the transcript.
    /// </summary>
    private void CancelPendingQuestion()
    {
        if (Interlocked.Exchange(ref _pendingQuestion, null) is not { } pending) return;

        pending.Decision.TrySetCanceled();
        Raise(new PermissionCancelledEvent(pending.RequestId));
    }

    #endregion

    #region Optional capabilities

    /// <summary>
    /// Applies the corresponding Antigravity CLI execution mode.
    /// </summary>
    public async Task<bool> SetPermissionModeAsync(string mode, CancellationToken cancellationToken = default)
    {
        if (mode == "bypassPermissions") return _bypassPermissions;
        if (_bypassPermissions)
        {
            await InterruptAsync(cancellationToken).ConfigureAwait(false);
            return false;
        }

        var value = mode switch
        {
            "acceptEdits" => "accept-edits",
            "default" or "auto" or "plan" => mode,
            _ => throw new InvalidOperationException($"Antigravity does not support mode {mode}."),
        };

        if (CodexJson.Str(_executionMode, "id") is not { } id)
        {
            if (mode == "default") return true;

            throw new InvalidOperationException("Antigravity did not expose execution modes. Update the CLI.");
        }

        if (CodexJson.Str(_executionMode, "currentValue") == value) return true;
        if (!CodexJson.Arr(_executionMode, "options").Any(option => CodexJson.Str(option, "value") == value))
            throw new InvalidOperationException($"Antigravity does not offer {value} mode with the current CLI configuration.");

        var args = SessionParameters();
        args["configId"] = id;
        args["value"] = value;
        var result = await Connection.CallAsync("session/set_config_option", args, cancellationToken).ConfigureAwait(false);
        _executionMode = ConfigOption(result, "mode");
        return CodexJson.Str(_executionMode, "currentValue") == value;
    }

    /// <summary>
    /// Sets the reasoning effort through the CLI's advertised thinking-level option.
    /// </summary>
    public async Task<bool> SetEffortAsync(string? effort, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(effort)) return true;
        if (IsPromptRunning || CodexJson.Str(_thinkingLevel, "id") is not { } id) return false;
        if (CodexJson.Str(_thinkingLevel, "currentValue") == effort) return true;
        if (!CodexJson.Arr(_thinkingLevel, "options").Any(option => CodexJson.Str(option, "value") == effort))
            throw new InvalidOperationException($"Antigravity does not offer thinking level {effort} for {_model}.");

        var args = SessionParameters();
        args["configId"] = id;
        args["value"] = effort;
        var result = await Connection.CallAsync("session/set_config_option", args, cancellationToken).ConfigureAwait(false);
        ReadThinkingLevel(result);
        return CodexJson.Str(_thinkingLevel, "currentValue") == effort;
    }

    /// <summary>
    /// Reads the updated thinking levels returned after session creation or model selection.
    /// </summary>
    private void ReadThinkingLevel(JsonElement session)
    {
        var option = ConfigOption(session, "thought_level");
        if (option.ValueKind != JsonValueKind.Undefined) _thinkingLevel = option;
    }

    /// <summary>
    /// This backend does not implement fast mode.
    /// </summary>
    public Task<bool> SetFastModeAsync(bool enabled, CancellationToken cancellationToken = default) => Task.FromResult(false);

    /// <summary>
    /// This backend does not implement Claude workflows.
    /// </summary>
    public Task<bool> SetWorkflowSettingsAsync(bool? ultracode, string? size, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);

    /// <summary>
    /// Stops a backgrounded shell command by terminating its matching child process tree under the ACP process.
    /// </summary>
    public Task<bool> StopTaskAsync(string taskId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(taskId) || _connection is not { IsRunning: true } connection) return Task.FromResult(false);
        if (!_background.TryGetCommandHint(taskId, out var commandLine)) return Task.FromResult(false);

        return Task.FromResult(AntigravityProcessKiller.KillMatchingChild(connection.ProcessId, commandLine));
    }

    /// <summary>
    /// Leaves title generation to Nomad.
    /// </summary>
    public Task<string?> GenerateTitleAsync(string description, bool persist, CancellationToken cancellationToken = default) =>
        Task.FromResult<string?>(null);

    /// <summary>
    /// This backend does not implement Claude Remote Control.
    /// </summary>
    public Task<RemoteControlInfo?> SetRemoteControlAsync(bool enabled, string? name, string? reattachSessionId = null,
        CancellationToken cancellationToken = default) => Task.FromResult<RemoteControlInfo?>(null);

    #endregion
}
