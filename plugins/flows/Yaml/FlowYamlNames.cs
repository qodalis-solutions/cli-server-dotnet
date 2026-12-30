using Qodalis.Server.Definitions;

namespace Qodalis.Server.Plugin.Flows.Yaml;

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
        ["invalidate_cache"] = "cache.invalidate",
        ["notify"] = "action.notify",
        ["end"] = "control.end",
        ["fail"] = "control.fail",
        ["task"] = "human.task",
        ["log"] = "action.log",
        ["check"] = "control.assert",
        ["run_flow"] = "control.subflow",
        ["loop"] = "control.loop",
        ["wait_for_event"] = "control.waitForEvent",
    };

    public static readonly IReadOnlyDictionary<string, string> ShortTriggerTypes = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["manual"] = "trigger.manual",
        ["event"] = "trigger.event",
        ["schedule"] = "trigger.schedule",
        ["webhook"] = "trigger.webhook",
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
    public static string CamelToSnake(string name) => YamlNames.CamelToSnake(name);

    /// <summary><c>expect_status</c> to <c>expectStatus</c>: an underscore before a lower-case letter or a digit goes, and the character is capitalized.</summary>
    public static string SnakeToCamel(string name) => YamlNames.SnakeToCamel(name);

    /// <summary>The keys of a step that are not settings.</summary>
    public static readonly IReadOnlyList<string> StepReservedKeys = ["id", "name", "lane", "type", "with", "next", "then", "else", "cases", "default", "retry", "timeout", "on_error"];

    /// <summary>The keys of a document, in the order they are written.</summary>
    public static readonly IReadOnlyList<string> DocumentKeys = ["name", "title", "description", "enabled", "permissions", "runners", "scope", "variables", "limits", "trigger", "steps", "layout"];

    /// <summary>
    /// Steps whose ports are not the usual <c>out</c>: the key that wires the primary port (the one that defaults to the following step in the list) and the keys of the
    /// other ports (each written always, <c>end</c> when unwired).
    /// </summary>
    public static readonly IReadOnlyDictionary<string, (string PrimaryKey, string PrimaryPort, IReadOnlyList<(string Key, string Port)> Others)> PortKeys =
        new Dictionary<string, (string, string, IReadOnlyList<(string, string)>)>(StringComparer.Ordinal)
        {
            ["control.loop"] = ("done", "done", [("each", "each")]),
            ["control.waitForEvent"] = ("next", "out", [("on_timeout", "timeout")]),
        };

    /// <summary>
    /// The port keys of a step type: the built-in ones in <see cref="PortKeys"/>; for a type a plugin added that has ports besides <c>out</c> (and <c>error</c>), the primary port is
    /// <c>next</c> and every other port is the key <c>on_&lt;port&gt;</c> (<c>tasks.wait</c>: <c>on_timeout</c>, <c>on_deleted</c>). <paramref name="ports"/> are the ports of the type.
    /// </summary>
    public static (string PrimaryKey, string PrimaryPort, IReadOnlyList<(string Key, string Port)> Others)? PortKeysOf(string full, IReadOnlyList<string>? ports = null)
    {
        if (PortKeys.TryGetValue(full, out var known)) return known;
        if (IsBuiltInType(full) || ports == null || !ports.Contains("out")) return null;
        var others = ports.Where(p => p is not ("out" or "error")).Select(p => ($"on_{CamelToSnake(p)}", p)).ToList();
        return others.Count > 0 ? ("next", "out", others) : null;
    }

    /// <summary>The wiring keys of a step type (<c>next</c> unless the type has its own ports); <paramref name="ports"/> are the ports of a type a plugin added.</summary>
    public static IReadOnlyList<string> WiringKeys(string full, IReadOnlyList<string>? ports = null) => full switch
    {
        "control.end" or "control.fail" => [],
        // A task is wired by its outcomes (the names of its `outcomes`, else approve and reject) and by `timeout`, read from its settings
        "human.task" => ["on_error"],
        "control.if" => ["then", "else", "on_error"],
        "control.switch" => ["cases", "default", "on_error"],
        "control.loop" => ["done", "each", "on_error"],
        "control.waitForEvent" => ["next", "on_timeout", "on_error"],
        _ when PortKeysOf(full, ports) is { } keys => [keys.PrimaryKey, .. keys.Others.Select(o => o.Key), "on_error"],
        _ => ["next", "on_error"],
    };
}
