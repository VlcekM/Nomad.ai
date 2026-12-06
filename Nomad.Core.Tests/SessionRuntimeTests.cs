using Nomad.Core.Agents;
using Nomad.Core.Protocol;
using Nomad.Core.Runtime;

namespace Nomad.Core.Tests;

/// <summary>
/// Headless session runtime and host behavior: serialized startup, stale-prompt restarts,
/// numbered event replay buffers, pending permission tracking, and steering capability detection.
/// </summary>
public sealed class SessionRuntimeTests : IDisposable
{
    /// <summary>
    /// A scratch folder for this test class's working directories, deleted on dispose.
    /// </summary>
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "nomad-runtime-test-" + Guid.NewGuid().ToString("N"));

    /// <summary>
    /// Creates the scratch folder.
    /// </summary>
    public SessionRuntimeTests() => Directory.CreateDirectory(_tempDir);

    /// <summary>
    /// Deletes the scratch folder.
    /// </summary>
    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    /// <summary>
    /// Two concurrent starts of one runtime share a single backend process; only the first reports having started it.
    /// </summary>
    [Fact]
    public async Task ConcurrentEnsureStartedSharesOneProcess()
    {
        var created = 0;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var runtime = new SessionRuntime("chat-1", AgentBackends.ClaudeCode, _ =>
        {
            Interlocked.Increment(ref created);
            return new FakeSteerableBackend(startGate: gate.Task);
        });

        var options = new AgentStartOptions { WorkingDirectory = _tempDir };
        var first = runtime.EnsureStartedAsync(options);
        var second = runtime.EnsureStartedAsync(options);

        gate.SetResult();
        var results = await Task.WhenAll(first, second);

        Assert.Equal(1, created);
        Assert.Equal(1, runtime.ProcessGeneration);
        Assert.Contains(true, results);
        Assert.Contains(false, results);
        Assert.True(runtime.IsProcessRunning);
    }

    /// <summary>
    /// A requested restart replaces the process, and events from the replaced one are ignored.
    /// </summary>
    [Fact]
    public async Task RequestRestartReplacesProcessAndDropsStaleEvents()
    {
        var backends = new List<FakeSteerableBackend>();
        await using var runtime = new SessionRuntime("chat-2", AgentBackends.ClaudeCode, _ =>
        {
            var b = new FakeSteerableBackend();
            backends.Add(b);
            return b;
        });

        var received = new List<AgentEvent>();
        runtime.EventReceived += received.Add;

        var options = new AgentStartOptions { WorkingDirectory = _tempDir };
        Assert.True(await runtime.EnsureStartedAsync(options));
        Assert.Equal(1, runtime.ProcessGeneration);

        runtime.RequestRestart();
        Assert.True(await runtime.EnsureStartedAsync(options));
        Assert.Equal(2, runtime.ProcessGeneration);
        Assert.True(backends[0].Disposed);

        // Stale event from the replaced process must be ignored.
        backends[0].Emit(new TextDeltaEvent("m-old", 0, "stale", null));
        backends[1].Emit(new TextDeltaEvent("m-new", 0, "fresh", null));

        var delta = Assert.Single(received);
        Assert.Equal("fresh", Assert.IsType<TextDeltaEvent>(delta).Text);
    }

    /// <summary>
    /// A changed system prompt file restarts the process, except while background work runs.
    /// </summary>
    [Fact]
    public async Task ModifiedSystemPromptRestartsUnlessBackgroundWorkRuns()
    {
        var promptFile = Path.Combine(_tempDir, "prompt.md");
        File.WriteAllText(promptFile, "version 1");

        var created = 0;
        await using var runtime = new SessionRuntime("chat-3", AgentBackends.ClaudeCode, _ =>
        {
            created++;
            return new FakeSteerableBackend();
        });

        var options = new AgentStartOptions { WorkingDirectory = _tempDir, SystemPromptFile = promptFile };
        Assert.True(await runtime.EnsureStartedAsync(options));
        Assert.Equal(1, created);

        // Touch the file with a strictly newer timestamp.
        File.WriteAllText(promptFile, "version 2");
        File.SetLastWriteTimeUtc(promptFile, DateTime.UtcNow.AddSeconds(5));

        // Background work active: must NOT restart.
        Assert.False(await runtime.EnsureStartedAsync(options, hasBackgroundWork: true));
        Assert.Equal(1, created);

        // Background work done: must restart to pick up the updated prompt file.
        Assert.True(await runtime.EnsureStartedAsync(options, hasBackgroundWork: false));
        Assert.Equal(2, created);
    }

    /// <summary>
    /// A snapshot holds the live state and the current turn's numbered events, and a cursor catches up on only the newer ones.
    /// </summary>
    [Fact]
    public async Task SnapshotCapturesLiveStateAndBuffersCurrentTurnEvents()
    {
        var fake = new FakeSteerableBackend();
        await using var runtime = new SessionRuntime("chat-4", AgentBackends.ClaudeCode, _ => fake);
        await runtime.EnsureStartedAsync(new AgentStartOptions { WorkingDirectory = _tempDir, Model = "claude-opus" });

        fake.Emit(new SessionStartedEvent("sess-42", "claude-opus", _tempDir, "default", [], "1.0"));
        fake.Emit(new TurnStartedEvent("hello"));
        fake.Emit(new TextDeltaEvent("m1", 0, "hi ", null));
        fake.Emit(new ContextUsageEvent(12_345));

        var perm = new PermissionRequest { RequestId = "req-1", ToolName = "Bash" };
        fake.Emit(new PermissionRequestedEvent(perm));

        var midTurn = runtime.GetSnapshot();
        Assert.Equal("sess-42", midTurn.SessionId);
        Assert.True(midTurn.IsTurnRunning);
        Assert.Equal(12_345, midTurn.ContextTokens);
        Assert.Single(midTurn.PendingPermissions, p => p.RequestId == "req-1");
        Assert.Equal(4, midTurn.BufferedEvents.Count); // TurnStarted + TextDelta + ContextUsage + PermissionRequested

        var cursor = midTurn.CurrentSequence;
        await runtime.RespondAsync(perm, new PermissionDecision(PermissionChoice.Allow));
        fake.Emit(new TextDeltaEvent("m1", 0, "there", null));
        fake.Emit(new TurnCompletedEvent(new TurnResult { ContextTokens = 15_000 }));

        var catchUp = runtime.GetSnapshot(afterSequence: cursor);
        Assert.False(catchUp.IsTurnRunning);
        Assert.Empty(catchUp.PendingPermissions);
        Assert.Equal(15_000, catchUp.ContextTokens);
        Assert.Equal(2, catchUp.BufferedEvents.Count);
        Assert.Equal(cursor + 1, catchUp.BufferedEvents[0].Sequence);
        Assert.Equal(cursor + 2, catchUp.BufferedEvents[1].Sequence);

        // Starting the next turn trims completed-turn events.
        fake.Emit(new TurnStartedEvent("second"));
        var nextTurn = runtime.GetSnapshot();
        Assert.Single(nextTurn.BufferedEvents);
        Assert.IsType<TurnStartedEvent>(nextTurn.BufferedEvents[0].Event);
    }

    /// <summary>
    /// A runtime supports steering exactly when its backend does, and refuses to steer otherwise.
    /// </summary>
    [Fact]
    public async Task SupportsSteeringReflectsUnderlyingBackend()
    {
        await using var openCode = new SessionRuntime("oc", AgentBackends.OpenCode, _ => new FakeBasicBackend());
        await openCode.EnsureStartedAsync(new AgentStartOptions { WorkingDirectory = _tempDir });
        Assert.False(openCode.SupportsSteering);
        Assert.False(openCode.CanSteer);
        await Assert.ThrowsAsync<InvalidOperationException>(() => openCode.SteerAsync("hi", null, "u1"));

        var steerable = new FakeSteerableBackend { CanSteer = true };
        await using var claude = new SessionRuntime("cc", AgentBackends.ClaudeCode, _ => steerable);
        await claude.EnsureStartedAsync(new AgentStartOptions { WorkingDirectory = _tempDir });
        Assert.True(claude.SupportsSteering);
        Assert.True(claude.CanSteer);
    }

    /// <summary>
    /// The host hands out one runtime per key, finds it by key or session id, and disposes them all on shutdown.
    /// </summary>
    [Fact]
    public async Task SessionHostTracksAndShutsDownRuntimes()
    {
        var fakes = new List<FakeSteerableBackend>();
        await using var host = new SessionHost(backendFactory: _ =>
        {
            var b = new FakeSteerableBackend();
            fakes.Add(b);
            return b;
        });

        var runtime = host.GetOrCreate("k1", AgentBackends.ClaudeCode);
        Assert.Same(runtime, host.GetOrCreate("k1", AgentBackends.ClaudeCode));
        await runtime.EnsureStartedAsync(new AgentStartOptions { WorkingDirectory = _tempDir });
        fakes[0].Emit(new SessionStartedEvent("sid-99", null, _tempDir, null, [], null));

        Assert.Same(runtime, host.Find("k1"));
        Assert.Same(runtime, host.FindBySessionId("sid-99"));
        Assert.Single(host.ListSnapshots());

        await host.ShutdownAllAsync();
        Assert.True(fakes[0].Disposed);
        Assert.Empty(host.ListSnapshots());
    }

    /// <summary>
    /// Disposing a runtime while its start is in flight disposes the backend that start produced and does not throw.
    /// </summary>
    [Fact]
    public async Task DisposeDuringInFlightStartDoesNotOrphanOrThrow()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        FakeSteerableBackend? created = null;
        var runtime = new SessionRuntime("chat-dispose", AgentBackends.ClaudeCode, _ =>
        {
            created = new FakeSteerableBackend(startGate: gate.Task);
            return created;
        });

        var startTask = runtime.EnsureStartedAsync(new AgentStartOptions { WorkingDirectory = _tempDir });
        var disposeTask = runtime.DisposeAsync().AsTask();

        gate.SetResult();
        var started = await startTask;
        await disposeTask;

        Assert.False(started);
        Assert.NotNull(created);
        Assert.True(created!.Disposed);
        Assert.False(runtime.IsProcessRunning);
    }

    /// <summary>
    /// A snapshot reports a buffer that no longer reaches back to the client's cursor, and keeps only the exit event after the process exits.
    /// </summary>
    [Fact]
    public async Task SnapshotReportsBufferTruncationAndClearsOnExit()
    {
        var fake = new FakeSteerableBackend();
        await using var runtime = new SessionRuntime("chat-trunc", AgentBackends.ClaudeCode, _ => fake);
        await runtime.EnsureStartedAsync(new AgentStartOptions { WorkingDirectory = _tempDir });

        fake.Emit(new TurnStartedEvent("one"));
        fake.Emit(new TextDeltaEvent("m1", 0, "a", null));
        fake.Emit(new TurnCompletedEvent(new TurnResult()));

        var endOfTurnOne = runtime.GetSnapshot();
        Assert.Equal(1, endOfTurnOne.BufferedEvents[0].ProcessGeneration);
        Assert.False(endOfTurnOne.BufferTruncated);

        // Next turn clears turn one's buffer; a client holding an older cursor sees BufferTruncated.
        fake.Emit(new TurnStartedEvent("two"));
        fake.Emit(new TextDeltaEvent("m2", 0, "b", null));

        var staleCursor = runtime.GetSnapshot(afterSequence: 1);
        Assert.True(staleCursor.BufferTruncated);
        Assert.Equal(4, staleCursor.OldestBufferedSequence);

        // Process exit drops pre-exit buffered events and keeps only the exit envelope.
        fake.Emit(new ProcessExitedEvent(0, true, ""));
        var afterExit = runtime.GetSnapshot();
        var only = Assert.Single(afterExit.BufferedEvents);
        Assert.IsType<ProcessExitedEvent>(only.Event);
    }

    /// <summary>
    /// Of two runtimes with one session id, the lookup returns the running one.
    /// </summary>
    [Fact]
    public async Task FindBySessionIdPrefersRunningRuntime()
    {
        var fakes = new List<FakeSteerableBackend>();
        await using var host = new SessionHost(backendFactory: _ =>
        {
            var b = new FakeSteerableBackend();
            fakes.Add(b);
            return b;
        });

        var stopped = host.GetOrCreate("k-old", AgentBackends.ClaudeCode);
        await stopped.EnsureStartedAsync(new AgentStartOptions { WorkingDirectory = _tempDir });
        fakes[0].Emit(new SessionStartedEvent("shared-sid", null, _tempDir, null, [], null));
        await stopped.StopAsync();

        var running = host.GetOrCreate("k-live", AgentBackends.ClaudeCode);
        await running.EnsureStartedAsync(new AgentStartOptions { WorkingDirectory = _tempDir });
        fakes[1].Emit(new SessionStartedEvent("shared-sid", null, _tempDir, null, [], null));

        Assert.Same(running, host.FindBySessionId("shared-sid"));
    }

    /// <summary>
    /// A backend that starts (after an optional gate) and emits only the events a test hands it; it cannot steer.
    /// </summary>
    private class FakeBasicBackend(Task? startGate = null) : IAgentBackend
    {
        /// <summary>
        /// The name shown for the backend.
        /// </summary>
        public string DisplayName => "Fake";

        /// <summary>
        /// The session id announced by the last <see cref="SessionStartedEvent"/>, or the one resumed.
        /// </summary>
        public string? SessionId { get; private set; }

        /// <summary>
        /// Whether the fake process was started and not stopped or disposed.
        /// </summary>
        public bool IsProcessRunning { get; private set; }

        /// <summary>
        /// Whether a turn started and has not completed or exited.
        /// </summary>
        public bool IsTurnRunning { get; private set; }

        /// <summary>
        /// Whether the backend was disposed.
        /// </summary>
        public bool Disposed { get; private set; }

        /// <summary>
        /// Raised for each event passed to <see cref="Emit"/>.
        /// </summary>
        public event Action<AgentEvent>? EventReceived;

        /// <summary>
        /// Updates the fake's state from the event and raises it.
        /// </summary>
        public void Emit(AgentEvent e)
        {
            if (e is SessionStartedEvent s) SessionId = s.SessionId;
            if (e is TurnStartedEvent) IsTurnRunning = true;
            if (e is TurnCompletedEvent or ProcessExitedEvent) IsTurnRunning = false;
            EventReceived?.Invoke(e);
        }

        /// <summary>
        /// Waits for the start gate, then marks the process running.
        /// </summary>
        public async Task StartAsync(AgentStartOptions options, CancellationToken cancellationToken = default)
        {
            if (startGate is not null) await startGate;
            SessionId ??= options.ResumeSessionId;
            IsProcessRunning = true;
        }

        /// <summary>
        /// Does nothing: tests emit the turn's events themselves.
        /// </summary>
        public Task SendPromptAsync(
            string text,
            string? uuid = null,
            IReadOnlyList<PromptImage>? images = null,
            CancellationToken cancellationToken = default) => Task.CompletedTask;

        /// <summary>
        /// Does nothing.
        /// </summary>
        public Task RespondAsync(PermissionRequest request, PermissionDecision decision, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        /// <summary>
        /// Does nothing.
        /// </summary>
        public Task InterruptAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        /// <summary>
        /// Accepts the model.
        /// </summary>
        public Task<bool> SetModelAsync(string model, CancellationToken cancellationToken = default) => Task.FromResult(true);

        /// <summary>
        /// Accepts the mode.
        /// </summary>
        public Task<bool> SetPermissionModeAsync(string mode, CancellationToken cancellationToken = default) => Task.FromResult(true);

        /// <summary>
        /// Accepts the effort.
        /// </summary>
        public Task<bool> SetEffortAsync(string? effort, CancellationToken cancellationToken = default) => Task.FromResult(true);

        /// <summary>
        /// Accepts the setting.
        /// </summary>
        public Task<bool> SetFastModeAsync(bool enabled, CancellationToken cancellationToken = default) => Task.FromResult(true);

        /// <summary>
        /// Accepts the settings.
        /// </summary>
        public Task<bool> SetWorkflowSettingsAsync(bool? ultracode, string? size, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        /// <summary>
        /// Accepts the stop.
        /// </summary>
        public Task<bool> StopTaskAsync(string taskId, CancellationToken cancellationToken = default) => Task.FromResult(true);

        /// <summary>
        /// Offers no title.
        /// </summary>
        public Task<string?> GenerateTitleAsync(string description, bool persist, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(null);

        /// <summary>
        /// Offers no remote control.
        /// </summary>
        public Task<RemoteControlInfo?> SetRemoteControlAsync(
            bool enabled,
            string? name,
            string? reattachSessionId = null,
            CancellationToken cancellationToken = default) => Task.FromResult<RemoteControlInfo?>(null);

        /// <summary>
        /// Marks the process stopped.
        /// </summary>
        public Task StopAsync()
        {
            IsProcessRunning = false;
            return Task.CompletedTask;
        }

        /// <summary>
        /// Marks the backend disposed and stopped.
        /// </summary>
        public ValueTask DisposeAsync()
        {
            Disposed = true;
            IsProcessRunning = false;
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>
    /// A fake backend that can steer a prompt into a running turn when a test lets it.
    /// </summary>
    private sealed class FakeSteerableBackend(Task? startGate = null) : FakeBasicBackend(startGate), ISteerableBackend
    {
        /// <summary>
        /// Whether a prompt can be steered into the running turn.
        /// </summary>
        public bool CanSteer { get; set; }

        /// <summary>
        /// Does nothing.
        /// </summary>
        public Task SteerAsync(string text, IReadOnlyList<PromptImage>? images, string uuid, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }
}
