using Nomad.Core.Agents;

namespace Nomad.Core.Runtime;

/// <summary>
/// Headless runtime for one live agent session. Owns the underlying <see cref="IAgentBackend"/>
/// process lifecycle, tracks attachable live state, and buffers numbered events for mid-turn
/// catch-up. Implemented in-process by <see cref="SessionRuntime"/> and over a local transport by
/// a future daemon client.
/// </summary>
public interface ISessionRuntime : IAgentBackend, ISteerableBackend
{
    /// <summary>
    /// Stable key identifying this live session inside its <see cref="ISessionHost"/>.
    /// </summary>
    string Key { get; }

    /// <summary>
    /// Backend identifier (<see cref="AgentBackends"/> constant).
    /// </summary>
    string Backend { get; }

    /// <summary>
    /// The folder the agent works in, once known.
    /// </summary>
    string? WorkingDirectory { get; }

    /// <summary>
    /// The model the session currently uses, once known.
    /// </summary>
    string? Model { get; }

    /// <summary>
    /// The permission mode the session currently uses, once known.
    /// </summary>
    string? PermissionMode { get; }

    /// <summary>
    /// Whether the underlying backend supports mid-turn steering at all.
    /// </summary>
    bool SupportsSteering { get; }

    /// <summary>
    /// Increments each time a fresh underlying agent process is started.
    /// </summary>
    long ProcessGeneration { get; }

    /// <summary>
    /// When the runtime last received an event from its agent process.
    /// </summary>
    DateTime LastActivityUtc { get; }

    /// <summary>
    /// The sequence number of the newest event the runtime has seen.
    /// </summary>
    long CurrentSequence { get; }

    /// <summary>
    /// Cancelled when the user stops the running turn or shuts down the session.
    /// </summary>
    CancellationToken AgentToolsStopped { get; }

    /// <summary>
    /// Raised in protocol order alongside <see cref="IAgentBackend.EventReceived"/> with each event's sequence number.
    /// </summary>
    event Action<SessionEventEnvelope>? EnvelopedEventReceived;

    /// <summary>
    /// Marks the running process for replacement before the next turn or wake.
    /// </summary>
    void RequestRestart();

    /// <summary>
    /// Ensures an underlying agent process is running with <paramref name="options"/>, serializing
    /// concurrent start requests and replacing a stopped or stale-prompt process. Returns true when
    /// a fresh underlying process was started, or false when an already-running process was reused.
    /// </summary>
    Task<bool> EnsureStartedAsync(
        AgentStartOptions options,
        bool hasBackgroundWork = false,
        Func<string, bool>? isForkSourceRunning = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Moves a running foreground command to the background when supported (Claude Code).
    /// </summary>
    Task<bool> BackgroundTaskAsync(string taskId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Renames the session inside its running agent process when supported (Claude Code).
    /// </summary>
    Task<bool> RenameAsync(string title, CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically captures the runtime's current live state and all buffered events with sequence
    /// greater than <paramref name="afterSequence"/>.
    /// </summary>
    SessionSnapshot GetSnapshot(long afterSequence = 0);
}
