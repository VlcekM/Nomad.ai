using System.Diagnostics;

namespace Nomad.Core.Runtime.Daemon;

/// <summary>
/// Locates and starts the standalone <c>Nomad.Daemon</c> executable in the user's desktop session,
/// detached from <c>Nomad.App</c> so it survives desktop restarts and updates.
/// </summary>
public static class DaemonLauncher
{
    public static string ExecutableName => OperatingSystem.IsWindows() ? "Nomad.Daemon.exe" : "Nomad.Daemon";

    /// <summary>
    /// Finds the daemon executable, preferring a user-local runtime folder outside the app install
    /// directory (so desktop updates never collide with a running daemon binary), then a sibling
    /// <c>daemon/</c> subfolder, then the app folder itself.
    /// </summary>
    public static string? FindExecutable(string? baseDirectory = null)
    {
        var root = baseDirectory ?? AppContext.BaseDirectory;
        var exe = ExecutableName;
        var localDaemonDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Nomad",
            "daemon");

        var candidates = new[]
        {
            Path.Combine(localDaemonDir, exe),
            Path.Combine(root, "daemon", exe),
            Path.Combine(root, exe),
        };

        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        // Dev build convenience: Nomad.App/bin/<Config>/net11.0 -> Nomad.Daemon/bin/<Config>/net11.0
        var dir = new DirectoryInfo(root);
        if (dir.Parent?.Parent?.Parent?.Parent is { } repoRoot)
        {
            var config = dir.Parent.Name;
            var tfm = dir.Name;
            var sibling = Path.Combine(repoRoot.FullName, "Nomad.Daemon", "bin", config, tfm, exe);
            if (File.Exists(sibling))
            {
                return sibling;
            }
        }

        return null;
    }

    /// <summary>
    /// Starts <c>Nomad.Daemon</c> detached from the current process (not in <c>ChildProcessJob</c>).
    /// </summary>
    public static bool TryStart(string pipeName, string? settingsPath = null, string? rawLogPath = null, string? executablePath = null)
    {
        var path = executablePath ?? FindExecutable();
        if (path is null || !File.Exists(path))
        {
            return false;
        }

        var start = new ProcessStartInfo(path)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(path) ?? AppContext.BaseDirectory,
        };
        start.ArgumentList.Add("--pipe");
        start.ArgumentList.Add(pipeName);
        if (!string.IsNullOrWhiteSpace(settingsPath))
        {
            start.ArgumentList.Add("--settings");
            start.ArgumentList.Add(settingsPath);
        }

        if (!string.IsNullOrWhiteSpace(rawLogPath))
        {
            start.ArgumentList.Add("--log");
            start.ArgumentList.Add(rawLogPath);
        }

        using var process = System.Diagnostics.Process.Start(start);
        return process is not null;
    }
}
