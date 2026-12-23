using System.Buffers;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Nomad.Core.Antigravity;

/// <summary>
/// Stops a background shell command started by Antigravity by terminating its matching child process tree.
/// </summary>
internal static partial class AntigravityProcessKiller
{
    /// <summary>
    /// Snapshot flag requesting all processes in the system.
    /// </summary>
    private const uint Th32csSnapProcess = 0x00000002;

    /// <summary>
    /// Access right needed to read a child process command line.
    /// </summary>
    private const uint ProcessQueryLimitedInformation = 0x1000;

    /// <summary>
    /// Native info class returning a process command line.
    /// </summary>
    private const int ProcessCommandLineInformation = 60;

    /// <summary>
    /// Shell executable names Antigravity launches for <c>run_command</c> on Windows.
    /// </summary>
    private static readonly string[] WindowsShellNames = ["powershell.exe", "pwsh.exe", "cmd.exe"];

    /// <summary>
    /// Terminates the direct shell child of <paramref name="parentPid"/> whose command line matches <paramref name="commandHint"/>.
    /// Returns true only when an unambiguous match is found and killed.
    /// </summary>
    public static bool KillMatchingChild(int parentPid, string? commandHint)
    {
        if (!OperatingSystem.IsWindows() || parentPid <= 0 || string.IsNullOrWhiteSpace(commandHint)) return false;

        var normalizedHint = NormalizeForMatch(commandHint);
        if (normalizedHint.Length == 0) return false;

        var matchedPid = FindMatchingShellChildPid(parentPid, normalizedHint);
        if (matchedPid <= 0) return false;

        return KillTree(matchedPid);
    }

    /// <summary>
    /// Normalizes a command line for substring matching by dropping whitespace, quotes, and backslashes that shells escape differently.
    /// </summary>
    internal static string NormalizeForMatch(string value)
    {
        var chars = new char[value.Length];
        var count = 0;
        foreach (var ch in value)
        {
            if (char.IsWhiteSpace(ch) || ch is '"' or '\'' or '\\') continue;

            chars[count++] = ch;
        }

        return new string(chars, 0, count);
    }

    /// <summary>
    /// Returns the single direct shell child PID matching <paramref name="normalizedHint"/>, or 0 if none or ambiguous.
    /// </summary>
    private static int FindMatchingShellChildPid(int parentPid, string normalizedHint)
    {
        var candidatePids = DirectShellChildren(parentPid);
        var match = 0;
        foreach (var pid in candidatePids)
        {
            var commandLine = CommandLine(pid);
            if (commandLine is null) continue;

            if (!NormalizeForMatch(commandLine).Contains(normalizedHint, StringComparison.Ordinal)) continue;

            if (match != 0) return 0;

            match = pid;
        }

        return match;
    }

    /// <summary>
    /// Kills a process and its descendants, returning false if it already exited or cannot be terminated.
    /// </summary>
    private static bool KillTree(int pid)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            if (process.HasExited) return false;

            process.Kill(entireProcessTree: true);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Lists direct child processes of <paramref name="parentPid"/> running a known Windows shell executable.
    /// </summary>
    private static unsafe List<int> DirectShellChildren(int parentPid)
    {
        var pids = new List<int>();
        var snapshot = CreateToolhelp32Snapshot(Th32csSnapProcess, 0);
        if (snapshot == -1) return pids;

        try
        {
            var entry = new ProcessEntry32 { Size = (uint)sizeof(ProcessEntry32) };
            for (var more = Process32FirstW(snapshot, &entry); more; more = Process32NextW(snapshot, &entry))
            {
                if (entry.ParentProcessId != (uint)parentPid) continue;

                var exe = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(entry.ExeFile);
                if (IsWindowsShell(exe)) pids.Add((int)entry.ProcessId);
            }
        }
        finally
        {
            CloseHandle(snapshot);
        }

        return pids;
    }

    /// <summary>
    /// Whether an executable name is one of the shells Antigravity launches for commands on Windows.
    /// </summary>
    private static bool IsWindowsShell(ReadOnlySpan<char> exe)
    {
        foreach (var name in WindowsShellNames)
        {
            if (exe.Equals(name, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    /// <summary>
    /// Reads a process's command line via <c>NtQueryInformationProcess</c>, or null if inaccessible.
    /// </summary>
    private static unsafe string? CommandLine(int pid)
    {
        var handle = OpenProcess(ProcessQueryLimitedInformation, false, (uint)pid);
        if (handle == 0) return null;

        try
        {
            var size = 8192u;
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var buffer = ArrayPool<byte>.Shared.Rent((int)size);
                try
                {
                    fixed (byte* p = buffer)
                    {
                        var status = NtQueryInformationProcess(handle, ProcessCommandLineInformation, p, (uint)buffer.Length, out var needed);
                        if (status == 0)
                        {
                            var text = (UnicodeString*)p;
                            return text->Buffer == 0 ? null : new string((char*)text->Buffer, 0, text->Length / 2);
                        }

                        if (needed <= buffer.Length) return null;

                        size = needed;
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }

            return null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    /// <summary>
    /// Native <c>PROCESSENTRY32W</c> layout.
    /// </summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private unsafe struct ProcessEntry32
    {
        /// <summary>
        /// Size of the struct in bytes.
        /// </summary>
        public uint Size;

        /// <summary>
        /// Unused legacy field.
        /// </summary>
        public uint Usage;

        /// <summary>
        /// Process identifier.
        /// </summary>
        public uint ProcessId;

        /// <summary>
        /// Unused legacy field.
        /// </summary>
        public nint DefaultHeapId;

        /// <summary>
        /// Unused legacy field.
        /// </summary>
        public uint ModuleId;

        /// <summary>
        /// Number of execution threads.
        /// </summary>
        public uint Threads;

        /// <summary>
        /// Parent process identifier.
        /// </summary>
        public uint ParentProcessId;

        /// <summary>
        /// Base thread priority.
        /// </summary>
        public int BasePriority;

        /// <summary>
        /// Unused legacy field.
        /// </summary>
        public uint Flags;

        /// <summary>
        /// Executable file name.
        /// </summary>
        public fixed char ExeFile[260];
    }

    /// <summary>
    /// Native <c>UNICODE_STRING</c> layout.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString
    {
        /// <summary>
        /// String length in bytes.
        /// </summary>
        public ushort Length;

        /// <summary>
        /// Buffer capacity in bytes.
        /// </summary>
        public ushort MaximumLength;

        /// <summary>
        /// Pointer to UTF-16 text.
        /// </summary>
        public nint Buffer;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint pid);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint CreateToolhelp32Snapshot(uint flags, uint processId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool Process32FirstW(nint snapshot, ProcessEntry32* entry);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool Process32NextW(nint snapshot, ProcessEntry32* entry);

    [LibraryImport("ntdll.dll")]
    private static unsafe partial int NtQueryInformationProcess(nint process, int infoClass, void* info, uint length, out uint returnLength);
}
