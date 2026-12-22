using Nomad.Core.Protocol;

namespace Nomad.Core.Agents;

/// <summary>
/// Asks Claude Code for its model list without a chat: starts the CLI, reads the list from its initialize answer and stops it, so the
/// model chips know a new model before the first message.
/// </summary>
public static class ClaudeModelProbe
{
    /// <summary>
    /// The models the CLI at <paramref name="cliPath"/> lists, or null when it did not answer within <paramref name="timeout"/> (not
    /// installed, signed out, offline). It runs in the temp folder and sends no prompt, so it leaves no chat behind.
    /// </summary>
    public static async Task<IReadOnlyList<ModelInfo>?> ListModelsAsync(string? cliPath, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var answer = new TaskCompletionSource<IReadOnlyList<ModelInfo>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var backend = new ClaudeCodeBackend();
        backend.EventReceived += e =>
        {
            if (e is AccountInfoEvent info)
            {
                answer.TrySetResult(info.Models);
            }
        };

        try
        {
            await backend.StartAsync(new AgentStartOptions
            {
                WorkingDirectory = Path.GetTempPath(),
                CliPath = cliPath,
                SuggestNewChats = false,
            }, cancellationToken).ConfigureAwait(false);

            return await answer.Task.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }
}
