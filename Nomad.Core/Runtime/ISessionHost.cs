using Nomad.Core.Agents;

namespace Nomad.Core.Runtime;

/// <summary>
/// Owns all live <see cref="ISessionRuntime"/> instances for a Nomad host (in-process inside
/// <c>Nomad.App</c>, or inside a separate background daemon).
/// </summary>
public interface ISessionHost : IAsyncDisposable
{
    /// <summary>
    /// True when live agent processes live in an external daemon that survives desktop window close.
    /// </summary>
    bool IsExternalHost { get; }

    /// <summary>
    /// Returns the existing runtime for <paramref name="key"/>, or creates one for <paramref name="backend"/>.
    /// </summary>
    ISessionRuntime GetOrCreate(string key, string backend);

    /// <summary>
    /// Returns the runtime registered under <paramref name="key"/>, or null.
    /// </summary>
    ISessionRuntime? Find(string key);

    /// <summary>
    /// Returns the first live runtime whose <see cref="IAgentBackend.SessionId"/> matches <paramref name="sessionId"/>.
    /// </summary>
    ISessionRuntime? FindBySessionId(string sessionId);

    /// <summary>
    /// Returns point-in-time snapshots of all registered runtimes.
    /// </summary>
    IReadOnlyList<SessionSnapshot> ListSnapshots();

    /// <summary>
    /// Stops and removes the runtime registered under <paramref name="key"/>, if any.
    /// </summary>
    Task RemoveAsync(string key);

    /// <summary>
    /// Detaches the desktop app on normal window close. For an in-process host this stops all live
    /// runtimes; for an external daemon host this only closes the client connection so active chats keep running.
    /// </summary>
    Task DetachAsync();

    /// <summary>
    /// Stops and disposes all live runtimes owned by this host (and stops the daemon when external).
    /// </summary>
    Task ShutdownAllAsync();
}
