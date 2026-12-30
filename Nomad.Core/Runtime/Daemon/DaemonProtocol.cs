using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Nomad.Core.Agents;
using Nomad.Core.Hub;
using Nomad.Core.Protocol;
using Nomad.Core.Sessions;

namespace Nomad.Core.Runtime.Daemon;

/// <summary>
/// Wire protocol constants, messages, and NativeAOT-safe JSON serialization for local
/// communication between <c>Nomad.App</c> and <c>Nomad.Daemon</c>.
/// </summary>
public static class DaemonProtocol
{
    /// <summary>
    /// Version of the wire protocol; it is part of the default pipe name and of the hello answer.
    /// </summary>
    public const int ProtocolVersion = 1;

    /// <summary>
    /// Per-user default pipe name so multiple Windows accounts never collide on the same pipe.
    /// </summary>
    public static string DefaultPipeName()
    {
        var identity = $"{Environment.UserDomainName}\\{Environment.UserName}";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..12].ToLowerInvariant();
        return $"nomad-daemon-v{ProtocolVersion}-{hash}";
    }
}

/// <summary>
/// One request line written from client to server; <see cref="Method"/> picks the operation and the other members are its arguments.
/// </summary>
public sealed record DaemonRequest
{
    /// <summary>
    /// Correlation id the matching response carries back.
    /// </summary>
    public long Id { get; init; }

    /// <summary>
    /// Name of the operation, such as <c>hello</c> or <c>send_prompt</c>.
    /// </summary>
    public required string Method { get; init; }

    /// <summary>
    /// Key of the session the request is about.
    /// </summary>
    public string? Key { get; init; }

    /// <summary>
    /// Agent backend that runs the session.
    /// </summary>
    public string? Backend { get; init; }

    /// <summary>
    /// Options to start the session's agent process with.
    /// </summary>
    public AgentStartOptions? Options { get; init; }

    /// <summary>
    /// Whether the session still has background work running.
    /// </summary>
    public bool HasBackgroundWork { get; init; }

    /// <summary>
    /// Whether to restart the session's agent process even if it is running.
    /// </summary>
    public bool ForceRestart { get; init; }

    /// <summary>
    /// Prompt text, or the text argument of the operation.
    /// </summary>
    public string? Text { get; init; }

    /// <summary>
    /// Identifier of the prompt being sent.
    /// </summary>
    public string? Uuid { get; init; }

    /// <summary>
    /// Images attached to the prompt.
    /// </summary>
    public IReadOnlyList<PromptImage>? Images { get; init; }

    /// <summary>
    /// The permission request being answered.
    /// </summary>
    public PermissionRequest? PermissionRequest { get; init; }

    /// <summary>
    /// The answer to the permission request.
    /// </summary>
    public PermissionDecision? PermissionDecision { get; init; }

    /// <summary>
    /// String argument of the operation, such as a model, a mode, an effort, a task id or a title.
    /// </summary>
    public string? Value { get; init; }

    /// <summary>
    /// Boolean argument of the operation.
    /// </summary>
    public bool? Flag { get; init; }

    /// <summary>
    /// Workflow size argument of the operation.
    /// </summary>
    public string? Size { get; init; }

    /// <summary>
    /// Only session events after this sequence number are wanted in the snapshot.
    /// </summary>
    public long AfterSequence { get; init; }
}

/// <summary>
/// The answer to one <see cref="DaemonRequest"/>; only the member that belongs to the operation is set.
/// </summary>
public sealed record DaemonResponse
{
    /// <summary>
    /// Id of the request this answers.
    /// </summary>
    public long Id { get; init; }

    /// <summary>
    /// Whether the operation succeeded; when false, <see cref="Error"/> says why.
    /// </summary>
    public bool Ok { get; init; } = true;

    /// <summary>
    /// Message of the failure.
    /// </summary>
    public string? Error { get; init; }

    /// <summary>
    /// Result of an operation that answers yes or no.
    /// </summary>
    public bool? BoolResult { get; init; }

    /// <summary>
    /// Result of an operation that answers with text.
    /// </summary>
    public string? StringResult { get; init; }

    /// <summary>
    /// Answer to <c>hello</c>.
    /// </summary>
    public DaemonHelloPayload? Hello { get; init; }

    /// <summary>
    /// Answer to <c>ensure_started</c>.
    /// </summary>
    public DaemonStartResult? StartResult { get; init; }

    /// <summary>
    /// Answer to <c>get_snapshot</c> and <c>subscribe</c>.
    /// </summary>
    public DaemonSnapshotPayload? Snapshot { get; init; }

    /// <summary>
    /// Answer to <c>list_sessions</c>.
    /// </summary>
    public List<DaemonSessionSummary>? Sessions { get; init; }

    /// <summary>
    /// Answer to <c>set_remote_control</c>.
    /// </summary>
    public RemoteControlInfo? RemoteControl { get; init; }

    /// <summary>
    /// Answer to <c>get_hub_state</c> and <c>hub_reload</c>.
    /// </summary>
    public DaemonHubState? HubState { get; init; }

    /// <summary>
    /// Answer to <c>get_session_sync</c>.
    /// </summary>
    public DaemonSessionSyncInfo? SessionSync { get; init; }
}

/// <summary>
/// The daemon's connection to Nomad Hub and its sync progress, plus the settings the hub synchronizes.
/// </summary>
public sealed record DaemonHubState
{
    /// <summary>
    /// Whether this PC is enrolled with a hub.
    /// </summary>
    public bool IsEnrolled { get; init; }

    /// <summary>
    /// Whether the live connection to the hub is up.
    /// </summary>
    public bool IsConnected { get; init; }

    /// <summary>
    /// Text describing the connection status.
    /// </summary>
    public string? Status { get; init; }

    /// <summary>
    /// Whether a sync is running.
    /// </summary>
    public bool IsSyncing { get; init; }

    /// <summary>
    /// Progress of the running sync, from 0 to 1.
    /// </summary>
    public double SyncFraction { get; init; }

    /// <summary>
    /// Number of items the running sync has to handle.
    /// </summary>
    public int SyncTotal { get; init; }

    /// <summary>
    /// Text naming the phase of the running sync.
    /// </summary>
    public string SyncPhaseText { get; init; } = "";

    /// <summary>
    /// Tooltip shown while syncing.
    /// </summary>
    public string SyncToolTip { get; init; } = "Syncing with Nomad Hub…";

    /// <summary>
    /// Whether the hub relays between this PC and the phone.
    /// </summary>
    public bool HubRelays { get; init; }

    /// <summary>
    /// Whether the user has been asked about using a hub.
    /// </summary>
    public bool HubAsked { get; init; }

    /// <summary>
    /// Whether the live event stream to the hub is on.
    /// </summary>
    public bool StreamLive { get; init; }

    /// <summary>
    /// Whether thinking entries are shown.
    /// </summary>
    public bool ShowThinking { get; init; }

    /// <summary>
    /// Counter that grows with every change of the synchronized settings.
    /// </summary>
    public long SettingsGeneration { get; init; }

    /// <summary>
    /// Ids of the pinned sessions.
    /// </summary>
    public List<string> PinnedSessions { get; init; } = [];

    /// <summary>
    /// Ids of the archived sessions.
    /// </summary>
    public List<string> ArchivedSessions { get; init; } = [];

    /// <summary>
    /// Lightweight metadata of archived sessions stored on the hub without local files.
    /// </summary>
    public List<Nomad.Core.Hub.HubArchivedSession> ArchivedStubs { get; init; } = [];

    /// <summary>
    /// Antigravity session summaries, including phone-originated renames.
    /// </summary>
    public Dictionary<string, Nomad.Core.Sessions.SessionSummary> AntigravitySessions { get; init; } = [];

    /// <summary>
    /// Remote hosts by name.
    /// </summary>
    public Dictionary<string, string> RemoteHosts { get; init; } = [];

    /// <summary>
    /// What the chats other PCs run are doing, by session id (from the board).
    /// </summary>
    public Dictionary<string, RemoteChat> RemoteChats { get; init; } = [];
}

/// <summary>
/// Sync status of one session with the hub, as a status code and a detail text.
/// </summary>
public sealed record DaemonSessionSyncInfo(int Status, string Detail);

/// <summary>
/// A desktop notification the daemon asks its clients to show.
/// </summary>
public sealed record DaemonNotifyPayload(string Key, string? SessionId, string Title, string Message);

/// <summary>
/// A file the daemon asks its clients to show.
/// </summary>
public sealed record DaemonShowFilePayload(string Key, string? SessionId, string Path, string? Caption);

/// <summary>
/// Lightweight lifecycle notification pushed from the daemon whenever a session starts,
/// receives a prompt, completes a turn, or exits.
/// </summary>
public sealed record DaemonSessionActivityPayload(
    string Key,
    string Backend,
    string? SessionId,
    string? WorkingDirectory,
    bool IsProcessRunning,
    bool IsTurnRunning,
    DateTime LastActivityUtc);

/// <summary>
/// Answer to <c>hello</c>: the daemon's protocol version, build version and process id.
/// </summary>
public sealed record DaemonHelloPayload(int ProtocolVersion, string DaemonVersion, int ProcessId);

/// <summary>
/// Result of <c>ensure_started</c>: whether the process was started fresh, its generation, and the session snapshot.
/// </summary>
public sealed record DaemonStartResult(bool StartedFresh, long ProcessGeneration, DaemonSnapshotPayload Snapshot);

/// <summary>
/// The wire form of a <see cref="SessionSnapshot"/> without its buffered events.
/// </summary>
public sealed record DaemonSessionSummary
{
    /// <summary>
    /// Key of the session.
    /// </summary>
    public required string Key { get; init; }

    /// <summary>
    /// Agent backend that runs the session.
    /// </summary>
    public required string Backend { get; init; }

    /// <summary>
    /// Id of the session at the backend.
    /// </summary>
    public string? SessionId { get; init; }

    /// <summary>
    /// Folder the session works in.
    /// </summary>
    public string? WorkingDirectory { get; init; }

    /// <summary>
    /// Model the session uses.
    /// </summary>
    public string? Model { get; init; }

    /// <summary>
    /// Permission mode of the session.
    /// </summary>
    public string? PermissionMode { get; init; }

    /// <summary>
    /// Whether the agent process is running.
    /// </summary>
    public bool IsProcessRunning { get; init; }

    /// <summary>
    /// Whether a turn is running.
    /// </summary>
    public bool IsTurnRunning { get; init; }

    /// <summary>
    /// Whether the backend supports steering a running turn.
    /// </summary>
    public bool SupportsSteering { get; init; }

    /// <summary>
    /// Whether the running turn can be steered right now.
    /// </summary>
    public bool CanSteer { get; init; }

    /// <summary>
    /// Generation of the agent process; it grows with every restart.
    /// </summary>
    public long ProcessGeneration { get; init; }

    /// <summary>
    /// When the session last did something, in UTC.
    /// </summary>
    public DateTime LastActivityUtc { get; init; }

    /// <summary>
    /// Number of tokens in the context.
    /// </summary>
    public long ContextTokens { get; init; }

    /// <summary>
    /// Folder the agent asked to move the session to, while the user has not answered.
    /// </summary>
    public string? PendingFolderMove { get; init; }

    /// <summary>
    /// Permission requests waiting for an answer.
    /// </summary>
    public List<PermissionRequest> PendingPermissions { get; init; } = [];

    /// <summary>
    /// Prompts queued behind the running turn.
    /// </summary>
    public List<SessionQueueItem> QueuedPrompts { get; init; } = [];

    /// <summary>
    /// Sequence number of the latest session event.
    /// </summary>
    public long CurrentSequence { get; init; }

    /// <summary>
    /// Takes the summary part of a snapshot.
    /// </summary>
    public static DaemonSessionSummary FromSnapshot(SessionSnapshot s) => new()
    {
        Key = s.Key,
        Backend = s.Backend,
        SessionId = s.SessionId,
        WorkingDirectory = s.WorkingDirectory,
        Model = s.Model,
        PermissionMode = s.PermissionMode,
        IsProcessRunning = s.IsProcessRunning,
        IsTurnRunning = s.IsTurnRunning,
        SupportsSteering = s.SupportsSteering,
        CanSteer = s.CanSteer,
        ProcessGeneration = s.ProcessGeneration,
        LastActivityUtc = s.LastActivityUtc,
        ContextTokens = s.ContextTokens,
        PendingFolderMove = s.PendingFolderMove,
        PendingPermissions = [.. s.PendingPermissions],
        QueuedPrompts = [.. s.QueuedPrompts],
        CurrentSequence = s.CurrentSequence,
    };

    /// <summary>
    /// Rebuilds a snapshot from the summary and the given buffer details.
    /// </summary>
    public SessionSnapshot ToSnapshot(
        long oldestBufferedSequence = 0,
        bool bufferTruncated = false,
        IReadOnlyList<SessionEventEnvelope>? bufferedEvents = null) => new()
    {
        Key = Key,
        Backend = Backend,
        SessionId = SessionId,
        WorkingDirectory = WorkingDirectory,
        Model = Model,
        PermissionMode = PermissionMode,
        IsProcessRunning = IsProcessRunning,
        IsTurnRunning = IsTurnRunning,
        SupportsSteering = SupportsSteering,
        CanSteer = CanSteer,
        ProcessGeneration = ProcessGeneration,
        LastActivityUtc = LastActivityUtc,
        ContextTokens = ContextTokens,
        PendingFolderMove = PendingFolderMove,
        PendingPermissions = PendingPermissions,
        QueuedPrompts = QueuedPrompts,
        CurrentSequence = CurrentSequence,
        OldestBufferedSequence = oldestBufferedSequence > 0 ? oldestBufferedSequence : CurrentSequence,
        BufferTruncated = bufferTruncated,
        BufferedEvents = bufferedEvents ?? [],
    };
}

/// <summary>
/// The wire form of a <see cref="SessionSnapshot"/>: the summary plus the buffered session events.
/// </summary>
public sealed record DaemonSnapshotPayload
{
    /// <summary>
    /// The snapshot without its events.
    /// </summary>
    public required DaemonSessionSummary Summary { get; init; }

    /// <summary>
    /// Sequence number of the oldest event still buffered.
    /// </summary>
    public long OldestBufferedSequence { get; init; }

    /// <summary>
    /// Whether older events were dropped from the buffer.
    /// </summary>
    public bool BufferTruncated { get; init; }

    /// <summary>
    /// The buffered session events.
    /// </summary>
    public List<DaemonEventWire> BufferedEvents { get; init; } = [];

    /// <summary>
    /// Converts a snapshot to its wire form, leaving out events that have no wire form.
    /// </summary>
    public static DaemonSnapshotPayload FromSnapshot(SessionSnapshot s)
    {
        var events = new List<DaemonEventWire>(s.BufferedEvents.Count);
        foreach (var env in s.BufferedEvents)
        {
            if (DaemonEventCodec.ToWire(env) is { } wire) events.Add(wire);
        }

        return new DaemonSnapshotPayload
        {
            Summary = DaemonSessionSummary.FromSnapshot(s),
            OldestBufferedSequence = s.OldestBufferedSequence,
            BufferTruncated = s.BufferTruncated,
            BufferedEvents = events,
        };
    }

    /// <summary>
    /// Converts the wire form back to a snapshot, leaving out events that cannot be decoded.
    /// </summary>
    public SessionSnapshot ToSnapshot()
    {
        var events = new List<SessionEventEnvelope>(BufferedEvents.Count);
        foreach (var wire in BufferedEvents)
        {
            if (DaemonEventCodec.FromWire(wire) is { } env) events.Add(env);
        }

        return Summary.ToSnapshot(OldestBufferedSequence, BufferTruncated, events);
    }
}

/// <summary>
/// One session event on the wire: its sequence, process generation, type name, and JSON body.
/// </summary>
public sealed record DaemonEventWire(long Sequence, long ProcessGeneration, string EventType, JsonElement EventData);

/// <summary>
/// Single line written from server to client: a response to a request (<c>Kind == "response"</c>),
/// a pushed session event (<c>Kind == "event"</c>), or a pushed Hub state update (<c>Kind == "hub_state"</c>).
/// </summary>
public sealed record DaemonServerFrame
{
    /// <summary>
    /// What the frame carries: <c>response</c>, <c>event</c>, <c>hub_state</c>, <c>notify</c> or <c>show_file</c>.
    /// </summary>
    public required string Kind { get; init; }

    /// <summary>
    /// The response, for a <c>response</c> frame.
    /// </summary>
    public DaemonResponse? Response { get; init; }

    /// <summary>
    /// Key of the session the event belongs to, for an <c>event</c> frame.
    /// </summary>
    public string? Key { get; init; }

    /// <summary>
    /// The session event, for an <c>event</c> frame.
    /// </summary>
    public DaemonEventWire? Event { get; init; }

    /// <summary>
    /// The hub state, for a <c>hub_state</c> frame.
    /// </summary>
    public DaemonHubState? HubState { get; init; }

    /// <summary>
    /// Id of the session whose sync just finished, for a <c>hub_state</c> frame.
    /// </summary>
    public string? SyncedSessionId { get; init; }

    /// <summary>
    /// The notification, for a <c>notify</c> frame.
    /// </summary>
    public DaemonNotifyPayload? Notify { get; init; }

    /// <summary>
    /// The file to show, for a <c>show_file</c> frame.
    /// </summary>
    public DaemonShowFilePayload? ShowFile { get; init; }

    /// <summary>
    /// Session lifecycle activity pushed for <c>Kind == "session_activity"</c>.
    /// </summary>
    public DaemonSessionActivityPayload? SessionActivity { get; init; }
}

/// <summary>
/// Encodes and decodes all <see cref="AgentEvent"/> subtypes without reflection.
/// </summary>
public static class DaemonEventCodec
{
    /// <summary>
    /// Serialization info of each event type, by its CLR type.
    /// </summary>
    private static readonly Dictionary<Type, JsonTypeInfo> ByType = new();

    /// <summary>
    /// Serialization info of each event type, by its type name as written on the wire.
    /// </summary>
    private static readonly Dictionary<string, JsonTypeInfo> ByName = new(StringComparer.Ordinal);

    static DaemonEventCodec()
    {
        var c = DaemonJsonContext.Default;
        foreach (var info in new JsonTypeInfo[]
        {
            c.SessionStartedEvent, c.AccountInfoEvent, c.TurnStartedEvent, c.TurnResumedEvent,
            c.RemotePromptEvent, c.PromptTakenEvent, c.TaskNotificationEvent, c.ForegroundTaskEndedEvent,
            c.SubagentStateEvent, c.TaskStartedEvent, c.WorkflowStartedEvent, c.WorkflowProgressEvent,
            c.WorkflowSettingsEvent, c.TaskUpdatedEvent, c.RemoteControlStateEvent, c.CommandOutputEvent,
            c.PromptSuggestionEvent, c.AssistantMessageStartedEvent, c.BlockStartedEvent, c.TextDeltaEvent,
            c.ThinkingDeltaEvent, c.BlockCompletedEvent, c.ToolCallEvent, c.ToolResultEvent,
            c.PermissionRequestedEvent, c.PermissionCancelledEvent, c.FolderMoveApprovedEvent,
            c.PermissionModeChangedEvent, c.ModelChangedEvent, c.StatusEvent, c.HookContextEvent,
            c.ContextUsageEvent, c.ContextCompactedEvent, c.TurnCompletedEvent, c.AgentErrorEvent,
            c.ProcessExitedEvent, c.RelayAnsweredEvent, c.RelayContextEvent, c.RelayPromptEvent,
        })
        {
            ByType[info.Type] = info;
            ByName[info.Type.Name] = info;
        }
    }

    /// <summary>
    /// Encodes an event envelope, or returns null for an event type that has no wire form.
    /// </summary>
    public static DaemonEventWire? ToWire(SessionEventEnvelope envelope)
    {
        if (!ByType.TryGetValue(envelope.Event.GetType(), out var info)) return null;

        var element = JsonSerializer.SerializeToElement(envelope.Event, info);
        return new DaemonEventWire(envelope.Sequence, envelope.ProcessGeneration, info.Type.Name, element);
    }

    /// <summary>
    /// Decodes an event envelope, or returns null for an unknown event type or a body that does not parse.
    /// </summary>
    public static SessionEventEnvelope? FromWire(DaemonEventWire wire)
    {
        if (!ByName.TryGetValue(wire.EventType, out var info)) return null;

        try
        {
            return wire.EventData.Deserialize(info) is AgentEvent e
                ? new SessionEventEnvelope(wire.Sequence, wire.ProcessGeneration, e)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, Converters = [typeof(OptionalJsonElementConverter)])]
[JsonSerializable(typeof(DaemonRequest))]
[JsonSerializable(typeof(DaemonResponse))]
[JsonSerializable(typeof(DaemonServerFrame))]
[JsonSerializable(typeof(DaemonHelloPayload))]
[JsonSerializable(typeof(DaemonStartResult))]
[JsonSerializable(typeof(DaemonSessionSummary))]
[JsonSerializable(typeof(DaemonSnapshotPayload))]
[JsonSerializable(typeof(DaemonHubState))]
[JsonSerializable(typeof(Nomad.Core.Hub.HubArchivedSession))]
[JsonSerializable(typeof(DaemonSessionSyncInfo))]
[JsonSerializable(typeof(DaemonNotifyPayload))]
[JsonSerializable(typeof(DaemonShowFilePayload))]
[JsonSerializable(typeof(DaemonSessionActivityPayload))]
[JsonSerializable(typeof(DaemonEventWire))]
[JsonSerializable(typeof(AgentStartOptions))]
[JsonSerializable(typeof(PromptImage))]
[JsonSerializable(typeof(PermissionRequest))]
[JsonSerializable(typeof(PermissionDecision))]
[JsonSerializable(typeof(SessionQueueItem))]
[JsonSerializable(typeof(RemoteControlInfo))]
[JsonSerializable(typeof(SessionStartedEvent))]
[JsonSerializable(typeof(AccountInfoEvent))]
[JsonSerializable(typeof(TurnStartedEvent))]
[JsonSerializable(typeof(TurnResumedEvent))]
[JsonSerializable(typeof(RemotePromptEvent))]
[JsonSerializable(typeof(PromptTakenEvent))]
[JsonSerializable(typeof(TaskNotificationEvent))]
[JsonSerializable(typeof(ForegroundTaskEndedEvent))]
[JsonSerializable(typeof(SubagentStateEvent))]
[JsonSerializable(typeof(TaskStartedEvent))]
[JsonSerializable(typeof(WorkflowStartedEvent))]
[JsonSerializable(typeof(WorkflowProgressEvent))]
[JsonSerializable(typeof(WorkflowSettingsEvent))]
[JsonSerializable(typeof(TaskUpdatedEvent))]
[JsonSerializable(typeof(RemoteControlStateEvent))]
[JsonSerializable(typeof(CommandOutputEvent))]
[JsonSerializable(typeof(PromptSuggestionEvent))]
[JsonSerializable(typeof(AssistantMessageStartedEvent))]
[JsonSerializable(typeof(BlockStartedEvent))]
[JsonSerializable(typeof(TextDeltaEvent))]
[JsonSerializable(typeof(ThinkingDeltaEvent))]
[JsonSerializable(typeof(BlockCompletedEvent))]
[JsonSerializable(typeof(ToolCallEvent))]
[JsonSerializable(typeof(ToolResultEvent))]
[JsonSerializable(typeof(PermissionRequestedEvent))]
[JsonSerializable(typeof(PermissionCancelledEvent))]
[JsonSerializable(typeof(FolderMoveApprovedEvent))]
[JsonSerializable(typeof(PermissionModeChangedEvent))]
[JsonSerializable(typeof(ModelChangedEvent))]
[JsonSerializable(typeof(StatusEvent))]
[JsonSerializable(typeof(HookContextEvent))]
[JsonSerializable(typeof(ContextUsageEvent))]
[JsonSerializable(typeof(ContextCompactedEvent))]
[JsonSerializable(typeof(TurnCompletedEvent))]
[JsonSerializable(typeof(AgentErrorEvent))]
[JsonSerializable(typeof(ProcessExitedEvent))]
[JsonSerializable(typeof(RelayAnsweredEvent))]
[JsonSerializable(typeof(RelayContextEvent))]
[JsonSerializable(typeof(RelayPromptEvent))]
public sealed partial class DaemonJsonContext : JsonSerializerContext;
