using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Nomad.Core.Agents;
using Nomad.Core.Hub;

namespace Nomad.Core.Runtime.Daemon;

/// <summary>
/// Exposes an <see cref="ISessionHost"/> over a local named pipe (Windows named pipe; Unix domain
/// socket on Linux/macOS through .NET's pipe implementation).
/// </summary>
public sealed class DaemonPipeServer : IAsyncDisposable
{
    #region Lifecycle

    /// <summary>
    /// The sessions this server exposes.
    /// </summary>
    private readonly ISessionHost _host;

    /// <summary>
    /// Name of the pipe clients connect to.
    /// </summary>
    private readonly string _pipeName;

    /// <summary>
    /// Called when a client asks the daemon to shut down.
    /// </summary>
    private readonly Action? _onShutdownRequested;

    /// <summary>
    /// The daemon's connection to Nomad Hub, if it has one.
    /// </summary>
    private readonly DaemonHubService? _hub;

    /// <summary>
    /// Cancelled when the server is disposed; stops the accept loop and the client loops.
    /// </summary>
    private readonly CancellationTokenSource _cts = new();

    /// <summary>
    /// The connected clients by id.
    /// </summary>
    private readonly ConcurrentDictionary<long, ClientConnection> _clients = new();

    /// <summary>
    /// Id given to the most recently accepted client.
    /// </summary>
    private long _nextClientId;

    /// <summary>
    /// Per-runtime event watchers broadcasting lifecycle activity to connected desktop clients.
    /// </summary>
    private readonly ConcurrentDictionary<string, (SessionRuntime Runtime, Action<SessionEventEnvelope> Handler)> _runtimeWatchers = new(StringComparer.Ordinal);

    /// <summary>
    /// The running accept loop, or null before <see cref="Start"/>.
    /// </summary>
    private Task? _acceptLoop;

    /// <summary>
    /// 1 once the server is disposed (or being disposed), otherwise 0.
    /// </summary>
    private int _disposed;

    /// <summary>
    /// Creates a server for the host on the named pipe; it listens only after <see cref="Start"/>.
    /// </summary>
    public DaemonPipeServer(
        ISessionHost host,
        string pipeName,
        Action? onShutdownRequested = null,
        DaemonHubService? hub = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);

        _host = host;
        _pipeName = pipeName;
        _onShutdownRequested = onShutdownRequested;
        _hub = hub;
        if (_hub is not null) _hub.StateChanged += OnHubStateChanged;

        if (_host is SessionHost localHost)
        {
            localHost.SessionCreated += WatchRuntime;
            localHost.SessionRemoved += UnwatchRuntime;
            foreach (var existing in localHost.ListRuntimes())
            {
                WatchRuntime(existing);
            }
        }
    }

    /// <summary>
    /// The daemon's connection to Nomad Hub, if it has one.
    /// </summary>
    internal DaemonHubService? Hub => _hub;

    /// <summary>
    /// Name of the pipe clients connect to.
    /// </summary>
    public string PipeName => _pipeName;

    /// <summary>
    /// Starts listening for clients; does nothing when already started.
    /// </summary>
    public void Start()
    {
        if (_acceptLoop is not null) return;

        // Create the first listening pipe synchronously so immediate callers never race the thread pool.
        var initialPipe = CreateServerPipe();
        _acceptLoop = Task.Run(() => AcceptLoopAsync(initialPipe, _cts.Token));
    }

    /// <summary>
    /// Asks the daemon to shut down.
    /// </summary>
    internal void RequestShutdown() => _onShutdownRequested?.Invoke();

    /// <summary>
    /// Stops listening, then disconnects every client.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        if (_hub is not null) _hub.StateChanged -= OnHubStateChanged;

        if (_host is SessionHost localHost)
        {
            localHost.SessionCreated -= WatchRuntime;
            localHost.SessionRemoved -= UnwatchRuntime;
        }

        foreach (var (_, entry) in _runtimeWatchers)
        {
            entry.Runtime.EnvelopedEventReceived -= entry.Handler;
        }

        _runtimeWatchers.Clear();

        await _cts.CancelAsync().ConfigureAwait(false);

        // Unblock WaitForConnectionAsync on platforms where cancellation doesn't immediately interrupt it.
        if (_acceptLoop is { } loop)
        {
            try
            {
                await loop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }

        var clients = _clients.Values.ToList();
        _clients.Clear();
        await Task.WhenAll(clients.Select(c => c.DisposeAsync().AsTask())).ConfigureAwait(false);
        _cts.Dispose();
    }

    /// <summary>
    /// Creates one listening instance of the pipe, reachable only by the current user.
    /// </summary>
    private NamedPipeServerStream CreateServerPipe() => new(
        _pipeName,
        PipeDirection.InOut,
        NamedPipeServerStream.MaxAllowedServerInstances,
        PipeTransmissionMode.Byte,
        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    /// <summary>
    /// Accepts clients one after another, handing each connected pipe to a <see cref="ClientConnection"/>.
    /// </summary>
    private async Task AcceptLoopAsync(NamedPipeServerStream? initialPipe, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = initialPipe ?? CreateServerPipe();
                initialPipe = null;

                await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
                var clientId = Interlocked.Increment(ref _nextClientId);
                var conn = new ClientConnection(clientId, pipe, _host, this);
                _clients[clientId] = conn;
                _ = Task.Run(() => RunClientAsync(conn, ct), CancellationToken.None);
                pipe = null; // Ownership transferred to ClientConnection.
            }
            catch (OperationCanceledException)
            {
                pipe?.Dispose();
                break;
            }
            catch (Exception)
            {
                pipe?.Dispose();
                if (!ct.IsCancellationRequested) await Task.Delay(50, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Serves one client until it disconnects, then forgets and disposes it.
    /// </summary>
    private async Task RunClientAsync(ClientConnection conn, CancellationToken ct)
    {
        try
        {
            await conn.RunAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _clients.TryRemove(conn.Id, out _);
            await conn.DisposeAsync().ConfigureAwait(false);
        }
    }

    #endregion

    #region Broadcasts

    /// <summary>
    /// Pushes a desktop notification to every connected client; returns whether there was a client to receive it.
    /// </summary>
    public bool BroadcastNotify(string key, string? sessionId, string title, string message)
    {
        if (Volatile.Read(ref _disposed) != 0) return false;

        var frame = new DaemonServerFrame
        {
            Kind = "notify",
            Notify = new DaemonNotifyPayload(key, sessionId, title, message),
        };

        return PostToAllClients(frame);
    }

    /// <summary>
    /// Pushes a file to show to every connected client; returns whether there was a client to receive it.
    /// </summary>
    public bool BroadcastShowFile(string key, string? sessionId, string path, string? caption)
    {
        if (Volatile.Read(ref _disposed) != 0) return false;

        var frame = new DaemonServerFrame
        {
            Kind = "show_file",
            ShowFile = new DaemonShowFilePayload(key, sessionId, path, caption),
        };

        return PostToAllClients(frame);
    }

    /// <summary>
    /// Pushes the new hub state to every connected client.
    /// </summary>
    private void OnHubStateChanged(DaemonHubState state, string? syncedSessionId)
    {
        if (Volatile.Read(ref _disposed) != 0) return;

        var frame = new DaemonServerFrame
        {
            Kind = "hub_state",
            HubState = state,
            SyncedSessionId = syncedSessionId,
        };

        PostToAllClients(frame);
    }

    /// <summary>
    /// Subscribes to lifecycle events on <paramref name="runtime"/> so connected desktop clients see activity.
    /// </summary>
    private void WatchRuntime(SessionRuntime runtime)
    {
        if (Volatile.Read(ref _disposed) != 0) return;

        Action<SessionEventEnvelope> handler = env =>
        {
            if (IsActivityEvent(env.Event)) BroadcastSessionActivity(runtime);
        };

        var entry = (runtime, handler);
        if (_runtimeWatchers.TryAdd(runtime.Key, entry))
        {
            runtime.EnvelopedEventReceived += handler;
        }
        else if (_runtimeWatchers.TryGetValue(runtime.Key, out var existing) && !ReferenceEquals(existing.Runtime, runtime))
        {
            existing.Runtime.EnvelopedEventReceived -= existing.Handler;
            _runtimeWatchers[runtime.Key] = entry;
            runtime.EnvelopedEventReceived += handler;
        }
    }

    /// <summary>
    /// Stops watching lifecycle events on a removed <paramref name="runtime"/>.
    /// </summary>
    private void UnwatchRuntime(SessionRuntime runtime)
    {
        if (_runtimeWatchers.TryRemove(runtime.Key, out var entry))
        {
            entry.Runtime.EnvelopedEventReceived -= entry.Handler;
        }
    }

    /// <summary>
    /// Whether <paramref name="e"/> marks a session lifecycle change worth pushing to desktop clients.
    /// </summary>
    private static bool IsActivityEvent(AgentEvent e) =>
        e is SessionStartedEvent
        or TurnStartedEvent
        or TurnResumedEvent
        or RemotePromptEvent
        or TurnCompletedEvent
        or ProcessExitedEvent;

    /// <summary>
    /// Pushes a lightweight lifecycle snapshot for <paramref name="runtime"/> to every connected client.
    /// </summary>
    private void BroadcastSessionActivity(SessionRuntime runtime)
    {
        if (Volatile.Read(ref _disposed) != 0 || _clients.IsEmpty) return;

        var snapshot = runtime.GetSnapshot();
        var frame = new DaemonServerFrame
        {
            Kind = "session_activity",
            SessionActivity = new DaemonSessionActivityPayload(
                snapshot.Key,
                snapshot.Backend,
                snapshot.SessionId,
                snapshot.WorkingDirectory,
                snapshot.IsProcessRunning,
                snapshot.IsTurnRunning,
                snapshot.LastActivityUtc),
        };

        PostToAllClients(frame);
    }

    /// <summary>
    /// Posts the frame to every connected client; returns whether there was one.
    /// </summary>
    private bool PostToAllClients(DaemonServerFrame frame)
    {
        var delivered = false;
        foreach (var (_, client) in _clients)
        {
            client.PostFrame(frame);
            delivered = true;
        }

        return delivered;
    }

    #endregion

    /// <summary>
    /// One connected client: reads its requests, runs them against the session host, and writes responses and pushed events back.
    /// </summary>
    private sealed class ClientConnection : IAsyncDisposable
    {
        #region Connection

        /// <summary>
        /// The pipe to the client.
        /// </summary>
        private readonly NamedPipeServerStream _pipe;

        /// <summary>
        /// The sessions requests run against.
        /// </summary>
        private readonly ISessionHost _host;

        /// <summary>
        /// The server this client is connected to.
        /// </summary>
        private readonly DaemonPipeServer _server;

        /// <summary>
        /// Writes frames to the pipe; use it only while holding <see cref="_writeGate"/>.
        /// </summary>
        private readonly StreamWriter _writer;

        /// <summary>
        /// 1 once the connection is disposed (or being disposed), otherwise 0.
        /// </summary>
        private int _disposed;

        /// <summary>
        /// Creates the connection over an accepted pipe, which it owns from now on.
        /// </summary>
        public ClientConnection(long id, NamedPipeServerStream pipe, ISessionHost host, DaemonPipeServer server)
        {
            Id = id;
            _pipe = pipe;
            _host = host;
            _server = server;
            _writer = new StreamWriter(
                pipe,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                bufferSize: 16_384,
                leaveOpen: true)
            {
                AutoFlush = true,
                NewLine = "\n",
            };
        }

        /// <summary>
        /// Id of the connection within its server.
        /// </summary>
        public long Id { get; }

        /// <summary>
        /// Reads request lines until the client disconnects and starts handling each one.
        /// </summary>
        public async Task RunAsync(CancellationToken ct)
        {
            using var reader = new StreamReader(_pipe, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 16_384, leaveOpen: true);
            while (!ct.IsCancellationRequested && _pipe.IsConnected)
            {
                var line = await ReadLineOrNullAsync(reader, ct).ConfigureAwait(false);
                if (line is null) break;

                if (string.IsNullOrWhiteSpace(line)) continue;

                var request = ParseRequest(line);
                if (request is null) continue;

                // Dispatch each request concurrently so a slow StartAsync or GenerateTitleAsync never blocks
                // other requests (like InterruptAsync or RespondAsync) on the same pipe.
                _ = Task.Run(() => HandleRequestAsync(request, ct), CancellationToken.None);
            }
        }

        /// <summary>
        /// Reads the next line, or returns null when the pipe is closed or the read fails.
        /// </summary>
        private static async Task<string?> ReadLineOrNullAsync(StreamReader reader, CancellationToken ct)
        {
            try
            {
                return await reader.ReadLineAsync(ct).ConfigureAwait(false);
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// Parses a request line, or returns null when it is not valid JSON.
        /// </summary>
        private static DaemonRequest? ParseRequest(string line)
        {
            try
            {
                return JsonSerializer.Deserialize(line, DaemonJsonContext.Default.DaemonRequest);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        #endregion

        #region Request handling

        /// <summary>
        /// One gate per session key, so requests that change a session run one at a time in the order they arrived.
        /// </summary>
        private readonly ConcurrentDictionary<string, SemaphoreSlim> _sessionGates = new(StringComparer.Ordinal);

        /// <summary>
        /// Runs the request (after earlier requests of the same session, when its order matters) and writes the response.
        /// </summary>
        private async Task HandleRequestAsync(DaemonRequest req, CancellationToken ct)
        {
            SemaphoreSlim? gate = null;
            if (req.Key is { Length: > 0 } key && RequiresSessionOrder(req.Method))
            {
                gate = _sessionGates.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
                await gate.WaitAsync(ct).ConfigureAwait(false);
            }

            DaemonResponse response;
            try
            {
                response = await ExecuteAsync(req, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                response = new DaemonResponse { Id = req.Id, Ok = false, Error = ex.Message };
            }
            finally
            {
                gate?.Release();
            }

            await WriteFrameAsync(new DaemonServerFrame { Kind = "response", Response = response }, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Whether the method changes a session and so must run in arrival order with the session's other such requests.
        /// </summary>
        private static bool RequiresSessionOrder(string method) => method is
            "send_prompt" or "steer" or "respond" or "set_model" or "set_permission_mode"
            or "set_effort" or "set_fast_mode" or "set_workflow_settings" or "stop_task"
            or "background_task" or "rename" or "stop_session" or "remove_session";

        /// <summary>
        /// Runs the methods about the daemon and the lifecycle of sessions; passes any other method on.
        /// </summary>
        private async Task<DaemonResponse> ExecuteAsync(DaemonRequest req, CancellationToken ct)
        {
            switch (req.Method)
            {
                case "hello":
                    return HandleHello(req);
                case "list_sessions":
                    return HandleListSessions(req);
                case "get_snapshot":
                    return HandleGetSnapshot(req);
                case "subscribe":
                    return HandleSubscribe(req);
                case "unsubscribe":
                    return HandleUnsubscribe(req);
                case "ensure_started":
                    return await HandleEnsureStartedAsync(req, ct).ConfigureAwait(false);
                case "stop_session":
                    return await HandleStopSessionAsync(req).ConfigureAwait(false);
                case "remove_session":
                    return await HandleRemoveSessionAsync(req).ConfigureAwait(false);
                case "shutdown_daemon":
                    return HandleShutdownDaemon(req);
                default:
                    return await ExecuteConversationAsync(req, ct).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Runs the methods that drive a turn; passes any other method on.
        /// </summary>
        private async Task<DaemonResponse> ExecuteConversationAsync(DaemonRequest req, CancellationToken ct)
        {
            switch (req.Method)
            {
                case "send_prompt":
                    return await HandleSendPromptAsync(req, ct).ConfigureAwait(false);
                case "steer":
                    return await HandleSteerAsync(req, ct).ConfigureAwait(false);
                case "respond":
                    return await HandleRespondAsync(req, ct).ConfigureAwait(false);
                case "interrupt":
                    return await HandleInterruptAsync(req, ct).ConfigureAwait(false);
                default:
                    return await ExecuteSettingAsync(req, ct).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Runs the methods that change a session's settings or title; passes any other method on.
        /// </summary>
        private async Task<DaemonResponse> ExecuteSettingAsync(DaemonRequest req, CancellationToken ct)
        {
            switch (req.Method)
            {
                case "set_model":
                    return BoolResponse(req, await RequireRuntime(req.Key).SetModelAsync(req.Value ?? "", ct).ConfigureAwait(false));
                case "set_permission_mode":
                    return BoolResponse(req, await RequireRuntime(req.Key).SetPermissionModeAsync(req.Value ?? "", ct).ConfigureAwait(false));
                case "set_effort":
                    return BoolResponse(req, await RequireRuntime(req.Key).SetEffortAsync(req.Value, ct).ConfigureAwait(false));
                case "set_fast_mode":
                    return BoolResponse(req, await RequireRuntime(req.Key).SetFastModeAsync(req.Flag ?? false, ct).ConfigureAwait(false));
                case "set_workflow_settings":
                    return BoolResponse(req, await RequireRuntime(req.Key).SetWorkflowSettingsAsync(req.Flag, req.Size, ct).ConfigureAwait(false));
                case "stop_task":
                    return BoolResponse(req, await RequireRuntime(req.Key).StopTaskAsync(req.Value ?? "", ct).ConfigureAwait(false));
                case "background_task":
                    return BoolResponse(req, await RequireRuntime(req.Key).BackgroundTaskAsync(req.Value ?? "", ct).ConfigureAwait(false));
                case "rename":
                {
                    var runtime = RequireRuntime(req.Key);
                    var title = req.Value ?? "";
                    var ok = await runtime.RenameAsync(title, ct).ConfigureAwait(false);
                    if (ok && !string.IsNullOrWhiteSpace(title))
                    {
                        _server.Hub?.NotifySessionRenamed(runtime.SessionId, title);
                    }

                    return BoolResponse(req, ok);
                }
                case "generate_title":
                    return await HandleGenerateTitleAsync(req, ct).ConfigureAwait(false);
                case "set_remote_control":
                    return await HandleSetRemoteControlAsync(req, ct).ConfigureAwait(false);
                default:
                    return await ExecuteHubAsync(req).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Runs the methods about Nomad Hub; rejects any other method as unknown.
        /// </summary>
        private async Task<DaemonResponse> ExecuteHubAsync(DaemonRequest req)
        {
            switch (req.Method)
            {
                case "get_hub_state":
                    return HubStateResponse(req);
                case "get_session_sync":
                    return HandleGetSessionSync(req);
                case "hub_reload":
                    return await HandleHubReloadAsync(req).ConfigureAwait(false);
                case "hub_sync_now":
                    return HandleHubSyncNow(req);
                case "hub_delete_session":
                    return await HandleHubDeleteSessionAsync(req).ConfigureAwait(false);
                case "hub_unarchive_session":
                    return await HandleHubUnarchiveSessionAsync(req).ConfigureAwait(false);
                default:
                    throw new InvalidOperationException($"Unknown daemon method: {req.Method}");
            }
        }

        /// <summary>
        /// A successful response without a result.
        /// </summary>
        private static DaemonResponse Acknowledge(DaemonRequest req) => new() { Id = req.Id };

        /// <summary>
        /// A successful response that carries a yes-or-no result.
        /// </summary>
        private static DaemonResponse BoolResponse(DaemonRequest req, bool result) => new() { Id = req.Id, BoolResult = result };

        /// <summary>
        /// A successful response that carries the current hub state.
        /// </summary>
        private DaemonResponse HubStateResponse(DaemonRequest req) => new()
        {
            Id = req.Id,
            HubState = _server.Hub?.GetState() ?? new DaemonHubState(),
        };

        /// <summary>
        /// Returns the session key, or throws when it is missing.
        /// </summary>
        private string RequireKey(string? key) =>
            string.IsNullOrWhiteSpace(key) ? throw new InvalidOperationException("Missing session key.") : key;

        /// <summary>
        /// Returns the active session for the key, or throws when it is missing or not active.
        /// </summary>
        private ISessionRuntime RequireRuntime(string? key) =>
            _host.Find(RequireKey(key)) ?? throw new InvalidOperationException($"Session '{key}' is not active in the daemon.");

        #endregion

        #region Daemon and session lifecycle methods

        /// <summary>
        /// Answers <c>hello</c> with the protocol version, the daemon's build version and its process id.
        /// </summary>
        private static DaemonResponse HandleHello(DaemonRequest req) => new()
        {
            Id = req.Id,
            Hello = new DaemonHelloPayload(
                DaemonProtocol.ProtocolVersion,
                typeof(DaemonPipeServer).Assembly.GetName().Version?.ToString() ?? "0.0.0",
                Environment.ProcessId),
        };

        /// <summary>
        /// Answers <c>list_sessions</c> with a summary of every session.
        /// </summary>
        private DaemonResponse HandleListSessions(DaemonRequest req) => new()
        {
            Id = req.Id,
            Sessions = _host.ListSnapshots().Select(DaemonSessionSummary.FromSnapshot).ToList(),
        };

        /// <summary>
        /// Answers <c>get_snapshot</c> with the session's snapshot.
        /// </summary>
        private DaemonResponse HandleGetSnapshot(DaemonRequest req)
        {
            var runtime = RequireRuntime(req.Key);
            return new DaemonResponse
            {
                Id = req.Id,
                Snapshot = DaemonSnapshotPayload.FromSnapshot(runtime.GetSnapshot(req.AfterSequence)),
            };
        }

        /// <summary>
        /// Starts pushing the session's events to this client (creating the session when a backend is given) and answers with its snapshot.
        /// </summary>
        private DaemonResponse HandleSubscribe(DaemonRequest req)
        {
            var key = RequireKey(req.Key);
            var runtime = req.Flag == true || req.Backend is null
                ? RequireRuntime(key)
                : _host.GetOrCreate(key, req.Backend);
            SubscribeRuntime(runtime);

            return new DaemonResponse
            {
                Id = req.Id,
                Snapshot = DaemonSnapshotPayload.FromSnapshot(runtime.GetSnapshot(req.AfterSequence)),
            };
        }

        /// <summary>
        /// Stops pushing the session's events to this client.
        /// </summary>
        private DaemonResponse HandleUnsubscribe(DaemonRequest req)
        {
            var key = RequireKey(req.Key);
            UnsubscribeRuntime(key);
            return Acknowledge(req);
        }

        /// <summary>
        /// Subscribes to the session (creating it if needed), starts its agent process if it is not running, and answers with the result.
        /// </summary>
        private async Task<DaemonResponse> HandleEnsureStartedAsync(DaemonRequest req, CancellationToken ct)
        {
            var key = RequireKey(req.Key);
            var backend = req.Backend ?? throw new InvalidOperationException("Missing backend.");
            var options = req.Options ?? throw new InvalidOperationException("Missing start options.");
            var runtime = _host.GetOrCreate(key, backend);
            SubscribeRuntime(runtime);
            if (req.ForceRestart) runtime.RequestRestart();

            var startedFresh = await runtime.EnsureStartedAsync(
                options,
                req.HasBackgroundWork,
                isForkSourceRunning: sid => _host.FindBySessionId(sid)?.IsProcessRunning == true,
                cancellationToken: ct).ConfigureAwait(false);

            var snapshot = DaemonSnapshotPayload.FromSnapshot(runtime.GetSnapshot());
            return new DaemonResponse
            {
                Id = req.Id,
                StartResult = new DaemonStartResult(startedFresh, runtime.ProcessGeneration, snapshot),
            };
        }

        /// <summary>
        /// Stops the session's agent process when the session is active.
        /// </summary>
        private async Task<DaemonResponse> HandleStopSessionAsync(DaemonRequest req)
        {
            if (req.Key is { } key && _host.Find(key) is { } runtime) await runtime.StopAsync().ConfigureAwait(false);

            return Acknowledge(req);
        }

        /// <summary>
        /// Stops pushing the session's events to this client and removes the session from the host.
        /// </summary>
        private async Task<DaemonResponse> HandleRemoveSessionAsync(DaemonRequest req)
        {
            if (req.Key is { } key)
            {
                UnsubscribeRuntime(key);
                await _host.RemoveAsync(key).ConfigureAwait(false);
            }

            return Acknowledge(req);
        }

        /// <summary>
        /// Asks the daemon to shut down without waiting for it.
        /// </summary>
        private DaemonResponse HandleShutdownDaemon(DaemonRequest req)
        {
            _ = Task.Run(() => _server.RequestShutdown());
            return Acknowledge(req);
        }

        #endregion

        #region Conversation and setting methods

        /// <summary>
        /// Sends a prompt to the session.
        /// </summary>
        private async Task<DaemonResponse> HandleSendPromptAsync(DaemonRequest req, CancellationToken ct)
        {
            var runtime = RequireRuntime(req.Key);
            await runtime.SendPromptAsync(req.Text ?? "", req.Uuid, req.Images, ct).ConfigureAwait(false);
            return Acknowledge(req);
        }

        /// <summary>
        /// Steers the session's running turn with an extra message.
        /// </summary>
        private async Task<DaemonResponse> HandleSteerAsync(DaemonRequest req, CancellationToken ct)
        {
            var runtime = RequireRuntime(req.Key);
            await runtime.SteerAsync(req.Text ?? "", req.Images, req.Uuid ?? Guid.NewGuid().ToString(), ct).ConfigureAwait(false);
            return Acknowledge(req);
        }

        /// <summary>
        /// Answers one of the session's permission requests.
        /// </summary>
        private async Task<DaemonResponse> HandleRespondAsync(DaemonRequest req, CancellationToken ct)
        {
            var runtime = RequireRuntime(req.Key);
            var permReq = req.PermissionRequest ?? throw new InvalidOperationException("Missing permission request.");
            var decision = req.PermissionDecision ?? throw new InvalidOperationException("Missing permission decision.");
            await runtime.RespondAsync(permReq, decision, ct).ConfigureAwait(false);
            return Acknowledge(req);
        }

        /// <summary>
        /// Interrupts the session's running turn.
        /// </summary>
        private async Task<DaemonResponse> HandleInterruptAsync(DaemonRequest req, CancellationToken ct)
        {
            var runtime = RequireRuntime(req.Key);
            await runtime.InterruptAsync(ct).ConfigureAwait(false);
            return Acknowledge(req);
        }

        /// <summary>
        /// Generates a title for the session from a description and answers with it.
        /// </summary>
        private async Task<DaemonResponse> HandleGenerateTitleAsync(DaemonRequest req, CancellationToken ct)
        {
            var title = await RequireRuntime(req.Key).GenerateTitleAsync(req.Text ?? "", req.Flag ?? true, ct).ConfigureAwait(false);
            return new DaemonResponse { Id = req.Id, StringResult = title };
        }

        /// <summary>
        /// Turns the session's Remote Control on or off and answers with its state.
        /// </summary>
        private async Task<DaemonResponse> HandleSetRemoteControlAsync(DaemonRequest req, CancellationToken ct)
        {
            var runtime = RequireRuntime(req.Key);
            var info = await runtime.SetRemoteControlAsync(req.Flag ?? false, req.Text, req.Value, ct).ConfigureAwait(false);
            return new DaemonResponse { Id = req.Id, RemoteControl = info };
        }

        #endregion

        #region Hub methods

        /// <summary>
        /// Answers <c>get_session_sync</c> with the session's sync status.
        /// </summary>
        private DaemonResponse HandleGetSessionSync(DaemonRequest req) => new()
        {
            Id = req.Id,
            SessionSync = _server.Hub?.GetSessionSyncStatus(req.Backend ?? "", req.Key ?? "")
                ?? new DaemonSessionSyncInfo(0, ""),
        };

        /// <summary>
        /// Reloads the hub settings and answers with the new hub state.
        /// </summary>
        private async Task<DaemonResponse> HandleHubReloadAsync(DaemonRequest req)
        {
            if (_server.Hub is { } hub) await hub.ReloadSettingsAsync().ConfigureAwait(false);

            return HubStateResponse(req);
        }

        /// <summary>
        /// Wakes the hub sync.
        /// </summary>
        private DaemonResponse HandleHubSyncNow(DaemonRequest req)
        {
            _server.Hub?.WakeSync();
            return Acknowledge(req);
        }

        /// <summary>
        /// Deletes the session from the hub.
        /// </summary>
        private async Task<DaemonResponse> HandleHubDeleteSessionAsync(DaemonRequest req)
        {
            if (_server.Hub is { } hub && !string.IsNullOrWhiteSpace(req.Key))
                await hub.DeleteSessionAsync(req.Backend ?? "", req.Key).ConfigureAwait(false);

            return Acknowledge(req);
        }

        /// <summary>
        /// Unarchives a hub-archived session and downloads its files onto this PC.
        /// </summary>
        private async Task<DaemonResponse> HandleHubUnarchiveSessionAsync(DaemonRequest req)
        {
            if (_server.Hub is not { } hub || string.IsNullOrWhiteSpace(req.Key)) return BoolResponse(req, false);

            var ok = await hub.UnarchiveSessionAsync(req.Backend ?? "", req.Key).ConfigureAwait(false);
            return BoolResponse(req, ok);
        }

        #endregion

        #region Subscriptions

        /// <summary>
        /// The sessions this client receives events from, with the handler attached to each.
        /// </summary>
        private readonly ConcurrentDictionary<string, (ISessionRuntime Runtime, Action<SessionEventEnvelope> Handler)> _subscriptions =
            new(StringComparer.Ordinal);

        /// <summary>
        /// Starts pushing the session's events to this client; does nothing when already subscribed to that runtime.
        /// </summary>
        private void SubscribeRuntime(ISessionRuntime runtime)
        {
            if (_subscriptions.TryGetValue(runtime.Key, out var existing))
            {
                if (ReferenceEquals(existing.Runtime, runtime)) return;

                existing.Runtime.EnvelopedEventReceived -= existing.Handler;
                _subscriptions.TryRemove(runtime.Key, out _);
            }

            Action<SessionEventEnvelope> handler = env => PushEvent(runtime, env);

            runtime.EnvelopedEventReceived += handler;
            _subscriptions[runtime.Key] = (runtime, handler);
        }

        /// <summary>
        /// Stops pushing the session's events to this client.
        /// </summary>
        private void UnsubscribeRuntime(string key)
        {
            if (_subscriptions.TryRemove(key, out var sub)) sub.Runtime.EnvelopedEventReceived -= sub.Handler;
        }

        /// <summary>
        /// Writes a session event to the client as an <c>event</c> frame, unless the connection is disposed or the event has no wire form.
        /// </summary>
        private void PushEvent(ISessionRuntime runtime, SessionEventEnvelope env)
        {
            if (Volatile.Read(ref _disposed) != 0) return;

            if (DaemonEventCodec.ToWire(env) is { } wire)
            {
                _ = WriteFrameAsync(new DaemonServerFrame { Kind = "event", Key = runtime.Key, Event = wire }, CancellationToken.None);
            }
        }

        #endregion

        #region Writing and disposal

        /// <summary>
        /// Lets one frame at a time be written to the pipe, and keeps disposal from closing it mid-write.
        /// </summary>
        private readonly SemaphoreSlim _writeGate = new(1, 1);

        /// <summary>
        /// Writes the frame to the client without waiting for it; does nothing once the connection is disposed.
        /// </summary>
        public void PostFrame(DaemonServerFrame frame)
        {
            if (Volatile.Read(ref _disposed) == 0) _ = WriteFrameAsync(frame, CancellationToken.None);
        }

        /// <summary>
        /// Unsubscribes from every session, then closes the writer and the pipe once any write in progress is done.
        /// </summary>
        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

            foreach (var (_, sub) in _subscriptions)
            {
                sub.Runtime.EnvelopedEventReceived -= sub.Handler;
            }

            _subscriptions.Clear();

            await _writeGate.WaitAsync().ConfigureAwait(false);
            try
            {
                _writer.Dispose();
                _pipe.Dispose();
            }
            finally
            {
                _writeGate.Release();
                _writeGate.Dispose();
            }
        }

        /// <summary>
        /// Serializes the frame and writes it as one line; a failure is swallowed because the read loop cleans up a broken connection.
        /// </summary>
        private async Task WriteFrameAsync(DaemonServerFrame frame, CancellationToken ct)
        {
            if (Volatile.Read(ref _disposed) != 0 || !_pipe.IsConnected) return;

            try
            {
                var json = JsonSerializer.Serialize(frame, DaemonJsonContext.Default.DaemonServerFrame);
                await _writeGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (Volatile.Read(ref _disposed) == 0 && _pipe.IsConnected)
                    {
                        await _writer.WriteLineAsync(json).ConfigureAwait(false);
                    }
                }
                finally
                {
                    _writeGate.Release();
                }
            }
            catch (Exception)
            {
                // Pipe closed or serialization error; reader loop cleans up the connection.
            }
        }

        #endregion
    }
}
