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
    #region Locating

    /// <summary>
    /// File name of the daemon executable on this platform.
    /// </summary>
    public static string ExecutableName => OperatingSystem.IsWindows() ? "Nomad.Daemon.exe" : "Nomad.Daemon";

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
            if (File.Exists(candidate)) return candidate;
        }

        return FindDevBuildSibling(root, exe);
    }

    /// <summary>
    /// Dev build convenience: <c>Nomad.App/bin/&lt;Config&gt;/net11.0</c> to <c>Nomad.Daemon/bin/&lt;Config&gt;/net11.0</c>.
    /// </summary>
    private static string? FindDevBuildSibling(string root, string exe)
    {
        var dir = new DirectoryInfo(root);
        if (dir.Parent?.Parent?.Parent?.Parent is not { } repoRoot) return null;

        var config = dir.Parent.Name;
        var tfm = dir.Name;
        var sibling = Path.Combine(repoRoot.FullName, "Nomad.Daemon", "bin", config, tfm, exe);
        return File.Exists(sibling) ? sibling : null;
    }

    #endregion

    #region Staging

    /// <summary>
    /// Name of the file written last into a staged runtime folder to mark it complete.
    /// </summary>
    private const string ReadyMarker = ".ready";

    /// <summary>
    /// User-local runtime root outside both the desktop install folder and Velopack's
    /// <c>%LocalAppData%\Nomad\</c> package root so desktop updates never lock or terminate a running daemon.
    /// </summary>
    public static string DefaultRuntimeRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Nomad-Daemon",
        "runtime");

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
        if (!File.Exists(fullSource)) return fullSource;

        var root = Path.GetFullPath(runtimeRoot ?? DefaultRuntimeRoot);
        if (IsInsideRuntimeRoot(fullSource, root)) return fullSource;

        try
        {
            return StageIntoRuntimeRoot(fullSource, root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return fullSource;
        }
    }

    /// <summary>
    /// Whether the executable already lives under the runtime root, so it needs no staging.
    /// </summary>
    private static bool IsInsideRuntimeRoot(string fullSource, string root)
    {
        var rootWithSeparator = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return fullSource.StartsWith(rootWithSeparator, comparison);
    }

    /// <summary>
    /// Copies the build into its content-hashed folder (unless that is already staged) and returns the staged executable path.
    /// </summary>
    private static string StageIntoRuntimeRoot(string fullSource, string root)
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
            CopySingleFileBuild(fullSource, sourceDir, stagedExe, targetDir);
        }

        File.WriteAllText(readyPath, fingerprint);
        CleanupOldRuntimeDirs(root, targetDir);
        return stagedExe;
    }

    /// <summary>
    /// Copies a single-file daemon executable, plus the native libraries beside it when it lives in its own <c>daemon/</c> subfolder.
    /// </summary>
    private static void CopySingleFileBuild(string fullSource, string sourceDir, string stagedExe, string targetDir)
    {
        CopyFileAtomic(fullSource, stagedExe);

        // If the daemon lives in its own dedicated daemon/ subfolder alongside any native DLLs, copy those too.
        if (!string.Equals(Path.GetFileName(sourceDir), "daemon", StringComparison.OrdinalIgnoreCase)) return;

        foreach (var file in Directory.EnumerateFiles(sourceDir))
        {
            if (string.Equals(file, fullSource, StringComparison.OrdinalIgnoreCase)) continue;

            if (IsNativeLibrary(file)) CopyFileAtomic(file, Path.Combine(targetDir, Path.GetFileName(file)));
        }
    }

    /// <summary>
    /// Whether the file has a native library extension (<c>.dll</c>, <c>.so</c> or <c>.dylib</c>).
    /// </summary>
    private static bool IsNativeLibrary(string file)
    {
        var ext = Path.GetExtension(file);
        return ext.Equals(".dll", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".so", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".dylib", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Names the staged folder after the executable's version and a hash of its content.
    /// </summary>
    private static string ComputeFingerprint(string filePath, string sourceDir, bool isMultiFile)
    {
        var version = ReadFileVersion(filePath);

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendFileHash(hasher, filePath);
        if (isMultiFile) AppendCompanionHashes(hasher, filePath, sourceDir);

        var hash = Convert.ToHexString(hasher.GetHashAndReset())[..12].ToLowerInvariant();
        var cleanVersion = SanitizeSegment(version);
        return string.IsNullOrEmpty(cleanVersion) ? hash : $"{cleanVersion}-{hash}";
    }

    /// <summary>
    /// Reads the file version of the executable, or null when it has none or cannot be read.
    /// </summary>
    private static string? ReadFileVersion(string filePath)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(filePath);
            return string.IsNullOrWhiteSpace(info.FileVersion) ? null : info.FileVersion.Trim();
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Adds the managed assemblies and deps manifest next to a framework-dependent executable to the hash.
    /// </summary>
    private static void AppendCompanionHashes(IncrementalHash hasher, string filePath, string sourceDir)
    {
        // Framework-dependent dev builds share an identical apphost exe across rebuilds; include the
        // managed assemblies and deps manifest so code changes always stage into a fresh folder.
        var stem = Path.GetFileNameWithoutExtension(filePath);
        foreach (var companion in new[] { stem + ".dll", "Nomad.Core.dll", stem + ".deps.json" })
        {
            var companionPath = Path.Combine(sourceDir, companion);
            if (File.Exists(companionPath)) AppendFileHash(hasher, companionPath);
        }
    }

    /// <summary>
    /// Streams the file's content into the hash.
    /// </summary>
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

    /// <summary>
    /// Keeps only the characters that are safe in a folder name.
    /// </summary>
    private static string SanitizeSegment(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";

        var chars = value.Where(c => char.IsLetterOrDigit(c) || c is '.' or '_' or '-').ToArray();
        return new string(chars);
    }

    /// <summary>
    /// Copies every file and subfolder of the source folder into the target folder.
    /// </summary>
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

    /// <summary>
    /// Copies a file through a temporary name so a reader never sees it half written; skips it when the destination is already identical.
    /// </summary>
    private static void CopyFileAtomic(string sourceFile, string destFile)
    {
        if (IsAlreadyCopied(sourceFile, destFile)) return;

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
            DeleteTempFile(temp);
        }
    }

    /// <summary>
    /// Whether the destination exists with the same length and write time as the source.
    /// </summary>
    private static bool IsAlreadyCopied(string sourceFile, string destFile)
    {
        if (!File.Exists(destFile)) return false;

        var srcInfo = new FileInfo(sourceFile);
        var dstInfo = new FileInfo(destFile);
        return srcInfo.Length == dstInfo.Length && srcInfo.LastWriteTimeUtc == dstInfo.LastWriteTimeUtc;
    }

    /// <summary>
    /// Deletes the temporary copy if it is still there, ignoring a failure.
    /// </summary>
    private static void DeleteTempFile(string temp)
    {
        try
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>
    /// Deletes every staged runtime folder except <paramref name="keepDir"/> and those whose daemon is still running.
    /// </summary>
    private static void CleanupOldRuntimeDirs(string runtimeRoot, string keepDir)
    {
        try
        {
            if (!Directory.Exists(runtimeRoot)) return;

            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var keepFull = Path.GetFullPath(keepDir);
            foreach (var dir in Directory.EnumerateDirectories(runtimeRoot))
            {
                if (string.Equals(Path.GetFullPath(dir), keepFull, comparison)) continue;

                if (HasRunningDaemon(dir)) continue;

                TryDeleteDirectory(dir);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Whether the folder's daemon executable is still running.
    /// </summary>
    private static bool HasRunningDaemon(string dir)
    {
        // Never partially delete a runtime folder whose daemon executable is still running (otherwise
        // unlocked companion DLLs like e_sqlite3.dll would be removed out from under the live process).
        var exePath = Path.Combine(dir, ExecutableName);
        return File.Exists(exePath) && IsFileInUse(exePath);
    }

    /// <summary>
    /// Deletes the folder with everything in it, ignoring a failure.
    /// </summary>
    private static void TryDeleteDirectory(string dir)
    {
        try
        {
            Directory.Delete(dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Whether another process holds the file open (a running executable cannot be opened for writing).
    /// </summary>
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

    #endregion

    #region Starting

    /// <summary>
    /// Starts <c>Nomad.Daemon</c> detached from the current process (not in <c>ChildProcessJob</c>).
    /// On Windows, stages the executable into <see cref="DefaultRuntimeRoot"/> before launching so
    /// desktop updates can replace the install directory while the daemon keeps running.
    /// </summary>
    public static bool TryStart(string pipeName, string? settingsPath = null, string? rawLogPath = null, string? executablePath = null)
    {
        var source = executablePath ?? FindExecutable();
        if (source is null || !File.Exists(source)) return false;

        var launchPath = OperatingSystem.IsWindows() ? StageForLaunch(source) : source;
        var start = BuildStartInfo(launchPath, pipeName, settingsPath, rawLogPath);

        using var process = System.Diagnostics.Process.Start(start);
        return process is not null;
    }

    /// <summary>
    /// Describes the detached, windowless daemon process with its command-line arguments.
    /// </summary>
    private static ProcessStartInfo BuildStartInfo(string launchPath, string pipeName, string? settingsPath, string? rawLogPath)
    {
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

        return start;
    }

    #endregion
}
