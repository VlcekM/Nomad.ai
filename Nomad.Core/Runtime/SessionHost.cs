using System.Collections.Concurrent;
using Nomad.Core.Agents;
using Nomad.Core.Sessions;

namespace Nomad.Core.Runtime;

/// <summary>
/// In-process registry of live <see cref="SessionRuntime"/> instances.
/// </summary>
public sealed class SessionHost : ISessionHost
{
    /// <summary>
    /// The live runtimes by key.
    /// </summary>
    private readonly ConcurrentDictionary<string, SessionRuntime> _runtimes = new(StringComparer.Ordinal);

    /// <summary>
    /// Creates the agent backend for a backend identifier.
    /// </summary>
    private readonly Func<string, IAgentBackend> _backendFactory;

    /// <summary>
    /// The session store the runtimes read history from; null when there is none.
    /// </summary>
    private readonly SessionStore? _store;

    /// <summary>
    /// The file the runtimes append the raw agent protocol lines to; null when logging is off.
    /// </summary>
    private readonly string? _rawLogPath;

    /// <summary>
    /// Creates a host that builds its runtimes with <paramref name="backendFactory"/>, or <see cref="AgentBackends.Create"/> when null.
    /// </summary>
    public SessionHost(
        SessionStore? store = null,
        string? rawLogPath = null,
        Func<string, IAgentBackend>? backendFactory = null)
    {
        _store = store;
        _rawLogPath = rawLogPath;
        _backendFactory = backendFactory ?? AgentBackends.Create;
    }

    /// <summary>
    /// Always false: the live agent processes belong to this process.
    /// </summary>
    public bool IsExternalHost => false;

    /// <summary>
    /// Raised when a new <see cref="SessionRuntime"/> is registered on this host.
    /// </summary>
    public event Action<SessionRuntime>? SessionCreated;

    /// <summary>
    /// Raised when a <see cref="SessionRuntime"/> is removed from this host.
    /// </summary>
    public event Action<SessionRuntime>? SessionRemoved;

    /// <summary>
    /// Returns the existing runtime for <paramref name="key"/>, or creates one for <paramref name="backend"/>.
    /// A runtime of another backend under the same key is replaced.
    /// </summary>
    public ISessionRuntime GetOrCreate(string key, string backend)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        var normalized = AgentBackends.Normalize(backend);

        if (_runtimes.TryGetValue(key, out var existing))
        {
            if (string.Equals(existing.Backend, normalized, StringComparison.Ordinal)) return existing;

            // Backend switched before a process started (or after stopping): replace with the new backend's runtime.
            var replacement = ReplaceRuntime(key, normalized, existing);
            if (replacement is not null) return replacement;
        }

        return AddRuntime(key, normalized);
    }

    /// <summary>
    /// Returns all registered runtimes.
    /// </summary>
    public IReadOnlyList<SessionRuntime> ListRuntimes() => [.. _runtimes.Values];

    /// <summary>
    /// Returns the runtime registered under <paramref name="key"/>, or null.
    /// </summary>
    public ISessionRuntime? Find(string key) =>
        _runtimes.TryGetValue(key, out var runtime) ? runtime : null;

    /// <summary>
    /// Returns the runtime whose session id matches <paramref name="sessionId"/>, preferring one with a running process.
    /// </summary>
    public ISessionRuntime? FindBySessionId(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return null;

        SessionRuntime? fallback = null;
        foreach (var runtime in _runtimes.Values)
        {
            if (!string.Equals(runtime.SessionId, sessionId, StringComparison.Ordinal)) continue;

            if (runtime.IsProcessRunning) return runtime;

            fallback ??= runtime;
        }

        return fallback;
    }

    /// <summary>
    /// Returns point-in-time snapshots of all registered runtimes.
    /// </summary>
    public IReadOnlyList<SessionSnapshot> ListSnapshots() =>
        _runtimes.Values.Select(r => r.GetSnapshot()).ToList();

    /// <summary>
    /// Stops and removes the runtime registered under <paramref name="key"/>, if any.
    /// </summary>
    public async Task RemoveAsync(string key)
    {
        if (!_runtimes.TryRemove(key, out var runtime)) return;

        SessionRemoved?.Invoke(runtime);
        await runtime.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Stops all live runtimes: with the agents in this process, closing the window ends them.
    /// </summary>
    public Task DetachAsync() => ShutdownAllAsync();

    /// <summary>
    /// Stops and disposes all live runtimes owned by this host.
    /// </summary>
    public async Task ShutdownAllAsync()
    {
        var runtimes = _runtimes.Values.ToList();
        _runtimes.Clear();
        await Task.WhenAll(runtimes.Select(r => r.DisposeAsync().AsTask())).ConfigureAwait(false);
    }

    /// <summary>
    /// Stops and disposes all live runtimes owned by this host.
    /// </summary>
    public ValueTask DisposeAsync() => new(ShutdownAllAsync());

    /// <summary>
    /// Swaps <paramref name="existing"/> for a runtime of <paramref name="backend"/>. Returns null when another caller changed the key first.
    /// </summary>
    private SessionRuntime? ReplaceRuntime(string key, string backend, SessionRuntime existing)
    {
        var replacement = CreateRuntime(key, backend);
        if (!_runtimes.TryUpdate(key, replacement, existing)) return null;

        SessionRemoved?.Invoke(existing);
        SessionCreated?.Invoke(replacement);
        _ = existing.DisposeAsync();
        return replacement;
    }

    /// <summary>
    /// Registers a runtime under <paramref name="key"/> unless another caller registered one first, and announces it when it is ours.
    /// </summary>
    private SessionRuntime AddRuntime(string key, string backend)
    {
        SessionRuntime? created = null;
        var result = _runtimes.GetOrAdd(key, k =>
        {
            created = CreateRuntime(k, backend);
            return created;
        });

        if (ReferenceEquals(result, created)) SessionCreated?.Invoke(result);

        return result;
    }

    /// <summary>
    /// Builds a runtime with this host's backend factory, store and raw log.
    /// </summary>
    private SessionRuntime CreateRuntime(string key, string backend) =>
        new(key, backend, _backendFactory, _store, _rawLogPath);
}
