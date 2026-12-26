using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Qodalis.Cli.Events;

/// <summary>The limits and names of "every copy is visible" (contract 29.1).</summary>
public static class CliCopyLimits
{
    /// <summary>The internal broadcast every copy publishes.</summary>
    public const string HeartbeatEvent = "server:heartbeat";

    /// <summary>A warning or error line another copy forwards.</summary>
    public const string LogRemoteEvent = "log:remote";

    public const int HeartbeatMs = 15_000;

    /// <summary>How long the last heartbeat of a copy is kept.</summary>
    public const int CopyTtlMs = 120_000;

    /// <summary>Copies remembered: a peer cannot grow the memory by inventing instance ids.</summary>
    public const int MaxCopies = 200;

    public const int MaxHeartbeatBytes = 65_536;

    /// <summary>A problem is reported only after it held this long, and never in this time after this copy started.</summary>
    public const int ProblemGraceMs = 60_000;

    public const int Text = 200, Plugins = 200, Groups = 200, Health = 50, Types = 50;

    /// <summary>The largest number taken from a peer (the largest whole number a JSON reader of the other servers holds exactly).</summary>
    public const double MaxCount = 9007199254740991d;

    public static readonly string[] Roles = ["all", "web", "worker"];
}

/// <summary>One group's numbers in a heartbeat.</summary>
public sealed record CliHeartbeatGroup(string Group, double Delivered, double Failed, double Retried, double Dead);

/// <summary>What a copy runs: <c>null</c> when the plugin is not mounted there.</summary>
public sealed record CliHeartbeatRuns(bool? Jobs, bool? Flows, bool? Outbox, IReadOnlyList<string> Groups);

/// <summary>A failing health entry.</summary>
public sealed record CliHeartbeatHealth(string Id, string Name, string? Error);

/// <summary>One copy's heartbeat: the data of <c>server:heartbeat</c>.</summary>
public sealed record CliHeartbeat(
    string InstanceId, string Role, string Version, string StartedAt, string Host, IReadOnlyList<string> Plugins, CliHeartbeatRuns Runs,
    IReadOnlyList<CliHeartbeatHealth> Health, double? Cpu, double? Memory, double Published, double Delivered, double Failed,
    IReadOnlyList<CliHeartbeatGroup> Groups, IReadOnlyList<(string Type, double Published)> Types, int? Cores = null)
{
    private static JsonNode? Flag(bool? v) => v is { } b ? JsonValue.Create(b) : null;
    private static JsonNode? Num(double? v) => v is { } n ? JsonValue.Create(n) : null;

    /// <summary>The wire form (also what <see cref="CliCopyHeartbeats.Validate"/> answers for a valid one).</summary>
    public JsonObject ToJson() => new()
    {
        ["instanceId"] = InstanceId, ["role"] = Role, ["version"] = Version, ["startedAt"] = StartedAt, ["host"] = Host,
        ["plugins"] = new JsonArray([.. Plugins.Select(p => (JsonNode?)JsonValue.Create(p))]),
        ["runs"] = new JsonObject
        {
            ["jobs"] = Flag(Runs.Jobs), ["flows"] = Flag(Runs.Flows), ["outbox"] = Flag(Runs.Outbox),
            ["groups"] = new JsonArray([.. Runs.Groups.Select(g => (JsonNode?)JsonValue.Create(g))]),
        },
        ["health"] = new JsonArray([.. Health.Select(h =>
        {
            var o = new JsonObject { ["id"] = h.Id, ["name"] = h.Name };
            if (h.Error != null) o["error"] = h.Error;
            return (JsonNode?)o;
        })]),
        // `cpu` is percent of ONE core (it can exceed 100; divide by `cores` for the machine's share), `memory` the resident MB, like `GET /status`; `cores` is left out by an older copy
        ["status"] = Cores is { } cores ? new JsonObject { ["cpu"] = Num(Cpu), ["cores"] = cores, ["memory"] = Num(Memory) } : new JsonObject { ["cpu"] = Num(Cpu), ["memory"] = Num(Memory) },
        ["events"] = new JsonObject
        {
            ["published"] = Published, ["delivered"] = Delivered, ["failed"] = Failed,
            ["groups"] = new JsonArray([.. Groups.Select(g => (JsonNode?)new JsonObject { ["group"] = g.Group, ["delivered"] = g.Delivered, ["failed"] = g.Failed, ["retried"] = g.Retried, ["dead"] = g.Dead })]),
            ["types"] = new JsonArray([.. Types.Select(t => (JsonNode?)new JsonObject { ["type"] = t.Type, ["published"] = t.Published })]),
        },
    };
}

/// <summary>What a heartbeat from a peer is, as data (the shape and the sizes are checked, text is cleaned, lists are cut, unknown fields left out).</summary>
public static partial class CliCopyHeartbeats
{
    // C0 and C1 controls, bidirectional and zero-width characters (the format class Cf) and the line and paragraph separators: nothing in peer text may reorder, hide or break what a person reads
    [GeneratedRegex("[\u0000-\u001f\u007f-\u009f\u2028\u2029\\p{Cf}]")]
    private static partial Regex Control();

    /// <summary>Text from a peer: no control characters, at most <paramref name="max"/> characters.</summary>
    public static string Clean(JsonNode? value, int max = CliCopyLimits.Text)
    {
        if (value is not JsonValue v || !v.TryGetValue<string>(out var s)) return "";
        var text = Control().Replace(s, " ").Trim();
        return text.Length > max ? text[..max] : text;
    }

    private static bool Number(JsonNode? n, out double value)
    {
        value = 0;
        if (n is not JsonValue v || v.GetValueKind() != System.Text.Json.JsonValueKind.Number) return false;
        return double.TryParse(v.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);
    }

    private static double Count(JsonNode? n) => Number(n, out var d) && d >= 0 ? Math.Min(Math.Floor(d), CliCopyLimits.MaxCount) : 0;
    private static double? OrNull(JsonNode? n) => Number(n, out var d) && d >= 0 ? d : null;
    private static bool? Flag(JsonNode? n) => n is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;
    private static IEnumerable<JsonNode?> List(JsonNode? n) => n is JsonArray a ? a : [];

    public static string Iso(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    /// <summary>
    /// The heartbeat of <paramref name="raw"/>, or why it is dropped: <c>too_large</c> (over 64 KB as sent) or <c>malformed</c> (not an object, or without an instance id, version,
    /// start time or a known role).
    /// </summary>
    public static (CliHeartbeat? Heartbeat, string? Reason) Validate(JsonNode? raw, int bytes)
    {
        if (bytes > CliCopyLimits.MaxHeartbeatBytes) return (null, "too_large");
        if (raw is not JsonObject o) return (null, "malformed");
        var instanceId = Clean(o["instanceId"], 100);
        var version = Clean(o["version"], 100);
        var startedText = Clean(o["startedAt"], 40);
        var role = o["role"] is JsonValue rv && rv.TryGetValue<string>(out var r) ? r : null;
        if (instanceId.Length == 0 || version.Length == 0 || role == null || !CliCopyLimits.Roles.Contains(role)
            || !DateTimeOffset.TryParse(startedText, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var started))
            return (null, "malformed");
        var runs = o["runs"] as JsonObject;
        var status = o["status"] as JsonObject;
        var events = o["events"] as JsonObject;
        var groups = List(events?["groups"]).OfType<JsonObject>().Take(CliCopyLimits.Groups)
            .Select(g => new CliHeartbeatGroup(Clean(g["group"], 100), Count(g["delivered"]), Count(g["failed"]), Count(g["retried"]), Count(g["dead"])))
            .Where(g => g.Group.Length > 0).ToList();
        var types = List(events?["types"]).OfType<JsonObject>().Take(CliCopyLimits.Types)
            .Select(t => (Type: Clean(t["type"], 200), Published: Count(t["published"]))).Where(t => t.Type.Length > 0).ToList();
        var health = List(o["health"]).OfType<JsonObject>().Take(CliCopyLimits.Health)
            .Select(h => new CliHeartbeatHealth(Clean(h["id"], 100), Clean(h["name"], 100), Clean(h["error"], 300) is { Length: > 0 } e ? e : null))
            .Where(h => h.Id.Length > 0).ToList();
        return (new CliHeartbeat(
            instanceId, role, version, Iso(started), Clean(o["host"]),
            [.. List(o["plugins"]).Take(CliCopyLimits.Plugins).Select(p => Clean(p, 200)).Where(p => p.Length > 0)],
            new CliHeartbeatRuns(Flag(runs?["jobs"]), Flag(runs?["flows"]), Flag(runs?["outbox"]),
                [.. List(runs?["groups"]).Take(CliCopyLimits.Groups).Select(g => Clean(g, 100)).Where(g => g.Length > 0)]),
            health, OrNull(status?["cpu"]), OrNull(status?["memory"]), Count(events?["published"]), Count(events?["delivered"]), Count(events?["failed"]), groups, types, OrNull(status?["cores"]) is { } cores ? (int)Math.Min(int.MaxValue, Math.Floor(cores)) : null), null);
    }

    /// <summary>The size of the data as sent (UTF-8 bytes of its JSON).</summary>
    public static int SizeOf(JsonNode? data) => data == null ? 0 : Encoding.UTF8.GetByteCount(data.ToJsonString());
}

/// <summary>The event numbers of copies added together.</summary>
public sealed class CliSummedEvents
{
    public double Published, Delivered, Failed;
    public Dictionary<string, CliHeartbeatGroup> Groups { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, double> Types { get; } = new(StringComparer.Ordinal);
}

/// <summary>A problem found in the set of copies (contract 29.1).</summary>
public sealed record CliCopyProblem(string Kind, string Key, string Title, string Detail, long Since);

/// <summary>What the problems of the set are, and when they count.</summary>
public static class CliCopyProblems
{
    /// <summary>A sum never goes past the largest whole number every server reads exactly.</summary>
    public static double Clamp(double value) => Math.Min(value, CliCopyLimits.MaxCount);

    public static CliSummedEvents Sum(IEnumerable<CliHeartbeat> heartbeats)
    {
        var sum = new CliSummedEvents();
        foreach (var hb in heartbeats)
        {
            sum.Published = Clamp(sum.Published + hb.Published);
            sum.Delivered = Clamp(sum.Delivered + hb.Delivered);
            sum.Failed = Clamp(sum.Failed + hb.Failed);
            foreach (var g in hb.Groups)
            {
                sum.Groups[g.Group] = sum.Groups.TryGetValue(g.Group, out var at)
                    ? new(g.Group, Clamp(at.Delivered + g.Delivered), Clamp(at.Failed + g.Failed), Clamp(at.Retried + g.Retried), Clamp(at.Dead + g.Dead)) : g;
            }
            foreach (var (type, published) in hb.Types) sum.Types[type] = Clamp(sum.Types.GetValueOrDefault(type) + published);
        }
        return sum;
    }

    /// <summary>How many of the copies consume the group.</summary>
    public static int ConsumersOf(IEnumerable<CliHeartbeat> heartbeats, string group) => heartbeats.Count(h => h.Runs.Groups.Contains(group));

    private static readonly (string Kind, string Run, string Title)[] RunKinds =
    [
        ("jobs_not_run", "jobs", "No copy runs the jobs scheduler"),
        ("flows_not_run", "flows", "No copy runs the flows worker"),
        ("outbox_not_run", "outbox", "No copy relays the event outbox"),
    ];

    private static bool? RunOf(CliHeartbeat c, string run) => run switch { "jobs" => c.Runs.Jobs, "flows" => c.Runs.Flows, _ => c.Runs.Outbox };

    /// <summary>The conditions that hold now (before any waiting).</summary>
    public static List<(string Kind, string Key, string Title, string Detail)> Conditions(IReadOnlyList<CliHeartbeat> copies, IEnumerable<string> backlog)
    {
        var list = new List<(string, string, string, string)>();
        foreach (var group in backlog.Distinct(StringComparer.Ordinal).OrderBy(g => g, StringComparer.Ordinal))
            if (ConsumersOf(copies, group) == 0)
                list.Add(("no_consumer", $"no_consumer:{group}", $"No copy consumes {group}", $"The group {group} has events waiting and no copy consumes it"));
        foreach (var (kind, run, title) in RunKinds)
        {
            var mounted = copies.Where(c => RunOf(c, run) != null).ToList();
            if (mounted.Count > 0 && !mounted.Any(c => RunOf(c, run) == true))
                list.Add((kind, kind, title, $"{mounted.Count} of {copies.Count} copies have the plugin and none of them runs it"));
        }
        var versions = copies.Select(c => c.Version).Distinct(StringComparer.Ordinal).OrderBy(v => v, StringComparer.Ordinal).ToList();
        if (versions.Count > 1) list.Add(("versions", "versions", "Copies run different versions", string.Join(", ", versions)));
        var sets = copies.Select(c => string.Join(',', c.Plugins.OrderBy(p => p, StringComparer.Ordinal))).Distinct(StringComparer.Ordinal).Count();
        if (sets > 1)
        {
            var differing = copies.SelectMany(c => c.Plugins).Distinct(StringComparer.Ordinal).Where(p => copies.Any(c => !c.Plugins.Contains(p))).OrderBy(p => p, StringComparer.Ordinal);
            list.Add(("plugin_sets", "plugin_sets", "Copies have different plugins", string.Join(", ", differing.Take(20))));
        }
        return list;
    }
}

/// <summary>
/// Reports a problem only after it held for 60 seconds without a break, and not in the first 60 seconds after this copy started (the other copies' heartbeats have not all
/// arrived yet). While suppressed nothing is reported and every wait starts again.
/// </summary>
public sealed class CliProblemTracker(long graceMs = CliCopyLimits.ProblemGraceMs)
{
    private readonly Dictionary<string, long> _firstSeen = new(StringComparer.Ordinal);
    private IReadOnlyList<CliCopyProblem> _latest = [];

    /// <summary>One observation: <paramref name="now"/> and <paramref name="startedAt"/> in milliseconds.</summary>
    public IReadOnlyList<CliCopyProblem> Observe(long now, long startedAt, bool suppressed, IReadOnlyList<CliHeartbeat> copies, IEnumerable<string> backlog)
    {
        lock (_firstSeen)
        {
            if (suppressed)
            {
                _firstSeen.Clear();
                return _latest = [];
            }
            var conditions = CliCopyProblems.Conditions(copies, backlog);
            var keys = conditions.Select(c => c.Key).ToHashSet(StringComparer.Ordinal);
            foreach (var key in _firstSeen.Keys.Where(k => !keys.Contains(k)).ToList()) _firstSeen.Remove(key);
            var reported = new List<CliCopyProblem>();
            foreach (var c in conditions)
            {
                var since = _firstSeen.TryGetValue(c.Key, out var seen) ? seen : now;
                _firstSeen[c.Key] = since;
                if (now - since >= graceMs && now - startedAt >= graceMs) reported.Add(new(c.Kind, c.Key, c.Title, c.Detail, since));
            }
            return _latest = reported;
        }
    }

    public IReadOnlyList<CliCopyProblem> Current()
    {
        lock (_firstSeen) return _latest;
    }
}
