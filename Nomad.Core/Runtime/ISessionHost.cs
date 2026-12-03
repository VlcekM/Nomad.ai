using Nomad.Core.Agents;

namespace Nomad.Core.Runtime;

/// <summary>
/// Owns all live <see cref="ISessionRuntime"/> instances for a Nomad host (in-process inside
/// <c>Nomad.App</c>, or inside a separate background daemon).
/// </summary>
public interface ISessionHost : IAsyncDisposable
{
    /// <summary>Returns the existing runtime for <paramref name="key"/>, or creates one for <paramref name="backend"/>.</summary>
    ISessionRuntime GetOrCreate(string key, string backend);

    /// <summary>Returns the runtime registered under <paramref name="key"/>, or null.</summary>
    ISessionRuntime? Find(string key);

    /// <summary>Returns the first live runtime whose <see cref="IAgentBackend.SessionId"/> matches <paramref name="sessionId"/>.</summary>
    ISessionRuntime? FindBySessionId(string sessionId);

    /// <summary>Returns point-in-time snapshots of all registered runtimes.</summary>
    IReadOnlyList<SessionSnapshot> ListSnapshots();

    /// <summary>Stops and removes the runtime registered under <paramref name="key"/>, if any.</summary>
    Task RemoveAsync(string key);

    /// <summary>Stops and disposes all live runtimes owned by this host.</summary>
    Task ShutdownAllAsync();
}
