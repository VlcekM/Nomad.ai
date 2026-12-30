using Nomad.Core.Agents;
using Nomad.Core.Hub;
using Nomad.Core.Sessions;
using Nomad.Hub.Contracts;

namespace Nomad.App.ViewModels;

// Nomad Hub's side of the main view model (docs/hub.md): what the sync engine's events do to the sidebar and the open
// sessions. The rest of MainViewModel only calls the Hub* hooks below.
public sealed partial class MainViewModel
{
    private HubViewModel? _hub;

    public HubViewModel Hub => _hub ??= new HubViewModel(this);

    /// <summary>A session's backend, from its sidebar row (Claude Code when it isn't listed).</summary>
    public string BackendOf(string sessionId) =>
        _all.FirstOrDefault(s => s.SessionId == sessionId)?.Backend ?? AgentBackends.ClaudeCode;

    private void HubActivity(SessionViewModel session)
    {
        Hub.SetBusy(session.SessionId, session.IsTurnRunning && !session.IsRelayViewer);
        session.RefreshHubSyncStatus();
    }

    private void HubTurnCompleted(SessionViewModel session)
    {
        Hub.SetBusy(session.SessionId, false);
        if (session.IsProcessRunning && !session.IsRelayViewer)
        {
            Hub.OnAliveChanged(session.Backend, session.SessionId, running: true); // A new session has its id only now.
        }

        session.RefreshHubSyncStatus();
        Hub.Wake();
    }

    /// <summary>Refreshes the chat title bar's sync icon when a session's sync status changes.</summary>
    public void OnHubSessionSyncChanged(string? sessionId)
    {
        if (Current is { } current && (sessionId is null || current.SessionId == sessionId))
        {
            current.RefreshHubSyncStatus();
        }
    }

    private void HubAliveChanged(SessionViewModel session)
    {
        // Watching another PC's session holds nothing here.
        if (!session.IsRelayViewer)
        {
            Hub.OnAliveChanged(session.Backend, session.SessionId, session.IsProcessRunning);
        }
    }

    /// <summary>The hub is up and relays: sessions opened before that watch the ones another PC runs now.</summary>
    public void OnHubRelayReady()
    {
        foreach (var session in _open.Values.Where(s => !s.IsProcessRunning).ToList())
        {
            _ = session.WatchIfLiveAsync();
        }
    }

    /// <summary>A prompt, answer or Stop from a PC watching a session this one streams.</summary>
    public void OnHubRelayInput(string sessionId, string input, string from)
    {
        if (_open.TryGetValue(sessionId, out var session) && RelayCodec.DecodeInput(input) is { } decoded)
        {
            _ = session.ApplyRelayInputAsync(decoded, from);
        }
    }

    /// <summary>A session came from the hub: listed (in this PC's folder for it), and an open idle one shows the new turns.</summary>
    public void OnHubSessionPulled(PulledSession pulled)
    {
        if (!string.Equals(pulled.Folder.TrimEnd('\\', '/'), pulled.OriginalFolder?.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase)
            && Directory.Exists(pulled.Folder))
        {
            Settings.MovedSessionFolders[pulled.SessionId] = pulled.Folder;
            SaveSettings();
            if (_open.TryGetValue(pulled.SessionId, out var openSession)
                && (!openSession.IsProcessRunning || openSession.IsRelayViewer)
                && openSession.Folder is { Length: > 0 } currentFolder
                && !Directory.Exists(currentFolder))
            {
                openSession.Folder = pulled.Folder;
            }
        }

        // Antigravity keeps no list Nomad can read: its chats are listed from the settings, so a fetched one is added there.
        if (pulled.Backend == AgentBackends.Antigravity)
        {
            var known = Settings.AntigravitySessions.GetValueOrDefault(pulled.SessionId);
            var title = string.IsNullOrWhiteSpace(pulled.Title) ? known?.Title ?? "" : pulled.Title;

            // An open chat keeps its own title and writes it back to the settings on its next turn: it takes the new one.
            if (_open.TryGetValue(pulled.SessionId, out var open) && title.Length > 0 && open.Title != title)
            {
                open.Title = title;
                OnSessionTitleChanged(open);
            }

            // Last, as taking the title stamps the chat active now: it keeps the time it was last active on the other PC.
            Settings.AntigravitySessions[pulled.SessionId] = new SessionSummary(pulled.SessionId, "", known?.WorkingDirectory ?? pulled.Folder,
                title, pulled.LastActivityUtc, 0, Backend: AgentBackends.Antigravity);
            SaveSettings();
        }

        if (_open.TryGetValue(pulled.SessionId, out var session) && session.CanReloadFromStore)
        {
            _ = session.ReloadFromStoreAsync();
        }

        Hub.QueueRefresh();
    }

    /// <summary>Deleted on another PC: deleted here too, unless it is open and running.</summary>
    public async Task OnHubSessionDeletedAsync(string sessionId)
    {
        if (_all.FirstOrDefault(s => s.SessionId == sessionId) is not { } item
            || item.IsPhone
            || item.IsElsewhere
            || (_open.TryGetValue(sessionId, out var session) && session.IsTurnRunning))
        {
            return;
        }

        item.RemoteHost = null;
        await FoldAwayAsync(item);
        await DeleteFoldedAsync(item);
        ApplyFilter();
    }

    /// <summary>
    /// Another PC changed a session's archived or pinned flag. One running here is never archived from afar (that PC saw it
    /// idle): it is brought back, and the hub told so.
    /// </summary>
    public void OnHubStateChanged(string sessionId, string key, bool on)
    {
        var item = _all.FirstOrDefault(s => s.SessionId == sessionId);
        if (key == HubNames.StateArchived && on && item is not null && IsRunningHere(sessionId))
        {
            Unarchive(item);
            ApplyFilter();
            return;
        }

        if (item is not null)
        {
            if (key == HubNames.StateArchived)
            {
                item.IsArchived = on;
            }
            else if (key == HubNames.StatePinned)
            {
                item.IsPinned = on;
            }
        }

        SaveSettings();
        ApplyFilter();
    }

    /// <summary>
    /// Whether a session is currently visible in this window (offloading waits until the user switches away).
    /// </summary>
    public bool IsCurrentSession(string sessionId) => string.Equals(Current?.SessionId, sessionId, StringComparison.Ordinal);

    /// <summary>
    /// Drops a cached session view model when it is not the currently displayed session.
    /// </summary>
    public void DropCachedNonCurrent(string sessionId)
    {
        if (_open.TryGetValue(sessionId, out var open) && !ReferenceEquals(open, Current))
        {
            _open.Remove(sessionId);
        }
    }

    /// <summary>
    /// An archived session's local files were removed after being confirmed on Nomad Hub.
    /// </summary>
    public void OnHubSessionOffloaded(string backend, string sessionId)
    {
        DropCachedNonCurrent(sessionId);
        if (backend == AgentBackends.Antigravity && Settings.AntigravitySessions.Remove(sessionId))
        {
            SaveSettings();
        }

        Hub.QueueRefresh();
    }

    /// <summary>
    /// This Nomad runs the session's process.
    /// </summary>
    private bool IsRunningHere(string sessionId) => _open.TryGetValue(sessionId, out var session) && session.IsProcessRunning;

    private IReadOnlyDictionary<string, string> _remoteHosts = new Dictionary<string, string>();

    /// <summary>The PC that runs a session now, when that's another one (its name); null otherwise.</summary>
    private string? RemoteHostOf(string sessionId) => _remoteHosts.GetValueOrDefault(sessionId);

    /// <summary>The sessions other PCs run changed: their rows show (or drop) the other-PC mark and move into Alive.</summary>
    public void OnHubRemoteHostsChanged(IReadOnlyDictionary<string, string> hosts)
    {
        _remoteHosts = hosts;
        var changed = false;
        foreach (var vm in _all)
        {
            vm.RemoteHost = RemoteHostOf(vm.SessionId);
            ApplyRemoteChat(vm);
            var alive = IsRowAlive(vm);
            if (vm.IsAlive != alive)
            {
                vm.IsAlive = alive;
                changed = true;
            }
        }

        if (changed)
        {
            ApplyFilter();
        }
    }

    private IReadOnlyDictionary<string, RemoteChat> _remoteChats = new Dictionary<string, RemoteChat>();

    /// <summary>
    /// The rows whose mark says what another PC's chat does: cleared once it no longer does anything there.
    /// </summary>
    private readonly HashSet<string> _remoteMarked = new(StringComparer.Ordinal);

    /// <summary>What the chats other PCs run are doing changed (from the board): their rows' marks follow.</summary>
    public void OnHubRemoteChatsChanged(IReadOnlyDictionary<string, RemoteChat> chats)
    {
        _remoteChats = chats;
        foreach (var vm in _all)
        {
            ApplyRemoteChat(vm);
        }
    }

    /// <summary>
    /// The mark of a row another PC runs and this one doesn't have open: working, asking, or waiting for background work, as
    /// that PC says. An open chat (watched from here, say) marks its row itself.
    /// </summary>
    private void ApplyRemoteChat(SessionListItemViewModel vm)
    {
        if (_open.ContainsKey(vm.SessionId)) return;

        var chat = vm.IsOnOtherPc ? _remoteChats.GetValueOrDefault(vm.SessionId) : null;
        if (chat is null && !_remoteMarked.Remove(vm.SessionId)) return;

        if (chat is not null)
        {
            _remoteMarked.Add(vm.SessionId);
        }

        var working = chat?.State == "working";
        vm.IsWaiting = chat?.State == "waiting";
        vm.IsRunning = working;
        vm.HasRunningSubagents = working && chat!.Background;
        vm.IsAwaiting = !working && chat?.Background == true;
    }

    /// <summary>Another PC took over a session this one was running (after its hold lapsed): this process stops.</summary>
    public async Task OnHubLeaseLostAsync(string sessionId)
    {
        if (_open.TryGetValue(sessionId, out var session) && session.IsProcessRunning)
        {
            await session.ShutdownAsync();
            session.ShowHubNotice("This session was continued on another PC, so it stopped here. The next prompt asks for it back.");
            OnAliveChanged(session);
        }
    }

    /// <summary>Another PC asks for a session this one runs: once its turn is over, the process ends and the lease goes back.</summary>
    public async Task OnHubHandoffRequestedAsync(HandoffRequest request)
    {
        if (!_open.TryGetValue(request.SessionId, out var session))
        {
            await Hub.Sync!.ReleaseLeaseAsync(request.Backend, request.SessionId);
            return;
        }

        for (var i = 0; i < 600 && session.IsTurnRunning; i++)
        {
            await Task.Delay(1000);
        }

        if (session.IsTurnRunning)
        {
            return;
        }

        await session.ShutdownAsync();
        session.ShowHubNotice($"Continued on {request.RequestedByName}.");
        OnAliveChanged(session);
    }
}
