using System.Collections.Concurrent;
using System.Text.Json;
using Nomad.Core.Agents;
using Nomad.Core.Antigravity;
using Nomad.Core.Protocol;
using Nomad.Core.Runtime;
using Nomad.Core.Sessions;
using Nomad.Core.Settings;
using Nomad.Hub.Contracts;

namespace Nomad.Core.Hub;

/// <summary>
/// Headless (Avalonia-free) phone/browser host running inside <c>Nomad.Daemon</c>.
/// Publishes the board of live and recent idle sessions to <see cref="HubClient"/> and answers
/// transcript, input, settings, new-chat, and file requests directly against <see cref="SessionHost"/>
/// so phones and browsers stay connected even when <c>Nomad.App</c> closes or restarts.
/// </summary>
public sealed class DaemonMobileHost : IAsyncDisposable
{
    private static readonly TimeSpan BoardInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan KeepPhoneFiles = TimeSpan.FromDays(30);
    private const int ClosedShown = 40;
    private const int MaxCachedTranscripts = 16;
    private const int MaxHandledIds = 64;
    private const string NotSharing = "not sharing";

    private static readonly HashSet<string> DeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp",
    };

    private readonly SessionHost _host;
    private readonly SessionStore _store;
    private readonly HubClient _client;
    private readonly string _settingsPath;
    private readonly Func<NomadSettings> _getSettings;
    private readonly Func<Action<NomadSettings>, bool> _mutateSettings;
    private readonly Func<bool> _enabled;
    private readonly SentFileShare _sentFiles;

    private readonly CancellationTokenSource _cts = new();
    private readonly Task _boardLoop;
    private readonly SemaphoreSlim _publishGate = new(1, 1);

    private readonly Lock _cacheLock = new();
    private readonly Dictionary<string, (DateTime WriteUtc, SessionTranscript Transcript)> _closedTranscripts = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<string> _closedLru = new();

    private readonly Lock _idempotencyLock = new();
    private readonly Dictionary<string, Task<ChatInputResult>> _handledInputs = new(StringComparer.Ordinal);
    private readonly Queue<string> _handledInputOrder = new();
    private readonly Dictionary<string, Task<NewChatResult>> _handledStarts = new(StringComparer.Ordinal);
    private readonly Queue<string> _handledStartOrder = new();

    private readonly Lock _closedListLock = new();
    private List<SessionSummary> _closedCache = [];
    private DateTime _closedScannedUtc;
    private bool _storeCacheWarmed;

    private volatile string? _lastBoard;
    private bool _disposed;

    public DaemonMobileHost(
        SessionHost host,
        SessionStore store,
        HubClient client,
        string settingsPath,
        Func<NomadSettings> getSettings,
        Func<Action<NomadSettings>, bool> mutateSettings,
        Func<bool> enabled)
    {
        _host = host;
        _store = store;
        _client = client;
        _settingsPath = settingsPath;
        _getSettings = getSettings;
        _mutateSettings = mutateSettings;
        _enabled = enabled;
        _sentFiles = new SentFileShare((slot, content, name, length, ct) => client.UploadSentFileAsync(slot, content, name, length, ct));

        client.HistoryRequested = PageAsync;
        client.InputRequested = ApplyAsync;
        client.SettingsRequested = SettingsOfAsync;
        client.NewChatOptionsRequested = NewChatOptionsAsync;
        client.StartRequested = StartAsync;
        client.FileRequested = SentFileAsync;
        client.ConnectionChanged += OnConnectionChanged;

        _ = Task.Run(SweepPhoneFiles);
        _boardLoop = Task.Run(BoardLoopAsync);
    }

    public void InvalidateBoard() => _lastBoard = null;

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _client.ConnectionChanged -= OnConnectionChanged;
        _client.HistoryRequested = null;
        _client.InputRequested = null;
        _client.SettingsRequested = null;
        _client.NewChatOptionsRequested = null;
        _client.StartRequested = null;
        _client.FileRequested = null;

        await _cts.CancelAsync().ConfigureAwait(false);
        try
        {
            await _boardLoop.ConfigureAwait(false);
        }
        catch (Exception)
        {
        }

        _cts.Dispose();
        _publishGate.Dispose();
    }

    private void OnConnectionChanged(bool up) => _lastBoard = null;

    // ------------------------------------------------------------------ board publishing

    private async Task BoardLoopAsync()
    {
        using var timer = new PeriodicTimer(BoardInterval);
        try
        {
            await PublishOnceAsync().ConfigureAwait(false);
            while (await timer.WaitForNextTickAsync(_cts.Token).ConfigureAwait(false))
            {
                await PublishOnceAsync().ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task PublishOnceAsync()
    {
        if (!_client.IsConnected || _disposed)
        {
            return;
        }

        if (!await _publishGate.WaitAsync(0).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            var sharing = _enabled();
            List<BoardChat> chats = sharing ? BuildBoardChats() : [];
            var json = sharing ? JsonSerializer.Serialize(chats, HubJson.Default.IReadOnlyListBoardChat) : NotSharing;
            if (json == _lastBoard)
            {
                return;
            }

            if (sharing)
            {
                await _client.BoardPublishAsync(chats, _cts.Token).ConfigureAwait(false);
            }
            else
            {
                await WithdrawAsync().ConfigureAwait(false);
            }

            _lastBoard = json;
        }
        catch (Exception)
        {
            // Never let a transient publish or board-building error permanently kill the board loop.
        }
        finally
        {
            _publishGate.Release();
        }
    }

    private async Task WithdrawAsync()
    {
        try
        {
            await _client.BoardWithdrawAsync(_cts.Token).ConfigureAwait(false);
        }
        catch (Microsoft.AspNetCore.SignalR.HubException e) when (e.Message.Contains("Method does not exist", StringComparison.OrdinalIgnoreCase))
        {
            await _client.BoardPublishAsync([], _cts.Token).ConfigureAwait(false);
        }
    }

    private List<BoardChat> BuildBoardChats()
    {
        var settings = _getSettings();
        var archived = new HashSet<string>(settings.ArchivedSessions, StringComparer.Ordinal);
        var pinned = new HashSet<string>(settings.PinnedSessions, StringComparer.Ordinal);
        var liveIds = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<BoardChat>();

        foreach (var runtime in _host.ListRuntimes())
        {
            var id = runtime.SessionId;
            if (string.IsNullOrWhiteSpace(id) || archived.Contains(id))
            {
                continue;
            }

            liveIds.Add(id);
            var snap = runtime.GetSnapshot();
            var title = ResolveTitle(runtime.Backend, id, snap.WorkingDirectory, settings);
            var state = RuntimeState(snap);
            var waiting = RuntimeWaiting(snap);
            var lastLine = runtime.Transcript.GetLastLine();
            var queued = snap.QueuedPrompts;

            result.Add(new BoardChat(
                Backend: runtime.Backend,
                SessionId: id,
                Title: title,
                Agent: AgentBackends.Name(runtime.Backend),
                Folder: snap.WorkingDirectory,
                State: state,
                Waiting: waiting,
                LastLine: Clip(lastLine, 200),
                LastActivityUtc: snap.LastActivityUtc,
                Queued: queued.Count));
        }

        var unpinnedAdded = 0;
        var closedSessions = GetRecentClosedSessions(settings)
            .OrderByDescending(c => pinned.Contains(c.SessionId))
            .ThenByDescending(c => c.LastActivityUtc);

        foreach (var closed in closedSessions)
        {
            if (liveIds.Contains(closed.SessionId) || archived.Contains(closed.SessionId))
            {
                continue;
            }

            var isPinned = pinned.Contains(closed.SessionId);
            if (!isPinned && unpinnedAdded >= ClosedShown)
            {
                continue;
            }

            result.Add(new BoardChat(
                Backend: closed.Backend,
                SessionId: closed.SessionId,
                Title: ResolveSummaryTitle(closed),
                Agent: AgentBackends.Name(closed.Backend),
                Folder: closed.WorkingDirectory,
                State: "closed",
                Waiting: null,
                LastLine: "",
                LastActivityUtc: closed.LastActivityUtc,
                Queued: 0));

            if (!isPinned)
            {
                unpinnedAdded++;
            }
        }

        return result;
    }

    private List<SessionSummary> GetRecentClosedSessions(NomadSettings settings)
    {
        lock (_closedListLock)
        {
            if (DateTime.UtcNow - _closedScannedUtc < TimeSpan.FromSeconds(15) && _closedCache.Count > 0)
            {
                return _closedCache;
            }
        }

        var combined = new List<SessionSummary>();
        try
        {
            if (!_storeCacheWarmed)
            {
                _storeCacheWarmed = true;
                _store.LoadCache();
            }

            combined.AddRange(_store.Scan());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        foreach (var agy in settings.AntigravitySessions.Values)
        {
            combined.Add(agy);
        }

        combined.Sort((a, b) => b.LastActivityUtc.CompareTo(a.LastActivityUtc));

        lock (_closedListLock)
        {
            _closedCache = combined;
            _closedScannedUtc = DateTime.UtcNow;
            return _closedCache;
        }
    }

    private string ResolveTitle(string backend, string sessionId, string? folder, NomadSettings settings)
    {
        if (settings.AntigravitySessions.TryGetValue(sessionId, out var agy) && !string.IsNullOrWhiteSpace(agy.Title))
        {
            return ResolveSummaryTitle(agy);
        }

        lock (_closedListLock)
        {
            var match = _closedCache.FirstOrDefault(s => string.Equals(s.SessionId, sessionId, StringComparison.Ordinal));
            if (match is not null)
            {
                return ResolveSummaryTitle(match);
            }
        }

        if (!string.IsNullOrWhiteSpace(folder))
        {
            return Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) is { Length: > 0 } name
                ? name
                : folder;
        }

        return AgentBackends.Name(backend);
    }

    private static string ResolveSummaryTitle(SessionSummary summary)
    {
        if (!string.IsNullOrWhiteSpace(summary.Title))
        {
            var oneLine = summary.Title.ReplaceLineEndings(" ").Trim();
            return Clip(oneLine, 80);
        }

        return string.IsNullOrWhiteSpace(summary.WorkingDirectory)
            ? AgentBackends.Name(summary.Backend)
            : Path.GetFileName(summary.WorkingDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
    }

    private static string RuntimeState(SessionSnapshot s) =>
        s.PendingPermissions.Count > 0 ? "waiting"
        : s.IsTurnRunning ? "working"
        : s.IsProcessRunning ? "idle"
        : "stopped";

    private static string? RuntimeWaiting(SessionSnapshot s)
    {
        if (s.PendingPermissions.Count == 0)
        {
            return null;
        }

        var first = s.PendingPermissions[0];
        if (string.Equals(first.ToolName, "AskUserQuestion", StringComparison.OrdinalIgnoreCase))
        {
            return "A question";
        }

        return Clip(first.Title ?? first.DisplayName ?? first.ToolName, 120);
    }

    // ------------------------------------------------------------------ transcript pages

    private async Task<ChatPage> PageAsync(string backend, string id, int? before, int limit)
    {
        if (!_enabled())
        {
            throw new InvalidOperationException("This PC isn't sharing its chats right now.");
        }

        if (!IsSafeSessionId(id))
        {
            throw new InvalidOperationException("Invalid chat identifier.");
        }

        var settings = _getSettings();
        var normalized = AgentBackends.Normalize(backend);
        var thinkingInFull = settings.ShowThinking;

        if (FindLiveRuntime(normalized, id) is { } runtime)
        {
            if (!runtime.Transcript.IsHistoryLoaded)
            {
                await HydrateRuntimeTranscriptAsync(runtime, normalized, id, settings).ConfigureAwait(false);
            }

            var snap = runtime.GetSnapshot();
            return runtime.Transcript.GetPage(
                before,
                limit,
                RuntimeState(snap),
                snap.QueuedPrompts.Count,
                thinkingInFull);
        }

        var closed = await LoadClosedTranscriptAsync(normalized, id, settings).ConfigureAwait(false);
        if (closed is not null)
        {
            return closed.GetPage(before, limit, "closed", 0, thinkingInFull);
        }

        throw new InvalidOperationException("That chat is no longer available on this PC.");
    }

    private async Task HydrateRuntimeTranscriptAsync(SessionRuntime runtime, string backend, string sessionId, NomadSettings settings)
    {
        try
        {
            if (backend == AgentBackends.Antigravity)
            {
                var folder = runtime.WorkingDirectory
                    ?? (settings.AntigravitySessions.TryGetValue(sessionId, out var agy) ? agy.WorkingDirectory : null)
                    ?? settings.LastFolder
                    ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                var history = await AntigravityHistory.LoadAsync(sessionId, folder).ConfigureAwait(false);
                runtime.Transcript.LoadHistoryIfUnloaded(history);
                return;
            }

            var file = _store.FindTranscript(sessionId);
            if (file is not null && File.Exists(file))
            {
                var history = SessionStore.LoadHistory(file);
                runtime.Transcript.LoadHistoryIfUnloaded(history);
            }
        }
        catch (Exception)
        {
        }
    }

    private async Task<SessionTranscript?> LoadClosedTranscriptAsync(string backend, string sessionId, NomadSettings settings)
    {
        if (backend == AgentBackends.Antigravity)
        {
            var cacheKey = "agy:" + sessionId;
            lock (_cacheLock)
            {
                if (_closedTranscripts.TryGetValue(cacheKey, out var cached)
                    && DateTime.UtcNow - cached.WriteUtc < TimeSpan.FromMinutes(2))
                {
                    return cached.Transcript;
                }
            }

            try
            {
                var folder = (settings.AntigravitySessions.TryGetValue(sessionId, out var agy) ? agy.WorkingDirectory : null)
                    ?? settings.LastFolder
                    ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                var history = await AntigravityHistory.LoadAsync(sessionId, folder).ConfigureAwait(false);
                var transcript = new SessionTranscript();
                transcript.LoadHistory(history);
                CacheClosedTranscript(cacheKey, DateTime.UtcNow, transcript);
                return transcript;
            }
            catch (Exception)
            {
                return null;
            }
        }

        return LoadClosedTranscript(sessionId);
    }

    private void CacheClosedTranscript(string key, DateTime stamp, SessionTranscript transcript)
    {
        lock (_cacheLock)
        {
            _closedTranscripts[key] = (stamp, transcript);
            _closedLru.Remove(key);
            _closedLru.AddLast(key);
            while (_closedLru.Count > MaxCachedTranscripts)
            {
                var oldest = _closedLru.First!.Value;
                _closedLru.RemoveFirst();
                _closedTranscripts.Remove(oldest);
            }
        }
    }

    private SessionTranscript? LoadClosedTranscript(string sessionId)
    {
        var file = _store.FindTranscript(sessionId);
        if (file is null || !File.Exists(file))
        {
            return null;
        }

        DateTime writeUtc;
        try
        {
            writeUtc = File.GetLastWriteTimeUtc(file);
        }
        catch (IOException)
        {
            return null;
        }

        lock (_cacheLock)
        {
            if (_closedTranscripts.TryGetValue(file, out var cached) && cached.WriteUtc == writeUtc)
            {
                return cached.Transcript;
            }
        }

        try
        {
            var history = SessionStore.LoadHistory(file);
            var transcript = new SessionTranscript();
            transcript.LoadHistory(history);

            lock (_cacheLock)
            {
                _closedTranscripts[file] = (writeUtc, transcript);
                _closedLru.Remove(file);
                _closedLru.AddLast(file);
                while (_closedLru.Count > MaxCachedTranscripts)
                {
                    var oldest = _closedLru.First!.Value;
                    _closedLru.RemoveFirst();
                    _closedTranscripts.Remove(oldest);
                }
            }

            return transcript;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // ------------------------------------------------------------------ input handling

    private Task<ChatInputResult> ApplyAsync(string backend, string id, ChatInput input, string from)
    {
        if (string.IsNullOrWhiteSpace(input.Id))
        {
            return ApplyOnceAsync(backend, id, input, from);
        }

        lock (_idempotencyLock)
        {
            if (_handledInputs.TryGetValue(input.Id, out var existing) && !existing.IsFaulted && !existing.IsCanceled)
            {
                return existing;
            }

            var task = ApplyOnceAsync(backend, id, input, from);
            _handledInputs[input.Id] = task;
            _handledInputOrder.Enqueue(input.Id);
            while (_handledInputOrder.Count > MaxHandledIds)
            {
                _handledInputs.Remove(_handledInputOrder.Dequeue());
            }

            _ = task.ContinueWith(
                t =>
                {
                    if (t.IsFaulted || t.IsCanceled)
                    {
                        lock (_idempotencyLock)
                        {
                            if (_handledInputs.TryGetValue(input.Id, out var cur) && ReferenceEquals(cur, t))
                            {
                                _handledInputs.Remove(input.Id);
                            }
                        }
                    }
                },
                TaskScheduler.Default);

            return task;
        }
    }

    private async Task<ChatInputResult> ApplyOnceAsync(string backend, string id, ChatInput input, string from)
    {
        if (!_enabled())
        {
            return new ChatInputResult(false, "This PC isn't sharing its chats right now.");
        }

        if (!IsSafeSessionId(id))
        {
            return new ChatInputResult(false, "Invalid chat identifier.");
        }

        var normalizedBackend = AgentBackends.Normalize(backend);
        var runtime = FindLiveRuntime(normalizedBackend, id);

        switch (input.Kind)
        {
            case "prompt":
            {
                var text = input.Text?.Trim() ?? "";
                var files = input.Files ?? [];
                if (text.Length == 0 && files.Count == 0)
                {
                    return new ChatInputResult(false, "Nothing to send.");
                }

                var (images, fileNote, fetchError) = await FetchFilesAsync(files).ConfigureAwait(false);
                if (fetchError is not null)
                {
                    return fetchError;
                }

                var fullPrompt = string.IsNullOrEmpty(fileNote) ? text : (text.Length > 0 ? text + "\n\n" + fileNote : fileNote);
                if (runtime is null || !runtime.IsProcessRunning)
                {
                    runtime = await EnsureResumedRuntimeAsync(normalizedBackend, id).ConfigureAwait(false);
                }

                if (runtime is null)
                {
                    return new ChatInputResult(false, "That chat could not be started on this PC.");
                }

                runtime.AutoDrainQueueWhenIdle = true;

                if (runtime.IsTurnRunning && runtime.CanSteer)
                {
                    await runtime.SteerAsync(fullPrompt, images, Guid.NewGuid().ToString()).ConfigureAwait(false);
                    return new ChatInputResult(true, "Sent into the running turn: it reads it at its next step.");
                }

                var sendTask = runtime.EnqueueOrSendAsync(fullPrompt, images, from);
                if (await Task.WhenAny(sendTask, Task.Delay(TimeSpan.FromSeconds(3))).ConfigureAwait(false) != sendTask)
                {
                    _ = sendTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                    return new ChatInputResult(true, "Sent.");
                }

                var queued = await sendTask.ConfigureAwait(false);
                return queued
                    ? new ChatInputResult(true, "Queued: it is working, and gets this when the turn ends.")
                    : new ChatInputResult(true, "Sent.");
            }

            case "stop":
            {
                if (runtime is null || !runtime.IsTurnRunning)
                {
                    return new ChatInputResult(false, "It isn't working on anything.");
                }

                _ = runtime.InterruptAsync();
                return new ChatInputResult(true, "Stopping.");
            }

            case "answer":
            {
                if (runtime is null)
                {
                    return new ChatInputResult(false, "That chat is no longer running.");
                }

                return await AnswerAsync(runtime, input).ConfigureAwait(false);
            }

            case "model":
            {
                if (runtime is null || string.IsNullOrWhiteSpace(input.Choice))
                {
                    return new ChatInputResult(false, "Start the chat before changing its model.");
                }

                var ok = await runtime.SetModelAsync(input.Choice).ConfigureAwait(false);
                return new ChatInputResult(ok, ok ? "Model changed." : "Couldn't change the model.");
            }

            case "effort":
            {
                if (runtime is null)
                {
                    return new ChatInputResult(false, "Start the chat before changing its effort.");
                }

                try
                {
                    var ok = await runtime.SetEffortAsync(input.Choice).ConfigureAwait(false);
                    return new ChatInputResult(ok, ok ? "Effort changed." : "Couldn't change the effort.");
                }
                catch (InvalidOperationException ex)
                {
                    return new ChatInputResult(false, ex.Message);
                }
            }

            case "mode":
            {
                if (runtime is null || string.IsNullOrWhiteSpace(input.Choice))
                {
                    return new ChatInputResult(false, "Start the chat before changing its mode.");
                }

                var ok = await runtime.SetPermissionModeAsync(input.Choice).ConfigureAwait(false);
                return new ChatInputResult(ok, ok ? "Permission mode changed." : "Couldn't change the mode.");
            }

            case "fast":
            {
                if (runtime is null || input.Choice is not ("on" or "off"))
                {
                    return new ChatInputResult(false, "This chat doesn't offer fast mode right now.");
                }

                var on = input.Choice == "on";
                var ok = await runtime.SetFastModeAsync(on).ConfigureAwait(false);
                return new ChatInputResult(ok, ok ? $"Fast mode {(on ? "on" : "off")}." : "Couldn't change fast mode.");
            }

            case "ultracode":
            {
                if (runtime is null || input.Choice is not ("on" or "off"))
                {
                    return new ChatInputResult(false, "This chat doesn't offer Ultracode right now.");
                }

                var on = input.Choice == "on";
                var ok = await runtime.SetWorkflowSettingsAsync(on, null).ConfigureAwait(false);
                return new ChatInputResult(ok, ok ? $"Ultracode {(on ? "on" : "off")}." : "Couldn't change Ultracode.");
            }

            case "remote":
            {
                if (runtime is null || input.Choice is not ("on" or "off"))
                {
                    return new ChatInputResult(false, "This chat doesn't offer Remote Control right now.");
                }

                var on = input.Choice == "on";
                if (on)
                {
                    var settings = _getSettings();
                    var title = ResolveTitle(normalizedBackend, id, runtime.WorkingDirectory, settings);
                    _ = EnableRemoteControlAsync(runtime, id, title, settings);
                }
                else
                {
                    _ = runtime.SetRemoteControlAsync(false, name: null);
                    _mutateSettings(s => s.RemoteControlBridges.Remove(id));
                }

                return new ChatInputResult(true, $"Remote Control {(on ? "on" : "off")}.");
            }

            case "rename":
            {
                var title = input.Text?.ReplaceLineEndings(" ").Trim();
                if (string.IsNullOrEmpty(title))
                {
                    return new ChatInputResult(false, "A chat needs a name.");
                }

                var renamed = false;
                if (runtime is not null)
                {
                    renamed = await runtime.RenameAsync(title).ConfigureAwait(false);
                }

                if (!renamed && normalizedBackend == AgentBackends.Antigravity)
                {
                    renamed = _mutateSettings(s =>
                    {
                        if (s.AntigravitySessions.TryGetValue(id, out var existing))
                        {
                            s.AntigravitySessions[id] = existing with { Title = title };
                        }
                    });
                }

                if (!renamed && _store.FindTranscript(id) is { } file && File.Exists(file))
                {
                    SessionStore.AppendCustomTitle(file, id, title);
                    renamed = true;
                }

                InvalidateBoard();
                return renamed
                    ? new ChatInputResult(true, "Renamed.")
                    : new ChatInputResult(false, "It couldn't be renamed.");
            }

            case "pin":
            {
                if (input.Choice is not ("on" or "off"))
                {
                    return new ChatInputResult(false, "It can't be pinned now.");
                }

                var pin = input.Choice == "on";
                if (!_mutateSettings(s =>
                {
                    s.PinnedSessions.Remove(id);
                    if (pin)
                    {
                        s.PinnedSessions.Add(id);
                    }
                }))
                {
                    return new ChatInputResult(false, "Couldn't save settings on the PC right now. Try again.");
                }

                InvalidateBoard();
                return new ChatInputResult(true, pin ? "Pinned." : "Unpinned.");
            }

            case "archive":
            {
                if (runtime is not null)
                {
                    _ = runtime.StopAsync();
                }

                if (!_mutateSettings(s =>
                {
                    if (!s.ArchivedSessions.Contains(id))
                    {
                        s.ArchivedSessions.Add(id);
                    }
                }))
                {
                    return new ChatInputResult(false, "Couldn't save settings on the PC right now. Try again.");
                }

                InvalidateBoard();
                return new ChatInputResult(true, "Archived.");
            }

            case "alive":
            {
                if (input.Choice is not ("on" or "off"))
                {
                    return new ChatInputResult(false, "This chat can't be started or ended from here.");
                }

                var alive = input.Choice == "on";
                if (alive)
                {
                    if (runtime is { IsProcessRunning: true })
                    {
                        return new ChatInputResult(true, "It is alive already.");
                    }

                    var startTask = EnsureResumedRuntimeAsync(normalizedBackend, id);
                    if (await Task.WhenAny(startTask, Task.Delay(TimeSpan.FromSeconds(3))).ConfigureAwait(false) != startTask)
                    {
                        _ = startTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                        return new ChatInputResult(true, "Making it alive.");
                    }

                    var started = await startTask.ConfigureAwait(false);
                    InvalidateBoard();
                    return started is { IsProcessRunning: true }
                        ? new ChatInputResult(true, "Alive.")
                        : new ChatInputResult(false, "Couldn't start that chat on this PC.");
                }
                else
                {
                    if (runtime is null || !runtime.IsProcessRunning)
                    {
                        return new ChatInputResult(true, "It is idle already.");
                    }

                    _ = runtime.StopAsync();
                    return new ChatInputResult(true, "Making it idle.");
                }
            }

            case "delete":
            {
                if (runtime is not null)
                {
                    await runtime.StopAsync().ConfigureAwait(false);
                    await _host.RemoveAsync(runtime.Key).ConfigureAwait(false);
                }

                if (normalizedBackend == AgentBackends.Antigravity)
                {
                    _mutateSettings(s =>
                    {
                        s.AntigravitySessions.Remove(id);
                        s.PinnedSessions.Remove(id);
                        s.ArchivedSessions.Remove(id);
                    });
                }
                else
                {
                    if (_store.FindTranscript(id) is { } file && File.Exists(file))
                    {
                        try
                        {
                            File.Delete(file);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            return new ChatInputResult(false, "Couldn't delete that chat's file on the PC.");
                        }
                    }

                    _mutateSettings(s =>
                    {
                        s.PinnedSessions.Remove(id);
                        s.ArchivedSessions.Remove(id);
                    });
                }

                InvalidateBoard();
                return new ChatInputResult(true, "Deleted.");
            }

            default:
                return new ChatInputResult(false, "That action requires the desktop Nomad window to be open.");
        }
    }

    private static async Task<ChatInputResult> AnswerAsync(SessionRuntime runtime, ChatInput input)
    {
        var snap = runtime.GetSnapshot();
        var req = !string.IsNullOrWhiteSpace(input.Card)
            ? snap.PendingPermissions.FirstOrDefault(p => string.Equals(p.RequestId, input.Card, StringComparison.Ordinal))
            : snap.PendingPermissions.FirstOrDefault();

        if (req is null)
        {
            return new ChatInputResult(false, "That card has already been answered.");
        }

        if (string.Equals(req.ToolName, "AskUserQuestion", StringComparison.OrdinalIgnoreCase) && input.Answers is { Count: > 0 })
        {
            var answers = new Dictionary<string, string>(StringComparer.Ordinal);
            var questionTexts = ExtractQuestionTexts(req.Input);
            for (var i = 0; i < input.Answers.Count; i++)
            {
                var key = i < questionTexts.Count ? questionTexts[i] : $"q{i + 1}";
                var a = input.Answers[i];
                var parts = new List<string>(a.Options);
                if (!string.IsNullOrWhiteSpace(a.Other))
                {
                    parts.Add(a.Other.Trim());
                }

                answers[key] = string.Join(", ", parts);
            }

            using var ms = new MemoryStream();
            using (var writer = new Utf8JsonWriter(ms))
            {
                writer.WriteStartObject();
                writer.WritePropertyName("answers");
                writer.WriteStartObject();
                foreach (var (k, v) in answers)
                {
                    writer.WriteString(k, v);
                }

                writer.WriteEndObject();
                writer.WriteEndObject();
            }

            using var doc = JsonDocument.Parse(ms.ToArray());
            var updated = doc.RootElement.Clone();
            await runtime.RespondAsync(req, new PermissionDecision(PermissionChoice.Allow, UpdatedInput: updated)).ConfigureAwait(false);
            runtime.Transcript.MarkPermissionAnswered(req.RequestId, "Answered");
            return new ChatInputResult(true, "Answered.");
        }

        var choice = input.Choice switch
        {
            "session" => PermissionChoice.AllowForSession,
            "allow" => PermissionChoice.Allow,
            _ => PermissionChoice.Deny,
        };
        var decision = new PermissionDecision(
            choice,
            DenyMessage: choice == PermissionChoice.Deny ? "Denied from phone." : null);
        await runtime.RespondAsync(req, decision).ConfigureAwait(false);
        runtime.Transcript.MarkPermissionAnswered(req.RequestId, choice switch
        {
            PermissionChoice.AllowForSession => "Allowed for session",
            PermissionChoice.Allow => "Allowed",
            _ => "Denied",
        });
        return new ChatInputResult(true, choice == PermissionChoice.Deny ? "Denied." : "Allowed.");
    }

    private static List<string> ExtractQuestionTexts(JsonElement input)
    {
        var result = new List<string>();
        if (input.ValueKind == JsonValueKind.Object
            && input.TryGetProperty("questions", out var arr)
            && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object
                    && item.TryGetProperty("question", out var q)
                    && q.ValueKind == JsonValueKind.String
                    && q.GetString() is { Length: > 0 } text)
                {
                    result.Add(text);
                }
            }
        }

        return result;
    }

    // ------------------------------------------------------------------ settings & new chats

    private Task<ChatSettings> SettingsOfAsync(string backend, string id)
    {
        if (!_enabled())
        {
            throw new InvalidOperationException("This PC isn't sharing its chats right now.");
        }

        if (!IsSafeSessionId(id))
        {
            throw new InvalidOperationException("Invalid chat identifier.");
        }

        var settings = _getSettings();
        var normalized = AgentBackends.Normalize(backend);
        var runtime = FindLiveRuntime(normalized, id);
        var snap = runtime?.GetSnapshot();
        var pinned = settings.PinnedSessions.Contains(id);
        var title = ResolveTitle(normalized, id, snap?.WorkingDirectory, settings);

        var currentModel = snap?.Model ?? DefaultModelFor(normalized, settings);
        var currentEffort = !string.IsNullOrWhiteSpace(snap?.Effort)
            ? snap.Effort
            : currentModel is not null && settings.EffortByModel.TryGetValue(currentModel, out var modelEffort)
                ? modelEffort
                : settings.DefaultEffort;

        return Task.FromResult(BuildChatSettings(normalized, currentModel, currentEffort, snap?.PermissionMode, title, pinned, settings));
    }

    private Task<NewChatOptions> NewChatOptionsAsync()
    {
        if (!_enabled())
        {
            throw new InvalidOperationException("This PC isn't sharing its chats right now.");
        }

        var settings = _getSettings();
        var agents = new List<NewChatAgent>
        {
            new(AgentBackends.ClaudeCode, AgentBackends.Name(AgentBackends.ClaudeCode), BuildChatSettings(AgentBackends.ClaudeCode, settings.DefaultModel, settings.DefaultEffort, settings.DefaultPermissionMode, null, null, settings)),
            new(AgentBackends.Codex, AgentBackends.Name(AgentBackends.Codex), BuildChatSettings(AgentBackends.Codex, settings.CodexModel, null, settings.DefaultPermissionMode, null, null, settings)),
            new(AgentBackends.Antigravity, AgentBackends.Name(AgentBackends.Antigravity), BuildChatSettings(AgentBackends.Antigravity, settings.AntigravityModel, null, settings.DefaultPermissionMode, null, null, settings)),
            new(AgentBackends.OpenCode, AgentBackends.Name(AgentBackends.OpenCode), BuildChatSettings(AgentBackends.OpenCode, settings.OpenCodeModel, null, settings.DefaultPermissionMode, null, null, settings)),
        };

        var folders = settings.RecentFolders
            .Where(f => !string.IsNullOrWhiteSpace(f) && Directory.Exists(f))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(20)
            .ToList();

        return Task.FromResult(new NewChatOptions(agents, settings.DefaultBackend, folders));
    }

    private Task<NewChatResult> StartAsync(NewChat chat, string from)
    {
        if (string.IsNullOrWhiteSpace(chat.Id))
        {
            return StartOnceAsync(chat, from);
        }

        lock (_idempotencyLock)
        {
            if (_handledStarts.TryGetValue(chat.Id, out var existing) && !existing.IsFaulted && !existing.IsCanceled)
            {
                return existing;
            }

            var task = StartOnceAsync(chat, from);
            _handledStarts[chat.Id] = task;
            _handledStartOrder.Enqueue(chat.Id);
            while (_handledStartOrder.Count > MaxHandledIds)
            {
                _handledStarts.Remove(_handledStartOrder.Dequeue());
            }

            _ = task.ContinueWith(
                t =>
                {
                    if (t.IsFaulted || t.IsCanceled)
                    {
                        lock (_idempotencyLock)
                        {
                            if (_handledStarts.TryGetValue(chat.Id, out var cur) && ReferenceEquals(cur, t))
                            {
                                _handledStarts.Remove(chat.Id);
                            }
                        }
                    }
                },
                TaskScheduler.Default);

            return task;
        }
    }

    private async Task<NewChatResult> StartOnceAsync(NewChat chat, string from)
    {
        if (!_enabled())
        {
            return new NewChatResult(false, "This PC isn't sharing its chats right now.");
        }

        var prompt = chat.Prompt?.Trim() ?? "";
        if (prompt.Length == 0)
        {
            return new NewChatResult(false, "A new chat needs a first message.");
        }

        var settings = _getSettings();
        var backend = AgentBackends.Normalize(chat.Backend);
        var folder = !string.IsNullOrWhiteSpace(chat.Folder) && Directory.Exists(chat.Folder)
            ? chat.Folder
            : settings.LastFolder is { Length: > 0 } last && Directory.Exists(last)
                ? last
                : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        var key = Guid.NewGuid().ToString("N");
        var runtime = (SessionRuntime)_host.GetOrCreate(key, backend);
        runtime.AutoDrainQueueWhenIdle = true;

        var options = new AgentStartOptions
        {
            WorkingDirectory = folder,
            Model = chat.Model ?? DefaultModelFor(backend, settings),
            Effort = chat.Effort ?? settings.DefaultEffort,
            PermissionMode = chat.Mode ?? settings.DefaultPermissionMode,
            PromptSuggestions = settings.PromptSuggestions,
            SuggestNewChats = settings.SuggestsNewChatsIn(folder),
            WorkflowSize = settings.WorkflowSize,
            ThinkingDisplay = settings.ShowThinking ? "full" : null,
            SystemPromptFile = settings.SystemPromptFor(folder, codex: backend == AgentBackends.Codex),
            ChatKey = key,
        };

        try
        {
            await runtime.EnsureStartedAsync(options).ConfigureAwait(false);
            if (backend == AgentBackends.ClaudeCode && settings.RemoteControlByDefault)
            {
                _ = EnableRemoteControlAsync(runtime, runtime.SessionId, null, settings);
            }

            await runtime.EnqueueOrSendAsync(prompt, from: from).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await _host.RemoveAsync(key).ConfigureAwait(false);
            return new NewChatResult(false, "Couldn't start the chat: " + ex.Message);
        }

        // Wait briefly for the backend to assign its session id so the phone can open the thread directly.
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (runtime.SessionId is null && DateTime.UtcNow < deadline && runtime.IsProcessRunning)
        {
            await Task.Delay(100).ConfigureAwait(false);
        }

        InvalidateBoard();
        return new NewChatResult(true, "Started.", runtime.SessionId);
    }

    private static ChatSettings BuildChatSettings(
        string backend,
        string? model,
        string? effort,
        string? mode,
        string? title,
        bool? pinned,
        NomadSettings settings)
    {
        var modes = new List<ChatChoice>
        {
            new("default", "Ask before edits"),
            new("acceptEdits", "Auto-accept edits"),
            new("plan", "Plan mode"),
            new("bypassPermissions", "Bypass permissions"),
        };

        var efforts = backend switch
        {
            AgentBackends.ClaudeCode => new List<ChatChoice>
            {
                new("low", "Low"),
                new("medium", "Medium"),
                new("high", "High"),
                new("max", "Max"),
            },
            AgentBackends.Codex => new List<ChatChoice>
            {
                new("low", "Low"),
                new("medium", "Medium"),
                new("high", "High"),
                new("xhigh", "Extra high"),
            },
            AgentBackends.Antigravity => model is "gemini-4-neon" or "gemini-4-hydrogen"
                ? new List<ChatChoice>
                {
                    new("low", "Low"),
                    new("medium", "Medium"),
                    new("high", "High"),
                    new("max", "Max"),
                }
                : new List<ChatChoice>
                {
                    new("low", "Low"),
                    new("medium", "Medium"),
                    new("high", "High"),
                },
            _ => [],
        };

        var models = new List<ChatChoice>();
        var seenModels = new HashSet<string>(StringComparer.Ordinal);
        void AddModel(string? id, string? name = null)
        {
            if (!string.IsNullOrWhiteSpace(id) && seenModels.Add(id))
            {
                var label = string.IsNullOrWhiteSpace(name) || string.Equals(name, id, StringComparison.Ordinal)
                    ? FormatModelName(id)
                    : name;
                models.Add(new ChatChoice(id, label));
            }
        }

        switch (backend)
        {
            case AgentBackends.ClaudeCode:
                foreach (var m in settings.ClaudeModels)
                {
                    AddModel(m.Id, m.Name);
                }

                break;
            case AgentBackends.Antigravity:
                foreach (var m in settings.AntigravityModels)
                {
                    AddModel(m);
                }

                break;
            case AgentBackends.OpenCode:
                foreach (var m in settings.OpenCodeFavorites)
                {
                    AddModel(m);
                }

                break;
        }

        AddModel(model);

        return new ChatSettings(
            Model: model ?? DefaultModelFor(backend, settings),
            Models: models,
            Effort: effort ?? settings.DefaultEffort,
            Efforts: efforts,
            Mode: mode ?? settings.DefaultPermissionMode,
            Modes: modes,
            Title: title,
            Pinned: pinned);
    }

    private static string FormatModelName(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return "Default model";
        }

        var slash = id.IndexOf('/');
        if (slash >= 0 && slash + 1 < id.Length)
        {
            return id[(slash + 1)..];
        }

        if (id.StartsWith("gemini-", StringComparison.OrdinalIgnoreCase))
        {
            var parts = id.Split('-', StringSplitOptions.RemoveEmptyEntries);
            return string.Join(" ", parts.Select(p => char.ToUpperInvariant(p[0]) + p[1..]));
        }

        if (id.StartsWith("gpt", StringComparison.OrdinalIgnoreCase))
        {
            var rest = id[3..].Split('-', StringSplitOptions.RemoveEmptyEntries);
            return "GPT" + (rest.Length > 0 ? "-" + string.Join("-", rest.Select(p => char.IsLetter(p[0]) ? char.ToUpperInvariant(p[0]) + p[1..] : p)) : "");
        }

        var match = System.Text.RegularExpressions.Regex.Match(
            id,
            @"^(?:claude-)?([a-z]+)(?:-(\d+)(?:-(\d{1,2})(?!\d))?)?",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (match.Success)
        {
            var family = match.Groups[1].Value;
            var label = char.ToUpperInvariant(family[0]) + family[1..].ToLowerInvariant();
            if (match.Groups[2].Success)
            {
                label += " " + match.Groups[2].Value;
                if (match.Groups[3].Success)
                {
                    label += "." + match.Groups[3].Value;
                }
            }

            return label;
        }

        return id;
    }

    private static string? DefaultModelFor(string backend, NomadSettings settings) => backend switch
    {
        AgentBackends.ClaudeCode => settings.DefaultModel,
        AgentBackends.Codex => settings.CodexModel,
        AgentBackends.Antigravity => settings.AntigravityModel,
        AgentBackends.OpenCode => settings.OpenCodeModel,
        _ => null,
    };

    private async Task<ChatFile> SentFileAsync(string backend, string id, ChatFileRequest request, string slot)
    {
        if (!_enabled())
        {
            throw new InvalidOperationException("This PC isn't sharing its chats right now.");
        }

        if (!IsSafeSessionId(id))
        {
            throw new InvalidOperationException("Invalid chat identifier.");
        }

        var normalized = AgentBackends.Normalize(backend);
        SessionTranscript? transcript = FindLiveRuntime(normalized, id)?.Transcript;
        if (transcript is null)
        {
            transcript = await LoadClosedTranscriptAsync(normalized, id, _getSettings()).ConfigureAwait(false);
        }

        if (transcript is null || !transcript.TryGetSentFilePath(request.Index, request.Number, request.Generation, request.Name, out var path))
        {
            throw new InvalidOperationException("That file is no longer in the chat; open the chat again.");
        }

        return await Task.Run(() => _sentFiles.Offer(path, slot, request.MaxSize, request.Fresh)).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ helpers

    private SessionRuntime? FindLiveRuntime(string backend, string sessionId)
    {
        var normalized = AgentBackends.Normalize(backend);
        if (_host.FindBySessionId(sessionId) is SessionRuntime byId && string.Equals(byId.Backend, normalized, StringComparison.Ordinal))
        {
            return byId;
        }

        return _host.Find(sessionId) as SessionRuntime;
    }

    private async Task<SessionRuntime?> EnsureResumedRuntimeAsync(string backend, string sessionId)
    {
        var existing = FindLiveRuntime(backend, sessionId);
        if (existing is { IsProcessRunning: true })
        {
            return existing;
        }

        var settings = _getSettings();
        string? folder = existing?.WorkingDirectory;
        if (string.IsNullOrWhiteSpace(folder) && _store.FindTranscript(sessionId) is { } file && File.Exists(file))
        {
            folder = SessionStore.CurrentDirectory(file) ?? _store.GetSummary(file)?.WorkingDirectory;
        }
        else if (string.IsNullOrWhiteSpace(folder) && settings.AntigravitySessions.TryGetValue(sessionId, out var agy))
        {
            folder = agy.WorkingDirectory;
        }

        folder ??= settings.LastFolder ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        // Reuse the existing stopped runtime (preserving the app's chat key) instead of creating a duplicate keyed by sessionId.
        var runtime = existing ?? (SessionRuntime)_host.GetOrCreate(sessionId, backend);
        runtime.AutoDrainQueueWhenIdle = true;
        var options = new AgentStartOptions
        {
            WorkingDirectory = folder,
            ResumeSessionId = sessionId,
            Model = existing?.Model ?? DefaultModelFor(backend, settings),
            Effort = existing?.GetSnapshot().Effort ?? settings.DefaultEffort,
            PermissionMode = existing?.PermissionMode ?? settings.DefaultPermissionMode,
            PromptSuggestions = settings.PromptSuggestions,
            SuggestNewChats = settings.SuggestsNewChatsIn(folder),
            WorkflowSize = settings.WorkflowSize,
            ThinkingDisplay = settings.ShowThinking ? "full" : null,
            SystemPromptFile = settings.SystemPromptFor(folder, codex: backend == AgentBackends.Codex),
            ChatKey = runtime.Key,
        };

        await runtime.EnsureStartedAsync(options).ConfigureAwait(false);
        if (backend == AgentBackends.ClaudeCode && settings.RemoteControlByDefault)
        {
            var title = ResolveTitle(backend, sessionId, folder, settings);
            _ = EnableRemoteControlAsync(runtime, sessionId, title, settings);
        }

        return runtime;
    }

    private async Task EnableRemoteControlAsync(SessionRuntime runtime, string? sessionId, string? title, NomadSettings settings)
    {
        try
        {
            var name = string.IsNullOrWhiteSpace(title) ? "Nomad session" : title;
            var reattach = sessionId is { Length: > 0 } sid && settings.RemoteControlBridges.TryGetValue(sid, out var bridge)
                ? bridge
                : null;
            var info = await runtime.SetRemoteControlAsync(true, name, reattach, _cts.Token).ConfigureAwait(false);
            if (info?.SessionUrl is null && reattach is not null)
            {
                info = await runtime.SetRemoteControlAsync(true, name, null, _cts.Token).ConfigureAwait(false);
            }

            var effectiveId = runtime.SessionId ?? sessionId;
            if (info?.BridgeSessionId is { Length: > 0 } newBridge && !string.IsNullOrWhiteSpace(effectiveId))
            {
                _mutateSettings(s => s.RememberBridge(effectiveId, newBridge));
            }
        }
        catch (Exception)
        {
            // Best-effort: never fail a chat start or resume if Remote Control cannot attach.
        }
    }

    private static string PhoneFilesFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Nomad", "phone-files");

    private async Task<(IReadOnlyList<PromptImage>? Images, string? FileNote, ChatInputResult? Error)> FetchFilesAsync(IReadOnlyList<ChatFile> files)
    {
        if (files.Count == 0)
        {
            return (null, null, null);
        }

        var batchDir = Path.Combine(PhoneFilesFolder, Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(batchDir);

        var images = new List<PromptImage>();
        var otherPaths = new List<string>();

        try
        {
            foreach (var file in files)
            {
                var safeName = SanitizeFileName(file.Name);
                var dest = UniquePath(batchDir, safeName);
                await using (var src = await _client.DownloadFileAsync(file.Id, _cts.Token).ConfigureAwait(false))
                await using (var dst = File.Create(dest))
                {
                    await src.CopyToAsync(dst, _cts.Token).ConfigureAwait(false);
                }

                var ext = Path.GetExtension(safeName);
                if (ImageExtensions.Contains(ext))
                {
                    var bytes = await File.ReadAllBytesAsync(dest, _cts.Token).ConfigureAwait(false);
                    var mediaType = ext.ToLowerInvariant() switch
                    {
                        ".jpg" or ".jpeg" => "image/jpeg",
                        ".gif" => "image/gif",
                        ".webp" => "image/webp",
                        ".bmp" => "image/bmp",
                        _ => "image/png",
                    };
                    images.Add(new PromptImage(bytes, mediaType));
                }
                else
                {
                    otherPaths.Add(dest);
                }
            }

            var note = otherPaths.Count > 0
                ? "Attached files:\n" + string.Join("\n", otherPaths)
                : null;
            return (images.Count > 0 ? images : null, note, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            return (null, null, new ChatInputResult(false, "Its files couldn't be fetched onto the PC: " + ex.Message));
        }
    }

    private static string UniquePath(string dir, string fileName)
    {
        var candidate = Path.Combine(dir, fileName);
        if (!File.Exists(candidate))
        {
            return candidate;
        }

        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        for (var i = 2; ; i++)
        {
            candidate = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(candidate))
            {
                return candidate;
            }
        }
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string(Path.GetFileName(name).Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        if (clean.Length == 0 || clean is "." or "..")
        {
            return "file";
        }

        return DeviceNames.Contains(clean.Split('.')[0].TrimEnd()) ? "_" + clean : clean;
    }

    private static void SweepPhoneFiles()
    {
        try
        {
            if (!Directory.Exists(PhoneFilesFolder))
            {
                return;
            }

            foreach (var dir in Directory.GetDirectories(PhoneFilesFolder))
            {
                if (Directory.GetLastWriteTimeUtc(dir) < DateTime.UtcNow - KeepPhoneFiles)
                {
                    try
                    {
                        Directory.Delete(dir, recursive: true);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static bool IsSafeSessionId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || id is "." or "..")
        {
            return false;
        }

        if (id.Contains("..", StringComparison.Ordinal)
            || id.Contains('/')
            || id.Contains('\\')
            || id.Contains(':'))
        {
            return false;
        }

        var invalid = Path.GetInvalidFileNameChars();
        return id.IndexOfAny(invalid) < 0;
    }

    private static string Clip(string text, int max) =>
        text.Length <= max ? text : text[..max] + "…";
}
