using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Models;
using Qodalis.Server.Plugin.Admin.Services;
using Qodalis.Server.Security;

namespace Qodalis.Server.Plugin.Admin.Commands;

// Shared pieces of the admin sub-commands' output (output v2), as the Node server's admin-output.ts
public sealed partial class CliAdminCommandProcessor
{
    /// <summary>
    /// The JSON of a route's payload (<c>--json</c> of the commands that gained it): as the route writes it (nulls
    /// kept), indented with two spaces like <c>JSON.stringify(x, null, 2)</c>.
    /// </summary>
    internal static readonly JsonSerializerOptions RouteJson = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static string RouteJsonText(object? value) =>
        value is JsonNode node ? node.ToJsonString(RouteJson) : JsonSerializer.Serialize(value, RouteJson);

    /// <summary><c>--yes</c> / <c>-y</c>: answers the confirm of a command that changes or removes something.</summary>
    private static CliCommandParameterDescriptor YesParam(string what) => new()
    {
        Name = "yes", Aliases = ["y"], Description = $"{what} without asking", Type = CommandParameterType.Boolean,
    };

    private static readonly CliCommandParameterDescriptor DryRunParam = new()
    {
        Name = "dry-run",
        Description = "Show the plan (what else is installed, updated or affected) and change nothing",
        Type = CommandParameterType.Boolean,
    };

    /// <summary>Whether the caller has <paramref name="permission"/> (anyone on a server without sign-in).</summary>
    private static bool CallerCan(IServiceProvider services, string permission) =>
        services.GetService<IHttpContextAccessor>().GetQdPrincipal() is not { } principal || principal.Can(permission);

    /// <summary>
    /// Asks <paramref name="message"/> (flag <c>yes</c>); <c>-y</c> and each of <paramref name="alsoYes"/> given on the
    /// command line answer yes too. With <paramref name="defaultYes"/> a request that cannot answer goes ahead; without
    /// it, it needs <c>--yes</c> (the confirm throws).
    /// </summary>
    private static async Task<bool> Confirmed(ICliOutput output, CliProcessCommand command, string message, bool defaultYes = false,
        params string[] alsoYes)
    {
        if (new[] { "y" }.Concat(alsoYes).Any(f => Flag(command, f))) return true;
        return await output.ConfirmAsync(message, defaultYes ? true : null, flag: "yes");
    }

    /// <summary>The hint under a refused install: <c>--no-deps</c> installs it alone.</summary>
    private static string? ConflictHint(ConsoleMarketplaceException ex) =>
        ex.Details?["code"] is JsonValue code && code.TryGetValue<string>(out var c) && c == "dependency-conflict"
            ? "Install it alone with --no-deps (it then waits for its dependencies)."
            : null;

    /// <summary>
    /// The text of a refusal: <c>Error: &lt;reason&gt;</c>, a line <c>  &lt;key&gt;: &lt;message&gt;</c> per setting
    /// refused, then the hint when one applies.
    /// </summary>
    private static string RefusalText(ConsoleMarketplaceException ex, Func<ConsoleMarketplaceException, string?>? hint = null)
    {
        var lines = new List<string> { $"Error: {ex.Message}" };
        lines.AddRange((ex.Errors ?? new Dictionary<string, string>()).Select(e => $"  {e.Key}: {e.Value}"));
        if (hint?.Invoke(ex) is { } extra) lines.Add(extra);
        return string.Join('\n', lines);
    }

    /// <summary>Runs a plugin store call: a refusal becomes one error text (see <see cref="RefusalText"/>) and exit code 1.</summary>
    private static async Task<int> StoreCall(ICliOutput output, Func<Task<int>> call, Func<ConsoleMarketplaceException, string?>? hint = null)
    {
        try
        {
            return await call();
        }
        catch (ConsoleMarketplaceException ex)
        {
            output.Error(RefusalText(ex, hint));
            return 1;
        }
    }

    /// <summary>
    /// Runs a store change under a progress <paramref name="label"/>: done with <paramref name="done"/>'s line, or
    /// failed with the refusal (exit code 1, <c>Failed</c> true). <paramref name="quiet"/> (<c>--json</c>): no progress,
    /// a refusal is one error text.
    /// </summary>
    private static async Task<(T? Result, bool Failed)> UnderProgress<T>(ICliOutput output, string label, Func<Task<T>> call, Func<T, string> done,
        bool quiet, Func<ConsoleMarketplaceException, string?>? hint = null) where T : class
    {
        if (quiet)
        {
            try
            {
                return (await call(), false);
            }
            catch (ConsoleMarketplaceException ex)
            {
                output.Error(RefusalText(ex, hint));
                return (null, true);
            }
        }
        var progress = output.Progress(label);
        try
        {
            var result = await call();
            progress.Done(done(result));
            return (result, false);
        }
        catch (ConsoleMarketplaceException ex)
        {
            progress.Fail(RefusalText(ex, hint));
            return (null, true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            progress.Fail($"Error: {ex.Message}");
            throw;
        }
    }

    /// <summary>The callout of a change that runs after a restart.</summary>
    private const string RestartTitle = "Restart required";
    private const string RestartText = "Restart the server to apply it: admin restart (or the Console).";
    private static CliAction RestartAction => new() { Label = "Restart", Command = "admin restart" };

    /// <summary>Whether the server can restart itself (the <c>admin restart</c> command exists).</summary>
    private static bool CanRestart(IServiceProvider services) =>
        services.GetService<Qodalis.Server.Abstractions.Restart.IQdServerRestart>() != null;

    /// <summary><c>source</c> as people read it: <c>marketplace</c> is the plugin store.</summary>
    private static string SourceText(string? source) =>
        string.IsNullOrEmpty(source) ? "-" : source == "marketplace" ? "plugin store" : source;

    /// <summary>Tones of the status of a plugin in the plugin store (search, info).</summary>
    private static readonly Dictionary<string, string> StoreStatusTones = new()
    {
        ["installed"] = CliTones.Success,
        ["update available"] = CliTones.Warning,
        ["installable"] = CliTones.Info,
        ["blocked"] = CliTones.Error,
        ["in code"] = CliTones.Muted,
    };

    /// <summary>Writes the actions when there are some.</summary>
    private static void WriteActions(ICliOutput output, List<CliAction> actions)
    {
        if (actions.Count > 0) output.Actions(actions);
    }

    /// <summary>An ISO 8601 text as a date-time cell (normalized to milliseconds UTC), the text itself when it does not parse, null when empty.</summary>
    private static object? IsoTime(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time) ? time : text;
    }

    private static bool BoolOf(JsonNode? node) => node is JsonValue v && v.TryGetValue<bool>(out var b) && b;
}
