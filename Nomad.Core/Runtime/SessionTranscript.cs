using System.Text;
using System.Text.Json;
using Nomad.Core.Agents;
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
    private const int MaxText = 12_000;
    private readonly Lock _lock = new();
    private readonly List<MutableEntry> _entries = [];
    private readonly Dictionary<(string MessageId, int Index), MutableEntry> _blocks = [];
    private readonly Dictionary<string, (MutableEntry Group, MutableStep Step)> _toolSteps = new(StringComparer.Ordinal);
    private MutableEntry? _openActivity;
    private int _generation;
    private bool _historyLoaded;

    public int Generation { get { lock (_lock) return _generation; } }

    public int Count { get { lock (_lock) return _entries.Count; } }

    public bool IsHistoryLoaded { get { lock (_lock) return _historyLoaded; } }

    /// <summary>Marks history as loaded for a brand-new session so lazy hydration never re-merges its own disk transcript.</summary>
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
            _openActivity = null;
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
            if (_historyLoaded)
            {
                return false;
            }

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

            if (existingLive.Count > 0 && existingLive[0].Kind == "user")
            {
                var livePrompt = existingLive[0].Text.Trim();
                for (var i = _entries.Count - 1; i >= 0; i--)
                {
                    if (_entries[i].Kind == "user")
                    {
                        if (string.Equals(_entries[i].Text.Trim(), livePrompt, StringComparison.Ordinal))
                        {
                            _entries.RemoveRange(i, _entries.Count - i);
                        }

                        break;
                    }
                }
            }

            _entries.AddRange(existingLive);
            _openActivity = existingActivity;
            _generation++;
            _historyLoaded = true;
            return true;
        }
    }

    private void AppendHistoryLocked(SessionHistory history)
    {
        foreach (var item in history.Items)
        {
            switch (item)
            {
                case HistoryUserMessage u:
                    CloseActivityLocked();
                    _entries.Add(new MutableEntry("user", u.Text, TimeUtc: u.TimestampUtc));
                    break;

                case HistoryAssistantText t when !string.IsNullOrWhiteSpace(t.Text):
                    CloseActivityLocked();
                    _entries.Add(new MutableEntry("assistant", t.Text, TimeUtc: t.TimestampUtc));
                    break;

                case HistoryThinking th when !string.IsNullOrWhiteSpace(th.Text):
                    if (_openActivity is not null)
                    {
                        AddThinkingStepLocked(th.Text);
                    }
                    else
                    {
                        _entries.Add(new MutableEntry("thinking", th.Text));
                    }

                    break;

                case HistoryToolCall tc:
                    AddToolCallLocked(tc.ToolUseId, tc.Name, tc.Input);
                    break;

                case HistoryToolResult tr:
                    CompleteToolCallLocked(tr.ToolUseId, tr.IsError);
                    break;

                case HistoryNotice n when !string.IsNullOrWhiteSpace(n.Text):
                    CloseActivityLocked();
                    _entries.Add(new MutableEntry("notice", n.Text));
                    break;
            }
        }

        CloseActivityLocked();
    }

    public void RecordUserPrompt(string text, string? from = null)
    {
        lock (_lock)
        {
            CloseActivityLocked();
            _entries.Add(new MutableEntry("user", text, From: from, TimeUtc: DateTime.UtcNow));
        }
    }

    public void RecordNotice(string text)
    {
        lock (_lock)
        {
            CloseActivityLocked();
            _entries.Add(new MutableEntry("notice", text));
        }
    }

    public void RecordSentFile(string path, string? caption)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        var name = Path.GetFileName(path);
        var ext = Path.GetExtension(name);
        var isImage = ext.Equals(".png", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".gif", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".webp", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".bmp", StringComparison.OrdinalIgnoreCase);

        var text = string.IsNullOrWhiteSpace(caption) ? name : $"{caption}: {name}";
        var files = new ChatSentFiles(caption ?? "", [new ChatSentFile(name, isImage)]);

        lock (_lock)
        {
            CloseActivityLocked();
            _entries.Add(new MutableEntry("notice", text, Files: files, SentPaths: [path], TimeUtc: DateTime.UtcNow));
        }
    }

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

    public void MarkPermissionAnswered(string requestId, string answerSummary)
    {
        lock (_lock)
        {
            for (var i = _entries.Count - 1; i >= 0; i--)
            {
                if (_entries[i].Card is { Pending: true } card && string.Equals(card.Id, requestId, StringComparison.Ordinal))
                {
                    _entries[i].Card = card with { Pending = false, Answer = answerSummary };
                    break;
                }
            }
        }
    }

    public void Apply(AgentEvent e)
    {
        lock (_lock)
        {
            switch (e)
            {
                case RemotePromptEvent remote when !TaskNotification.TryParse(remote.Text, out _):
                    CloseActivityLocked();
                    _entries.Add(new MutableEntry("user", remote.Text, From: "Remote", TimeUtc: DateTime.UtcNow));
                    break;

                case BlockStartedEvent b when b.ParentToolUseId is null:
                    if (b.Kind == AgentBlockKind.Text)
                    {
                        CloseActivityLocked();
                        var entry = new MutableEntry("assistant", "");
                        _entries.Add(entry);
                        _blocks[(b.MessageId, b.Index)] = entry;
                    }
                    else if (b.Kind == AgentBlockKind.Thinking)
                    {
                        CloseActivityLocked();
                        var entry = new MutableEntry("thinking", "");
                        _entries.Add(entry);
                        _blocks[(b.MessageId, b.Index)] = entry;
                    }
                    else if (b.Kind == AgentBlockKind.ToolUse && b.ToolUseId is { } id && b.ToolName is { } name)
                    {
                        AddToolCallLocked(id, name, default);
                    }

                    break;

                case TextDeltaEvent td when td.ParentToolUseId is null:
                    if (!_blocks.TryGetValue((td.MessageId, td.Index), out var textEntry))
                    {
                        CloseActivityLocked();
                        textEntry = new MutableEntry("assistant", "");
                        _entries.Add(textEntry);
                        _blocks[(td.MessageId, td.Index)] = textEntry;
                    }

                    textEntry.AppendText(td.Text);
                    break;

                case ThinkingDeltaEvent thd when thd.ParentToolUseId is null:
                    if (!_blocks.TryGetValue((thd.MessageId, thd.Index), out var thinkEntry))
                    {
                        CloseActivityLocked();
                        thinkEntry = new MutableEntry("thinking", "");
                        _entries.Add(thinkEntry);
                        _blocks[(thd.MessageId, thd.Index)] = thinkEntry;
                    }

                    thinkEntry.AppendText(thd.Text);
                    break;

                case BlockCompletedEvent bc when bc.ParentToolUseId is null:
                    if (_blocks.TryGetValue((bc.MessageId, bc.Index), out var completed) && bc.Text is { } finalText)
                    {
                        completed.SetText(finalText);
                    }

                    break;

                case ToolCallEvent call when call.ParentToolUseId is null:
                    AddToolCallLocked(call.ToolUseId, call.Name, call.Input);
                    break;

                case ToolResultEvent result when result.ParentToolUseId is null:
                    CompleteToolCallLocked(result.ToolUseId, result.IsError);
                    break;

                case PermissionRequestedEvent p:
                    CloseActivityLocked();
                    var card = BuildCard(p.Request);
                    var kind = card.Questions is { Count: > 0 } ? "question" : "permission";
                    _entries.Add(new MutableEntry(kind, card.Title ?? p.Request.ToolName, Card: card));
                    break;

                case PermissionCancelledEvent pc:
                    MarkPermissionAnsweredLocked(pc.RequestId, "Request withdrawn");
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
                    _blocks.Clear();
                    CloseActivityLocked();
                    for (var i = _entries.Count - 1; i >= 0; i--)
                    {
                        if (_entries[i].Kind == "assistant")
                        {
                            _entries[i].TimeUtc = DateTime.UtcNow;
                            break;
                        }
                    }

                    foreach (var entry in _entries)
                    {
                        if (entry.Card is { Pending: true } pending)
                        {
                            entry.Card = pending with { Pending = false, Answer = "Request withdrawn" };
                        }
                    }

                    if (done.Result.Interrupted)
                    {
                        _entries.Add(new MutableEntry("notice", "Interrupted"));
                    }
                    else if (done.Result.IsError)
                    {
                        _entries.Add(new MutableEntry("error", done.Result.ErrorMessage ?? "The turn failed."));
                    }

                    break;
            }
        }
    }

    public string GetLastLine()
    {
        lock (_lock)
        {
            for (var i = _entries.Count - 1; i >= 0; i--)
            {
                var e = _entries[i];
                var text = e.Text;
                if (e.Kind == "assistant" && text.Length > 0)
                {
                    return Clip(text, 200);
                }

                if (e.Kind == "user" && text.Length > 0)
                {
                    return Clip("You: " + text, 200);
                }
            }

            return "";
        }
    }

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
                if (m.Kind == "thinking" && string.IsNullOrWhiteSpace(m.Text))
                {
                    continue;
                }

                IReadOnlyList<ChatStep>? steps = m.Steps is { Count: > 0 }
                    ? m.Steps.Select(s => new ChatStep(s.Kind, s.Title, s.Detail, s.Failed)).ToList()
                    : null;

                var toolCount = m.Steps?.Count(s => s.Kind == "tool") ?? 0;
                var text = m.Kind == "activity" && m.Steps is { Count: > 0 }
                    ? (toolCount == 0 ? "Thought" : toolCount == 1 ? "Used 1 tool" : $"Used {toolCount} tools")
                    : Clip(m.Text, MaxText);

                pageEntries.Add(new ChatEntry(
                    Index: i,
                    Kind: m.Kind,
                    Text: text,
                    From: m.From,
                    Card: m.Card,
                    Steps: steps,
                    Files: m.Files,
                    TimeUtc: m.TimeUtc));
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

    private void CloseActivityLocked() => _openActivity = null;

    private void AddThinkingStepLocked(string text)
    {
        _openActivity ??= CreateActivityLocked();
        _openActivity.Steps!.Add(new MutableStep("thinking", "Thinking", Clip(OneLine(text), 240), false));
    }

    private void AddToolCallLocked(string toolUseId, string name, JsonElement input)
    {
        if (_toolSteps.TryGetValue(toolUseId, out var existing))
        {
            if (input.ValueKind == JsonValueKind.Object)
            {
                existing.Step.Detail = SummarizeInput(input);
            }

            return;
        }

        _openActivity ??= CreateActivityLocked();
        var step = new MutableStep("tool", name, SummarizeInput(input), false);
        _openActivity.Steps!.Add(step);
        _toolSteps[toolUseId] = (_openActivity, step);
    }

    private void CompleteToolCallLocked(string toolUseId, bool isError)
    {
        if (_toolSteps.TryGetValue(toolUseId, out var existing))
        {
            existing.Step.Failed = isError;
        }
    }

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

    private MutableEntry CreateActivityLocked()
    {
        var entry = new MutableEntry("activity", "", Steps: []);
        _entries.Add(entry);
        return entry;
    }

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

    private static string? SummarizeInput(JsonElement input)
    {
        if (input.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var key in new[] { "command", "file_path", "path", "pattern", "query", "url", "description" })
        {
            if (input.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.String)
            {
                var value = prop.GetString();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    return Clip(OneLine(value), 200);
                }
            }
        }

        return null;
    }

    private static string OneLine(string text) => text.ReplaceLineEndings(" ").Trim();

    private static string Clip(string text, int max) =>
        text.Length <= max ? text : text[..max] + "…";

    private sealed class MutableEntry(
        string kind,
        string text,
        string? From = null,
        ChatCard? Card = null,
        List<MutableStep>? Steps = null,
        ChatSentFiles? Files = null,
        IReadOnlyList<string>? SentPaths = null,
        DateTime? TimeUtc = null)
    {
        private readonly StringBuilder _text = new(text);

        public string Kind { get; } = kind;
        public string Text => _text.ToString();
        public string? From { get; } = From;
        public ChatCard? Card { get; set; } = Card;
        public List<MutableStep>? Steps { get; } = Steps;
        public ChatSentFiles? Files { get; } = Files;
        public IReadOnlyList<string>? SentPaths { get; } = SentPaths;
        public DateTime? TimeUtc { get; set; } = TimeUtc;

        public void AppendText(string delta) => _text.Append(delta);

        public void SetText(string value)
        {
            _text.Clear();
            _text.Append(value);
        }
    }

    private sealed class MutableStep(string kind, string title, string? detail, bool failed)
    {
        public string Kind { get; } = kind;
        public string Title { get; } = title;
        public string? Detail { get; set; } = detail;
        public bool Failed { get; set; } = failed;
    }
}
