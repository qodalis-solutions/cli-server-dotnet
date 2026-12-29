using Qodalis.Server.Abstractions.Commands;
using Qodalis.Server.Models;
using Qodalis.Server.Security;

namespace Qodalis.Server.Abstractions.Actions;

/// <summary>The input of <see cref="CommandAction"/>.</summary>
public sealed class CommandActionInput
{
    /// <summary>Raw command lines, run in order.</summary>
    public required IReadOnlyList<string> Commands { get; init; }

    /// <summary>Keep running after a command exits non-zero (default false).</summary>
    public bool ContinueOnError { get; init; }
}

/// <summary>What <see cref="CommandAction"/> answers.</summary>
/// <param name="ExitCode">The first non-zero exit code, 0 when every command passed.</param>
/// <param name="Outputs">The outputs of every command that ran, in order, as one flat list.</param>
/// <param name="Text">Their texts, joined with a newline.</param>
public sealed record CommandActionResult(int ExitCode, IReadOnlyList<CliServerOutput> Outputs, string Text);

/// <summary>
/// The shared command action: runs commands in order as a caller through <see cref="ICliPluginCommandExecutor"/>, stopping at
/// the first non-zero exit code unless <see cref="CommandActionInput.ContinueOnError"/>. A refused command (missing permission,
/// unknown) is an exit code 1 with its text, not an exception.
/// </summary>
public static class CommandAction
{
    /// <summary>Runs the commands of <paramref name="input"/> as <paramref name="caller"/>.</summary>
    public static async Task<CommandActionResult> RunAsync(ICliPluginCommandExecutor executor, CommandActionInput input, QdPrincipal caller,
        CancellationToken cancellationToken = default)
    {
        var exitCode = 0;
        var outputs = new List<CliServerOutput>();
        var texts = new List<string>();
        foreach (var command in input.Commands)
        {
            if (cancellationToken.IsCancellationRequested) break;
            var response = await executor.ExecuteAsync(command, caller, cancellationToken);
            outputs.AddRange(response.Outputs ?? []);
            texts.Add(executor.Text(response));
            if (response.ExitCode == 0) continue;
            if (exitCode == 0) exitCode = response.ExitCode;
            if (!input.ContinueOnError) break;
        }
        return new CommandActionResult(exitCode, outputs, string.Join('\n', texts));
    }
}
