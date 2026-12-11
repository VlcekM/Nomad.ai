using Nomad.Core.Agents;
using Nomad.Core.Sessions;

namespace Nomad.Core.Runtime;

/// <summary>
/// One backend event stamped with its monotonically increasing sequence number and the process
/// generation that produced it, used by attaching clients to catch up and to drop stale events
/// from a replaced process.
/// </summary>
public sealed record SessionEventEnvelope(long Sequence, long ProcessGeneration, AgentEvent Event);

/// <summary>
/// Point-in-time headless snapshot of a live session runtime, including any buffered events after a
/// caller-supplied sequence number.
/// </summary>
public sealed record SessionSnapshot
{
    /// <summary>
    /// Stable key identifying the live session inside its host.
    /// </summary>
    public required string Key { get; init; }

    /// <summary>
    /// Backend identifier (an <see cref="AgentBackends"/> constant).
    /// </summary>
    public required string Backend { get; init; }

    /// <summary>
    /// The session id once known.
    /// </summary>
    public string? SessionId { get; init; }

    /// <summary>
    /// The folder the agent works in, once known.
    /// </summary>
    public string? WorkingDirectory { get; init; }

    /// <summary>
    /// The model the session currently uses.
    /// </summary>
    public string? Model { get; init; }

    /// <summary>
    /// The reasoning effort the session currently uses.
    /// </summary>
    public string? Effort { get; init; }

    /// <summary>
    /// The permission mode the session currently uses.
    /// </summary>
    public string? PermissionMode { get; init; }

    /// <summary>
    /// Whether fast mode is on.
    /// </summary>
    public bool FastMode { get; init; }

    /// <summary>
    /// Whether Ultracode is on (Claude may start workflows unasked).
    /// </summary>
    public bool Ultracode { get; init; }

    /// <summary>
    /// Whether Remote Control is on.
    /// </summary>
    public bool RemoteControl { get; init; }

    /// <summary>
    /// The Remote Control session URL, or "On" when there is none; null when Remote Control is off.
    /// </summary>
    public string? RemoteControlStatus { get; init; }

    /// <summary>
    /// Whether the underlying agent process is running.
    /// </summary>
    public bool IsProcessRunning { get; init; }

    /// <summary>
    /// Whether a turn is running.
    /// </summary>
    public bool IsTurnRunning { get; init; }

    /// <summary>
    /// How many background tasks of it run (subagents, commands, workflows), maybe after its turn ended.
    /// </summary>
    public int BackgroundTasks { get; init; }

    /// <summary>
    /// Whether the backend supports mid-turn steering at all.
    /// </summary>
    public bool SupportsSteering { get; init; }

    /// <summary>
    /// Whether the running turn can be steered right now.
    /// </summary>
    public bool CanSteer { get; init; }

    /// <summary>
    /// Increments each time a fresh underlying agent process is started.
    /// </summary>
    public long ProcessGeneration { get; init; }

    /// <summary>
    /// When the runtime last received an event from its agent process.
    /// </summary>
    public DateTime LastActivityUtc { get; init; }

    /// <summary>
    /// The number of tokens the conversation currently occupies in the model's context.
    /// </summary>
    public long ContextTokens { get; init; }

    /// <summary>
    /// The folder the agent was approved to move into, if any.
    /// </summary>
    public string? PendingFolderMove { get; init; }

    /// <summary>
    /// Permission requests still waiting for an answer.
    /// </summary>
    public IReadOnlyList<PermissionRequest> PendingPermissions { get; init; } = [];

    /// <summary>
    /// Prompts waiting behind the running turn.
    /// </summary>
    public IReadOnlyList<SessionQueueItem> QueuedPrompts { get; init; } = [];

    /// <summary>
    /// The sequence number of the newest event the runtime has seen.
    /// </summary>
    public long CurrentSequence { get; init; }

    /// <summary>
    /// Sequence number of the oldest event still retained in the buffer (or <see cref="CurrentSequence"/> when empty).
    /// </summary>
    public long OldestBufferedSequence { get; init; }

    /// <summary>
    /// True when the caller's <c>afterSequence</c> cursor predates the retained buffer, so some events were missed.
    /// </summary>
    public bool BufferTruncated { get; init; }

    /// <summary>
    /// The buffered events after the caller's <c>afterSequence</c> cursor, oldest first.
    /// </summary>
    public IReadOnlyList<SessionEventEnvelope> BufferedEvents { get; init; } = [];
}
