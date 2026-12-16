using System.Diagnostics.CodeAnalysis;
using Nomad.Core.Agents;
using Nomad.Core.Protocol;
using Nomad.Core.Sessions;

namespace Nomad.Core.Runtime;

/// <summary>
/// Headless in-process runtime for one live agent session. Owns the underlying <see cref="IAgentBackend"/>
/// process lifecycle, tracks attachable live state, and buffers numbered events for mid-turn catch-up.
/// </summary>
public sealed class SessionRuntime : ISessionRuntime
{
    #region Identity and live state

    /// <summary>
    /// Creates agent backends for a backend identifier.
    /// </summary>
    private readonly Func<string, IAgentBackend> _backendFactory;

    /// <summary>
    /// The session store history is loaded from; null when there is none.
    /// </summary>
    private readonly SessionStore? _store;

    /// <summary>
    /// The file the raw agent protocol lines are appended to; null when logging is off.
    /// </summary>
    private readonly string? _rawLogPath;

    /// <summary>
    /// Guards all the live state below.
    /// </summary>
    private readonly Lock _stateLock = new();

    /// <summary>
    /// Serializes start requests, so concurrent callers share one process.
    /// </summary>
    private readonly SemaphoreSlim _startGate = new(1, 1);

    /// <summary>
    /// The events since the current turn began (or the process started), kept for catch-up.
    /// </summary>
    private readonly List<SessionEventEnvelope> _buffer = [];

    /// <summary>
    /// Permission requests still waiting for an answer.
    /// </summary>
    private readonly List<PermissionRequest> _pendingPermissions = [];

    /// <summary>
    /// Prompts waiting behind the running turn.
    /// </summary>
    private readonly List<SessionQueueItem> _queue = [];

    /// <summary>
    /// The running agent backend; null while none is started.
    /// </summary>
    private IAgentBackend? _inner;

    /// <summary>
    /// Cancelled (and replaced) when the user stops the running turn or the session shuts down.
    /// </summary>
    private CancellationTokenSource _agentToolsStop = new();

    /// <summary>
    /// Set when the running process must be replaced before the next turn.
    /// </summary>
    private bool _restartRequired;

    /// <summary>
    /// Set once the runtime has been disposed.
    /// </summary>
    private bool _disposed;

    /// <summary>
    /// Increments on every stop, so a start that was running during it can tell it was overtaken.
    /// </summary>
    private long _stopGeneration;

    /// <summary>
    /// The system prompt file the running process started with, and when that file was last written.
    /// </summary>
    private (string? Path, DateTime Written) _startedPrompt;

    /// <summary>
    /// The session id once the agent announced it, or the resume id.
    /// </summary>
    private string? _sessionId;

    /// <summary>
    /// The folder the agent works in.
    /// </summary>
    private string? _workingDirectory;

    /// <summary>
    /// The model the session currently uses.
    /// </summary>
    private string? _model;

    /// <summary>
    /// The reasoning effort the session currently uses.
    /// </summary>
    private string? _effort;

    /// <summary>
    /// The permission mode the session currently uses.
    /// </summary>
    private string? _permissionMode;

    /// <summary>
    /// Whether fast mode is on.
    /// </summary>
    private bool _fastMode;

    /// <summary>
    /// Whether Ultracode is on.
    /// </summary>
    private bool _ultracode;

    /// <summary>
    /// Whether Remote Control is on.
    /// </summary>
    private bool _remoteControl;

    /// <summary>
    /// The Remote Control session URL, or "On" when there is none; null when it is off.
    /// </summary>
    private string? _remoteControlStatus;

    /// <summary>
    /// Whether a turn is running.
    /// </summary>
    private bool _isTurnRunning;

    /// <summary>
    /// The ids of its background tasks that run (subagents, commands, workflows): started and not ended yet.
    /// </summary>
    private readonly HashSet<string> _backgroundTasks = new(StringComparer.Ordinal);

    /// <summary>
    /// Set while a prompt sent through <see cref="EnqueueOrSendAsync"/> is on its way, so a second one queues behind it.
    /// </summary>
    private bool _sendInFlight;

    /// <summary>
    /// Increments each time a fresh underlying agent process is started.
    /// </summary>
    private long _processGeneration;

    /// <summary>
    /// When the last event arrived from the agent process, or a backend was adopted.
    /// </summary>
    private DateTime _lastActivityUtc = DateTime.UtcNow;

    /// <summary>
    /// The number of tokens the conversation currently occupies in the model's context.
    /// </summary>
    private long _contextTokens;

    /// <summary>
    /// The folder the agent was approved to move into, if any.
    /// </summary>
    private string? _pendingFolderMove;

    /// <summary>
    /// The sequence number of the newest event.
    /// </summary>
    private long _sequence;

    /// <summary>
    /// Creates a runtime for one session under <paramref name="key"/>; no agent process starts until <see cref="EnsureStartedAsync"/>.
    /// </summary>
    public SessionRuntime(
        string key,
        string backend,
        Func<string, IAgentBackend>? backendFactory = null,
        SessionStore? store = null,
        string? rawLogPath = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        Key = key;
        Backend = AgentBackends.Normalize(backend);
        _backendFactory = backendFactory ?? AgentBackends.Create;
        _store = store;
        _rawLogPath = rawLogPath;
    }

    /// <summary>
    /// Stable key identifying this live session inside its host.
    /// </summary>
    public string Key { get; }

    /// <summary>
    /// Backend identifier (an <see cref="AgentBackends"/> constant).
    /// </summary>
    public string Backend { get; }

    /// <summary>
    /// Headless transcript projection for phone/browser serving without Avalonia.
    /// </summary>
    public SessionTranscript Transcript { get; } = new();

    /// <summary>
    /// When true, queued prompts added via <see cref="EnqueuePrompt"/> are sent automatically when a
    /// running turn finishes normally. Enabled by <c>Nomad.Daemon</c> when running headless.
    /// </summary>
    public bool AutoDrainQueueWhenIdle { get; set; }

    /// <summary>
    /// The running backend's name, or the backend's default name while none runs.
    /// </summary>
    public string DisplayName
    {
        get
        {
            lock (_stateLock)
            {
                return _inner?.DisplayName ?? AgentBackends.Name(Backend);
            }
        }
    }

    /// <summary>
    /// The session id once known (from the agent or the resume id).
    /// </summary>
    public string? SessionId
    {
        get
        {
            lock (_stateLock)
            {
                return _sessionId ?? _inner?.SessionId;
            }
        }
    }

    /// <summary>
    /// The folder the agent works in, once known.
    /// </summary>
    public string? WorkingDirectory
    {
        get
        {
            lock (_stateLock)
            {
                return _workingDirectory;
            }
        }
    }

    /// <summary>
    /// The model the session currently uses, once known.
    /// </summary>
    public string? Model
    {
        get
        {
            lock (_stateLock)
            {
                return _model;
            }
        }
    }

    /// <summary>
    /// The permission mode the session currently uses, once known.
    /// </summary>
    public string? PermissionMode
    {
        get
        {
            lock (_stateLock)
            {
                return _permissionMode;
            }
        }
    }

    /// <summary>
    /// Whether the underlying agent process is running.
    /// </summary>
    public bool IsProcessRunning => GetInner()?.IsProcessRunning == true;

    /// <summary>
    /// Whether a turn is running.
    /// </summary>
    public bool IsTurnRunning
    {
        get
        {
            lock (_stateLock)
            {
                return _isTurnRunning;
            }
        }
    }

    /// <summary>
    /// Whether the underlying backend supports mid-turn steering at all.
    /// </summary>
    public bool SupportsSteering => GetInner() is ISteerableBackend;

    /// <summary>
    /// Whether the running turn can be steered right now.
    /// </summary>
    public bool CanSteer => GetInner() is ISteerableBackend { CanSteer: true };

    /// <summary>
    /// Increments each time a fresh underlying agent process is started.
    /// </summary>
    public long ProcessGeneration
    {
        get
        {
            lock (_stateLock)
            {
                return _processGeneration;
            }
        }
    }

    /// <summary>
    /// When the runtime last received an event from its agent process.
    /// </summary>
    public DateTime LastActivityUtc
    {
        get
        {
            lock (_stateLock)
            {
                return _lastActivityUtc;
            }
        }
    }

    /// <summary>
    /// The sequence number of the newest event the runtime has seen.
    /// </summary>
    public long CurrentSequence
    {
        get
        {
            lock (_stateLock)
            {
                return _sequence;
            }
        }
    }

    /// <summary>
    /// Cancelled when the user stops the running turn or shuts down the session.
    /// </summary>
    public CancellationToken AgentToolsStopped
    {
        get
        {
            lock (_stateLock)
            {
                return _agentToolsStop.Token;
            }
        }
    }

    /// <summary>
    /// Raised on a background thread, in protocol order, with each event from the agent process.
    /// </summary>
    public event Action<AgentEvent>? EventReceived;

    /// <summary>
    /// Raised in protocol order alongside <see cref="EventReceived"/> with each event's sequence number.
    /// </summary>
    public event Action<SessionEventEnvelope>? EnvelopedEventReceived;

    /// <summary>
    /// Marks the running process for replacement before the next turn or wake.
    /// </summary>
    public void RequestRestart()
    {
        lock (_stateLock)
        {
            _restartRequired = true;
        }
    }

    /// <summary>
    /// Cancels <see cref="AgentToolsStopped"/> and gives later callers a fresh token.
    /// </summary>
    private void CancelAgentTools()
    {
        CancellationTokenSource old;
        lock (_stateLock)
        {
            old = _agentToolsStop;
            _agentToolsStop = new CancellationTokenSource();
        }

        try
        {
            old.Cancel();
        }
        finally
        {
            old.Dispose();
        }
    }

    /// <summary>
    /// The running backend, or null when none is started.
    /// </summary>
    private IAgentBackend? GetInner()
    {
        lock (_stateLock)
        {
            return _inner;
        }
    }

    /// <summary>
    /// The running backend; throws when none is started.
    /// </summary>
    private IAgentBackend RequireInner() =>
        GetInner() ?? throw new InvalidOperationException($"{DisplayName} is not running.");

    #endregion

    #region Process start

    /// <summary>
    /// Serializes appends to the raw log file.
    /// </summary>
    private readonly Lock _rawLogLock = new();

    /// <summary>
    /// Starts the agent process when none is running (see <see cref="EnsureStartedAsync"/>).
    /// </summary>
    public Task StartAsync(AgentStartOptions options, CancellationToken cancellationToken = default) =>
        EnsureStartedAsync(options, hasBackgroundWork: false, isForkSourceRunning: null, cancellationToken);

    /// <summary>
    /// Ensures an underlying agent process is running with <paramref name="options"/>, serializing
    /// concurrent start requests and replacing a stopped or stale-prompt process. Returns true when
    /// a fresh underlying process was started, or false when an already-running process was reused.
    /// </summary>
    public async Task<bool> EnsureStartedAsync(
        AgentStartOptions options,
        bool hasBackgroundWork = false,
        Func<string, bool>? isForkSourceRunning = null,
        CancellationToken cancellationToken = default)
    {
        await _startGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await StartOrReuseAsync(options, hasBackgroundWork, isForkSourceRunning, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _startGate.Release();
        }
    }

    /// <summary>
    /// Lazily loads disk history into <see cref="Transcript"/> if it has not been populated yet.
    /// Safe to call from headless phone/browser serving paths.
    /// </summary>
    public bool TryHydrateTranscript(string? explicitSessionId = null)
    {
        if (Transcript.IsHistoryLoaded || _store is null) return false;

        var id = explicitSessionId ?? SessionId;
        if (string.IsNullOrWhiteSpace(id)) return false;

        try
        {
            var file = _store.FindTranscript(id);
            if (file is null || !File.Exists(file)) return false;

            var history = SessionStore.LoadHistory(file);
            return Transcript.LoadHistoryIfUnloaded(history);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Runs one start request with the start gate held: replaces a stale process, then starts and registers the new backend.
    /// </summary>
    private async Task<bool> StartOrReuseAsync(
        AgentStartOptions options,
        bool hasBackgroundWork,
        Func<string, bool>? isForkSourceRunning,
        CancellationToken cancellationToken)
    {
        var promptStamp = PromptStamp(options.SystemPromptFile);

        var taken = TryTakeBackendForReplacement(promptStamp, hasBackgroundWork, out var oldBackend, out var stopGeneration);
        if (!taken) return false;

        if (oldBackend is not null)
        {
            await oldBackend.DisposeAsync().ConfigureAwait(false);
        }

        if (IsStoppedSince(stopGeneration)) return false;

        var backend = CreateBackend(options);
        if (!TryAdoptBackend(backend, options, promptStamp, stopGeneration)) return false;

        return await StartAdoptedBackendAsync(backend, options, promptStamp, stopGeneration, isForkSourceRunning, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Detaches the running backend when it has to be replaced. Returns false (nothing to start) when the runtime is
    /// disposed or the running process can be reused.
    /// </summary>
    private bool TryTakeBackendForReplacement(
        (string? Path, DateTime Written) promptStamp,
        bool hasBackgroundWork,
        out IAgentBackend? oldBackend,
        out long stopGeneration)
    {
        oldBackend = null;
        lock (_stateLock)
        {
            stopGeneration = _stopGeneration;
            if (_disposed) return false;

            if (PromptChangedSinceStart(promptStamp, hasBackgroundWork))
            {
                _restartRequired = true;
            }

            if (_inner is { IsProcessRunning: true } && !_restartRequired) return false;

            oldBackend = _inner;
            _inner = null;
            _restartRequired = false;
            return true;
        }
    }

    /// <summary>
    /// The folder's system prompt changed (edited, or another file chosen) since the process started:
    /// the process holds the old one for good, so it restarts on the same conversation. Not while
    /// background work would die with it. Call with the state lock held.
    /// </summary>
    private bool PromptChangedSinceStart((string? Path, DateTime Written) promptStamp, bool hasBackgroundWork) =>
        Backend is AgentBackends.ClaudeCode or AgentBackends.Codex
        && _inner is { IsProcessRunning: true }
        && !_restartRequired
        && !hasBackgroundWork
        && promptStamp != _startedPrompt;

    /// <summary>
    /// True when the runtime was disposed, or stopped again, since <paramref name="stopGeneration"/> was read.
    /// </summary>
    private bool IsStoppedSince(long stopGeneration)
    {
        lock (_stateLock)
        {
            return _disposed || _stopGeneration != stopGeneration;
        }
    }

    /// <summary>
    /// Creates the backend for a start, loads the history it resumes (or marks a fresh one loaded) and wires its logging and events.
    /// </summary>
    private IAgentBackend CreateBackend(AgentStartOptions options)
    {
        var backend = _backendFactory(Backend);
        if (!string.IsNullOrWhiteSpace(options.ResumeSessionId))
        {
            TryHydrateTranscript(options.ResumeSessionId);
        }
        else
        {
            Transcript.MarkHistoryLoaded();
        }

        AttachRawLog(backend);
        backend.EventReceived += e => OnInnerEvent(backend, e);
        return backend;
    }

    /// <summary>
    /// Appends the raw protocol lines of a Claude Code process to the raw log, when one is configured.
    /// </summary>
    private void AttachRawLog(IAgentBackend backend)
    {
        if (_rawLogPath is not { } log || backend is not ClaudeCodeBackend claude) return;

        claude.RawLine += (line, outgoing) => AppendRawLogLine(log, line, outgoing);
    }

    /// <summary>
    /// Appends one protocol line to the raw log, marked as sent ("&gt;") or received ("&lt;").
    /// </summary>
    private void AppendRawLogLine(string log, string line, bool outgoing)
    {
        lock (_rawLogLock)
        {
            File.AppendAllText(log, (outgoing ? "> " : "< ") + line + Environment.NewLine);
        }
    }

    /// <summary>
    /// Registers <paramref name="backend"/> as the running one and records the options it starts with. Returns false (and
    /// disposes the backend) when the runtime was stopped meanwhile.
    /// </summary>
    private bool TryAdoptBackend(
        IAgentBackend backend,
        AgentStartOptions options,
        (string? Path, DateTime Written) promptStamp,
        long stopGeneration)
    {
        lock (_stateLock)
        {
            if (_disposed || _stopGeneration != stopGeneration)
            {
                _ = backend.DisposeAsync();
                return false;
            }

            // StartAsync can announce the session before its await completes (Codex and OpenCode do).
            // OnInnerEvent accepts only this backend's events, so register it before it can send any.
            _inner = backend;
            _startedPrompt = promptStamp;
            _workingDirectory = options.WorkingDirectory;
            _model = options.Model ?? _model;
            _effort = options.Effort ?? _effort;
            _permissionMode = options.PermissionMode ?? _permissionMode;
            _fastMode = options.FastMode;
            _ultracode = options.Ultracode;
            if (!options.ForkSession && !string.IsNullOrEmpty(options.ResumeSessionId))
            {
                _sessionId ??= options.ResumeSessionId;
            }

            _processGeneration++;
            _lastActivityUtc = DateTime.UtcNow;
            return true;
        }
    }

    /// <summary>
    /// Starts the registered backend. Returns false when the runtime was stopped during the start; a failed start
    /// unregisters the backend and rethrows.
    /// </summary>
    private async Task<bool> StartAdoptedBackendAsync(
        IAgentBackend backend,
        AgentStartOptions options,
        (string? Path, DateTime Written) promptStamp,
        long stopGeneration,
        Func<string, bool>? isForkSourceRunning,
        CancellationToken cancellationToken)
    {
        try
        {
            await DropStaleSavedPromptAsync(backend, options, promptStamp.Path, isForkSourceRunning, cancellationToken).ConfigureAwait(false);
            await backend.StartAsync(options, cancellationToken).ConfigureAwait(false);

            return await KeepIfNotStoppedAsync(backend, stopGeneration).ConfigureAwait(false);
        }
        catch
        {
            await DiscardFailedBackendAsync(backend).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Claude Code resumes a session with the system prompt it saved when the session started, not the file it is
    /// given and not what Nomad appends: when either is no longer the saved one, drop the saved copy so both apply.
    /// A fork resumes from the chat it came from, so that chat's saved copy counts, unless that chat is running now
    /// (its file is being written).
    /// </summary>
    private async Task DropStaleSavedPromptAsync(
        IAgentBackend backend,
        AgentStartOptions options,
        string? promptFile,
        Func<string, bool>? isForkSourceRunning,
        CancellationToken cancellationToken)
    {
        var from = options.ResumeSessionId;
        var forkRunning = options.ForkSession && from is not null && (isForkSourceRunning?.Invoke(from) ?? false);
        if (backend is not ClaudeCodeBackend || from is not { } id || forkRunning || _store?.FindTranscript(id) is not { } transcript)
        {
            return;
        }

        await Task.Run(() => DropSavedPromptIfStale(transcript, promptFile, options), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Drops the transcript's saved system prompt when it differs from the prompt file and what Nomad appends.
    /// </summary>
    private static void DropSavedPromptIfStale(string transcript, string? promptFile, AgentStartOptions options)
    {
        try
        {
            PromptSnapshots.DropIfStale(
                transcript,
                promptFile is null ? null : File.ReadAllText(promptFile),
                ClaudeCodeBackend.AppendedSystemPrompt(options.SuggestNewChats));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left as it is: the session keeps the prompt it has.
        }
    }

    /// <summary>
    /// Returns true when <paramref name="backend"/> is still the registered one after its start; otherwise disposes it and returns false.
    /// </summary>
    private async Task<bool> KeepIfNotStoppedAsync(IAgentBackend backend, long stopGeneration)
    {
        bool stoppedDuringStart;
        lock (_stateLock)
        {
            stoppedDuringStart = _disposed || _stopGeneration != stopGeneration || !ReferenceEquals(_inner, backend);
            if (stoppedDuringStart && ReferenceEquals(_inner, backend))
            {
                _inner = null;
            }
        }

        if (!stoppedDuringStart) return true;

        await backend.DisposeAsync().ConfigureAwait(false);
        return false;
    }

    /// <summary>
    /// Unregisters a backend whose start failed, clears the state it held, and disposes it.
    /// </summary>
    private async Task DiscardFailedBackendAsync(IAgentBackend backend)
    {
        lock (_stateLock)
        {
            if (ReferenceEquals(_inner, backend))
            {
                _inner = null;
                _isTurnRunning = false;
                _pendingPermissions.Clear();
                _pendingFolderMove = null;
            }
        }

        await backend.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// The system prompt file and when it was last written, to tell later whether it changed.
    /// </summary>
    private static (string? Path, DateTime Written) PromptStamp(string? path)
    {
        try
        {
            return (path, path is null ? default : File.GetLastWriteTimeUtc(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (path, default);
        }
    }

    #endregion

    #region Prompt queue and sending

    /// <summary>
    /// Atomically queues <paramref name="text"/> if a turn is running, or sends it immediately if idle.
    /// Returns true if queued behind a running turn, false if sent immediately.
    /// </summary>
    public async Task<bool> EnqueueOrSendAsync(
        string text,
        IReadOnlyList<PromptImage>? images = null,
        string? from = null,
        CancellationToken cancellationToken = default)
    {
        lock (_stateLock)
        {
            if (_isTurnRunning || _sendInFlight)
            {
                _queue.Add(new SessionQueueItem(Guid.NewGuid().ToString("N"), text, images, from));
                return true;
            }

            _sendInFlight = true;
        }

        try
        {
            await SendPromptCoreAsync(text, null, images, from, broadcastPrompt: true, cancellationToken).ConfigureAwait(false);
            return false;
        }
        finally
        {
            lock (_stateLock)
            {
                _sendInFlight = false;
            }
        }
    }

    /// <summary>
    /// Appends a prompt to the queue behind the running turn and returns its queue item.
    /// </summary>
    public SessionQueueItem EnqueuePrompt(string text, IReadOnlyList<PromptImage>? images = null, string? from = null)
    {
        var item = new SessionQueueItem(Guid.NewGuid().ToString("N"), text, images, from);
        lock (_stateLock)
        {
            _queue.Add(item);
        }

        return item;
    }

    /// <summary>
    /// Removes a queued prompt. Returns false when no queued prompt has that id.
    /// </summary>
    public bool RemoveQueuedPrompt(string id)
    {
        lock (_stateLock)
        {
            return _queue.RemoveAll(q => string.Equals(q.Id, id, StringComparison.Ordinal)) > 0;
        }
    }

    /// <summary>
    /// Replaces the text of a queued prompt. Returns false when no queued prompt has that id.
    /// </summary>
    public bool EditQueuedPrompt(string id, string text)
    {
        lock (_stateLock)
        {
            var idx = _queue.FindIndex(q => string.Equals(q.Id, id, StringComparison.Ordinal));
            if (idx < 0) return false;

            _queue[idx] = _queue[idx] with { Text = text };
            return true;
        }
    }

    /// <summary>
    /// Returns a copy of the queued prompts, oldest first.
    /// </summary>
    public IReadOnlyList<SessionQueueItem> GetQueuedPrompts()
    {
        lock (_stateLock)
        {
            return _queue.ToList();
        }
    }

    /// <summary>
    /// Sends a prompt to the running agent, which throws when none is running.
    /// </summary>
    public Task SendPromptAsync(
        string text,
        string? uuid = null,
        IReadOnlyList<PromptImage>? images = null,
        CancellationToken cancellationToken = default) =>
        SendPromptCoreAsync(text, uuid, images, from: null, broadcastPrompt: false, cancellationToken);

    /// <summary>
    /// Sends a prompt into the running turn when the backend supports steering; throws otherwise.
    /// </summary>
    public Task SteerAsync(
        string text,
        IReadOnlyList<PromptImage>? images,
        string uuid,
        CancellationToken cancellationToken = default) =>
        SteerAsync(text, images, uuid, from: null, cancellationToken);

    /// <summary>
    /// Sends a prompt into the running turn with an optional sender label when the backend supports steering; throws otherwise.
    /// </summary>
    public Task SteerAsync(
        string text,
        IReadOnlyList<PromptImage>? images,
        string uuid,
        string? from,
        CancellationToken cancellationToken = default)
    {
        if (GetInner() is not ISteerableBackend steerable)
        {
            throw new InvalidOperationException($"{DisplayName} does not support steering a running turn.");
        }

        Transcript.RecordUserPrompt(text, from, images);
        return steerable.SteerAsync(text, images, uuid, cancellationToken);
    }

    /// <summary>
    /// Records the prompt in the transcript, optionally broadcasts a synthetic <see cref="RemotePromptEvent"/>
    /// to enveloped subscribers (for prompts originating outside the desktop view model), and sends it to the
    /// running agent; throws when none is running.
    /// </summary>
    private async Task SendPromptCoreAsync(
        string text,
        string? uuid,
        IReadOnlyList<PromptImage>? images,
        string? from,
        bool broadcastPrompt,
        CancellationToken cancellationToken)
    {
        var backend = RequireInner();
        var effectiveUuid = uuid ?? (broadcastPrompt ? Guid.NewGuid().ToString("D") : null);
        Transcript.RecordUserPrompt(text, from, images);
        var setTurnRunning = false;
        if (broadcastPrompt) setTurnRunning = PublishExternalPrompt(text, effectiveUuid);

        try
        {
            await backend.SendPromptAsync(text, effectiveUuid, images, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            if (setTurnRunning)
            {
                lock (_stateLock)
                {
                    if (_inner is null || !_inner.IsTurnRunning) _isTurnRunning = false;
                }
            }

            throw;
        }
    }

    /// <summary>
    /// Broadcasts a synthetic <see cref="RemotePromptEvent"/> to enveloped subscribers and marks a turn running;
    /// returns whether this call flipped <see cref="_isTurnRunning"/> from false to true.
    /// </summary>
    private bool PublishExternalPrompt(string text, string? uuid)
    {
        var remoteEvent = new RemotePromptEvent(text, uuid);
        SessionEventEnvelope envelope;
        bool flippedToRunning;
        lock (_stateLock)
        {
            flippedToRunning = !_isTurnRunning;
            if (flippedToRunning) _buffer.Clear();

            _isTurnRunning = true;
            _lastActivityUtc = DateTime.UtcNow;
            _sequence++;
            envelope = new SessionEventEnvelope(_sequence, _processGeneration, remoteEvent);
            _buffer.Add(envelope);
            if (_buffer.Count > MaxBufferedEvents) _buffer.RemoveRange(0, _buffer.Count - MaxBufferedEvents);
        }

        // Only notify enveloped subscribers (daemon pipe / desktop): Transcript.RecordUserPrompt already
        // recorded this prompt, and RelayPublisher listens to EventReceived and relays TurnStartedEvent.
        EnvelopedEventReceived?.Invoke(envelope);
        return flippedToRunning;
    }

    #endregion

    #region Agent commands

    /// <summary>
    /// Answers a permission request, in the transcript and to the running agent.
    /// </summary>
    public async Task RespondAsync(
        PermissionRequest request,
        PermissionDecision decision,
        CancellationToken cancellationToken = default)
    {
        lock (_stateLock)
        {
            _pendingPermissions.RemoveAll(p => string.Equals(p.RequestId, request.RequestId, StringComparison.Ordinal));
        }

        var answerLabel = decision.Choice switch
        {
            PermissionChoice.AllowForSession => "Allowed for session",
            PermissionChoice.Allow => decision.UpdatedInput is not null ? "Answered" : "Allowed",
            _ => "Denied",
        };
        Transcript.MarkPermissionAnswered(request.RequestId, answerLabel);

        if (GetInner() is { } backend)
        {
            await backend.RespondAsync(request, decision, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Stops the running turn and cancels the tools the agent started.
    /// </summary>
    public Task InterruptAsync(CancellationToken cancellationToken = default)
    {
        CancelAgentTools();
        return GetInner() is { } backend ? backend.InterruptAsync(cancellationToken) : Task.CompletedTask;
    }

    /// <summary>
    /// Switches the model live. False when no process is running or it cannot do it.
    /// </summary>
    public async Task<bool> SetModelAsync(string model, CancellationToken cancellationToken = default)
    {
        if (GetInner() is not { IsProcessRunning: true } backend) return false;

        var ok = await backend.SetModelAsync(model, cancellationToken).ConfigureAwait(false);
        if (ok)
        {
            lock (_stateLock)
            {
                _model = model;
            }
        }

        return ok;
    }

    /// <summary>
    /// Switches the permission mode live. False when no process is running or it cannot do it.
    /// </summary>
    public async Task<bool> SetPermissionModeAsync(string mode, CancellationToken cancellationToken = default)
    {
        if (GetInner() is not { IsProcessRunning: true } backend) return false;

        var ok = await backend.SetPermissionModeAsync(mode, cancellationToken).ConfigureAwait(false);
        if (ok)
        {
            lock (_stateLock)
            {
                _permissionMode = mode;
            }
        }

        return ok;
    }

    /// <summary>
    /// Switches the reasoning effort live. False when no process is running or it cannot do it.
    /// </summary>
    public async Task<bool> SetEffortAsync(string? effort, CancellationToken cancellationToken = default)
    {
        if (GetInner() is not { IsProcessRunning: true } backend) return false;

        var ok = await backend.SetEffortAsync(effort, cancellationToken).ConfigureAwait(false);
        if (ok)
        {
            lock (_stateLock)
            {
                _effort = effort;
            }
        }

        return ok;
    }

    /// <summary>
    /// Turns fast mode on or off live. False when no process is running or it cannot do it.
    /// </summary>
    public async Task<bool> SetFastModeAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        if (GetInner() is not { IsProcessRunning: true } backend) return false;

        var ok = await backend.SetFastModeAsync(enabled, cancellationToken).ConfigureAwait(false);
        if (ok)
        {
            lock (_stateLock)
            {
                _fastMode = enabled;
            }
        }

        return ok;
    }

    /// <summary>
    /// Sets Ultracode and the size workflows aim for; null leaves one as it is. False when no process is running or it cannot do it.
    /// </summary>
    public async Task<bool> SetWorkflowSettingsAsync(bool? ultracode, string? size, CancellationToken cancellationToken = default)
    {
        if (GetInner() is not { IsProcessRunning: true } backend) return false;

        var ok = await backend.SetWorkflowSettingsAsync(ultracode, size, cancellationToken).ConfigureAwait(false);
        if (ok && ultracode.HasValue)
        {
            lock (_stateLock)
            {
                _ultracode = ultracode.Value;
            }
        }

        return ok;
    }

    /// <summary>
    /// Stops a background task (a workflow run). False when no process is running.
    /// </summary>
    public Task<bool> StopTaskAsync(string taskId, CancellationToken cancellationToken = default) =>
        GetInner() is { IsProcessRunning: true } backend
            ? backend.StopTaskAsync(taskId, cancellationToken)
            : Task.FromResult(false);

    /// <summary>
    /// Moves a running foreground command to the background when supported (Claude Code).
    /// </summary>
    public Task<bool> BackgroundTaskAsync(string taskId, CancellationToken cancellationToken = default) =>
        GetInner() is ClaudeCodeBackend { IsProcessRunning: true } claude
            ? claude.BackgroundTaskAsync(taskId, cancellationToken)
            : Task.FromResult(false);

    /// <summary>
    /// Renames the session inside its running agent process when supported (Claude Code).
    /// </summary>
    public Task<bool> RenameAsync(string title, CancellationToken cancellationToken = default) =>
        GetInner() is ClaudeCodeBackend { IsProcessRunning: true } claude
            ? claude.RenameAsync(title, cancellationToken)
            : Task.FromResult(false);

    /// <summary>
    /// Asks the running agent for a short session title; null when no process is running.
    /// </summary>
    public Task<string?> GenerateTitleAsync(string description, bool persist, CancellationToken cancellationToken = default) =>
        GetInner() is { } backend
            ? backend.GenerateTitleAsync(description, persist, cancellationToken)
            : Task.FromResult<string?>(null);

    /// <summary>
    /// Turns Remote Control on or off in the running process. Null when no process is running or it could not do it.
    /// </summary>
    public async Task<RemoteControlInfo?> SetRemoteControlAsync(
        bool enabled,
        string? name,
        string? reattachSessionId = null,
        CancellationToken cancellationToken = default)
    {
        if (GetInner() is not { IsProcessRunning: true } backend) return null;

        var info = await backend.SetRemoteControlAsync(enabled, name, reattachSessionId, cancellationToken).ConfigureAwait(false);
        lock (_stateLock)
        {
            _remoteControl = enabled && info is not null;
            _remoteControlStatus = _remoteControl ? info?.SessionUrl ?? "On" : null;
        }

        return info;
    }

    #endregion

    #region Stop and dispose

    /// <summary>
    /// Stops the agent process and clears the live state (turn, permissions, queue, buffered events).
    /// </summary>
    public async Task StopAsync()
    {
        CancelAgentTools();
        IAgentBackend? backend;
        lock (_stateLock)
        {
            _stopGeneration++;
            backend = _inner;
            _inner = null;
            _restartRequired = false;
            _isTurnRunning = false;
            _sendInFlight = false;
            _remoteControl = false;
            _remoteControlStatus = null;
            _pendingPermissions.Clear();
            _queue.Clear();
            _pendingFolderMove = null;
            _buffer.Clear();
        }

        if (backend is not null)
        {
            await backend.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Stops the session for good and waits for any start in progress to finish.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        lock (_stateLock)
        {
            if (_disposed) return;

            _disposed = true;
            _stopGeneration++;
        }

        await StopAsync().ConfigureAwait(false);

        // Wait for any in-flight EnsureStartedAsync to exit before disposing the semaphore.
        await _startGate.WaitAsync().ConfigureAwait(false);
        _startGate.Release();
        _startGate.Dispose();
    }

    #endregion

    #region Snapshot

    /// <summary>
    /// Atomically captures the runtime's current live state and all buffered events with sequence
    /// greater than <paramref name="afterSequence"/>.
    /// </summary>
    public SessionSnapshot GetSnapshot(long afterSequence = 0)
    {
        lock (_stateLock)
        {
            var inner = _inner;
            var oldest = _buffer.Count > 0 ? _buffer[0].Sequence : _sequence;
            var truncated = IsCursorBeforeBuffer(afterSequence);
            var buffered = afterSequence <= 0
                ? _buffer.ToList()
                : _buffer.Where(e => e.Sequence > afterSequence).ToList();

            return new SessionSnapshot
            {
                Key = Key,
                Backend = Backend,
                SessionId = _sessionId ?? inner?.SessionId,
                WorkingDirectory = _workingDirectory,
                Model = _model,
                Effort = _effort,
                PermissionMode = _permissionMode,
                FastMode = _fastMode,
                Ultracode = _ultracode,
                RemoteControl = _remoteControl,
                RemoteControlStatus = _remoteControlStatus,
                IsProcessRunning = inner?.IsProcessRunning == true,
                IsTurnRunning = _isTurnRunning,
                BackgroundTasks = _backgroundTasks.Count,
                SupportsSteering = inner is ISteerableBackend,
                CanSteer = inner is ISteerableBackend { CanSteer: true },
                ProcessGeneration = _processGeneration,
                LastActivityUtc = _lastActivityUtc,
                ContextTokens = _contextTokens,
                PendingFolderMove = _pendingFolderMove,
                PendingPermissions = _pendingPermissions.ToList(),
                QueuedPrompts = _queue.ToList(),
                CurrentSequence = _sequence,
                OldestBufferedSequence = oldest,
                BufferTruncated = truncated,
                BufferedEvents = buffered,
            };
        }
    }

    /// <summary>
    /// True when the caller's cursor predates the retained buffer, so some events were missed. Call with the state lock held.
    /// </summary>
    private bool IsCursorBeforeBuffer(long afterSequence) =>
        afterSequence > 0
        && afterSequence < _sequence
        && (_buffer.Count == 0 || afterSequence < _buffer[0].Sequence - 1);

    #endregion

    #region Agent events

    /// <summary>
    /// The most events kept in the catch-up buffer; older ones are dropped.
    /// </summary>
    private const int MaxBufferedEvents = 10_000;

    /// <summary>
    /// Handles one event from <paramref name="source"/>: updates the live state, buffers the event, then raises it to listeners
    /// and starts the follow-up work (disposing an exited process, sending the next queued prompt).
    /// </summary>
    private void OnInnerEvent(IAgentBackend source, AgentEvent e)
    {
        if (!TryRecordEvent(source, e, out var envelope, out var nextQueued, out var exitedBackend)) return;

        Transcript.Apply(e);
        EventReceived?.Invoke(e);
        EnvelopedEventReceived?.Invoke(envelope);

        DisposeExitedBackendInBackground(exitedBackend);
        SendQueuedPromptInBackground(nextQueued);
    }

    /// <summary>
    /// Applies the event to the live state and appends it to the buffer. Returns false when <paramref name="source"/> is no
    /// longer the running backend (the event is dropped).
    /// </summary>
    private bool TryRecordEvent(
        IAgentBackend source,
        AgentEvent e,
        [NotNullWhen(true)] out SessionEventEnvelope? envelope,
        out SessionQueueItem? nextQueued,
        out IAgentBackend? exitedBackend)
    {
        envelope = null;
        nextQueued = null;
        exitedBackend = null;

        lock (_stateLock)
        {
            if (!ReferenceEquals(source, _inner)) return false;

            _lastActivityUtc = DateTime.UtcNow;
            ApplyEventLocked(e, out nextQueued, out exitedBackend);

            envelope = BufferEventLocked(e);
            return true;
        }
    }

    /// <summary>
    /// Updates the live state for one event. Call with the state lock held. A completed turn may hand back the next queued prompt
    /// to send; an exited process hands back the backend to dispose.
    /// </summary>
    private void ApplyEventLocked(AgentEvent e, out SessionQueueItem? nextQueued, out IAgentBackend? exitedBackend)
    {
        nextQueued = null;
        exitedBackend = null;

        switch (e)
        {
            case SessionStartedEvent started:
                ApplySessionStartedLocked(started);
                break;

            case TurnStartedEvent or TurnResumedEvent or RemotePromptEvent:
                if (!_isTurnRunning)
                {
                    _buffer.Clear();
                }

                _isTurnRunning = true;
                break;

            case PermissionRequestedEvent requested:
                _pendingPermissions.Add(requested.Request);
                break;

            case PermissionCancelledEvent cancelled:
                _pendingPermissions.RemoveAll(p => string.Equals(p.RequestId, cancelled.RequestId, StringComparison.Ordinal));
                break;

            case FolderMoveApprovedEvent move:
                _pendingFolderMove = move.Path;
                break;

            case PermissionModeChangedEvent mode:
                _permissionMode = mode.Mode;
                break;

            case ModelChangedEvent model:
                _model = model.Model;
                break;

            case ContextUsageEvent usage:
                _contextTokens = usage.Tokens;
                break;

            case ContextCompactedEvent:
                _contextTokens = 0;
                break;

            case TurnCompletedEvent completed:
                nextQueued = CompleteTurnLocked(completed.Result);
                break;

            case TaskStartedEvent or WorkflowStartedEvent or TaskNotificationEvent or TaskUpdatedEvent or ForegroundTaskEndedEvent:
                TrackBackgroundTaskLocked(e);
                break;

            case ProcessExitedEvent:
                exitedBackend = ClearExitedProcessLocked();
                break;
        }
    }

    /// <summary>
    /// Takes over what the agent announced about the session. Call with the state lock held.
    /// </summary>
    private void ApplySessionStartedLocked(SessionStartedEvent started)
    {
        if (!string.IsNullOrEmpty(started.SessionId))
        {
            _sessionId = started.SessionId;
        }

        if (!string.IsNullOrEmpty(started.WorkingDirectory))
        {
            _workingDirectory = started.WorkingDirectory;
        }

        if (!string.IsNullOrEmpty(started.Model))
        {
            _model = started.Model;
        }

        if (!string.IsNullOrEmpty(started.PermissionMode))
        {
            _permissionMode = started.PermissionMode;
        }
    }

    /// <summary>
    /// Ends the running turn. A turn that was interrupted or failed discards the queue; otherwise, when the queue drains
    /// automatically, returns the next queued prompt (already removed from the queue). Call with the state lock held.
    /// </summary>
    private SessionQueueItem? CompleteTurnLocked(TurnResult result)
    {
        _isTurnRunning = false;
        _sendInFlight = false;
        _pendingPermissions.Clear();
        if (result.ContextTokens > 0)
        {
            _contextTokens = result.ContextTokens;
        }

        if (result.Interrupted || result.IsError)
        {
            _queue.Clear();
            return null;
        }

        if (!AutoDrainQueueWhenIdle || _queue.Count == 0) return null;

        var next = _queue[0];
        _queue.RemoveAt(0);
        return next;
    }

    /// <summary>
    /// Clears the state tied to the exited process and returns its backend for disposal. Call with the state lock held.
    /// </summary>
    /// <summary>
    /// A background task started or ended. Call with the state lock held.
    /// </summary>
    private void TrackBackgroundTaskLocked(AgentEvent e)
    {
        switch (e)
        {
            case TaskStartedEvent { IsBackground: true } started:
                _backgroundTasks.Add(started.TaskId);
                break;
            case WorkflowStartedEvent workflow:
                _backgroundTasks.Add(workflow.TaskId);
                break;
            case TaskNotificationEvent { TaskId: { } ended }:
                _backgroundTasks.Remove(ended);
                break;
            case TaskUpdatedEvent { Status: not ("running" or "pending") } updated:
                _backgroundTasks.Remove(updated.TaskId);
                break;
            case ForegroundTaskEndedEvent ended:
                _backgroundTasks.Remove(ended.TaskId);
                break;
        }
    }

    private IAgentBackend? ClearExitedProcessLocked()
    {
        _isTurnRunning = false;
        _backgroundTasks.Clear();
        _sendInFlight = false;
        _remoteControl = false;
        _remoteControlStatus = null;
        _pendingPermissions.Clear();
        _queue.Clear();
        _pendingFolderMove = null;
        var exitedBackend = _inner;
        _inner = null;
        _buffer.Clear();
        return exitedBackend;
    }

    /// <summary>
    /// Numbers the event and appends it to the catch-up buffer, dropping the oldest events past the limit. Call with the state lock held.
    /// </summary>
    private SessionEventEnvelope BufferEventLocked(AgentEvent e)
    {
        _sequence++;
        var envelope = new SessionEventEnvelope(_sequence, _processGeneration, e);
        _buffer.Add(envelope);
        if (_buffer.Count > MaxBufferedEvents)
        {
            _buffer.RemoveRange(0, _buffer.Count - MaxBufferedEvents);
        }

        return envelope;
    }

    /// <summary>
    /// Disposes the backend of an exited process without making the event handler wait for it.
    /// </summary>
    private static void DisposeExitedBackendInBackground(IAgentBackend? exitedBackend)
    {
        if (exitedBackend is null) return;

        _ = Task.Run(async () =>
        {
            try
            {
                await exitedBackend.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Best effort: the process has already exited.
            }
        });
    }

    /// <summary>
    /// Sends the next queued prompt without making the event handler wait for it; a failure becomes a notice in the transcript.
    /// </summary>
    private void SendQueuedPromptInBackground(SessionQueueItem? queued)
    {
        if (queued is null) return;

        _ = Task.Run(async () =>
        {
            try
            {
                await SendPromptCoreAsync(queued.Text, null, queued.Images, queued.From, broadcastPrompt: true, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Transcript.RecordNotice("Could not deliver queued message: " + ex.Message);
            }
        });
    }

    #endregion
}
