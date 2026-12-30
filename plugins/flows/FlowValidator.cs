using Qodalis.Server.Expressions;
using System.Text;
using System.Text.Json.Nodes;
using Qodalis.Server.Parameters;
using ParameterList = Qodalis.Server.Parameters.Parameters;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Security;

namespace Qodalis.Server.Plugin.Flows;

/// <summary>What the validator needs from the host.</summary>
public interface IFlowValidationContext
{
    /// <summary>True when the permission catalog has the permission.</summary>
    bool HasPermission(string name);

    /// <summary>What the command executor answers for the permissions of a literal command line (<c>commands:execute</c> is a step permission anyway).</summary>
    IReadOnlyList<string> CommandPermissions(string command);

    /// <summary>The setting <c>maxRunDays</c>: a task's <c>due</c>, a wait or an event wait longer than this can never finish inside the run's life (null: not checked).</summary>
    int? MaxRunDays => null;

    /// <summary>True when an event type is declared by a plugin that does not let flows publish it (a literal type in <c>publish_event</c> is then <c>reserved_event_type</c>).</summary>
    bool ReservedEventType(string type) => false;

    /// <summary>Why a literal event type may not start or resume a flow that holds these permissions (<c>event_not_triggerable</c>, <c>event_permission</c>), or null (contract 3A.1).</summary>
    (string Code, string Message)? EventTrigger(string type, IReadOnlyList<string> permissions) => null;

    /// <summary>The plugin option <c>cacheNamespaces</c>: namespaces besides <c>flows.steps</c> a <c>cache.invalidate</c> step may name (default none).</summary>
    IReadOnlyList<string> CacheNamespaces => [];
}

/// <summary>A validation context from two delegates.</summary>
public sealed class FlowValidationContext(Func<string, bool> hasPermission, Func<string, IReadOnlyList<string>>? commandPermissions = null, int? maxRunDays = null, Func<string, bool>? reservedEventType = null,
    Func<string, IReadOnlyList<string>, (string Code, string Message)?>? eventTrigger = null, IReadOnlyList<string>? cacheNamespaces = null) : IFlowValidationContext
{
    public IReadOnlyList<string> CacheNamespaces => cacheNamespaces ?? [];

    public (string Code, string Message)? EventTrigger(string type, IReadOnlyList<string> permissions) => eventTrigger?.Invoke(type, permissions);

    public bool ReservedEventType(string type) => reservedEventType?.Invoke(type) ?? false;

    public int? MaxRunDays => maxRunDays;

    public bool HasPermission(string name) => hasPermission(name);
    public IReadOnlyList<string> CommandPermissions(string command) => commandPermissions?.Invoke(command) ?? [];
}

/// <summary>
/// Validates a definition (contract section 4): every code of the table, with the <c>field</c>, <c>nodeId</c> and <c>edgeId</c> the contract names.
/// A definition is valid when none of the issues has the severity <c>error</c>.
/// </summary>
public static class FlowValidator
{
    private const double MaxWaitMs = 30d * 86_400_000;

    private static FlowIssue Problem(string code, string message, string? nodeId = null, string? edgeId = null, string? field = null, string severity = "error") =>
        new(code, message, severity, nodeId, edgeId, field);

    private static IReadOnlyList<string> FlowPermissionsOf(JsonObject definition) =>
        definition["permissions"] is JsonArray list ? [.. list.Select(p => FlowExpression.IsString(p, out var text) ? text : "").Where(t => t.Length > 0)] : [];

    private static string? Str(JsonNode? o, string key) => FlowModel.Text(o, key);

    /// <summary>The text of an id for messages (JavaScript's template literal: a missing one is <c>undefined</c>).</summary>
    private static string Say(JsonNode? value) => value == null ? "undefined" : FlowExpression.ToText(value);

    private static bool NonEmpty(JsonNode? value) => value != null && !(FlowExpression.IsString(value, out var s) && s.Length == 0);

    private static bool Whole(JsonNode? v, double min, double max) => FlowExpression.IsNumber(v, out var d) && d == Math.Floor(d) && double.IsFinite(d) && d >= min && d <= max;

    /// <summary>The <c>cache</c> option of <c>action.http</c> (GET only) and <c>action.command</c> (contract 35.6): the generic check says missing members and wrong types; this adds the rule of the method.</summary>
    private static void CheckStepCache(string? nodeId, string type, JsonObject config, List<FlowIssue> output)
    {
        if (config["cache"] == null || type != "action.http") return;
        var method = config["method"];
        if (method != null && !(FlowExpression.IsString(method, out var text) && (text.Length == 0 || text == "GET")))
            output.Add(Problem("invalid_field", "a step can cache its result only for method GET (written as GET, not a template)", nodeId, field: "cache"));
    }

    private const int MaxInvalidateItems = 50;

    /// <summary>The <c>cache.invalidate</c> step: a namespace the plugin allows, tags and/or keys, at most 50 of each (contract 35.6).</summary>
    private static void CheckCacheInvalidate(string? nodeId, JsonObject config, IReadOnlyList<string> options, List<FlowIssue> output)
    {
        if (FlowExpression.IsString(config["namespace"], out var ns) && ns.Length > 0 && ns != FlowStepCache.Namespace && !options.Contains(ns))
            output.Add(Problem("invalid_field", $"a flow may invalidate only {string.Join(", ", new[] { FlowStepCache.Namespace }.Concat(options))} (the plugin option cacheNamespaces adds more), not {ns}", nodeId, field: "namespace"));
        var given = 0;
        var listProblem = false;
        foreach (var field in new[] { "tags", "keys" })
        {
            if (config[field] is not JsonArray list) continue; // missing, or not a list (the generic check says it must be one)
            if (list.Count > MaxInvalidateItems) { output.Add(Problem("invalid_field", $"{field} has at most {MaxInvalidateItems} entries", nodeId, field: field)); listProblem = true; }
            else given += list.Count;
            for (var i = 0; i < list.Count; i++)
                if (!(FlowExpression.IsString(list[i], out var item) && item.Length > 0))
                {
                    output.Add(Problem("invalid_field", $"{field}.{i} must be text that is not empty", nodeId, field: $"{field}.{i}"));
                    listProblem = true;
                }
        }
        // Nothing to delete (and no other problem with the lists to report instead)
        if (given == 0 && !listProblem && !output.Any(i => i.NodeId == nodeId && (i.Field == "tags" || i.Field == "keys")))
            output.Add(Problem("missing_field", "give tags or keys to delete", nodeId, field: "tags"));
    }

    private static void CheckDuration(JsonNode? value, string field, string nodeId, double min, double max, List<FlowIssue> output)
    {
        var ms = FlowModel.ParseDuration(value);
        if (ms == null) output.Add(Problem("invalid_field", $"{field} must be a duration such as 30s, 5m or 1.5h", nodeId, field: field));
        else if (ms < min || ms > max) output.Add(Problem("invalid_field", $"{field} must be from 1s to 1h", nodeId, field: field));
    }

    private static void CheckPolicy(JsonObject node, string nodeId, bool hasErrorEdge, List<FlowIssue> output)
    {
        if (node["policy"] is not { } policyNode) return;
        if (policyNode is not JsonObject policy)
        {
            output.Add(Problem("invalid_field", "policy must be an object", nodeId, field: "policy"));
            return;
        }
        if (policy["retries"] is { } retries && !Whole(retries, 0, 10)) output.Add(Problem("invalid_field", "policy.retries must be a whole number from 0 to 10", nodeId, field: "policy.retries"));
        if (policy["retryDelay"] is { } delay) CheckDuration(delay, "policy.retryDelay", nodeId, 1000, 3_600_000, output);
        if (policy["timeout"] is { } timeout) CheckDuration(timeout, "policy.timeout", nodeId, 1000, 3_600_000, output);
        if (policy["retryStrategy"] is { } strategy && !(FlowExpression.IsString(strategy, out var rs) && FlowModel.RetryStrategies.Contains(rs)))
            output.Add(Problem("invalid_field", "policy.retryStrategy must be fixed, linear or exponential", nodeId, field: "policy.retryStrategy"));
        if (policy["onError"] is { } onError)
        {
            if (!(FlowExpression.IsString(onError, out var mode) && FlowModel.OnErrorModes.Contains(mode)))
                output.Add(Problem("invalid_field", "policy.onError must be fail, continue or branch", nodeId, field: "policy.onError"));
            else if (mode == "branch" && !hasErrorEdge)
                output.Add(Problem("no_error_branch", "onError is branch but no edge leaves the error port", nodeId));
        }
    }

    private static void CheckLimits(JsonObject definition, List<FlowIssue> output)
    {
        if (definition["limits"] is not { } limitsNode) return;
        if (limitsNode is not JsonObject limits)
        {
            output.Add(Problem("invalid_field", "limits must be an object", field: "limits"));
            return;
        }
        if (limits["maxConcurrentRuns"] is { } a && !Whole(a, 1, 100)) output.Add(Problem("invalid_field", "limits.maxConcurrentRuns must be a whole number from 1 to 100", field: "limits.maxConcurrentRuns"));
        if (limits["overlap"] is { } b && !(FlowExpression.IsString(b, out var o) && FlowModel.Overlaps.Contains(o))) output.Add(Problem("invalid_field", "limits.overlap must be queue or skip", field: "limits.overlap"));
        if (limits["maxQueued"] is { } c && !Whole(c, 1, 100_000)) output.Add(Problem("invalid_field", "limits.maxQueued must be a whole number from 1 to 100000", field: "limits.maxQueued"));
    }

    /// <summary>First node of each group of nodes that can reach itself without passing a wait, in node order (Tarjan, iterative).</summary>
    private static List<string> CyclesWithoutWait(List<string> order, HashSet<string> waits, List<(string From, string To)> edges)
    {
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < order.Count; i++) index.TryAdd(order[i], i);
        var next = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var selfLoop = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (from, to) in edges)
        {
            if (waits.Contains(from) || waits.Contains(to)) continue;
            if (from == to) selfLoop.Add(from);
            if (!next.TryGetValue(from, out var list)) next[from] = list = [];
            list.Add(to);
        }
        var low = new Dictionary<string, int>(StringComparer.Ordinal);
        var num = new Dictionary<string, int>(StringComparer.Ordinal);
        var onStack = new HashSet<string>(StringComparer.Ordinal);
        var stack = new Stack<string>();
        var found = new List<string>();
        var counter = 0;
        foreach (var root in order)
        {
            if (num.ContainsKey(root) || waits.Contains(root)) continue;
            var work = new List<(string Id, int I)> { (root, 0) };
            num[root] = counter;
            low[root] = counter++;
            stack.Push(root);
            onStack.Add(root);
            while (work.Count > 0)
            {
                var (id, i) = work[^1];
                var targets = next.TryGetValue(id, out var t) ? t : [];
                if (i < targets.Count)
                {
                    work[^1] = (id, i + 1);
                    var to = targets[i];
                    if (!num.ContainsKey(to))
                    {
                        num[to] = counter;
                        low[to] = counter++;
                        stack.Push(to);
                        onStack.Add(to);
                        work.Add((to, 0));
                    }
                    else if (onStack.Contains(to)) low[id] = Math.Min(low[id], num[to]);
                    continue;
                }
                work.RemoveAt(work.Count - 1);
                if (work.Count > 0)
                {
                    var parent = work[^1].Id;
                    low[parent] = Math.Min(low[parent], low[id]);
                }
                if (low[id] == num[id])
                {
                    var component = new List<string>();
                    string member;
                    do
                    {
                        member = stack.Pop();
                        onStack.Remove(member);
                        component.Add(member);
                    } while (member != id);
                    if (component.Count > 1 || selfLoop.Contains(component[0])) found.Add(component.OrderBy(m => index[m]).First());
                }
            }
        }
        return found;
    }

    /// <summary>Validates a definition (a JSON object, whatever it holds).</summary>
    public static List<FlowIssue> Validate(JsonObject definition, FlowStepRegistry registry, IFlowValidationContext context)
    {
        var nodes = (definition["nodes"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
        var edges = (definition["edges"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
        if (nodes.Count > FlowModel.MaxNodes || edges.Count > FlowModel.MaxEdges || Encoding.UTF8.GetByteCount(FlowExpression.CompactJson(definition)) > FlowModel.MaxDefinitionBytes)
            return [Problem("too_large", $"a flow has at most {FlowModel.MaxNodes} nodes, {FlowModel.MaxEdges} edges and {FlowModel.MaxDefinitionBytes / 1024} KB")];
        var output = new List<FlowIssue>();

        // Nodes: the first of a shared id is the node, the second is only reported
        var byId = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        var unique = new List<JsonObject>();
        foreach (var node in nodes)
        {
            var key = Str(node, "id") ?? "\u0000";
            if (byId.ContainsKey(key))
            {
                output.Add(Problem("duplicate_id", $"the node id {Say(node["id"])} is used twice", Str(node, "id")));
                continue;
            }
            byId[key] = node;
            unique.Add(node);
        }
        bool IsTrigger(JsonObject node) => FlowModel.IsTriggerType(registry, Str(node, "type"));
        var triggers = unique.Where(IsTrigger).ToList();
        var edgeIds = new HashSet<string>(StringComparer.Ordinal);
        var usedPorts = new HashSet<string>(StringComparer.Ordinal);
        var validEdges = new List<JsonObject>();
        var errorFrom = edges.Where(e => Str(e, "port") == "error").Select(e => Str(e, "from") ?? "").ToHashSet(StringComparer.Ordinal);

        // Flow-level fields
        if (definition["variables"] is { } variables && variables is not JsonObject) output.Add(Problem("invalid_field", "variables must be an object", field: "variables"));
        var granted = new List<string>();
        if (definition["permissions"] is { } permissions)
        {
            if (permissions is not JsonArray list || list.Any(p => !FlowExpression.IsString(p, out _)))
                output.Add(Problem("invalid_field", "permissions must be a list of permission names", field: "permissions"));
            else
            {
                foreach (var p in list)
                {
                    FlowExpression.IsString(p, out var name);
                    granted.Add(name);
                    if (!context.HasPermission(name)) output.Add(Problem("unknown_permission", $"the permission {name} is not in the catalog", field: "permissions"));
                }
            }
        }
        if (definition["scope"] is { } scope && FlowModel.ScopeProblem(scope) is { } scopeProblem) output.Add(Problem("invalid_field", scopeProblem, field: "scope"));
        if (definition["runners"] is { } runners)
            foreach (var i in FlowActorRules.Validate(runners, "runners")) output.Add(Problem("invalid_field", i.Message, field: i.Field));
        foreach (var node in nodes)
            if (node["lane"] is { } lane && !(FlowExpression.IsString(lane, out var laneText) && laneText.Trim().Length > 0 && laneText.Length <= 40))
                output.Add(Problem("invalid_field", "lane must be text of 1 to 40 characters", Str(node, "id"), field: "lane"));
        CheckLimits(definition, output);

        if (triggers.Count == 0) output.Add(Problem("no_trigger", "a flow needs a trigger"));
        foreach (var t in triggers.Skip(1)) output.Add(Problem("many_triggers", "a flow has one trigger", Str(t, "id")));

        foreach (var node in unique)
        {
            var id = Str(node, "id");
            var trigger = IsTrigger(node);
            if (id == null || !FlowModel.NodeIdPattern.IsMatch(id)) output.Add(Problem("invalid_id", $"the node id {Say(node["id"])} must match {FlowModel.NodeIdPatternSource}", id));
            else if (trigger && id != FlowModel.TriggerNodeId) output.Add(Problem("invalid_id", "the id of a trigger is \"trigger\"", id));
            else if (!trigger && id == FlowModel.TriggerNodeId) output.Add(Problem("invalid_id", "only a trigger is named \"trigger\"", id));
            if (node["name"] is { } name && !(FlowExpression.IsString(name, out var nameText) && nameText.Length <= FlowModel.MaxNodeNameLength))
                output.Add(Problem("invalid_field", $"name must be text of at most {FlowModel.MaxNodeNameLength} characters", id, field: "name"));
            var type = Str(node, "type");
            if (type == null || !registry.IsAvailable(type))
            {
                output.Add(Problem("unknown_type", $"the step type {Say(node["type"])} is not available", id));
                continue;
            }
            var step = registry.Get(type)!;
            var config = node["config"] as JsonObject ?? new JsonObject();
            foreach (var found in FlowConfigCheck.Check(step.ConfigSchema, config)) output.Add(found with { NodeId = id });
            // A step type's own checks of the values as written (after the schema)
            if (step.CheckConfig != null) foreach (var found in step.CheckConfig(config)) output.Add(Problem("invalid_field", found.Message, id, field: found.Field));
            foreach (var found in FlowSecretRules.Issues(step.ConfigSchema, config, step.Secrets, type == "trigger.webhook" ? "secret" : null)) output.Add(found with { NodeId = id });
            if (type == "trigger.webhook" && FlowSecretRules.WebhookSecretIssue(config["secret"]) is { } literal) output.Add(literal with { NodeId = id });
            if (type == "action.publishEvent" && FlowExpression.IsString(config["event"], out var eventType) && !eventType.Contains("{{", StringComparison.Ordinal) && context.ReservedEventType(eventType))
                output.Add(Problem("reserved_event_type", $"{eventType} is an event of another plugin: a flow cannot publish it", id, field: "event"));
            if (type == "control.waitForEvent" && FlowExpression.IsString(config["event"], out var waitEvent) && waitEvent.Contains('*'))
                output.Add(Problem("invalid_field", "event is one event type, not a pattern", id, field: "event"));
            if (type is "trigger.event" or "control.waitForEvent" && FlowExpression.IsString(config["event"], out var literalEvent) && !literalEvent.Contains("{{", StringComparison.Ordinal) && !literalEvent.Contains('*')
                && context.EventTrigger(literalEvent, FlowPermissionsOf(definition)) is { } refused)
                output.Add(Problem(refused.Code, refused.Message, id, field: "event"));
            if (type == "databases.query" && FlowExpression.IsString(config["sql"], out var sql) && sql.Contains("{{", StringComparison.Ordinal))
                output.Add(Problem("sql_template", "sql is not a template: write @name in the statement and give the value in parameters", id, field: "sql"));
            if (type == "control.waitForEvent" && FlowExpression.IsString(config["filter"], out var filter) && filter.Trim().Length > 0 && !filter.Contains("{{", StringComparison.Ordinal)
                && FlowExpression.Check(filter, registry.Expressions) is { } filterError)
                output.Add(Problem("invalid_expression", $"filter: {filterError.Message} (position {filterError.Position})", id, field: "filter"));
            if (type == "control.loop" && FlowExpression.IsString(config["as"], out var loopVar) && loopVar.Length > 0 && !System.Text.RegularExpressions.Regex.IsMatch(loopVar, @"^[a-z][a-zA-Z0-9_]{0,39}\z"))
                output.Add(Problem("invalid_field", "as must be a variable name: a letter, then letters, digits and _", id, field: "as"));
            if (type is "action.http" or "action.command") CheckStepCache(id, type, config, output);
            if (type == "cache.invalidate") CheckCacheInvalidate(id, config, context.CacheNamespaces, output);
            if (type == "human.task") foreach (var found in FlowTasks.Validate(config)) output.Add(found with { NodeId = id });

            if (context.MaxRunDays is { } days)
            {
                var limit = days * 86_400_000d;
                foreach (var field in type switch { "human.task" => new[] { "due" }, "control.wait" => ["duration"], "control.waitForEvent" => ["timeout"], _ => [] })
                    if (config[field] is { } v && FlowExpression.IsString(v, out var text) && !text.Contains("{{", StringComparison.Ordinal)
                        && (FlowModel.ParseDuration(v) ?? 0) is var ms && ms > limit && ms <= MaxWaitMs)
                        output.Add(Problem("invalid_field", $"{field} is longer than {days} days, the longest a run may live (setting maxRunDays)", id, field: field));
            }
            if (type == "control.wait")
            {
                var duration = NonEmpty(config["duration"]);
                var until = NonEmpty(config["until"]);
                if (!duration && !until) output.Add(Problem("missing_field", "a wait needs a duration or an until", id, field: "duration"));
                else if (duration && until) output.Add(Problem("invalid_field", "a wait takes a duration or an until, not both", id, field: "until"));
                else if (duration && FlowModel.ParseDuration(config["duration"]) is { } ms && ms > MaxWaitMs)
                    output.Add(Problem("invalid_field", "a wait is at most 30 days", id, field: "duration"));
            }
            if (trigger)
            {
                if (node["policy"] != null) output.Add(Problem("invalid_field", "a trigger has no policy", id, field: "policy"));
                if (type == "trigger.manual" && config["params"] != null)
                {
                    if (config["inputSchema"] != null) output.Add(Problem("invalid_field", "a manual trigger takes params or an input schema, not both", id, field: "inputSchema"));
                    foreach (var p in ParameterList.Validate(config["params"], "params")) output.Add(Problem(p.Code, p.Message, id, field: p.Field));
                }
            }
            else CheckPolicy(node, id ?? "", errorFrom.Contains(id ?? ""), output);

            var required = new List<string>(step.RequiredPermissions);
            if (type == "action.command" && FlowExpression.IsString(config["command"], out var command) && command.Trim().Length > 0 && !command.Contains("{{", StringComparison.Ordinal))
                required.AddRange(context.CommandPermissions(command));
            var missing = QdPermissionMatcher.Missing(granted, required.Distinct(StringComparer.Ordinal));
            if (missing.Count > 0) output.Add(Problem("missing_permission", $"the flow must grant {string.Join(", ", missing)} for {id}", id, field: "permissions"));
        }

        // Edges
        foreach (var edge in edges)
        {
            var edgeId = Str(edge, "id");
            if (!edgeIds.Add(edgeId ?? "\u0000")) output.Add(Problem("duplicate_id", $"the edge id {Say(edge["id"])} is used twice", edgeId: edgeId));
            var from = Str(edge, "from") is { } f && byId.TryGetValue(f, out var fn) ? fn : null;
            var to = Str(edge, "to") is { } t && byId.TryGetValue(t, out var tn) ? tn : null;
            if (from == null || to == null)
            {
                output.Add(Problem("unknown_node", $"the edge {Say(edge["id"])} leaves or enters a node that does not exist", edgeId: edgeId));
                continue;
            }
            validEdges.Add(edge);
            if (IsTrigger(to))
            {
                output.Add(Problem("unknown_port", "no edge enters a trigger", edgeId: edgeId));
                continue;
            }
            var fromType = Str(from, "type");
            var port = Str(edge, "port");
            if (fromType != null && registry.IsAvailable(fromType))
            {
                var ports = registry.NodePorts(fromType, from["config"] as JsonObject ?? new JsonObject());
                if (port == null || !ports.Contains(port))
                {
                    output.Add(Problem("unknown_port", $"{Str(from, "id")} has no port {Say(edge["port"])}", edgeId: edgeId));
                    continue;
                }
            }
            var key = $"{Str(from, "id")}\u0000{port}";
            if (!usedPorts.Add(key)) output.Add(Problem("unknown_port", $"the port {Say(edge["port"])} of {Str(from, "id")} already has an edge", edgeId: edgeId));
        }

        // Reachability from the first trigger
        if (triggers.Count > 0)
        {
            var next = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (var e in validEdges)
            {
                var from = Str(e, "from")!;
                if (!next.TryGetValue(from, out var l)) next[from] = l = [];
                l.Add(Str(e, "to")!);
            }
            var first = Str(triggers[0], "id") ?? "\u0000";
            var seen = new HashSet<string>(StringComparer.Ordinal) { first };
            var queue = new Queue<string>();
            queue.Enqueue(first);
            while (queue.Count > 0)
                foreach (var to in next.TryGetValue(queue.Dequeue(), out var l) ? l : [])
                    if (seen.Add(to)) queue.Enqueue(to);
            foreach (var node in unique)
            {
                var id = Str(node, "id");
                if (!seen.Contains(id ?? "\u0000") && !(IsTrigger(node) && !ReferenceEquals(node, triggers[0])))
                    output.Add(Problem("unreachable", $"no path from the trigger reaches {id}", id, severity: "warning"));
            }
        }

        // Cycles that pass through no wait
        var waits = unique.Where(n => Str(n, "type") is "control.wait" or "control.waitForEvent" or "human.task" or "control.loop" || (Str(n, "type") is { } t && registry.Get(t)?.ParksOnEvents == true)).Select(n => Str(n, "id") ?? "").ToHashSet(StringComparer.Ordinal);
        foreach (var id in CyclesWithoutWait(unique.Select(n => Str(n, "id") ?? "").ToList(), waits, validEdges.Select(e => (Str(e, "from")!, Str(e, "to")!)).ToList()))
            output.Add(Problem("cycle_without_wait", $"{id} is part of a cycle with no wait", id));
        // Two checks can find the same problem (the settings schema and a step's own rule): it is reported once
        var reported = new HashSet<(string, string?, string?, string?, string)>();
        return [.. output.Where(i => reported.Add((i.Code, i.NodeId, i.EdgeId, i.Field, i.Severity)))];
    }

    /// <summary>True when the issues hold no error.</summary>
    public static bool IsValid(IEnumerable<FlowIssue> issues) => !issues.Any(i => i.Severity == "error");
}
