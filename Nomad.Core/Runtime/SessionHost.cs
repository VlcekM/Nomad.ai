using System.Collections.Concurrent;
using Nomad.Core.Agents;
using Nomad.Core.Sessions;

namespace Nomad.Core.Runtime;

/// <summary>
/// In-process registry of live <see cref="SessionRuntime"/> instances.
/// </summary>
public sealed class SessionHost : ISessionHost
{
    private readonly ConcurrentDictionary<string, SessionRuntime> _runtimes = new(StringComparer.Ordinal);
    private readonly Func<string, IAgentBackend> _backendFactory;
    private readonly SessionStore? _store;
    private readonly string? _rawLogPath;

    public SessionHost(
        SessionStore? store = null,
        string? rawLogPath = null,
        Func<string, IAgentBackend>? backendFactory = null)
    {
        _store = store;
        _rawLogPath = rawLogPath;
        _backendFactory = backendFactory ?? AgentBackends.Create;
    }

    public bool IsExternalHost => false;

    public ISessionRuntime GetOrCreate(string key, string backend)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        var normalized = AgentBackends.Normalize(backend);

        if (_runtimes.TryGetValue(key, out var existing))
        {
            if (string.Equals(existing.Backend, normalized, StringComparison.Ordinal))
            {
                return existing;
            }

            // Backend switched before a process started (or after stopping): replace with the new backend's runtime.
            var replacement = CreateRuntime(key, normalized);
            if (_runtimes.TryUpdate(key, replacement, existing))
            {
                _ = existing.DisposeAsync();
                return replacement;
            }
        }

        return _runtimes.GetOrAdd(key, k => CreateRuntime(k, normalized));
    }

    public ISessionRuntime? Find(string key) =>
        _runtimes.TryGetValue(key, out var runtime) ? runtime : null;

    public ISessionRuntime? FindBySessionId(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return null;
        }

        SessionRuntime? fallback = null;
        foreach (var runtime in _runtimes.Values)
        {
            if (string.Equals(runtime.SessionId, sessionId, StringComparison.Ordinal))
            {
                if (runtime.IsProcessRunning)
                {
                    return runtime;
                }

                fallback ??= runtime;
            }
        }

        return fallback;
    }

    public IReadOnlyList<SessionSnapshot> ListSnapshots() =>
        _runtimes.Values.Select(r => r.GetSnapshot()).ToList();

    public async Task RemoveAsync(string key)
    {
        if (_runtimes.TryRemove(key, out var runtime))
        {
            await runtime.DisposeAsync().ConfigureAwait(false);
        }
    }

    public Task DetachAsync() => ShutdownAllAsync();

    public async Task ShutdownAllAsync()
    {
        var runtimes = _runtimes.Values.ToList();
        _runtimes.Clear();
        await Task.WhenAll(runtimes.Select(r => r.DisposeAsync().AsTask())).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync() => new(ShutdownAllAsync());

    private SessionRuntime CreateRuntime(string key, string backend) =>
        new(key, backend, _backendFactory, _store, _rawLogPath);
}
