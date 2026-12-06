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
    /// <summary>
    /// A live turn is projected into user, assistant, activity and permission entries, and an answered permission is marked as such.
    /// </summary>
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

        var page = transcript.GetPage(before: null, limit: 20, state: "idle", queued: 0);
        Assert.Equal("idle", page.State);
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

    /// <summary>
    /// A prompt is sent at once when idle and queued when busy, keeps its sender when drained, and the queue is cleared when the process exits.
    /// </summary>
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

    /// <summary>
    /// A queued (and edited) prompt is sent when the running turn completes.
    /// </summary>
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

    /// <summary>
    /// A backend that reports each prompt it is sent to a callback and emits only the events a test hands it.
    /// </summary>
    private sealed class QueueFakeBackend(Action<string> onPrompt) : IAgentBackend
    {
        /// <summary>
        /// The name shown for the backend.
        /// </summary>
        public string DisplayName => "Fake";

        /// <summary>
        /// A fixed session id.
        /// </summary>
        public string? SessionId => "s-queue";

        /// <summary>
        /// Whether the fake process was started and not stopped or disposed.
        /// </summary>
        public bool IsProcessRunning { get; private set; }

        /// <summary>
        /// Whether a turn started and has not completed.
        /// </summary>
        public bool IsTurnRunning { get; private set; }

        /// <summary>
        /// Raised for each event passed to <see cref="Emit"/>.
        /// </summary>
        public event Action<AgentEvent>? EventReceived;

        /// <summary>
        /// Updates the fake's turn state from the event and raises it.
        /// </summary>
        public void Emit(AgentEvent e)
        {
            if (e is TurnStartedEvent) IsTurnRunning = true;
            if (e is TurnCompletedEvent) IsTurnRunning = false;
            EventReceived?.Invoke(e);
        }

        /// <summary>
        /// Marks the process running.
        /// </summary>
        public Task StartAsync(AgentStartOptions options, CancellationToken cancellationToken = default)
        {
            IsProcessRunning = true;
            return Task.CompletedTask;
        }

        /// <summary>
        /// Hands the prompt text to the callback.
        /// </summary>
        public Task SendPromptAsync(
            string text,
            string? uuid = null,
            IReadOnlyList<PromptImage>? images = null,
            CancellationToken cancellationToken = default)
        {
            onPrompt(text);
            return Task.CompletedTask;
        }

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
        /// Marks the process stopped.
        /// </summary>
        public ValueTask DisposeAsync()
        {
            IsProcessRunning = false;
            return ValueTask.CompletedTask;
        }
    }
}
