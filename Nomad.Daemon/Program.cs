using Nomad.Core.Antigravity;
using Nomad.Core.Codex;
using Nomad.Core.OpenCode;
using Nomad.Core.Runtime;
using Nomad.Core.Runtime.Daemon;
using Nomad.Core.Sessions;
using Nomad.Core.Settings;

namespace Nomad.Daemon;

internal static class Program
{
    public static async Task<int> Main(string[] args)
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
        await using var server = new DaemonPipeServer(host, pipeName, onShutdownRequested: () => shutdownCts.Cancel());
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
}
