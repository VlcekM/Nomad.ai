using System.Collections.Concurrent;
using Nomad.Core.Agents;
using Nomad.Core.Codex;
using Nomad.Core.OpenCode;
using Nomad.Core.Runtime;
using Nomad.Core.Runtime.Daemon;
using Nomad.Core.Sessions;
using Nomad.Core.Settings;
using Nomad.Hub.Contracts;

namespace Nomad.Core.Hub;

/// <summary>
/// Hosts <see cref="HubSync"/>, <see cref="DaemonMobileHost"/>, and per-session
/// <see cref="RelayPublisher"/> instances inside <c>Nomad.Daemon</c> so phone/browser access
/// and hub synchronization survive desktop <c>Nomad.App</c> restarts.
/// </summary>
public sealed class DaemonHubService : IAsyncDisposable
{
    private readonly SessionHost _host;
    private readonly SessionStore _store;
    private readonly string _settingsPath;
    private readonly Lock _settingsLock = new();
    private readonly Lock _stateLock = new();
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly ConcurrentDictionary<string, RelayPublisher> _relays = new(StringComparer.Ordinal);

    private NomadSettings _settings;
    private HubSync? _sync;
    private DaemonMobileHost? _mobile;
    private bool _disposed;

    private bool _isConnected;
    private string? _status;
    private bool _isSyncing;
    private double _syncFraction;
    private int _syncTotal;
    private string _syncPhaseText = "";
    private string _syncToolTip = "Syncing with Nomad Hub…";
    private bool _hubRelays;
    private bool _hubAsked;
    private string _pcName = Environment.MachineName;
    private Dictionary<string, string> _remoteHosts = new(StringComparer.Ordinal);
    private HashSet<string> _archived = new(StringComparer.Ordinal);
    private HashSet<string> _pinned = new(StringComparer.Ordinal);
    private long _settingsGeneration;

    public DaemonHubService(SessionHost host, SessionStore store, string settingsPath)
    {
        _host = host;
        _store = store;
        _settingsPath = Path.GetFullPath(settingsPath);
        _settings = SettingsStore.Load(_settingsPath);
        _pcName = _settings.HubDeviceName ?? Environment.MachineName;

        _host.SessionCreated += OnSessionCreated;
        _host.SessionRemoved += OnSessionRemoved;
    }

    /// <summary>Raised whenever Hub connection, sync progress, remote hosts, or a session's sync status changes.</summary>
    public event Action<DaemonHubState, string?>? StateChanged;

    public DaemonHubState GetState()
    {
        bool enrolled;
        bool streamLive;
        bool showThinking;
        List<string> pinned;
        List<string> archived;
        long settingsGen;
        lock (_settingsLock)
        {
            enrolled = _settings.HubDeviceId is not null && !string.IsNullOrEmpty(_settings.HubSecret);
            streamLive = _settings.HubRelay;
            showThinking = _settings.ShowThinking;
            pinned = [.. _settings.PinnedSessions];
            archived = [.. _settings.ArchivedSessions];
            settingsGen = _settingsGeneration;
        }

        lock (_stateLock)
        {
            return new DaemonHubState
            {
                IsEnrolled = enrolled,
                IsConnected = _isConnected,
                Status = _status,
                IsSyncing = _isSyncing,
                SyncFraction = _syncFraction,
                SyncTotal = _syncTotal,
                SyncPhaseText = _syncPhaseText,
                SyncToolTip = _syncToolTip,
                HubRelays = _hubRelays,
                HubAsked = _hubAsked,
                StreamLive = streamLive,
                ShowThinking = showThinking,
                SettingsGeneration = settingsGen,
                PinnedSessions = pinned,
                ArchivedSessions = archived,
                RemoteHosts = new Dictionary<string, string>(_remoteHosts, StringComparer.Ordinal),
            };
        }
    }

    public DaemonSessionSyncInfo GetSessionSyncStatus(string backend, string sessionId)
    {
        if (_sync is not { } sync || string.IsNullOrWhiteSpace(sessionId))
        {
            return new DaemonSessionSyncInfo((int)SessionSyncStatus.None, "");
        }

        var (status, detail) = sync.GetSessionSyncStatus(AgentBackends.Normalize(backend), sessionId);
        return new DaemonSessionSyncInfo((int)status, detail);
    }

    public Task StartAsync() => ReloadSettingsAsync();

    /// <summary>
    /// Reloads settings from disk and starts, updates, or stops <see cref="HubSync"/> and
    /// <see cref="DaemonMobileHost"/> to match current enrollment and relay settings.
    /// </summary>
    public async Task ReloadSettingsAsync()
    {
        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }

            if (!SettingsStore.TryLoad(_settingsPath, out var loaded) || loaded is null)
            {
                // Transient I/O or lock while desktop is saving: keep current Hub state intact.
                return;
            }

            string? oldUrl;
            string? oldSecret;
            Guid? oldDeviceId;
            lock (_settingsLock)
            {
                oldUrl = _settings.HubUrl;
                oldSecret = _settings.HubSecret;
                oldDeviceId = _settings.HubDeviceId;
                _settings = loaded;
                _pcName = loaded.HubDeviceName ?? Environment.MachineName;
            }

            var enrolled = loaded.HubDeviceId is not null && !string.IsNullOrEmpty(loaded.HubSecret);
            var credsChanged = !string.Equals(oldUrl, loaded.HubUrl, StringComparison.Ordinal)
                || !string.Equals(oldSecret, loaded.HubSecret, StringComparison.Ordinal)
                || oldDeviceId != loaded.HubDeviceId;

            if (!enrolled)
            {
                await StopLockedAsync().ConfigureAwait(false);
                RaiseStateChanged(null);
                return;
            }

            if (_sync is { } existingSync && !credsChanged)
            {
                PushFlagDiffs(existingSync, loaded);
                _mobile?.InvalidateBoard();
                RaiseStateChanged(null);
                return;
            }

            await StopLockedAsync().ConfigureAwait(false);

            if (HubClient.Unprotect(loaded.HubSecret) is not { } secret
                || !Uri.TryCreate(loaded.HubUrl, UriKind.Absolute, out var url))
            {
                RaiseStateChanged(null);
                return;
            }

            var backends = new List<ISessionFiles> { new ClaudeCodeFiles(_store) };
            if (CodexServer.HasData)
            {
                backends.Add(new CodexFiles(CodexServer.CodexHome));
            }

            if (OpenCodeServer.HasData)
            {
                backends.Add(new OpenCodeFiles(() => OpenCodeServer.ResolveExecutable(OpenCodeServer.CliPath)));
            }

            backends.Add(new AntigravityFiles(AntigravityFiles.DefaultHome, () =>
            {
                lock (_settingsLock)
                {
                    return [.. _settings.AntigravitySessions.Values];
                }
            }));

            var statePath = Path.Combine(Path.GetDirectoryName(_settingsPath)!, "hub-sync.json");
            var sync = new HubSync(
                new HubClient(url, secret),
                backends,
                statePath,
                (_, id) => _host.FindBySessionId(id) is { IsTurnRunning: true });

            sync.Status += s =>
            {
                lock (_stateLock)
                {
                    if (!ReferenceEquals(_sync, sync))
                    {
                        return;
                    }

                    _status = s;
                }

                RaiseStateChanged(null);
            };

            sync.ProgressChanged += p =>
            {
                lock (_stateLock)
                {
                    if (!ReferenceEquals(_sync, sync))
                    {
                        return;
                    }
                }

                ApplyProgress(p);
                RaiseStateChanged(null);
            };

            sync.SessionSynced += (_, id) =>
            {
                if (ReferenceEquals(_sync, sync))
                {
                    RaiseStateChanged(id);
                }
            };

            sync.ConnectionChanged += up =>
            {
                bool shouldAsk;
                lock (_stateLock)
                {
                    if (!ReferenceEquals(_sync, sync))
                    {
                        return;
                    }

                    _isConnected = up;
                    shouldAsk = up && !_hubAsked;
                }

                RaiseStateChanged(null);
                if (shouldAsk)
                {
                    _ = AskHubInfoAsync(sync);
                }
            };

            sync.RemoteHostsChanged += hosts =>
            {
                lock (_stateLock)
                {
                    if (!ReferenceEquals(_sync, sync))
                    {
                        return;
                    }

                    _remoteHosts = new Dictionary<string, string>(hosts, StringComparer.Ordinal);
                }

                RaiseStateChanged(null);
            };

            sync.StateChanged += dto =>
            {
                if (ReferenceEquals(_sync, sync))
                {
                    ApplyRemoteState(dto);
                }
            };

            sync.LeaseLost += key =>
            {
                if (ReferenceEquals(_sync, sync))
                {
                    _ = StopSessionForRemoteAsync(key.SessionId);
                }
            };

            sync.HandoffRequested += req =>
            {
                if (ReferenceEquals(_sync, sync))
                {
                    _ = HandleHandoffAsync(sync, req);
                }
            };

            sync.SessionDeleted += (_, id) =>
            {
                if (ReferenceEquals(_sync, sync))
                {
                    Task.Run(() => StopSessionForRemoteAsync(id));
                }
            };

            sync.Client.RelayInput += OnRelayInput;

            lock (_stateLock)
            {
                _sync = sync;
            }

            sync.Start();

            _archived = sync.IsFirstSync ? new HashSet<string>(StringComparer.Ordinal) : [.. loaded.ArchivedSessions];
            _pinned = sync.IsFirstSync ? new HashSet<string>(StringComparer.Ordinal) : [.. loaded.PinnedSessions];
            if (sync.IsFirstSync)
            {
                PushFlagDiffs(sync, loaded);
            }

            _mobile = new DaemonMobileHost(
                _host,
                _store,
                sync.Client,
                _settingsPath,
                GetSettingsSnapshot,
                MutateSettings,
                IsSharingEnabled);

            foreach (var runtime in _host.ListRuntimes())
            {
                AttachRelay(runtime, sync);
            }

            _ = sync.AnnounceUnlistedAsync(AgentBackends.Antigravity, [.. loaded.AntigravitySessions.Keys]);
            RaiseStateChanged(null);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public void WakeSync() => _sync?.Wake();

    public Task DeleteSessionAsync(string backend, string sessionId) =>
        _sync is { } sync && !string.IsNullOrWhiteSpace(sessionId)
            ? sync.DeleteAsync(AgentBackends.Normalize(backend), sessionId)
            : Task.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _host.SessionCreated -= OnSessionCreated;
            _host.SessionRemoved -= OnSessionRemoved;
            await StopLockedAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
            _lifecycleGate.Dispose();
        }
    }

    // ------------------------------------------------------------------ internals

    private async Task StopLockedAsync()
    {
        HubSync? sync;
        lock (_stateLock)
        {
            sync = _sync;
            _sync = null;
            _isConnected = false;
            _isSyncing = false;
            _syncFraction = 0;
            _syncTotal = 0;
            _syncPhaseText = "";
            _hubRelays = false;
            _hubAsked = false;
            _remoteHosts.Clear();
        }

        if (sync is not null)
        {
            sync.Client.RelayInput -= OnRelayInput;
        }

        // Drain relays in a loop so any concurrent OnSessionCreated cannot leak one.
        while (!_relays.IsEmpty)
        {
            foreach (var key in _relays.Keys.ToList())
            {
                if (_relays.TryRemove(key, out var relay))
                {
                    await relay.DisposeAsync().ConfigureAwait(false);
                }
            }
        }

        if (_mobile is { } mobile)
        {
            _mobile = null;
            await mobile.DisposeAsync().ConfigureAwait(false);
        }

        if (sync is not null)
        {
            await sync.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task AskHubInfoAsync(HubSync sync)
    {
        try
        {
            var info = await sync.Client.InfoAsync().ConfigureAwait(false);
            lock (_stateLock)
            {
                if (!ReferenceEquals(_sync, sync))
                {
                    return;
                }

                _hubRelays = info.RelayEnabled;
                _hubAsked = true;
                if (!string.IsNullOrWhiteSpace(info.DeviceName))
                {
                    _pcName = info.DeviceName;
                }
            }

            _mobile?.InvalidateBoard();
            RaiseStateChanged(null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or InvalidOperationException)
        {
        }
    }

    private void ApplyProgress(SyncProgress p)
    {
        lock (_stateLock)
        {
            _isSyncing = p.IsSyncing;
            _syncTotal = p.Total;
            _syncFraction = p.Total > 0 ? Math.Clamp((double)p.Completed / p.Total, 0, 1) : 0;
            _syncPhaseText = p.IsSyncing ? p.Phase : "";
            _syncToolTip = p.IsSyncing
                ? (p.Total > 0 ? $"{p.Phase} ({p.Completed}/{p.Total})" : p.Phase)
                : (p.Error ?? "Synced with Nomad Hub");
        }
    }

    private void OnSessionCreated(SessionRuntime runtime)
    {
        HubSync? sync;
        lock (_stateLock)
        {
            sync = _sync;
        }

        if (sync is not null)
        {
            AttachRelay(runtime, sync);
            if (runtime.SessionId is { Length: > 0 } sid)
            {
                _ = sync.TakeLeaseAsync(runtime.Backend, sid);
            }
        }

        _mobile?.InvalidateBoard();
    }

    private void OnSessionRemoved(SessionRuntime runtime)
    {
        if (_relays.TryRemove(runtime.Key, out var relay))
        {
            _ = relay.DisposeAsync();
        }

        HubSync? sync;
        lock (_stateLock)
        {
            sync = _sync;
        }

        if (sync is not null && runtime.SessionId is { Length: > 0 } sid)
        {
            _ = sync.ReleaseLeaseAsync(runtime.Backend, sid);
        }

        _mobile?.InvalidateBoard();
    }

    private void AttachRelay(SessionRuntime runtime, HubSync sync)
    {
        var created = new RelayPublisher(
            sync.Client,
            runtime.Backend,
            () => runtime.SessionId,
            runtime,
            _pcName,
            IsSharingEnabled);

        if (!_relays.TryAdd(runtime.Key, created))
        {
            _ = created.DisposeAsync();
            return;
        }

        // If HubSync was replaced or stopped concurrently, tear down the stale relay immediately.
        bool stale;
        lock (_stateLock)
        {
            stale = !ReferenceEquals(_sync, sync);
        }

        if (stale && _relays.TryRemove(runtime.Key, out var removed))
        {
            _ = removed.DisposeAsync();
        }
    }

    private void OnRelayInput(string backend, string sessionId, string inputJson, string from)
    {
        var input = RelayCodec.DecodeInput(inputJson);
        if (input is null || _host.FindBySessionId(sessionId) is not SessionRuntime runtime)
        {
            return;
        }

        _relays.TryGetValue(runtime.Key, out var relay);
        _ = HandleRelayInputAsync(runtime, relay, input, from);
    }

    private static async Task HandleRelayInputAsync(SessionRuntime runtime, RelayPublisher? relay, RelayInput input, string from)
    {
        try
        {
            switch (input.Kind)
            {
                case RelayInput.Prompt when !string.IsNullOrWhiteSpace(input.Text) || input.Images is { Count: > 0 }:
                    runtime.AutoDrainQueueWhenIdle = true;
                    relay?.ExpectPrompt(input.Uuid, from);
                    try
                    {
                        await runtime.EnqueueOrSendAsync(input.Text ?? "", input.Images, from).ConfigureAwait(false);
                    }
                    catch
                    {
                        relay?.ForgetExpectedPrompt();
                        throw;
                    }

                    break;
                case RelayInput.Interrupt:
                    await runtime.InterruptAsync().ConfigureAwait(false);
                    break;
                case RelayInput.Answer when input.Request is not null && input.Decision is not null:
                    await runtime.RespondAsync(input.Request, input.Decision).ConfigureAwait(false);
                    relay?.Publish(new RelayAnsweredEvent(input.Request.RequestId, from));
                    break;
                case RelayInput.Model when !string.IsNullOrWhiteSpace(input.Value):
                    if (await runtime.SetModelAsync(input.Value).ConfigureAwait(false))
                    {
                        relay?.Publish(new ModelChangedEvent(input.Value));
                    }

                    break;
                case RelayInput.Mode when !string.IsNullOrWhiteSpace(input.Value):
                    if (await runtime.SetPermissionModeAsync(input.Value).ConfigureAwait(false))
                    {
                        relay?.Publish(new PermissionModeChangedEvent(input.Value));
                    }

                    break;
                case RelayInput.Effort:
                    await runtime.SetEffortAsync(input.Value).ConfigureAwait(false);
                    break;
                case RelayInput.Fast when input.Flag is { } flag:
                    await runtime.SetFastModeAsync(flag).ConfigureAwait(false);
                    break;
                case RelayInput.StopTask when !string.IsNullOrWhiteSpace(input.Value):
                    await runtime.StopTaskAsync(input.Value).ConfigureAwait(false);
                    break;
            }
        }
        catch (Exception)
        {
        }
    }

    private void PushFlagDiffs(HubSync sync, NomadSettings settings)
    {
        SendDiff(_archived, settings.ArchivedSessions, HubNames.StateArchived);
        SendDiff(_pinned, settings.PinnedSessions, HubNames.StatePinned);

        void SendDiff(HashSet<string> before, List<string> now, string stateKey)
        {
            var current = now.ToHashSet(StringComparer.Ordinal);
            foreach (var id in current.Except(before).ToList())
            {
                _ = sync.SetStateAsync(BackendOf(id, settings), id, stateKey, "1");
            }

            foreach (var id in before.Except(current).ToList())
            {
                _ = sync.SetStateAsync(BackendOf(id, settings), id, stateKey, null);
            }

            before.Clear();
            foreach (var id in current)
            {
                before.Add(id);
            }
        }
    }

    private string BackendOf(string sessionId, NomadSettings settings)
    {
        if (_host.FindBySessionId(sessionId) is { } rt)
        {
            return rt.Backend;
        }

        if (settings.AntigravitySessions.ContainsKey(sessionId))
        {
            return AgentBackends.Antigravity;
        }

        return AgentBackends.ClaudeCode;
    }

    private void ApplyRemoteState(Nomad.Hub.Contracts.SessionStateDto dto)
    {
        var set = !string.IsNullOrEmpty(dto.Value);
        if (dto.Key == HubNames.StateArchived)
        {
            MutateSettings(s =>
            {
                s.ArchivedSessions.Remove(dto.SessionId);
                if (set)
                {
                    s.ArchivedSessions.Add(dto.SessionId);
                }
            }, pushToHub: false);
            _archived.Remove(dto.SessionId);
            if (set)
            {
                _archived.Add(dto.SessionId);
            }
        }
        else if (dto.Key == HubNames.StatePinned)
        {
            MutateSettings(s =>
            {
                s.PinnedSessions.Remove(dto.SessionId);
                if (set)
                {
                    s.PinnedSessions.Add(dto.SessionId);
                }
            }, pushToHub: false);
            _pinned.Remove(dto.SessionId);
            if (set)
            {
                _pinned.Add(dto.SessionId);
            }
        }

        _mobile?.InvalidateBoard();
    }

    private async Task StopSessionForRemoteAsync(string sessionId)
    {
        if (_host.FindBySessionId(sessionId) is { } runtime)
        {
            await runtime.StopAsync().ConfigureAwait(false);
        }
    }

    private async Task HandleHandoffAsync(HubSync sync, Nomad.Hub.Contracts.HandoffRequest req)
    {
        if (_host.FindBySessionId(req.SessionId) is { } runtime && runtime.IsProcessRunning)
        {
            await runtime.StopAsync().ConfigureAwait(false);
        }

        await sync.ReleaseLeaseAsync(req.Backend, req.SessionId).ConfigureAwait(false);
    }

    private bool IsSharingEnabled()
    {
        bool hubRelays;
        lock (_stateLock)
        {
            hubRelays = _hubRelays;
        }

        bool streamLive;
        lock (_settingsLock)
        {
            streamLive = _settings.HubRelay;
        }

        return hubRelays && streamLive;
    }

    private NomadSettings GetSettingsSnapshot()
    {
        lock (_settingsLock)
        {
            return _settings;
        }
    }

    private bool MutateSettings(Action<NomadSettings> mutate) => MutateSettings(mutate, pushToHub: true);

    private bool MutateSettings(Action<NomadSettings> mutate, bool pushToHub)
    {
        NomadSettings updated;
        lock (_settingsLock)
        {
            if (!SettingsStore.TryLoad(_settingsPath, out var fresh) || fresh is null)
            {
                return false;
            }

            mutate(fresh);
            try
            {
                SettingsStore.Save(fresh, _settingsPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;
            }

            _settings = fresh;
            _settingsGeneration++;
            updated = fresh;
        }

        if (pushToHub)
        {
            HubSync? sync;
            lock (_stateLock)
            {
                sync = _sync;
            }

            if (sync is not null)
            {
                PushFlagDiffs(sync, updated);
            }
        }

        RaiseStateChanged(null);
        return true;
    }

    private void RaiseStateChanged(string? syncedSessionId) =>
        StateChanged?.Invoke(GetState(), syncedSessionId);
}
