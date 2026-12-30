using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nomad.Core.Agents;
using Nomad.Core.Sessions;
using Nomad.Hub.Contracts;

namespace Nomad.Core.Hub;

/// <summary>
/// A session the hub brought to this PC (new, or a newer version), and the folder it belongs to here. <see cref="Title"/> and
/// <see cref="LastActivityUtc"/> list it where the backend keeps no list of its own (Antigravity).
/// </summary>
public sealed record PulledSession(string Backend, string SessionId, string Folder, string? OriginalFolder, bool IsNew, string Title, DateTime LastActivityUtc);

/// <summary>Live state of the hub sync engine (for the sidebar spinner and Settings › Hub).</summary>
public sealed record SyncProgress(
    bool IsSyncing,
    string Phase,
    int Completed,
    int Total,
    string? CurrentItem = null,
    DateTime? LastSyncedUtc = null,
    string? Error = null);

/// <summary>Whether one specific chat is up to date with Nomad Hub.</summary>
public enum SessionSyncStatus
{
    None,
    Synced,
    Syncing,
    Pending,
}

/// <summary>
/// Keeps this PC's sessions and the hub's in step (docs/hub.md): uploads what changed here, fetches what changed
/// elsewhere, renews this PC's leases and sends its usage. All work runs on one background loop, one step at a time.
/// </summary>
public sealed partial class HubSync : IAsyncDisposable
{
    private static readonly TimeSpan ScanInterval = TimeSpan.FromMinutes(2);
    private const int UsageBatchSize = 500;

    private readonly HubClient _client;
    private readonly IReadOnlyDictionary<string, ISessionFiles> _backends;
    private readonly string _statePath;
    private readonly Func<string, string, bool> _isBusy;
    private readonly SemaphoreSlim _wake = new(0, int.MaxValue);
    private readonly SemaphoreSlim _work = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _leaseLock = new();
    private readonly HashSet<LeaseKey> _leases = [];
    private SyncStateFile _state;
    private volatile bool _pushWanted = true;
    private volatile bool _pullWanted = true;
    private Task? _loop;
    private Task? _renewals;
    private Guid _me;
    private Dictionary<string, string> _remoteHosts = [];
    private volatile SyncProgress _progress = new(false, "Idle", 0, 0);
    private volatile string? _activeSessionKey;
    private DateTime? _lastSyncedUtc;

    /// <summary>Lower values sync first, with recent sessions first within each group.</summary>
    public Func<string, int> Priority { get; init; } = _ => 0;

    /// <summary>
    /// Whether a session is currently archived locally (not downloaded automatically and eligible to offload once synced).
    /// </summary>
    public Func<string, bool> IsArchived { get; init; } = _ => false;

    /// <summary>
    /// Whether a synced archived session's local files may be removed now (false while open on screen or hosted).
    /// </summary>
    public Func<string, string, bool> CanOffload { get; init; } = (_, _) => true;

    /// <param name="isBusy">Whether a session is mid-turn on this PC (its files are still being written): not touched until it isn't.</param>
    public HubSync(HubClient client, IEnumerable<ISessionFiles> backends, string statePath, Func<string, string, bool> isBusy)
    {
        _client = client;
        _backends = backends.ToDictionary(b => b.Backend);
        _statePath = statePath;
        _isBusy = isBusy;
        _state = Load(statePath, client.BaseUrl);
        IsFirstSync = _state.Seq == 0 && _state.Sessions.Count == 0;
        client.Changed += _ => Wake(push: false, pull: true);
        client.ConnectionChanged += up =>
        {
            if (up)
            {
                Wake(push: true, pull: true);
            }
            else if (_remoteHosts.Count > 0)
            {
                _remoteHosts = []; // Not known while offline.
                RemoteHostsChanged?.Invoke(_remoteHosts);
            }

            ConnectionChanged?.Invoke(up);
        };
        client.HandoffRequested += r => HandoffRequested?.Invoke(r);
        Board = new BoardWatcher(client, () => _me);
    }

    public HubClient Client => _client;

    /// <summary>
    /// What the chats other PCs run are doing, from the board.
    /// </summary>
    public BoardWatcher Board { get; }

    public Guid DeviceId => _me;

    /// <summary>This PC hasn't synced with this hub yet (no state file for it).</summary>
    public bool IsFirstSync { get; }

    /// <summary>A session came from the hub (raised on the sync loop's thread).</summary>
    public event Action<PulledSession>? SessionPulled;

    /// <summary>A session was deleted on another PC.</summary>
    public event Action<string, string>? SessionDeleted;

    /// <summary>A per-session flag changed on the hub (archived, pinned, …), this PC's own changes included.</summary>
    public event Action<SessionStateDto>? StateChanged;

    /// <summary>Another PC took a lease this PC held (it had lapsed): stop that session's process.</summary>
    public event Action<LeaseKey>? LeaseLost;

    public event Action<HandoffRequest>? HandoffRequested;

    /// <summary>The sessions other PCs run now changed: session id to that PC's name.</summary>
    public event Action<IReadOnlyDictionary<string, string>>? RemoteHostsChanged;

    public event Action<bool>? ConnectionChanged;

    /// <summary>What the loop last did, or its last error.</summary>
    public event Action<string>? Status;

    /// <summary>Raised whenever sync starts, advances through items, finishes or fails.</summary>
    public event Action<SyncProgress>? ProgressChanged;

    /// <summary>A session's sync state changed (pushed, pulled, or a round finished).</summary>
    public event Action<string, string>? SessionSynced;

    /// <summary>
    /// Raised when the set of hub-archived (offloaded) session stubs changes.
    /// </summary>
    public event Action? ArchivedStubsChanged;

    /// <summary>
    /// Raised after an archived session's local files have been removed once confirmed on the hub.
    /// </summary>
    public event Action<string, string>? SessionOffloaded;

    /// <summary>
    /// Snapshot of archived sessions kept on the hub without local files on this PC.
    /// </summary>
    public IReadOnlyList<HubArchivedSession> GetArchivedStubs()
    {
        lock (_state)
        {
            return [.. _state.Archived.Values];
        }
    }

    public SyncProgress CurrentProgress => _progress;

    private void ReportProgress(bool isSyncing, string phase, int completed = 0, int total = 0, string? currentItem = null, string? error = null)
    {
        var next = new SyncProgress(isSyncing, phase, completed, total, currentItem, _lastSyncedUtc, error);
        _progress = next;
        ProgressChanged?.Invoke(next);
    }

    /// <summary>Whether a specific chat is synced with the hub, currently syncing, or has pending changes.</summary>
    public (SessionSyncStatus Status, string Detail) GetSessionSyncStatus(string backend, string sessionId)
    {
        var key = Key(backend, sessionId);
        if (_activeSessionKey == key)
        {
            return (SessionSyncStatus.Syncing, "Syncing with Nomad Hub…");
        }

        SyncedSession? known;
        HubArchivedSession? archivedStub;
        bool retrying;
        lock (_state)
        {
            known = _state.Sessions.GetValueOrDefault(key);
            archivedStub = _state.Archived.GetValueOrDefault(key);
            retrying = _state.Retry.Contains(key);
        }

        if (archivedStub is not null && known is null)
        {
            return (SessionSyncStatus.Synced, $"Archived in Nomad Hub (v{archivedStub.Version})");
        }

        if (retrying)
        {
            return (SessionSyncStatus.Pending, "Waiting to fetch latest version from Nomad Hub");
        }

        if (_isBusy(backend, sessionId))
        {
            return (SessionSyncStatus.Pending, "Turn running; will sync to Nomad Hub when finished");
        }

        string? localStamp = null;
        if (_backends.TryGetValue(backend, out var files))
        {
            try
            {
                localStamp = files.StampOf(sessionId);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        if (known is not null)
        {
            if (localStamp is null || localStamp == known.Stamp)
            {
                return (SessionSyncStatus.Synced, $"Synced with Nomad Hub (v{known.Version})");
            }

            if (_progress.IsSyncing)
            {
                return (SessionSyncStatus.Syncing, "Local changes queued to upload to Nomad Hub…");
            }

            return (SessionSyncStatus.Pending, _client.IsConnected
                ? "Local changes waiting to sync to Nomad Hub"
                : "Local changes (hub offline; will sync when reconnected)");
        }

        if (localStamp is null)
        {
            return (SessionSyncStatus.None, "");
        }

        return _progress.IsSyncing
            ? (SessionSyncStatus.Syncing, "Uploading to Nomad Hub…")
            : (SessionSyncStatus.Pending, _client.IsConnected
                ? "Not yet synced to Nomad Hub"
                : "Not yet synced (hub offline)");
    }

    public void Start()
    {
        _loop ??= Task.Run(LoopAsync);
        _renewals ??= Task.Run(RenewLoopAsync);
    }

    /// <summary>Something changed here (a turn ended, a rename): upload soon.</summary>
    public void Wake(bool push = true, bool pull = false)
    {
        if (push) _pushWanted = true;
        if (pull) _pullWanted = true;
        _wake.Release();
    }

    // ------------------------------------------------------------------ leases

    /// <summary>
    /// Takes a session's lease before this PC runs it. Null when the hub can't be reached (run anyway, as without a
    /// hub); otherwise the answer, which says who holds it when it isn't granted.
    /// </summary>
    public async Task<LeaseDto?> TakeLeaseAsync(string backend, string sessionId, CancellationToken ct = default)
    {
        try
        {
            var lease = await _client.TakeLeaseAsync(backend, sessionId, ct).ConfigureAwait(false);
            if (lease.Granted)
            {
                lock (_leaseLock)
                {
                    _leases.Add(new LeaseKey(backend, sessionId));
                }
            }

            return lease;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            return null;
        }
    }

    /// <summary>
    /// Hands back a session's lease after uploading its latest local files, always off the caller's thread.
    /// </summary>
    public Task ReleaseLeaseAsync(string backend, string sessionId)
    {
        lock (_leaseLock)
        {
            if (!_leases.Remove(new LeaseKey(backend, sessionId))) return Task.CompletedTask;
        }

        // Offload onto the thread pool: _work.WaitAsync completes synchronously when uncontended and would otherwise run disk I/O on the UI thread.
        return Task.Run(() => ReleaseLeaseCoreAsync(backend, sessionId));
    }

    /// <summary>
    /// Uploads the session's final local state under the work gate, then releases its lease on the hub.
    /// </summary>
    private async Task ReleaseLeaseCoreAsync(string backend, string sessionId)
    {
        try
        {
            await _work.WaitAsync(_stop.Token).ConfigureAwait(false);
            try
            {
                await PushOneAsync(backend, sessionId, _stop.Token).ConfigureAwait(false); // The final file first, then the lease.
            }
            finally
            {
                _work.Release();
            }

            await _client.ReleaseLeaseAsync(backend, sessionId).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or CommitRefusedException)
        {
            // The lease lapses by itself in two minutes.
        }
    }

    public bool Holds(string backend, string sessionId)
    {
        lock (_leaseLock)
        {
            return _leases.Contains(new LeaseKey(backend, sessionId));
        }
    }

    private async Task RenewLoopAsync()
    {
        using var timer = new PeriodicTimer(HubNames.LeaseRenewal);
        while (await timer.WaitForNextTickAsync(_stop.Token).ConfigureAwait(false))
        {
            List<LeaseKey> held;
            lock (_leaseLock)
            {
                held = [.. _leases];
            }

            if (!_client.IsConnected)
            {
                continue;
            }

            await RefreshRemoteHostsAsync(_stop.Token).ConfigureAwait(false); // Leases lapse with no change to pull.
            if (held.Count == 0)
            {
                continue;
            }

            try
            {
                foreach (var key in await _client.RenewLeasesAsync(held, _stop.Token).ConfigureAwait(false))
                {
                    lock (_leaseLock)
                    {
                        _leases.Remove(key);
                    }

                    LeaseLost?.Invoke(key);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !_stop.IsCancellationRequested)
            {
                // Offline: try again next time.
            }
        }
    }

    /// <summary>Asks the hub which sessions other PCs run now, and tells when that changed.</summary>
    private async Task RefreshRemoteHostsAsync(CancellationToken ct)
    {
        try
        {
            var hosts = (await _client.LeasesAsync(ct).ConfigureAwait(false))
                .GroupBy(l => l.SessionId)
                .ToDictionary(g => g.Key, g => g.First().HolderName ?? "another PC");
            if (hosts.Count != _remoteHosts.Count || hosts.Any(h => _remoteHosts.GetValueOrDefault(h.Key) != h.Value))
            {
                _remoteHosts = hosts;
                RemoteHostsChanged?.Invoke(hosts);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException
                                       || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            // Offline: try again next time.
        }
    }

    // ------------------------------------------------------------------ state and deletion

    public async Task SetStateAsync(string backend, string sessionId, string key, string? value)
    {
        if (key == HubNames.StateArchived)
        {
            var archived = !string.IsNullOrEmpty(value);
            lock (_state)
            {
                if (archived) _state.ArchivedIds.Add(sessionId);
                else _state.ArchivedIds.Remove(sessionId);
            }

            if (archived) Wake(push: true, pull: false);
        }

        try
        {
            await _client.SetStateAsync(backend, sessionId, key, value, DateTime.UtcNow, _stop.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            Status?.Invoke("Couldn't send a change to the hub: " + ex.Message);
        }
    }

    /// <summary>
    /// Deletes a session on the hub off the caller's thread, so every PC deletes it.
    /// </summary>
    public Task DeleteAsync(string backend, string sessionId) =>
        Task.Run(() => DeleteCoreAsync(backend, sessionId));

    /// <summary>
    /// Sends the deletion to the hub and checkpoints local sync state.
    /// </summary>
    private async Task DeleteCoreAsync(string backend, string sessionId)
    {
        var key = Key(backend, sessionId);
        var removedStub = false;
        try
        {
            await _client.DeleteSessionAsync(backend, sessionId, _stop.Token).ConfigureAwait(false);
            lock (_state)
            {
                _state.Sessions.Remove(key);
                removedStub = _state.Archived.Remove(key);
                _state.ArchivedIds.Remove(sessionId);
            }

            Save();
            if (removedStub) ArchivedStubsChanged?.Invoke();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            lock (_state)
            {
                _state.DeletedHere.Add(key); // Not listed again here, though the hub still has it.
                removedStub = _state.Archived.Remove(key);
                _state.ArchivedIds.Remove(sessionId);
            }

            Save();
            if (removedStub) ArchivedStubsChanged?.Invoke();

            Status?.Invoke("Couldn't delete the session on the hub: " + ex.Message);
        }
    }

    // ------------------------------------------------------------------ the loop

    private async Task LoopAsync()
    {
        var ct = _stop.Token;
        try
        {
            _me = (await _client.InfoAsync(ct).ConfigureAwait(false)).DeviceId;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Status?.Invoke("Hub unreachable: " + ex.Message);
        }

        _ = _client.ConnectAsync(ct);
        var scan = Stopwatch.StartNew();
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await StepAsync(ct).ConfigureAwait(false);
                _lastSyncedUtc = DateTime.UtcNow;
                ReportProgress(false, "Up to date");
                Status?.Invoke($"Synced {DateTime.Now:t}");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                ReportProgress(false, "Sync failed", error: ex.Message);
                Status?.Invoke("Sync failed: " + ex.Message);
            }

            var remaining = ScanInterval - scan.Elapsed;
            if (remaining > TimeSpan.Zero)
                await _wake.WaitAsync(remaining, ct).ConfigureAwait(false);

            // Every commit pings every PC, this one too: the pings a round gathered are one more round, not one each.
            while (_wake.Wait(0))
            {
            }

            if (scan.Elapsed >= ScanInterval)
            {
                scan.Restart();
                _pushWanted = _pullWanted = true;
            }
        }
    }

    /// <summary>
    /// Brings one session up to the hub's version: before this PC runs it (<paramref name="held"/>: the lease is already
    /// this PC's, so nobody else writes it meanwhile), or before it watches another PC run it. Returns the hub's version
    /// (null when the hub doesn't have the session).
    /// </summary>
    public Task<SessionDto?> PullOneAsync(string backend, string sessionId, CancellationToken ct = default, bool held = true) =>
        Task.Run(() => PullOneCoreAsync(backend, sessionId, ct, held, ignoreArchived: true));

    /// <summary>
    /// Clears the archived flag on the hub and downloads the session's files onto this PC immediately.
    /// </summary>
    public Task<SessionDto?> UnarchiveAndPullAsync(string backend, string sessionId, CancellationToken ct = default) =>
        Task.Run(async () =>
        {
            lock (_state)
            {
                _state.ArchivedIds.Remove(sessionId);
            }

            await _client.SetStateAsync(backend, sessionId, HubNames.StateArchived, null, DateTime.UtcNow, ct).ConfigureAwait(false);
            return await PullOneCoreAsync(backend, sessionId, ct, held: false, ignoreArchived: true).ConfigureAwait(false);
        });

    /// <summary>
    /// Downloads and applies one session under the work gate on a background thread.
    /// </summary>
    private async Task<SessionDto?> PullOneCoreAsync(string backend, string sessionId, CancellationToken ct, bool held, bool ignoreArchived)
    {
        if (await _client.SessionAsync(backend, sessionId, ct).ConfigureAwait(false) is not { } remote)
        {
            return null;
        }

        await _work.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (held)
            {
                lock (_leaseLock)
                {
                    _leases.Remove(new LeaseKey(backend, sessionId)); // ApplyAsync leaves alone what this PC holds.
                }
            }

            await ApplyAsync(remote, Fetch.Normal, ct, ignoreArchived: ignoreArchived).ConfigureAwait(false);
            Save();
        }
        finally
        {
            if (held)
            {
                lock (_leaseLock)
                {
                    _leases.Add(new LeaseKey(backend, sessionId));
                }
            }

            _work.Release();
        }

        return remote;
    }

    /// <summary>
    /// Fetches and uploads now (and once more if that turned up more to do), off the caller's thread.
    /// </summary>
    public Task SyncNowAsync(CancellationToken ct = default) =>
        Task.Run(() => SyncNowCoreAsync(ct));

    /// <summary>
    /// Runs an immediate pull/push cycle and updates progress reporting.
    /// </summary>
    private async Task SyncNowCoreAsync(CancellationToken ct)
    {
        try
        {
            _pullWanted = _pushWanted = true;
            await StepAsync(ct).ConfigureAwait(false);
            if (_pullWanted || _pushWanted)
            {
                await StepAsync(ct).ConfigureAwait(false);
            }

            _lastSyncedUtc = DateTime.UtcNow;
            ReportProgress(false, "Up to date");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            ReportProgress(false, "Sync cancelled");
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            ReportProgress(false, "Sync failed", error: ex.Message);
            throw;
        }
    }

    private async Task StepAsync(CancellationToken ct)
    {
        await _work.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_pushWanted && !_pullWanted) return;
            ReportProgress(true, "Checking hub…");
            if (_me == Guid.Empty)
            {
                _me = (await _client.InfoAsync(ct).ConfigureAwait(false)).DeviceId;
                Board.Refresh();
            }

            if (_pullWanted)
            {
                _pullWanted = false;
                await PullAsync(ct).ConfigureAwait(false);
            }

            if (_pushWanted)
            {
                _pushWanted = false;
                await PushAsync(ct).ConfigureAwait(false);
            }

            if (_pullWanted)
            {
                _pullWanted = false;
                await PullAsync(ct).ConfigureAwait(false);
            }

            await OffloadArchivedAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _activeSessionKey = null;
            _work.Release();
        }
    }

    private static string Key(string backend, string sessionId) => backend + "/" + sessionId;

    private SyncedSession? Known(string backend, string sessionId)
    {
        lock (_state)
        {
            return _state.Sessions.GetValueOrDefault(Key(backend, sessionId));
        }
    }

    private void Remember(string backend, string sessionId, SyncedSession synced)
    {
        lock (_state)
        {
            _state.Sessions[Key(backend, sessionId)] = synced;
        }
    }

    // ------------------------------------------------------------------ push

    private async Task PushAsync(CancellationToken ct)
    {
        var timer = Stopwatch.StartNew();
        var pending = new List<(ISessionFiles Backend, LocalSession Local, SyncedSession? Known)>();
        foreach (var backend in _backends.Values)
        {
            foreach (var local in backend.List(ct))
            {
                ct.ThrowIfCancellationRequested();
                var known = Known(backend.Backend, local.SessionId);
                if (known?.Stamp == local.Stamp || _isBusy(backend.Backend, local.SessionId))
                {
                    continue;
                }

                pending.Add((backend, local, known));
            }
        }

        Trace.WriteLine($"Hub scan {pending.Count} pending: {timer.ElapsedMilliseconds} ms");
        await PushManyAsync(pending, ct).ConfigureAwait(false);
    }

    private async Task PushOneAsync(string backend, string sessionId, CancellationToken ct)
    {
        if (!_backends.TryGetValue(backend, out var files) || files.Find(sessionId, ct) is not { } local) return;

        await PushAsync(files, local, Known(backend, sessionId), ct).ConfigureAwait(false);
        Save();
    }

    /// <summary>
    /// A session's payload ready to send: its files collected (released by <see cref="ISessionFiles.Release"/>) and hashed, and its
    /// usage records past the ones sent before (files only grow, so the order holds) with how many it has.
    /// </summary>
    private sealed record PreparedPush(ISessionFiles Backend, LocalSession Local, SyncedSession? Known, IReadOnlyList<PayloadFile> Payload,
        List<SessionFileDto> Files, List<UsageRecordDto> FreshUsage, int UsageSent)
    {
        /// <summary>
        /// The hub has these very files from this PC already: only the stamp moved.
        /// </summary>
        public bool Unchanged => Known is not null && SameFiles(Known.Files, Files);
    }

    /// <summary>
    /// Uploads and commits one session now (before its lease is given back).
    /// </summary>
    private async Task PushAsync(ISessionFiles backend, LocalSession local, SyncedSession? known, CancellationToken ct)
    {
        if (await PrepareAsync(backend, local, known, ct).ConfigureAwait(false) is not { } push) return;

        try
        {
            await PostUsageAsync(push.FreshUsage, ct).ConfigureAwait(false);
            if (RememberIfUnchanged(push)) return;

            await UploadAsync(push.Payload, push.Files, known?.Files ?? [], ct).ConfigureAwait(false);
            await CommitOneAsync(push, ct).ConfigureAwait(false);
        }
        finally
        {
            backend.Release(push.Payload);
        }
    }

    /// <summary>
    /// Collects and hashes a session's files and reads its new usage records; null when it has no files.
    /// </summary>
    private async Task<PreparedPush?> PrepareAsync(ISessionFiles backend, LocalSession local, SyncedSession? known, CancellationToken ct)
    {
        var payload = await backend.CollectAsync(local, ct).ConfigureAwait(false);
        try
        {
            if (payload.Count == 0)
            {
                backend.Release(payload);
                return null;
            }

            var files = new List<SessionFileDto>();
            foreach (var f in payload)
            {
                var (hash, length) = await HashAsync(f.FullPath, long.MaxValue, ct).ConfigureAwait(false);
                files.Add(new SessionFileDto(f.Path, hash, length));
            }

            var (fresh, usageSent) = UsageToSend(backend.Backend, local.SessionId, payload[0].FullPath, known?.UsageSent ?? 0);
            return new PreparedPush(backend, local, known, payload, files, fresh, usageSent);
        }
        catch
        {
            backend.Release(payload);
            throw;
        }
    }

    /// <summary>
    /// A session's usage records past the <paramref name="sent"/> sent before, and how many it has.
    /// </summary>
    private static (List<UsageRecordDto> Fresh, int Count) UsageToSend(string backend, string sessionId, string file, int sent)
    {
        IReadOnlyList<UsageRecordDto> records = backend switch
        {
            AgentBackends.ClaudeCode => UsageExtractor.Claude(sessionId, file),
            AgentBackends.Codex => UsageExtractor.Codex(sessionId, file),
            AgentBackends.OpenCode => UsageExtractor.OpenCode(sessionId, file),
            _ => [],
        };

        return ([.. records.Skip(sent > records.Count ? 0 : sent)], records.Count);
    }

    /// <summary>
    /// Sends usage records, <see cref="UsageBatchSize"/> to a request.
    /// </summary>
    private async Task PostUsageAsync(List<UsageRecordDto> records, CancellationToken ct)
    {
        for (var i = 0; i < records.Count; i += UsageBatchSize)
        {
            await _client.PostUsageAsync(records.GetRange(i, Math.Min(UsageBatchSize, records.Count - i)), ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Notes the new stamp of a session whose files the hub already has from this PC; returns whether it was one.
    /// </summary>
    private bool RememberIfUnchanged(PreparedPush push)
    {
        if (!push.Unchanged) return false;

        Remember(push.Backend.Backend, push.Local.SessionId, push.Known! with { Stamp = push.Local.Stamp, UsageSent = push.UsageSent });
        return true;
    }

    /// <summary>
    /// The commit that makes a session's next version on the hub from its prepared files.
    /// </summary>
    private static SessionCommit CommitFor(PreparedPush push)
    {
        var local = push.Local;
        var project = ProjectKeys.For(local.WorkingDirectory);
        return new SessionCommit(push.Known?.Version ?? 0, local.Title, local.WorkingDirectory, local.GitBranch, local.LastActivityUtc,
            project?.Key, project?.Name, push.Files);
    }

    /// <summary>
    /// Commits one session whose blobs are uploaded, and settles a refusal: a session deleted elsewhere is deleted here; one
    /// another PC hosts is left to it.
    /// </summary>
    private async Task CommitOneAsync(PreparedPush push, CancellationToken ct)
    {
        var (backend, local) = (push.Backend, push.Local);
        try
        {
            if (await CommitAsync(backend, local, CommitFor(push), push.Payload, push.UsageSent, ct).ConfigureAwait(false) is { } committed)
            {
                Remember(backend.Backend, local.SessionId, new SyncedSession(committed.Version, local.Stamp, push.Files, push.UsageSent));
            }
        }
        catch (CommitRefusedException refused) when (refused.Rejection.Reason == "deleted")
        {
            lock (_state)
            {
                _state.Sessions.Remove(Key(backend.Backend, local.SessionId));
            }

            SessionDeleted?.Invoke(backend.Backend, local.SessionId);
        }
        catch (CommitRefusedException refused) when (refused.Rejection.Reason == "leased")
        {
            // Another PC hosts it: its next upload wins; this copy is fetched over (or kept as a fork) then.
        }
    }

    /// <summary>
    /// Commits; when the hub has moved on, retries on top of its version if this copy only adds to it, leaves it to
    /// the next fetch if this copy is behind, and keeps a Claude Code copy that went its own way as a new session.
    /// </summary>
    private async Task<SessionDto?> CommitAsync(ISessionFiles backend, LocalSession local, SessionCommit commit, IReadOnlyList<PayloadFile> payload, int usageSent, CancellationToken ct)
    {
        try
        {
            return await _client.CommitAsync(backend.Backend, local.SessionId, commit, ct).ConfigureAwait(false);
        }
        catch (CommitRefusedException refused) when (refused.Rejection.Reason == "missing-blobs")
        {
            await UploadAsync(payload, commit.Files, [], ct).ConfigureAwait(false);
            return await _client.CommitAsync(backend.Backend, local.SessionId, commit, ct).ConfigureAwait(false);
        }
        catch (CommitRefusedException refused) when (refused.Rejection is { Reason: "version", Current: { } current })
        {
            if (backend.Opaque)
            {
                return await ResolveOpaqueAsync(backend, local, commit, current, usageSent, ct).ConfigureAwait(false);
            }

            var mine = commit.Files[0];
            var theirs = current.Files.FirstOrDefault(f => f.Path == mine.Path);
            if (theirs is null || (theirs.Length <= mine.Length && (await HashAsync(payload[0].FullPath, theirs.Length, ct).ConfigureAwait(false)).Hash == theirs.Hash))
            {
                return await _client.CommitAsync(backend.Backend, local.SessionId, commit with { BaseVersion = current.Version }, ct).ConfigureAwait(false);
            }

            if (await ApplyAsync(current, Fetch.IfBehind, ct).ConfigureAwait(false))
            {
                return null; // This copy was an earlier state of the hub's: brought up to date.
            }

            if (backend is ClaudeCodeFiles)
            {
                await ForkAndReplaceAsync(backend, local, current, payload[0].FullPath, mine.Hash, usageSent, ct).ConfigureAwait(false);
            }
            else
            {
                Status?.Invoke($"{local.Title} changed here and on another PC; this PC's copy wasn't uploaded.");
            }

            return null;
        }
    }

    /// <summary>
    /// The hub moved on while an <see cref="ISessionFiles.Opaque"/> copy changed here too. Copies of a database can't be told
    /// apart as earlier and later, so: the same files are the same state; the same database (the first file) with other side
    /// files (a rename, notes) goes on top of the hub's version; and anything else changed on both PCs, so this PC's copy is set
    /// aside, whole, and the hub's version used. Nothing is lost, and the PCs agree again.
    /// </summary>
    private async Task<SessionDto?> ResolveOpaqueAsync(ISessionFiles backend, LocalSession local, SessionCommit commit, SessionDto current, int usageSent, CancellationToken ct)
    {
        if (SameFiles(commit.Files, current.Files))
        {
            Remember(backend.Backend, local.SessionId, new SyncedSession(current.Version, local.Stamp, current.Files.ToList(), usageSent));
            return null;
        }

        var mine = commit.Files[0];
        var theirs = current.Files.FirstOrDefault(f => f.Path == mine.Path);
        var synced = Known(backend.Backend, local.SessionId)?.Files.FirstOrDefault(f => f.Path == mine.Path);

        // The same database: only side files differ. Changed here (a rename, notes) on top of the database this PC synced, they
        // go on top; with a database this PC never synced itself (a fetch that stopped half way), the hub's version is put
        // in place whole.
        if (theirs == mine)
        {
            // With no record of it (the sync state was reset), this PC's side files go on top as they always did.
            if (synced is null || synced == mine)
            {
                return await _client.CommitAsync(backend.Backend, local.SessionId, commit with { BaseVersion = current.Version }, ct).ConfigureAwait(false);
            }

            if (!_isBusy(backend.Backend, local.SessionId) && !Holds(backend.Backend, local.SessionId) && !backend.InUse(local.SessionId))
            {
                await ApplyAsync(current, Fetch.Replace, ct).ConfigureAwait(false);
            }

            return null;
        }

        // The hub's database is the one this PC last had: the other PC changed only side files, and this PC's newer chat goes on
        // top (its side files with it, which is said).
        if (synced is not null && theirs == synced)
        {
            var committed = await _client.CommitAsync(backend.Backend, local.SessionId, commit with { BaseVersion = current.Version }, ct).ConfigureAwait(false);
            Status?.Invoke($"{local.Title} was renamed or edited on another PC while it went on here: this PC's version is used, so that change needs making again.");
            return committed;
        }

        if (_isBusy(backend.Backend, local.SessionId) || Holds(backend.Backend, local.SessionId) || backend.InUse(local.SessionId))
        {
            return null; // Open here: sorted out once this PC lets it go.
        }

        // Only side files changed here (a rename, say), on top of a database the hub has moved past: nothing here is lost by
        // taking the hub's version, except that change, which is said.
        if (synced == mine)
        {
            if (await ApplyAsync(current, Fetch.Replace, ct).ConfigureAwait(false))
            {
                Status?.Invoke($"{local.Title} changed on another PC while it was renamed or edited here: the other PC's version is used, so the change made here needs making again.");
            }

            return null;
        }

        // Set aside once per version of the hub's: if putting that version in place fails, the next rounds only try that again.
        var key = Key(backend.Backend, local.SessionId);
        if (!_setAside.TryGetValue(key, out var earlier) || earlier.Version != current.Version || earlier.Stamp != local.Stamp)
        {
            if (await backend.SetAsideAsync(local.SessionId, ct).ConfigureAwait(false) is not { } folder)
            {
                Status?.Invoke($"{local.Title} changed here and on another PC; this PC's copy wasn't uploaded.");
                return null;
            }

            _setAside[key] = earlier = (current.Version, local.Stamp, folder);
        }

        var aside = earlier.Folder;

        Status?.Invoke(await ApplyAsync(current, Fetch.Replace, ct).ConfigureAwait(false)
            ? $"{local.Title} changed here and on another PC: the other PC's version is used now, and this PC's is kept in {aside}."
            : $"{local.Title} changed here and on another PC: this PC's copy is kept in {aside}, and the other PC's comes next time.");
        return null;
    }

    /// <summary>
    /// The copies <see cref="ResolveOpaqueAsync"/> set aside, by session: for which version of the hub's, this PC's copy as it was
    /// (its stamp), and where. Set aside again only when either has changed.
    /// </summary>
    private readonly Dictionary<string, (int Version, string Stamp, string Folder)> _setAside = new(StringComparer.Ordinal);

    /// <summary>
    /// A Claude Code copy that went its own way: kept as a new session, and the hub's version takes its place. Not while this PC
    /// is writing it or holds it, since nothing could replace it then; and forked once per content of this copy's transcript
    /// (<paramref name="transcriptHash"/>; the fork keeps just that, whichever version the hub has moved on to since, and whatever
    /// else of the copy a replace that stopped half way changed), so a failing replace is only tried again, not forked each round.
    /// </summary>
    private async Task ForkAndReplaceAsync(ISessionFiles backend, LocalSession local, SessionDto current, string transcript,
        string transcriptHash, int usageSent, CancellationToken ct)
    {
        if (_isBusy(backend.Backend, local.SessionId) || Holds(backend.Backend, local.SessionId) || backend.InUse(local.SessionId))
        {
            return; // Open here: sorted out once this PC lets it go.
        }

        var key = Key(backend.Backend, local.SessionId);
        if (_forked.GetValueOrDefault(key) != transcriptHash)
        {
            var fork = await ForkAsync(transcript, local, ct).ConfigureAwait(false);

            // Its first records are the original's, already counted.
            Remember(backend.Backend, fork, new SyncedSession(0, "", [], usageSent));
            _forked[key] = transcriptHash;
            _pushWanted = true;
        }

        if (await ApplyAsync(current, Fetch.Replace, ct).ConfigureAwait(false)) _forked.Remove(key);
    }

    /// <summary>
    /// The copies <see cref="ForkAndReplaceAsync"/> kept as a new session whose place the hub's version hasn't taken yet, by session:
    /// the hash of this PC's transcript as it was forked. Forked again only once that transcript has changed.
    /// </summary>
    private readonly Dictionary<string, string> _forked = new(StringComparer.Ordinal);

    /// <summary>A copy of a transcript under a new session id, titled "… (from &lt;this PC&gt;)".</summary>
    private static async Task<string> ForkAsync(string transcript, LocalSession local, CancellationToken ct)
    {
        var id = Guid.NewGuid().ToString();
        var target = Path.Combine(Path.GetDirectoryName(transcript)!, id + ".jsonl");
        var lines = await File.ReadAllLinesAsync(transcript, ct).ConfigureAwait(false);
        var old = $"\"sessionId\":\"{local.SessionId}\"";
        var replacement = $"\"sessionId\":\"{id}\"";
        await File.WriteAllLinesAsync(target, lines.Select(l => l.Replace(old, replacement, StringComparison.Ordinal)), ct).ConfigureAwait(false);
        SessionStore.AppendCustomTitle(target, id, $"{local.Title} (from {Environment.MachineName})");
        return id;
    }

    private static bool SameFiles(IReadOnlyList<SessionFileDto> a, IReadOnlyList<SessionFileDto> b) =>
        a.Count == b.Count && a.OrderBy(f => f.Path, StringComparer.Ordinal).SequenceEqual(b.OrderBy(f => f.Path, StringComparer.Ordinal));

    /// <summary>Uploads the files the hub lacks; a file that only grew since the last upload sends only its new bytes.</summary>
    private async Task UploadAsync(IReadOnlyList<PayloadFile> payload, IReadOnlyList<SessionFileDto> files, IReadOnlyList<SessionFileDto> previous, CancellationToken ct)
    {
        for (var i = 0; i < payload.Count; i++)
        {
            var file = files[i];
            if (previous.Any(p => p.Hash == file.Hash) || await _client.HasBlobAsync(file.Hash, ct).ConfigureAwait(false))
            {
                continue;
            }

            var before = previous.FirstOrDefault(p => p.Path == file.Path);
            await using var stream = new FileStream(payload[i].FullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (before is not null && before.Length < file.Length
                && (await HashAsync(payload[i].FullPath, before.Length, ct).ConfigureAwait(false)).Hash == before.Hash)
            {
                stream.Position = before.Length;
                try
                {
                    await _client.PutBlobAsync(file.Hash, new LimitedStream(stream, file.Length - before.Length), before.Hash, before.Length, ct).ConfigureAwait(false);
                    continue;
                }
                catch (HttpRequestException)
                {
                    stream.Position = 0; // The base blob is gone (swept): the whole file then.
                }
            }

            await _client.PutBlobAsync(file.Hash, new LimitedStream(stream, file.Length), null, 0, ct).ConfigureAwait(false);
        }
    }

    /// <summary>The SHA-256 and length of a file's first <paramref name="limit"/> bytes (all of it by default).</summary>
    private static async Task<(string Hash, long Length)> HashAsync(string path, long limit, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, useAsync: true);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long total = 0;
        while (total < limit)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, limit - total)), ct).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            sha.AppendData(buffer, 0, read);
            total += read;
        }

        return (Convert.ToHexStringLower(sha.GetHashAndReset()), total);
    }

    // ------------------------------------------------------------------ pull

    private async Task PullAsync(CancellationToken ct)
    {
        long since;
        lock (_state)
        {
            since = _state.Seq;
        }

        var timer = Stopwatch.StartNew();
        var changes = await _client.ChangesAsync(since, ct).ConfigureAwait(false);
        var unarchived = ApplyStates(changes.States);
        var stubsChanged = await ApplyManyAsync(changes.Sessions, ct).ConfigureAwait(false);
        var pulledUnarchived = await PullUnarchivedAsync(unarchived, changes.Sessions, ct).ConfigureAwait(false);
        Trace.WriteLine($"Hub pull {changes.Sessions.Count}: {timer.ElapsedMilliseconds} ms");

        lock (_state)
        {
            _state.Seq = changes.Seq;
        }

        await RetryFetchesAsync(ct).ConfigureAwait(false);
        await CatchUpNewBackendsAsync(since, ct).ConfigureAwait(false);

        _projects = null;
        Save();
        if (stubsChanged || pulledUnarchived) ArchivedStubsChanged?.Invoke();

        await RefreshRemoteHostsAsync(ct).ConfigureAwait(false); // A lease taken or given back is a change too.
    }

    /// <summary>
    /// Applies state changes before session downloads so archived sessions are skipped; returns sessions newly unarchived.
    /// </summary>
    private List<(string Backend, string SessionId)> ApplyStates(IReadOnlyList<SessionStateDto> states)
    {
        var unarchived = new List<(string Backend, string SessionId)>();
        foreach (var state in states)
        {
            if (state.Key == HubNames.StateArchived)
            {
                var on = !string.IsNullOrEmpty(state.Value);
                lock (_state)
                {
                    if (on) _state.ArchivedIds.Add(state.SessionId);
                    else _state.ArchivedIds.Remove(state.SessionId);
                }

                if (!on) unarchived.Add((state.Backend, state.SessionId));
            }

            StateChanged?.Invoke(state);
        }

        return unarchived;
    }

    /// <summary>
    /// Fetches sessions that were unarchived on another PC when they were not already included in the session changes batch.
    /// </summary>
    private async Task<bool> PullUnarchivedAsync(
        List<(string Backend, string SessionId)> unarchived, IReadOnlyList<SessionDto> alreadySeen, CancellationToken ct)
    {
        if (unarchived.Count == 0) return false;

        var seen = alreadySeen.Select(s => Key(s.Backend, s.SessionId)).ToHashSet(StringComparer.Ordinal);
        var fetchedAny = false;
        foreach (var (backend, sessionId) in unarchived.Distinct())
        {
            if (seen.Contains(Key(backend, sessionId)) || !_backends.TryGetValue(backend, out var files)) continue;
            if (files.StampOf(sessionId) is not null) continue;

            if (await _client.SessionAsync(backend, sessionId, ct).ConfigureAwait(false) is { Deleted: false } remote)
            {
                if (await ApplyAsync(remote, Fetch.Normal, ct, ignoreArchived: true).ConfigureAwait(false))
                {
                    fetchedAny = true;
                }
            }
        }

        return fetchedAny;
    }

    /// <summary>
    /// Removes local files for archived sessions whose exact local state is already confirmed on the hub,
    /// leaving a lightweight metadata stub so they remain visible under archived sessions.
    /// </summary>
    private async Task OffloadArchivedAsync(CancellationToken ct)
    {
        var offloaded = 0;
        foreach (var backend in _backends.Values)
        {
            foreach (var local in backend.List(ct))
            {
                ct.ThrowIfCancellationRequested();
                if (!IsSessionArchived(local.SessionId)) continue;
                if (_isBusy(backend.Backend, local.SessionId) || Holds(backend.Backend, local.SessionId)) continue;
                if (!CanOffload(backend.Backend, local.SessionId) || backend.InUse(local.SessionId)) continue;

                var known = Known(backend.Backend, local.SessionId);
                if (known is null || known.Version <= 0 || known.Stamp != local.Stamp) continue;

                if (!await backend.DeleteLocalAsync(local.SessionId, ct).ConfigureAwait(false)) continue;

                var key = Key(backend.Backend, local.SessionId);
                var stub = new HubArchivedSession(
                    backend.Backend,
                    local.SessionId,
                    local.Title,
                    local.WorkingDirectory,
                    local.WorkingDirectory,
                    local.GitBranch,
                    local.LastActivityUtc,
                    known.Files.Sum(f => f.Length),
                    known.Version);
                lock (_state)
                {
                    _state.Sessions.Remove(key);
                    _state.Archived[key] = stub;
                    _state.ArchivedIds.Add(local.SessionId);
                }

                SessionOffloaded?.Invoke(backend.Backend, local.SessionId);
                offloaded++;
            }
        }

        if (offloaded > 0)
        {
            Save();
            ArchivedStubsChanged?.Invoke();
        }
    }

    /// <summary>
    /// Whether a session is known to be archived on the hub or locally.
    /// </summary>
    private bool IsSessionArchived(string sessionId)
    {
        lock (_state)
        {
            if (_state.ArchivedIds.Contains(sessionId)) return true;
        }

        return IsArchived(sessionId);
    }

    private List<ProjectDto>? _projects;

    /// <summary>When each failed fetch is next tried, and how many times it failed.</summary>
    private readonly Dictionary<string, (DateTime Next, int Failures)> _retryAt = new(StringComparer.Ordinal);

    /// <summary>
    /// Asks for a session again on later rounds: every round while it is only open here (that costs no download), and after a
    /// failed fetch the next round, then 2 minutes doubling to an hour between tries.
    /// </summary>
    private void NoteRetry(string key, bool failed)
    {
        lock (_state)
        {
            if (!_state.Retry.Contains(key))
            {
                _state.Retry.Add(key);
            }
        }

        if (!failed)
        {
            return;
        }

        var failures = _retryAt.TryGetValue(key, out var earlier) ? earlier.Failures + 1 : 1;
        var wait = failures == 1 ? TimeSpan.Zero : TimeSpan.FromMinutes(Math.Min(60, 2 << Math.Min(failures - 2, 5)));
        _retryAt[key] = (DateTime.UtcNow + wait, failures);
    }

    /// <summary>Asks again for the sessions whose fetch failed (open here, say), until each lands or no longer needs to.</summary>
    private async Task RetryFetchesAsync(CancellationToken ct)
    {
        List<string> retry;
        lock (_state)
        {
            retry = [.. _state.Retry];
        }

        foreach (var key in retry)
        {
            if (_retryAt.TryGetValue(key, out var at) && at.Next > DateTime.UtcNow)
            {
                continue;
            }

            var slash = key.IndexOf('/');
            var (backend, sessionId) = (key[..slash], key[(slash + 1)..]);
            var remote = _backends.ContainsKey(backend) ? await _client.SessionAsync(backend, sessionId, ct).ConfigureAwait(false) : null;
            if (remote is null || remote.Deleted || Known(backend, sessionId)?.Version >= remote.Version)
            {
                lock (_state)
                {
                    _state.Retry.Remove(key);
                }

                _retryAt.Remove(key);

                continue;
            }

            await ApplyAsync(remote, Fetch.Normal, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The change feed passes each session once, so a backend this PC didn't sync before (a newer Nomad, say) would never get
    /// the sessions that went by: they are fetched from the start of the feed, once.
    /// </summary>
    private async Task CatchUpNewBackendsAsync(long since, CancellationToken ct)
    {
        List<string> fresh;
        lock (_state)
        {
            _state.Backends ??= [.. SyncStateFile.FirstBackends.Where(_backends.ContainsKey)];
            fresh = [.. _backends.Keys.Where(b => !_state.Backends.Contains(b))];
        }

        if (fresh.Count == 0)
        {
            return;
        }

        // On a first sync the feed already started at the beginning.
        if (since > 0)
        {
            var all = await _client.ChangesAsync(0, ct).ConfigureAwait(false);
            await ApplyManyAsync([.. all.Sessions.Where(r => fresh.Contains(r.Backend))], ct).ConfigureAwait(false);
        }

        lock (_state)
        {
            _state.Backends.AddRange(fresh);
        }
    }

    /// <summary>
    /// Raises <see cref="SessionPulled"/> again for the sessions of <paramref name="backend"/> this PC fetched before but doesn't
    /// list (Nomad closed before it could note one, say), so the app lists them. Only for backends listed from Nomad's own
    /// settings (Antigravity).
    /// </summary>
    public Task AnnounceUnlistedAsync(string backend, IReadOnlyCollection<string> listed, CancellationToken ct = default)
    {
        if (!_backends.TryGetValue(backend, out var files)) return Task.CompletedTask;

        return Task.Run(() => AnnounceUnlistedUnderGateAsync(backend, files, listed, ct));
    }

    /// <summary>
    /// Acquires the sync work gate off the caller's thread before announcing unlisted sessions.
    /// </summary>
    private async Task AnnounceUnlistedUnderGateAsync(string backend, ISessionFiles files, IReadOnlyCollection<string> listed, CancellationToken ct)
    {
        await _work.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await AnnounceUnlistedCoreAsync(backend, files, listed, ct).ConfigureAwait(false);
        }
        finally
        {
            _work.Release();
        }
    }

    private async Task AnnounceUnlistedCoreAsync(string backend, ISessionFiles files, IReadOnlyCollection<string> listed, CancellationToken ct)
    {
        List<string> known;
        lock (_state)
        {
            known = [.. _state.Sessions.Keys.Where(k => k.StartsWith(backend + "/", StringComparison.Ordinal) && !_state.DeletedHere.Contains(k))
                .Select(k => k[(backend.Length + 1)..])];
        }

        foreach (var sessionId in known.Where(id => !listed.Contains(id) && files.MainFile(id) is not null))
        {
            try
            {
                if (await _client.SessionAsync(backend, sessionId, ct).ConfigureAwait(false) is { Deleted: false } remote)
                {
                    _projects ??= await _client.ProjectsAsync(ct).ConfigureAwait(false);
                    var folder = await FolderForAsync(remote, _projects, ct).ConfigureAwait(false);
                    SessionPulled?.Invoke(new PulledSession(backend, sessionId, folder, remote.WorkingDirectory, true, remote.Title, remote.LastActivityUtc));
                }
            }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                return; // The hub is away or slow, say: tried again when the app next starts syncing.
            }
        }
    }

    /// <summary>
    /// Brings one session from the hub to this PC, unless this PC is writing it (mid-turn, or holding its lease) or it
    /// changed here since the last sync (the upload sorts that out). Returns whether it was written. Its blobs come from
    /// <paramref name="prefetched"/> when they are there.
    /// </summary>
    private async Task<bool> ApplyAsync(SessionDto remote, Fetch mode, CancellationToken ct, BlobCache? prefetched = null, bool ignoreArchived = false)
    {
        if (!_backends.TryGetValue(remote.Backend, out var backend)) return false;

        if (remote.Deleted)
        {
            ForgetDeleted(remote, backend);
            return false;
        }

        if (mode == Fetch.Normal && !ignoreArchived && IsSessionArchived(remote.SessionId))
        {
            if (remote.Version > 0 && backend.StampOf(remote.SessionId) is null)
            {
                await RecordArchivedStubAsync(remote, ct).ConfigureAwait(false);
            }

            return false;
        }

        switch (Check(remote, mode, ignoreArchived))
        {
            case Verdict.Skip:
                return false;

            // Open here: nothing can replace it now, so nothing is downloaded either; it is asked for again later.
            case Verdict.InUse:
                NoteRetry(Key(remote.Backend, remote.SessionId), failed: false);
                return false;

            // A copy here the hub never had from this PC can't be compared by its first bytes: the upload compares the whole
            // copies, and sets this one aside if they differ.
            case Verdict.LeaveToUpload:
                if (mode == Fetch.Normal) _pushWanted = true;

                return false;
        }

        return await FetchAsync(remote, mode, backend, prefetched, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Stores lightweight metadata for an archived remote session without downloading its files.
    /// </summary>
    private async Task RecordArchivedStubAsync(SessionDto remote, CancellationToken ct)
    {
        _projects ??= await _client.ProjectsAsync(ct).ConfigureAwait(false);
        var project = remote.ProjectId is { } id ? _projects.FirstOrDefault(p => p.Id == id) : null;
        var localFolder = project?.LocalPath is { } mapped && Directory.Exists(mapped) ? mapped : remote.WorkingDirectory;
        var stub = new HubArchivedSession(
            remote.Backend,
            remote.SessionId,
            remote.Title,
            remote.WorkingDirectory,
            localFolder,
            remote.GitBranch,
            remote.LastActivityUtc,
            remote.Size,
            remote.Version);
        lock (_state)
        {
            _state.Archived[Key(remote.Backend, remote.SessionId)] = stub;
        }
    }

    /// <summary>
    /// What a fetch of a session should do, from what is here: nothing (<see cref="Verdict.Skip"/>), wait while it is open here,
    /// leave it to the upload, or download it. Changes nothing, so a batch can ask it before prefetching.
    /// </summary>
    private Verdict Check(SessionDto remote, Fetch mode, bool ignoreArchived = false)
    {
        if (remote.Deleted || !_backends.TryGetValue(remote.Backend, out var backend)) return Verdict.Skip;

        if (mode == Fetch.Normal && !ignoreArchived && IsSessionArchived(remote.SessionId)) return Verdict.Skip;

        var known = Known(remote.Backend, remote.SessionId);
        if (remote.Version == 0 || known?.Version >= remote.Version || _isBusy(remote.Backend, remote.SessionId)
            || Holds(remote.Backend, remote.SessionId))
        {
            return Verdict.Skip;
        }

        // Changed here since the last sync too: the upload sorts it out (adds to it, or forks).
        var stamp = backend.StampOf(remote.SessionId);
        if (mode == Fetch.Normal && stamp is not null && known is not null && stamp != known.Stamp) return Verdict.LeaveToUpload;

        if (backend.InUse(remote.SessionId)) return Verdict.InUse;

        var neverFromHere = mode == Fetch.IfBehind || (mode == Fetch.Normal && known is null);
        return backend.Opaque && stamp is not null && neverFromHere ? Verdict.LeaveToUpload : Verdict.Fetch;
    }

    /// <summary>
    /// Forgets a session deleted on another PC, and says so when this PC had it.
    /// </summary>
    private void ForgetDeleted(SessionDto remote, ISessionFiles backend)
    {
        var key = Key(remote.Backend, remote.SessionId);
        var removedStub = false;
        lock (_state)
        {
            removedStub = _state.Archived.Remove(key);
            _state.ArchivedIds.Remove(remote.SessionId);
        }

        if (removedStub) ArchivedStubsChanged?.Invoke();

        if (Known(remote.Backend, remote.SessionId) is null && backend.StampOf(remote.SessionId) is null && !removedStub) return;

        lock (_state)
        {
            _state.Sessions.Remove(key);
        }

        SessionDeleted?.Invoke(remote.Backend, remote.SessionId);
    }

    /// <summary>
    /// Downloads a session's files and puts it in place; see <see cref="ApplyAsync"/>.
    /// </summary>
    private async Task<bool> FetchAsync(SessionDto remote, Fetch mode, ISessionFiles backend, BlobCache? prefetched, CancellationToken ct)
    {
        var known = Known(remote.Backend, remote.SessionId);
        var stamp = backend.StampOf(remote.SessionId);
        _projects ??= await _client.ProjectsAsync(ct).ConfigureAwait(false);
        var folder = await FolderForAsync(remote, _projects, ct).ConfigureAwait(false);
        using var downloads = new BlobCache();
        try
        {
            var files = await DownloadAsync(remote, prefetched, downloads, ct).ConfigureAwait(false);

            // A copy here the hub never had from this PC (from before the hub, say) is replaced only if it is the
            // hub's version or an earlier state of it; otherwise the upload adds to the hub's or keeps it as a fork.
            var neverFromHere = mode == Fetch.IfBehind || (mode == Fetch.Normal && known is null);
            if (!backend.Opaque && neverFromHere && await IsAheadHereAsync(remote, backend, files, ct).ConfigureAwait(false))
            {
                if (mode == Fetch.Normal) _pushWanted = true;

                return false;
            }

            var newStamp = await backend.WriteAsync(remote, files, folder, ct).ConfigureAwait(false);
            NoteFetched(remote, known, newStamp);
            SessionPulled?.Invoke(new PulledSession(remote.Backend, remote.SessionId, folder, remote.WorkingDirectory, stamp is null, remote.Title,
                remote.LastActivityUtc));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or HttpRequestException or InvalidDataException)
        {
            NoteFetchFailed(remote, ex);
            return false;
        }
    }

    /// <summary>
    /// A session's files by path: the prefetched ones where there, the others downloaded one by one into <paramref name="downloads"/>.
    /// </summary>
    private async Task<Dictionary<string, string>> DownloadAsync(SessionDto remote, BlobCache? prefetched, BlobCache downloads, CancellationToken ct)
    {
        var files = new Dictionary<string, string>();
        foreach (var file in remote.Files)
        {
            // Two files of a session can be the same blob (empty ones, say): downloaded once.
            if ((prefetched?.PathOf(file.Hash) ?? downloads.PathOf(file.Hash)) is not { } path)
            {
                await using var source = await _client.GetBlobAsync(file.Hash, ct).ConfigureAwait(false);
                path = await downloads.AddAsync(file.Hash, source, ct).ConfigureAwait(false);
            }

            files[file.Path] = path;
        }

        return files;
    }

    /// <summary>
    /// Whether the copy here holds more than the hub's version, or something else: neither it nor an earlier state of it.
    /// </summary>
    private static async Task<bool> IsAheadHereAsync(SessionDto remote, ISessionFiles backend, Dictionary<string, string> files, CancellationToken ct)
    {
        if (backend.MainFile(remote.SessionId) is not { } main || remote.Files.Count == 0) return false;
        if (!files.TryGetValue(remote.Files[0].Path, out var fetched)) return false;

        var here = await HashAsync(main, long.MaxValue, ct).ConfigureAwait(false);
        return here.Length > remote.Files[0].Length || (await HashAsync(fetched, here.Length, ct).ConfigureAwait(false)).Hash != here.Hash;
    }

    /// <summary>
    /// Notes a session fetched: the version this PC has now, and nothing left to ask for again.
    /// </summary>
    private void NoteFetched(SessionDto remote, SyncedSession? known, string? newStamp)
    {
        var key = Key(remote.Backend, remote.SessionId);
        Remember(remote.Backend, remote.SessionId, new SyncedSession(remote.Version, newStamp ?? "", remote.Files.ToList(), known?.UsageSent ?? 0));
        var removedStub = false;
        lock (_state)
        {
            _state.Retry.Remove(key);
            _state.DeletedHere.Remove(key); // Back from another PC: listed again.
            removedStub = _state.Archived.Remove(key);
        }

        _retryAt.Remove(key);
        if (removedStub) ArchivedStubsChanged?.Invoke();
    }

    /// <summary>
    /// The change feed has passed it: it is asked for again on later rounds until it lands, unless it can never land.
    /// </summary>
    private void NoteFetchFailed(SessionDto remote, Exception ex)
    {
        var key = Key(remote.Backend, remote.SessionId);
        if (ex is InvalidDataException)
        {
            lock (_state)
            {
                _state.Retry.Remove(key);
            }

            _retryAt.Remove(key);
        }
        else
        {
            NoteRetry(key, failed: true);
        }

        Status?.Invoke($"Couldn't fetch {remote.Title}: {ex.Message}");
    }

    /// <summary>
    /// This PC's folder for a session: its project's folder here, else the session's own folder if it exists here
    /// (then remembered for the project), else the session's own folder as it is.
    /// </summary>
    private async Task<string> FolderForAsync(SessionDto remote, List<ProjectDto> projects, CancellationToken ct)
    {
        var project = remote.ProjectId is { } id ? projects.FirstOrDefault(p => p.Id == id) : null;
        if (project?.LocalPath is { } mapped && Directory.Exists(mapped))
        {
            return mapped;
        }

        var own = remote.WorkingDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (project is not null && Directory.Exists(own) && ProjectKeys.For(own)?.Key == project.Key)
        {
            await _client.SetProjectFolderAsync(project.Id, own, ct).ConfigureAwait(false);
            projects[projects.IndexOf(project)] = project with { LocalPath = own };
        }

        return own;
    }

    /// <summary>
    /// The user chose <paramref name="folder"/> as this PC's copy of a project: the hub notes it, so chats synced from the
    /// project's folder on other PCs land there. Nothing for a folder of no known project.
    /// </summary>
    public async Task SetProjectFolderAsync(string folder, CancellationToken ct = default)
    {
        if (ProjectKeys.For(folder)?.Key is not { } key) return;

        var projects = await _client.ProjectsAsync(ct).ConfigureAwait(false);
        if (projects.FirstOrDefault(p => p.Key == key) is not { } project || project.LocalPath == folder) return;

        await _client.SetProjectFolderAsync(project.Id, folder, ct).ConfigureAwait(false);
        _projects = null;
    }

    // ------------------------------------------------------------------ state file

    private static SyncStateFile Load(string path, Uri hub)
    {
        try
        {
            if (File.Exists(path))
            {
                using var stream = File.OpenRead(path);
                var state = JsonSerializer.Deserialize(stream, HubSyncJson.Default.SyncStateFile);
                if (state is not null && state.Hub == hub.ToString())
                {
                    return state;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
        }

        return new SyncStateFile { Hub = hub.ToString() };
    }

    private void Save()
    {
        try
        {
            var timer = Stopwatch.StartNew();
            string json;
            lock (_state)
            {
                json = JsonSerializer.Serialize(_state, HubSyncJson.Default.SyncStateFile);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(_statePath)!);
            var temp = _statePath + ".tmp";
            File.WriteAllText(temp, json, Encoding.UTF8);
            File.Move(temp, _statePath, overwrite: true);
            Trace.WriteLine($"Hub checkpoint: {timer.ElapsedMilliseconds} ms");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        Board.Dispose();
        await _stop.CancelAsync().ConfigureAwait(false);
        foreach (var task in new[] { _loop, _renewals })
        {
            if (task is not null)
            {
                try
                {
                    await task.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            }
        }

        Save();
        await _client.DisposeAsync().ConfigureAwait(false);
    }

}

/// <summary>What this PC last synced of a session: the hub version, its files then, and the local stamp then.</summary>
public sealed record SyncedSession(int Version, string Stamp, List<SessionFileDto> Files, int UsageSent = 0);

/// <summary>
/// Lightweight metadata of an archived session kept on the hub without its files on this PC.
/// </summary>
public sealed record HubArchivedSession(
    string Backend,
    string SessionId,
    string Title,
    string? WorkingDirectory,
    string? LocalFolder,
    string? GitBranch,
    DateTime LastActivityUtc,
    long Size,
    int Version);

public sealed class SyncStateFile
{
    /// <summary>The backends a state file from before <see cref="Backends"/> was kept had synced.</summary>
    public static readonly string[] FirstBackends = ["claude-code", "codex", "opencode"];

    public string Hub { get; set; } = "";
    public long Seq { get; set; }
    public Dictionary<string, SyncedSession> Sessions { get; set; } = [];

    /// <summary>
    /// Archived sessions kept on the hub without local files on this PC, keyed by <c>backend/sessionId</c>.
    /// </summary>
    public Dictionary<string, HubArchivedSession> Archived { get; set; } = [];

    /// <summary>
    /// Session ids known to be archived on the hub, so pulls skip downloading them before settings catch up.
    /// </summary>
    public HashSet<string> ArchivedIds { get; set; } = [];

    /// <summary>Sessions ("backend/id") whose fetch failed, asked for again on every round until they land.</summary>
    public List<string> Retry { get; set; } = [];

    /// <summary>The backends this PC has synced from the start of the change feed; null in a state file from before.</summary>
    public List<string>? Backends { get; set; }

    /// <summary>Sessions ("backend/id") deleted here while the hub couldn't be told: never listed here again.</summary>
    public HashSet<string> DeletedHere { get; set; } = [];
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(SyncStateFile))]
[JsonSerializable(typeof(HubArchivedSession))]
internal sealed partial class HubSyncJson : JsonSerializerContext;

/// <summary>
/// What a fetch does with a session, by <see cref="HubSync"/>'s check of the copy here.
/// </summary>
internal enum Verdict
{
    /// <summary>
    /// Nothing: this PC has that version or is writing it.
    /// </summary>
    Skip,

    /// <summary>
    /// A process has its files open here: asked for again later.
    /// </summary>
    InUse,

    /// <summary>
    /// A local edit or an opaque copy that needs comparison during upload.
    /// </summary>
    LeaveToUpload,

    /// <summary>
    /// Download it.
    /// </summary>
    Fetch,
}

/// <summary>How a fetch treats the copy already here.</summary>
internal enum Fetch
{
    /// <summary>The change feed: leaves a copy changed here, or one ahead of the hub's, to the upload.</summary>
    Normal,

    /// <summary>The upload found the hub moved on: replaces this copy only if it is an earlier state of the hub's.</summary>
    IfBehind,

    /// <summary>This copy was kept as a fork: the hub's version takes its place.</summary>
    Replace,
}
