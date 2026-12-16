using System.Text;
using System.Text.Json;
using Nomad.Core.Agents;
using Nomad.Core.Protocol;
using Nomad.Core.Sessions;
using Nomad.Hub.Contracts;

namespace Nomad.Core.Runtime;

/// <summary>
/// Avalonia-free headless projection of one session's transcript into <see cref="ChatEntry"/> items,
/// used by <c>Nomad.Daemon</c> to serve <c>Nomad.Mobile</c> and browser clients even when no desktop
/// window is attached.
/// </summary>
public sealed class SessionTranscript
{
    #region State

    /// <summary>
    /// The longest entry text, in characters, that a page returns; longer text is clipped.
    /// </summary>
    private const int MaxText = 12_000;

    /// <summary>
    /// Limits on inline base64 user images projected onto history pages; larger images fall back to file chips.
    /// </summary>
    private const int MaxEntryImages = 4;
    private const int MaxInlineImageBase64Chars = 1_500_000;
    private const int MaxTotalInlineImageBase64Chars = 3_000_000;

    /// <summary>
    /// The answer shown on a permission card whose request is no longer pending.
    /// </summary>
    private const string WithdrawnAnswer = "Request withdrawn";

    /// <summary>
    /// Guards every field below.
    /// </summary>
    private readonly Lock _lock = new();

    /// <summary>
    /// The transcript entries in display order.
    /// </summary>
    private readonly List<MutableEntry> _entries = [];

    /// <summary>
    /// The streamed assistant or thinking entry of each content block, by message id and block index.
    /// </summary>
    private readonly Dictionary<(string MessageId, int Index), MutableEntry> _blocks = [];

    /// <summary>
    /// The activity group and step of each tool call, by tool use id.
    /// </summary>
    private readonly Dictionary<string, (MutableEntry Group, MutableStep Step)> _toolSteps = new(StringComparer.Ordinal);

    /// <summary>
    /// Tool call name and cloned input by tool use id, so completed calls can project sent files.
    /// </summary>
    private readonly Dictionary<string, (string Name, JsonElement Input)> _toolCalls = new(StringComparer.Ordinal);

    /// <summary>
    /// Full paths already shown via <see cref="RecordSentFile"/> and awaiting pairing with their tool result.
    /// </summary>
    private readonly List<string> _pendingShownSentFiles = [];

    /// <summary>
    /// Session id for indexing kept copies of sent files, once known.
    /// </summary>
    private string? _sessionId;

    /// <summary>
    /// Session working directory for resolving relative <c>SendUserFile</c> paths, once known.
    /// </summary>
    private string? _workingDirectory;

    /// <summary>
    /// The activity entry that collects consecutive tool calls and thinking, or null when none is open.
    /// </summary>
    private MutableEntry? _openActivity;

    /// <summary>
    /// Incremented whenever entry indexes change meaning, so clients can drop stale indexes.
    /// </summary>
    private int _generation;

    /// <summary>
    /// Whether the disk history has been merged in.
    /// </summary>
    private bool _historyLoaded;

    /// <summary>
    /// Incremented whenever the entry list is rebuilt, so clients can drop stale indexes.
    /// </summary>
    public int Generation
    {
        get
        {
            lock (_lock)
            {
                return _generation;
            }
        }
    }

    /// <summary>
    /// The number of entries in the transcript.
    /// </summary>
    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _entries.Count;
            }
        }
    }

    /// <summary>
    /// Whether the disk history has been merged in.
    /// </summary>
    public bool IsHistoryLoaded
    {
        get
        {
            lock (_lock)
            {
                return _historyLoaded;
            }
        }
    }

    #endregion

    #region History

    /// <summary>
    /// Marks history as loaded for a brand-new session so lazy hydration never re-merges its own disk transcript.
    /// </summary>
    public void MarkHistoryLoaded()
    {
        lock (_lock)
        {
            _historyLoaded = true;
        }
    }

    /// <summary>
    /// Replaces the transcript with items loaded from disk (<see cref="SessionHistory"/>).
    /// </summary>
    public void LoadHistory(SessionHistory history)
    {
        lock (_lock)
        {
            _entries.Clear();
            _blocks.Clear();
            _toolSteps.Clear();
            _toolCalls.Clear();
            _pendingShownSentFiles.Clear();
            _openActivity = null;
            _sessionId = history.SessionId;
            _workingDirectory = history.WorkingDirectory ?? _workingDirectory;
            _generation++;
            _historyLoaded = true;
            AppendHistoryLocked(history);
        }
    }

    /// <summary>
    /// Hydrates prior disk history once without discarding live events that already arrived during
    /// the current session.
    /// </summary>
    public bool LoadHistoryIfUnloaded(SessionHistory history)
    {
        lock (_lock)
        {
            if (_historyLoaded) return false;

            _sessionId ??= history.SessionId;
            _workingDirectory ??= history.WorkingDirectory;

            if (_entries.Count == 0)
            {
                _generation++;
                _historyLoaded = true;
                AppendHistoryLocked(history);
                return true;
            }

            var existingLive = _entries.ToList();
            var existingActivity = _openActivity;
            _entries.Clear();
            _openActivity = null;
            AppendHistoryLocked(history);
            RemoveReplayedPromptLocked(existingLive);

            _entries.AddRange(existingLive);
            _openActivity = existingActivity;
            _generation++;
            _historyLoaded = true;
            return true;
        }
    }

    /// <summary>
    /// Drops the tail of the loaded history that starts at the same user prompt as the first live entry, since the live entries replay it.
    /// </summary>
    private void RemoveReplayedPromptLocked(List<MutableEntry> existingLive)
    {
        if (existingLive.Count == 0 || existingLive[0].Kind != "user") return;

        var livePrompt = existingLive[0].Text.Trim();
        for (var i = _entries.Count - 1; i >= 0; i--)
        {
            if (_entries[i].Kind != "user") continue;

            if (string.Equals(_entries[i].Text.Trim(), livePrompt, StringComparison.Ordinal))
            {
                _entries.RemoveRange(i, _entries.Count - i);
            }

            return;
        }
    }

    /// <summary>
    /// Appends one entry per history item, folding tool calls and thinking into activity groups.
    /// </summary>
    private void AppendHistoryLocked(SessionHistory history)
    {
        foreach (var item in history.Items)
        {
            switch (item)
            {
                case HistoryUserMessage u:
                    CloseActivityLocked();
                    _entries.Add(CreateUserEntry(u.Text, u.Images, from: null, u.TimestampUtc));
                    break;

                case HistoryAssistantText t when !string.IsNullOrWhiteSpace(t.Text):
                    CloseActivityLocked();
                    _entries.Add(new MutableEntry("assistant", t.Text, TimeUtc: t.TimestampUtc));
                    break;

                case HistoryThinking th when !string.IsNullOrWhiteSpace(th.Text):
                    AddHistoryThinkingLocked(th.Text);
                    break;

                case HistoryToolCall tc:
                    AddToolCallLocked(tc.ToolUseId, tc.Name, tc.Input);
                    break;

                case HistoryToolResult tr:
                    CompleteToolCallLocked(tr.ToolUseId, tr.IsError, tr.Text, fromHistory: true);
                    break;

                case HistoryNotice n when !string.IsNullOrWhiteSpace(n.Text):
                    CloseActivityLocked();
                    _entries.Add(new MutableEntry("notice", n.Text));
                    break;
            }
        }

        CloseActivityLocked();
    }

    /// <summary>
    /// Adds thinking from disk as a step of the open activity, or as an entry of its own when none is open.
    /// </summary>
    private void AddHistoryThinkingLocked(string text)
    {
        if (_openActivity is not null)
        {
            AddThinkingStepLocked(text);
        }
        else
        {
            _entries.Add(new MutableEntry("thinking", text));
        }
    }

    #endregion

    #region Recording

    /// <summary>
    /// Adds a prompt typed on this PC or a connected client.
    /// </summary>
    public void RecordUserPrompt(
        string text,
        string? from = null,
        IReadOnlyList<PromptImage>? images = null,
        IReadOnlyList<string>? attachedFiles = null)
    {
        lock (_lock)
        {
            CloseActivityLocked();
            _entries.Add(CreateUserEntry(text, images, attachedFiles, from, DateTime.UtcNow));
        }
    }

    private static MutableEntry CreateUserEntry(
        string text,
        IReadOnlyList<PromptImage>? images,
        IReadOnlyList<string>? attachedFiles,
        string? from,
        DateTime? timeUtc)
    {
        List<string>? encodedImages = null;
        List<string>? files = attachedFiles is { Count: > 0 } ? [.. attachedFiles] : null;
        if (images is { Count: > 0 })
        {
            var totalChars = 0;
            foreach (var image in images.Take(MaxEntryImages))
            {
                if (image.Data.Length == 0) continue;

                var estimatedChars = ((image.Data.Length + 2) / 3) * 4;
                if (estimatedChars <= MaxInlineImageBase64Chars && totalChars + estimatedChars <= MaxTotalInlineImageBase64Chars)
                {
                    var b64 = Convert.ToBase64String(image.Data);
                    (encodedImages ??= []).Add(b64);
                    totalChars += b64.Length;
                }
                else
                {
                    (files ??= []).Add(FallbackImageName(image.MediaType));
                }
            }
        }

        return new MutableEntry("user", text, From: from, Images: encodedImages, AttachedFiles: files, TimeUtc: timeUtc);
    }

    private static MutableEntry CreateUserEntry(
        string text,
        IReadOnlyList<HistoryImage>? images,
        string? from,
        DateTime? timeUtc)
    {
        List<string>? encodedImages = null;
        List<string>? files = null;
        if (images is { Count: > 0 })
        {
            var totalChars = 0;
            foreach (var image in images.Take(MaxEntryImages))
            {
                if (string.IsNullOrEmpty(image.Base64)) continue;

                if (image.Base64.Length <= MaxInlineImageBase64Chars && totalChars + image.Base64.Length <= MaxTotalInlineImageBase64Chars)
                {
                    (encodedImages ??= []).Add(image.Base64);
                    totalChars += image.Base64.Length;
                }
                else
                {
                    (files ??= []).Add(FallbackImageName(image.MediaType));
                }
            }
        }

        return new MutableEntry("user", text, From: from, Images: encodedImages, AttachedFiles: files, TimeUtc: timeUtc);
    }

    private static string FallbackImageName(string? mediaType) => mediaType?.ToLowerInvariant() switch
    {
        "image/jpeg" or "image/jpg" => "image.jpg",
        "image/gif" => "image.gif",
        "image/webp" => "image.webp",
        "image/bmp" => "image.bmp",
        _ => "image.png",
    };

    /// <summary>
    /// Adds a notice line.
    /// </summary>
    public void RecordNotice(string text)
    {
        lock (_lock)
        {
            CloseActivityLocked();
            _entries.Add(new MutableEntry("notice", text));
        }
    }

    /// <summary>
    /// Adds a notice for a file the agent sent to the user, remembering its path for later download.
    /// </summary>
    public void RecordSentFile(string path, string? caption)
    {
        if (string.IsNullOrWhiteSpace(path)) return;

        lock (_lock)
        {
            var full = Path.GetFullPath(path);
            _pendingShownSentFiles.Add(full);
            AddSentFilesLocked([full], caption);
        }
    }

    /// <summary>
    /// Appends a sent-files notice entry for <paramref name="paths"/> and remembers their full paths for download.
    /// </summary>
    private void AddSentFilesLocked(IReadOnlyList<string> paths, string? caption)
    {
        var added = new List<string>(paths.Count);
        var fileEntries = new List<ChatSentFile>(paths.Count);
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path)) continue;

            var full = Path.GetFullPath(path);
            var name = Path.GetFileName(full);
            added.Add(full);
            fileEntries.Add(new ChatSentFile(name, IsImageExtension(Path.GetExtension(name))));
        }

        if (added.Count == 0) return;

        var names = string.Join(", ", fileEntries.Select(f => f.Name));
        var text = string.IsNullOrWhiteSpace(caption) ? names : $"{caption}: {names}";
        var files = new ChatSentFiles(caption ?? "", fileEntries);
        CloseActivityLocked();
        _entries.Add(new MutableEntry("notice", text, Files: files, SentPaths: added, TimeUtc: DateTime.UtcNow));
    }

    /// <summary>
    /// Finds the path of a sent file by the entry index, file number and name a client asked for.
    /// </summary>
    public bool TryGetSentFilePath(int index, int number, int generation, string name, out string path)
    {
        lock (_lock)
        {
            if (_generation == generation
                && index >= 0
                && index < _entries.Count
                && _entries[index].SentPaths is { } paths
                && number >= 0
                && number < paths.Count
                && string.Equals(Path.GetFileName(paths[number]), name, StringComparison.Ordinal))
            {
                path = paths[number];
                return true;
            }
        }

        path = "";
        return false;
    }

    /// <summary>
    /// Marks the pending permission card of a request as answered.
    /// </summary>
    public void MarkPermissionAnswered(string requestId, string answerSummary)
    {
        lock (_lock)
        {
            MarkPermissionAnsweredLocked(requestId, answerSummary);
        }
    }

    /// <summary>
    /// Whether the extension is one of the image types a client can preview.
    /// </summary>
    private static bool IsImageExtension(string ext) =>
        ext.Equals(".png", StringComparison.OrdinalIgnoreCase)
        || ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
        || ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)
        || ext.Equals(".gif", StringComparison.OrdinalIgnoreCase)
        || ext.Equals(".webp", StringComparison.OrdinalIgnoreCase)
        || ext.Equals(".bmp", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Marks the newest pending permission card of a request as answered.
    /// </summary>
    private void MarkPermissionAnsweredLocked(string requestId, string summary)
    {
        for (var i = _entries.Count - 1; i >= 0; i--)
        {
            if (_entries[i].Card is { Pending: true } card && string.Equals(card.Id, requestId, StringComparison.Ordinal))
            {
                _entries[i].Card = card with { Pending = false, Answer = summary };
                break;
            }
        }
    }

    #endregion

    #region Live events

    /// <summary>
    /// Folds one agent event into the transcript.
    /// </summary>
    public void Apply(AgentEvent e)
    {
        lock (_lock)
        {
            ApplyLocked(e);
        }
    }

    /// <summary>
    /// Routes an agent event to the step that records it; events of sub-agents (with a parent tool use) are ignored.
    /// </summary>
    private void ApplyLocked(AgentEvent e)
    {
        switch (e)
        {
            case SessionStartedEvent started:
                if (!string.IsNullOrEmpty(started.SessionId)) _sessionId = started.SessionId;
                if (!string.IsNullOrEmpty(started.WorkingDirectory)) _workingDirectory = started.WorkingDirectory;
                break;

            case RemotePromptEvent remote when !TaskNotification.TryParse(remote.Text, out _):
                CloseActivityLocked();
                _entries.Add(new MutableEntry("user", remote.Text, From: "Remote", TimeUtc: DateTime.UtcNow));
                break;

            case BlockStartedEvent b when b.ParentToolUseId is null:
                StartBlockLocked(b);
                break;

            case TextDeltaEvent td when td.ParentToolUseId is null:
                AppendBlockDeltaLocked("assistant", td.MessageId, td.Index, td.Text);
                break;

            case ThinkingDeltaEvent thd when thd.ParentToolUseId is null:
                AppendBlockDeltaLocked("thinking", thd.MessageId, thd.Index, thd.Text);
                break;

            case BlockCompletedEvent bc when bc.ParentToolUseId is null:
                CompleteBlockLocked(bc);
                break;

            case ToolCallEvent call when call.ParentToolUseId is null:
                AddToolCallLocked(call.ToolUseId, call.Name, call.Input);
                break;

            case ToolResultEvent result when result.ParentToolUseId is null:
                CompleteToolCallLocked(result.ToolUseId, result.IsError, result.Text, fromHistory: false);
                break;

            case PermissionRequestedEvent p:
                AddPermissionCardLocked(p.Request);
                break;

            case PermissionCancelledEvent pc:
                MarkPermissionAnsweredLocked(pc.RequestId, WithdrawnAnswer);
                break;

            case CommandOutputEvent cmd:
                CloseActivityLocked();
                _entries.Add(new MutableEntry("notice", cmd.Text));
                break;

            case AgentErrorEvent err:
                CloseActivityLocked();
                _entries.Add(new MutableEntry("error", err.Message));
                break;

            case TurnCompletedEvent done:
                CompleteTurnLocked(done);
                break;
        }
    }

    /// <summary>
    /// Starts the entry of a text or thinking block, or the step of a tool-use block.
    /// </summary>
    private void StartBlockLocked(BlockStartedEvent b)
    {
        if (b.Kind == AgentBlockKind.Text)
        {
            StartBlockEntryLocked("assistant", b.MessageId, b.Index);
        }
        else if (b.Kind == AgentBlockKind.Thinking)
        {
            StartBlockEntryLocked("thinking", b.MessageId, b.Index);
        }
        else if (b.Kind == AgentBlockKind.ToolUse && b.ToolUseId is { } id && b.ToolName is { } name)
        {
            AddToolCallLocked(id, name, default);
        }
    }

    /// <summary>
    /// Adds an empty entry for a streamed block and registers it so its deltas find it.
    /// </summary>
    private MutableEntry StartBlockEntryLocked(string kind, string messageId, int index)
    {
        CloseActivityLocked();

        var entry = new MutableEntry(kind, "");
        _entries.Add(entry);
        _blocks[(messageId, index)] = entry;
        return entry;
    }

    /// <summary>
    /// Appends streamed text to the entry of its block, starting the entry when the block start was missed.
    /// </summary>
    private void AppendBlockDeltaLocked(string kind, string messageId, int index, string text)
    {
        if (!_blocks.TryGetValue((messageId, index), out var entry))
        {
            entry = StartBlockEntryLocked(kind, messageId, index);
        }

        entry.AppendText(text);
    }

    /// <summary>
    /// Replaces the streamed text of a block with its final text.
    /// </summary>
    private void CompleteBlockLocked(BlockCompletedEvent bc)
    {
        if (_blocks.TryGetValue((bc.MessageId, bc.Index), out var completed) && bc.Text is { } finalText)
            completed.SetText(finalText);
    }

    /// <summary>
    /// Adds a card asking the user to allow a tool call or answer questions.
    /// </summary>
    private void AddPermissionCardLocked(PermissionRequest request)
    {
        CloseActivityLocked();

        var card = BuildCard(request);
        var kind = card.Questions is { Count: > 0 } ? "question" : "permission";
        _entries.Add(new MutableEntry(kind, card.Title ?? request.ToolName, Card: card));
    }

    /// <summary>
    /// Closes the turn: stamps the last reply, withdraws unanswered cards and notes an interruption or failure.
    /// </summary>
    private void CompleteTurnLocked(TurnCompletedEvent done)
    {
        _blocks.Clear();
        CloseActivityLocked();
        StampLastAssistantTimeLocked();
        WithdrawPendingCardsLocked();

        if (done.Result.Interrupted)
        {
            _entries.Add(new MutableEntry("notice", "Interrupted"));
        }
        else if (done.Result.IsError)
        {
            _entries.Add(new MutableEntry("error", done.Result.ErrorMessage ?? "The turn failed."));
        }
    }

    /// <summary>
    /// Stamps the newest assistant entry with the current time.
    /// </summary>
    private void StampLastAssistantTimeLocked()
    {
        for (var i = _entries.Count - 1; i >= 0; i--)
        {
            if (_entries[i].Kind == "assistant")
            {
                _entries[i].TimeUtc = DateTime.UtcNow;
                break;
            }
        }
    }

    /// <summary>
    /// Marks every card that is still pending as withdrawn.
    /// </summary>
    private void WithdrawPendingCardsLocked()
    {
        foreach (var entry in _entries)
        {
            if (entry.Card is { Pending: true } pending)
            {
                entry.Card = pending with { Pending = false, Answer = WithdrawnAnswer };
            }
        }
    }

    /// <summary>
    /// Builds the card for a permission request.
    /// </summary>
    private static ChatCard BuildCard(PermissionRequest req)
    {
        var title = req.Title ?? req.DisplayName ?? req.ToolName;
        var detail = SummarizeInput(req.Input);
        return new ChatCard(
            Id: req.RequestId,
            Pending: true,
            Title: title,
            Detail: detail,
            Description: req.Description ?? req.DecisionReason,
            CanAllowForSession: !req.SuppressAllowForSession,
            AllowText: "Allow",
            DenyText: "Deny",
            Answer: null,
            Questions: null);
    }

    #endregion

    #region Reading

    /// <summary>
    /// Returns the newest assistant reply or user prompt, clipped, for the session list.
    /// </summary>
    public string GetLastLine()
    {
        lock (_lock)
        {
            for (var i = _entries.Count - 1; i >= 0; i--)
            {
                var e = _entries[i];
                var text = e.Text;
                if (e.Kind == "assistant" && text.Length > 0) return Clip(text, 200);

                if (e.Kind == "user")
                {
                    var summary = text.Length > 0 ? text
                        : e.AttachedFiles is { Count: > 0 } ? string.Join(", ", e.AttachedFiles)
                        : e.Images is { Count: 1 } ? "Image"
                        : e.Images is { Count: > 1 } ? $"{e.Images.Count} images"
                        : "";
                    if (summary.Length > 0) return Clip("You: " + summary, 200);
                }
            }

            return "";
        }
    }

    /// <summary>
    /// Returns up to <paramref name="limit"/> entries that end before the entry index <paramref name="before"/> (the newest when null).
    /// </summary>
    public ChatPage GetPage(
        int? before,
        int limit,
        string state,
        int queued,
        bool thinkingInFull = false)
    {
        lock (_lock)
        {
            var clampedLimit = Math.Clamp(limit, 1, 200);
            var end = before is { } b ? Math.Clamp(b, 0, _entries.Count) : _entries.Count;
            var start = Math.Max(0, end - clampedLimit);

            var pageEntries = new List<ChatEntry>(end - start);
            for (var i = start; i < end; i++)
            {
                var m = _entries[i];
                if (m.Kind == "thinking" && string.IsNullOrWhiteSpace(m.Text)) continue;

                pageEntries.Add(ToChatEntry(i, m));
            }

            return new ChatPage(
                State: state,
                Queued: queued,
                Total: _entries.Count,
                Entries: pageEntries,
                Generation: _generation,
                Loading: false,
                ThinkingInFull: thinkingInFull);
        }
    }

    /// <summary>
    /// Projects one entry into the shape clients receive.
    /// </summary>
    private static ChatEntry ToChatEntry(int index, MutableEntry m)
    {
        IReadOnlyList<ChatStep>? steps = m.Steps is { Count: > 0 }
            ? m.Steps.Select(s => new ChatStep(s.Kind, s.Title, s.Detail, s.Failed)).ToList()
            : null;

        var text = m.Kind == "activity" && m.Steps is { Count: > 0 }
            ? SummarizeActivity(m.Steps)
            : Clip(m.Text, MaxText);

        return new ChatEntry(
            Index: index,
            Kind: m.Kind,
            Text: text,
            From: m.From,
            Card: m.Card,
            Steps: steps,
            Files: m.Files,
            Images: m.Images,
            AttachedFiles: m.AttachedFiles,
            TimeUtc: m.TimeUtc);
    }

    /// <summary>
    /// Names an activity group after the number of tools it used.
    /// </summary>
    private static string SummarizeActivity(List<MutableStep> steps)
    {
        var toolCount = steps.Count(s => s.Kind == "tool");
        if (toolCount == 0) return "Thought";

        return toolCount == 1 ? "Used 1 tool" : $"Used {toolCount} tools";
    }

    #endregion

    #region Entry building

    /// <summary>
    /// The input properties that best describe a tool call, in the order they are tried.
    /// </summary>
    private static readonly string[] SummaryKeys = ["command", "file_path", "path", "pattern", "query", "url", "description"];

    /// <summary>
    /// Ends the open activity, so the next tool call starts a new group.
    /// </summary>
    private void CloseActivityLocked() => _openActivity = null;

    /// <summary>
    /// Adds a thinking step to the open activity, opening one if needed.
    /// </summary>
    private void AddThinkingStepLocked(string text)
    {
        _openActivity ??= CreateActivityLocked();
        _openActivity.Steps!.Add(new MutableStep("thinking", "Thinking", Clip(OneLine(text), 240), false));
    }

    /// <summary>
    /// Adds a tool step to the open activity, or fills in the input of a step that already exists.
    /// </summary>
    private void AddToolCallLocked(string toolUseId, string name, JsonElement input)
    {
        var cloned = input.ValueKind == JsonValueKind.Undefined ? default : input.Clone();
        if (_toolSteps.TryGetValue(toolUseId, out var existing))
        {
            if (input.ValueKind == JsonValueKind.Object)
            {
                existing.Step.Detail = SummarizeInput(input);
                _toolCalls[toolUseId] = (name, cloned);
            }

            return;
        }

        _openActivity ??= CreateActivityLocked();
        var step = new MutableStep("tool", name, SummarizeInput(input), false);
        _openActivity.Steps!.Add(step);
        _toolSteps[toolUseId] = (_openActivity, step);
        _toolCalls[toolUseId] = (name, cloned);
    }

    /// <summary>
    /// Records whether a tool call failed and projects sent files for <c>SendUserFile</c> and Nomad's <c>send_file</c>.
    /// </summary>
    private void CompleteToolCallLocked(string toolUseId, bool isError, string? resultText, bool fromHistory)
    {
        if (_toolSteps.TryGetValue(toolUseId, out var existing))
        {
            existing.Step.Failed = isError;
        }

        if (isError || !_toolCalls.TryGetValue(toolUseId, out var call)) return;

        if (string.Equals(call.Name, "SendUserFile", StringComparison.Ordinal))
        {
            var paths = ExtractSendUserFilePaths(call.Input, _workingDirectory);
            if (paths.Count > 0) AddSentFilesLocked(paths, ExtractInputString(call.Input, "caption"));
        }
        else if (IsNomadSendFile(call.Name))
        {
            ProjectNomadSendFileLocked(toolUseId, call.Input, resultText, fromHistory);
        }
    }

    /// <summary>
    /// Pairs a completed Nomad <c>send_file</c> call with any live shown copy, indexes it, and appends it on history load.
    /// </summary>
    private void ProjectNomadSendFileLocked(string toolUseId, JsonElement input, string? resultText, bool fromHistory)
    {
        var kept = ExtractKeptCopyPath(resultText);
        var shown = fromHistory ? -1 : FindPendingSentFileLocked(kept, input);
        if (shown >= 0)
        {
            kept = _pendingShownSentFiles[shown];
            _pendingShownSentFiles.RemoveAt(shown);
        }

        if (!string.IsNullOrEmpty(_sessionId))
        {
            if (kept is not null) SentFileIndex.Record(_sessionId, toolUseId, kept);
            else kept = SentFileIndex.Find(_sessionId, toolUseId);
        }

        if (shown < 0 && kept is not null && File.Exists(kept))
        {
            AddSentFilesLocked([kept], ExtractInputString(input, "caption"));
        }
    }

    /// <summary>
    /// Finds the index in <see cref="_pendingShownSentFiles"/> matching a live <c>send_file</c> tool result, or -1 if none.
    /// </summary>
    private int FindPendingSentFileLocked(string? kept, JsonElement input)
    {
        if (kept is not null)
        {
            return _pendingShownSentFiles.FindIndex(f => string.Equals(f, kept, StringComparison.OrdinalIgnoreCase));
        }

        if (ExtractInputString(input, "path") is { } given)
        {
            var givenName = Path.GetFileName(given);
            return _pendingShownSentFiles.FindIndex(f => string.Equals(Path.GetFileName(f), givenName, StringComparison.OrdinalIgnoreCase));
        }

        return _pendingShownSentFiles.Count == 1 ? 0 : -1;
    }

    /// <summary>
    /// Whether <paramref name="toolName"/> is Nomad's MCP <c>send_file</c> tool under any server naming convention.
    /// </summary>
    private static bool IsNomadSendFile(string toolName) =>
        string.Equals(toolName, $"mcp__{ChatBridge.ServerName}__{AgentTools.SendFileName}", StringComparison.Ordinal)
        || string.Equals(toolName, $"mcp_{ChatBridge.ServerName}_{AgentTools.SendFileName}", StringComparison.Ordinal)
        || string.Equals(toolName, $"mcp__nomad_session__{AgentTools.SendFileName}", StringComparison.Ordinal);

    /// <summary>
    /// Extracts full file paths from a <c>SendUserFile</c> input object, resolving relative paths against <paramref name="cwd"/>.
    /// </summary>
    private static List<string> ExtractSendUserFilePaths(JsonElement input, string? cwd)
    {
        var paths = new List<string>();
        if (input.ValueKind != JsonValueKind.Object
            || !input.TryGetProperty("files", out var list)
            || list.ValueKind != JsonValueKind.Array)
        {
            return paths;
        }

        foreach (var entry in list.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.String || entry.GetString() is not { Length: > 0 } path) continue;

            try
            {
                var full = !Path.IsPathRooted(path) && !string.IsNullOrEmpty(cwd)
                    ? Path.GetFullPath(Path.Combine(cwd, path))
                    : Path.GetFullPath(path);
                paths.Add(full);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
            }
        }

        return paths;
    }

    /// <summary>
    /// Returns a string property from a JSON object input, or null when missing or not a string.
    /// </summary>
    private static string? ExtractInputString(JsonElement input, string property) =>
        input.ValueKind == JsonValueKind.Object
        && input.TryGetProperty(property, out var val)
        && val.ValueKind == JsonValueKind.String
            ? val.GetString()
            : null;

    /// <summary>
    /// Parses the kept-copy path from a <c>send_file</c> tool result, ensuring it sits inside the kept sent-files folder.
    /// </summary>
    private static string? ExtractKeptCopyPath(string? resultText)
    {
        if (string.IsNullOrEmpty(resultText)) return null;

        var at = resultText.IndexOf(AgentTools.KeptMarker, StringComparison.Ordinal);
        if (at < 0) return null;

        var path = resultText[(at + AgentTools.KeptMarker.Length)..].Split('\n')[0].Trim();
        var root = Path.GetFullPath(Path.Combine(AgentTools.KeptRoot, "sent")) + Path.DirectorySeparatorChar;
        try
        {
            var full = Path.GetFullPath(path);
            return full.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? full : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    /// <summary>
    /// Adds an empty activity entry that collects steps.
    /// </summary>
    private MutableEntry CreateActivityLocked()
    {
        var entry = new MutableEntry("activity", "", Steps: []);
        _entries.Add(entry);
        return entry;
    }

    /// <summary>
    /// Picks the most telling property of a tool input (a command, a path, a query) as a one-line detail.
    /// </summary>
    private static string? SummarizeInput(JsonElement input)
    {
        if (input.ValueKind != JsonValueKind.Object) return null;

        foreach (var key in SummaryKeys)
        {
            if (!input.TryGetProperty(key, out var prop) || prop.ValueKind != JsonValueKind.String) continue;

            var value = prop.GetString();
            if (!string.IsNullOrWhiteSpace(value)) return Clip(OneLine(value), 200);
        }

        return null;
    }

    /// <summary>
    /// Joins the lines of a text with spaces.
    /// </summary>
    private static string OneLine(string text) => text.ReplaceLineEndings(" ").Trim();

    /// <summary>
    /// Cuts a text to <paramref name="max"/> characters and marks the cut with an ellipsis.
    /// </summary>
    private static string Clip(string text, int max) =>
        text.Length <= max ? text : text[..max] + "…";

    #endregion

    #region Mutable types

    /// <summary>
    /// One transcript entry whose text and card can still change while it streams.
    /// </summary>
    private sealed class MutableEntry(
        string kind,
        string text,
        string? From = null,
        ChatCard? Card = null,
        List<MutableStep>? Steps = null,
        ChatSentFiles? Files = null,
        IReadOnlyList<string>? SentPaths = null,
        IReadOnlyList<string>? Images = null,
        IReadOnlyList<string>? AttachedFiles = null,
        DateTime? TimeUtc = null)
    {
        /// <summary>
        /// The text so far, appended to as it streams.
        /// </summary>
        private readonly StringBuilder _text = new(text);

        /// <summary>
        /// What the entry is: user, assistant, thinking, notice, error, activity, permission or question.
        /// </summary>
        public string Kind { get; } = kind;

        /// <summary>
        /// The text so far.
        /// </summary>
        public string Text => _text.ToString();

        /// <summary>
        /// Who sent a user prompt, when it did not come from this PC.
        /// </summary>
        public string? From { get; } = From;

        /// <summary>
        /// The permission or question card, until it is answered.
        /// </summary>
        public ChatCard? Card { get; set; } = Card;

        /// <summary>
        /// The steps of an activity entry.
        /// </summary>
        public List<MutableStep>? Steps { get; } = Steps;

        /// <summary>
        /// The files a notice offers for download.
        /// </summary>
        public ChatSentFiles? Files { get; } = Files;

        /// <summary>
        /// The local paths of the files a notice offers for download.
        /// </summary>
        public IReadOnlyList<string>? SentPaths { get; } = SentPaths;

        /// <summary>
        /// Inline base64-encoded user prompt images projected on history pages.
        /// </summary>
        public IReadOnlyList<string>? Images { get; } = Images;

        /// <summary>
        /// Names of attached files or oversized images shown as chips on user prompts.
        /// </summary>
        public IReadOnlyList<string>? AttachedFiles { get; } = AttachedFiles;

        /// <summary>
        /// When the entry was written, if known.
        /// </summary>
        public DateTime? TimeUtc { get; set; } = TimeUtc;

        /// <summary>
        /// Appends streamed text.
        /// </summary>
        public void AppendText(string delta) => _text.Append(delta);

        /// <summary>
        /// Replaces the text.
        /// </summary>
        public void SetText(string value)
        {
            _text.Clear();
            _text.Append(value);
        }
    }

    /// <summary>
    /// One step (a tool call or a thought) of an activity entry.
    /// </summary>
    private sealed class MutableStep(string kind, string title, string? detail, bool failed)
    {
        /// <summary>
        /// Whether the step is a tool call or thinking.
        /// </summary>
        public string Kind { get; } = kind;

        /// <summary>
        /// The tool name, or "Thinking".
        /// </summary>
        public string Title { get; } = title;

        /// <summary>
        /// A one-line summary of the tool input or the thought.
        /// </summary>
        public string? Detail { get; set; } = detail;

        /// <summary>
        /// Whether the tool call failed.
        /// </summary>
        public bool Failed { get; set; } = failed;
    }

    #endregion
}
