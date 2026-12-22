using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using Nomad.Core.Agents;
using Nomad.Core.Antigravity;
using Nomad.Core.Codex;
using Nomad.Core.OpenCode;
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
    #region Lifetime

    /// <summary>
    /// The sessions this host answers for.
    /// </summary>
    private readonly SessionHost _host;

    /// <summary>
    /// The saved sessions on disk.
    /// </summary>
    private readonly SessionStore _store;

    /// <summary>
    /// The connection to the hub the phones and browsers reach.
    /// </summary>
    private readonly HubClient _client;

    /// <summary>
    /// Where the settings file lives.
    /// </summary>
    private readonly string _settingsPath;

    /// <summary>
    /// Reads the current settings.
    /// </summary>
    private readonly Func<NomadSettings> _getSettings;

    /// <summary>
    /// Changes the settings and saves them; false when they could not be saved.
    /// </summary>
    private readonly Func<Action<NomadSettings>, bool> _mutateSettings;

    /// <summary>
    /// Whether this PC currently shares its chats.
    /// </summary>
    private readonly Func<bool> _enabled;

    /// <summary>
    /// Cancelled when the host is disposed, ending the board loop and any download or Remote Control attach.
    /// </summary>
    private readonly CancellationTokenSource _cts = new();

    /// <summary>
    /// Set once the host has been disposed.
    /// </summary>
    private bool _disposed;

    /// <summary>
    /// Starts publishing the board and answering the hub's requests.
    /// </summary>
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

    /// <summary>
    /// Stops answering the hub's requests and waits for the board loop to end.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;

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
            // Shutting down: a failed board loop no longer matters.
        }

        _cts.Dispose();
        _publishGate.Dispose();
    }

    #endregion

    #region Board publishing

    /// <summary>
    /// How often the board is rebuilt and published when it changed.
    /// </summary>
    private static readonly TimeSpan BoardInterval = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How many closed chats the board shows besides the pinned ones.
    /// </summary>
    private const int ClosedShown = 40;

    /// <summary>
    /// The marker kept as the last board while this PC is not sharing.
    /// </summary>
    private const string NotSharing = "not sharing";

    /// <summary>
    /// The loop publishing the board; ends when the host is disposed.
    /// </summary>
    private readonly Task _boardLoop;

    /// <summary>
    /// Lets one board publish run at a time.
    /// </summary>
    private readonly SemaphoreSlim _publishGate = new(1, 1);

    /// <summary>
    /// The board as last published (or <see cref="NotSharing"/>); null forces the next publish.
    /// </summary>
    private volatile string? _lastBoard;

    /// <summary>
    /// Makes the next board tick publish again, even when nothing changed.
    /// </summary>
    public void InvalidateBoard() => _lastBoard = null;

    /// <summary>
    /// Clears cached closed-session titles and forces an immediate board refresh. When a specific
    /// <paramref name="sessionId"/> was renamed, keeps its new title in memory so board and settings
    /// reads reflect it before the backing CLI flushes its transcript to disk.
    /// </summary>
    public void InvalidateTitles(string? sessionId = null, string? title = null, string? previousStoreTitle = null)
    {
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            var cleaned = title?.ReplaceLineEndings(" ").Trim();
            if (!string.IsNullOrWhiteSpace(cleaned))
            {
                _renamedTitles[sessionId] = (Clip(cleaned, 80), previousStoreTitle);
            }
            else
            {
                _renamedTitles.TryRemove(sessionId, out _);
            }
        }

        lock (_closedListLock)
        {
            _closedCache = [];
            _closedScannedUtc = default;
        }

        _lastBoard = null;
        if (!_disposed && _client.IsConnected)
        {
            _ = PublishOnceAsync();
        }
    }

    /// <summary>
    /// Return a pending rename until the store catches up or another title supersedes it.
    /// </summary>
    private string? ResolveOrEvictRenamedTitle(string sessionId, string? currentStoreTitle)
    {
        if (_renamedTitles.TryGetValue(sessionId, out var entry))
        {
            if (currentStoreTitle is not null && !string.Equals(currentStoreTitle, entry.PreviousStoreTitle, StringComparison.Ordinal))
            {
                _renamedTitles.TryRemove(sessionId, out _);
                return currentStoreTitle;
            }

            return entry.Title;
        }

        return currentStoreTitle;
    }

    /// <summary>
    /// Republishes the board after the hub connection came up or went down.
    /// </summary>
    private void OnConnectionChanged(bool up) => _lastBoard = null;

    /// <summary>
    /// Publishes the board once at the start, then on every tick until the host is disposed.
    /// </summary>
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
            // The host is being disposed.
        }
    }

    /// <summary>
    /// Publishes the board (or withdraws it while not sharing) when it differs from the last one published.
    /// </summary>
    private async Task PublishOnceAsync()
    {
        if (!_client.IsConnected || _disposed) return;

        if (!await _publishGate.WaitAsync(0).ConfigureAwait(false)) return;

        try
        {
            var sharing = _enabled();
            List<BoardChat> chats = sharing ? BuildBoardChats() : [];
            var json = sharing ? JsonSerializer.Serialize(chats, HubJson.Default.IReadOnlyListBoardChat) : NotSharing;
            if (json == _lastBoard) return;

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

    /// <summary>
    /// Takes the board off the hub; an older hub without that method is sent an empty board instead.
    /// </summary>
    private async Task WithdrawAsync()
    {
        try
        {
            await _client.BoardWithdrawAsync(_cts.Token).ConfigureAwait(false);
        }
        catch (Microsoft.AspNetCore.SignalR.HubException e) when (IsMissingMethod(e))
        {
            await _client.BoardPublishAsync([], _cts.Token).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Whether the hub answered that it has no such method.
    /// </summary>
    private static bool IsMissingMethod(Microsoft.AspNetCore.SignalR.HubException e) =>
        e.Message.Contains("Method does not exist", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The board: every live chat, then the pinned and most recent closed ones, without the archived.
    /// </summary>
    private List<BoardChat> BuildBoardChats()
    {
        var settings = _getSettings();
        var archived = new HashSet<string>(settings.ArchivedSessions, StringComparer.Ordinal);
        var pinned = new HashSet<string>(settings.PinnedSessions, StringComparer.Ordinal);
        var liveIds = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<BoardChat>();

        AddLiveChats(result, liveIds, archived, settings);
        AddClosedChats(result, liveIds, archived, pinned, settings);

        return result;
    }

    /// <summary>
    /// Adds each live, not archived chat to the board and notes its id in <paramref name="liveIds"/>.
    /// </summary>
    private void AddLiveChats(List<BoardChat> result, HashSet<string> liveIds, HashSet<string> archived, NomadSettings settings)
    {
        foreach (var runtime in _host.ListRuntimes())
        {
            var id = runtime.SessionId;
            if (string.IsNullOrWhiteSpace(id) || archived.Contains(id)) continue;

            liveIds.Add(id);
            result.Add(LiveBoardChat(runtime, id, settings));
        }
    }

    /// <summary>
    /// A live chat's board entry.
    /// </summary>
    private BoardChat LiveBoardChat(SessionRuntime runtime, string id, NomadSettings settings)
    {
        var snap = runtime.GetSnapshot();
        var title = ResolveTitle(runtime.Backend, id, snap.WorkingDirectory, settings);
        var state = RuntimeState(snap);
        var waiting = RuntimeWaiting(snap);
        var lastLine = runtime.Transcript.GetLastLine();
        var queued = snap.QueuedPrompts;

        return new BoardChat(
            Backend: runtime.Backend,
            SessionId: id,
            Title: title,
            Agent: AgentBackends.Name(runtime.Backend),
            Folder: snap.WorkingDirectory,
            State: state,
            Waiting: waiting,
            LastLine: Clip(lastLine, 200),
            LastActivityUtc: snap.LastActivityUtc,
            Queued: queued.Count,
            Background: snap.BackgroundTasks > 0);
    }

    /// <summary>
    /// Adds the closed chats that are not live or archived: the pinned ones, then the newest unpinned ones up to <see cref="ClosedShown"/>.
    /// </summary>
    private void AddClosedChats(
        List<BoardChat> result,
        HashSet<string> liveIds,
        HashSet<string> archived,
        HashSet<string> pinned,
        NomadSettings settings)
    {
        var unpinnedAdded = 0;
        var closedSessions = GetRecentClosedSessions(settings)
            .OrderByDescending(c => pinned.Contains(c.SessionId))
            .ThenByDescending(c => c.LastActivityUtc);

        foreach (var closed in closedSessions)
        {
            if (liveIds.Contains(closed.SessionId) || archived.Contains(closed.SessionId)) continue;

            var isPinned = pinned.Contains(closed.SessionId);
            if (!isPinned && unpinnedAdded >= ClosedShown) continue;

            result.Add(ClosedBoardChat(closed));

            if (!isPinned) unpinnedAdded++;
        }
    }

    /// <summary>
    /// A closed chat's board entry.
    /// </summary>
    private BoardChat ClosedBoardChat(SessionSummary closed)
    {
        var closedStoreTitle = ResolveSummaryTitle(closed);
        return new(
            Backend: closed.Backend,
            SessionId: closed.SessionId,
            Title: ResolveOrEvictRenamedTitle(closed.SessionId, closedStoreTitle) ?? closedStoreTitle,
            Agent: AgentBackends.Name(closed.Backend),
            Folder: closed.WorkingDirectory,
            State: "closed",
            Waiting: null,
            LastLine: "",
            LastActivityUtc: closed.LastActivityUtc,
            Queued: 0);
    }

    #endregion

    #region Session list and titles

    /// <summary>
    /// Guards the closed sessions list and its scan stamp.
    /// </summary>
    private readonly Lock _closedListLock = new();

    /// <summary>
    /// The closed sessions as last scanned, newest first.
    /// </summary>
    private List<SessionSummary> _closedCache = [];

    /// <summary>
    /// When the closed sessions were last scanned.
    /// </summary>
    private DateTime _closedScannedUtc;

    /// <summary>
    /// Whether the session store's cache has been loaded from disk yet.
    /// </summary>
    private bool _storeCacheWarmed;

    /// <summary>
    /// Recently renamed session titles held in memory until the backing store catches up.
    /// </summary>
    private readonly ConcurrentDictionary<string, (string Title, string? PreviousStoreTitle)> _renamedTitles = new(StringComparer.Ordinal);

    /// <summary>
    /// The closed sessions, newest first; rescanned at most every 15 seconds.
    /// </summary>
    private List<SessionSummary> GetRecentClosedSessions(NomadSettings settings)
    {
        lock (_closedListLock)
        {
            if (DateTime.UtcNow - _closedScannedUtc < TimeSpan.FromSeconds(15) && _closedCache.Count > 0)
                return _closedCache;
        }

        var combined = ScanClosedSessions(settings);

        lock (_closedListLock)
        {
            _closedCache = combined;
            _closedScannedUtc = DateTime.UtcNow;
            return _closedCache;
        }
    }

    /// <summary>
    /// The saved sessions on disk plus the Antigravity ones from the settings, newest first.
    /// </summary>
    private List<SessionSummary> ScanClosedSessions(NomadSettings settings)
    {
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
            // The store could not be read: the list holds the Antigravity sessions only.
        }

        foreach (var agy in settings.AntigravitySessions.Values)
        {
            combined.Add(agy);
        }

        combined.Sort((a, b) => b.LastActivityUtc.CompareTo(a.LastActivityUtc));
        return combined;
    }

    /// <summary>
    /// A chat's title: the Antigravity session's, the closed list's, else its folder's name, else its agent's name.
    /// </summary>
    private string ResolveTitle(string backend, string sessionId, string? folder, NomadSettings settings)
    {
        if (settings.AntigravitySessions.TryGetValue(sessionId, out var agy) && !string.IsNullOrWhiteSpace(agy.Title))
            return ResolveSummaryTitle(agy);

        var closedSessions = GetRecentClosedSessions(settings);
        var match = closedSessions.FirstOrDefault(s => string.Equals(s.SessionId, sessionId, StringComparison.Ordinal));
        var storeTitle = match is not null ? ResolveSummaryTitle(match) : null;
        if (ResolveOrEvictRenamedTitle(sessionId, storeTitle) is { Length: > 0 } resolved)
            return resolved;

        if (!string.IsNullOrWhiteSpace(folder))
        {
            var folderName = FolderName(folder);
            return folderName.Length > 0 ? folderName : folder;
        }

        return AgentBackends.Name(backend);
    }

    /// <summary>
    /// A saved session's title: its first line clipped, else its folder's name, else its agent's name.
    /// </summary>
    private static string ResolveSummaryTitle(SessionSummary summary)
    {
        if (!string.IsNullOrWhiteSpace(summary.Title))
        {
            var oneLine = summary.Title.ReplaceLineEndings(" ").Trim();
            return Clip(oneLine, 80);
        }

        return string.IsNullOrWhiteSpace(summary.WorkingDirectory)
            ? AgentBackends.Name(summary.Backend)
            : FolderName(summary.WorkingDirectory);
    }

    /// <summary>
    /// The last segment of a folder path.
    /// </summary>
    private static string FolderName(string folder) =>
        Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

    #endregion

    #region Transcript pages

    /// <summary>
    /// How many closed transcripts are kept in memory.
    /// </summary>
    private const int MaxCachedTranscripts = 16;

    /// <summary>
    /// Guards the closed transcript cache and its order.
    /// </summary>
    private readonly Lock _cacheLock = new();

    /// <summary>
    /// The closed transcripts loaded lately, by cache key, with the file's write time they were loaded at.
    /// </summary>
    private readonly Dictionary<string, (DateTime WriteUtc, SessionTranscript Transcript)> _closedTranscripts = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The cache keys from least to most recently used.
    /// </summary>
    private readonly LinkedList<string> _closedLru = new();

    /// <summary>
    /// One page of a chat's transcript, from the live session when there is one, else from the saved history.
    /// </summary>
    private async Task<ChatPage> PageAsync(string backend, string id, int? before, int limit)
    {
        RequireSharing();
        RequireSafeSessionId(id);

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
            return runtime.Transcript.GetPage(before, limit, RuntimeState(snap), snap.QueuedPrompts.Count, thinkingInFull);
        }

        var closed = await LoadClosedTranscriptAsync(normalized, id, settings).ConfigureAwait(false);
        if (closed is not null) return closed.GetPage(before, limit, "closed", 0, thinkingInFull);

        throw new InvalidOperationException("That chat is no longer available on this PC.");
    }

    /// <summary>
    /// Loads a live chat's saved history into its transcript when it has none yet.
    /// </summary>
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
            // Best effort: the page is served with whatever the transcript holds.
        }
    }

    /// <summary>
    /// A closed chat's transcript, from the cache or loaded from its saved history; null when it can't be read.
    /// </summary>
    private async Task<SessionTranscript?> LoadClosedTranscriptAsync(string backend, string sessionId, NomadSettings settings)
    {
        if (backend == AgentBackends.Antigravity)
            return await LoadClosedAntigravityTranscriptAsync(sessionId, settings).ConfigureAwait(false);

        return LoadClosedTranscript(sessionId);
    }

    /// <summary>
    /// A closed Antigravity chat's transcript, cached for two minutes; null when it can't be loaded.
    /// </summary>
    private async Task<SessionTranscript?> LoadClosedAntigravityTranscriptAsync(string sessionId, NomadSettings settings)
    {
        var cacheKey = "agy:" + sessionId;
        lock (_cacheLock)
        {
            if (_closedTranscripts.TryGetValue(cacheKey, out var cached) && DateTime.UtcNow - cached.WriteUtc < TimeSpan.FromMinutes(2))
                return cached.Transcript;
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

    /// <summary>
    /// Remembers a closed transcript, dropping the least recently used ones beyond <see cref="MaxCachedTranscripts"/>.
    /// </summary>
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

    /// <summary>
    /// A closed chat's transcript from its saved file, reused while the file is unchanged; null when it can't be read.
    /// </summary>
    private SessionTranscript? LoadClosedTranscript(string sessionId)
    {
        var file = _store.FindTranscript(sessionId);
        if (file is null || !File.Exists(file)) return null;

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
                return cached.Transcript;
        }

        try
        {
            var history = SessionStore.LoadHistory(file);
            var transcript = new SessionTranscript();
            transcript.LoadHistory(history);
            CacheClosedTranscript(file, writeUtc, transcript);
            return transcript;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    #endregion

    #region Repeated requests

    /// <summary>
    /// How many request ids are remembered for each kind of request.
    /// </summary>
    private const int MaxHandledIds = 64;

    /// <summary>
    /// Guards the remembered requests and their order.
    /// </summary>
    private readonly Lock _idempotencyLock = new();

    /// <summary>
    /// The inputs applied lately, by their id, so a retry gets the first result.
    /// </summary>
    private readonly Dictionary<string, Task<ChatInputResult>> _handledInputs = new(StringComparer.Ordinal);

    /// <summary>
    /// The ids in <see cref="_handledInputs"/> from oldest to newest.
    /// </summary>
    private readonly Queue<string> _handledInputOrder = new();

    /// <summary>
    /// The new chats started lately, by their id, so a retry gets the first result.
    /// </summary>
    private readonly Dictionary<string, Task<NewChatResult>> _handledStarts = new(StringComparer.Ordinal);

    /// <summary>
    /// The ids in <see cref="_handledStarts"/> from oldest to newest.
    /// </summary>
    private readonly Queue<string> _handledStartOrder = new();

    /// <summary>
    /// Starts the request once per id: a retry with an id handled lately gets the first request's task, unless that one failed.
    /// </summary>
    private Task<T> RunOnce<T>(Dictionary<string, Task<T>> handled, Queue<string> order, string id, Func<Task<T>> start)
    {
        lock (_idempotencyLock)
        {
            if (handled.TryGetValue(id, out var existing) && !Failed(existing)) return existing;

            var task = start();
            handled[id] = task;
            order.Enqueue(id);
            while (order.Count > MaxHandledIds)
            {
                handled.Remove(order.Dequeue());
            }

            _ = task.ContinueWith(t => ForgetIfFailed(handled, id, t), TaskScheduler.Default);

            return task;
        }
    }

    /// <summary>
    /// Forgets a request that failed, so a retry runs it again.
    /// </summary>
    private void ForgetIfFailed<T>(Dictionary<string, Task<T>> handled, string id, Task<T> task)
    {
        if (!Failed(task)) return;

        lock (_idempotencyLock)
        {
            if (handled.TryGetValue(id, out var current) && ReferenceEquals(current, task)) handled.Remove(id);
        }
    }

    /// <summary>
    /// Whether the task faulted or was cancelled.
    /// </summary>
    private static bool Failed(Task task) => task.IsFaulted || task.IsCanceled;

    #endregion

    #region Chat input

    /// <summary>
    /// Applies a phone's input to a chat; an input with an id already applied lately gets the first result.
    /// </summary>
    private Task<ChatInputResult> ApplyAsync(string backend, string id, ChatInput input, string from)
    {
        if (string.IsNullOrWhiteSpace(input.Id)) return ApplyOnceAsync(backend, id, input, from);

        return RunOnce(_handledInputs, _handledInputOrder, input.Id, () => ApplyOnceAsync(backend, id, input, from));
    }

    /// <summary>
    /// Applies an input by its kind.
    /// </summary>
    private async Task<ChatInputResult> ApplyOnceAsync(string backend, string id, ChatInput input, string from)
    {
        if (!_enabled()) return new ChatInputResult(false, SharingOffMessage);

        if (!IsSafeSessionId(id)) return new ChatInputResult(false, InvalidChatMessage);

        var normalizedBackend = AgentBackends.Normalize(backend);
        var runtime = FindLiveRuntime(normalizedBackend, id);

        switch (input.Kind)
        {
            case "prompt": return await SendPromptAsync(normalizedBackend, id, input, from, runtime).ConfigureAwait(false);
            case "stop": return Stop(runtime);
            case "answer": return await AnswerAsync(runtime, input).ConfigureAwait(false);
            case "model": return await ChangeModelAsync(runtime, input).ConfigureAwait(false);
            case "effort": return await ChangeEffortAsync(runtime, input).ConfigureAwait(false);
            case "mode": return await ChangeModeAsync(runtime, input).ConfigureAwait(false);
            case "fast": return await ChangeFastModeAsync(runtime, input).ConfigureAwait(false);
            case "ultracode": return await ChangeUltracodeAsync(runtime, input).ConfigureAwait(false);
            case "remote": return ChangeRemoteControl(runtime, normalizedBackend, id, input);
            case "rename": return await RenameChatAsync(runtime, normalizedBackend, id, input).ConfigureAwait(false);
            case "pin": return ChangePin(id, input);
            case "archive": return Archive(runtime, id);
            case "alive": return await ChangeAliveAsync(runtime, normalizedBackend, id, input).ConfigureAwait(false);
            case "delete": return await DeleteChatAsync(runtime, normalizedBackend, id).ConfigureAwait(false);
            default: return new ChatInputResult(false, "That action requires the desktop Nomad window to be open.");
        }
    }

    #endregion

    #region Prompt inputs

    /// <summary>
    /// Sends a prompt (with its files) into the chat, resuming the chat first when it isn't running.
    /// </summary>
    private async Task<ChatInputResult> SendPromptAsync(string backend, string id, ChatInput input, string from, SessionRuntime? runtime)
    {
        var text = input.Text?.Trim() ?? "";
        var files = input.Files ?? [];
        if (text.Length == 0 && files.Count == 0) return new ChatInputResult(false, "Nothing to send.");

        var (images, fileNote, fetchError) = await FetchFilesAsync(files).ConfigureAwait(false);
        if (fetchError is not null) return fetchError;

        var fullPrompt = ComposePrompt(text, fileNote);
        if (runtime is null || !runtime.IsProcessRunning)
        {
            runtime = await EnsureResumedRuntimeAsync(backend, id).ConfigureAwait(false);
        }

        if (runtime is null) return new ChatInputResult(false, "That chat could not be started on this PC.");

        runtime.AutoDrainQueueWhenIdle = true;

        if (runtime.IsTurnRunning && runtime.CanSteer)
        {
            await runtime.SteerAsync(fullPrompt, images, Guid.NewGuid().ToString(), from).ConfigureAwait(false);
            return new ChatInputResult(true, "Sent into the running turn: it reads it at its next step.");
        }

        return await SendOrQueueAsync(runtime, fullPrompt, images, from).ConfigureAwait(false);
    }

    /// <summary>
    /// The prompt's text followed by the note naming its attached files.
    /// </summary>
    private static string ComposePrompt(string text, string? fileNote)
    {
        if (string.IsNullOrEmpty(fileNote)) return text;

        return text.Length > 0 ? text + "\n\n" + fileNote : fileNote;
    }

    /// <summary>
    /// Sends the prompt or queues it behind the running turn; answers "Sent." at once when that takes longer than three seconds.
    /// </summary>
    private static async Task<ChatInputResult> SendOrQueueAsync(
        SessionRuntime runtime,
        string prompt,
        IReadOnlyList<PromptImage>? images,
        string from)
    {
        var sendTask = runtime.EnqueueOrSendAsync(prompt, images, from);
        if (!await CompletedInTimeAsync(sendTask).ConfigureAwait(false)) return new ChatInputResult(true, "Sent.");

        var queued = await sendTask.ConfigureAwait(false);
        return queued
            ? new ChatInputResult(true, "Queued: it is working, and gets this when the turn ends.")
            : new ChatInputResult(true, "Sent.");
    }

    /// <summary>
    /// Waits up to three seconds for the task; false when it is still running, its failure then being observed and ignored.
    /// </summary>
    private static async Task<bool> CompletedInTimeAsync(Task task)
    {
        if (await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(3))).ConfigureAwait(false) == task) return true;

        _ = task.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        return false;
    }

    /// <summary>
    /// Interrupts the chat's running turn.
    /// </summary>
    private static ChatInputResult Stop(SessionRuntime? runtime)
    {
        if (runtime is null || !runtime.IsTurnRunning)
            return new ChatInputResult(false, "It isn't working on anything.");

        _ = runtime.InterruptAsync();
        return new ChatInputResult(true, "Stopping.");
    }

    #endregion

    #region Permission cards

    /// <summary>
    /// Answers the chat's permission card or question.
    /// </summary>
    private static async Task<ChatInputResult> AnswerAsync(SessionRuntime? runtime, ChatInput input)
    {
        if (runtime is null) return new ChatInputResult(false, "That chat is no longer running.");

        var snap = runtime.GetSnapshot();
        var req = !string.IsNullOrWhiteSpace(input.Card)
            ? snap.PendingPermissions.FirstOrDefault(p => string.Equals(p.RequestId, input.Card, StringComparison.Ordinal))
            : snap.PendingPermissions.FirstOrDefault();
        if (req is null) return new ChatInputResult(false, "That card has already been answered.");

        if (string.Equals(req.ToolName, "AskUserQuestion", StringComparison.OrdinalIgnoreCase) && input.Answers is { Count: > 0 } given)
            return await AnswerQuestionAsync(runtime, req, given).ConfigureAwait(false);

        return await DecideAsync(runtime, req, input).ConfigureAwait(false);
    }

    /// <summary>
    /// Answers an <c>AskUserQuestion</c> card with the phone's answers, one per question in order.
    /// </summary>
    private static async Task<ChatInputResult> AnswerQuestionAsync(SessionRuntime runtime, PermissionRequest req, IReadOnlyList<ChatAnswer> given)
    {
        var answers = CollectAnswers(req, given);
        var updated = AnswersJson(answers);

        var decision = new PermissionDecision(PermissionChoice.Allow, UpdatedInput: updated);
        await runtime.RespondAsync(req, decision).ConfigureAwait(false);
        runtime.Transcript.MarkPermissionAnswered(req.RequestId, "Answered");

        return new ChatInputResult(true, "Answered.");
    }

    /// <summary>
    /// The answers by question text (<c>q1</c>, <c>q2</c>… for a question without one), each the picked options and typed text joined.
    /// </summary>
    private static Dictionary<string, string> CollectAnswers(PermissionRequest req, IReadOnlyList<ChatAnswer> given)
    {
        var answers = new Dictionary<string, string>(StringComparer.Ordinal);
        var questionTexts = ExtractQuestionTexts(req.Input);
        for (var i = 0; i < given.Count; i++)
        {
            var key = i < questionTexts.Count ? questionTexts[i] : $"q{i + 1}";
            var answer = given[i];
            var parts = new List<string>(answer.Options);
            if (!string.IsNullOrWhiteSpace(answer.Other)) parts.Add(answer.Other.Trim());

            answers[key] = string.Join(", ", parts);
        }

        return answers;
    }

    /// <summary>
    /// The <c>{"answers": {...}}</c> object an <c>AskUserQuestion</c> card is answered with.
    /// </summary>
    private static JsonElement AnswersJson(Dictionary<string, string> answers)
    {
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
        return doc.RootElement.Clone();
    }

    /// <summary>
    /// Allows (once or for the session) or denies a permission card.
    /// </summary>
    private static async Task<ChatInputResult> DecideAsync(SessionRuntime runtime, PermissionRequest req, ChatInput input)
    {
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

    /// <summary>
    /// The question texts of an <c>AskUserQuestion</c> card's input, in order.
    /// </summary>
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

    #endregion

    #region Setting inputs

    /// <summary>
    /// Changes the chat's model to the id in <paramref name="input"/>.
    /// </summary>
    private static async Task<ChatInputResult> ChangeModelAsync(SessionRuntime? runtime, ChatInput input)
    {
        if (runtime is null || string.IsNullOrWhiteSpace(input.Choice))
            return new ChatInputResult(false, "Start the chat before changing its model.");

        var ok = await runtime.SetModelAsync(input.Choice).ConfigureAwait(false);
        return new ChatInputResult(ok, ok ? "Model changed." : "Couldn't change the model.");
    }

    /// <summary>
    /// Changes the chat's effort to the id in <paramref name="input"/>.
    /// </summary>
    private static async Task<ChatInputResult> ChangeEffortAsync(SessionRuntime? runtime, ChatInput input)
    {
        if (runtime is null) return new ChatInputResult(false, "Start the chat before changing its effort.");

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

    /// <summary>
    /// Changes the chat's permission mode to the id in <paramref name="input"/>.
    /// </summary>
    private static async Task<ChatInputResult> ChangeModeAsync(SessionRuntime? runtime, ChatInput input)
    {
        if (runtime is null || string.IsNullOrWhiteSpace(input.Choice))
            return new ChatInputResult(false, "Start the chat before changing its mode.");

        var ok = await runtime.SetPermissionModeAsync(input.Choice).ConfigureAwait(false);
        return new ChatInputResult(ok, ok ? "Permission mode changed." : "Couldn't change the mode.");
    }

    /// <summary>
    /// Turns the chat's fast mode on or off.
    /// </summary>
    private static async Task<ChatInputResult> ChangeFastModeAsync(SessionRuntime? runtime, ChatInput input)
    {
        if (runtime is null || input.Choice is not ("on" or "off"))
            return new ChatInputResult(false, "This chat doesn't offer fast mode right now.");

        var on = input.Choice == "on";
        var ok = await runtime.SetFastModeAsync(on).ConfigureAwait(false);
        return new ChatInputResult(ok, ok ? $"Fast mode {(on ? "on" : "off")}." : "Couldn't change fast mode.");
    }

    /// <summary>
    /// Turns the chat's Ultracode on or off.
    /// </summary>
    private static async Task<ChatInputResult> ChangeUltracodeAsync(SessionRuntime? runtime, ChatInput input)
    {
        if (runtime is null || input.Choice is not ("on" or "off"))
            return new ChatInputResult(false, "This chat doesn't offer Ultracode right now.");

        var on = input.Choice == "on";
        var ok = await runtime.SetWorkflowSettingsAsync(on, null).ConfigureAwait(false);
        return new ChatInputResult(ok, ok ? $"Ultracode {(on ? "on" : "off")}." : "Couldn't change Ultracode.");
    }

    /// <summary>
    /// Turns the chat's Remote Control on (attaching in the background) or off.
    /// </summary>
    private ChatInputResult ChangeRemoteControl(SessionRuntime? runtime, string backend, string id, ChatInput input)
    {
        if (runtime is null || input.Choice is not ("on" or "off"))
            return new ChatInputResult(false, "This chat doesn't offer Remote Control right now.");

        var on = input.Choice == "on";
        if (on)
        {
            var settings = _getSettings();
            var title = ResolveTitle(backend, id, runtime.WorkingDirectory, settings);
            _ = EnableRemoteControlAsync(runtime, id, title, settings);
        }
        else
        {
            _ = runtime.SetRemoteControlAsync(false, name: null);
            _mutateSettings(s => s.RemoteControlBridges.Remove(id));
        }

        return new ChatInputResult(true, $"Remote Control {(on ? "on" : "off")}.");
    }

    #endregion

    #region List inputs

    /// <summary>
    /// What a phone is told when a settings change could not be saved.
    /// </summary>
    private const string SettingsNotSavedMessage = "Couldn't save settings on the PC right now. Try again.";

    /// <summary>
    /// Renames the chat across all agent backends, updating live sessions, settings, or backing files.
    /// </summary>
    private async Task<ChatInputResult> RenameChatAsync(SessionRuntime? runtime, string backend, string id, ChatInput input)
    {
        var title = input.Text?.ReplaceLineEndings(" ").Trim();
        if (string.IsNullOrEmpty(title)) return new ChatInputResult(false, "A chat needs a name.");

        var previous = GetRecentClosedSessions(_getSettings())
            .FirstOrDefault(s => string.Equals(s.SessionId, id, StringComparison.Ordinal));
        var previousTitle = previous is null ? null : ResolveSummaryTitle(previous);

        var renamed = backend switch
        {
            AgentBackends.Antigravity => RenameAntigravity(runtime, id, title),
            AgentBackends.Codex => await RenameCodexAsync(id, title).ConfigureAwait(false),
            AgentBackends.OpenCode => await RenameOpenCodeAsync(runtime, id, title).ConfigureAwait(false),
            _ => await RenameClaudeAsync(runtime, id, title).ConfigureAwait(false),
        };
        if (!renamed) return new ChatInputResult(false, "It couldn't be renamed.");

        if (backend == AgentBackends.Antigravity) InvalidateTitles(id, null);
        else InvalidateTitles(id, title, previousTitle);

        return new ChatInputResult(true, "Renamed.");
    }

    /// <summary>
    /// Save a Gemini title even when its session has not yet been indexed.
    /// </summary>
    private bool RenameAntigravity(SessionRuntime? runtime, string id, string title)
    {
        var named = AntigravityTitles.Write(id, title);
        var shortTitle = SessionTitles.Shorten(title);
        var fallbackFolder = runtime?.WorkingDirectory ?? _getSettings().LastFolder ?? "";
        var saved = _mutateSettings(s =>
        {
            if (s.AntigravitySessions.TryGetValue(id, out var existing))
            {
                s.AntigravitySessions[id] = existing with
                {
                    Title = shortTitle,
                    CustomTitle = named ? title : existing.CustomTitle,
                };
            }
            else
            {
                s.AntigravitySessions[id] = new SessionSummary(
                    id,
                    "",
                    fallbackFolder,
                    shortTitle,
                    DateTime.UtcNow,
                    0,
                    Backend: AgentBackends.Antigravity,
                    CustomTitle: named ? title : null);
            }
        });

        return saved || named;
    }

    /// <summary>
    /// Ask the Codex server to persist the thread name.
    /// </summary>
    private static async Task<bool> RenameCodexAsync(string id, string title)
    {
        try
        {
            var server = await CodexServer.GetAsync().ConfigureAwait(false);
            await CodexClient.SetNameAsync(server, id, title).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is CodexException or InvalidOperationException or IOException or TimeoutException)
        {
            return false;
        }
    }

    /// <summary>
    /// Rename an OpenCode session in its working directory.
    /// </summary>
    private async Task<bool> RenameOpenCodeAsync(SessionRuntime? runtime, string id, string title)
    {
        try
        {
            var folder = runtime?.WorkingDirectory ?? _getSettings().LastFolder ?? "";
            var server = await OpenCodeServer.GetAsync().ConfigureAwait(false);
            await OpenCodeClient.UpdateSessionAsync(server, folder, id, title, null).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or IOException)
        {
            return false;
        }
    }

    /// <summary>
    /// Fall back to the Claude transcript when a running session cannot take the rename.
    /// </summary>
    private async Task<bool> RenameClaudeAsync(SessionRuntime? runtime, string id, string title)
    {
        if (runtime is { IsProcessRunning: true } && await runtime.RenameAsync(title).ConfigureAwait(false)) return true;
        if (_store.FindTranscript(id) is not { } file || !File.Exists(file)) return false;

        SessionStore.AppendCustomTitle(file, id, title);
        return true;
    }

    /// <summary>
    /// Pins or unpins the chat in the PC's list.
    /// </summary>
    private ChatInputResult ChangePin(string id, ChatInput input)
    {
        if (input.Choice is not ("on" or "off")) return new ChatInputResult(false, "It can't be pinned now.");

        var pin = input.Choice == "on";
        if (!_mutateSettings(s => SetPinned(s, id, pin))) return new ChatInputResult(false, SettingsNotSavedMessage);

        InvalidateBoard();
        return new ChatInputResult(true, pin ? "Pinned." : "Unpinned.");
    }

    /// <summary>
    /// Pins the session in the settings, or unpins it.
    /// </summary>
    private static void SetPinned(NomadSettings settings, string id, bool pin)
    {
        settings.PinnedSessions.Remove(id);
        if (pin) settings.PinnedSessions.Add(id);
    }

    /// <summary>
    /// Archives the chat, ending its process.
    /// </summary>
    private ChatInputResult Archive(SessionRuntime? runtime, string id)
    {
        if (runtime is not null) _ = runtime.StopAsync();

        if (!_mutateSettings(s => AddArchived(s, id))) return new ChatInputResult(false, SettingsNotSavedMessage);

        _renamedTitles.TryRemove(id, out _);
        InvalidateBoard();
        return new ChatInputResult(true, "Archived.");
    }

    /// <summary>
    /// Adds the session to the archived ones in the settings, unless it is there.
    /// </summary>
    private static void AddArchived(NomadSettings settings, string id)
    {
        if (!settings.ArchivedSessions.Contains(id)) settings.ArchivedSessions.Add(id);
    }

    /// <summary>
    /// Starts the chat's process (alive) or ends it (idle).
    /// </summary>
    private async Task<ChatInputResult> ChangeAliveAsync(SessionRuntime? runtime, string backend, string id, ChatInput input)
    {
        if (input.Choice is not ("on" or "off"))
            return new ChatInputResult(false, "This chat can't be started or ended from here.");

        if (input.Choice == "on") return await MakeAliveAsync(runtime, backend, id).ConfigureAwait(false);

        return MakeIdle(runtime);
    }

    /// <summary>
    /// Resumes the chat's process; answers at once when that takes longer than three seconds.
    /// </summary>
    private async Task<ChatInputResult> MakeAliveAsync(SessionRuntime? runtime, string backend, string id)
    {
        if (runtime is { IsProcessRunning: true }) return new ChatInputResult(true, "It is alive already.");

        var startTask = EnsureResumedRuntimeAsync(backend, id);
        if (!await CompletedInTimeAsync(startTask).ConfigureAwait(false))
            return new ChatInputResult(true, "Making it alive.");

        var started = await startTask.ConfigureAwait(false);
        InvalidateBoard();
        return started is { IsProcessRunning: true }
            ? new ChatInputResult(true, "Alive.")
            : new ChatInputResult(false, "Couldn't start that chat on this PC.");
    }

    /// <summary>
    /// Ends the chat's process.
    /// </summary>
    private static ChatInputResult MakeIdle(SessionRuntime? runtime)
    {
        if (runtime is null || !runtime.IsProcessRunning) return new ChatInputResult(true, "It is idle already.");

        _ = runtime.StopAsync();
        return new ChatInputResult(true, "Making it idle.");
    }

    /// <summary>
    /// Deletes the chat: stops and removes its live session, then removes its saved file or its Antigravity entry.
    /// </summary>
    private async Task<ChatInputResult> DeleteChatAsync(SessionRuntime? runtime, string backend, string id)
    {
        if (runtime is not null)
        {
            await runtime.StopAsync().ConfigureAwait(false);
            await _host.RemoveAsync(runtime.Key).ConfigureAwait(false);
        }

        _renamedTitles.TryRemove(id, out _);
        if (backend == AgentBackends.Antigravity)
        {
            _mutateSettings(s => ForgetAntigravitySession(s, id));
        }
        else
        {
            if (!DeleteTranscriptFile(id))
                return new ChatInputResult(false, "Couldn't delete that chat's file on the PC.");

            _mutateSettings(s => ForgetSession(s, id));
        }

        InvalidateBoard();
        return new ChatInputResult(true, "Deleted.");
    }

    /// <summary>
    /// Deletes the chat's saved file; false when it exists but can't be deleted.
    /// </summary>
    private bool DeleteTranscriptFile(string id)
    {
        if (_store.FindTranscript(id) is not { } file || !File.Exists(file)) return true;

        try
        {
            File.Delete(file);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Removes an Antigravity session from the settings, with its pin and archive entries.
    /// </summary>
    private static void ForgetAntigravitySession(NomadSettings settings, string id)
    {
        settings.AntigravitySessions.Remove(id);
        settings.PinnedSessions.Remove(id);
        settings.ArchivedSessions.Remove(id);
    }

    /// <summary>
    /// Removes a session's pin and archive entries from the settings.
    /// </summary>
    private static void ForgetSession(NomadSettings settings, string id)
    {
        settings.PinnedSessions.Remove(id);
        settings.ArchivedSessions.Remove(id);
    }

    #endregion

    #region Chat settings and new chats

    /// <summary>
    /// The primary Claude models offered by Nomad, most capable first; settings.ClaudeModels only holds additional models.
    /// </summary>
    private static readonly (string Id, string Name)[] DefaultClaudeModels =
    [
        ("claude-fable-5-2", "Fable 5.2"),
        ("claude-opus-5-5", "Opus 5.5"),
        ("claude-sonnet-5-5", "Sonnet 5.5"),
        ("claude-haiku-5-5", "Haiku 5.5"),
    ];

    /// <summary>
    /// A chat's settings as its menus on the PC show them.
    /// </summary>
    private Task<ChatSettings> SettingsOfAsync(string backend, string id)
    {
        RequireSharing();
        RequireSafeSessionId(id);

        var settings = _getSettings();
        var normalized = AgentBackends.Normalize(backend);
        var runtime = FindLiveRuntime(normalized, id);
        var snap = runtime?.GetSnapshot();
        var pinned = settings.PinnedSessions.Contains(id);
        var title = ResolveTitle(normalized, id, snap?.WorkingDirectory, settings);

        var currentModel = snap?.Model ?? DefaultModelFor(normalized, settings);
        var currentEffort = CurrentEffort(snap, currentModel, settings);

        return Task.FromResult(BuildChatSettings(normalized, currentModel, currentEffort, snap?.PermissionMode, title, pinned, settings));
    }

    /// <summary>
    /// The chat's effort: the running one, else the one saved for its model, else the default.
    /// </summary>
    private static string? CurrentEffort(SessionSnapshot? snap, string? model, NomadSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(snap?.Effort)) return snap.Effort;

        if (model is not null && settings.EffortByModel.TryGetValue(model, out var modelEffort)) return modelEffort;

        return settings.DefaultEffort;
    }

    /// <summary>
    /// What a new chat can start as: each agent with its default settings, the default agent and the recent folders.
    /// </summary>
    private Task<NewChatOptions> NewChatOptionsAsync()
    {
        RequireSharing();

        var settings = _getSettings();
        var agents = new List<NewChatAgent>
        {
            NewChatAgentOf(AgentBackends.ClaudeCode, settings.DefaultModel, settings.DefaultEffort, settings),
            NewChatAgentOf(AgentBackends.Codex, settings.CodexModel, null, settings),
            NewChatAgentOf(AgentBackends.Antigravity, settings.AntigravityModel, null, settings),
            NewChatAgentOf(AgentBackends.OpenCode, settings.OpenCodeModel, null, settings),
        };

        var folders = settings.RecentFolders
            .Where(f => !string.IsNullOrWhiteSpace(f) && Directory.Exists(f))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(20)
            .ToList();

        return Task.FromResult(new NewChatOptions(agents, settings.DefaultBackend, folders));
    }

    /// <summary>
    /// An agent as a new chat offers it, with its default settings.
    /// </summary>
    private static NewChatAgent NewChatAgentOf(string backend, string? model, string? effort, NomadSettings settings)
    {
        var chatSettings = BuildChatSettings(backend, model, effort, settings.DefaultPermissionMode, null, null, settings);
        return new NewChatAgent(backend, AgentBackends.Name(backend), chatSettings);
    }

    /// <summary>
    /// Starts a new chat; a chat with an id already started lately gets the first result.
    /// </summary>
    private Task<NewChatResult> StartAsync(NewChat chat, string from)
    {
        if (string.IsNullOrWhiteSpace(chat.Id)) return StartOnceAsync(chat, from);

        return RunOnce(_handledStarts, _handledStartOrder, chat.Id, () => StartOnceAsync(chat, from));
    }

    /// <summary>
    /// Starts a session in the chosen folder, sends it the first prompt and waits briefly for its session id.
    /// </summary>
    private async Task<NewChatResult> StartOnceAsync(NewChat chat, string from)
    {
        if (!_enabled()) return new NewChatResult(false, SharingOffMessage);

        var prompt = chat.Prompt?.Trim() ?? "";
        if (prompt.Length == 0) return new NewChatResult(false, "A new chat needs a first message.");

        var settings = _getSettings();
        var backend = AgentBackends.Normalize(chat.Backend);
        var folder = ResolveStartFolder(chat, settings);

        var key = Guid.NewGuid().ToString("N");
        var runtime = (SessionRuntime)_host.GetOrCreate(key, backend);
        runtime.AutoDrainQueueWhenIdle = true;

        var options = NewChatStartOptions(chat, backend, folder, key, settings);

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

        await WaitForSessionIdAsync(runtime).ConfigureAwait(false);

        if (backend == AgentBackends.Antigravity && !string.IsNullOrWhiteSpace(runtime.SessionId))
        {
            var agyId = runtime.SessionId;
            var initialTitle = SessionTitles.Shorten(prompt.ReplaceLineEndings(" ").Trim());
            _mutateSettings(s =>
            {
                if (!s.AntigravitySessions.ContainsKey(agyId))
                {
                    s.AntigravitySessions[agyId] = new SessionSummary(
                        agyId,
                        "",
                        folder,
                        initialTitle,
                        DateTime.UtcNow,
                        0,
                        Backend: AgentBackends.Antigravity);
                }
            });
        }

        InvalidateBoard();
        return new NewChatResult(true, "Started.", runtime.SessionId);
    }

    /// <summary>
    /// The folder a new chat starts in: the one asked for, else the last used, else the user's profile folder.
    /// </summary>
    private static string ResolveStartFolder(NewChat chat, NomadSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(chat.Folder) && Directory.Exists(chat.Folder)) return chat.Folder;

        if (settings.LastFolder is { Length: > 0 } last && Directory.Exists(last)) return last;

        return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }

    /// <summary>
    /// The start options of a new chat: what the phone asked for, else the PC's defaults.
    /// </summary>
    private static AgentStartOptions NewChatStartOptions(NewChat chat, string backend, string folder, string key, NomadSettings settings)
    {
        return new AgentStartOptions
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
    }

    /// <summary>
    /// Waits briefly for the backend to assign its session id so the phone can open the thread directly.
    /// </summary>
    private static async Task WaitForSessionIdAsync(SessionRuntime runtime)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (runtime.SessionId is null && DateTime.UtcNow < deadline && runtime.IsProcessRunning)
        {
            await Task.Delay(100).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// A chat's settings for the agent: its current model, effort, mode, title and pin, and what each can be changed to.
    /// </summary>
    private static ChatSettings BuildChatSettings(
        string backend,
        string? model,
        string? effort,
        string? mode,
        string? title,
        bool? pinned,
        NomadSettings settings)
    {
        return new ChatSettings(
            Model: model ?? DefaultModelFor(backend, settings),
            Models: ModelChoices(backend, model, settings),
            Effort: effort ?? settings.DefaultEffort,
            Efforts: EffortChoices(backend, model, settings),
            Mode: mode ?? settings.DefaultPermissionMode,
            Modes: ModeChoices(),
            Title: title,
            Pinned: pinned);
    }

    /// <summary>
    /// The permission modes a chat can be set to.
    /// </summary>
    private static List<ChatChoice> ModeChoices() =>
    [
        new("default", "Ask before edits"),
        new("acceptEdits", "Auto-accept edits"),
        new("plan", "Plan mode"),
        new("bypassPermissions", "Bypass permissions"),
    ];

    /// <summary>
    /// The efforts the agent's model can be set to; none for an agent without efforts.
    /// </summary>
    private static List<ChatChoice> EffortChoices(string backend, string? model, NomadSettings settings) => backend switch
    {
        AgentBackends.ClaudeCode => LowToMaxEfforts(),
        AgentBackends.Codex => CodexEffortChoices(model, settings),
        AgentBackends.Antigravity => AntigravityEffortChoices(model, settings),
        _ => [],
    };

    private static List<ChatChoice> CodexEffortChoices(string? model, NomadSettings settings)
    {
        var remembered = settings.CodexModels.FirstOrDefault(m => string.Equals(m.Id, model, StringComparison.OrdinalIgnoreCase))?.Efforts;
        return remembered is { Count: > 0 }
            ? ToEffortChoices(remembered)
            : [.. LowToHighEfforts(), new("xhigh", "Extra high")];
    }

    private static List<ChatChoice> AntigravityEffortChoices(string? model, NomadSettings settings)
    {
        var remembered = settings.AntigravityCatalog.FirstOrDefault(m => string.Equals(m.Id, model, StringComparison.OrdinalIgnoreCase))?.Efforts;
        if (remembered is not null) return ToEffortChoices(remembered);

        if (model is not null && model.Contains("orchestrator", StringComparison.OrdinalIgnoreCase)) return [];

        if (model is not null && (model.Contains("carbon", StringComparison.OrdinalIgnoreCase)
            || model.StartsWith("claude-", StringComparison.OrdinalIgnoreCase)))
        {
            return LowToHighEfforts();
        }

        return [.. LowToHighEfforts(), new("xhigh", "Extra high")];
    }

    private static List<ChatChoice> ToEffortChoices(IEnumerable<string> efforts) =>
    [
        .. efforts.Select(id => new ChatChoice(id, id switch
        {
            "low" => "Low",
            "medium" => "Medium",
            "high" => "High",
            "xhigh" => "Extra high",
            "max" => "Max",
            _ => Capitalize(id),
        })),
    ];

    /// <summary>
    /// The efforts low, medium and high.
    /// </summary>
    private static List<ChatChoice> LowToHighEfforts() =>
    [
        new("low", "Low"),
        new("medium", "Medium"),
        new("high", "High"),
    ];

    /// <summary>
    /// The efforts low, medium, high and max.
    /// </summary>
    private static List<ChatChoice> LowToMaxEfforts() => [.. LowToHighEfforts(), new("max", "Max")];

    /// <summary>
    /// The models the agent offers from the settings, plus the current one, each once.
    /// </summary>
    private static List<ChatChoice> ModelChoices(string backend, string? model, NomadSettings settings)
    {
        var models = new List<ChatChoice>();
        var seenModels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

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
                foreach (var (id, name) in DefaultClaudeModels)
                {
                    AddModel(id, name);
                }

                foreach (var m in settings.ClaudeModels)
                {
                    AddModel(m.Id, m.Name);
                }

                break;
            case AgentBackends.Codex:
                foreach (var m in settings.CodexModels)
                {
                    AddModel(m.Id, m.Name);
                }

                break;
            case AgentBackends.Antigravity:
                if (settings.AntigravityCatalog.Count > 0)
                {
                    foreach (var m in settings.AntigravityCatalog)
                    {
                        AddModel(m.Id, m.Name);
                    }
                }
                else
                {
                    foreach (var m in settings.AntigravityModels)
                    {
                        AddModel(m);
                    }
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

        return models;
    }

    /// <summary>
    /// A readable name for a model id: the part after a slash, Gemini and GPT names capitalized, Claude names as family and version.
    /// </summary>
    private static string FormatModelName(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return "Default model";

        var slash = id.IndexOf('/');
        if (slash >= 0 && slash + 1 < id.Length) return id[(slash + 1)..];

        if (id.StartsWith("gemini-", StringComparison.OrdinalIgnoreCase)) return FormatGeminiName(id);

        if (id.StartsWith("gpt", StringComparison.OrdinalIgnoreCase)) return FormatGptName(id);

        return FormatClaudeName(id);
    }

    /// <summary>
    /// A Gemini model id with each dash-separated part capitalized and joined by spaces.
    /// </summary>
    private static string FormatGeminiName(string id)
    {
        var parts = id.Split('-', StringSplitOptions.RemoveEmptyEntries);
        return string.Join(" ", parts.Select(Capitalize));
    }

    /// <summary>
    /// A GPT model id as <c>GPT</c> followed by its dash-separated parts, the ones starting with a letter capitalized.
    /// </summary>
    private static string FormatGptName(string id)
    {
        var rest = id[3..].Split('-', StringSplitOptions.RemoveEmptyEntries);
        if (rest.Length == 0) return "GPT";

        return "GPT-" + string.Join("-", rest.Select(CapitalizeIfLetter));
    }

    /// <summary>
    /// A Claude model id as its family and version (<c>Opus 4.1</c>); the id itself when it doesn't look like one.
    /// </summary>
    private static string FormatClaudeName(string id)
    {
        var match = Regex.Match(id, @"^(?:claude-)?([a-z]+)(?:-(\d+)(?:-(\d{1,2})(?!\d))?)?", RegexOptions.IgnoreCase);
        if (!match.Success) return id;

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

    /// <summary>
    /// The text with its first letter in upper case.
    /// </summary>
    private static string Capitalize(string text) => char.ToUpperInvariant(text[0]) + text[1..];

    /// <summary>
    /// The text capitalized when it starts with a letter, else unchanged.
    /// </summary>
    private static string CapitalizeIfLetter(string text) => char.IsLetter(text[0]) ? Capitalize(text) : text;

    /// <summary>
    /// The default model the settings name for the agent.
    /// </summary>
    private static string? DefaultModelFor(string backend, NomadSettings settings) => backend switch
    {
        AgentBackends.ClaudeCode => settings.DefaultModel,
        AgentBackends.Codex => settings.CodexModel,
        AgentBackends.Antigravity => settings.AntigravityModel,
        AgentBackends.OpenCode => settings.OpenCodeModel,
        _ => null,
    };

    #endregion

    #region Files to the phone

    /// <summary>
    /// Offers the hub the files a chat sent the user, sending each once while the hub keeps it.
    /// </summary>
    private readonly SentFileShare _sentFiles;

    /// <summary>
    /// Offers a file a chat sent to the phone: found by the request in the live or closed transcript, then sent to the hub's place for it.
    /// </summary>
    private async Task<ChatFile> SentFileAsync(string backend, string id, ChatFileRequest request, string slot)
    {
        RequireSharing();
        RequireSafeSessionId(id);

        var normalized = AgentBackends.Normalize(backend);
        var transcript = FindLiveRuntime(normalized, id)?.Transcript;
        transcript ??= await LoadClosedTranscriptAsync(normalized, id, _getSettings()).ConfigureAwait(false);

        if (transcript is null || !transcript.TryGetSentFilePath(request.Index, request.Number, request.Generation, request.Name, out var path))
            throw new InvalidOperationException("That file is no longer in the chat; open the chat again.");

        return await Task.Run(() => _sentFiles.Offer(path, slot, request.MaxSize, request.Fresh)).ConfigureAwait(false);
    }

    #endregion

    #region Files from the phone

    /// <summary>
    /// How long a folder of files a phone sent is kept.
    /// </summary>
    private static readonly TimeSpan KeepPhoneFiles = TimeSpan.FromDays(30);

    /// <summary>
    /// File names Windows reserves for devices; a file named so is renamed with a leading underscore.
    /// </summary>
    private static readonly HashSet<string> DeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>
    /// The extensions of files sent to the agent as images rather than by path.
    /// </summary>
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp",
    };

    /// <summary>
    /// The folder the files phones send are saved in, a subfolder for each prompt.
    /// </summary>
    private static string PhoneFilesFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Nomad", "phone-files");

    /// <summary>
    /// Downloads the files a phone attached: images come back as prompt images, the other files as a note naming their paths on the PC.
    /// </summary>
    private async Task<(IReadOnlyList<PromptImage>? Images, string? FileNote, ChatInputResult? Error)> FetchFilesAsync(
        IReadOnlyList<ChatFile> files)
    {
        if (files.Count == 0) return (null, null, null);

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
                await DownloadFileAsync(file, dest).ConfigureAwait(false);

                var ext = Path.GetExtension(safeName);
                if (ImageExtensions.Contains(ext))
                {
                    var bytes = await File.ReadAllBytesAsync(dest, _cts.Token).ConfigureAwait(false);
                    images.Add(new PromptImage(bytes, ImageMediaType(ext)));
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

    /// <summary>
    /// Downloads a file from the hub into <paramref name="dest"/>.
    /// </summary>
    private async Task DownloadFileAsync(ChatFile file, string dest)
    {
        await using var src = await _client.DownloadFileAsync(file.Id, _cts.Token).ConfigureAwait(false);
        await using var dst = File.Create(dest);
        await src.CopyToAsync(dst, _cts.Token).ConfigureAwait(false);
    }

    /// <summary>
    /// The media type of an image file by its extension; PNG for any other.
    /// </summary>
    private static string ImageMediaType(string extension) => extension.ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".bmp" => "image/bmp",
        _ => "image/png",
    };

    /// <summary>
    /// A path in the folder for the file name, numbered (<c>name (2).ext</c>) when the name is taken.
    /// </summary>
    private static string UniquePath(string dir, string fileName)
    {
        var candidate = Path.Combine(dir, fileName);
        if (!File.Exists(candidate)) return candidate;

        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        for (var i = 2; ; i++)
        {
            candidate = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(candidate)) return candidate;
        }
    }

    /// <summary>
    /// A file name that is safe to create: no path, no invalid characters, not a reserved device name; "file" when nothing is left.
    /// </summary>
    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var clean = new string(Path.GetFileName(name).Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        if (clean.Length == 0 || clean is "." or "..") return "file";

        return DeviceNames.Contains(clean.Split('.')[0].TrimEnd()) ? "_" + clean : clean;
    }

    /// <summary>
    /// Deletes the folders of files phones sent that are older than <see cref="KeepPhoneFiles"/>.
    /// </summary>
    private static void SweepPhoneFiles()
    {
        try
        {
            if (!Directory.Exists(PhoneFilesFolder)) return;

            foreach (var dir in Directory.GetDirectories(PhoneFilesFolder))
            {
                DeleteIfStale(dir);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort: the next start sweeps again.
        }
    }

    /// <summary>
    /// Deletes the folder when it was last written longer ago than <see cref="KeepPhoneFiles"/>; a folder that can't be deleted stays.
    /// </summary>
    private static void DeleteIfStale(string dir)
    {
        if (Directory.GetLastWriteTimeUtc(dir) >= DateTime.UtcNow - KeepPhoneFiles) return;

        try
        {
            Directory.Delete(dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort: the next start sweeps again.
        }
    }

    #endregion

    #region Helpers

    /// <summary>
    /// What a phone is told when this PC is not sharing its chats.
    /// </summary>
    private const string SharingOffMessage = "This PC isn't sharing its chats right now.";

    /// <summary>
    /// What a phone is told when a chat id is not safe to use.
    /// </summary>
    private const string InvalidChatMessage = "Invalid chat identifier.";

    /// <summary>
    /// Throws, with a message for the phone, when this PC is not sharing its chats.
    /// </summary>
    private void RequireSharing()
    {
        if (!_enabled()) throw new InvalidOperationException(SharingOffMessage);
    }

    /// <summary>
    /// Throws, with a message for the phone, when the chat id is not safe to use.
    /// </summary>
    private static void RequireSafeSessionId(string id)
    {
        if (!IsSafeSessionId(id)) throw new InvalidOperationException(InvalidChatMessage);
    }

    /// <summary>
    /// Whether the id can't escape a folder or name something invalid as a file name.
    /// </summary>
    private static bool IsSafeSessionId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || id is "." or "..") return false;

        if (id.Contains("..", StringComparison.Ordinal) || id.Contains('/') || id.Contains('\\') || id.Contains(':'))
            return false;

        var invalid = Path.GetInvalidFileNameChars();
        return id.IndexOfAny(invalid) < 0;
    }

    /// <summary>
    /// The live session for the chat: found by its session id in the agent, else by its key.
    /// </summary>
    private SessionRuntime? FindLiveRuntime(string backend, string sessionId)
    {
        var normalized = AgentBackends.Normalize(backend);
        if (_host.FindBySessionId(sessionId) is SessionRuntime byId && string.Equals(byId.Backend, normalized, StringComparison.Ordinal))
            return byId;

        return _host.Find(sessionId) as SessionRuntime;
    }

    /// <summary>
    /// The chat's running session, resuming it in its last folder when it isn't running.
    /// </summary>
    private async Task<SessionRuntime?> EnsureResumedRuntimeAsync(string backend, string sessionId)
    {
        var existing = FindLiveRuntime(backend, sessionId);
        if (existing is { IsProcessRunning: true }) return existing;

        var settings = _getSettings();
        var folder = ResolveResumeFolder(existing, sessionId, settings);

        // Reuse the existing stopped runtime (preserving the app's chat key) instead of creating a duplicate keyed by sessionId.
        var runtime = existing ?? (SessionRuntime)_host.GetOrCreate(sessionId, backend);
        runtime.AutoDrainQueueWhenIdle = true;
        var options = ResumeStartOptions(existing, runtime.Key, backend, sessionId, folder, settings);

        await runtime.EnsureStartedAsync(options).ConfigureAwait(false);
        if (backend == AgentBackends.ClaudeCode && settings.RemoteControlByDefault)
        {
            var title = ResolveTitle(backend, sessionId, folder, settings);
            _ = EnableRemoteControlAsync(runtime, sessionId, title, settings);
        }

        return runtime;
    }

    /// <summary>
    /// The folder a chat resumes in: its session's, else its saved file's, else its Antigravity entry's, else the last used, else the profile folder.
    /// </summary>
    private string ResolveResumeFolder(SessionRuntime? existing, string sessionId, NomadSettings settings)
    {
        string? folder = existing?.WorkingDirectory;
        if (string.IsNullOrWhiteSpace(folder) && _store.FindTranscript(sessionId) is { } file && File.Exists(file))
        {
            folder = SessionStore.CurrentDirectory(file) ?? _store.GetSummary(file)?.WorkingDirectory;
        }
        else if (string.IsNullOrWhiteSpace(folder) && settings.AntigravitySessions.TryGetValue(sessionId, out var agy))
        {
            folder = agy.WorkingDirectory;
        }

        return folder ?? settings.LastFolder ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }

    /// <summary>
    /// The start options of a resumed chat: its session's model, effort and mode when it has them, else the PC's defaults.
    /// </summary>
    private static AgentStartOptions ResumeStartOptions(
        SessionRuntime? existing,
        string chatKey,
        string backend,
        string sessionId,
        string folder,
        NomadSettings settings)
    {
        return new AgentStartOptions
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
            ChatKey = chatKey,
        };
    }

    /// <summary>
    /// Turns Remote Control on for the chat, reattaching to its earlier bridge when it had one, and remembers the bridge.
    /// </summary>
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

    /// <summary>
    /// The state of a live chat as the board shows it: waiting, working, idle or stopped.
    /// </summary>
    private static string RuntimeState(SessionSnapshot s) =>
        s.PendingPermissions.Count > 0 ? "waiting"
        : s.IsTurnRunning ? "working"
        : s.IsProcessRunning ? "idle"
        : "stopped";

    /// <summary>
    /// What a live chat is waiting for (its first permission card or question); null when it isn't waiting.
    /// </summary>
    private static string? RuntimeWaiting(SessionSnapshot s)
    {
        if (s.PendingPermissions.Count == 0) return null;

        var first = s.PendingPermissions[0];
        if (string.Equals(first.ToolName, "AskUserQuestion", StringComparison.OrdinalIgnoreCase)) return "A question";

        return Clip(first.Title ?? first.DisplayName ?? first.ToolName, 120);
    }

    /// <summary>
    /// The text cut to <paramref name="max"/> characters, with an ellipsis when it was cut.
    /// </summary>
    private static string Clip(string text, int max) =>
        text.Length <= max ? text : text[..max] + "…";

    #endregion
}
