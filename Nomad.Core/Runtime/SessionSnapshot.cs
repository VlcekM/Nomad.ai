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
    public required string Key { get; init; }
    public required string Backend { get; init; }
    public string? SessionId { get; init; }
    public string? WorkingDirectory { get; init; }
    public string? Model { get; init; }
    public string? Effort { get; init; }
    public string? PermissionMode { get; init; }
    public bool FastMode { get; init; }
    public bool Ultracode { get; init; }
    public bool RemoteControl { get; init; }
    public string? RemoteControlStatus { get; init; }
    public bool IsProcessRunning { get; init; }
    public bool IsTurnRunning { get; init; }
    public bool SupportsSteering { get; init; }
    public bool CanSteer { get; init; }
    public long ProcessGeneration { get; init; }
    public DateTime LastActivityUtc { get; init; }
    public long ContextTokens { get; init; }
    public string? PendingFolderMove { get; init; }
    public IReadOnlyList<PermissionRequest> PendingPermissions { get; init; } = [];
    public IReadOnlyList<SessionQueueItem> QueuedPrompts { get; init; } = [];
    public long CurrentSequence { get; init; }

    /// <summary>Sequence number of the oldest event still retained in the buffer (or <see cref="CurrentSequence"/> when empty).</summary>
    public long OldestBufferedSequence { get; init; }

    /// <summary>True when the caller's <c>afterSequence</c> cursor predates the retained buffer, so some events were missed.</summary>
    public bool BufferTruncated { get; init; }

    public IReadOnlyList<SessionEventEnvelope> BufferedEvents { get; init; } = [];
}
