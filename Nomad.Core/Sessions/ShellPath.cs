namespace Nomad.Core.Sessions;

/// <summary>
/// Folders the CLI records in Git Bash's spelling: a <c>cd /r/Mato/x</c> in its Bash tool makes later records' <c>cwd</c>
/// <c>/r/Mato/x</c>, which on Windows is <c>R:\Mato\x</c>.
/// </summary>
public static class ShellPath
{
    /// <summary>
    /// The path as Windows spells it (<c>/r/Mato/x</c> → <c>R:\Mato\x</c>); anything else, and every path off Windows, as it is.
    /// </summary>
    public static string? Native(string? path) => OperatingSystem.IsWindows() ? FromGitBash(path) : path;

    /// <summary>
    /// A Git Bash drive path (<c>/r</c>, <c>/r/…</c>) as a Windows one; anything else as it is.
    /// </summary>
    public static string? FromGitBash(string? path)
    {
        if (path is not { Length: >= 2 } || path[0] != '/' || !char.IsAsciiLetter(path[1])) return path;
        if (path.Length > 2 && path[2] != '/') return path;

        var rest = path.Length > 3 ? path[3..].Replace('/', '\\') : "";
        return $"{char.ToUpperInvariant(path[1])}:\\{rest}";
    }
}
