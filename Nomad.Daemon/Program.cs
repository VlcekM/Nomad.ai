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
        var resolveTitle = DaemonChatDirectory.CreateTitleResolver(store, settingsPath);
        var desk = new DaemonAgentDesk(host, resolveTitle);
        var chatDirectory = new DaemonChatDirectory(host, resolveTitle, settingsPath);
        ChatTools.Directory = chatDirectory;
        AgentTools.Desk = desk;
        ChatBridge.Listen();

        await using var hub = new DaemonHubService(host, store, settingsPath);
        chatDirectory.MutateSettings = mutate => hub.MutateSettings(mutate);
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
    private sealed class DaemonAgentDesk(ISessionHost host, Func<string, string, string?, string> resolveTitle) : IAgentDesk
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
            var title = runtime.SessionId is { } sid ? resolveTitle(sid, runtime.Backend, runtime.WorkingDirectory) : id;
            var info = new ChatInfo(id, title, runtime.DisplayName, runtime.WorkingDirectory, runtime.IsTurnRunning ? "working" : "idle");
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
}
