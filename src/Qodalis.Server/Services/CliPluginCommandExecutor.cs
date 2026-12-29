using System.Text.Json;
using System.Text.RegularExpressions;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Commands;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Mcp;
using Qodalis.Server.Models;
using Qodalis.Server.Security;

namespace Qodalis.Server.Services;

/// <summary>
/// The server's <see cref="ICliPluginCommandExecutor"/>: parses the raw command line, checks the caller's permissions
/// (<c>commands:execute</c> and those of the processor chain) and runs it through <see cref="ICliCommandExecutorService"/> inside
/// <see cref="QdCallerScope"/>, so the command sees the caller as it would in a request. The executor service publishes
/// <c>command:executed</c> (with the caller as <c>userId</c> and <c>actor</c>) and counts the run, as for any other caller.
/// </summary>
public sealed partial class CliPluginCommandExecutor(ICliCommandRegistry registry, ICliCommandExecutorService executor) : ICliPluginCommandExecutor
{
    [GeneratedRegex(@"^--?([A-Za-z][\w-]*)(?:=([\s\S]*))?$", RegexOptions.CultureInvariant)]
    private static partial Regex FlagPattern();

    /// <summary>A word that starts another flag (a negative number such as <c>-5</c> does not).</summary>
    [GeneratedRegex(@"^--?[A-Za-z]", RegexOptions.CultureInvariant)]
    private static partial Regex FlagStartPattern();

    /// <summary>
    /// Parses a raw command line the way the web terminal sends it (the values are JSON elements, as the HTTP API and MCP deliver them):
    /// <list type="bullet">
    /// <item>The leading words that name sub-commands are the chain; the first word that does not (a flag, a value) ends it, so a
    /// sub-command's name after that is a positional.</item>
    /// <item>A flag is read by the <c>Parameters</c> of the processors along the chain (by name or alias; an alias is stored under the
    /// parameter's name). A <b>boolean</b> flag never takes the next word: <c>--yes nightly</c> leaves <c>nightly</c> a positional;
    /// <c>--yes=false</c> / <c>--yes=true</c> set it explicitly, as real booleans.</item>
    /// <item>Any other flag, declared or not, takes the next word as its value unless that word starts another flag; <c>-5</c> and
    /// <c>-0.5</c> are values. At the end of the line, or before another flag, it is <c>true</c>. <c>--name=value</c> always sets
    /// <c>value</c>. Values stay strings (the server does not coerce them for the HTTP path either).</item>
    /// <item><c>--</c> ends flag parsing: everything after it is a positional.</item>
    /// <item>Words are split as a shell does, so a quoted word with spaces stays one word.</item>
    /// </list>
    /// <see cref="CliProcessCommand.RawCommand"/> stays the line as given (trimmed).
    /// </summary>
    public static CliProcessCommand Parse(ICliCommandRegistry registry, string raw)
    {
        var words = QdValueHelpers.SplitShellWords(raw);
        var name = words.Count > 0 ? words[0] : "";
        words = words.Count > 0 ? words[1..] : words;
        var chain = new List<string>();
        var positionals = new List<string>();
        var args = new Dictionary<string, object>();
        var root = registry.FindProcessor(name);
        var descriptors = new List<ICliCommandParameterDescriptor>(root?.Parameters ?? []);
        var processor = root;
        var i = 0;
        for (; i < words.Count && !words[i].StartsWith('-'); i++)
        {
            var sub = CliCommandNames.Find(processor?.Processors, words[i]);
            if (sub == null) break;
            chain.Add(words[i]);
            processor = sub;
            descriptors.AddRange(sub.Parameters ?? []);
        }

        static string Strip(string flag) => flag.TrimStart('-').ToLowerInvariant();
        ICliCommandParameterDescriptor? Describe(string flag) => descriptors.FirstOrDefault(d =>
            string.Equals(d.Name, flag, StringComparison.OrdinalIgnoreCase) || (d.Aliases ?? []).Any(a => Strip(a) == flag.ToLowerInvariant()));

        for (; i < words.Count; i++)
        {
            if (words[i] == "--")
            {
                positionals.AddRange(words.Skip(i + 1));
                break;
            }
            var flag = FlagPattern().Match(words[i]);
            if (!flag.Success)
            {
                positionals.Add(words[i]);
                continue;
            }
            var descriptor = Describe(flag.Groups[1].Value);
            var key = descriptor?.Name ?? flag.Groups[1].Value;
            var explicitValue = flag.Groups[2].Success ? flag.Groups[2].Value : null;
            if (descriptor?.Type == CommandParameterType.Boolean)
            {
                args[key] = explicitValue == null ? Element(true)
                    : explicitValue.Equals("false", StringComparison.OrdinalIgnoreCase) ? Element(false)
                    : explicitValue.Equals("true", StringComparison.OrdinalIgnoreCase) ? Element(true)
                    : Element(explicitValue);
            }
            else if (explicitValue != null) args[key] = Element(explicitValue);
            else if (i + 1 < words.Count && words[i + 1] != "--" && !FlagStartPattern().IsMatch(words[i + 1])) args[key] = Element(words[++i]);
            else args[key] = Element(true);
        }

        var value = string.Join(' ', positionals);
        var command = new CliProcessCommand
        {
            Command = name,
            ChainCommands = chain,
            RawCommand = raw.Trim(),
            Positionals = positionals,
            Value = value,
            Args = args,
        };
        return command;
    }

    private static JsonElement Element<T>(T value) => JsonSerializer.SerializeToElement(value);

    private List<string> Required(CliProcessCommand command) =>
        [QdRoutePolicy.CommandsExecute, .. CliCommandPermissions.RequiredFor(registry, command.Command, command.ChainCommands)
            .Where(p => !string.Equals(p, QdRoutePolicy.CommandsExecute, StringComparison.OrdinalIgnoreCase))];

    /// <inheritdoc />
    public IReadOnlyList<string> RequiredPermissions(string rawCommand) => Required(Parse(registry, rawCommand));

    /// <inheritdoc />
    public string Text(CliServerResponse response) => QdMcpServer.RenderText(response.Outputs ?? []);

    /// <inheritdoc />
    public async Task<CliServerResponse> ExecuteAsync(string rawCommand, QdPrincipal caller, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var command = Parse(registry, rawCommand);
        var missing = CliPluginCommandAccess.MissingPermissions(Required(command), caller.Permissions);
        if (missing.Count > 0)
        {
            return new CliServerResponse
            {
                ExitCode = 1,
                Outputs = [new TextOutput { Value = $"permission_denied: {string.Join(", ", missing)}", Style = "error" }],
            };
        }
        using var scope = QdCallerScope.Begin(caller);
        return await executor.ExecuteAsync(command, cancellationToken);
    }
}
