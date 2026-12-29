using System.Globalization;
using System.Text.Json;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Insights;
using Qodalis.Server.Models;
using Qodalis.Server.Services;

namespace Qodalis.Server.Plugin.Aws.Processors;

/// <summary>
/// Shared helpers of the aws commands on output v2 (<see cref="ICliOutputCommandProcessor.HandleOutputAsync"/>),
/// the same as the Node server's <c>plugins/aws/src/utils/output-helpers.ts</c>.
/// </summary>
internal static class AwsOutput
{
    /// <summary>The <c>--output</c> (<c>-o</c>) parameter of a list command: table (default), json or text.</summary>
    public static CliCommandParameterDescriptor OutputParameter(string description = "Output format (table|json|text)") => new()
    {
        Name = "output",
        Aliases = ["-o"],
        Description = description,
        Type = CommandParameterType.String,
        DefaultValue = "table",
    };

    /// <summary>A parameter with one alias.</summary>
    public static CliCommandParameterDescriptor Param(string name, string alias, string description,
        CommandParameterType type = CommandParameterType.String, string? defaultValue = null, bool required = false) => new()
    {
        Name = name,
        Aliases = [alias],
        Description = description,
        Type = type,
        DefaultValue = defaultValue,
        Required = required,
    };

    /// <summary>The <c>--region</c> (<c>-r</c>) override.</summary>
    public static CliCommandParameterDescriptor RegionParameter() => new()
    {
        Name = "region",
        Aliases = ["-r"],
        Description = "AWS region override",
        Type = CommandParameterType.String,
    };

    /// <summary>The <c>--profile</c> (<c>-p</c>) override.</summary>
    public static CliCommandParameterDescriptor ProfileParameter() => new()
    {
        Name = "profile",
        Aliases = ["-p"],
        Description = "AWS profile name from ~/.aws/credentials",
        Type = CommandParameterType.String,
    };

    /// <summary>The <c>--dry-run</c> flag.</summary>
    public static CliCommandParameterDescriptor DryRunParameter(string description) => new()
    {
        Name = "dry-run",
        Description = description,
        Type = CommandParameterType.Boolean,
    };

    /// <summary>A client for the command's <c>--region</c> and <c>--profile</c> overrides.</summary>
    public static T Client<T>(Services.AwsCredentialManager credentials, CliProcessCommand command) where T : Amazon.Runtime.AmazonServiceClient =>
        credentials.GetClient<T>(Arg(command, "region"), Arg(command, "profile"));

    /// <summary>The <c>--yes</c> (<c>-y</c>) parameter of a destructive command.</summary>
    public static CliCommandParameterDescriptor YesParameter(string description) => new()
    {
        Name = "yes",
        Aliases = ["y"],
        Description = description,
        Type = CommandParameterType.Boolean,
    };

    /// <summary>The <c>--output</c> of a command: <c>json</c>, <c>text</c>, else <c>table</c>.</summary>
    public static string Format(CliProcessCommand command)
    {
        var value = Arg(command, "output") ?? Arg(command, "o");
        return value is "json" or "text" ? value : "table";
    }

    /// <summary>A string argument, or null when missing or empty.</summary>
    public static string? Arg(CliProcessCommand command, string name)
    {
        if (command.Args == null || !command.Args.TryGetValue(name, out var raw) || raw == null) return null;
        var text = raw is JsonElement { ValueKind: JsonValueKind.String } s ? s.GetString() : raw.ToString();
        return string.IsNullOrEmpty(text) ? null : text;
    }

    /// <summary>Whether a boolean argument is set to true (<c>true</c> or <c>"true"</c>).</summary>
    public static bool Flag(CliProcessCommand command, string name)
    {
        if (command.Args == null || !command.Args.TryGetValue(name, out var value)) return false;
        return value switch
        {
            bool b => b,
            JsonElement { ValueKind: JsonValueKind.True } => true,
            JsonElement { ValueKind: JsonValueKind.String } s => s.GetString() == "true",
            string s => s == "true",
            _ => false,
        };
    }

    /// <summary>Whether <c>--dry-run</c> is set.</summary>
    public static bool IsDryRun(CliProcessCommand command) => Flag(command, "dry-run") || Flag(command, "dryRun");

    /// <summary>An integer argument (invariant culture), else <paramref name="fallback"/>.</summary>
    public static int Int(CliProcessCommand command, string name, int fallback)
    {
        var text = Arg(command, name);
        if (text == null) return fallback;
        if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)) return n;
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? (int)d : fallback;
    }

    /// <summary>Writes <c>Error: &lt;message&gt;</c> (error style); returns exit code 1.</summary>
    public static int Error(ICliOutput output, string message)
    {
        output.Error($"Error: {message}");
        return 1;
    }

    /// <summary>
    /// Runs an AWS call under a progress <paramref name="label"/> (done on success, failed before the error is
    /// written). Not for <c>--output json</c> and <c>--output text</c>: they print no progress line.
    /// </summary>
    public static async Task<T> WithProgress<T>(ICliOutput output, CliProcessCommand command, string label, Func<Task<T>> call)
    {
        var progress = Format(command) == "table" ? output.Progress(label) : null;
        try
        {
            var result = await call();
            progress?.Done();
            return result;
        }
        catch
        {
            progress?.Fail();
            throw;
        }
    }

    /// <summary>
    /// Asks <paramref name="question"/> before a destructive action: <c>--yes</c> or <c>-y</c> answer yes without
    /// asking; not interactive without them the prompt throws (the framework writes "This command needs an answer
    /// ..." and exits 1).
    /// </summary>
    public static async Task<bool> ConfirmDestructive(CliProcessCommand command, ICliOutput output, string question) =>
        Flag(command, "y") || await output.ConfirmAsync(question, flag: "yes");

    /// <summary>
    /// Writes a list as <c>--output</c> asks: <c>json</c> the raw objects (a json block), <c>text</c> the string rows
    /// joined with tabs (or a list), otherwise the typed table (row commands by row index).
    /// </summary>
    public static int WriteList(ICliOutput output, CliProcessCommand command, object raw, IReadOnlyList<object?[]> rows,
        IReadOnlyList<CliColumn> columns, IReadOnlyList<string?>? rowCommands = null,
        IEnumerable<string[]>? textRows = null, IEnumerable<string>? textItems = null)
    {
        var format = Format(command);
        if (format == "json")
        {
            output.Json(raw);
        }
        else if (format == "text" && textRows != null)
        {
            output.Text(string.Join("\n", textRows.Select(row => string.Join("\t", row))));
        }
        else if (format == "text" && textItems != null)
        {
            output.List(textItems);
        }
        else
        {
            CliTableOptions? options = null;
            if (rowCommands != null)
            {
                var byRow = new Dictionary<object, string?>(ReferenceEqualityComparer.Instance);
                for (var i = 0; i < rows.Count; i++) byRow[rows[i]] = i < rowCommands.Count ? rowCommands[i] : null;
                options = new CliTableOptions { RowCommand = row => byRow.TryGetValue(row, out var c) ? c : null };
            }
            output.Table(rows, columns, options);
        }
        return 0;
    }

    /// <summary>
    /// A parent command run alone (<c>aws</c>, <c>aws s3</c>, ...): a heading with its description and a table of
    /// its sub-commands (Command code, Description); a row opens the sub-command when it runs without a value.
    /// </summary>
    public static Task<int> WriteSubCommands(ICliOutput output, string path, string description, IEnumerable<ICliCommandProcessor>? processors)
    {
        var list = (processors ?? []).ToList();
        output.Heading(description, icon: CliIcons.Server);
        var rows = list.Select(p => new object?[] { p.Command, p.Description ?? string.Empty }).ToList();
        var commands = list.Select(p => p.ValueRequired == true ? null : $"{path} {p.Command}").ToList();
        WriteList(output, new CliProcessCommand(), list, rows, [Col.Code("Command"), Col.Text("Description")], commands);
        return Task.FromResult(0);
    }

    /// <summary>A date for a typed cell: null when it is the default value.</summary>
    public static DateTime? Date(DateTime value) => value == default ? null : value;

    /// <summary>
    /// A date string such as Lambda's <c>2024-01-15T10:00:00.000+0000</c> for a typed cell (<c>+0000</c> read as
    /// <c>+00:00</c>): a <see cref="DateTimeOffset"/>, the string itself when unparseable, null when missing.
    /// </summary>
    public static object? Date(string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        var normalized = System.Text.RegularExpressions.Regex.Replace(value, @"([+-]\d{2})(\d{2})$", "$1:$2");
        return DateTimeOffset.TryParse(normalized, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed
            : value;
    }

    /// <summary>A date as text (invariant culture, UTC) in <paramref name="format"/>, or <paramref name="missing"/>.</summary>
    public static string DateText(DateTime value, string format, string missing = "(unknown)") =>
        value == default ? missing : TimeBuckets.AsUtc(value).ToString(format, CultureInfo.InvariantCulture);

    /// <summary>EC2 instance states: running success; pending, stopping, shutting-down warning; stopped muted; terminated error.</summary>
    public static readonly Dictionary<string, string> Ec2StateTones = new()
    {
        ["running"] = CliTones.Success,
        ["pending"] = CliTones.Warning,
        ["stopping"] = CliTones.Warning,
        ["shutting-down"] = CliTones.Warning,
        ["stopped"] = CliTones.Muted,
        ["terminated"] = CliTones.Error,
    };

    /// <summary>ECS cluster statuses: ACTIVE success; PROVISIONING, DEPROVISIONING warning; FAILED error; INACTIVE muted.</summary>
    public static readonly Dictionary<string, string> EcsClusterTones = new()
    {
        ["ACTIVE"] = CliTones.Success,
        ["PROVISIONING"] = CliTones.Warning,
        ["DEPROVISIONING"] = CliTones.Warning,
        ["FAILED"] = CliTones.Error,
        ["INACTIVE"] = CliTones.Muted,
    };

    /// <summary>ECS service statuses: ACTIVE success; DRAINING warning; INACTIVE muted.</summary>
    public static readonly Dictionary<string, string> EcsServiceTones = new()
    {
        ["ACTIVE"] = CliTones.Success,
        ["DRAINING"] = CliTones.Warning,
        ["INACTIVE"] = CliTones.Muted,
    };

    /// <summary>ECS task statuses: RUNNING success; the transitions warning; STOPPED muted.</summary>
    public static readonly Dictionary<string, string> EcsTaskTones = new()
    {
        ["RUNNING"] = CliTones.Success,
        ["PROVISIONING"] = CliTones.Warning,
        ["PENDING"] = CliTones.Warning,
        ["ACTIVATING"] = CliTones.Warning,
        ["DEACTIVATING"] = CliTones.Warning,
        ["STOPPING"] = CliTones.Warning,
        ["DEPROVISIONING"] = CliTones.Warning,
        ["STOPPED"] = CliTones.Muted,
    };

    /// <summary>CloudWatch alarm states: OK success; ALARM error; INSUFFICIENT_DATA muted.</summary>
    public static readonly Dictionary<string, string> AlarmStateTones = new()
    {
        ["OK"] = CliTones.Success,
        ["ALARM"] = CliTones.Error,
        ["INSUFFICIENT_DATA"] = CliTones.Muted,
    };

    /// <summary>DynamoDB table statuses: ACTIVE success; CREATING, UPDATING, DELETING, ARCHIVING warning; INACCESSIBLE_ENCRYPTION_CREDENTIALS error; ARCHIVED muted.</summary>
    public static readonly Dictionary<string, string> DynamoDbTableTones = new()
    {
        ["ACTIVE"] = CliTones.Success,
        ["CREATING"] = CliTones.Warning,
        ["UPDATING"] = CliTones.Warning,
        ["DELETING"] = CliTones.Warning,
        ["ARCHIVING"] = CliTones.Warning,
        ["INACCESSIBLE_ENCRYPTION_CREDENTIALS"] = CliTones.Error,
        ["ARCHIVED"] = CliTones.Muted,
    };
}
