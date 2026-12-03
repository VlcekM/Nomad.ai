using System.Text.Json;
using Nomad.Core.Agents;
using Nomad.Core.Protocol;
using Nomad.Core.Runtime;
using Nomad.Core.Sessions;

namespace Nomad.Core.Tests;

/// <summary>
/// Headless transcript projection, daemon-side prompt queue draining, and /goal tracking on <see cref="SessionRuntime"/>.
/// </summary>
public sealed class SessionTranscriptTests
{
    [Fact]
    public void ProjectsLiveTurnIntoChatEntriesAndMarksPermissionAnswered()
    {
        var transcript = new SessionTranscript();
        transcript.RecordUserPrompt("Fix the bug", from: "Phone");
        transcript.Apply(new BlockStartedEvent("m1", 0, AgentBlockKind.Text, null, null, null));
        transcript.Apply(new TextDeltaEvent("m1", 0, "Checking ", null));
        transcript.Apply(new TextDeltaEvent("m1", 0, "files.", null));

        using var doc = JsonDocument.Parse("""{"command":"git status"}""");
        transcript.Apply(new ToolCallEvent("t1", "Bash", doc.RootElement.Clone(), null));
        transcript.Apply(new ToolResultEvent("t1", false, "clean", default, null));

        var perm = new PermissionRequest { RequestId = "req-7", ToolName = "Edit", Title = "Edit Program.cs" };
        transcript.Apply(new PermissionRequestedEvent(perm));
        transcript.MarkPermissionAnswered("req-7", "Allowed");
        transcript.Apply(new TurnCompletedEvent(new TurnResult()));

        var page = transcript.GetPage(before: null, limit: 20, state: "idle", queued: 0, goal: new ActiveGoal("Ship it", "Tests pending"));
        Assert.Equal("idle", page.State);
        Assert.Equal("Ship it", page.Goal);
        Assert.Equal("Tests pending", page.GoalReason);
        Assert.Equal(4, page.Entries.Count);
        Assert.Equal("user", page.Entries[0].Kind);
        Assert.Equal("Phone", page.Entries[0].From);
        Assert.NotNull(page.Entries[0].TimeUtc);
        Assert.Equal("assistant", page.Entries[1].Kind);
        Assert.Equal("Checking files.", page.Entries[1].Text);
        Assert.NotNull(page.Entries[1].TimeUtc);
        Assert.Equal("activity", page.Entries[2].Kind);
        Assert.Null(page.Entries[2].TimeUtc);
        Assert.Equal("git status", Assert.Single(page.Entries[2].Steps!).Detail);
        Assert.Equal("permission", page.Entries[3].Kind);
        Assert.Null(page.Entries[3].TimeUtc);
        Assert.False(page.Entries[3].Card!.Pending);
        Assert.Equal("Allowed", page.Entries[3].Card!.Answer);
        Assert.Equal("Checking files.", transcript.GetLastLine());
    }

    [Fact]
    public async Task EnqueueOrSendIsAtomicAndPreservesSenderAndClearsOnExit()
    {
        var sent = new List<string>();
        var drainedTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new QueueFakeBackend(text =>
        {
            sent.Add(text);
            if (sent.Count == 2) drainedTcs.TrySetResult(text);
        });
        await using var runtime = new SessionRuntime("q2", AgentBackends.ClaudeCode, _ => fake)
        {
            AutoDrainQueueWhenIdle = true,
        };

        await runtime.EnsureStartedAsync(new AgentStartOptions { WorkingDirectory = Path.GetTempPath() });

        // Idle: sends immediately rather than stranding in queue.
        Assert.False(await runtime.EnqueueOrSendAsync("first", from: "Chat A"));
        Assert.Single(sent, "first");

        // Busy: queues atomically and drains with sender preserved on turn completion.
        fake.Emit(new TurnStartedEvent("first"));
        Assert.True(await runtime.EnqueueOrSendAsync("second", from: "Chat B"));
        Assert.True(await runtime.EnqueueOrSendAsync("third", from: "Chat C"));

        fake.Emit(new TurnCompletedEvent(new TurnResult()));
        Assert.Equal("second", await drainedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5)));

        var page = runtime.Transcript.GetPage(null, 10, "idle", 1);
        Assert.Contains(page.Entries, e => e.Kind == "user" && e.Text == "second" && e.From == "Chat B");

        // Process exit clears any remaining queued prompts.
        fake.Emit(new ProcessExitedEvent(0, true, ""));
        Assert.Empty(runtime.GetQueuedPrompts());
    }

    [Fact]
    public async Task AutoDrainQueueSendsNextPromptWhenTurnCompletes()
    {
        var sentPrompts = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new QueueFakeBackend(text => sentPrompts.TrySetResult(text));
        await using var runtime = new SessionRuntime("q1", AgentBackends.ClaudeCode, _ => fake)
        {
            AutoDrainQueueWhenIdle = true,
        };

        await runtime.EnsureStartedAsync(new AgentStartOptions { WorkingDirectory = Path.GetTempPath() });
        fake.Emit(new TurnStartedEvent("first"));

        var queued = runtime.EnqueuePrompt("second prompt", from: "Other chat");
        Assert.Single(runtime.GetQueuedPrompts(), q => q.Id == queued.Id);
        Assert.True(runtime.EditQueuedPrompt(queued.Id, "second prompt edited"));

        fake.Emit(new TurnCompletedEvent(new TurnResult()));
        var drained = await sentPrompts.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("second prompt edited", drained);
        Assert.Empty(runtime.GetQueuedPrompts());
    }

    private sealed class QueueFakeBackend(Action<string> onPrompt) : IAgentBackend
    {
        public string DisplayName => "Fake";
        public string? SessionId => "s-queue";
        public bool IsProcessRunning { get; private set; }
        public bool IsTurnRunning { get; private set; }
        public event Action<AgentEvent>? EventReceived;

        public void Emit(AgentEvent e)
        {
            if (e is TurnStartedEvent) IsTurnRunning = true;
            if (e is TurnCompletedEvent) IsTurnRunning = false;
            EventReceived?.Invoke(e);
        }

        public Task StartAsync(AgentStartOptions options, CancellationToken cancellationToken = default)
        {
            IsProcessRunning = true;
            return Task.CompletedTask;
        }

        public Task SendPromptAsync(string text, string? uuid = null, IReadOnlyList<PromptImage>? images = null, CancellationToken cancellationToken = default)
        {
            onPrompt(text);
            return Task.CompletedTask;
        }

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
        public Task StopAsync() { IsProcessRunning = false; return Task.CompletedTask; }
        public ValueTask DisposeAsync() { IsProcessRunning = false; return ValueTask.CompletedTask; }
    }
}
