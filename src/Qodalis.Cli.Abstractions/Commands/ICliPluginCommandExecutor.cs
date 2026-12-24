using Qodalis.Cli.Models;
using Qodalis.Cli.Security;

namespace Qodalis.Cli.Abstractions.Commands;

/// <summary>
/// Runs terminal commands for a plugin (the flows plugin, runtime jobs) as a caller the plugin names. A DI singleton,
/// there before any plugin registers.
/// </summary>
public interface ICliPluginCommandExecutor
{
    /// <summary>
    /// Runs a raw command line (<c>echo hello --flag</c>) as <paramref name="caller"/>, who is also the ambient caller
    /// (<see cref="CliCallerScope"/>) while it runs. Answers exit code 1 and the text <c>permission_denied: &lt;missing,
    /// comma separated&gt;</c> without running anything when the caller lacks a permission, and exit code 1 for an unknown
    /// or blocked command.
    /// </summary>
    Task<CliServerResponse> ExecuteAsync(string rawCommand, CliPrincipal caller, CancellationToken cancellationToken = default);

    /// <summary><c>commands:execute</c> and the <see cref="ICliCommandProcessor.RequiredPermissions"/> of the command's processor chain.</summary>
    IReadOnlyList<string> RequiredPermissions(string rawCommand);

    /// <summary>The plain text of a response, as the MCP command tools return it.</summary>
    string Text(CliServerResponse response);
}

/// <summary>The permission check of <see cref="ICliPluginCommandExecutor"/>.</summary>
public static class CliPluginCommandAccess
{
    /// <summary>
    /// The permissions of <paramref name="required"/> that <paramref name="granted"/> does not cover (the server's matcher:
    /// a trailing <c>*</c>, renamed permissions).
    /// </summary>
    public static IReadOnlyList<string> MissingPermissions(IEnumerable<string> required, IEnumerable<string>? granted) =>
        CliPermissionMatcher.Missing(granted, required);
}
