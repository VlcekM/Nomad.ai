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
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "nomad-runtime-test-" + Guid.NewGuid().ToString("N"));

    public SessionRuntimeTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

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

    private class FakeBasicBackend(Task? startGate = null) : IAgentBackend
    {
        public string DisplayName => "Fake";
        public string? SessionId { get; private set; }
        public bool IsProcessRunning { get; private set; }
        public bool IsTurnRunning { get; private set; }
        public bool Disposed { get; private set; }

        public event Action<AgentEvent>? EventReceived;

        public void Emit(AgentEvent e)
        {
            if (e is SessionStartedEvent s) SessionId = s.SessionId;
            if (e is TurnStartedEvent) IsTurnRunning = true;
            if (e is TurnCompletedEvent or ProcessExitedEvent) IsTurnRunning = false;
            EventReceived?.Invoke(e);
        }

        public async Task StartAsync(AgentStartOptions options, CancellationToken cancellationToken = default)
        {
            if (startGate is not null) await startGate;
            SessionId ??= options.ResumeSessionId;
            IsProcessRunning = true;
        }

        public Task SendPromptAsync(string text, string? uuid = null, IReadOnlyList<PromptImage>? images = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RespondAsync(PermissionRequest request, PermissionDecision decision, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task InterruptAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool> SetModelAsync(string model, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<bool> SetPermissionModeAsync(string mode, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<bool> SetEffortAsync(string? effort, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<bool> SetFastModeAsync(bool enabled, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<bool> SetWorkflowSettingsAsync(bool? ultracode, string? size, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<bool> StopTaskAsync(string taskId, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<string?> GenerateTitleAsync(string description, bool persist, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public Task<RemoteControlInfo?> SetRemoteControlAsync(bool enabled, string? name, string? reattachSessionId = null, CancellationToken cancellationToken = default) => Task.FromResult<RemoteControlInfo?>(null);

        public Task StopAsync()
        {
            IsProcessRunning = false;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            IsProcessRunning = false;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeSteerableBackend(Task? startGate = null) : FakeBasicBackend(startGate), ISteerableBackend
    {
        public bool CanSteer { get; set; }

        public Task SteerAsync(string text, IReadOnlyList<PromptImage>? images, string uuid, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }
}
