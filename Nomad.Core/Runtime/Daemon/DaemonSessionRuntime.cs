using Nomad.Core.Agents;
using Nomad.Core.Protocol;

namespace Nomad.Core.Runtime.Daemon;

/// <summary>
/// Client-side proxy implementing <see cref="ISessionRuntime"/> over a <see cref="DaemonSessionHost"/>
/// named-pipe connection. Caches live state locally, buffers early pushed events during attach so no
/// live event is lost between <c>subscribe</c> and handler wiring, and never drops slightly reordered
/// live events.
/// </summary>
public sealed class DaemonSessionRuntime : ISessionRuntime
{
    #region State

    /// <summary>
    /// The connection to the daemon that requests go through.
    /// </summary>
    private readonly DaemonSessionHost _host;

    /// <summary>
    /// Guards every cached field below.
    /// </summary>
    private readonly Lock _stateLock = new();

    /// <summary>
    /// The permission requests still waiting for an answer.
    /// </summary>
    private readonly List<PermissionRequest> _pendingPermissions = [];

    /// <summary>
    /// Whether the next start must restart the agent process, as <see cref="RequestRestart"/> asked.
    /// </summary>
    private bool _restartRequested;

    /// <summary>
    /// The agent's session id, once known.
    /// </summary>
    private string? _sessionId;

    /// <summary>
    /// The folder the agent works in, once known.
    /// </summary>
    private string? _workingDirectory;

    /// <summary>
    /// The model in use, once known.
    /// </summary>
    private string? _model;

    /// <summary>
    /// The permission mode in use, once known.
    /// </summary>
    private string? _permissionMode;

    /// <summary>
    /// Whether the agent process runs.
    /// </summary>
    private bool _isProcessRunning;

    /// <summary>
    /// Whether a turn is in progress.
    /// </summary>
    private bool _isTurnRunning;

    /// <summary>
    /// Whether the backend accepts messages in the middle of a turn.
    /// </summary>
    private bool _supportsSteering;

    /// <summary>
    /// Whether a message can be steered into the running turn right now.
    /// </summary>
    private bool _canSteer;

    /// <summary>
    /// How many times the agent process has started; 0 while disconnected.
    /// </summary>
    private long _processGeneration;

    /// <summary>
    /// When the last event arrived.
    /// </summary>
    private DateTime _lastActivityUtc = DateTime.UtcNow;

    /// <summary>
    /// The tokens in the context window.
    /// </summary>
    private long _contextTokens;

    /// <summary>
    /// The folder a move was approved to, until the chat acts on it.
    /// </summary>
    private string? _pendingFolderMove;

    /// <summary>
    /// The sequence number of the last event received.
    /// </summary>
    private long _highestSequence;

    /// <summary>
    /// A proxy for the session with this chat key, optionally filled from a snapshot the daemon reported.
    /// </summary>
    internal DaemonSessionRuntime(DaemonSessionHost host, string key, string backend, SessionSnapshot? initial = null)
    {
        _host = host;
        Key = key;
        Backend = AgentBackends.Normalize(backend);
        if (initial is not null)
        {
            ApplySnapshot(initial);
        }
    }

    /// <summary>
    /// The chat key.
    /// </summary>
    public string Key { get; }

    /// <summary>
    /// The normalized backend name.
    /// </summary>
    public string Backend { get; }

    /// <summary>
    /// The backend's display name.
    /// </summary>
    public string DisplayName => AgentBackends.Name(Backend);

    /// <summary>
    /// The agent's session id; null until known.
    /// </summary>
    public string? SessionId { get { lock (_stateLock) return _sessionId; } }

    /// <summary>
    /// The folder the agent works in; null until known.
    /// </summary>
    public string? WorkingDirectory { get { lock (_stateLock) return _workingDirectory; } }

    /// <summary>
    /// The model in use; null until known.
    /// </summary>
    public string? Model { get { lock (_stateLock) return _model; } }

    /// <summary>
    /// The permission mode in use; null until known.
    /// </summary>
    public string? PermissionMode { get { lock (_stateLock) return _permissionMode; } }

    /// <summary>
    /// Whether the agent process runs.
    /// </summary>
    public bool IsProcessRunning { get { lock (_stateLock) return _isProcessRunning; } }

    /// <summary>
    /// Whether a turn is in progress.
    /// </summary>
    public bool IsTurnRunning { get { lock (_stateLock) return _isTurnRunning; } }

    /// <summary>
    /// Whether the backend accepts messages in the middle of a turn.
    /// </summary>
    public bool SupportsSteering { get { lock (_stateLock) return _supportsSteering; } }

    /// <summary>
    /// Whether a message can be steered into the running turn right now.
    /// </summary>
    public bool CanSteer { get { lock (_stateLock) return _canSteer; } }

    /// <summary>
    /// How many times the agent process has started.
    /// </summary>
    public long ProcessGeneration { get { lock (_stateLock) return _processGeneration; } }

    /// <summary>
    /// When the last event arrived.
    /// </summary>
    public DateTime LastActivityUtc { get { lock (_stateLock) return _lastActivityUtc; } }

    /// <summary>
    /// The sequence number of the last event received.
    /// </summary>
    public long CurrentSequence { get { lock (_stateLock) return _highestSequence; } }

    /// <summary>
    /// Never cancelled: the agent's tools run in the daemon, not here.
    /// </summary>
    public CancellationToken AgentToolsStopped => CancellationToken.None;

    /// <summary>
    /// Makes the next <see cref="EnsureStartedAsync"/> restart the agent process.
    /// </summary>
    public void RequestRestart()
    {
        lock (_stateLock)
        {
            _restartRequested = true;
        }
    }

    /// <summary>
    /// The state as a snapshot, built from the cached fields.
    /// </summary>
    public SessionSnapshot GetSnapshot(long afterSequence = 0)
    {
        lock (_stateLock)
        {
            return new SessionSnapshot
            {
                Key = Key,
                Backend = Backend,
                SessionId = _sessionId,
                WorkingDirectory = _workingDirectory,
                Model = _model,
                PermissionMode = _permissionMode,
                IsProcessRunning = _isProcessRunning,
                IsTurnRunning = _isTurnRunning,
                SupportsSteering = _supportsSteering,
                CanSteer = _canSteer,
                ProcessGeneration = _processGeneration,
                LastActivityUtc = _lastActivityUtc,
                ContextTokens = _contextTokens,
                PendingFolderMove = _pendingFolderMove,
                PendingPermissions = _pendingPermissions.ToList(),
                CurrentSequence = _highestSequence,
                OldestBufferedSequence = _highestSequence,
            };
        }
    }

    /// <summary>
    /// Replaces the cached state with the daemon's snapshot.
    /// </summary>
    internal void ApplySnapshot(SessionSnapshot s)
    {
        lock (_stateLock)
        {
            ApplySnapshotLocked(s);
        }
    }

    /// <summary>
    /// <see cref="ApplySnapshot"/> for a caller already holding the state lock.
    /// </summary>
    private void ApplySnapshotLocked(SessionSnapshot s)
    {
        _sessionId = s.SessionId ?? _sessionId;
        _workingDirectory = s.WorkingDirectory ?? _workingDirectory;
        _model = s.Model ?? _model;
        _permissionMode = s.PermissionMode ?? _permissionMode;
        _isProcessRunning = s.IsProcessRunning;
        _isTurnRunning = s.IsTurnRunning;
        _supportsSteering = s.SupportsSteering;
        _canSteer = s.CanSteer;
        _processGeneration = s.ProcessGeneration;
        _lastActivityUtc = s.LastActivityUtc;
        _contextTokens = s.ContextTokens;
        _pendingFolderMove = s.PendingFolderMove;
        _pendingPermissions.Clear();
        _pendingPermissions.AddRange(s.PendingPermissions);
        _highestSequence = s.CurrentSequence;
    }

    #endregion

    #region Attaching and live events

    /// <summary>
    /// Events that arrived while attaching, held until <see cref="CompleteAttach"/>.
    /// </summary>
    private readonly List<SessionEventEnvelope> _earlyAttachBuffer = [];

    /// <summary>
    /// Whether events are being held in <see cref="_earlyAttachBuffer"/>.
    /// </summary>
    private bool _bufferingAttach;

    /// <summary>
    /// The sequence number the subscribe snapshot already covers; live events up to it are duplicates.
    /// </summary>
    private long _replayedUpToSequence;

    /// <summary>
    /// Raised for each live event.
    /// </summary>
    public event Action<AgentEvent>? EventReceived;

    /// <summary>
    /// Raised for each live event, with its sequence number and process generation.
    /// </summary>
    public event Action<SessionEventEnvelope>? EnvelopedEventReceived;

    /// <summary>
    /// Subscribes to live events for this session and returns the daemon's current snapshot with any
    /// buffered events after <paramref name="afterSequence"/>. Early live events that arrive during
    /// the subscribe round-trip are held until <see cref="CompleteAttach"/> is called after the
    /// caller has wired its event handlers, preventing any lost events or stale snapshot overwrites.
    /// </summary>
    public async Task<SessionSnapshot> SubscribeAsync(long afterSequence = 0, bool attachOnly = false, CancellationToken cancellationToken = default)
    {
        lock (_stateLock)
        {
            _bufferingAttach = true;
            _earlyAttachBuffer.Clear();
        }

        try
        {
            var request = new DaemonRequest
            {
                Method = "subscribe",
                Key = Key,
                Backend = Backend,
                Flag = attachOnly ? true : null,
                AfterSequence = afterSequence,
            };
            var response = await _host.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.Snapshot is not { } payload)
            {
                throw new InvalidOperationException("Daemon returned an empty subscribe snapshot.");
            }

            var snapshot = payload.ToSnapshot();
            lock (_stateLock)
            {
                ApplySnapshotLocked(snapshot);
                _replayedUpToSequence = snapshot.CurrentSequence;
            }

            return snapshot;
        }
        catch
        {
            lock (_stateLock)
            {
                _bufferingAttach = false;
                _earlyAttachBuffer.Clear();
            }

            throw;
        }
    }

    /// <summary>
    /// Ends the attach buffering window and flushes any live events that arrived after the subscribe
    /// snapshot while the caller was wiring its event handlers.
    /// </summary>
    public void CompleteAttach()
    {
        List<SessionEventEnvelope> toFlush;
        lock (_stateLock)
        {
            _bufferingAttach = false;
            toFlush = _earlyAttachBuffer.Where(e => e.Sequence > _replayedUpToSequence).ToList();
            _earlyAttachBuffer.Clear();
            foreach (var env in toFlush)
            {
                ApplyEventStateLocked(env);
            }
        }

        foreach (var env in toFlush)
        {
            RaiseEvent(env);
        }
    }

    /// <summary>
    /// Called when the daemon stops or disconnects unexpectedly so attached view models cleanly
    /// detach and can start a fresh daemon session on the next prompt.
    /// </summary>
    internal void OnTransportDisconnected(bool expected)
    {
        SessionEventEnvelope? exitEnvelope = null;
        lock (_stateLock)
        {
            var wasRunning = _isProcessRunning;
            ClearRunningStateLocked();
            _bufferingAttach = false;
            _earlyAttachBuffer.Clear();
            _replayedUpToSequence = 0;

            if (wasRunning)
            {
                _highestSequence++;
                var exit = new ProcessExitedEvent(0, expected, expected ? "" : "Connection to Nomad.Daemon was lost.");
                exitEnvelope = new SessionEventEnvelope(_highestSequence, _processGeneration, exit);
            }

            _processGeneration = 0;
            _highestSequence = 0;
        }

        if (exitEnvelope is { } env)
        {
            RaiseEvent(env);
        }
    }

    /// <summary>
    /// Takes an event the daemon pushed: held while attaching, dropped when the snapshot already covers it, otherwise applied and raised.
    /// </summary>
    internal void DeliverWireEvent(DaemonEventWire wire)
    {
        if (DaemonEventCodec.FromWire(wire) is not { } envelope) return;

        lock (_stateLock)
        {
            if (_bufferingAttach)
            {
                _earlyAttachBuffer.Add(envelope);
                return;
            }

            if (envelope.Sequence <= _replayedUpToSequence) return;

            ApplyEventStateLocked(envelope);
        }

        RaiseEvent(envelope);
    }

    /// <summary>
    /// Raises both event kinds for an envelope; called outside the state lock.
    /// </summary>
    private void RaiseEvent(SessionEventEnvelope envelope)
    {
        EventReceived?.Invoke(envelope.Event);
        EnvelopedEventReceived?.Invoke(envelope);
    }

    /// <summary>
    /// Marks the process and turn as stopped and drops what only a running process has pending.
    /// </summary>
    private void ClearRunningStateLocked()
    {
        _isProcessRunning = false;
        _isTurnRunning = false;
        _canSteer = false;
        _pendingPermissions.Clear();
        _pendingFolderMove = null;
    }

    /// <summary>
    /// Updates the cached state from an event; the caller holds the state lock.
    /// </summary>
    private void ApplyEventStateLocked(SessionEventEnvelope envelope)
    {
        _highestSequence = Math.Max(_highestSequence, envelope.Sequence);
        _processGeneration = Math.Max(_processGeneration, envelope.ProcessGeneration);
        _lastActivityUtc = DateTime.UtcNow;

        ApplyLifecycleEventLocked(envelope.Event);
        ApplyDetailEventLocked(envelope.Event);
    }

    /// <summary>
    /// Applies the events that start or end the process or a turn.
    /// </summary>
    private void ApplyLifecycleEventLocked(AgentEvent agentEvent)
    {
        switch (agentEvent)
        {
            case SessionStartedEvent started:
                if (!string.IsNullOrEmpty(started.SessionId)) _sessionId = started.SessionId;
                if (!string.IsNullOrEmpty(started.WorkingDirectory)) _workingDirectory = started.WorkingDirectory;
                if (!string.IsNullOrEmpty(started.Model)) _model = started.Model;
                if (!string.IsNullOrEmpty(started.PermissionMode)) _permissionMode = started.PermissionMode;
                _isProcessRunning = true;
                break;
            case TurnStartedEvent or TurnResumedEvent or RemotePromptEvent:
                _isTurnRunning = true;
                _canSteer = _supportsSteering;
                break;
            case TurnCompletedEvent done:
                _isTurnRunning = false;
                _canSteer = false;
                _pendingPermissions.Clear();
                if (done.Result.ContextTokens > 0) _contextTokens = done.Result.ContextTokens;
                break;
            case ProcessExitedEvent:
                ClearRunningStateLocked();
                break;
        }
    }

    /// <summary>
    /// Applies the events that change a setting, the context size or the pending permissions and folder move.
    /// </summary>
    private void ApplyDetailEventLocked(AgentEvent agentEvent)
    {
        switch (agentEvent)
        {
            case PermissionRequestedEvent p:
                _pendingPermissions.Add(p.Request);
                break;
            case PermissionCancelledEvent pc:
                _pendingPermissions.RemoveAll(p => string.Equals(p.RequestId, pc.RequestId, StringComparison.Ordinal));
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
        }
    }

    #endregion

    #region Requests to the daemon

    /// <summary>
    /// Starts the agent, as <see cref="EnsureStartedAsync"/> with no background work.
    /// </summary>
    public Task StartAsync(AgentStartOptions options, CancellationToken cancellationToken = default) =>
        EnsureStartedAsync(options, hasBackgroundWork: false, isForkSourceRunning: null, cancellationToken);

    /// <summary>
    /// Asks the daemon to start the agent unless it already runs; returns whether it started fresh.
    /// </summary>
    public async Task<bool> EnsureStartedAsync(
        AgentStartOptions options,
        bool hasBackgroundWork = false,
        Func<string, bool>? isForkSourceRunning = null,
        CancellationToken cancellationToken = default)
    {
        bool forceRestart;
        lock (_stateLock)
        {
            forceRestart = _restartRequested;
            _restartRequested = false;
        }

        var response = await _host.SendAsync(new DaemonRequest
        {
            Method = "ensure_started",
            Key = Key,
            Backend = Backend,
            Options = options,
            HasBackgroundWork = hasBackgroundWork,
            ForceRestart = forceRestart,
        }, cancellationToken).ConfigureAwait(false);

        if (response.StartResult is not { } result)
        {
            throw new InvalidOperationException("Daemon returned an empty start result.");
        }

        ApplySnapshot(result.Snapshot.ToSnapshot());
        return result.StartedFresh;
    }

    /// <summary>
    /// Sends a prompt to the agent.
    /// </summary>
    public Task SendPromptAsync(
        string text,
        string? uuid = null,
        IReadOnlyList<PromptImage>? images = null,
        CancellationToken cancellationToken = default) =>
        _host.SendAsync(new DaemonRequest { Method = "send_prompt", Key = Key, Text = text, Uuid = uuid, Images = images }, cancellationToken);

    /// <summary>
    /// Sends a message into the running turn.
    /// </summary>
    public Task SteerAsync(string text, IReadOnlyList<PromptImage>? images, string uuid, CancellationToken cancellationToken = default) =>
        _host.SendAsync(new DaemonRequest { Method = "steer", Key = Key, Text = text, Uuid = uuid, Images = images }, cancellationToken);

    /// <summary>
    /// Answers a permission request, dropping it from the pending ones first.
    /// </summary>
    public async Task RespondAsync(PermissionRequest request, PermissionDecision decision, CancellationToken cancellationToken = default)
    {
        lock (_stateLock)
        {
            _pendingPermissions.RemoveAll(p => string.Equals(p.RequestId, request.RequestId, StringComparison.Ordinal));
        }

        await _host.SendAsync(new DaemonRequest
        {
            Method = "respond",
            Key = Key,
            PermissionRequest = request,
            PermissionDecision = decision,
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Interrupts the running turn.
    /// </summary>
    public Task InterruptAsync(CancellationToken cancellationToken = default) =>
        _host.SendAsync(new DaemonRequest { Method = "interrupt", Key = Key }, cancellationToken);

    /// <summary>
    /// Switches the model; returns whether the daemon accepted it.
    /// </summary>
    public Task<bool> SetModelAsync(string model, CancellationToken cancellationToken = default) =>
        SendForBoolAsync(new DaemonRequest { Method = "set_model", Key = Key, Value = model }, cancellationToken);

    /// <summary>
    /// Switches the permission mode; returns whether the daemon accepted it.
    /// </summary>
    public Task<bool> SetPermissionModeAsync(string mode, CancellationToken cancellationToken = default) =>
        SendForBoolAsync(new DaemonRequest { Method = "set_permission_mode", Key = Key, Value = mode }, cancellationToken);

    /// <summary>
    /// Sets the reasoning effort; returns whether the daemon accepted it.
    /// </summary>
    public Task<bool> SetEffortAsync(string? effort, CancellationToken cancellationToken = default) =>
        SendForBoolAsync(new DaemonRequest { Method = "set_effort", Key = Key, Value = effort }, cancellationToken);

    /// <summary>
    /// Turns fast mode on or off; returns whether the daemon accepted it.
    /// </summary>
    public Task<bool> SetFastModeAsync(bool enabled, CancellationToken cancellationToken = default) =>
        SendForBoolAsync(new DaemonRequest { Method = "set_fast_mode", Key = Key, Flag = enabled }, cancellationToken);

    /// <summary>
    /// Sets the workflow options; returns whether the daemon accepted them.
    /// </summary>
    public Task<bool> SetWorkflowSettingsAsync(bool? ultracode, string? size, CancellationToken cancellationToken = default) =>
        SendForBoolAsync(new DaemonRequest { Method = "set_workflow_settings", Key = Key, Flag = ultracode, Size = size }, cancellationToken);

    /// <summary>
    /// Stops a background task; returns whether the daemon did.
    /// </summary>
    public Task<bool> StopTaskAsync(string taskId, CancellationToken cancellationToken = default) =>
        SendForBoolAsync(new DaemonRequest { Method = "stop_task", Key = Key, Value = taskId }, cancellationToken);

    /// <summary>
    /// Moves a running task to the background; returns whether the daemon did.
    /// </summary>
    public Task<bool> BackgroundTaskAsync(string taskId, CancellationToken cancellationToken = default) =>
        SendForBoolAsync(new DaemonRequest { Method = "background_task", Key = Key, Value = taskId }, cancellationToken);

    /// <summary>
    /// Renames the session; returns whether the daemon did.
    /// </summary>
    public Task<bool> RenameAsync(string title, CancellationToken cancellationToken = default) =>
        SendForBoolAsync(new DaemonRequest { Method = "rename", Key = Key, Value = title }, cancellationToken);

    /// <summary>
    /// Asks the daemon to write a title for the described chat; null when it could not.
    /// </summary>
    public async Task<string?> GenerateTitleAsync(string description, bool persist, CancellationToken cancellationToken = default)
    {
        var request = new DaemonRequest { Method = "generate_title", Key = Key, Text = description, Flag = persist };
        var response = await _host.SendAsync(request, cancellationToken).ConfigureAwait(false);
        return response.StringResult;
    }

    /// <summary>
    /// Turns Remote Control on or off; returns its connection details when on.
    /// </summary>
    public async Task<RemoteControlInfo?> SetRemoteControlAsync(
        bool enabled,
        string? name,
        string? reattachSessionId = null,
        CancellationToken cancellationToken = default)
    {
        var request = new DaemonRequest
        {
            Method = "set_remote_control",
            Key = Key,
            Flag = enabled,
            Text = name,
            Value = reattachSessionId,
        };
        var response = await _host.SendAsync(request, cancellationToken).ConfigureAwait(false);
        return response.RemoteControl;
    }

    /// <summary>
    /// Marks the session stopped locally, then asks the daemon to stop it.
    /// </summary>
    public async Task StopAsync()
    {
        lock (_stateLock)
        {
            ClearRunningStateLocked();
        }

        await _host.SendAsync(new DaemonRequest { Method = "stop_session", Key = Key }, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// Stops the session.
    /// </summary>
    public ValueTask DisposeAsync() => new(StopAsync());

    /// <summary>
    /// Sends a request and reads the daemon's yes or no answer.
    /// </summary>
    private async Task<bool> SendForBoolAsync(DaemonRequest request, CancellationToken cancellationToken)
    {
        var response = await _host.SendAsync(request, cancellationToken).ConfigureAwait(false);
        return response.BoolResult == true;
    }

    #endregion
}
