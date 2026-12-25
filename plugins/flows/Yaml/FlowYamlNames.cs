using System.Text;

namespace Qodalis.Cli.Plugin.Flows.Yaml;

/// <summary>Names of the YAML format (contract section 8): short and full step types, snake_case and camelCase keys, the reserved step keys.</summary>
public static class FlowYamlNames
{
    /// <summary>The built-in step types by their short name.</summary>
    public static readonly IReadOnlyDictionary<string, string> ShortStepTypes = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["set"] = "control.set",
        ["if"] = "control.if",
        ["switch"] = "control.switch",
        ["wait"] = "control.wait",
        ["command"] = "action.command",
        ["http"] = "action.http",
        ["publish_event"] = "action.publishEvent",
        ["notify"] = "action.notify",
        ["end"] = "control.end",
        ["fail"] = "control.fail",
    };

    public static readonly IReadOnlyDictionary<string, string> ShortTriggerTypes = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["manual"] = "trigger.manual",
        ["event"] = "trigger.event",
        ["schedule"] = "trigger.schedule",
    };

    private static readonly Dictionary<string, string> FullToShort = ShortStepTypes.Concat(ShortTriggerTypes).ToDictionary(p => p.Value, p => p.Key, StringComparer.Ordinal);

    /// <summary>The type a written <c>type</c> value names: a short built-in name becomes the full one; anything else is taken as written.</summary>
    public static string FullTypeName(string written, bool trigger = false) =>
        (trigger ? ShortTriggerTypes : ShortStepTypes).TryGetValue(written, out var full) ? full : written;

    /// <summary>What the writer writes for a type: the short name of a built-in one, else the full name.</summary>
    public static string ShortTypeName(string full) => FullToShort.TryGetValue(full, out var s) ? s : full;

    /// <summary>True for the types whose settings are written on the step itself (the built-in ones).</summary>
    public static bool IsBuiltInType(string full) => FullToShort.ContainsKey(full);

    /// <summary><c>expectStatus</c> to <c>expect_status</c> (ASCII capitals only).</summary>
    public static string CamelToSnake(string name)
    {
        var sb = new StringBuilder(name.Length + 4);
        foreach (var c in name)
        {
            if (c is >= 'A' and <= 'Z') sb.Append('_').Append((char)(c + 32));
            else sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary><c>expect_status</c> to <c>expectStatus</c>: an underscore before a lower-case letter or a digit goes, and the character is capitalized.</summary>
    public static string SnakeToCamel(string name)
    {
        var sb = new StringBuilder(name.Length);
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (c == '_' && i + 1 < name.Length && (name[i + 1] is >= 'a' and <= 'z' || name[i + 1] is >= '0' and <= '9'))
            {
                var n = name[++i];
                sb.Append(n is >= 'a' and <= 'z' ? (char)(n - 32) : n);
            }
            else sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>The keys of a step that are not settings.</summary>
    public static readonly IReadOnlyList<string> StepReservedKeys = ["id", "name", "type", "with", "next", "then", "else", "cases", "default", "retry", "timeout", "on_error"];

    /// <summary>The keys of a document, in the order they are written.</summary>
    public static readonly IReadOnlyList<string> DocumentKeys = ["name", "title", "description", "enabled", "permissions", "variables", "limits", "trigger", "steps", "layout"];

    /// <summary>The wiring keys of a step type (<c>next</c> unless the type has its own ports).</summary>
    public static IReadOnlyList<string> WiringKeys(string full) => full switch
    {
        "control.end" or "control.fail" => [],
        "control.if" => ["then", "else", "on_error"],
        "control.switch" => ["cases", "default", "on_error"],
        _ => ["next", "on_error"],
    };
}
