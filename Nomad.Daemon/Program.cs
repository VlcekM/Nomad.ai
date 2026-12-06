using Nomad.Core.Agents;
using Nomad.Core.Antigravity;
using Nomad.Core.Codex;
using Nomad.Core.Hub;
using Nomad.Core.OpenCode;
using Nomad.Core.Process;
using Nomad.Core.Runtime;
using Nomad.Core.Runtime.Daemon;
using Nomad.Core.Sessions;
using Nomad.Core.Settings;

namespace Nomad.Daemon;

/// <summary>
/// The Nomad daemon: hosts agent sessions in a process of their own and serves them to Nomad windows over a named pipe,
/// so chats keep running when a window closes.
/// </summary>
internal static class Program
{
    #region Start-up

    /// <summary>
    /// The command-line options the daemon understands.
    /// </summary>
    private sealed record DaemonOptions(string PipeName, string? SettingsPath, string? RawLogPath);

    /// <summary>
    /// Runs the daemon until a client asks it to shut down or the console is interrupted, or relays stdio when started as a chat bridge.
    /// </summary>
    public static async Task<int> Main(string[] args)
    {
        // An agent (Antigravity, Codex) started this copy as its chat-tools bridge: relay stdio to the daemon's pipe.
        if (args is [ChatBridge.Argument, var bridgePipe, var bridgeChatKey])
        {
            return ChatBridge.Relay(bridgePipe, bridgeChatKey);
        }

        SavedPath.Refresh();

        var options = ParseArguments(args);
        using var singleInstance = new Mutex(initiallyOwned: true, name: @"Local\Nomad.Daemon." + options.PipeName, out var createdNew);
        if (!createdNew) return 0;

        var settingsPath = options.SettingsPath ?? SettingsStore.DefaultPath;
        var store = LoadSessionStore(settingsPath);

        using var shutdownCts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            shutdownCts.Cancel();
        };

        await using var host = new SessionHost(store, options.RawLogPath);
        var desk = new DaemonAgentDesk(host);
        ChatTools.Directory = new DaemonChatDirectory(host);
        AgentTools.Desk = desk;
        ChatBridge.Listen();

        await using var hub = new DaemonHubService(host, store, settingsPath);
        await hub.StartAsync().ConfigureAwait(false);

        await using var server = new DaemonPipeServer(host, options.PipeName, onShutdownRequested: () => shutdownCts.Cancel(), hub: hub);
        desk.Server = server;
        server.Start();

        await WaitForShutdownAsync(shutdownCts.Token).ConfigureAwait(false);

        // Stop sessions first so connected desktop clients receive ProcessExitedEvent before the pipe closes.
        await host.ShutdownAllAsync().ConfigureAwait(false);
        return 0;
    }

    /// <summary>
    /// Reads <c>--pipe</c>, <c>--settings</c> and <c>--log</c>; a missing or blank value leaves the default.
    /// </summary>
    private static DaemonOptions ParseArguments(string[] args)
    {
        var pipeName = DaemonProtocol.DefaultPipeName();
        string? settingsPath = null;
        string? rawLogPath = null;

        for (var i = 0; i < args.Length; i++)
        {
            string Next() => i + 1 < args.Length ? args[++i] : "";
            switch (args[i])
            {
                case "--pipe":
                    var candidate = Next();
                    if (!string.IsNullOrWhiteSpace(candidate)) pipeName = candidate;

                    break;
                case "--settings":
                    var settingsCandidate = Next();
                    if (!string.IsNullOrWhiteSpace(settingsCandidate)) settingsPath = Path.GetFullPath(settingsCandidate);

                    break;
                case "--log":
                    var logCandidate = Next();
                    if (!string.IsNullOrWhiteSpace(logCandidate)) rawLogPath = Path.GetFullPath(logCandidate);

                    break;
            }
        }

        return new DaemonOptions(pipeName, settingsPath, rawLogPath);
    }

    /// <summary>
    /// Loads the settings, points the backends at their CLIs, and opens the session store beside the settings file.
    /// </summary>
    private static SessionStore LoadSessionStore(string settingsPath)
    {
        var settings = SettingsStore.Load(settingsPath);
        OpenCodeServer.CliPath = settings.OpenCodePath;
        CodexServer.CliPath = settings.CodexPath;
        AntigravityBackend.CliPath = settings.AntigravityPath;

        var settingsDirectory = Path.GetDirectoryName(Path.GetFullPath(settingsPath)) ?? AppContext.BaseDirectory;
        return new SessionStore(cachePath: Path.Combine(settingsDirectory, "sessions-cache.json"));
    }

    /// <summary>
    /// Waits until the token is cancelled.
    /// </summary>
    private static async Task WaitForShutdownAsync(CancellationToken shutdownToken)
    {
        try
        {
            await Task.Delay(Timeout.Infinite, shutdownToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    #endregion

    #region Agent desk

    /// <summary>
    /// The desk the agents' tools reach from inside the daemon: finds the calling chat, and records and broadcasts the files and notices it sends.
    /// </summary>
    private sealed class DaemonAgentDesk(ISessionHost host) : IAgentDesk
    {
        /// <summary>
        /// The pipe server that broadcasts to connected windows; set once it exists.
        /// </summary>
        public DaemonPipeServer? Server { get; set; }

        /// <summary>
        /// The chat that made the call, or null when unknown.
        /// </summary>
        public Task<DeskChat?> FindAsync(string? callerKey)
        {
            if (string.IsNullOrWhiteSpace(callerKey) || host.Find(callerKey) is not { } runtime)
            {
                return Task.FromResult<DeskChat?>(null);
            }

            var id = runtime.SessionId ?? runtime.Key;
            var info = new ChatInfo(id, id, runtime.DisplayName, runtime.WorkingDirectory, runtime.IsTurnRunning ? "working" : "idle");
            return Task.FromResult<DeskChat?>(new DeskChat(info, runtime.PermissionMode ?? "default", runtime.AgentToolsStopped));
        }

        /// <summary>
        /// Records a file the chat sent in its transcript and shows it in the connected windows.
        /// </summary>
        public Task ShowFileAsync(string callerKey, string path, string? caption)
        {
            var runtime = host.Find(callerKey);
            if (runtime is SessionRuntime sr)
            {
                sr.Transcript.RecordSentFile(path, caption);
            }

            Server?.BroadcastShowFile(callerKey, runtime?.SessionId, path, caption);
            return Task.CompletedTask;
        }

        /// <summary>
        /// Records a notice in the chat's transcript and asks the connected windows to show it; returns what to tell the agent.
        /// </summary>
        public Task<string> NotifyAsync(string callerKey, string title, string message)
        {
            var runtime = host.Find(callerKey);
            if (runtime is SessionRuntime sr)
            {
                sr.Transcript.RecordNotice($"Notification — {title}: {message}");
            }

            var delivered = Server?.BroadcastNotify(callerKey, runtime?.SessionId, title, message) == true;
            return Task.FromResult(delivered
                ? "a Windows notification on the PC, and a line in this chat (which the phone view and the phone app show)."
                : "recorded in the chat by the daemon (no desktop Nomad window is currently open to show a Windows toast).");
        }
    }

    #endregion

    #region Chat directory

    /// <summary>
    /// Lets the daemon's chats list each other and send each other messages, with a limit against chats answering each other in a loop.
    /// </summary>
    private sealed class DaemonChatDirectory(ISessionHost host) : IChatDirectory
    {
        /// <summary>
        /// How many messages one chat may send within <see cref="SendWindow"/>.
        /// </summary>
        private const int MaxSends = 10;

        /// <summary>
        /// The period the send limit counts over.
        /// </summary>
        private static readonly TimeSpan SendWindow = TimeSpan.FromMinutes(5);

        /// <summary>
        /// Guards <see cref="_sends"/>.
        /// </summary>
        private readonly Lock _rateLock = new();

        /// <summary>
        /// When each chat sent its recent messages, by chat key.
        /// </summary>
        private readonly Dictionary<string, Queue<DateTime>> _sends = new(StringComparer.Ordinal);

        /// <summary>
        /// The chats with a session id other than the caller's, with their state.
        /// </summary>
        public Task<IReadOnlyList<ChatInfo>> ListAsync(string? callerKey)
        {
            IReadOnlyList<ChatInfo> list = host.ListSnapshots()
                .Where(s => !string.Equals(s.Key, callerKey, StringComparison.Ordinal) && s.SessionId is not null)
                .Select(s => new ChatInfo(
                    s.SessionId!,
                    s.SessionId!,
                    AgentBackends.Name(s.Backend),
                    s.WorkingDirectory,
                    s.IsTurnRunning ? "working" : s.IsProcessRunning ? "idle" : "stopped"))
                .ToList();
            return Task.FromResult(list);
        }

        /// <summary>
        /// Delivers a message to another running chat, within the send limit; throws <see cref="ChatMessageException"/> when it can't.
        /// </summary>
        public async Task<string> SendAsync(string? callerKey, string target, string message)
        {
            var sender = callerKey is null ? null : host.Find(callerKey);
            var targetRuntime = host.FindBySessionId(target) ?? host.Find(target);
            if (targetRuntime is null || ReferenceEquals(targetRuntime, sender))
            {
                throw new ChatMessageException($"No other active daemon chat has the id \"{target}\". Call list_chats for the open ones.");
            }

            if (callerKey is not null && !TryCountSend(callerKey))
            {
                throw new ChatMessageException($"This chat has sent {MaxSends} messages in the last {SendWindow.TotalMinutes:0} minutes. " +
                    "Stop and tell the user, in case the chats are answering each other in a loop.");
            }

            if (!targetRuntime.IsProcessRunning)
            {
                throw new ChatMessageException($"\"{target}\" is not running right now, so the message could not be delivered.");
            }

            var senderInfo = DescribeSender(sender);
            var envelope = ChatTools.Envelope(senderInfo, message);

            try
            {
                return await DeliverAsync(targetRuntime, target, envelope, senderInfo?.Title).ConfigureAwait(false);
            }
            catch (ChatMessageException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new ChatMessageException($"\"{target}\" could not be sent the message: {ex.Message}");
            }
        }

        /// <summary>
        /// Who the message is from, for its envelope; null when the sender has no session id yet.
        /// </summary>
        private static ChatInfo? DescribeSender(ISessionRuntime? sender)
        {
            if (sender is not { SessionId: { } sid }) return null;

            return new ChatInfo(sid, sid, sender.DisplayName, sender.WorkingDirectory, sender.IsTurnRunning ? "working" : "idle");
        }

        /// <summary>
        /// Puts the envelope into the target: steered into its running turn, queued behind it, or sent as a prompt when idle.
        /// </summary>
        private static async Task<string> DeliverAsync(ISessionRuntime targetRuntime, string target, string envelope, string? from)
        {
            if (targetRuntime.IsTurnRunning && targetRuntime.CanSteer)
            {
                await targetRuntime.SteerAsync(envelope, null, Guid.NewGuid().ToString()).ConfigureAwait(false);
                return $"Delivered into \"{target}\"'s running turn: it reads it at its next step.";
            }

            if (targetRuntime is SessionRuntime sr)
            {
                sr.AutoDrainQueueWhenIdle = true;
                var queued = await sr.EnqueueOrSendAsync(envelope, from: from).ConfigureAwait(false);
                return queued
                    ? $"Queued for \"{target}\": it is in a turn and gets the message when that ends."
                    : $"Delivered to \"{target}\", which is working on it now.";
            }

            if (targetRuntime.IsTurnRunning)
            {
                throw new ChatMessageException($"\"{target}\" is busy in a turn and cannot accept a mid-turn message right now.");
            }

            await targetRuntime.SendPromptAsync(envelope).ConfigureAwait(false);
            return $"Delivered to \"{target}\", which is working on it now.";
        }

        /// <summary>
        /// Counts a send against the caller's limit; false, without counting, when it has used it up.
        /// </summary>
        private bool TryCountSend(string callerKey)
        {
            lock (_rateLock)
            {
                if (!_sends.TryGetValue(callerKey, out var times))
                {
                    _sends[callerKey] = times = new Queue<DateTime>();
                }

                var now = DateTime.UtcNow;
                while (times.Count > 0 && now - times.Peek() > SendWindow)
                {
                    times.Dequeue();
                }

                if (times.Count >= MaxSends) return false;

                times.Enqueue(now);
                return true;
            }
        }
    }

    #endregion
}
