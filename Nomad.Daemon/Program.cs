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

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        // An agent (Antigravity, Codex) started this copy as its chat-tools bridge: relay stdio to the daemon's pipe.
        if (args is [ChatBridge.Argument, var bridgePipe, var bridgeChatKey])
        {
            return ChatBridge.Relay(bridgePipe, bridgeChatKey);
        }

        SavedPath.Refresh();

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
                    if (!string.IsNullOrWhiteSpace(candidate))
                    {
                        pipeName = candidate;
                    }

                    break;
                case "--settings":
                    settingsPath = Path.GetFullPath(Next());
                    break;
                case "--log":
                    rawLogPath = Path.GetFullPath(Next());
                    break;
            }
        }

        using var singleInstance = new Mutex(initiallyOwned: true, name: @"Local\Nomad.Daemon." + pipeName, out var createdNew);
        if (!createdNew)
        {
            return 0;
        }

        settingsPath ??= SettingsStore.DefaultPath;

        var settings = SettingsStore.Load(settingsPath);
        OpenCodeServer.CliPath = settings.OpenCodePath;
        CodexServer.CliPath = settings.CodexPath;
        AntigravityBackend.CliPath = settings.AntigravityPath;

        var settingsDirectory = Path.GetDirectoryName(Path.GetFullPath(settingsPath)) ?? AppContext.BaseDirectory;
        var store = new SessionStore(cachePath: Path.Combine(settingsDirectory, "sessions-cache.json"));

        using var shutdownCts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            shutdownCts.Cancel();
        };

        await using var host = new SessionHost(store, rawLogPath);
        var desk = new DaemonAgentDesk(host);
        ChatTools.Directory = new DaemonChatDirectory(host);
        AgentTools.Desk = desk;
        ChatBridge.Listen();

        await using var hub = new DaemonHubService(host, store, settingsPath);
        await hub.StartAsync().ConfigureAwait(false);

        await using var server = new DaemonPipeServer(host, pipeName, onShutdownRequested: () => shutdownCts.Cancel(), hub: hub);
        desk.Server = server;
        server.Start();

        try
        {
            await Task.Delay(Timeout.Infinite, shutdownCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        // Stop sessions first so connected desktop clients receive ProcessExitedEvent before the pipe closes.
        await host.ShutdownAllAsync().ConfigureAwait(false);
        return 0;
    }

    private sealed class DaemonAgentDesk(ISessionHost host) : IAgentDesk
    {
        public DaemonPipeServer? Server { get; set; }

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

        public Task ShowFileAsync(string callerKey, string path, string? caption)
        {
            var runtime = host.Find(callerKey);
            if (runtime is SessionRuntime sr)
            {
                var label = string.IsNullOrWhiteSpace(caption) ? Path.GetFileName(path) : $"{caption} ({Path.GetFileName(path)})";
                sr.Transcript.RecordNotice($"Sent file: {label}");
            }

            Server?.BroadcastShowFile(callerKey, runtime?.SessionId, path, caption);
            return Task.CompletedTask;
        }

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

    private sealed class DaemonChatDirectory(ISessionHost host) : IChatDirectory
    {
        private const int MaxSends = 10;
        private static readonly TimeSpan SendWindow = TimeSpan.FromMinutes(5);
        private readonly Lock _rateLock = new();
        private readonly Dictionary<string, Queue<DateTime>> _sends = new(StringComparer.Ordinal);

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

            var senderInfo = sender is { SessionId: { } sid }
                ? new ChatInfo(sid, sid, sender.DisplayName, sender.WorkingDirectory, sender.IsTurnRunning ? "working" : "idle")
                : null;
            var envelope = ChatTools.Envelope(senderInfo, message);

            try
            {
                if (targetRuntime.IsTurnRunning && targetRuntime.CanSteer)
                {
                    await targetRuntime.SteerAsync(envelope, null, Guid.NewGuid().ToString()).ConfigureAwait(false);
                    return $"Delivered into \"{target}\"'s running turn: it reads it at its next step.";
                }

                if (targetRuntime is SessionRuntime sr)
                {
                    sr.AutoDrainQueueWhenIdle = true;
                    var queued = await sr.EnqueueOrSendAsync(envelope, from: senderInfo?.Title).ConfigureAwait(false);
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
            catch (ChatMessageException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new ChatMessageException($"\"{target}\" could not be sent the message: {ex.Message}");
            }
        }

        public async Task<string> EndGoalAsync(string? callerKey, string reason)
        {
            if (string.IsNullOrWhiteSpace(callerKey) || host.Find(callerKey) is not SessionRuntime runtime)
            {
                throw new ChatMessageException("Nomad can't find this chat to end its goal. Tell the user to send /goal clear.");
            }

            return await runtime.EndGoalFromAgentAsync(reason).ConfigureAwait(false);
        }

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

                if (times.Count >= MaxSends)
                {
                    return false;
                }

                times.Enqueue(now);
                return true;
            }
        }
    }
}
