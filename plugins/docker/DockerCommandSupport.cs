using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Abstractions;
using Qodalis.Cli.Abstractions.Helpers;
using Qodalis.Cli.Models;
using Qodalis.Cli.Security;

namespace Qodalis.Cli.Plugin.Docker;

/// <summary>
/// The helpers of the <c>docker</c> commands (cli-server-node's <c>commands.ts</c>): the arguments, the status tones, the
/// byte and duration texts and the error lines.
/// </summary>
internal static class DockerCommandSupport
{
    public static readonly Dictionary<string, string> ContainerStateTones = new()
    {
        ["running"] = CliTones.Success, ["paused"] = CliTones.Warning, ["restarting"] = CliTones.Warning, ["removing"] = CliTones.Warning,
        ["created"] = CliTones.Muted, ["exited"] = CliTones.Muted, ["dead"] = CliTones.Error,
    };

    public static readonly Dictionary<string, string> HealthTones = new()
    {
        ["healthy"] = CliTones.Success, ["unhealthy"] = CliTones.Error, ["starting"] = CliTones.Warning,
    };

    public static readonly Dictionary<string, string> StackStateTones = new()
    {
        ["running"] = CliTones.Success, ["partial"] = CliTones.Warning, ["stopped"] = CliTones.Muted, ["down"] = CliTones.Muted,
    };

    public static readonly Dictionary<string, string> HostStateTones = new()
    {
        ["reachable"] = CliTones.Success, ["unreachable"] = CliTones.Error,
    };

    public static CliCommandParameterDescriptor Param(string name, string description, CommandParameterType type, string[]? aliases = null, object? defaultValue = null) =>
        new() { Name = name, Description = description, Type = type, Aliases = aliases, DefaultValue = defaultValue };

    public static CliCommandParameterDescriptor HostParam() => Param("host", "The Docker host (default: local)", CommandParameterType.String);

    public static CliCommandParameterDescriptor JsonParam() => Param("json", "Print the result as JSON", CommandParameterType.Boolean);

    public static CliCommandParameterDescriptor YesParam() => Param("yes", "Do not ask for confirmation", CommandParameterType.Boolean, ["y"]);

    public static CliCommandParameterDescriptor ForceParam(string text) => Param("force", text, CommandParameterType.Boolean);

    // ---- the arguments (as JavaScript sees them: a string, true/false, a number) ----------------------------------

    /// <summary>The value of an argument: <c>null</c> when missing, a <c>bool</c> for a flag, else the text.</summary>
    public static object? Arg(CliProcessCommand command, string name)
    {
        if (!command.Args.TryGetValue(name, out var value) || value is null) return null;
        return value switch
        {
            JsonElement e => e.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Null or JsonValueKind.Undefined => null,
                JsonValueKind.String => e.GetString(),
                _ => e.GetRawText(),
            },
            bool b => b,
            string s => s,
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString(),
        };
    }

    /// <summary>The values of a flag given once or several times (<c>--alias a --alias b</c>).</summary>
    public static List<string> ListArg(CliProcessCommand command, string name)
    {
        if (!command.Args.TryGetValue(name, out var value) || value is null) return [];
        IEnumerable<object?> items = value switch
        {
            JsonElement { ValueKind: JsonValueKind.Array } e => e.EnumerateArray().Select(x => (object?)x),
            string s => [s],
            System.Collections.IEnumerable list when value is not JsonElement => list.Cast<object?>(),
            _ => [value],
        };
        return items.Select(x => x switch { JsonElement { ValueKind: JsonValueKind.String } je => je.GetString(), string t => t, _ => null }).Where(x => !string.IsNullOrEmpty(x)).Select(x => x!).ToList();
    }

    /// <summary>The text of an argument that is a string (not a flag), else <c>null</c>.</summary>
    public static string? Text(CliProcessCommand command, string name) => Arg(command, name) as string;

    public static string? HostOf(CliProcessCommand command) => Text(command, "host") is { Length: > 0 } h ? h : null;

    /// <summary>Whether a flag is given (<c>--name</c>, or its alias): true, or the text <c>true</c>.</summary>
    public static bool Flag(CliProcessCommand command, string name, string? alias = null)
    {
        foreach (var key in new[] { name, alias })
        {
            if (key == null) continue;
            var v = Arg(command, key);
            if (v is true || v is "true") return true;
        }
        return false;
    }

    /// <summary>A whole number argument in a range: the value (null when not given), or the error text.</summary>
    public static (int? Value, string? Error) Whole(CliProcessCommand command, string name, int min, int max)
    {
        var raw = Arg(command, name);
        if (raw is null or true) return (null, null);
        var text = raw.ToString()!.Trim();
        var number = text.Length == 0 ? 0 : double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : double.NaN;
        if (double.IsNaN(number) || double.IsInfinity(number) || number != Math.Floor(number) || number < min || number > max)
            return (null, $"Error: --{name} must be a whole number from {min} to {max}");
        return ((int)number, null);
    }

    public static DockerCaller CallerOf(DockerService service) =>
        DockerCaller.Of(service.Services.GetService<IHttpContextAccessor>()?.HttpContext?.GetCliPrincipal());

    // ---- output -------------------------------------------------------------------------------------------------

    /// <summary><c>Error: &lt;message&gt;</c> (error style); exit code 1.</summary>
    public static int Fail(ICliOutput output, string text)
    {
        output.Error(text.StartsWith("Error: ", StringComparison.Ordinal) ? text : $"Error: {text}");
        return 1;
    }

    /// <summary>The route's answer, indented by 2, as one text block.</summary>
    public static int PrintJson(ICliOutput output, object payload)
    {
        output.Text(JsonSerializer.Serialize(payload, payload.GetType(), DockerJson.Indented));
        return 0;
    }

    public static string Names(IEnumerable<string> items) => string.Join(", ", items);

    /// <summary>1536 -&gt; <c>1.5 KB</c>.</summary>
    public static string FormatBytes(double bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        var value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        var number = unit == 0 ? value.ToString(CultureInfo.InvariantCulture) : value.ToString(value < 10 ? "F1" : "F0", CultureInfo.InvariantCulture);
        return $"{number} {units[unit]}";
    }

    /// <summary><c>8080-&gt;80/tcp, 5432/tcp</c>: the ports of a container, the IPv4 and IPv6 binding of one port shown once.</summary>
    public static string PortsText(IEnumerable<PortMapping> ports)
    {
        var seen = new List<string>();
        foreach (var p in ports)
        {
            var text = p.Public is { } pub && pub != 0 ? $"{pub}->{p.Private}/{p.Type}" : $"{p.Private}/{p.Type}";
            if (!seen.Contains(text)) seen.Add(text);
        }
        return string.Join(", ", seen);
    }

    /// <summary><c>30s</c>, <c>10m</c>, <c>2h</c>, <c>1d</c> -&gt; seconds; null when it is not a duration.</summary>
    public static double? DurationSeconds(string text)
    {
        var m = System.Text.RegularExpressions.Regex.Match(text.Trim(), @"^(\d+)([smhd])$");
        if (!m.Success) return null;
        var factor = m.Groups[2].Value switch { "s" => 1, "m" => 60, "h" => 3600, _ => 86400 };
        return double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) * factor;
    }

    /// <summary>JavaScript's <c>toISOString()</c>: milliseconds, <c>Z</c>.</summary>
    public static string IsoMillis(DateTimeOffset time) => time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    /// <summary><c>--since</c>: a duration (<c>10m</c>) before now or an ISO time; the error text when invalid.</summary>
    public static (string? Iso, double? Seconds, string? Error) Since(CliProcessCommand command, DateTimeOffset now)
    {
        var raw = Arg(command, "since");
        if (raw is null) return (null, null, null);
        var text = raw.ToString()!;
        if (raw is true || text.Length == 0) return (null, null, "Error: --since needs a value");
        if (DurationSeconds(text) is { } seconds) return (IsoMillis(now.AddSeconds(-seconds)), seconds, null);
        if (!DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var time))
            return (null, null, "Error: --since must be a duration (30s, 10m, 2h, 1d) or an ISO 8601 time");
        return (IsoMillis(time), Math.Max(1, Math.Round((now - time).TotalSeconds, MidpointRounding.AwayFromZero)), null);
    }

    /// <summary>Quotes a word for a command line so the browser CLI's parser reads it back unchanged (Node's <c>quoteShellWord</c>).</summary>
    public static string QuoteWord(string value)
    {
        const string special = "\"'\\=|&;<>()$`*?#~";
        if (value.Length > 0 && !char.IsWhiteSpace(value[0]) && !special.Contains(value[0]) && value[0] != '-'
            && !value.Skip(1).Any(c => char.IsWhiteSpace(c) || special.Contains(c)))
            return value;
        if (!value.Contains('"')) return "\"" + value.Replace("\\", "\\\\") + "\"";
        if (!value.Contains('\'')) return "'" + value + "'";
        return "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
    }
}
