using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Qodalis.Server.Definitions;
using Qodalis.Server.Expressions;
using Pos = Qodalis.Server.Definitions.YamlPos;
using Entry = Qodalis.Server.Definitions.YamlEntry;

namespace Qodalis.Server.Plugin.Flows.Yaml;

/// <summary>One problem of a text: <c>Line</c> and <c>Column</c> count from 1 from the start of the whole text.</summary>
public sealed record FlowYamlError(int Line, int Column, string Code, string Message, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Field = null);

/// <summary>A flow read from YAML: the stored shape plus the line of its document and the warnings of its validation.</summary>
public sealed record FlowYamlDocument(string Name, string Title, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Description, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Enabled, JsonObject Definition, int Line, IReadOnlyList<FlowIssue> Issues);

/// <summary>What <see cref="FlowYamlReader.Read"/> gives: the flows of the documents without errors, and every error. A document with errors has no entry in <c>Flows</c>.</summary>
public sealed record FlowYamlResult(IReadOnlyList<FlowYamlDocument> Flows, IReadOnlyList<FlowYamlError> Errors);

/// <summary>The code view of one flow: a missing <c>name</c> and <c>title</c> keep these.</summary>
public sealed record FlowYamlDefaults(string? Name = null, string? Title = null);

/// <summary>
/// Reads YAML (or JSON) into flows (contract section 8, "Reading"): flows with their definitions in canonical form, and errors with line and column.
/// The generic half (scalars, positions, the refusals) is <see cref="YamlTreeReader"/> in the abstractions; the flow's own keys and issues are placed here.
/// </summary>
public static class FlowYamlReader
{
    public const int MaxYamlBytes = 256 * 1024;

    /// <summary>Reads <paramref name="text"/>. <paramref name="context"/> decides which permissions exist (default: all of them).</summary>
    public static FlowYamlResult Read(string text, FlowStepRegistry registry, IFlowValidationContext? context = null, FlowYamlDefaults? defaults = null) =>
        new Reader(registry, context ?? new FlowValidationContext(_ => true), defaults).Run(text);

    /// <summary>Where the parts of one step (or the trigger) are written, to point a validation issue at the right key.</summary>
    private sealed class NodeSource
    {
        public Pos Start;
        public Pos IdKey;
        public Pos? IdValue;
        public Pos? TypeKey;
        public Dictionary<string, Pos> Keys = new(StringComparer.Ordinal);
        public Dictionary<string, Pos> WithKeys = new(StringComparer.Ordinal);
        public Dictionary<string, Pos> RetryKeys = new(StringComparer.Ordinal);
    }

    private sealed class Built
    {
        public required JsonObject Definition { get; init; }
        public Dictionary<string, NodeSource> Sources { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, Pos> Keys { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, Pos> LimitsKeys { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, List<Pos>> Ids { get; } = new(StringComparer.Ordinal);
        public Pos? Stored { get; init; }
    }

    private static readonly HashSet<string> Reserved = new(FlowModel.ReservedFlowNames, StringComparer.Ordinal);
    /// <summary>Words an outcome may be named but not wired by as a step key: they are keys of a step or of a task. Such an outcome is wired by <c>next</c> in its <c>outcomes</c> entry.</summary>
    private static readonly HashSet<string> TaskCollisions = new([.. FlowYamlNames.StepReservedKeys, "title", "description", "actors", "form", "outcomes", "due", "remind"], StringComparer.Ordinal);

    private static readonly string[] LimitKeys = ["max_concurrent_runs", "overlap", "max_queued"];

    private sealed class Reader(FlowStepRegistry registry, IFlowValidationContext context, FlowYamlDefaults? defaults) : YamlTreeReader
    {
        public FlowYamlResult Run(string source)
        {
            var flows = ReadDocuments(source, MaxYamlBytes, ReadDocument);
            return new(flows, [.. DistinctErrors().Select(e => new FlowYamlError(e.Line, e.Column, e.Code, e.Message, e.Field))]);
        }

        // ------------------------------------------------------------------------------------------------ a document

        private FlowYamlDocument? ReadDocument(YNode root)
        {
            if (root is not YMap rootMap)
            {
                Error(At(root), "invalid_type", "a flow is a map");
                return null;
            }
            var start = Errors.Count;
            var entries = Entries(rootMap);
            var stored = entries.Any(e => e.Key == "definition") && !entries.Any(e => e.Key is "trigger" or "steps");
            IReadOnlyList<string> allowed = stored ? ["name", "title", "description", "enabled", "definition"] : FlowYamlNames.DocumentKeys;
            foreach (var e in entries)
                if (!allowed.Contains(e.Key)) Error(At(e.KeyNode), "unknown_key", $"{e.Key} is not a key of a flow");
            Entry? Get(string key) => entries.FirstOrDefault(e => e.Key == key) is { Key: not null } found ? found : null;
            var docStart = FirstKey(rootMap);

            var name = defaults?.Name;
            var title = defaults?.Title;
            string? description = null;
            bool? enabled = null;
            if (Get("name") is { } nameEntry)
            {
                var value = TextOf(nameEntry.Value, "name");
                if (value != null)
                {
                    name = value;
                    if (!FlowModel.FlowNamePattern.IsMatch(value) || Reserved.Contains(value))
                        Error(At(nameEntry.Value), "invalid_field", $"{value} is not a valid flow name (lower case letters, digits and -, starting with a letter, at most 60; not {string.Join(", ", Reserved)})", "name");
                }
            }
            else if (name == null) Error(docStart, "missing_field", "name is required", "name");
            if (Get("title") is { } titleEntry) title = TextOf(titleEntry.Value, "title") ?? title;
            if (Get("description") is { } descriptionEntry) description = TextOf(descriptionEntry.Value, "description");
            if (Get("enabled") is { } enabledEntry)
            {
                var ok = false;
                JsonNode? value = null;
                var isScalar = enabledEntry.Value is YScalar;
                if (enabledEntry.Value is YScalar s) ok = ScalarValue(s, out value);
                if (ok && FlowExpression.IsBool(value, out var flag)) enabled = flag;
                else if (!(isScalar && !ok)) Error(At(enabledEntry.Value), "invalid_type", "enabled must be true or false");
            }

            Built? built = stored ? ReadStored(Get("definition")!.Value) : ReadFlow(entries, docStart);
            if (Errors.Count > start || built == null || name == null) return null;

            var definition = FlowModel.Canonicalize(built.Definition, registry);
            var issues = FlowValidator.Validate(definition, registry, context);
            var warnings = new List<FlowIssue>();
            foreach (var issue in issues)
            {
                if (issue.Severity == "error") Error(IssuePosition(issue, built, definition, docStart), issue.Code, issue.Message, issue.Field);
                else warnings.Add(issue);
            }
            if (Errors.Count > start) return null;
            return new FlowYamlDocument(name, title ?? name, string.IsNullOrEmpty(description) ? null : description, enabled, definition, docStart.Line, warnings);
        }

        private Built? ReadStored(Entry entry)
        {
            var definitionValue = entry.Value;
            var value = ToJson(definitionValue);
            if (value is not JsonObject o || o["nodes"] is not JsonArray || o["edges"] is not JsonArray)
            {
                Error(At(definitionValue), "invalid_type", "definition must hold the lists nodes and edges");
                return null;
            }
            return new Built { Definition = o, Stored = At(entry.KeyNode) };
        }

        // ------------------------------------------------------------------------------------------------ the flow body

        private Built? ReadFlow(List<Entry> entries, Pos docStart)
        {
            Entry? Get(string key) => entries.FirstOrDefault(e => e.Key == key) is { Key: not null } found ? found : null;
            var definition = new JsonObject { ["schema"] = 1, ["nodes"] = new JsonArray(), ["edges"] = new JsonArray() };
            var nodes = (JsonArray)definition["nodes"]!;
            var edges = (JsonArray)definition["edges"]!;
            var built = new Built { Definition = definition };
            foreach (var e in entries) built.Keys[e.Key] = At(e.KeyNode);

            if (Get("permissions") is { } permissions)
            {
                var value = ToJson(permissions.Value);
                if (value is not JsonArray list) Error(At(permissions.Value), "invalid_type", "permissions must be a list");
                else definition["permissions"] = list;
            }
            if (Get("runners") is { } runners)
            {
                if (runners.Value is not YMap) Error(At(runners.Value), "invalid_type", "runners must be a map: users, groups, permission");
                else definition["runners"] = ToJson(runners.Value);
            }
            if (Get("scope") is { } scope)
            {
                if (scope.Value is not YMap) Error(At(scope.Value), "invalid_type", "scope must be a map: plugin, id");
                else definition["scope"] = ToJson(scope.Value);
            }
            if (Get("variables") is { } variables)
            {
                if (variables.Value is not YMap) Error(At(variables.Value), "invalid_type", "variables must be a map");
                else definition["variables"] = ToJson(variables.Value);
            }
            if (Get("limits") is { } limits)
            {
                if (limits.Value is not YMap limitsMap) Error(At(limits.Value), "invalid_type", "limits must be a map");
                else
                {
                    var output = new JsonObject();
                    foreach (var e in Entries(limitsMap))
                    {
                        if (!LimitKeys.Contains(e.Key))
                        {
                            Error(At(e.KeyNode), "unknown_key", $"{e.Key} is not a limit");
                            continue;
                        }
                        var camel = FlowYamlNames.SnakeToCamel(e.Key);
                        built.LimitsKeys[camel] = At(e.KeyNode);
                        output[camel] = ToJson(e.Value);
                    }
                    definition["limits"] = output;
                }
            }

            // The steps' ids first, so every wiring target can be checked
            var stepList = new List<(YMap Map, string? Id)>();
            if (Get("steps") is { } stepsEntry && !IsEmpty(stepsEntry.Value))
            {
                if (stepsEntry.Value is not YSeq seq) Error(At(stepsEntry.Value), "invalid_type", "steps must be a list");
                else
                {
                    foreach (var item in seq.Items)
                    {
                        if (item is not YMap itemMap)
                        {
                            Error(At(item), "invalid_type", "a step is a map");
                            continue;
                        }
                        stepList.Add((itemMap, null));
                    }
                }
            }
            var known = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < stepList.Count; i++)
            {
                var idEntry = Entries(stepList[i].Map).FirstOrDefault(e => e.Key == "id");
                if (idEntry.Key != null && idEntry.Value is YScalar scalar && ScalarValue(scalar, out var value) && FlowExpression.IsString(value, out var id))
                {
                    stepList[i] = (stepList[i].Map, id);
                    known.Add(id);
                }
            }

            if (Get("trigger") is not { } trigger) Error(docStart, "missing_field", "trigger is required", "trigger");
            else if (trigger.Value is not YMap triggerMap) Error(At(trigger.Value), "invalid_type", "trigger must be a map");
            else if (ReadTrigger(triggerMap, known, stepList.Count > 0 ? stepList[0].Id : null, edges) is { } read)
            {
                nodes.Add(read.Node);
                built.Sources[FlowModel.TriggerNodeId] = read.Source;
            }
            var used = new HashSet<string>(StringComparer.Ordinal);
            for (var index = 0; index < stepList.Count; index++)
            {
                var read = ReadStep(stepList[index].Map, known, index + 1 < stepList.Count ? stepList[index + 1].Id : null, edges, used);
                if (read == null) continue;
                var id = FlowModel.Text(read.Value.Node, "id")!;
                nodes.Add(read.Value.Node);
                built.Sources.TryAdd(id, read.Value.Source);
                if (!built.Ids.TryGetValue(id, out var list)) built.Ids[id] = list = [];
                list.Add(read.Value.Source.IdValue ?? read.Value.Source.IdKey);
            }

            if (Get("layout") is { } layout)
            {
                if (layout.Value is not YMap layoutMap) Error(At(layout.Value), "invalid_type", "layout must be a map");
                else
                {
                    var nodeIds = new HashSet<string>(known, StringComparer.Ordinal) { FlowModel.TriggerNodeId };
                    foreach (var e in Entries(layoutMap))
                    {
                        if (!nodeIds.Contains(e.Key))
                        {
                            Error(At(e.KeyNode), "unknown_node", $"layout names {e.Key}, which is not a step");
                            continue;
                        }
                        var point = ToJson(e.Value);
                        var valid = point is JsonArray { Count: 2 } pair && FlowExpression.IsNumber(pair[0], out _) && FlowExpression.IsNumber(pair[1], out _);
                        if (!valid)
                        {
                            Error(At(e.Value), "invalid_type", $"the position of {e.Key} is [x, y]");
                            continue;
                        }
                        var node = nodes.OfType<JsonObject>().FirstOrDefault(n => FlowModel.Text(n, "id") == e.Key);
                        var xy = (JsonArray)point!;
                        if (node != null) node["position"] = new JsonObject { ["x"] = xy[0]!.DeepClone(), ["y"] = xy[1]!.DeepClone() };
                    }
                }
            }
            return built;
        }

        // An empty value (`steps:`) is a null scalar
                /// <summary>The edge a wiring value makes: a step id or <c>end</c> (no edge, <paramref name="id"/> null). False when a fault was reported.</summary>
        private bool Target(YNode node, HashSet<string> known, string what, bool allowEnd, out string? id)
        {
            id = null;
            if (node is not YScalar scalar)
            {
                Error(At(node), "invalid_type", $"{what} must be a step id{(allowEnd ? " or end" : "")}");
                return false;
            }
            if (!ScalarValue(scalar, out var value)) return false;
            if (!FlowExpression.IsString(value, out var text))
            {
                Error(At(node), "invalid_type", $"{what} must be a step id{(allowEnd ? " or end" : "")}");
                return false;
            }
            if (allowEnd && text == "end") return true;
            if (!known.Contains(text))
            {
                Error(At(node), "unknown_node", $"{what} names {text}, which is not a step");
                return false;
            }
            id = text;
            return true;
        }

        private NodeSource NewSource(YMap map, List<Entry> entries)
        {
            var source = new NodeSource { Start = FirstKey(map), IdKey = FirstKey(map) };
            foreach (var e in entries) source.Keys[e.Key] = At(e.KeyNode);
            return source;
        }

        private (JsonObject Node, NodeSource Source)? ReadTrigger(YMap map, HashSet<string> known, string? first, JsonArray edges)
        {
            var start = Errors.Count;
            var entries = Entries(map);
            var source = NewSource(map, entries);
            var typeEntry = entries.FirstOrDefault(e => e.Key == "type");
            if (typeEntry.Key == null)
            {
                Error(FirstKey(map), "missing_field", "trigger.type is required", "trigger.type");
                return null;
            }
            var written = TextOf(typeEntry.Value, "type");
            if (written == null) return null;
            var type = FlowYamlNames.FullTypeName(written, true);
            source.TypeKey = At(typeEntry.KeyNode);
            var builtIn = FlowYamlNames.IsBuiltInType(type);
            var properties = Properties(type);
            var config = new JsonObject();
            string? next = null;
            var hasNext = false;
            string? name = null;
            string? lane = null;
            foreach (var e in entries)
            {
                if (e.Key == "type") continue;
                if (e.Key == "name")
                {
                    name = TextOf(e.Value, "name");
                    continue;
                }
                if (e.Key == "lane")
                {
                    lane = TextOf(e.Value, "lane");
                    continue;
                }
                if (e.Key == "next")
                {
                    hasNext = true;
                    Target(e.Value, known, "next", true, out next);
                    continue;
                }
                var property = PropertyOf(properties, e.Key, !registry.Has(type));
                if (property == null)
                {
                    Error(At(e.KeyNode), "unknown_key", $"{e.Key} is not a setting of {written}");
                    continue;
                }
                config[property] = ToJson(e.Value);
            }
            if (Errors.Count > start) return null;
            var node = new JsonObject { ["id"] = FlowModel.TriggerNodeId, ["type"] = type, ["config"] = config };
            if (name != null) node["name"] = name;
            if (lane != null) node["lane"] = lane;
            var to = hasNext ? next : first;
            if (to != null) edges.Add(new JsonObject { ["id"] = "", ["from"] = FlowModel.TriggerNodeId, ["to"] = to, ["port"] = "out" });
            return (node, source);
        }

        private List<string> Properties(string type) =>
            registry.Get(type)?.ConfigSchema["properties"] is JsonObject props ? [.. props.Select(p => p.Key)] : [];

        /// <summary>The config key a written snake_case key stands for; for a type the registry does not know any key is accepted.</summary>
        private static string? PropertyOf(List<string> properties, string key, bool lenient)
        {
            var found = properties.FirstOrDefault(p => FlowYamlNames.CamelToSnake(p) == key);
            if (found != null) return found;
            return lenient ? FlowYamlNames.SnakeToCamel(key) : null;
        }

        private (JsonObject Node, NodeSource Source)? ReadStep(YMap map, HashSet<string> known, string? following, JsonArray edges, HashSet<string> used)
        {
            var start = Errors.Count;
            var entries = Entries(map);
            var source = NewSource(map, entries);
            var idEntry = entries.FirstOrDefault(e => e.Key == "id");
            var typeEntry = entries.FirstOrDefault(e => e.Key == "type");
            if (idEntry.Key == null) Error(FirstKey(map), "missing_field", "a step needs an id", "id");
            if (typeEntry.Key == null) Error(FirstKey(map), "missing_field", "a step needs a type", "type");
            if (idEntry.Key == null || typeEntry.Key == null) return null;
            var id = TextOf(idEntry.Value, "id");
            var written = TextOf(typeEntry.Value, "type");
            if (id == null || written == null) return null;
            source.IdKey = At(idEntry.KeyNode);
            source.IdValue = At(idEntry.Value);
            source.TypeKey = At(typeEntry.KeyNode);
            if (id == "end" || id == FlowModel.TriggerNodeId || !FlowModel.NodeIdPattern.IsMatch(id))
            {
                Error(At(idEntry.Value), "invalid_id", id is "end" or "trigger" ? $"{id} cannot be the id of a step" : $"{id} is not a valid step id (lower case letters, digits and _, starting with a letter, at most 40)", "id");
                return null;
            }
            used.Add(id);
            var type = FlowYamlNames.FullTypeName(written);
            var builtIn = FlowYamlNames.IsBuiltInType(type);
            var properties = Properties(type);
            var wiring = FlowYamlNames.WiringKeys(type, registry.Has(type) ? registry.Ports(type) : null);
            // A task is wired by its outcomes (the names of its `outcomes` list, else approve and reject) and by `timeout`
            var isTask = type == "human.task";
            var taskKeys = new HashSet<string>(StringComparer.Ordinal);
            if (isTask)
            {
                var writtenOutcomes = entries.FirstOrDefault(e => e.Key == "outcomes");
                var list = writtenOutcomes.Key != null ? ToJson(writtenOutcomes.Value) as JsonArray : null;
                foreach (var o in list is { Count: > 0 } ? list : FlowTasks.DefaultOutcomes())
                    if (o is JsonObject obj && FlowExpression.IsString(obj["name"], out var outcomeName)) taskKeys.Add(outcomeName);
                taskKeys.Add("timeout");
            }
            var wiredByOutcome = new HashSet<string>(StringComparer.Ordinal);
            var wiredByKey = new List<(string Name, YNode KeyNode)>();
            var config = new JsonObject();
            var policy = new JsonObject();
            var stepEdges = new List<(string Port, string? To)>();
            string? name = null;
            string? lane = null;
            string? explicitNext = null;
            var hasNext = false;
            string? onErrorTarget = null;
            foreach (var e in entries)
            {
                var key = e.Key;
                if (key is "id" or "type") continue;
                if (key == "name")
                {
                    name = TextOf(e.Value, "name");
                    continue;
                }
                if (key == "lane")
                {
                    lane = TextOf(e.Value, "lane");
                    continue;
                }
                if (key == "with")
                {
                    if (e.Value is not YMap withMap)
                    {
                        Error(At(e.Value), "invalid_type", "with must be a map");
                        continue;
                    }
                    foreach (var w in Entries(withMap))
                    {
                        source.WithKeys[w.Key] = At(w.KeyNode);
                        config[w.Key] = ToJson(w.Value);
                    }
                    continue;
                }
                if (key == "retry")
                {
                    if (e.Value is not YMap retryMap)
                    {
                        Error(At(e.Value), "invalid_type", "retry must be a map");
                        continue;
                    }
                    foreach (var r in Entries(retryMap))
                    {
                        var field = r.Key switch { "times" => "retries", "delay" => "retryDelay", "strategy" => "retryStrategy", _ => null };
                        if (field == null)
                        {
                            Error(At(r.KeyNode), "unknown_key", $"{r.Key} is not a retry setting (times, delay, strategy)");
                            continue;
                        }
                        source.RetryKeys[r.Key] = At(r.KeyNode);
                        policy[field] = ToJson(r.Value);
                    }
                    continue;
                }
                if (isTask && key == "outcomes" && e.Value is YSeq outcomeSeq)
                {
                    // Each outcome carries its wiring: `next` is a step id or end; the JSON model keeps it as an edge by port
                    var outcomeList = new JsonArray();
                    foreach (var item in outcomeSeq.Items)
                    {
                        if (item is not YMap itemMap)
                        {
                            outcomeList.Add(ToJson(item));
                            continue;
                        }
                        var outcome = new JsonObject();
                        YNode? nextNode = null;
                        foreach (var f in Entries(itemMap))
                        {
                            if (f.Key == "next") nextNode = f.Value;
                            else outcome[f.Key] = ToJson(f.Value);
                        }
                        outcomeList.Add(outcome);
                        if (nextNode != null && FlowExpression.IsString(outcome["name"], out var outcomeName) && Target(nextNode, known, $"{outcomeName} next", true, out var outcomeTo))
                        {
                            stepEdges.Add((outcomeName, outcomeTo));
                            wiredByOutcome.Add(outcomeName);
                        }
                    }
                    config["outcomes"] = outcomeList;
                    continue;
                }
                if (FlowYamlNames.PortKeysOf(type, registry.Has(type) ? registry.Ports(type) : null) is { } portKeys)
                {
                    if (key == portKeys.PrimaryKey && portKeys.PrimaryKey != "next")
                    {
                        hasNext = true;
                        Target(e.Value, known, key, true, out explicitNext);
                        continue;
                    }
                    var other = portKeys.Others.FirstOrDefault(o => o.Key == key);
                    if (other.Key != null)
                    {
                        if (Target(e.Value, known, key, true, out var otherTo)) stepEdges.Add((other.Port, otherTo));
                        continue;
                    }
                }
                if (key == "timeout" && type == "control.waitForEvent")
                {
                    // For this step `timeout` is the setting (how long to wait); the port is wired by `on_timeout`
                    config["timeout"] = ToJson(e.Value);
                    continue;
                }
                if (isTask && taskKeys.Contains(key) && !(TaskCollisions.Contains(key) && key != "timeout"))
                {
                    if (Target(e.Value, known, key, true, out var keyTo))
                    {
                        stepEdges.Add((key, keyTo));
                        wiredByKey.Add((key, e.KeyNode));
                    }
                    continue;
                }
                if (key == "timeout")
                {
                    policy["timeout"] = ToJson(e.Value);
                    continue;
                }
                if (FlowYamlNames.StepReservedKeys.Contains(key) && key is not ("cases" or "default"))
                {
                    if (!wiring.Contains(key))
                    {
                        Error(At(e.KeyNode), "unknown_key", $"{key} is not a key of {written}");
                        continue;
                    }
                    if (key == "next")
                    {
                        hasNext = true;
                        Target(e.Value, known, "next", true, out explicitNext);
                    }
                    else if (key is "then" or "else")
                    {
                        if (Target(e.Value, known, key, true, out var to)) stepEdges.Add((key == "then" ? "true" : "false", to));
                    }
                    else if (key == "on_error")
                    {
                        JsonNode? value = null;
                        var ok = e.Value is YScalar sv && ScalarValue(sv, out value);
                        if (ok && FlowExpression.IsString(value, out var mode) && mode is "continue" or "fail") policy["onError"] = mode;
                        else if (Target(e.Value, known, "on_error", false, out var to) && to != null)
                        {
                            onErrorTarget = to;
                            policy["onError"] = "branch";
                        }
                    }
                    continue;
                }
                if (key == "cases" && type == "control.switch")
                {
                    if (e.Value is not YMap casesMap)
                    {
                        Error(At(e.Value), "invalid_type", "cases must be a map of case: step");
                        continue;
                    }
                    var cases = new JsonArray();
                    foreach (var c in Entries(casesMap))
                    {
                        cases.Add(c.Key);
                        if (Target(c.Value, known, $"case {c.Key}", true, out var to)) stepEdges.Add(($"case:{c.Key}", to));
                    }
                    config["cases"] = cases;
                    continue;
                }
                if (key == "default" && type == "control.switch")
                {
                    if (Target(e.Value, known, "default", true, out var to)) stepEdges.Add(("default", to));
                    continue;
                }
                var property = builtIn ? PropertyOf(properties, key, false) : null;
                if (property == null)
                {
                    Error(At(e.KeyNode), "unknown_key", $"{key} is not a setting of {written}{(builtIn ? "" : " (settings of this step go under with)")}");
                    continue;
                }
                var read = ToJson(e.Value);
                // `cache: { key, ttl_seconds }` is written in snake_case like the other settings; the definition holds ttlSeconds
                if (property == "cache" && read is JsonObject cache && cache["ttl_seconds"] is { } seconds && !cache.ContainsKey("ttlSeconds"))
                {
                    cache.Remove("ttl_seconds");
                    cache["ttlSeconds"] = seconds;
                }
                config[property] = read;
            }
            foreach (var (keyName, keyNode) in wiredByKey)
                if (wiredByOutcome.Contains(keyName)) Error(At(keyNode), "invalid_field", $"{keyName} is wired by its outcome already (outcomes[].next): remove the key {keyName}");
            if (Errors.Count > start) return null;
            var primary = FlowYamlNames.PortKeysOf(type, registry.Has(type) ? registry.Ports(type) : null) is { } pk ? (Key: pk.PrimaryKey, Port: pk.PrimaryPort) : (Key: "next", Port: "out");
            if (wiring.Contains(primary.Key))
            {
                var to = hasNext ? explicitNext : following;
                if (to != null) stepEdges.Add((primary.Port, to));
            }
            if (onErrorTarget != null) stepEdges.Add(("error", onErrorTarget));
            foreach (var edge in stepEdges)
                if (edge.To != null) edges.Add(new JsonObject { ["id"] = "", ["from"] = id, ["to"] = edge.To, ["port"] = edge.Port });
            var node = new JsonObject { ["id"] = id, ["type"] = type, ["config"] = config };
            if (name != null) node["name"] = name;
            if (lane != null) node["lane"] = lane;
            if (policy.Count > 0) node["policy"] = policy;
            return (node, source);
        }

        // ------------------------------------------------------------------------------------------------ issue positions

        private static readonly Dictionary<string, string> RetryMembers = new(StringComparer.Ordinal) { ["retries"] = "times", ["retryDelay"] = "delay", ["retryStrategy"] = "strategy" };

        private Pos IssuePosition(FlowIssue issue, Built built, JsonObject definition, Pos docStart)
        {
            var whole = built.Stored ?? new Pos(1, 1);
            var nodeId = issue.NodeId;
            if (nodeId == null && issue.EdgeId != null)
                nodeId = (definition["edges"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(e => FlowModel.Text(e, "id") == issue.EdgeId) is { } edge ? FlowModel.Text(edge, "from") : null;
            var field = issue.Field;
            if (nodeId == null)
            {
                if (field == null) return whole;
                if (field is "permissions" or "variables") return built.Keys.TryGetValue(field, out var k) ? k : whole;
                if (field.StartsWith("limits.", StringComparison.Ordinal))
                {
                    if (built.LimitsKeys.TryGetValue(field[7..], out var lk)) return lk;
                    return built.Keys.TryGetValue("limits", out var limits) ? limits : whole;
                }
                return whole;
            }
            if (!built.Sources.TryGetValue(nodeId, out var source)) return built.Stored ?? docStart;
            if (issue.Code == "duplicate_id" && built.Ids.TryGetValue(nodeId, out var all) && all.Count > 1) return all[^1];
            if (issue.Code == "unknown_type" && source.TypeKey is { } typeKey) return typeKey;
            if (field == null) return source.IdKey;
            if (field == "permissions") return built.Keys.TryGetValue("permissions", out var pk) ? pk : source.IdKey;
            if (field == "name") return source.Keys.TryGetValue("name", out var nk) ? nk : source.IdKey;
            if (field.StartsWith("policy.", StringComparison.Ordinal))
            {
                var member = field[7..];
                if (RetryMembers.TryGetValue(member, out var retry)) return source.RetryKeys.TryGetValue(retry, out var rk) ? rk : source.IdKey;
                if (member == "timeout") return source.Keys.TryGetValue("timeout", out var tk) ? tk : source.IdKey;
                if (member == "onError") return source.Keys.TryGetValue("on_error", out var ok) ? ok : source.IdKey;
            }
            var top = field.Split('.')[0];
            if (source.Keys.TryGetValue(FlowYamlNames.CamelToSnake(top), out var key)) return key;
            return source.WithKeys.TryGetValue(top, out var wk) ? wk : source.IdKey;
        }
    }
}
