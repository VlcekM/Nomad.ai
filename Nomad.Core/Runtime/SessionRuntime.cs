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
    private const int MaxBufferedEvents = 10_000;

    private readonly Func<string, IAgentBackend> _backendFactory;
    private readonly SessionStore? _store;
    private readonly string? _rawLogPath;
    private readonly Lock _stateLock = new();
    private readonly Lock _rawLogLock = new();
    private readonly SemaphoreSlim _startGate = new(1, 1);

    private readonly List<SessionEventEnvelope> _buffer = [];
    private readonly List<PermissionRequest> _pendingPermissions = [];

    private IAgentBackend? _inner;
    private CancellationTokenSource _agentToolsStop = new();
    private bool _restartRequired;
    private bool _disposed;
    private long _stopGeneration;
    private (string? Path, DateTime Written) _startedPrompt;

    private string? _sessionId;
    private string? _workingDirectory;
    private string? _model;
    private string? _permissionMode;
    private bool _isTurnRunning;
    private long _processGeneration;
    private DateTime _lastActivityUtc = DateTime.UtcNow;
    private long _contextTokens;
    private string? _pendingFolderMove;
    private long _sequence;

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

    public string Key { get; }

    public string Backend { get; }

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

    public bool IsProcessRunning
    {
        get
        {
            IAgentBackend? inner;
            lock (_stateLock)
            {
                inner = _inner;
            }

            return inner?.IsProcessRunning == true;
        }
    }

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

    public bool SupportsSteering
    {
        get
        {
            IAgentBackend? inner;
            lock (_stateLock)
            {
                inner = _inner;
            }

            return inner is ISteerableBackend;
        }
    }

    public bool CanSteer
    {
        get
        {
            IAgentBackend? inner;
            lock (_stateLock)
            {
                inner = _inner;
            }

            return inner is ISteerableBackend { CanSteer: true };
        }
    }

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

    public event Action<AgentEvent>? EventReceived;

    public event Action<SessionEventEnvelope>? EnvelopedEventReceived;

    public void RequestRestart()
    {
        lock (_stateLock)
        {
            _restartRequired = true;
        }
    }

    public Task StartAsync(AgentStartOptions options, CancellationToken cancellationToken = default) =>
        EnsureStartedAsync(options, hasBackgroundWork: false, isForkSourceRunning: null, cancellationToken);

    public async Task<bool> EnsureStartedAsync(
        AgentStartOptions options,
        bool hasBackgroundWork = false,
        Func<string, bool>? isForkSourceRunning = null,
        CancellationToken cancellationToken = default)
    {
        await _startGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var promptStamp = PromptStamp(options.SystemPromptFile);
            IAgentBackend? oldBackend = null;
            long stopGeneration;

            lock (_stateLock)
            {
                if (_disposed)
                {
                    return false;
                }

                stopGeneration = _stopGeneration;

                // The folder's system prompt changed (edited, or another file chosen) since the process started:
                // the process holds the old one for good, so it restarts on the same conversation. Not while
                // background work would die with it.
                if (Backend is AgentBackends.ClaudeCode or AgentBackends.Codex
                    && _inner is { IsProcessRunning: true }
                    && !_restartRequired
                    && !hasBackgroundWork
                    && promptStamp != _startedPrompt)
                {
                    _restartRequired = true;
                }

                if (_inner is { IsProcessRunning: true } && !_restartRequired)
                {
                    return false;
                }

                oldBackend = _inner;
                _inner = null;
                _restartRequired = false;
            }

            if (oldBackend is not null)
            {
                await oldBackend.DisposeAsync().ConfigureAwait(false);
            }

            lock (_stateLock)
            {
                if (_disposed || _stopGeneration != stopGeneration)
                {
                    return false;
                }
            }

            var backend = _backendFactory(Backend);
            if (_rawLogPath is { } log && backend is ClaudeCodeBackend claude)
            {
                claude.RawLine += (line, outgoing) =>
                {
                    lock (_rawLogLock)
                    {
                        File.AppendAllText(log, (outgoing ? "> " : "< ") + line + Environment.NewLine);
                    }
                };
            }

            backend.EventReceived += e => OnInnerEvent(backend, e);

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
                _permissionMode = options.PermissionMode ?? _permissionMode;
                if (!options.ForkSession && !string.IsNullOrEmpty(options.ResumeSessionId))
                {
                    _sessionId ??= options.ResumeSessionId;
                }

                _processGeneration++;
                _lastActivityUtc = DateTime.UtcNow;
            }

            try
            {
                // Claude Code resumes a session with the system prompt it saved when the session started, not the file it is
                // given and not what Nomad appends: when either is no longer the saved one, drop the saved copy so both apply.
                // A fork resumes from the chat it came from, so that chat's saved copy counts, unless that chat is running now
                // (its file is being written).
                var from = options.ResumeSessionId;
                var forkRunning = options.ForkSession && from is not null && (isForkSourceRunning?.Invoke(from) ?? false);
                if (backend is ClaudeCodeBackend && from is { } id && !forkRunning && _store?.FindTranscript(id) is { } transcript)
                {
                    var promptFile = promptStamp.Path;
                    await Task.Run(() =>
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
                    }, cancellationToken).ConfigureAwait(false);
                }

                await backend.StartAsync(options, cancellationToken).ConfigureAwait(false);

                bool stoppedDuringStart;
                lock (_stateLock)
                {
                    stoppedDuringStart = _disposed || _stopGeneration != stopGeneration || !ReferenceEquals(_inner, backend);
                    if (stoppedDuringStart && ReferenceEquals(_inner, backend))
                    {
                        _inner = null;
                    }
                }

                if (stoppedDuringStart)
                {
                    await backend.DisposeAsync().ConfigureAwait(false);
                    return false;
                }

                return true;
            }
            catch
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
                throw;
            }
        }
        finally
        {
            _startGate.Release();
        }
    }

    public Task SendPromptAsync(
        string text,
        string? uuid = null,
        IReadOnlyList<PromptImage>? images = null,
        CancellationToken cancellationToken = default)
    {
        var backend = RequireInner();
        return backend.SendPromptAsync(text, uuid, images, cancellationToken);
    }

    public Task SteerAsync(
        string text,
        IReadOnlyList<PromptImage>? images,
        string uuid,
        CancellationToken cancellationToken = default)
    {
        if (GetInner() is not ISteerableBackend steerable)
        {
            throw new InvalidOperationException($"{DisplayName} does not support steering a running turn.");
        }

        return steerable.SteerAsync(text, images, uuid, cancellationToken);
    }

    public async Task RespondAsync(
        PermissionRequest request,
        PermissionDecision decision,
        CancellationToken cancellationToken = default)
    {
        lock (_stateLock)
        {
            _pendingPermissions.RemoveAll(p => string.Equals(p.RequestId, request.RequestId, StringComparison.Ordinal));
        }

        if (GetInner() is { } backend)
        {
            await backend.RespondAsync(request, decision, cancellationToken).ConfigureAwait(false);
        }
    }

    public Task InterruptAsync(CancellationToken cancellationToken = default)
    {
        CancelAgentTools();
        return GetInner() is { } backend ? backend.InterruptAsync(cancellationToken) : Task.CompletedTask;
    }

    public Task<bool> SetModelAsync(string model, CancellationToken cancellationToken = default) =>
        GetInner() is { IsProcessRunning: true } backend
            ? backend.SetModelAsync(model, cancellationToken)
            : Task.FromResult(false);

    public Task<bool> SetPermissionModeAsync(string mode, CancellationToken cancellationToken = default) =>
        GetInner() is { IsProcessRunning: true } backend
            ? backend.SetPermissionModeAsync(mode, cancellationToken)
            : Task.FromResult(false);

    public Task<bool> SetEffortAsync(string? effort, CancellationToken cancellationToken = default) =>
        GetInner() is { IsProcessRunning: true } backend
            ? backend.SetEffortAsync(effort, cancellationToken)
            : Task.FromResult(false);

    public Task<bool> SetFastModeAsync(bool enabled, CancellationToken cancellationToken = default) =>
        GetInner() is { IsProcessRunning: true } backend
            ? backend.SetFastModeAsync(enabled, cancellationToken)
            : Task.FromResult(false);

    public Task<bool> SetWorkflowSettingsAsync(bool? ultracode, string? size, CancellationToken cancellationToken = default) =>
        GetInner() is { IsProcessRunning: true } backend
            ? backend.SetWorkflowSettingsAsync(ultracode, size, cancellationToken)
            : Task.FromResult(false);

    public Task<bool> StopTaskAsync(string taskId, CancellationToken cancellationToken = default) =>
        GetInner() is { IsProcessRunning: true } backend
            ? backend.StopTaskAsync(taskId, cancellationToken)
            : Task.FromResult(false);

    public Task<bool> BackgroundTaskAsync(string taskId, CancellationToken cancellationToken = default) =>
        GetInner() is ClaudeCodeBackend { IsProcessRunning: true } claude
            ? claude.BackgroundTaskAsync(taskId, cancellationToken)
            : Task.FromResult(false);

    public Task<bool> RenameAsync(string title, CancellationToken cancellationToken = default) =>
        GetInner() is ClaudeCodeBackend { IsProcessRunning: true } claude
            ? claude.RenameAsync(title, cancellationToken)
            : Task.FromResult(false);

    public Task<string?> GenerateTitleAsync(string description, bool persist, CancellationToken cancellationToken = default) =>
        GetInner() is { } backend
            ? backend.GenerateTitleAsync(description, persist, cancellationToken)
            : Task.FromResult<string?>(null);

    public Task<RemoteControlInfo?> SetRemoteControlAsync(
        bool enabled,
        string? name,
        string? reattachSessionId = null,
        CancellationToken cancellationToken = default) =>
        GetInner() is { IsProcessRunning: true } backend
            ? backend.SetRemoteControlAsync(enabled, name, reattachSessionId, cancellationToken)
            : Task.FromResult<RemoteControlInfo?>(null);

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
            _pendingPermissions.Clear();
            _pendingFolderMove = null;
            _buffer.Clear();
        }

        if (backend is not null)
        {
            await backend.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _stopGeneration++;
        }

        await StopAsync().ConfigureAwait(false);

        // Wait for any in-flight EnsureStartedAsync to exit before disposing the semaphore.
        await _startGate.WaitAsync().ConfigureAwait(false);
        _startGate.Release();
        _startGate.Dispose();
    }

    public SessionSnapshot GetSnapshot(long afterSequence = 0)
    {
        lock (_stateLock)
        {
            var inner = _inner;
            var oldest = _buffer.Count > 0 ? _buffer[0].Sequence : _sequence;
            var truncated = afterSequence > 0 && afterSequence < _sequence
                && (_buffer.Count == 0 || afterSequence < _buffer[0].Sequence - 1);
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
                PermissionMode = _permissionMode,
                IsProcessRunning = inner?.IsProcessRunning == true,
                IsTurnRunning = _isTurnRunning,
                SupportsSteering = inner is ISteerableBackend,
                CanSteer = inner is ISteerableBackend { CanSteer: true },
                ProcessGeneration = _processGeneration,
                LastActivityUtc = _lastActivityUtc,
                ContextTokens = _contextTokens,
                PendingFolderMove = _pendingFolderMove,
                PendingPermissions = _pendingPermissions.ToList(),
                CurrentSequence = _sequence,
                OldestBufferedSequence = oldest,
                BufferTruncated = truncated,
                BufferedEvents = buffered,
            };
        }
    }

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

    private IAgentBackend? GetInner()
    {
        lock (_stateLock)
        {
            return _inner;
        }
    }

    private IAgentBackend RequireInner() =>
        GetInner() ?? throw new InvalidOperationException($"{DisplayName} is not running.");

    private void OnInnerEvent(IAgentBackend source, AgentEvent e)
    {
        SessionEventEnvelope envelope;
        lock (_stateLock)
        {
            if (!ReferenceEquals(source, _inner))
            {
                return;
            }

            _lastActivityUtc = DateTime.UtcNow;

            switch (e)
            {
                case SessionStartedEvent started:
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
                    _isTurnRunning = false;
                    _pendingPermissions.Clear();
                    if (completed.Result.ContextTokens > 0)
                    {
                        _contextTokens = completed.Result.ContextTokens;
                    }

                    break;

                case ProcessExitedEvent:
                    _isTurnRunning = false;
                    _pendingPermissions.Clear();
                    _pendingFolderMove = null;
                    _inner = null;
                    _buffer.Clear();
                    break;
            }

            _sequence++;
            envelope = new SessionEventEnvelope(_sequence, _processGeneration, e);
            _buffer.Add(envelope);
            if (_buffer.Count > MaxBufferedEvents)
            {
                _buffer.RemoveRange(0, _buffer.Count - MaxBufferedEvents);
            }
        }

        EventReceived?.Invoke(e);
        EnvelopedEventReceived?.Invoke(envelope);
    }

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
}
