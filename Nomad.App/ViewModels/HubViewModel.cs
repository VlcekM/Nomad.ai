using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Nomad.App.Controls;
using Nomad.App.Infrastructure;
using Nomad.Core.Agents;
using Nomad.Core.Codex;
using Nomad.Core.Hub;
using Nomad.Core.OpenCode;
using Nomad.Core.Runtime.Daemon;
using Nomad.Core.Sessions;
using Nomad.Core.Text;
using Nomad.Hub.Contracts;

namespace Nomad.App.ViewModels;

/// <summary>A PC on the hub, as Settings › Hub lists it.</summary>
public sealed record HubDeviceRow(DeviceDto Device)
{
    public string Name => Device.IsThis ? Device.Name + " (this PC)" : Device.Name;

    public string Seen => Device.Online ? "Online" : "Last seen " + Device.LastSeenUtc.ToLocalTime().ToString("g");

    public bool CanRevoke => !Device.IsThis;
}

/// <summary>One storage breakdown row in Settings › Hub.</summary>
public sealed record HubStorageRow(
    string Key,
    string Label,
    long Bytes,
    int Count,
    double Fraction,
    string SizeText,
    string PercentText,
    string DetailText,
    IBrush Brush);

/// <summary>
/// Nomad Hub on this PC (docs/hub.md): enrolling, the sync engine's lifetime, and its events turned into what the
/// sidebar and the open sessions do. Settings › Hub binds to it.
/// </summary>
public sealed partial class HubViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private readonly ConcurrentDictionary<string, bool> _busy = new(StringComparer.Ordinal);
    private HubSync? _sync;

    /// <summary>
    /// The daemon that owns the hub connection in daemon mode (null in single-process mode, where <c>_sync</c> does).
    /// </summary>
    private DaemonSessionHost? _daemonHost;

    /// <summary>
    /// The newest settings generation merged from the daemon, so an older state push never overwrites newer settings.
    /// </summary>
    private long _lastDaemonSettingsGeneration;

    /// <summary>
    /// The daemon's per-chat sync status (keyed backend:sessionId), read by the title bar icon without waiting on the pipe.
    /// </summary>
    private readonly ConcurrentDictionary<string, (SessionSyncStatus Status, string Detail)> _daemonSyncCache = new(StringComparer.Ordinal);

    /// <summary>
    /// The cache keys whose status is being fetched from the daemon, so each is asked for once at a time.
    /// </summary>
    private readonly ConcurrentDictionary<string, byte> _daemonSyncFetching = new(StringComparer.Ordinal);

    private HashSet<string> _archived = [];
    private HashSet<string> _pinned = [];
    private List<HubArchivedSession> _archivedStubs = [];
    private bool _refreshQueued;

    /// <summary>
    /// Lightweight metadata of archived sessions stored on the hub without local files on this PC.
    /// </summary>
    public IReadOnlyList<HubArchivedSession> ArchivedStubs => _archivedStubs;

    public HubViewModel(MainViewModel main)
    {
        _main = main;
        Url = main.Settings.HubUrl ?? "";
        DeviceName = main.Settings.HubDeviceName ?? Environment.MachineName;
    }

    public HubSync? Sync => _sync;

    [ObservableProperty]
    public partial string Url { get; set; }

    [ObservableProperty]
    public partial string Token { get; set; } = "";

    private bool _applyingEnrollLink;

    partial void OnUrlChanged(string value) => TryApplyEnrollLink(value);

    partial void OnTokenChanged(string value) => TryApplyEnrollLink(value);

    private void TryApplyEnrollLink(string value)
    {
        if (_applyingEnrollLink || PhoneEnrollLink.TryParse(value) is not { } link)
        {
            return;
        }

        _applyingEnrollLink = true;
        try
        {
            Url = link.Hub;
            Token = link.Token;
        }
        finally
        {
            _applyingEnrollLink = false;
        }
    }

    [ObservableProperty]
    public partial string DeviceName { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatus))]
    public partial string? Status { get; set; }

    public bool HasStatus => !string.IsNullOrEmpty(Status);

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddPhoneCommand))]
    public partial bool IsConnected { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand), nameof(AddDeviceCommand), nameof(AddPhoneCommand), nameof(SyncNowCommand))]
    public partial bool IsWorking { get; set; }

    /// <summary>A one-time token for another PC, after Add device.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNewToken))]
    public partial string? NewToken { get; set; }

    public bool HasNewToken => !string.IsNullOrEmpty(NewToken);

    /// <summary>A one-time hub enrollment link for another PC, after Add device.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNewDeviceLink))]
    public partial string? NewDeviceLink { get; set; }

    public bool HasNewDeviceLink => !string.IsNullOrEmpty(NewDeviceLink);

    [ObservableProperty]
    public partial string CopyDeviceLinkText { get; set; } = "Copy link";

    private DispatcherTimer? _copiedDeviceTimer;

    /// <summary>The link a phone opens to enroll (one-time hub URL), after Add phone; its QR code is <see cref="PhoneCode"/>.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPhoneLink), nameof(PhoneNeedsHttps))]
    public partial string? PhoneLink { get; set; }

    /// <summary>The raw one-time token for manual phone enrollment.</summary>
    [ObservableProperty]
    public partial string? PhoneToken { get; set; }

    public bool HasPhoneLink => !string.IsNullOrEmpty(PhoneLink);

    [ObservableProperty]
    public partial QrCode? PhoneCode { get; set; }

    /// <summary>When the phone's token stops working, in words.</summary>
    [ObservableProperty]
    public partial string? PhoneExpiry { get; set; }

    /// <summary>The hub address in the link is plain HTTP, which the phone app can't use.</summary>
    public bool PhoneNeedsHttps => HasPhoneLink && PhoneEnrollLink.NeedsHttps(_main.Settings.HubUrl ?? "");

    [ObservableProperty]
    public partial string CopyLinkText { get; set; } = "Copy link";

    private DispatcherTimer? _copiedTimer;

    // ------------------------------------------------------------------ sync progress & storage

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSyncIndeterminate))]
    public partial bool IsSyncing { get; set; }

    [ObservableProperty]
    public partial double SyncFraction { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSyncIndeterminate))]
    public partial int SyncTotal { get; set; }

    public bool IsSyncIndeterminate => IsSyncing && SyncTotal <= 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSyncPhaseText))]
    public partial string SyncPhaseText { get; set; } = "";

    public bool HasSyncPhaseText => !string.IsNullOrEmpty(SyncPhaseText);

    [ObservableProperty]
    public partial string SyncToolTip { get; set; } = "Syncing with Nomad Hub…";

    public ObservableCollection<HubStorageRow> StorageRows { get; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<StorageSegment> StorageSegments { get; set; } = [];

    [ObservableProperty]
    public partial bool HasStorage { get; set; }

    [ObservableProperty]
    public partial bool IsLoadingStorage { get; set; }

    [ObservableProperty]
    public partial string? StorageSummary { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDiskSummary))]
    public partial string? DiskSummary { get; set; }

    public bool HasDiskSummary => !string.IsNullOrEmpty(DiskSummary);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStorageError))]
    public partial string? StorageError { get; set; }

    public bool HasStorageError => !string.IsNullOrEmpty(StorageError);

    public bool IsEnrolled => _main.Settings.HubDeviceId is not null && !string.IsNullOrEmpty(_main.Settings.HubSecret);

    public bool IsNotEnrolled => !IsEnrolled;

    public ObservableCollection<HubDeviceRow> Devices { get; } = [];

    /// <summary>Whether the hub relays live sessions (its <c>Hub:RelayEnabled</c>); asked once connected.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RelayOffOnHub))]
    public partial bool HubRelays { get; set; }

    private bool _hubAsked;

    public bool RelayOffOnHub => _hubAsked && !HubRelays;

    /// <summary>This PC streams its running sessions (Settings › Hub).</summary>
    public bool StreamLive => _main.Settings.HubRelay;

    [RelayCommand]
    private void ToggleStreamLive()
    {
        _main.Settings.HubRelay = !_main.Settings.HubRelay;
        _main.SaveSettings();
        OnPropertyChanged(nameof(StreamLive));
        if (_daemonHost is { } daemon)
        {
            _ = daemon.ReloadHubAsync();
        }
    }

    // ------------------------------------------------------------------ lifetime

    /// <summary>Starts syncing if this PC is enrolled (not in scripted dev runs, so test sessions stay off the hub).</summary>
    public void Start()
    {
        if (_main.Dev.IsActive && !_main.Dev.Hub) return;

        // In daemon mode, Nomad.Daemon owns the single HubClient, HubSync, MobileHost, and RelayPublishers so phones
        // and browsers stay online when Nomad.App closes or restarts. Subscribe to state pushes over the daemon pipe.
        if (_main.SessionHost is DaemonSessionHost daemon)
        {
            SubscribeToDaemonHub(daemon);
            _ = FetchDaemonHubStateAsync(daemon);
            return;
        }

        if (_sync is not null || !IsEnrolled || HubClient.Unprotect(_main.Settings.HubSecret) is not { } secret
            || !Uri.TryCreate(_main.Settings.HubUrl, UriKind.Absolute, out var url))
        {
            return;
        }

        var backends = new List<ISessionFiles> { new ClaudeCodeFiles(_main.Store) };
        if (CodexServer.HasData)
        {
            backends.Add(new CodexFiles(CodexServer.CodexHome));
        }

        if (OpenCodeServer.HasData)
        {
            backends.Add(new OpenCodeFiles(() => OpenCodeServer.ResolveExecutable(OpenCodeServer.CliPath)));
        }

        // Always, not only once this PC has Antigravity chats: the change feed passes each chat once, so a PC that skipped
        // them would never get them. Nothing is written here until another PC sends one.
        _antigravitySessions = [.. _main.Settings.AntigravitySessions.Values];
        backends.Add(new AntigravityFiles(AntigravityFiles.DefaultHome, () => _antigravitySessions));

        var statePath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(_main.SettingsPath))!, "hub-sync.json");
        _sync = new HubSync(new HubClient(url, secret), backends, statePath, (_, id) => _busy.ContainsKey(id))
        {
            Priority = id =>
            {
                if (_main.Current?.SessionId == id) return 0;
                lock (_archived) if (_archived.Contains(id)) return 3;
                lock (_pinned) return _pinned.Contains(id) ? 1 : 2;
            },
            IsArchived = id =>
            {
                lock (_archived) return _archived.Contains(id);
            },
            CanOffload = (_, id) => !_main.IsCurrentSession(id),
        };
        _archivedStubs = [.. _sync.GetArchivedStubs()];
        _sync.ArchivedStubsChanged += () => Dispatcher.UIThread.Post(() =>
        {
            if (_sync is { } s)
            {
                _archivedStubs = [.. s.GetArchivedStubs()];
                QueueRefresh();
            }
        });
        _sync.SessionOffloaded += (backend, id) => Dispatcher.UIThread.Post(() => _main.OnHubSessionOffloaded(backend, id));
        _sync.Status += s => Dispatcher.UIThread.Post(() => Status = s);
        _sync.ProgressChanged += p => Dispatcher.UIThread.Post(() => ApplyProgress(p));
        _sync.SessionSynced += (_, id) => Dispatcher.UIThread.Post(() => _main.OnHubSessionSyncChanged(id));
        _sync.ConnectionChanged += up => Dispatcher.UIThread.Post(() =>
        {
            IsConnected = up;
            _main.OnHubSessionSyncChanged(null);
            if (!up)
            {
                ClearPhoneLink(); // Folded away with the connection; a code from before isn't brought back with it.
            }

            if (up && !_hubAsked)
            {
                _ = AskHubAsync();
            }
        });
        _sync.Client.RelayInput += (backend, id, input, from) => Dispatcher.UIThread.Post(() => _main.OnHubRelayInput(id, input, from));
        _sync.SessionPulled += p => Dispatcher.UIThread.Post(() => _main.OnHubSessionPulled(p));
        _sync.SessionDeleted += (backend, id) => Dispatcher.UIThread.Post(() => _ = _main.OnHubSessionDeletedAsync(id));
        _sync.StateChanged += s => Dispatcher.UIThread.Post(() => ApplyState(s));
        _sync.LeaseLost += key => Dispatcher.UIThread.Post(() => _ = _main.OnHubLeaseLostAsync(key.SessionId));
        _sync.RemoteHostsChanged += hosts => Dispatcher.UIThread.Post(() => _main.OnHubRemoteHostsChanged(hosts));
        _sync.Board.Changed += chats => Dispatcher.UIThread.Post(() => _main.OnHubRemoteChatsChanged(chats));
        _sync.HandoffRequested += r => Dispatcher.UIThread.Post(() => _ = _main.OnHubHandoffRequestedAsync(r));
        _main.LocalTokens.HubTotals = UsageSinceAsync;
        _sync.Start();
        _mobile = new MobileHost(_main, _sync.Client, () => HubRelays && _main.Settings.HubRelay);

        // Antigravity chats fetched before Nomad could list them (it closed in between, say) are listed now.
        _ = _sync.AnnounceUnlistedAsync(AgentBackends.Antigravity, [.. _main.Settings.AntigravitySessions.Keys]);

        // The flags as they are now are sent once, on the first sync; after that only their changes.
        _archived = _sync.IsFirstSync ? [] : [.. _main.Settings.ArchivedSessions];
        _pinned = _sync.IsFirstSync ? [] : [.. _main.Settings.PinnedSessions];
        if (_sync.IsFirstSync)
        {
            OnSettingsSaved();
        }
    }

    /// <summary>Lists this PC's open chats for the phone and answers for them (docs/mobile.md), while syncing.</summary>
    private MobileHost? _mobile;

    public async Task StopAsync()
    {
        if (_daemonHost is { } daemon)
        {
            daemon.HubStateChanged -= OnDaemonHubStateChanged;
            _daemonHost = null;
            _daemonSyncCache.Clear();
            _daemonSyncFetching.Clear();
        }

        if (_sync is { } sync)
        {
            _mobile?.Dispose();
            _mobile = null;
            _sync = null;
            IsConnected = false;
            IsSyncing = false;
            SyncTotal = 0;
            SyncFraction = 0;
            SyncPhaseText = "";
            _main.OnHubRemoteHostsChanged(new Dictionary<string, string>());
            _main.OnHubRemoteChatsChanged(new Dictionary<string, RemoteChat>());
            _main.OnHubSessionSyncChanged(null);
            _main.LocalTokens.HubTotals = null;
            await sync.DisposeAsync();
        }
    }

    private void ApplyProgress(SyncProgress progress)
    {
        IsSyncing = progress.IsSyncing;
        SyncTotal = progress.Total;
        SyncFraction = progress.Total > 0 ? Math.Clamp(progress.Completed / (double)progress.Total, 0, 1) : 0;

        if (progress.IsSyncing)
        {
            var detail = progress.Total > 0
                ? $"{progress.Phase} {Math.Min(progress.Completed + 1, progress.Total)} of {progress.Total}"
                : progress.Phase;
            if (!string.IsNullOrWhiteSpace(progress.CurrentItem))
            {
                detail += " - " + progress.CurrentItem;
            }

            SyncPhaseText = detail;
            SyncToolTip = "Syncing with Nomad Hub: " + detail;
        }
        else if (!string.IsNullOrEmpty(progress.Error))
        {
            SyncPhaseText = "Sync failed: " + progress.Error;
            SyncToolTip = SyncPhaseText;
        }
        else if (progress.LastSyncedUtc is { } at)
        {
            SyncPhaseText = $"Up to date · last synced {at.ToLocalTime():t}";
            SyncToolTip = SyncPhaseText;
        }
        else
        {
            SyncPhaseText = "";
            SyncToolTip = "Nomad Hub";
        }

        _main.OnHubSessionSyncChanged(null);
    }

    /// <summary>
    /// Listens to the daemon's hub state pushes, dropping the subscription to a previous daemon host.
    /// </summary>
    private void SubscribeToDaemonHub(DaemonSessionHost daemon)
    {
        if (ReferenceEquals(_daemonHost, daemon)) return;

        if (_daemonHost is not null)
        {
            _daemonHost.HubStateChanged -= OnDaemonHubStateChanged;
        }

        _daemonHost = daemon;
        _daemonHost.HubStateChanged += OnDaemonHubStateChanged;
    }

    /// <summary>
    /// Reads the daemon's current hub state once, for the start before it has pushed any.
    /// </summary>
    private async Task FetchDaemonHubStateAsync(DaemonSessionHost daemon)
    {
        try
        {
            var state = await daemon.GetHubStateAsync();
            Dispatcher.UIThread.Post(() => ApplyDaemonHubState(state, null));
        }
        catch (Exception)
        {
            // The daemon is unreachable; its next state push brings the status.
        }
    }

    /// <summary>
    /// A hub state push from the daemon, applied on the UI thread.
    /// </summary>
    private void OnDaemonHubStateChanged(DaemonHubState state, string? syncedSessionId) =>
        Dispatcher.UIThread.Post(() => ApplyDaemonHubState(state, syncedSessionId));

    /// <summary>
    /// Shows the daemon's hub state: connection, sync progress, relays, and the phone-made settings changes.
    /// </summary>
    private void ApplyDaemonHubState(DaemonHubState state, string? syncedSessionId)
    {
        IsConnected = state.IsConnected;
        if (!state.IsConnected)
        {
            ClearPhoneLink();
        }

        Status = state.Status;
        IsSyncing = state.IsSyncing;
        SyncTotal = state.SyncTotal;
        SyncFraction = state.SyncFraction;
        SyncPhaseText = state.SyncPhaseText;
        SyncToolTip = state.SyncToolTip;
        _hubAsked = state.HubAsked;
        HubRelays = state.HubRelays;
        OnPropertyChanged(nameof(RelayOffOnHub));
        _main.OnHubRemoteHostsChanged(state.RemoteHosts);
        _main.OnHubRemoteChatsChanged(state.RemoteChats);

        if (UpdateArchivedStubs(state.ArchivedStubs))
        {
            QueueRefresh();
        }

        MergePhoneSettings(state);
        InvalidateDaemonSyncCache(syncedSessionId);

        _main.OnHubSessionSyncChanged(syncedSessionId);
    }

    /// <summary>
    /// Updates cached hub-archived stubs from daemon state and returns whether the list changed.
    /// </summary>
    private bool UpdateArchivedStubs(List<HubArchivedSession> incoming)
    {
        if (incoming.Count == _archivedStubs.Count && incoming.SequenceEqual(_archivedStubs)) return false;

        _archivedStubs = [.. incoming];
        foreach (var stub in incoming)
        {
            _main.DropCachedNonCurrent(stub.SessionId);
            if (stub.Backend == AgentBackends.Antigravity)
            {
                _main.Settings.AntigravitySessions.Remove(stub.SessionId);
            }
        }

        return true;
    }

    /// <summary>
    /// Unarchives a hub-archived session and downloads its files onto this PC immediately.
    /// </summary>
    public async Task<bool> UnarchiveAndDownloadAsync(string backend, string sessionId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return false;

        if (_daemonHost is { } daemon)
        {
            try
            {
                var ok = await daemon.HubUnarchiveSessionAsync(backend, sessionId, ct);
                if (ok)
                {
                    var state = await daemon.GetHubStateAsync(ct);
                    ApplyDaemonHubState(state, sessionId);
                }

                return ok;
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException or InvalidOperationException)
            {
                return false;
            }
        }

        if (_sync is not { } sync) return false;

        try
        {
            var remote = await sync.UnarchiveAndPullAsync(backend, sessionId, ct);
            if (remote is not null)
            {
                lock (_archived) _archived.Remove(sessionId);
                _archivedStubs = [.. sync.GetArchivedStubs()];
                return true;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
        }

        return false;
    }

    /// <summary>
    /// Merges phone-originated settings changes into the desktop's in-memory NomadSettings so the desktop's next SaveSettings() never
    /// overwrites a pin, archive, ShowThinking, or HubRelay toggle made from a phone.
    /// </summary>
    private void MergePhoneSettings(DaemonHubState state)
    {
        if (state.SettingsGeneration <= _lastDaemonSettingsGeneration) return;

        _lastDaemonSettingsGeneration = state.SettingsGeneration;
        _main.Settings.HubRelay = state.StreamLive;
        _main.Settings.ShowThinking = state.ShowThinking;
        _main.Settings.PinnedSessions = [.. state.PinnedSessions];
        _main.Settings.ArchivedSessions = [.. state.ArchivedSessions];
        if (state.AntigravitySessions.Count > 0)
        {
            foreach (var (id, summary) in state.AntigravitySessions)
            {
                _main.Settings.AntigravitySessions[id] = summary;
            }
        }

        _main.OnDaemonSettingsMerged(state);
        OnPropertyChanged(nameof(StreamLive));
    }

    /// <summary>
    /// Forgets the cached sync status of the chat that just synced, or of every chat when no single one is named.
    /// </summary>
    private void InvalidateDaemonSyncCache(string? syncedSessionId)
    {
        if (syncedSessionId is null)
        {
            _daemonSyncCache.Clear();
            return;
        }

        var staleKeys = _daemonSyncCache.Keys.Where(k => k.EndsWith(":" + syncedSessionId, StringComparison.Ordinal)).ToList();
        foreach (var key in staleKeys)
        {
            _daemonSyncCache.TryRemove(key, out _);
        }
    }

    /// <summary>Sync status of one chat for the chat title bar icon.</summary>
    public (SessionSyncStatus Status, string Detail) GetSessionSyncStatus(string backend, string? sessionId)
    {
        if (!IsEnrolled || string.IsNullOrEmpty(sessionId))
        {
            return (SessionSyncStatus.None, "");
        }

        if (_daemonHost is { } daemon)
        {
            return GetDaemonSessionSyncStatus(daemon, backend, sessionId);
        }

        if (_sync is not { } sync)
        {
            return (SessionSyncStatus.None, "");
        }

        return sync.GetSessionSyncStatus(backend, sessionId);
    }

    /// <summary>
    /// Computes a chat's sync status off the UI thread so stamping large session folders never stalls the window.
    /// </summary>
    public Task<(SessionSyncStatus Status, string Detail)> GetSessionSyncStatusAsync(string backend, string? sessionId)
    {
        if (!IsEnrolled || string.IsNullOrEmpty(sessionId)) return Task.FromResult((SessionSyncStatus.None, ""));

        if (_daemonHost is { } daemon) return Task.FromResult(GetDaemonSessionSyncStatus(daemon, backend, sessionId));

        if (_sync is not { } sync) return Task.FromResult((SessionSyncStatus.None, ""));

        return Task.Run(() => sync.GetSessionSyncStatus(backend, sessionId));
    }

    /// <summary>
    /// The cached sync status of a chat in daemon mode; a miss answers "none" now and asks the daemon, which refreshes the icon when it replies.
    /// </summary>
    private (SessionSyncStatus Status, string Detail) GetDaemonSessionSyncStatus(DaemonSessionHost daemon, string backend, string sessionId)
    {
        var cacheKey = backend + ":" + sessionId;
        if (_daemonSyncCache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        if (_daemonSyncFetching.TryAdd(cacheKey, 0))
        {
            _ = FetchDaemonSessionSyncAsync(daemon, backend, sessionId, cacheKey);
        }

        return (SessionSyncStatus.None, "");
    }

    /// <summary>
    /// Asks the daemon for one chat's sync status, caches it, and has the title bar icon redrawn.
    /// </summary>
    private async Task FetchDaemonSessionSyncAsync(DaemonSessionHost daemon, string backend, string sessionId, string cacheKey)
    {
        try
        {
            var info = await daemon.GetSessionSyncStatusAsync(backend, sessionId);
            var status = Enum.IsDefined(typeof(SessionSyncStatus), info.Status)
                ? (SessionSyncStatus)info.Status
                : SessionSyncStatus.None;
            _daemonSyncCache[cacheKey] = (status, info.Detail);
            Dispatcher.UIThread.Post(() => _main.OnHubSessionSyncChanged(sessionId));
        }
        catch (Exception)
        {
            // The daemon is unreachable; the icon stays as it was and is asked again on the next draw.
        }
        finally
        {
            _daemonSyncFetching.TryRemove(cacheKey, out _);
        }
    }

    // ------------------------------------------------------------------ what the app tells the hub

    public void SetBusy(string? sessionId, bool busy)
    {
        if (sessionId is null)
        {
            return;
        }

        if (busy)
        {
            _busy[sessionId] = true;
        }
        else
        {
            _busy.TryRemove(sessionId, out _);
        }
    }

    /// <summary>
    /// Asks the sync (the daemon's, in daemon mode) to run now.
    /// </summary>
    public void Wake()
    {
        if (_daemonHost is { } daemon)
        {
            _ = daemon.HubSyncNowAsync();
            return;
        }

        _sync?.Wake();
    }

    /// <summary>
    /// The Antigravity chats Nomad knows (its settings are their only list), as of the last save: the sync reads them off the
    /// UI thread, so it gets a copy.
    /// </summary>
    private volatile IReadOnlyCollection<SessionSummary> _antigravitySessions = [];

    /// <summary>The settings were saved: sends the archived and pinned flags that changed since the last time.</summary>
    public void OnSettingsSaved()
    {
        if (_daemonHost is { } daemon)
        {
            _ = daemon.ReloadHubAsync();
            return;
        }

        if (_sync is not { } sync)
        {
            return;
        }

        _antigravitySessions = [.. _main.Settings.AntigravitySessions.Values];
        Send(_archived, _main.Settings.ArchivedSessions, HubNames.StateArchived);
        Send(_pinned, _main.Settings.PinnedSessions, HubNames.StatePinned);

        void Send(HashSet<string> before, List<string> now, string key)
        {
            var current = now.ToHashSet(StringComparer.Ordinal);
            foreach (var id in current.Except(before).ToList())
            {
                _ = sync.SetStateAsync(_main.BackendOf(id), id, key, "1");
            }

            foreach (var id in before.Except(current).ToList())
            {
                _ = sync.SetStateAsync(_main.BackendOf(id), id, key, null);
            }

            lock (before)
            {
                before.Clear();
                before.UnionWith(current);
            }
        }
    }

    private void ApplyState(SessionStateDto state)
    {
        var (list, known) = state.Key switch
        {
            HubNames.StateArchived => (_main.Settings.ArchivedSessions, _archived),
            HubNames.StatePinned => (_main.Settings.PinnedSessions, _pinned),
            _ => (null, null),
        };
        if (list is null || known is null)
        {
            return;
        }

        var on = state.Value is not null;
        if (on == list.Contains(state.SessionId))
        {
            return;
        }

        if (on)
        {
            list.Add(state.SessionId);
            lock (known) known.Add(state.SessionId);
        }
        else
        {
            list.Remove(state.SessionId);
            lock (known) known.Remove(state.SessionId);
        }

        _main.OnHubStateChanged(state.SessionId, state.Key, on);
    }

    private async Task AskHubAsync()
    {
        if (_sync is not { } sync)
        {
            return;
        }

        try
        {
            HubRelays = (await sync.Client.InfoAsync()).RelayEnabled;
            _hubAsked = true;
            OnPropertyChanged(nameof(RelayOffOnHub));
            if (HubRelays)
            {
                _main.OnHubRelayReady();
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
        }
    }

    // ------------------------------------------------------------------ the live relay (docs/hub.md §8)

    public string ThisPcName => _main.Settings.HubDeviceName ?? Environment.MachineName;

    /// <summary>Streams a session this PC runs, while this PC's switch and the hub allow; null without a hub.</summary>
    public RelayPublisher? Publish(string backend, Func<string?> sessionId, IAgentBackend source) =>
        _sync is { } sync ? new RelayPublisher(sync.Client, backend, sessionId, source, ThisPcName, () => HubRelays && _main.Settings.HubRelay) : null;

    /// <summary>
    /// Fetches the newest version of a session another PC runs (when starting to watch it: the stream carries only the
    /// turn running); <see cref="MainViewModel.OnHubSessionPulled"/> shows it once it is here.
    /// </summary>
    public async Task FetchWatchedAsync(string backend, string sessionId)
    {
        if (_sync is not { } sync)
        {
            return;
        }

        try
        {
            using var fetch = new CancellationTokenSource(TimeSpan.FromMinutes(2)); // Behind a first sync, if one runs.
            await sync.PullOneAsync(backend, sessionId, fetch.Token, held: false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
        }
    }

    /// <summary>
    /// Tells the hub this PC's folder of a project (chosen for a chat from another PC): later chats of it land there.
    /// </summary>
    public async Task SetProjectFolderAsync(string folder)
    {
        if (_sync is not { } sync) return;

        try
        {
            await sync.SetProjectFolderAsync(folder);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
        }
    }

    /// <summary>The session as another PC runs it, to watch, when that PC streams it now; null otherwise.</summary>
    public async Task<RelayBackend?> WatchAsync(string backend, string sessionId, CancellationToken ct = default)
    {
        if (_sync is not { } sync || !HubRelays || !sync.Client.IsConnected || sync.Holds(backend, sessionId))
        {
            return null;
        }

        try
        {
            if ((await sync.Client.WatchAsync(backend, sessionId, ct)).Live)
            {
                return new RelayBackend(sync.Client, backend, sessionId);
            }

            await sync.Client.UnwatchAsync(backend, sessionId, ct);
        }
        catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException or Microsoft.AspNetCore.SignalR.HubException)
        {
        }

        return null;
    }

    /// <summary>
    /// Before this PC runs a session: takes its lease. When another PC runs it, returns that PC's stream to watch, or
    /// throws (shown in the transcript) after asking that PC to hand it over; then fetches the newest version so the CLI
    /// resumes from it. <paramref name="lastRanElsewhere"/> gets a notice when that version came from another PC, as the
    /// session then runs here, in this PC's folder, rather than going back to it.
    /// </summary>
    public async Task<RelayBackend?> EnsureHostAsync(string backend, string sessionId, Action<string>? lastRanElsewhere = null)
    {
        if (_sync is not { } sync || sync.Holds(backend, sessionId))
        {
            return null;
        }

        // Never long: a hub out of reach (a laptop away from home) counts as no hub, and the session runs.
        using var quick = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var lease = await sync.TakeLeaseAsync(backend, sessionId, quick.Token);
        if (lease is { Granted: false })
        {
            // Just started: the live connection (and whether the hub relays) may be a moment behind the HTTP call.
            while (!(_hubAsked && sync.Client.IsConnected) && !quick.IsCancellationRequested)
            {
                await Task.Delay(100, CancellationToken.None);
            }

            if (await WatchAsync(backend, sessionId, quick.Token) is { } relay)
            {
                return relay;
            }

            using var ask = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var asked = await sync.Client.RequestHandoffAsync(backend, sessionId, ask.Token).ConfigureAwait(true);
            throw new InvalidOperationException(asked
                ? $"This session is running on {lease.HolderName}. Nomad asked it to hand the session over; send again in a moment."
                : $"This session is running on {lease.HolderName}, which is offline. It can be continued here once its hold lapses (two minutes after it was last seen).");
        }

        if (lease is not null)
        {
            try
            {
                using var fetch = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var remote = await sync.PullOneAsync(backend, sessionId, fetch.Token);
                if (lastRanElsewhere is not null && remote is not null && LastRanElsewhere(sync, remote))
                {
                    var name = await DeviceNameAsync(sync, remote.UpdatedBy, fetch.Token);
                    lastRanElsewhere($"Continued on this PC. It last ran on {name}, so anything left uncommitted there isn't in this folder.");
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
            {
            }
        }

        return null;
    }

    // The hub's newest version was written by another enrolled PC (not this one, and not before devices were known).
    private static bool LastRanElsewhere(HubSync sync, SessionDto remote) =>
        sync.DeviceId != Guid.Empty && remote.UpdatedBy != Guid.Empty && remote.UpdatedBy != sync.DeviceId;

    // A PC's name: from the settings' device list when loaded, else from the hub; "another PC" when neither knows it.
    private async Task<string> DeviceNameAsync(HubSync sync, Guid id, CancellationToken ct)
    {
        if (Devices.FirstOrDefault(d => d.Device.Id == id) is { } known)
        {
            return known.Device.Name;
        }

        try
        {
            var devices = await sync.Client.DevicesAsync(ct);
            return devices.FirstOrDefault(d => d.Id == id)?.Name ?? "another PC";
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            return "another PC";
        }
    }

    /// <summary>A session's process started or ended here: holds its lease while it runs, hands it back after.</summary>
    public void OnAliveChanged(string backend, string? sessionId, bool running)
    {
        if (_sync is not { } sync || sessionId is null)
        {
            return;
        }

        if (running && !sync.Holds(backend, sessionId))
        {
            _ = sync.TakeLeaseAsync(backend, sessionId);
        }
        else if (!running)
        {
            _ = sync.ReleaseLeaseAsync(backend, sessionId);
        }
    }

    /// <summary>
    /// A chat was deleted: removes it from the hub too.
    /// </summary>
    public void OnDeleted(string backend, string sessionId)
    {
        if (_daemonHost is { } daemon)
        {
            _ = daemon.HubDeleteSessionAsync(backend, sessionId);
            return;
        }

        _ = _sync?.DeleteAsync(backend, sessionId);
    }

    /// <summary>Lists the sessions again after fetches, once per burst.</summary>
    public void QueueRefresh()
    {
        if (_refreshQueued)
        {
            return;
        }

        _refreshQueued = true;
        DispatcherTimer.RunOnce(() =>
        {
            _refreshQueued = false;
            _ = _main.RefreshSessionsAsync();
        }, TimeSpan.FromMilliseconds(600));
    }

    // ------------------------------------------------------------------ Settings › Hub

    private bool CanAct() => !IsWorking;

    /// <summary>
    /// A failed hub call in words. Not <see cref="Exception.Message"/>: the AOT build keeps only resource keys there
    /// (UseSystemResourceKeys), so a timeout would read "OperationCanceled".
    /// </summary>
    private static string Describe(Exception ex) => ex switch
    {
        InvalidOperationException => ex.Message, // Ours, such as a token the hub refused.
        HttpRequestException { StatusCode: { } code } => $"The hub answered {(int)code} {code}.",
        HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError } => "The hub's address can't be resolved from this PC.",
        _ => "Can't reach the hub from this PC. Is it running, and is the network or VPN to it up?",
    };

    [RelayCommand(CanExecute = nameof(CanAct))]
    private async Task ConnectAsync()
    {
        if (!Uri.TryCreate(Url.Trim().TrimEnd('/') + "/", UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https"))
        {
            Status = "The hub's address, such as https://hub.example.com.";
            return;
        }

        IsWorking = true;
        try
        {
            var name = string.IsNullOrWhiteSpace(DeviceName) ? Environment.MachineName : DeviceName.Trim();
            var enrolled = await HubClient.EnrollAsync(url, Token.Trim(), name);
            _main.Settings.HubUrl = url.ToString();
            _main.Settings.HubDeviceId = enrolled.DeviceId;
            _main.Settings.HubDeviceName = name;
            _main.Settings.HubSecret = HubClient.Protect(enrolled.Secret);
            _main.SaveSettings();
            Token = "";
            Status = $"Connected to Nomad Hub {enrolled.HubVersion}. The first sync uploads every session here.";
            OnPropertyChanged(nameof(IsEnrolled));
            OnPropertyChanged(nameof(IsNotEnrolled));
            Start();
            if (_daemonHost is { } daemon)
            {
                await daemon.ReloadHubAsync();
            }

            await RefreshDevicesAsync();
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException)
        {
            Status = Describe(ex);
        }
        finally
        {
            IsWorking = false;
        }
    }

    [RelayCommand]
    private async Task DisconnectAsync()
    {
        await StopAsync();
        _main.Settings.HubDeviceId = null;
        _main.Settings.HubSecret = null;
        _main.SaveSettings();
        await TryReloadDaemonHubAsync();

        Devices.Clear();
        StorageRows.Clear();
        StorageSegments = [];
        HasStorage = false;
        StorageSummary = null;
        DiskSummary = null;
        StorageError = null;
        NewToken = null;
        NewDeviceLink = null;
        ClearPhoneLink();
        Status = "This PC no longer syncs. Its sessions stay here and on the hub.";
        OnPropertyChanged(nameof(IsEnrolled));
        OnPropertyChanged(nameof(IsNotEnrolled));
        _main.OnHubSessionSyncChanged(null);
    }

    /// <summary>
    /// Tells the daemon (in daemon mode) to re-read the hub settings; a daemon that cannot be reached has nothing to drop.
    /// </summary>
    private async Task TryReloadDaemonHubAsync()
    {
        if (_main.SessionHost is not DaemonSessionHost daemon) return;

        try
        {
            await daemon.ReloadHubAsync();
        }
        catch (Exception)
        {
            // The daemon is not running, so there is no hub connection of its to close.
        }
    }

    /// <summary>
    /// Returns the active <see cref="HubClient"/> for HTTP-only Settings › Hub calls. In daemon mode (where <c>_sync</c> is null because the
    /// daemon owns the SignalR connection), creates a temporary HTTP-only client that the caller disposes.
    /// </summary>
    private (HubClient Client, bool Owned)? TryGetHttpClient()
    {
        if (_sync is { } sync)
        {
            return (sync.Client, false);
        }

        if (_daemonHost is not null
            && IsEnrolled
            && HubClient.Unprotect(_main.Settings.HubSecret) is { } secret
            && Uri.TryCreate(_main.Settings.HubUrl, UriKind.Absolute, out var url))
        {
            return (new HubClient(url, secret), true);
        }

        return null;
    }

    /// <summary>
    /// Disposes a temporary HTTP-only client from <see cref="TryGetHttpClient"/>; the shared sync's client is left alone.
    /// </summary>
    private static async Task DisposeIfOwnedAsync(HubClient client, bool owned)
    {
        if (owned)
        {
            await client.DisposeAsync();
        }
    }

    [RelayCommand(CanExecute = nameof(CanAct))]
    private async Task AddDeviceAsync()
    {
        if (TryGetHttpClient() is not var (client, owned))
        {
            return;
        }

        IsWorking = true;
        try
        {
            var token = await client.NewEnrollTokenAsync();
            NewToken = token.Token;
            NewDeviceLink = _main.Settings.HubUrl is { Length: > 0 } hubUrl
                ? PhoneEnrollLink.MakeHubLink(hubUrl, token.Token)
                : null;
            CopyDeviceLinkText = "Copy link";
            Status = $"Open or paste this link on the other PC (Settings › Hub) before {token.ExpiresUtc.ToLocalTime():g}. It works once.";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            Status = Describe(ex);
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or NullReferenceException)
        {
            Status = "The hub's answer wasn't what Nomad expected. Is something in front of it, such as a login page?";
        }
        finally
        {
            await DisposeIfOwnedAsync(client, owned);

            IsWorking = false;
        }
    }

    /// <summary>The view copied the PC enrollment link: the button says so for two seconds.</summary>
    public void NotifyDeviceLinkCopied()
    {
        CopyDeviceLinkText = "Copied";
        _copiedDeviceTimer ??= new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Background, (_, _) =>
        {
            _copiedDeviceTimer!.Stop();
            CopyDeviceLinkText = "Copy link";
        });
        _copiedDeviceTimer.Stop();
        _copiedDeviceTimer.Start();
    }

    private bool CanAddPhone() => !IsWorking && IsConnected;

    /// <summary>A one-time hub link for a phone, shown as a QR code (and manual token fallback).</summary>
    [RelayCommand(CanExecute = nameof(CanAddPhone))]
    private async Task AddPhoneAsync()
    {
        if (_main.Settings.HubUrl is not { Length: > 0 } hubUrl || TryGetHttpClient() is not var (client, owned))
        {
            return;
        }

        IsWorking = true;
        try
        {
            // A phone's token: the hub enrolls it as a phone, which may only read and answer chats (docs/mobile.md §6).
            var token = await client.NewEnrollTokenAsync(phone: true);
            var link = PhoneEnrollLink.MakeHubLink(hubUrl, token.Token);
            PhoneCode = QrCode.Encode(link);
            PhoneExpiry = $"Scan or open before {token.ExpiresUtc.ToLocalTime():g}. It works once.";
            PhoneToken = token.Token;
            PhoneLink = link;
            CopyLinkText = "Copy link";
            ClearPhoneLinkAt(token.ExpiresUtc);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            Status = Describe(ex);
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or NullReferenceException)
        {
            Status = "The hub's answer wasn't what Nomad expected. Is something in front of it, such as a login page?";
        }
        catch (ArgumentException)
        {
            Status = "The hub's address is too long to fit in a QR code.";
        }
        finally
        {
            await DisposeIfOwnedAsync(client, owned);

            IsWorking = false;
        }
    }

    private void ClearPhoneLink()
    {
        _phoneExpiryTimer?.Stop();
        PhoneLink = null;
        PhoneToken = null;
        PhoneCode = null;
        PhoneExpiry = null;
    }

    private DispatcherTimer? _phoneExpiryTimer;

    /// <summary>An expired code can't enroll anything, so it leaves the page when its token expires.</summary>
    private void ClearPhoneLinkAt(DateTime expiresUtc)
    {
        _phoneExpiryTimer?.Stop();
        var left = expiresUtc - DateTime.UtcNow;
        _phoneExpiryTimer = new DispatcherTimer(left > TimeSpan.Zero ? left : TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => ClearPhoneLink());
        _phoneExpiryTimer.Start();
    }

    /// <summary>The view copied the phone's link: the button says so for two seconds.</summary>
    public void NotifyLinkCopied()
    {
        CopyLinkText = "Copied";
        _copiedTimer ??= new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Background, (_, _) =>
        {
            _copiedTimer!.Stop();
            CopyLinkText = "Copy link";
        });
        _copiedTimer.Stop();
        _copiedTimer.Start();
    }

    [RelayCommand(CanExecute = nameof(CanAct))]
    private async Task SyncNowAsync()
    {
        if (_daemonHost is { } daemon)
        {
            await SyncDaemonNowAsync(daemon);
            return;
        }

        if (_sync is not { } sync)
        {
            return;
        }

        IsWorking = true;
        try
        {
            Status = "Syncing…";
            await sync.SyncNowAsync();
            Status = $"Synced {DateTime.Now:t}";
            _ = RefreshStorageAsync();
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
        {
            Status = "Sync failed. " + Describe(ex);
        }
        finally
        {
            IsWorking = false;
        }
    }

    /// <summary>
    /// Runs a sync in the daemon (daemon mode's "Sync now") and reports a failure.
    /// </summary>
    private async Task SyncDaemonNowAsync(DaemonSessionHost daemon)
    {
        IsWorking = true;
        try
        {
            Status = "Syncing…";
            await daemon.HubSyncNowAsync();
            _ = RefreshStorageAsync();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TaskCanceledException)
        {
            Status = "Sync failed. " + Describe(ex);
        }
        finally
        {
            IsWorking = false;
        }
    }

    [RelayCommand]
    private async Task RevokeAsync(HubDeviceRow row)
    {
        if (TryGetHttpClient() is not var (client, owned))
        {
            return;
        }

        try
        {
            await client.RevokeDeviceAsync(row.Device.Id);
            Devices.Remove(row);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            Status = Describe(ex);
        }
        finally
        {
            await DisposeIfOwnedAsync(client, owned);
        }
    }

    public async Task RefreshDevicesAsync()
    {
        if (TryGetHttpClient() is not var (client, owned))
        {
            return;
        }

        try
        {
            var devices = await client.DevicesAsync();
            Devices.Clear();
            foreach (var d in devices)
            {
                Devices.Add(new HubDeviceRow(d));
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            Status = Describe(ex);
        }
        finally
        {
            await DisposeIfOwnedAsync(client, owned);
        }
    }

    /// <summary>Loads disk usage breakdown from the hub for the storage chart in Settings › Hub.</summary>
    public async Task RefreshStorageAsync()
    {
        if (TryGetHttpClient() is not var (client, owned))
        {
            return;
        }

        IsLoadingStorage = true;
        StorageError = null;
        try
        {
            var storage = await client.StorageAsync();
            StorageRows.Clear();
            if (storage is null)
            {
                StorageSegments = [];
                HasStorage = false;
                StorageSummary = null;
                DiskSummary = null;
                StorageError = "Update Nomad Hub to see storage breakdown.";
                return;
            }

            var total = Math.Max(1, storage.TotalBytes);
            var segments = new List<StorageSegment>();
            foreach (var cat in storage.Categories.Where(c => c.Bytes > 0))
            {
                var fraction = cat.Bytes / (double)total;
                var brush = CategoryBrush(cat.Key);
                var pct = fraction * 100;
                var pctText = pct < 0.5 ? "<1%" : $"{Math.Round(pct):0}%";
                var detail = cat.Key switch
                {
                    "database" => "SQLite index",
                    "backups" => Format.Count(cat.Count, "snapshot", "snapshots"),
                    "older-versions" => Format.Count(cat.Count, "blob", "blobs"),
                    "phone-files" => Format.Count(cat.Count, "file", "files"),
                    "phone-app" => "APK",
                    _ => Format.Count(cat.Count, "session", "sessions"),
                };
                StorageRows.Add(new HubStorageRow(cat.Key, cat.Label, cat.Bytes, cat.Count, fraction, Format.Bytes(cat.Bytes), pctText, detail, brush));
                segments.Add(new StorageSegment(cat.Label, cat.Bytes, fraction, brush));
            }

            StorageSegments = segments;
            HasStorage = true;
            StorageSummary = $"{Format.Bytes(storage.TotalBytes)} used across {Format.Count(storage.SessionCount, "session", "sessions")}";
            DiskSummary = storage is { DiskFreeBytes: { } free, DiskTotalBytes: { } diskTotal } && diskTotal > 0
                ? $"{Format.Bytes(free)} free of {Format.Bytes(diskTotal)}"
                : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            StorageError = Describe(ex);
        }
        finally
        {
            await DisposeIfOwnedAsync(client, owned);

            IsLoadingStorage = false;
        }
    }

    private static IBrush CategoryBrush(string key) => new SolidColorBrush(Color.Parse(key switch
    {
        "claude-code" => "#D97757",
        "codex" => "#3B82F6",
        "opencode" => "#10B981",
        "antigravity" => "#A855F7",
        "older-versions" => "#E5B54A",
        "database" => "#6366F1",
        "backups" => "#64748B",
        "phone-files" => "#EC4899",
        "phone-app" => "#14B8A6",
        _ => "#8B8B88",
    }));

    /// <summary>Token use of every PC on the hub since a time, by backend: (input incl. cache, output).</summary>
    public async Task<IReadOnlyDictionary<string, (long Input, long Output)>?> UsageSinceAsync(DateTime fromUtc)
    {
        if (_sync is not { } sync)
        {
            return null;
        }

        try
        {
            var report = await sync.Client.UsageAsync(fromUtc, DateTime.UtcNow.AddMinutes(1));
            return report.Rows.GroupBy(r => r.Backend).ToDictionary(g => g.Key,
                g => (g.Sum(r => r.Input + r.CacheRead + r.CacheWrite), g.Sum(r => r.Output)));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return null;
        }
    }

}
