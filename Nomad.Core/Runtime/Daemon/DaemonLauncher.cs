using System.Diagnostics;
using System.Security.Cryptography;

namespace Nomad.Core.Runtime.Daemon;

/// <summary>
/// Locates, stages into an update-safe runtime folder, and starts the standalone <c>Nomad.Daemon</c>
/// executable detached from <c>Nomad.App</c> so desktop restarts and updates never collide with a
/// running daemon binary.
/// </summary>
public static class DaemonLauncher
{
    private const string ReadyMarker = ".ready";

    public static string ExecutableName => OperatingSystem.IsWindows() ? "Nomad.Daemon.exe" : "Nomad.Daemon";

    /// <summary>
    /// User-local runtime root outside both the desktop install folder and Velopack's
    /// <c>%LocalAppData%\Nomad\</c> package root so desktop updates never lock or terminate a running daemon.
    /// </summary>
    public static string DefaultRuntimeRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Nomad-Daemon",
        "runtime");

    /// <summary>
    /// Finds the bundled daemon executable shipped with (or built beside) <c>Nomad.App</c>.
    /// </summary>
    public static string? FindExecutable(string? baseDirectory = null)
    {
        var root = baseDirectory ?? AppContext.BaseDirectory;
        var exe = ExecutableName;

        var candidates = new[]
        {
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
    /// Copies the daemon executable (and companion runtime files for non-single-file builds) into a
    /// content-hashed folder under <paramref name="runtimeRoot"/> so Windows file locks on a running
    /// daemon never block desktop app updates. Returns the staged executable path, or
    /// <paramref name="sourceExecutable"/> if staging is unnecessary or fails.
    /// </summary>
    public static string StageForLaunch(string sourceExecutable, string? runtimeRoot = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceExecutable);
        var fullSource = Path.GetFullPath(sourceExecutable);
        if (!File.Exists(fullSource))
        {
            return fullSource;
        }

        var root = Path.GetFullPath(runtimeRoot ?? DefaultRuntimeRoot);
        var rootWithSep = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        if (fullSource.StartsWith(rootWithSep, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            return fullSource;
        }

        try
        {
            var sourceDir = Path.GetDirectoryName(fullSource)!;
            var exeName = Path.GetFileName(fullSource);
            var isMultiFile = File.Exists(Path.Combine(sourceDir, Path.GetFileNameWithoutExtension(exeName) + ".deps.json"));
            var fingerprint = ComputeFingerprint(fullSource, sourceDir, isMultiFile);
            var targetDir = Path.Combine(root, fingerprint);
            var stagedExe = Path.Combine(targetDir, exeName);
            var readyPath = Path.Combine(targetDir, ReadyMarker);

            if (File.Exists(stagedExe) && File.Exists(readyPath))
            {
                CleanupOldRuntimeDirs(root, targetDir);
                return stagedExe;
            }

            Directory.CreateDirectory(targetDir);

            if (isMultiFile)
            {
                CopyDirectoryContents(sourceDir, targetDir);
            }
            else
            {
                CopyFileAtomic(fullSource, stagedExe);
                // If the daemon lives in its own dedicated daemon/ subfolder alongside any native DLLs, copy those too.
                if (string.Equals(Path.GetFileName(sourceDir), "daemon", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var file in Directory.EnumerateFiles(sourceDir))
                    {
                        if (string.Equals(file, fullSource, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        var ext = Path.GetExtension(file);
                        if (ext.Equals(".dll", StringComparison.OrdinalIgnoreCase)
                            || ext.Equals(".so", StringComparison.OrdinalIgnoreCase)
                            || ext.Equals(".dylib", StringComparison.OrdinalIgnoreCase))
                        {
                            CopyFileAtomic(file, Path.Combine(targetDir, Path.GetFileName(file)));
                        }
                    }
                }
            }

            File.WriteAllText(readyPath, fingerprint);
            CleanupOldRuntimeDirs(root, targetDir);
            return stagedExe;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return fullSource;
        }
    }

    /// <summary>
    /// Starts <c>Nomad.Daemon</c> detached from the current process (not in <c>ChildProcessJob</c>).
    /// On Windows, stages the executable into <see cref="DefaultRuntimeRoot"/> before launching so
    /// desktop updates can replace the install directory while the daemon keeps running.
    /// </summary>
    public static bool TryStart(string pipeName, string? settingsPath = null, string? rawLogPath = null, string? executablePath = null)
    {
        var source = executablePath ?? FindExecutable();
        if (source is null || !File.Exists(source))
        {
            return false;
        }

        var launchPath = OperatingSystem.IsWindows() ? StageForLaunch(source) : source;
        var start = new ProcessStartInfo(launchPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(launchPath) ?? AppContext.BaseDirectory,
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

    private static string ComputeFingerprint(string filePath, string sourceDir, bool isMultiFile)
    {
        string? version = null;
        try
        {
            var info = FileVersionInfo.GetVersionInfo(filePath);
            version = string.IsNullOrWhiteSpace(info.FileVersion) ? null : info.FileVersion.Trim();
        }
        catch (Exception)
        {
        }

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendFileHash(hasher, filePath);

        if (isMultiFile)
        {
            // Framework-dependent dev builds share an identical apphost exe across rebuilds; include the
            // managed assemblies and deps manifest so code changes always stage into a fresh folder.
            var stem = Path.GetFileNameWithoutExtension(filePath);
            foreach (var companion in new[] { stem + ".dll", "Nomad.Core.dll", stem + ".deps.json" })
            {
                var companionPath = Path.Combine(sourceDir, companion);
                if (File.Exists(companionPath))
                {
                    AppendFileHash(hasher, companionPath);
                }
            }
        }

        var hash = Convert.ToHexString(hasher.GetHashAndReset())[..12].ToLowerInvariant();
        var cleanVersion = SanitizeSegment(version);
        return string.IsNullOrEmpty(cleanVersion) ? hash : $"{cleanVersion}-{hash}";
    }

    private static void AppendFileHash(IncrementalHash hasher, string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var buffer = new byte[64 * 1024];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            hasher.AppendData(buffer, 0, read);
        }
    }

    private static string SanitizeSegment(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "";
        }

        var chars = value.Where(c => char.IsLetterOrDigit(c) || c is '.' or '_' or '-').ToArray();
        return new string(chars);
    }

    private static void CopyDirectoryContents(string sourceDir, string targetDir)
    {
        Directory.CreateDirectory(targetDir);
        foreach (var file in Directory.EnumerateFiles(sourceDir))
        {
            CopyFileAtomic(file, Path.Combine(targetDir, Path.GetFileName(file)));
        }

        foreach (var subDir in Directory.EnumerateDirectories(sourceDir))
        {
            CopyDirectoryContents(subDir, Path.Combine(targetDir, Path.GetFileName(subDir)));
        }
    }

    private static void CopyFileAtomic(string sourceFile, string destFile)
    {
        if (File.Exists(destFile))
        {
            var srcInfo = new FileInfo(sourceFile);
            var dstInfo = new FileInfo(destFile);
            if (srcInfo.Length == dstInfo.Length && srcInfo.LastWriteTimeUtc == dstInfo.LastWriteTimeUtc)
            {
                return;
            }
        }

        var temp = $"{destFile}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.Copy(sourceFile, temp, overwrite: true);
            File.Move(temp, destFile, overwrite: true);
        }
        catch (IOException) when (File.Exists(destFile))
        {
            // Another launcher may have already staged or locked the same immutable content-hashed file.
        }
        finally
        {
            try
            {
                if (File.Exists(temp))
                {
                    File.Delete(temp);
                }
            }
            catch (IOException)
            {
            }
        }
    }

    private static void CleanupOldRuntimeDirs(string runtimeRoot, string keepDir)
    {
        try
        {
            if (!Directory.Exists(runtimeRoot))
            {
                return;
            }

            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var keepFull = Path.GetFullPath(keepDir);
            var exeName = ExecutableName;
            foreach (var dir in Directory.EnumerateDirectories(runtimeRoot))
            {
                if (string.Equals(Path.GetFullPath(dir), keepFull, comparison))
                {
                    continue;
                }

                // Never partially delete a runtime folder whose daemon executable is still running (otherwise
                // unlocked companion DLLs like e_sqlite3.dll would be removed out from under the live process).
                var exePath = Path.Combine(dir, exeName);
                if (File.Exists(exePath) && IsFileInUse(exePath))
                {
                    continue;
                }

                try
                {
                    Directory.Delete(dir, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static bool IsFileInUse(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }
}
