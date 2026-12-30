using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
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
    #region Lifecycle

    /// <summary>
    /// The sessions this service publishes and controls.
    /// </summary>
    private readonly SessionHost _host;

    /// <summary>
    /// The store that finds the Claude Code session files to sync.
    /// </summary>
    private readonly SessionStore _store;

    /// <summary>
    /// The full path of the settings file shared with the desktop app.
    /// </summary>
    private readonly string _settingsPath;

    /// <summary>
    /// Serializes starting, reloading and stopping, so only one of them runs at a time.
    /// </summary>
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);

    /// <summary>
    /// The running hub sync, or null when this PC is not enrolled or the hub settings are unusable.
    /// </summary>
    private HubSync? _sync;

    /// <summary>
    /// The phone and browser host that runs while <see cref="_sync"/> does.
    /// </summary>
    private DaemonMobileHost? _mobile;

    /// <summary>
    /// Whether the service has been disposed.
    /// </summary>
    private bool _disposed;

    /// <summary>
    /// Creates the service and starts following the sessions of <paramref name="host"/>; call <see cref="StartAsync"/> to connect to the hub.
    /// </summary>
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

    /// <summary>
    /// Connects to the hub if this PC is enrolled.
    /// </summary>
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
            if (_disposed) return;

            await ReloadLockedAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    /// <summary>
    /// Wakes the hub sync so it runs a pass now instead of waiting for its next one.
    /// </summary>
    public void WakeSync()
    {
        var sync = GetCurrentSync();
        if (sync is null) return;

        sync.Wake();
        if (!sync.Client.IsConnected) _ = sync.Client.ReconnectNowAsync();
        else EnsureHubInfoRequested(sync);
    }

    /// <summary>
    /// Clears cached session titles and pins the new title until the backing store catches up.
    /// </summary>
    public void NotifySessionRenamed(string? sessionId, string title) =>
        _mobile?.InvalidateTitles(sessionId, title);

    /// <summary>
    /// Deletes a session on the hub, when connected.
    /// </summary>
    public Task DeleteSessionAsync(string backend, string sessionId) =>
        _sync is { } sync && !string.IsNullOrWhiteSpace(sessionId)
            ? sync.DeleteAsync(AgentBackends.Normalize(backend), sessionId)
            : Task.CompletedTask;

    /// <summary>
    /// Unarchives a hub-archived session and downloads its files onto this PC immediately.
    /// </summary>
    public async Task<bool> UnarchiveSessionAsync(string backend, string sessionId, CancellationToken ct = default)
    {
        if (GetCurrentSync() is not { } sync || string.IsNullOrWhiteSpace(sessionId)) return false;

        var normalized = AgentBackends.Normalize(backend);
        var remote = await sync.UnarchiveAndPullAsync(normalized, sessionId, ct).ConfigureAwait(false);
        if (remote is null) return false;

        MutateSettings(s => SetMembership(s.ArchivedSessions, sessionId, false), pushToHub: false);
        SetMembership(_archived, sessionId, false);
        RaiseStateChanged(sessionId);
        return true;
    }

    /// <summary>
    /// Stops the hub sync, the relays and the phone host, and stops following the sessions.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;

            _disposed = true;
            _host.SessionCreated -= OnSessionCreated;
            _host.SessionRemoved -= OnSessionRemoved;
            DetachRuntimeListeners();
            await StopLockedAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
            _lifecycleGate.Dispose();
        }
    }

    /// <summary>
    /// Applies the settings on disk while holding the lifecycle gate: keeps, restarts or stops the hub sync as enrollment requires.
    /// </summary>
    private async Task ReloadLockedAsync()
    {
        if (!SettingsStore.TryLoad(_settingsPath, out var loaded) || loaded is null)
        {
            // Transient I/O or lock while desktop is saving: keep current Hub state intact.
            return;
        }

        var credsChanged = SwapSettings(loaded);
        var enrolled = loaded.HubDeviceId is not null && !string.IsNullOrEmpty(loaded.HubSecret);

        if (!enrolled)
        {
            await StopLockedAsync().ConfigureAwait(false);
            RaiseStateChanged(null);
            return;
        }

        if (_sync is { } existingSync && !credsChanged)
        {
            PushFlagDiffs(existingSync, loaded);
            _mobile?.InvalidateTitles();
            if (!existingSync.Client.IsConnected) _ = existingSync.Client.ReconnectNowAsync();
            else EnsureHubInfoRequested(existingSync);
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

        var sync = CreateSync(url, secret);
        WireSyncEvents(sync);
        ActivateSync(sync, loaded);
    }

    /// <summary>
    /// Builds a hub sync over the session files of every backend that has data.
    /// </summary>
    private HubSync CreateSync(Uri url, string secret)
    {
        var backends = CreateBackends();
        var statePath = Path.Combine(Path.GetDirectoryName(_settingsPath)!, "hub-sync.json");
        return new HubSync(
            new HubClient(url, secret),
            backends,
            statePath,
            (_, id) => _host.FindBySessionId(id) is { IsTurnRunning: true })
        {
            Priority = id =>
            {
                lock (_settingsLock)
                    return _settings.ArchivedSessions.Contains(id) ? 2 : _settings.PinnedSessions.Contains(id) ? 0 : 1;
            },
            IsArchived = id =>
            {
                lock (_settingsLock) return _settings.ArchivedSessions.Contains(id);
            },
            CanOffload = (_, id) => _host.FindBySessionId(id) is null,
        };
    }

    /// <summary>
    /// Lists the session files of the backends this PC has: Claude Code and Antigravity always, Codex and OpenCode when they have data.
    /// </summary>
    private List<ISessionFiles> CreateBackends()
    {
        var backends = new List<ISessionFiles> { new ClaudeCodeFiles(_store) };
        if (CodexServer.HasData)
        {
            backends.Add(new CodexFiles(CodexServer.CodexHome));
        }

        if (OpenCodeServer.HasData)
        {
            backends.Add(new OpenCodeFiles(() => OpenCodeServer.ResolveExecutable(OpenCodeServer.CliPath)));
        }

        backends.Add(new AntigravityFiles(AntigravityFiles.DefaultHome, ListAntigravitySessions));

        return backends;
    }

    /// <summary>
    /// Returns the Antigravity sessions the settings know about.
    /// </summary>
    private IReadOnlyCollection<SessionSummary> ListAntigravitySessions()
    {
        lock (_settingsLock)
        {
            return [.. _settings.AntigravitySessions.Values];
        }
    }

    /// <summary>
    /// Makes a wired hub sync the active one and starts it together with the phone host and the relays of the running sessions.
    /// </summary>
    private void ActivateSync(HubSync sync, NomadSettings loaded)
    {
        sync.Client.RelayInput += OnRelayInput;

        lock (_stateLock)
        {
            _sync = sync;
            _syncStop = new CancellationTokenSource();
        }

        sync.Start();
        InitializeFlagBaseline(sync, loaded);
        _mobile = CreateMobileHost(sync);
        AttachExistingRelays(sync);

        _ = sync.AnnounceUnlistedAsync(AgentBackends.Antigravity, [.. loaded.AntigravitySessions.Keys]);
        RaiseStateChanged(null);
    }

    /// <summary>
    /// Creates the phone and browser host that talks to the hub through <paramref name="sync"/>.
    /// </summary>
    private DaemonMobileHost CreateMobileHost(HubSync sync) =>
        new(_host, _store, sync.Client, _settingsPath, GetSettingsSnapshot, MutateSettings, IsSharingEnabled);

    /// <summary>
    /// Publishes every session that is already running through <paramref name="sync"/> and takes its lease.
    /// </summary>
    private void AttachExistingRelays(HubSync sync)
    {
        foreach (var runtime in _host.ListRuntimes())
        {
            AttachRelay(runtime, sync);
            AttachRuntimeListener(runtime);
            if (runtime.IsProcessRunning && runtime.SessionId is { Length: > 0 } sid && !sync.Holds(runtime.Backend, sid))
            {
                _ = sync.TakeLeaseAsync(runtime.Backend, sid);
            }
        }
    }

    /// <summary>
    /// Returns the active hub sync, if any.
    /// </summary>
    private HubSync? GetCurrentSync()
    {
        lock (_stateLock)
        {
            return _sync;
        }
    }

    /// <summary>
    /// Whether <paramref name="sync"/> is still the active hub sync; events of a replaced one are ignored.
    /// </summary>
    private bool IsCurrent(HubSync sync) => ReferenceEquals(_sync, sync);

    /// <summary>
    /// Stops the hub sync, the relays and the phone host while holding the lifecycle gate.
    /// </summary>
    private async Task StopLockedAsync()
    {
        var (sync, syncStop) = DetachSyncState();
        syncStop?.Cancel();
        if (sync is not null) sync.Client.RelayInput -= OnRelayInput;

        await DisposeRelaysAsync().ConfigureAwait(false);
        await DisposeMobileHostAsync().ConfigureAwait(false);

        if (sync is not null) await sync.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Forgets the active hub sync and resets the connection and progress state; returns the sync that was active.
    /// </summary>
    private (HubSync? Sync, CancellationTokenSource? Stop) DetachSyncState()
    {
        lock (_stateLock)
        {
            var sync = _sync;
            var stop = _syncStop;
            _sync = null;
            _syncStop = null;
            _isConnected = false;
            _isSyncing = false;
            _syncFraction = 0;
            _syncTotal = 0;
            _syncPhaseText = "";
            _hubRelays = false;
            _hubAsked = false;
            _askingHubInfo = false;
            _remoteHosts.Clear();
            _remoteChats.Clear();
            return (sync, stop);
        }
    }

    /// <summary>
    /// Disposes the phone and browser host, if running.
    /// </summary>
    private async Task DisposeMobileHostAsync()
    {
        if (_mobile is not { } mobile) return;

        _mobile = null;
        await mobile.DisposeAsync().ConfigureAwait(false);
    }

    #endregion

    #region Hub state

    /// <summary>
    /// Guards the hub connection and sync progress fields below, and <see cref="_sync"/>.
    /// </summary>
    private readonly Lock _stateLock = new();

    /// <summary>
    /// Whether the hub connection is up.
    /// </summary>
    private bool _isConnected;

    /// <summary>
    /// The latest status text of the hub sync.
    /// </summary>
    private string? _status;

    /// <summary>
    /// Whether a sync pass is running.
    /// </summary>
    private bool _isSyncing;

    /// <summary>
    /// How much of the running sync pass is done, from 0 to 1.
    /// </summary>
    private double _syncFraction;

    /// <summary>
    /// The number of items in the running sync pass.
    /// </summary>
    private int _syncTotal;

    /// <summary>
    /// The phase of the running sync pass, or empty when idle.
    /// </summary>
    private string _syncPhaseText = "";

    /// <summary>
    /// The tooltip of the sync indicator.
    /// </summary>
    private string _syncToolTip = "Syncing with Nomad Hub…";

    /// <summary>
    /// Whether the hub has relaying switched on.
    /// </summary>
    private bool _hubRelays;

    /// <summary>
    /// Whether the hub has been asked for its info since the current hub sync started.
    /// </summary>
    private bool _hubAsked;

    /// <summary>
    /// Whether an info request loop is currently running for the active hub sync.
    /// </summary>
    private bool _askingHubInfo;

    /// <summary>
    /// Cancelled when the active hub sync is stopped or replaced.
    /// </summary>
    private CancellationTokenSource? _syncStop;

    /// <summary>
    /// Wakes a sleeping <see cref="AskHubInfoAsync"/> retry immediately on reconnect or explicit wake.
    /// </summary>
    private readonly SemaphoreSlim _hubInfoWake = new(0, int.MaxValue);

    /// <summary>
    /// The name of this PC as the hub knows it.
    /// </summary>
    private string _pcName = Environment.MachineName;

    /// <summary>
    /// The other PCs connected to the hub, by device id.
    /// </summary>
    private Dictionary<string, string> _remoteHosts = new(StringComparer.Ordinal);

    /// <summary>
    /// What the chats other PCs run are doing, by session id.
    /// </summary>
    private Dictionary<string, RemoteChat> _remoteChats = new(StringComparer.Ordinal);

    /// <summary>
    /// Raised whenever Hub connection, sync progress, remote hosts, or a session's sync status changes.
    /// </summary>
    public event Action<DaemonHubState, string?>? StateChanged;

    /// <summary>
    /// Returns a snapshot of the hub connection, sync progress, and the settings the clients show.
    /// </summary>
    public DaemonHubState GetState()
    {
        bool enrolled;
        bool streamLive;
        bool showThinking;
        List<string> pinned;
        List<string> archived;
        Dictionary<string, SessionSummary> antigravity;
        long settingsGen;
        lock (_settingsLock)
        {
            enrolled = _settings.HubDeviceId is not null && !string.IsNullOrEmpty(_settings.HubSecret);
            streamLive = _settings.HubRelay;
            showThinking = _settings.ShowThinking;
            pinned = [.. _settings.PinnedSessions];
            archived = [.. _settings.ArchivedSessions];
            antigravity = new Dictionary<string, SessionSummary>(_settings.AntigravitySessions, StringComparer.Ordinal);
            settingsGen = _settingsGeneration;
        }

        var stubs = GetCurrentSync() is { } sync ? sync.GetArchivedStubs().ToList() : [];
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
                ArchivedStubs = stubs,
                AntigravitySessions = antigravity,
                RemoteHosts = new Dictionary<string, string>(_remoteHosts, StringComparer.Ordinal),
                RemoteChats = new Dictionary<string, RemoteChat>(_remoteChats, StringComparer.Ordinal),
            };
        }
    }

    /// <summary>
    /// Returns whether a session is up to date with the hub.
    /// </summary>
    public DaemonSessionSyncInfo GetSessionSyncStatus(string backend, string sessionId)
    {
        if (_sync is not { } sync || string.IsNullOrWhiteSpace(sessionId))
            return new DaemonSessionSyncInfo((int)SessionSyncStatus.None, "");

        var (status, detail) = sync.GetSessionSyncStatus(AgentBackends.Normalize(backend), sessionId);
        return new DaemonSessionSyncInfo((int)status, detail);
    }

    /// <summary>
    /// Raises <see cref="StateChanged"/> with the current state.
    /// </summary>
    private void RaiseStateChanged(string? syncedSessionId) =>
        StateChanged?.Invoke(GetState(), syncedSessionId);

    #endregion

    #region Hub events

    /// <summary>
    /// Subscribes to the events of a new hub sync; each handler ignores the event once the sync has been replaced.
    /// </summary>
    private void WireSyncEvents(HubSync sync)
    {
        sync.Status += s => OnSyncStatus(sync, s);
        sync.ProgressChanged += p => OnProgressChanged(sync, p);
        sync.SessionSynced += (_, id) => OnSessionSynced(sync, id);
        sync.SessionPulled += pulled => OnSessionPulled(sync, pulled);
        sync.ConnectionChanged += up => OnConnectionChanged(sync, up);
        sync.RemoteHostsChanged += hosts => OnRemoteHostsChanged(sync, hosts);
        sync.Board.Changed += chats => OnRemoteChatsChanged(sync, chats);
        sync.StateChanged += dto => OnRemoteStateChanged(sync, dto);
        sync.LeaseLost += key => OnLeaseLost(sync, key);
        sync.HandoffRequested += req => OnHandoffRequested(sync, req);
        sync.SessionDeleted += (_, id) => OnSessionDeleted(sync, id);
        sync.ArchivedStubsChanged += () => OnArchivedStubsChanged(sync);
        sync.SessionOffloaded += (backend, id) => OnSessionOffloaded(sync, backend, id);
    }

    /// <summary>
    /// Broadcasts updated hub-archived session stubs to connected desktop clients.
    /// </summary>
    private void OnArchivedStubsChanged(HubSync sync)
    {
        if (!IsCurrent(sync)) return;

        RaiseStateChanged(null);
    }

    /// <summary>
    /// Removes an offloaded Antigravity session from local settings so only its hub stub remains listed.
    /// </summary>
    private void OnSessionOffloaded(HubSync sync, string backend, string sessionId)
    {
        if (!IsCurrent(sync)) return;

        if (backend == AgentBackends.Antigravity)
        {
            MutateSettings(s => s.AntigravitySessions.Remove(sessionId), pushToHub: false);
        }

        RaiseStateChanged(sessionId);
    }

    /// <summary>
    /// Stores the latest status text of the hub sync.
    /// </summary>
    private void OnSyncStatus(HubSync sync, string status)
    {
        lock (_stateLock)
        {
            if (!IsCurrent(sync)) return;

            _status = status;
        }

        RaiseStateChanged(null);
    }

    /// <summary>
    /// Applies the progress of a sync pass.
    /// </summary>
    private void OnProgressChanged(HubSync sync, SyncProgress progress)
    {
        lock (_stateLock)
        {
            if (!IsCurrent(sync)) return;
        }

        ApplyProgress(progress);
        RaiseStateChanged(null);
    }

    /// <summary>
    /// Copies the progress of a sync pass into the state and rebuilds the tooltip.
    /// </summary>
    private void ApplyProgress(SyncProgress p)
    {
        lock (_stateLock)
        {
            _isSyncing = p.IsSyncing;
            _syncTotal = p.Total;
            _syncFraction = p.Total > 0 ? Math.Clamp((double)p.Completed / p.Total, 0, 1) : 0;
            _syncPhaseText = p.IsSyncing ? p.Phase : "";
            _syncToolTip = BuildSyncToolTip(p);
        }
    }

    /// <summary>
    /// Builds the tooltip of the sync indicator for the given progress.
    /// </summary>
    private static string BuildSyncToolTip(SyncProgress p)
    {
        if (!p.IsSyncing) return p.Error ?? "Synced with Nomad Hub";

        return p.Total > 0 ? $"{p.Phase} ({p.Completed}/{p.Total})" : p.Phase;
    }

    /// <summary>
    /// Reports that a session has been synced.
    /// </summary>
    private void OnSessionSynced(HubSync sync, string sessionId)
    {
        if (IsCurrent(sync)) RaiseStateChanged(sessionId);
    }

    /// <summary>
    /// Records the local folder mapping (and Antigravity listing) of a session pulled from the hub.
    /// </summary>
    private void OnSessionPulled(HubSync sync, PulledSession pulled)
    {
        lock (_stateLock)
        {
            if (!IsCurrent(sync)) return;
        }

        var mapFolder = !string.Equals(pulled.Folder.TrimEnd('\\', '/'), pulled.OriginalFolder?.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase)
            && Directory.Exists(pulled.Folder);
        var isAntigravity = pulled.Backend == AgentBackends.Antigravity;
        if (mapFolder || isAntigravity)
        {
            MutateSettings(s =>
            {
                if (mapFolder)
                {
                    s.MovedSessionFolders[pulled.SessionId] = pulled.Folder;
                }

                if (isAntigravity)
                {
                    var known = s.AntigravitySessions.GetValueOrDefault(pulled.SessionId);
                    var title = string.IsNullOrWhiteSpace(pulled.Title) ? known?.Title ?? "" : pulled.Title;
                    s.AntigravitySessions[pulled.SessionId] = new SessionSummary(
                        pulled.SessionId,
                        "",
                        known?.WorkingDirectory ?? pulled.Folder,
                        title,
                        pulled.LastActivityUtc,
                        0,
                        Backend: AgentBackends.Antigravity);
                }
            }, pushToHub: false);
        }

        _mobile?.InvalidateBoard();
        RaiseStateChanged(pulled.SessionId);
    }

    /// <summary>
    /// Records whether the hub connection is up, and asks the hub for its info the first time it comes up.
    /// </summary>
    private void OnConnectionChanged(HubSync sync, bool up)
    {
        bool shouldAsk;
        bool shouldWake;
        CancellationToken ct;
        lock (_stateLock)
        {
            if (!IsCurrent(sync)) return;

            _isConnected = up;
            shouldAsk = up && !_hubAsked && !_askingHubInfo;
            shouldWake = up && !_hubAsked && _askingHubInfo;
            if (shouldAsk) _askingHubInfo = true;
            ct = _syncStop?.Token ?? CancellationToken.None;
        }

        RaiseStateChanged(null);
        if (shouldAsk) _ = AskHubInfoAsync(sync, ct);
        else if (shouldWake) _hubInfoWake.Release();
    }

    /// <summary>
    /// Starts fetching hub info if connected and not yet fetched, or wakes an in-flight retry immediately.
    /// </summary>
    private void EnsureHubInfoRequested(HubSync sync)
    {
        bool shouldAsk;
        bool shouldWake;
        CancellationToken ct;
        lock (_stateLock)
        {
            var needInfo = IsCurrent(sync) && _isConnected && !_hubAsked;
            shouldAsk = needInfo && !_askingHubInfo;
            shouldWake = needInfo && _askingHubInfo;
            if (shouldAsk) _askingHubInfo = true;
            ct = _syncStop?.Token ?? CancellationToken.None;
        }

        if (shouldAsk) _ = AskHubInfoAsync(sync, ct);
        else if (shouldWake) _hubInfoWake.Release();
    }

    /// <summary>
    /// Stores the other PCs connected to the hub.
    /// </summary>
    private void OnRemoteHostsChanged(HubSync sync, IReadOnlyDictionary<string, string> hosts)
    {
        lock (_stateLock)
        {
            if (!IsCurrent(sync)) return;

            _remoteHosts = new Dictionary<string, string>(hosts, StringComparer.Ordinal);
        }

        RaiseStateChanged(null);
    }

    /// <summary>
    /// Stores what the chats other PCs run are doing.
    /// </summary>
    private void OnRemoteChatsChanged(HubSync sync, IReadOnlyDictionary<string, RemoteChat> chats)
    {
        lock (_stateLock)
        {
            if (!IsCurrent(sync)) return;

            _remoteChats = new Dictionary<string, RemoteChat>(chats, StringComparer.Ordinal);
        }

        RaiseStateChanged(null);
    }

    /// <summary>
    /// Applies a session flag (archived, pinned) that changed on another device.
    /// </summary>
    private void OnRemoteStateChanged(HubSync sync, SessionStateDto dto)
    {
        if (IsCurrent(sync)) ApplyRemoteState(dto);
    }

    /// <summary>
    /// Stops a session whose lease another PC took.
    /// </summary>
    private void OnLeaseLost(HubSync sync, LeaseKey key)
    {
        if (IsCurrent(sync)) _ = StopSessionForRemoteAsync(key.SessionId);
    }

    /// <summary>
    /// Hands a session over to the device that asked for it.
    /// </summary>
    private void OnHandoffRequested(HubSync sync, HandoffRequest request)
    {
        if (IsCurrent(sync)) _ = HandleHandoffAsync(sync, request);
    }

    /// <summary>
    /// Stops a session that was deleted on another device.
    /// </summary>
    private void OnSessionDeleted(HubSync sync, string sessionId)
    {
        if (IsCurrent(sync)) Task.Run(() => StopSessionForRemoteAsync(sessionId));
    }

    /// <summary>
    /// Asks the hub whether relaying is on and under what name this PC is known; retries while connected on transient failures.
    /// </summary>
    private async Task AskHubInfoAsync(HubSync sync, CancellationToken ct)
    {
        var delay = TimeSpan.FromSeconds(2);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                lock (_stateLock)
                {
                    if (!IsCurrent(sync) || _hubAsked || !_isConnected)
                    {
                        if (IsCurrent(sync)) _askingHubInfo = false;
                        return;
                    }
                }

                try
                {
                    await RefreshHubInfoAsync(sync, ct).ConfigureAwait(false);
                    return;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex) when (IsHubRequestFailure(ex))
                {
                    if (ct.IsCancellationRequested || !IsCurrent(sync)) return;

                    if (!await WaitForHubRetryAsync(delay, ct).ConfigureAwait(false)) return;

                    delay = TimeSpan.FromSeconds(Math.Min(30, delay.TotalSeconds * 2));
                }
            }
        }
        finally
        {
            lock (_stateLock)
            {
                if (IsCurrent(sync)) _askingHubInfo = false;
            }
        }
    }

    /// <summary>
    /// Apply a successful response only if it still belongs to the active sync.
    /// </summary>
    private async Task RefreshHubInfoAsync(HubSync sync, CancellationToken ct)
    {
        var info = await sync.Client.InfoAsync(ct).ConfigureAwait(false);
        lock (_stateLock)
        {
            if (!IsCurrent(sync)) return;

            _hubRelays = info.RelayEnabled;
            _hubAsked = true;
            _askingHubInfo = false;
            if (!string.IsNullOrWhiteSpace(info.DeviceName)) _pcName = info.DeviceName;
        }

        _mobile?.InvalidateBoard();
        RaiseStateChanged(null);
    }

    /// <summary>
    /// Discard stale wake signals and wait for a fresh one or the retry deadline.
    /// </summary>
    private async Task<bool> WaitForHubRetryAsync(TimeSpan delay, CancellationToken ct)
    {
        while (_hubInfoWake.Wait(0))
        {
        }

        try
        {
            await _hubInfoWake.WaitAsync(delay, ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>
    /// Whether an exception is a failed or cancelled request to the hub.
    /// </summary>
    private static bool IsHubRequestFailure(Exception ex) =>
        ex is HttpRequestException or TaskCanceledException or OperationCanceledException or InvalidOperationException or JsonException or ObjectDisposedException;

    #endregion

    #region Settings

    /// <summary>
    /// Guards <see cref="_settings"/> and <see cref="_settingsGeneration"/>, and is held while the settings file is rewritten.
    /// </summary>
    private readonly Lock _settingsLock = new();

    /// <summary>
    /// The settings as last loaded or saved.
    /// </summary>
    private NomadSettings _settings;

    /// <summary>
    /// Incremented on every save, so clients can tell their copy of the settings is stale.
    /// </summary>
    private long _settingsGeneration;

    /// <summary>
    /// Takes over freshly loaded settings; returns whether the hub URL, secret or device id differ from the previous ones.
    /// </summary>
    private bool SwapSettings(NomadSettings loaded)
    {
        List<string> changedAgyTitles = [];
        bool credsChanged;
        lock (_settingsLock)
        {
            var previous = _settings;
            foreach (var (id, summary) in loaded.AntigravitySessions)
            {
                if (!previous.AntigravitySessions.TryGetValue(id, out var prev)
                    || !string.Equals(prev.Title, summary.Title, StringComparison.Ordinal))
                {
                    changedAgyTitles.Add(id);
                }
            }

            _settings = loaded;
            _pcName = loaded.HubDeviceName ?? Environment.MachineName;

            credsChanged = !string.Equals(previous.HubUrl, loaded.HubUrl, StringComparison.Ordinal)
                || !string.Equals(previous.HubSecret, loaded.HubSecret, StringComparison.Ordinal)
                || previous.HubDeviceId != loaded.HubDeviceId;
        }

        foreach (var id in changedAgyTitles)
        {
            _mobile?.InvalidateTitles(id, null);
        }

        return credsChanged;
    }

    /// <summary>
    /// Whether this PC streams live to the hub: the hub has relaying on and the settings allow it.
    /// </summary>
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

    /// <summary>
    /// Returns the current settings.
    /// </summary>
    private NomadSettings GetSettingsSnapshot()
    {
        lock (_settingsLock)
        {
            return _settings;
        }
    }

    /// <summary>
    /// Changes the settings on disk and pushes the changed session flags to the hub.
    /// </summary>
    public bool MutateSettings(Action<NomadSettings> mutate) => MutateSettings(mutate, pushToHub: true);

    /// <summary>
    /// Changes the settings on disk, optionally pushes the changed session flags to the hub, and reports it; false when it could not be saved.
    /// </summary>
    private bool MutateSettings(Action<NomadSettings> mutate, bool pushToHub)
    {
        if (!TryMutateAndSaveSettings(mutate, out var updated)) return false;

        if (pushToHub) PushFlagDiffsToCurrentSync(updated);

        RaiseStateChanged(null);
        return true;
    }

    /// <summary>
    /// Applies a change to the latest settings from disk and saves it, so edits the desktop app made meanwhile are kept.
    /// </summary>
    private bool TryMutateAndSaveSettings(Action<NomadSettings> mutate, [NotNullWhen(true)] out NomadSettings? updated)
    {
        lock (_settingsLock)
        {
            updated = null;
            if (!SettingsStore.TryLoad(_settingsPath, out var fresh) || fresh is null) return false;

            mutate(fresh);
            if (!TrySaveSettings(fresh)) return false;

            _settings = fresh;
            _settingsGeneration++;
            updated = fresh;
            return true;
        }
    }

    /// <summary>
    /// Saves the settings; false when the file is locked or not writable.
    /// </summary>
    private bool TrySaveSettings(NomadSettings settings)
    {
        try
        {
            SettingsStore.Save(settings, _settingsPath);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    #endregion

    #region Session flags

    /// <summary>
    /// The archived session ids as last pushed to or received from the hub.
    /// </summary>
    private HashSet<string> _archived = new(StringComparer.Ordinal);

    /// <summary>
    /// The pinned session ids as last pushed to or received from the hub.
    /// </summary>
    private HashSet<string> _pinned = new(StringComparer.Ordinal);

    /// <summary>
    /// Starts diffing against the settings: on a first sync nothing has been pushed yet, so everything is sent as new.
    /// </summary>
    private void InitializeFlagBaseline(HubSync sync, NomadSettings loaded)
    {
        var isFirstSync = sync.IsFirstSync;

        _archived = isFirstSync
            ? new HashSet<string>(StringComparer.Ordinal)
            : [.. loaded.ArchivedSessions];
        _pinned = isFirstSync
            ? new HashSet<string>(StringComparer.Ordinal)
            : [.. loaded.PinnedSessions];

        if (isFirstSync) PushFlagDiffs(sync, loaded);
    }

    /// <summary>
    /// Pushes the session flags of the active hub sync, if any.
    /// </summary>
    private void PushFlagDiffsToCurrentSync(NomadSettings settings)
    {
        var sync = GetCurrentSync();
        if (sync is not null) PushFlagDiffs(sync, settings);
    }

    /// <summary>
    /// Pushes the archived and pinned flags that changed since the last push to the hub.
    /// </summary>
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

    /// <summary>
    /// Finds the backend of a session: a running session knows it, Antigravity sessions are listed in the settings,
    /// archived stubs keep their backend, and anything else is Claude Code.
    /// </summary>
    private string BackendOf(string sessionId, NomadSettings settings)
    {
        if (_host.FindBySessionId(sessionId) is { } rt) return rt.Backend;

        if (settings.AntigravitySessions.ContainsKey(sessionId)) return AgentBackends.Antigravity;

        if (GetCurrentSync()?.GetArchivedStubs().FirstOrDefault(s => s.SessionId == sessionId) is { } stub) return stub.Backend;

        return AgentBackends.ClaudeCode;
    }

    /// <summary>
    /// Applies an archived or pinned flag that changed on another device, without pushing it back to the hub.
    /// </summary>
    private void ApplyRemoteState(SessionStateDto dto)
    {
        var set = !string.IsNullOrEmpty(dto.Value);
        if (dto.Key == HubNames.StateArchived)
        {
            MutateSettings(s => SetMembership(s.ArchivedSessions, dto.SessionId, set), pushToHub: false);
            SetMembership(_archived, dto.SessionId, set);
        }
        else if (dto.Key == HubNames.StatePinned)
        {
            MutateSettings(s => SetMembership(s.PinnedSessions, dto.SessionId, set), pushToHub: false);
            SetMembership(_pinned, dto.SessionId, set);
        }

        _mobile?.InvalidateBoard();
    }

    /// <summary>
    /// Adds an id to a collection, or removes it.
    /// </summary>
    private static void SetMembership(ICollection<string> ids, string id, bool present)
    {
        ids.Remove(id);
        if (present) ids.Add(id);
    }

    #endregion

    #region Relays

    /// <summary>
    /// The relay of each running session that publishes it to the hub, by session key.
    /// </summary>
    private readonly ConcurrentDictionary<string, RelayPublisher> _relays = new(StringComparer.Ordinal);

    /// <summary>
    /// Event handlers attached to live runtimes so new sessions take a lease once their session id is assigned.
    /// </summary>
    private readonly ConcurrentDictionary<string, (SessionRuntime Runtime, Action<AgentEvent> Handler)> _runtimeListeners = new(StringComparer.Ordinal);

    /// <summary>
    /// Publishes a new session and takes its lease (now if it already has an id, else as soon as its id is assigned).
    /// </summary>
    private void OnSessionCreated(SessionRuntime runtime)
    {
        AttachRuntimeListener(runtime);

        var sync = GetCurrentSync();
        if (sync is not null)
        {
            AttachRelay(runtime, sync);
            if (runtime.SessionId is { Length: > 0 } sid && !sync.Holds(runtime.Backend, sid))
            {
                _ = sync.TakeLeaseAsync(runtime.Backend, sid);
            }
        }

        _mobile?.InvalidateBoard();
    }

    /// <summary>
    /// Stops publishing a removed session and releases its lease.
    /// </summary>
    private void OnSessionRemoved(SessionRuntime runtime)
    {
        if (_runtimeListeners.TryRemove(runtime.Key, out var entry))
        {
            entry.Runtime.EventReceived -= entry.Handler;
        }

        if (_relays.TryRemove(runtime.Key, out var relay))
        {
            _ = relay.DisposeAsync();
        }

        var sync = GetCurrentSync();
        if (sync is not null && runtime.SessionId is { Length: > 0 } sid)
        {
            _ = sync.ReleaseLeaseAsync(runtime.Backend, sid);
        }

        _mobile?.InvalidateBoard();
    }

    /// <summary>
    /// Watches a runtime's lifecycle events so brand-new sessions take a hub lease as soon as they get a session id,
    /// push promptly when turns finish, and release their lease when the process exits.
    /// </summary>
    private void AttachRuntimeListener(SessionRuntime runtime)
    {
        Action<AgentEvent> handler = e => OnRuntimeEvent(runtime, e);
        if (_runtimeListeners.TryAdd(runtime.Key, (runtime, handler)))
        {
            runtime.EventReceived += handler;
        }
    }

    private void DetachRuntimeListeners()
    {
        foreach (var key in _runtimeListeners.Keys.ToList())
        {
            if (_runtimeListeners.TryRemove(key, out var entry))
            {
                entry.Runtime.EventReceived -= entry.Handler;
            }
        }
    }

    private void OnRuntimeEvent(SessionRuntime runtime, AgentEvent e)
    {
        var sync = GetCurrentSync();
        if (sync is null) return;

        switch (e)
        {
            case SessionStartedEvent or TurnCompletedEvent:
                if (runtime.IsProcessRunning && runtime.SessionId is { Length: > 0 } sid && !sync.Holds(runtime.Backend, sid))
                {
                    _ = sync.TakeLeaseAsync(runtime.Backend, sid);
                }

                if (e is TurnCompletedEvent)
                {
                    sync.Wake();
                }

                break;

            case ProcessExitedEvent:
                if (runtime.SessionId is { Length: > 0 } exitedId)
                {
                    _ = sync.ReleaseLeaseAsync(runtime.Backend, exitedId);
                }

                break;
        }
    }

    /// <summary>
    /// Starts publishing a session through <paramref name="sync"/>.
    /// </summary>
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
            stale = !IsCurrent(sync);
        }

        if (stale && _relays.TryRemove(runtime.Key, out var removed))
        {
            _ = removed.DisposeAsync();
        }
    }

    /// <summary>
    /// Disposes every relay.
    /// </summary>
    private async Task DisposeRelaysAsync()
    {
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
    }

    #endregion

    #region Remote requests

    /// <summary>
    /// Runs a command that a phone or browser sent through the hub on the session it names.
    /// </summary>
    private void OnRelayInput(string backend, string sessionId, string inputJson, string from)
    {
        var input = RelayCodec.DecodeInput(inputJson);
        if (input is null || _host.FindBySessionId(sessionId) is not SessionRuntime runtime) return;

        _relays.TryGetValue(runtime.Key, out var relay);
        _ = HandleRelayInputAsync(runtime, relay, input, from);
    }

    /// <summary>
    /// Runs a remote command; a command that fails is dropped.
    /// </summary>
    private static async Task HandleRelayInputAsync(SessionRuntime runtime, RelayPublisher? relay, RelayInput input, string from)
    {
        try
        {
            await DispatchRelayInputAsync(runtime, relay, input, from).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }

    /// <summary>
    /// Runs the command a remote client sent: a prompt, interrupt, answer to a request, or a model, mode, effort, fast-mode or task change.
    /// </summary>
    private static async Task DispatchRelayInputAsync(SessionRuntime runtime, RelayPublisher? relay, RelayInput input, string from)
    {
        switch (input.Kind)
        {
            case RelayInput.Prompt when !string.IsNullOrWhiteSpace(input.Text) || input.Images is { Count: > 0 }:
                await SendRelayPromptAsync(runtime, relay, input, from).ConfigureAwait(false);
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

    /// <summary>
    /// Sends a prompt from a remote client, or queues it while a turn runs; the relay is told to expect it so it can be marked as remote.
    /// </summary>
    private static async Task SendRelayPromptAsync(SessionRuntime runtime, RelayPublisher? relay, RelayInput input, string from)
    {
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
    }

    /// <summary>
    /// Stops a session because another device took it over or deleted it.
    /// </summary>
    private async Task StopSessionForRemoteAsync(string sessionId)
    {
        if (_host.FindBySessionId(sessionId) is { } runtime)
        {
            await runtime.StopAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Stops the session a device asked to take over and releases its lease.
    /// </summary>
    private async Task HandleHandoffAsync(HubSync sync, HandoffRequest req)
    {
        if (_host.FindBySessionId(req.SessionId) is { } runtime && runtime.IsProcessRunning)
        {
            await runtime.StopAsync().ConfigureAwait(false);
        }

        await sync.ReleaseLeaseAsync(req.Backend, req.SessionId).ConfigureAwait(false);
    }

    #endregion
}
