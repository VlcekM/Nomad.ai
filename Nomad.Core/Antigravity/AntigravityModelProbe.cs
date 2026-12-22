using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Nomad.Core.Process;
using AgentProcess = System.Diagnostics.Process;

namespace Nomad.Core.Antigravity;

/// <summary>
/// A model Antigravity advertises: its ACP id, display name, and supported thinking levels.
/// </summary>
public sealed record AntigravityModel(string Id, string Name, IReadOnlyList<string> Efforts);

/// <summary>
/// Asks the Antigravity CLI for its model list at startup without opening a session or creating a conversation database.
/// </summary>
public static class AntigravityModelProbe
{
    private static readonly string[] EffortOrder = ["low", "medium", "high", "xhigh", "max"];

    private static readonly (string IdSuffix, string LabelSuffix, string Effort)[] EffortSuffixes =
    [
        ("-low", " (Low)", "low"),
        ("-medium", " (Medium)", "medium"),
        ("-high", " (High)", "high"),
        ("-xhigh", " (XHigh)", "xhigh"),
        ("-max", " (Max)", "max"),
        ("-none", " (None)", ""),
    ];

    /// <summary>
    /// The models the CLI at <paramref name="cliPath"/> lists via <c>agy models</c>, or null when it is not installed, signed
    /// out, or did not answer within <paramref name="timeout"/>.
    /// </summary>
    public static async Task<IReadOnlyList<AntigravityModel>?> ListModelsAsync(
        string? cliPath,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        var exe = AntigravityBackend.ResolveExecutable(cliPath);
        if (exe is null) return null;

        var start = new ProcessStartInfo(exe)
        {
            WorkingDirectory = Path.GetTempPath(),
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        start.ArgumentList.Add("models");

        try
        {
            using var process = AgentProcess.Start(start);
            if (process is null) return null;

            ChildProcessJob.TryAssign(process);
            var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);

            try
            {
                await process.WaitForExitAsync(cancellationToken).WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                TryKill(process);
                return null;
            }
            catch (OperationCanceledException)
            {
                TryKill(process);
                throw;
            }

            await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
            if (process.ExitCode != 0) return null;

            var parsed = Parse(stdoutTask.Result);
            return parsed.Count > 0 ? parsed : null;
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// Parses tab-separated <c>id\tlabel</c> lines from <c>agy models</c>, folding effort-suffixed variants into one entry per
    /// ACP model id while keeping the CLI's own order.
    /// </summary>
    internal static IReadOnlyList<AntigravityModel> Parse(string output)
    {
        var order = new List<string>();
        var entries = new Dictionary<string, (string Name, HashSet<string> Efforts)>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var tab = raw.IndexOf('\t');
            if (tab <= 0 || tab >= raw.Length - 1) continue;

            var id = raw[..tab].Trim();
            var label = raw[(tab + 1)..].Trim();
            if (id.Length == 0 || label.Length == 0) continue;

            var (baseId, baseName, effort) = StripEffort(id, label);
            if (!entries.TryGetValue(baseId, out var entry))
            {
                order.Add(baseId);
                entry = (baseName, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                entries[baseId] = entry;
            }

            if (effort.Length > 0) entry.Efforts.Add(effort);
        }

        return
        [
            .. order.Select(id =>
            {
                var (name, efforts) = entries[id];
                return new AntigravityModel(id, name, OrderEfforts(efforts));
            }),
        ];
    }

    private static (string Id, string Name, string Effort) StripEffort(string id, string label)
    {
        foreach (var (idSuffix, labelSuffix, effort) in EffortSuffixes)
        {
            if (id.EndsWith(idSuffix, StringComparison.OrdinalIgnoreCase)
                && label.EndsWith(labelSuffix, StringComparison.OrdinalIgnoreCase)
                && id.Length > idSuffix.Length
                && label.Length > labelSuffix.Length)
            {
                return (id[..^idSuffix.Length], label[..^labelSuffix.Length], effort);
            }
        }

        return (id, label, "");
    }

    private static IReadOnlyList<string> OrderEfforts(HashSet<string> efforts)
    {
        if (efforts.Count == 0) return [];

        var ordered = new List<string>(efforts.Count);
        foreach (var effort in EffortOrder)
        {
            if (efforts.Contains(effort)) ordered.Add(effort);
        }

        foreach (var effort in efforts)
        {
            if (!ordered.Contains(effort, StringComparer.OrdinalIgnoreCase)) ordered.Add(effort);
        }

        return ordered;
    }

    private static void TryKill(AgentProcess process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
        }
    }
}
