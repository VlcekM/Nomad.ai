using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace Nomad.Core.Runtime.Daemon;

/// <summary>
/// Client-side <see cref="ISessionHost"/> backed by a local <c>Nomad.Daemon</c> process over a
/// named pipe. Normal window close calls <see cref="DetachAsync"/> to leave active sessions running
/// in the daemon; <see cref="ShutdownAllAsync"/> stops the daemon and all sessions.
/// </summary>
public sealed class DaemonSessionHost : ISessionHost
{
    #region Connection

    /// <summary>
    /// The name of the daemon's named pipe.
    /// </summary>
    private readonly string _pipeName;

    /// <summary>
    /// Starts the daemon when no one is listening; returns whether it was launched. Null never starts one.
    /// </summary>
    private readonly Func<bool>? _autoStarter;

    /// <summary>
    /// Requests sent and not yet answered, by request id.
    /// </summary>
    private readonly ConcurrentDictionary<long, TaskCompletionSource<DaemonResponse>> _pending = new();

    /// <summary>
    /// Serializes connecting, so concurrent callers share one pipe.
    /// </summary>
    private readonly SemaphoreSlim _connectGate = new(1, 1);

    /// <summary>
    /// Serializes writes to the pipe, and the swap of the pipe and writer fields.
    /// </summary>
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    /// <summary>
    /// The connected pipe; null when not connected.
    /// </summary>
    private NamedPipeClientStream? _pipe;

    /// <summary>
    /// The writer over <see cref="_pipe"/>; null when not connected.
    /// </summary>
    private StreamWriter? _writer;

    /// <summary>
    /// Cancels the read loop of the current pipe.
    /// </summary>
    private CancellationTokenSource? _readCts;

    /// <summary>
    /// The read loop of the current pipe.
    /// </summary>
    private Task? _readLoop;

    /// <summary>
    /// The id of the last request sent.
    /// </summary>
    private long _nextId;

    /// <summary>
    /// Whether <see cref="DisposeAsync"/> has run.
    /// </summary>
    private bool _disposed;

    /// <summary>
    /// Whether the pipe is being closed on purpose (detach or shutdown), so its loss is not reported to the runtimes.
    /// </summary>
    private volatile bool _expectedClose;

    /// <summary>
    /// A host that connects to the daemon listening on <paramref name="pipeName"/>, starting it with <paramref name="autoStarter"/> if given.
    /// </summary>
    public DaemonSessionHost(string pipeName, Func<bool>? autoStarter = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);

        _pipeName = pipeName;
        _autoStarter = autoStarter;
    }

    /// <summary>
    /// What the daemon said about itself in the handshake; null until connected.
    /// </summary>
    public DaemonHelloPayload? ServerInfo { get; private set; }

    /// <summary>
    /// Connects to the daemon (auto-starting it if configured) and verifies protocol compatibility.
    /// </summary>
    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        if (_pipe is { IsConnected: true }) return;

        await _connectGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_pipe is { IsConnected: true }) return;

            await ClosePipeAsync().ConfigureAwait(false);

            var pipe = await ConnectPipeWithAutoStartAsync(cancellationToken).ConfigureAwait(false);
            StartReading(pipe);
            await HandshakeAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _connectGate.Release();
        }
    }

    /// <summary>
    /// Sends a request, connecting first, and returns the daemon's answer. A pipe that broke in between is reconnected once.
    /// </summary>
    internal async Task<DaemonResponse> SendAsync(DaemonRequest request, CancellationToken cancellationToken)
    {
        await ConnectAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await SendCoreAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (IOException) when (!_disposed && !_expectedClose)
        {
            // Pipe broke between ConnectAsync and WriteLineAsync (for example, daemon restarted);
            // drop the dead pipe, reconnect once, and retry.
            await ClosePipeAsync().ConfigureAwait(false);
            await ConnectAsync(cancellationToken).ConfigureAwait(false);
            return await SendCoreAsync(request, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Adopts a freshly connected pipe: wraps it in a writer and starts the loop that reads the daemon's frames.
    /// </summary>
    private void StartReading(NamedPipeClientStream pipe)
    {
        var writer = new StreamWriter(pipe, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), bufferSize: 16_384, leaveOpen: true)
        {
            AutoFlush = true,
            NewLine = "\n",
        };

        var cts = new CancellationTokenSource();
        _expectedClose = false;
        _pipe = pipe;
        _writer = writer;
        _readCts = cts;
        _readLoop = Task.Run(() => ReadLoopAsync(pipe, cts.Token), CancellationToken.None);
    }

    /// <summary>
    /// Exchanges the hello with the daemon and keeps <see cref="ServerInfo"/>; closes the pipe and throws when the daemon is incompatible.
    /// </summary>
    private async Task HandshakeAsync(CancellationToken cancellationToken)
    {
        try
        {
            var hello = await SendCoreAsync(new DaemonRequest { Method = "hello" }, cancellationToken).ConfigureAwait(false);
            if (hello.Hello is not { } info)
            {
                await ClosePipeAsync().ConfigureAwait(false);
                throw new InvalidOperationException("Nomad.Daemon did not return a handshake response.");
            }

            if (info.ProtocolVersion != DaemonProtocol.ProtocolVersion)
            {
                await ClosePipeAsync().ConfigureAwait(false);
                throw new InvalidOperationException(
                    $"Nomad.Daemon protocol version {info.ProtocolVersion} does not match expected version {DaemonProtocol.ProtocolVersion}. " +
                    "Restart the daemon to update it.");
            }

            ServerInfo = info;
        }
        catch
        {
            await ClosePipeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Sends one request and waits for its response; throws when the daemon answers with an error.
    /// </summary>
    private async Task<DaemonResponse> SendCoreAsync(DaemonRequest request, CancellationToken cancellationToken)
    {
        var id = Interlocked.Increment(ref _nextId);
        var stamped = request with { Id = id };
        var tcs = new TaskCompletionSource<DaemonResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;

        using var reg = cancellationToken.Register(() => CancelPending(id, cancellationToken));

        try
        {
            var json = JsonSerializer.Serialize(stamped, DaemonJsonContext.Default.DaemonRequest);
            await WriteLineAsync(json, cancellationToken).ConfigureAwait(false);

            var response = await tcs.Task.ConfigureAwait(false);
            if (!response.Ok)
            {
                throw new InvalidOperationException(response.Error ?? $"Daemon request '{request.Method}' failed.");
            }

            return response;
        }
        catch
        {
            _pending.TryRemove(id, out _);
            throw;
        }
    }

    /// <summary>
    /// Cancels the waiting request with this id, if it is still pending.
    /// </summary>
    private void CancelPending(long id, CancellationToken cancellationToken)
    {
        if (_pending.TryRemove(id, out var pending))
        {
            pending.TrySetCanceled(cancellationToken);
        }
    }

    /// <summary>
    /// Writes one line to the pipe under the write gate; throws <see cref="IOException"/> when not connected.
    /// </summary>
    private async Task WriteLineAsync(string json, CancellationToken cancellationToken)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_writer is null || _pipe is not { IsConnected: true })
            {
                throw new IOException("Not connected to Nomad.Daemon.");
            }

            await _writer.WriteLineAsync(json).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <summary>
    /// Connects to the daemon's pipe; when none is listening, starts the daemon (if configured) and retries for a few seconds.
    /// </summary>
    private async Task<NamedPipeClientStream> ConnectPipeWithAutoStartAsync(CancellationToken ct)
    {
        var pipe = await TryConnectOnceAsync(timeoutMs: 300, ct).ConfigureAwait(false);
        if (pipe is not null) return pipe;

        if (_autoStarter is null || !_autoStarter())
        {
            throw new IOException($"Could not connect to Nomad.Daemon on pipe '{_pipeName}'.");
        }

        var deadline = DateTime.UtcNow.AddSeconds(8);
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            pipe = await TryConnectOnceAsync(timeoutMs: 250, ct).ConfigureAwait(false);
            if (pipe is not null) return pipe;

            await Task.Delay(100, ct).ConfigureAwait(false);
        }

        throw new TimeoutException($"Nomad.Daemon did not start listening on pipe '{_pipeName}' in time.");
    }

    /// <summary>
    /// One attempt to connect to the pipe; null when nobody answered within <paramref name="timeoutMs"/>.
    /// </summary>
    private async Task<NamedPipeClientStream?> TryConnectOnceAsync(int timeoutMs, CancellationToken ct)
    {
        var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await pipe.ConnectAsync(timeoutMs, ct).ConfigureAwait(false);
            return pipe;
        }
        catch (TimeoutException)
        {
            pipe.Dispose();
            return null;
        }
        catch (IOException)
        {
            pipe.Dispose();
            return null;
        }
        catch
        {
            pipe.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Stops the read loop, disposes the writer and pipe, and waits briefly for the loop to end.
    /// </summary>
    private async Task ClosePipeAsync()
    {
        await CancelReadingAsync().ConfigureAwait(false);
        await DisposeWriterAndPipeAsync().ConfigureAwait(false);
        await WaitForReadLoopAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Cancels and releases the read loop's cancellation source.
    /// </summary>
    private async Task CancelReadingAsync()
    {
        if (_readCts is not { } cts) return;

        _readCts = null;
        await cts.CancelAsync().ConfigureAwait(false);
        cts.Dispose();
    }

    /// <summary>
    /// Clears the writer and pipe fields under the write gate and disposes them.
    /// </summary>
    private async Task DisposeWriterAndPipeAsync()
    {
        await _writeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var writer = _writer;
            var pipe = _pipe;
            _writer = null;
            _pipe = null;

            DisposeIgnoringClosed(writer);
            DisposeIgnoringClosed(pipe);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <summary>
    /// Gives the read loop up to a second to end after the pipe is closed.
    /// </summary>
    private async Task WaitForReadLoopAsync()
    {
        if (_readLoop is not { } loop) return;

        _readLoop = null;
        try
        {
            await loop.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }

    /// <summary>
    /// Disposes a writer or pipe, ignoring the errors a pipe that is already closed throws.
    /// </summary>
    private static void DisposeIgnoringClosed(IDisposable? resource)
    {
        try
        {
            resource?.Dispose();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
        }
    }

    #endregion

    #region Frames from the daemon

    /// <summary>
    /// Raised whenever the daemon pushes an updated Hub state snapshot.
    /// </summary>
    public event Action<DaemonHubState, string?>? HubStateChanged;

    /// <summary>
    /// Raised when a daemon-hosted chat calls <c>notify</c>.
    /// </summary>
    public event Action<DaemonNotifyPayload>? NotifyRequested;

    /// <summary>
    /// Raised when a daemon-hosted chat calls <c>send_file</c>.
    /// </summary>
    public event Action<DaemonShowFilePayload>? ShowFileRequested;

    /// <summary>
    /// Raised when any daemon-hosted session starts, receives a prompt, finishes a turn, or exits.
    /// </summary>
    public event Action<DaemonSessionActivityPayload>? SessionActivityReceived;

    /// <summary>
    /// Reads the daemon's frames from <paramref name="pipe"/> until it closes, then cleans up after the lost connection.
    /// </summary>
    private async Task ReadLoopAsync(NamedPipeClientStream pipe, CancellationToken ct)
    {
        try
        {
            using var reader = new StreamReader(pipe, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 16_384, leaveOpen: true);
            while (!ct.IsCancellationRequested && pipe.IsConnected)
            {
                var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (line is null) break;
                if (string.IsNullOrWhiteSpace(line)) continue;

                if (TryParseFrame(line) is { } frame)
                {
                    DispatchFrame(frame);
                }
            }
        }
        catch (Exception)
        {
        }
        finally
        {
            await ClearDeadPipeAsync(pipe).ConfigureAwait(false);
            FailPendingRequests();
            NotifyUnexpectedDisconnect();
        }
    }

    /// <summary>
    /// Parses one line into a frame; null for a line that is not valid JSON or is JSON null.
    /// </summary>
    private static DaemonServerFrame? TryParseFrame(string line)
    {
        try
        {
            return JsonSerializer.Deserialize(line, DaemonJsonContext.Default.DaemonServerFrame);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Routes a frame by its kind: a response to its waiting request, an event to its runtime, the rest to the events above.
    /// </summary>
    private void DispatchFrame(DaemonServerFrame frame)
    {
        if (frame.Kind == "response" && frame.Response is { } response)
        {
            CompleteRequest(response);
        }
        else if (frame.Kind == "event" && frame.Key is { } key && frame.Event is { } wire)
        {
            DeliverEvent(key, wire);
        }
        else if (frame.Kind == "hub_state" && frame.HubState is { } hubState)
        {
            HubStateChanged?.Invoke(hubState, frame.SyncedSessionId);
        }
        else if (frame.Kind == "notify" && frame.Notify is { } notify)
        {
            NotifyRequested?.Invoke(notify);
        }
        else if (frame.Kind == "show_file" && frame.ShowFile is { } showFile)
        {
            ShowFileRequested?.Invoke(showFile);
        }
        else if (frame.Kind == "session_activity" && frame.SessionActivity is { } activity)
        {
            SessionActivityReceived?.Invoke(activity);
        }
    }

    /// <summary>
    /// Completes the request this response answers, if it is still waiting.
    /// </summary>
    private void CompleteRequest(DaemonResponse response)
    {
        if (_pending.TryRemove(response.Id, out var tcs))
        {
            tcs.TrySetResult(response);
        }
    }

    /// <summary>
    /// Hands an event to the runtime of the session it belongs to.
    /// </summary>
    private void DeliverEvent(string key, DaemonEventWire wire)
    {
        if (_runtimes.TryGetValue(key, out var runtime))
        {
            runtime.DeliverWireEvent(wire);
        }
    }

    /// <summary>
    /// Clears the fields of <paramref name="pipe"/> after its loop ended, unless a newer connection already replaced it.
    /// </summary>
    private async Task ClearDeadPipeAsync(NamedPipeClientStream pipe)
    {
        // NamedPipeClientStream.IsConnected can stay true after server EOF until a write fails;
        // clear the dead pipe immediately so the next ConnectAsync establishes a fresh connection.
        if (!ReferenceEquals(_pipe, pipe)) return;

        await _writeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!ReferenceEquals(_pipe, pipe)) return;

            var deadWriter = _writer;
            _writer = null;
            _pipe = null;

            DisposeIgnoringClosed(deadWriter);
            DisposeIgnoringClosed(pipe);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <summary>
    /// Fails every request still waiting for a response, as none will come.
    /// </summary>
    private void FailPendingRequests()
    {
        foreach (var (id, _) in _pending.ToArray())
        {
            if (_pending.TryRemove(id, out var removed))
            {
                removed.TrySetException(new IOException("Connection to Nomad.Daemon was closed."));
            }
        }
    }

    /// <summary>
    /// Tells every runtime the daemon connection was lost, unless it was closed on purpose.
    /// </summary>
    private void NotifyUnexpectedDisconnect()
    {
        if (_expectedClose || _disposed) return;

        var runtimes = _runtimes.Values.ToList();
        _runtimes.Clear();
        foreach (var runtime in runtimes)
        {
            runtime.OnTransportDisconnected(expected: false);
        }
    }

    #endregion

    #region Session runtimes

    /// <summary>
    /// The local proxy runtime of each session, by chat key.
    /// </summary>
    private readonly ConcurrentDictionary<string, DaemonSessionRuntime> _runtimes = new(StringComparer.Ordinal);

    /// <summary>
    /// Always true: the sessions live in another process.
    /// </summary>
    public bool IsExternalHost => true;

    /// <summary>
    /// The proxy runtime for this chat key; one for another backend replaces an existing one.
    /// </summary>
    public ISessionRuntime GetOrCreate(string key, string backend)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        var normalized = Agents.AgentBackends.Normalize(backend);
        if (_runtimes.TryGetValue(key, out var existing))
        {
            if (string.Equals(existing.Backend, normalized, StringComparison.Ordinal)) return existing;

            var replacement = new DaemonSessionRuntime(this, key, normalized);
            if (_runtimes.TryUpdate(key, replacement, existing)) return replacement;
        }

        return _runtimes.GetOrAdd(key, k => new DaemonSessionRuntime(this, k, normalized));
    }

    /// <summary>
    /// The runtime for this chat key, or null.
    /// </summary>
    public ISessionRuntime? Find(string key) =>
        _runtimes.TryGetValue(key, out var runtime) ? runtime : null;

    /// <summary>
    /// The runtime of the session with this id, preferring one whose process is running; null when none.
    /// </summary>
    public ISessionRuntime? FindBySessionId(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return null;

        DaemonSessionRuntime? fallback = null;
        foreach (var runtime in _runtimes.Values)
        {
            if (!string.Equals(runtime.SessionId, sessionId, StringComparison.Ordinal)) continue;
            if (runtime.IsProcessRunning) return runtime;

            fallback ??= runtime;
        }

        return fallback;
    }

    /// <summary>
    /// A snapshot of every known runtime.
    /// </summary>
    public IReadOnlyList<SessionSnapshot> ListSnapshots() =>
        _runtimes.Values.Select(r => r.GetSnapshot()).ToList();

    /// <summary>
    /// Queries the daemon for all currently active sessions and registers local proxy runtimes for them.
    /// </summary>
    public async Task<IReadOnlyList<SessionSnapshot>> FetchRemoteSnapshotsAsync(CancellationToken cancellationToken = default)
    {
        var response = await SendAsync(new DaemonRequest { Method = "list_sessions" }, cancellationToken).ConfigureAwait(false);
        var summaries = response.Sessions ?? [];
        var snapshots = new List<SessionSnapshot>(summaries.Count);
        foreach (var summary in summaries)
        {
            var snapshot = summary.ToSnapshot();
            snapshots.Add(snapshot);
            RegisterRuntime(summary, snapshot);
        }

        return snapshots;
    }

    /// <summary>
    /// Subscribes to a session already running in the daemon and returns its snapshot with buffered
    /// in-flight events.
    /// </summary>
    public async Task<(DaemonSessionRuntime Runtime, SessionSnapshot Snapshot)> AttachAsync(
        string key,
        string backend,
        long afterSequence = 0,
        CancellationToken cancellationToken = default)
    {
        var runtime = (DaemonSessionRuntime)GetOrCreate(key, backend);
        try
        {
            var snapshot = await runtime.SubscribeAsync(afterSequence, attachOnly: true, cancellationToken).ConfigureAwait(false);
            return (runtime, snapshot);
        }
        catch
        {
            if (!runtime.IsProcessRunning)
            {
                _runtimes.TryRemove(new KeyValuePair<string, DaemonSessionRuntime>(key, runtime));
            }

            throw;
        }
    }

    /// <summary>
    /// Forgets the runtime for this chat key and, when connected, tells the daemon to remove the session.
    /// </summary>
    public async Task RemoveAsync(string key)
    {
        _runtimes.TryRemove(key, out _);
        if (_pipe is not { IsConnected: true }) return;

        try
        {
            await SendCoreAsync(new DaemonRequest { Method = "remove_session", Key = key }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }

    /// <summary>
    /// Adds a proxy runtime for a session the daemon reported, or refreshes the one already there.
    /// </summary>
    private void RegisterRuntime(DaemonSessionSummary summary, SessionSnapshot snapshot)
    {
        _runtimes.AddOrUpdate(
            summary.Key,
            k => new DaemonSessionRuntime(this, k, summary.Backend, snapshot),
            (_, existing) =>
            {
                existing.ApplySnapshot(snapshot);
                return existing;
            });
    }

    #endregion

    #region Hub requests

    /// <summary>
    /// Asks the daemon for its current Hub state.
    /// </summary>
    public async Task<DaemonHubState> GetHubStateAsync(CancellationToken cancellationToken = default)
    {
        var resp = await SendAsync(new DaemonRequest { Method = "get_hub_state" }, cancellationToken).ConfigureAwait(false);
        return resp.HubState ?? new DaemonHubState();
    }

    /// <summary>
    /// Asks the daemon how far the session with this id is synced to the Hub.
    /// </summary>
    public async Task<DaemonSessionSyncInfo> GetSessionSyncStatusAsync(
        string backend,
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        var request = new DaemonRequest { Method = "get_session_sync", Backend = backend, Key = sessionId };
        var resp = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        return resp.SessionSync ?? new DaemonSessionSyncInfo(0, "");
    }

    /// <summary>
    /// Asks the daemon to reload the Hub settings and returns its state.
    /// </summary>
    public async Task<DaemonHubState> ReloadHubAsync(CancellationToken cancellationToken = default)
    {
        var resp = await SendAsync(new DaemonRequest { Method = "hub_reload" }, cancellationToken).ConfigureAwait(false);
        return resp.HubState ?? new DaemonHubState();
    }

    /// <summary>
    /// Asks the daemon to sync with the Hub now.
    /// </summary>
    public async Task HubSyncNowAsync(CancellationToken cancellationToken = default)
    {
        await SendAsync(new DaemonRequest { Method = "hub_sync_now" }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Asks the daemon to delete the session with this id from the Hub.
    /// </summary>
    public async Task HubDeleteSessionAsync(string backend, string sessionId, CancellationToken cancellationToken = default)
    {
        var request = new DaemonRequest { Method = "hub_delete_session", Backend = backend, Key = sessionId };
        await SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Asks the daemon to unarchive a hub-archived session and download its files immediately.
    /// </summary>
    public async Task<bool> HubUnarchiveSessionAsync(string backend, string sessionId, CancellationToken cancellationToken = default)
    {
        var request = new DaemonRequest { Method = "hub_unarchive_session", Backend = backend, Key = sessionId };
        var resp = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        return resp.BoolResult == true;
    }

    #endregion

    #region Detach, shutdown and disposal

    /// <summary>
    /// Closes the pipe connection while leaving <c>Nomad.Daemon</c> and all active agent turns running.
    /// </summary>
    public async Task DetachAsync()
    {
        _expectedClose = true;
        _runtimes.Clear();
        await ClosePipeAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Tells <c>Nomad.Daemon</c> to stop all active sessions and exit, notifies any attached proxies
    /// so their view models cleanly reset, and closes the connection.
    /// </summary>
    public async Task ShutdownAllAsync()
    {
        _expectedClose = true;
        await RequestDaemonShutdownAsync().ConfigureAwait(false);

        var runtimes = _runtimes.Values.ToList();
        _runtimes.Clear();
        await ClosePipeAsync().ConfigureAwait(false);
        foreach (var runtime in runtimes)
        {
            runtime.OnTransportDisconnected(expected: true);
        }
    }

    /// <summary>
    /// Checks whether a daemon is currently listening on <paramref name="pipeName"/> without auto-starting one.
    /// </summary>
    public static async Task<bool> IsDaemonRunningAsync(string pipeName, CancellationToken cancellationToken = default)
    {
        await using var probe = new DaemonSessionHost(pipeName, autoStarter: null);
        try
        {
            await probe.ConnectAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Connects to an already-running daemon on <paramref name="pipeName"/> and shuts it down, if one is running.
    /// </summary>
    public static async Task<bool> TryStopRunningDaemonAsync(string pipeName, CancellationToken cancellationToken = default)
    {
        await using var client = new DaemonSessionHost(pipeName, autoStarter: null);
        try
        {
            await client.ConnectAsync(cancellationToken).ConfigureAwait(false);
            await client.ShutdownAllAsync().ConfigureAwait(false);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Detaches from the daemon and releases the gates; the daemon keeps running.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;

        _disposed = true;
        await DetachAsync().ConfigureAwait(false);
        _connectGate.Dispose();
        _writeGate.Dispose();
    }

    /// <summary>
    /// Sends the shutdown request when connected; a failure is ignored, as the daemon may already be gone.
    /// </summary>
    private async Task RequestDaemonShutdownAsync()
    {
        if (_pipe is not { IsConnected: true }) return;

        try
        {
            await SendCoreAsync(new DaemonRequest { Method = "shutdown_daemon" }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }

    #endregion
}
