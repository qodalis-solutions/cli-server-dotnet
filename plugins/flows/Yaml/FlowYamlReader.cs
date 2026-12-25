using System.Text;
using System.Text.Json.Nodes;
using Qodalis.Cli.Expressions;
using System.Text.Json.Serialization;
using YamlDotNet.Core;

namespace Qodalis.Cli.Plugin.Flows.Yaml;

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
/// YamlDotNet's parser gives the events and their marks; plain scalars are resolved, the refusals made and the issues placed by this class.
/// </summary>
public static class FlowYamlReader
{
    public const int MaxYamlBytes = 256 * 1024;

    /// <summary>Reads <paramref name="text"/>. <paramref name="context"/> decides which permissions exist (default: all of them).</summary>
    public static FlowYamlResult Read(string text, FlowStepRegistry registry, IFlowValidationContext? context = null, FlowYamlDefaults? defaults = null) =>
        new Reader(registry, context ?? new FlowValidationContext(_ => true), defaults).Run(text);

    private readonly record struct Pos(int Line, int Column);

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

    private readonly record struct Entry(string Key, YScalar KeyNode, YNode Value);

    private static readonly HashSet<string> Reserved = new(["steps", "runs", "schema", "yaml", "import", "sources"], StringComparer.Ordinal);
    private static readonly string[] LimitKeys = ["max_concurrent_runs", "overlap", "max_queued"];

    private sealed class Reader(FlowStepRegistry registry, IFlowValidationContext context, FlowYamlDefaults? defaults)
    {
        private readonly List<FlowYamlError> _errors = [];
        private FlowYamlLines _lines = new("");
        private string _text = "";

        public FlowYamlResult Run(string source)
        {
            var flows = new List<FlowYamlDocument>();
            if (Encoding.UTF8.GetByteCount(source) > MaxYamlBytes)
            {
                Error(new Pos(1, 1), "too_large", $"a text is at most {MaxYamlBytes / 1024} KB");
                return new(flows, Distinct());
            }
            _text = source.Length > 0 && source[0] == '\ufeff' ? source[1..] : source;
            _lines = new FlowYamlLines(_text);
            var parser = new Parser(new StringReader(_text));
            try
            {
                parser.MoveNext(); // the stream start
                while (parser.MoveNext() && parser.Current is YamlDotNet.Core.Events.DocumentStart)
                {
                    parser.MoveNext();
                    var builder = new FlowYamlTreeBuilder(_text);
                    var root = builder.ReadNode(parser);
                    // The document is read before the parser moves past its end, so a fault further on does not take it away
                    var before = _errors.Count;
                    foreach (var fault in builder.Faults) Error(Pos_(fault.Offset), fault.Code, fault.Message);
                    if (_errors.Count > before) continue;
                    if (IsEmpty(root)) continue;
                    if (ReadDocument(root) is { } flow) flows.Add(flow);
                }
            }
            catch (YamlException e)
            {
                // YamlDotNet's parser stops at an anchor on a value of a flow map ({a: &x 1, b: 2}), which is valid YAML: the tokens still tell what the
                // contract refuses, so the faults of the tokens are reported (every anchor, alias and tag on its own) instead of a syntax error
                var tokens = TokenFaults();
                if (tokens.Count > 0) foreach (var fault in tokens) Error(Pos_(fault.Offset), fault.Code, fault.Message);
                else Error(Pos_((int)Math.Min(e.Start.Index, _text.Length)), "yaml_syntax", e.Message.Split('\n')[0]);
            }
            return new(flows, Distinct());
        }

        private List<YFault> TokenFaults()
        {
            var faults = new List<YFault>();
            try
            {
                var scanner = new Scanner(new StringReader(_text), false);
                // The scanner recovers from an error by giving error tokens for ever: stop at the first, and never read more tokens than a text can hold
                for (var count = 0; scanner.MoveNext() && count <= _text.Length + 16; count++)
                {
                    switch (scanner.Current)
                    {
                        case YamlDotNet.Core.Tokens.Error: return faults;
                        case YamlDotNet.Core.Tokens.Anchor a: faults.Add(new((int)a.Start.Index, "yaml_unsupported", "anchors are not supported")); break;
                        case YamlDotNet.Core.Tokens.AnchorAlias a: faults.Add(new((int)a.Start.Index, "yaml_unsupported", "aliases are not supported")); break;
                        case YamlDotNet.Core.Tokens.Tag t: faults.Add(new((int)t.Start.Index, "yaml_unsupported", "tags are not supported")); break;
                    }
                }
            }
            catch (YamlException)
            {
                // The scanner failed too: what it found before is all there is
            }
            return faults;
        }

        // One fault gives one error: the same error found twice (a scalar read in two ways) is reported once
        private List<FlowYamlError> Distinct() => [.. _errors.DistinctBy(e => (e.Line, e.Column, e.Code, e.Message))];

        // ------------------------------------------------------------------------------------------------ positions

        private Pos Pos_(int offset)
        {
            var (line, column) = _lines.At(offset);
            return new Pos(line, column);
        }

        private Pos At(YNode? node) => node == null ? new Pos(1, 1) : Pos_(node.Start);

        private void Error(Pos at, string code, string message, string? field = null) => _errors.Add(new(at.Line, at.Column, code, message, field));

        // ------------------------------------------------------------------------------------------------ the tree

        private List<Entry> Entries(YMap map)
        {
            var output = new List<Entry>();
            foreach (var (key, value) in map.Items)
            {
                if (key is not YScalar scalar)
                {
                    Error(At(key), "invalid_type", "a key must be text");
                    continue;
                }
                output.Add(new(scalar.Value, scalar, value));
            }
            return output;
        }

        /// <summary>A scalar's value by the reading rule; <c>ok</c> is false (with an error) for <c>.inf</c> and <c>.nan</c>.</summary>
        private bool ScalarValue(YScalar node, out JsonNode? value)
        {
            value = null;
            if (!node.IsPlain)
            {
                value = JsonValue.Create(node.Value);
                return true;
            }
            var resolved = FlowYamlScalars.ResolvePlain(node.Value);
            if (resolved.Kind == PlainKind.Invalid)
            {
                Error(At(node), "invalid_type", ".inf and .nan are not allowed");
                return false;
            }
            value = resolved.Value;
            return true;
        }

        /// <summary>Any value as JSON; null when it is null (or a fault was reported).</summary>
        private JsonNode? ToJson(YNode node)
        {
            switch (node)
            {
                case YScalar scalar:
                    return ScalarValue(scalar, out var value) ? value : null;
                case YSeq seq:
                    return new JsonArray([.. seq.Items.Select(ToJson)]);
                case YMap map:
                {
                    var output = new JsonObject();
                    foreach (var e in Entries(map)) output[e.Key] = ToJson(e.Value);
                    return output;
                }
                default:
                    Error(At(node), "invalid_type", "this value cannot be read");
                    return null;
            }
        }

        /// <summary>A text value: a scalar that is a string (quoted or not, by the reading rule); else <c>invalid_type</c>.</summary>
        private string? TextOf(YNode node, string what)
        {
            if (node is not YScalar scalar)
            {
                Error(At(node), "invalid_type", $"{what} must be text");
                return null;
            }
            if (!ScalarValue(scalar, out var value)) return null;
            if (!FlowExpression.IsString(value, out var text))
            {
                Error(At(node), "invalid_type", $"{what} must be text");
                return null;
            }
            return text;
        }

        private Pos FirstKey(YMap map) => map.Items.Count > 0 ? At(map.Items[0].Key) : At(map);

        // ------------------------------------------------------------------------------------------------ a document

        private FlowYamlDocument? ReadDocument(YNode root)
        {
            if (root is not YMap rootMap)
            {
                Error(At(root), "invalid_type", "a flow is a map");
                return null;
            }
            var start = _errors.Count;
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
            if (_errors.Count > start || built == null || name == null) return null;

            var definition = FlowModel.Canonicalize(built.Definition, registry);
            var issues = FlowValidator.Validate(definition, registry, context);
            var warnings = new List<FlowIssue>();
            foreach (var issue in issues)
            {
                if (issue.Severity == "error") Error(IssuePosition(issue, built, definition, docStart), issue.Code, issue.Message, issue.Field);
                else warnings.Add(issue);
            }
            if (_errors.Count > start) return null;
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
        private static bool IsEmpty(YNode node) => node is YScalar { IsPlain: true, Value.Length: 0 };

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
            var start = _errors.Count;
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
            foreach (var e in entries)
            {
                if (e.Key == "type") continue;
                if (e.Key == "name")
                {
                    name = TextOf(e.Value, "name");
                    continue;
                }
                if (e.Key == "next")
                {
                    hasNext = true;
                    Target(e.Value, known, "next", true, out next);
                    continue;
                }
                var property = builtIn || !registry.Has(type) ? PropertyOf(properties, e.Key, !registry.Has(type)) : null;
                if (property == null)
                {
                    Error(At(e.KeyNode), "unknown_key", $"{e.Key} is not a setting of {written}");
                    continue;
                }
                config[property] = ToJson(e.Value);
            }
            if (_errors.Count > start) return null;
            var node = new JsonObject { ["id"] = FlowModel.TriggerNodeId, ["type"] = type, ["config"] = config };
            if (name != null) node["name"] = name;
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
            var start = _errors.Count;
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
            var wiring = FlowYamlNames.WiringKeys(type);
            var config = new JsonObject();
            var policy = new JsonObject();
            var stepEdges = new List<(string Port, string? To)>();
            string? name = null;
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
                config[property] = ToJson(e.Value);
            }
            if (_errors.Count > start) return null;
            if (wiring.Contains("next"))
            {
                var to = hasNext ? explicitNext : following;
                if (to != null) stepEdges.Add(("out", to));
            }
            if (onErrorTarget != null) stepEdges.Add(("error", onErrorTarget));
            foreach (var edge in stepEdges)
                if (edge.To != null) edges.Add(new JsonObject { ["id"] = "", ["from"] = id, ["to"] = edge.To, ["port"] = edge.Port });
            var node = new JsonObject { ["id"] = id, ["type"] = type, ["config"] = config };
            if (name != null) node["name"] = name;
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
