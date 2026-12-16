using System.Text.Json;
using Nomad.Core.Agents;
using Nomad.Core.Protocol;
using Nomad.Core.Runtime;
using Nomad.Core.Sessions;

namespace Nomad.Core.Tests;

/// <summary>
/// Headless transcript projection, daemon-side prompt queue draining, and /goal tracking on <see cref="SessionRuntime"/>.
/// </summary>
[Collection(nameof(ChatToolsTests))]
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
    /// <c>SendUserFile</c> and Nomad <c>send_file</c> calls project sent-file notices both live and when reloaded from history without duplicates.
    /// </summary>
    [Fact]
    public void SendUserFile_and_send_file_appear_live_and_when_loaded_from_history()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "nomad-sent-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        var previousKeptRoot = AgentTools.KeptRoot;
        AgentTools.KeptRoot = Path.Combine(tempDir, "agent-files");
        try
        {
            var imgPath = Path.Combine(tempDir, "preview.png");
            File.WriteAllBytes(imgPath, [0x89, 0x50, 0x4E, 0x47]);

            using var sendUserDoc = JsonDocument.Parse($$"""{"files":["preview.png"],"caption":"Screenshot"}""");

            // 1. Live SendUserFile (Claude Code) resolves relative path against working directory.
            var live = new SessionTranscript();
            live.Apply(new SessionStartedEvent("sess-sent-1", "opus", tempDir, "default", [], "1.0"));
            live.Apply(new ToolCallEvent("tc-1", "SendUserFile", sendUserDoc.RootElement.Clone(), null));
            live.Apply(new ToolResultEvent("tc-1", false, "Sent", default, null));

            var livePage = live.GetPage(null, 20, "idle", 0);
            var sentEntry = Assert.Single(livePage.Entries, e => e.Files is not null);
            Assert.Equal("Screenshot", sentEntry.Files!.Caption);
            var fileInfo = Assert.Single(sentEntry.Files.Files);
            Assert.Equal("preview.png", fileInfo.Name);
            Assert.True(fileInfo.Image);
            Assert.True(live.TryGetSentFilePath(sentEntry.Index, 0, livePage.Generation, "preview.png", out var resolved));
            Assert.Equal(Path.GetFullPath(imgPath), resolved);

            // 2. History SendUserFile recovers the same sent file entry on reload.
            var fromHistory = new SessionTranscript();
            fromHistory.LoadHistory(new SessionHistory
            {
                SessionId = "sess-sent-1",
                WorkingDirectory = tempDir,
                Model = "opus",
                Items =
                [
                    new HistoryToolCall("tc-1", "SendUserFile", sendUserDoc.RootElement.Clone()),
                    new HistoryToolResult("tc-1", false, "Sent", default),
                ],
            });

            var histPage = fromHistory.GetPage(null, 20, "idle", 0);
            var histSent = Assert.Single(histPage.Entries, e => e.Files is not null);
            Assert.True(fromHistory.TryGetSentFilePath(histSent.Index, 0, histPage.Generation, "preview.png", out var histResolved));
            Assert.Equal(Path.GetFullPath(imgPath), histResolved);

            // 3. Live RecordSentFile + empty Antigravity ToolResultEvent does not duplicate and records SentFileIndex.
            var agySessionId = "sess-agy-sent-" + Guid.NewGuid().ToString("N")[..8];
            using var sendFileDoc = JsonDocument.Parse("""{"path":"preview.png","caption":"Live shot"}""");
            var agy = new SessionTranscript();
            agy.Apply(new SessionStartedEvent(agySessionId, "gemini", tempDir, "default", [], "1.0"));
            agy.Apply(new ToolCallEvent("tc-agy-1", "mcp_nomad_chats_send_file", sendFileDoc.RootElement.Clone(), null));
            agy.RecordSentFile(imgPath, "Live shot");
            agy.Apply(new ToolResultEvent("tc-agy-1", false, "", default, null));

            var agyPage = agy.GetPage(null, 20, "idle", 0);
            Assert.Single(agyPage.Entries, e => e.Files is not null);

            // Reloading Antigravity history (no result text) recovers the file via SentFileIndex.
            var agyReloaded = new SessionTranscript();
            agyReloaded.LoadHistory(new SessionHistory
            {
                SessionId = agySessionId,
                WorkingDirectory = tempDir,
                Model = "gemini",
                Items =
                [
                    new HistoryToolCall("tc-agy-1", "mcp_nomad_chats_send_file", sendFileDoc.RootElement.Clone()),
                    new HistoryToolResult("tc-agy-1", false, "", default),
                ],
            });
            var agyReloadedPage = agyReloaded.GetPage(null, 20, "idle", 0);
            var agyReloadedSent = Assert.Single(agyReloadedPage.Entries, e => e.Files is not null);
            Assert.True(agyReloaded.TryGetSentFilePath(agyReloadedSent.Index, 0, agyReloadedPage.Generation, "preview.png", out var agyResolved));
            Assert.Equal(Path.GetFullPath(imgPath), agyResolved);
        }
        finally
        {
            AgentTools.KeptRoot = previousKeptRoot;
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void UserPromptImages_AreProjectedForLiveAndHistoryEntries()
    {
        var smallBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        var expectedBase64 = Convert.ToBase64String(smallBytes);

        // Live image-only prompt projects base64 image and non-empty summary.
        var live = new SessionTranscript();
        live.RecordUserPrompt("", from: "Phone", images: [new PromptImage(smallBytes, "image/png")]);
        var livePage = live.GetPage(null, 20, "idle", 0);
        var liveEntry = Assert.Single(livePage.Entries);
        Assert.Equal("user", liveEntry.Kind);
        Assert.Equal("Phone", liveEntry.From);
        Assert.NotNull(liveEntry.Images);
        Assert.Equal([expectedBase64], liveEntry.Images);
        Assert.Equal("You: Image", live.GetLastLine());

        // Oversized image falls back to an attached file chip rather than leaving an empty bubble.
        var hugeBytes = new byte[1_600_000];
        hugeBytes[0] = 0xFF;
        live.RecordUserPrompt("", from: "Phone", images: [new PromptImage(hugeBytes, "image/jpeg")]);
        var hugePage = live.GetPage(null, 20, "idle", 0);
        var hugeEntry = hugePage.Entries[^1];
        Assert.Null(hugeEntry.Images);
        Assert.Equal(["image.jpg"], hugeEntry.AttachedFiles);
        Assert.Equal("You: image.jpg", live.GetLastLine());

        // History user message projects its stored HistoryImage base64 entries.
        var hist = new SessionTranscript();
        hist.LoadHistory(new SessionHistory
        {
            SessionId = "s-img",
            Items =
            [
                new HistoryUserMessage("") { Images = [new HistoryImage("image/png", expectedBase64)] },
            ],
        });
        var histPage = hist.GetPage(null, 20, "idle", 0);
        var histEntry = Assert.Single(histPage.Entries);
        Assert.Equal([expectedBase64], histEntry.Images);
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
