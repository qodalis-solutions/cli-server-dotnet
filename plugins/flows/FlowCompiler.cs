using Qodalis.Server.Expressions;
using System.Text.Json.Nodes;

namespace Qodalis.Server.Plugin.Flows;

/// <summary>A node's policy with its defaults applied (durations in milliseconds).</summary>
public sealed record CompiledPolicy(int Retries, long RetryDelayMs, string RetryStrategy, long TimeoutMs, string OnError);

/// <summary>The limits of a compiled definition.</summary>
public sealed record CompiledLimits(int MaxConcurrentRuns, string Overlap, int MaxQueued);

/// <summary>Renders a node's config on a context (the JSON object the expressions read); throws the text of a problem a parse found.</summary>
public delegate JsonNode? FlowConfigRenderer(JsonNode? context, FlowEvalOptions? options);

public sealed class CompiledNode
{
    public required string Id { get; init; }
    public required string Type { get; init; }

    /// <summary>The node's config as written.</summary>
    public required JsonObject Config { get; init; }

    /// <summary>The type's <c>ConfigSchema</c> when the type was registered while compiling.</summary>
    public JsonObject? Schema { get; init; }

    /// <summary>The type was registered and <c>Inline</c> (pure) when compiled.</summary>
    public bool Inline { get; init; }

    /// <summary>The step type reads <c>secrets</c> in its settings (contract 22.2).</summary>
    public bool Secrets { get; init; }

    /// <summary>For a <c>control.loop</c>: the nodes of its body (reachable from its <c>each</c> port without passing through the loop, and able to come back to it). Null for other types.</summary>
    public IReadOnlySet<string>? Body { get; internal set; }

    public required CompiledPolicy Policy { get; init; }

    public required FlowConfigRenderer Render { get; init; }

    /// <summary>
    /// For a loop: the renderer of the same config with <c>items</c> as an empty list, used from the second pass on, when the loop reads its list from the cursor in <c>vars</c>
    /// (rendering <c>items</c> again would copy the whole list on every pass). Null for any other type.
    /// </summary>
    public FlowConfigRenderer? RenderWhileLooping { get; init; }
}

/// <summary>An immutable graph of a definition: adjacency by port, resolved step types, parsed templates and expressions, policy with defaults.</summary>
public sealed class CompiledGraph
{
    private readonly Dictionary<string, string> _edges;

    internal CompiledGraph(JsonObject definition, IReadOnlyDictionary<string, CompiledNode> nodes, Dictionary<string, string> edges, CompiledLimits limits, IReadOnlyList<string> permissions, JsonObject variables)
    {
        Definition = definition;
        Nodes = nodes;
        _edges = edges;
        Limits = limits;
        Permissions = permissions;
        Variables = variables;
    }

    public JsonObject Definition { get; }
    public IReadOnlyDictionary<string, CompiledNode> Nodes { get; }
    public CompiledLimits Limits { get; }
    public IReadOnlyList<string> Permissions { get; }

    /// <summary>The initial variables (never modify: clone).</summary>
    public JsonObject Variables { get; }

    /// <summary>The node an edge from <paramref name="nodeId"/> through <paramref name="port"/> enters.</summary>
    public string? Next(string nodeId, string port) => _edges.GetValueOrDefault(nodeId + "\0" + port);
}

public static class FlowCompiler
{
    /// <summary>
    /// The body of a loop: the nodes on a path that leaves its <c>each</c> port and comes back to the loop without passing through it. A token coming back from one of them
    /// continues the loop; from anywhere else it starts it over.
    /// </summary>
    private static HashSet<string> BodyOf(string loopId, Dictionary<string, string> edges)
    {
        var forward = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var backward = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (key, to) in edges)
        {
            var from = key[..key.IndexOf('\0')];
            if (!forward.TryGetValue(from, out var f)) forward[from] = f = [];
            f.Add(to);
            if (!backward.TryGetValue(to, out var b)) backward[to] = b = [];
            b.Add(from);
        }
        HashSet<string> Reach(IEnumerable<string> starts, Dictionary<string, List<string>> next)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var queue = new Queue<string>(starts);
            while (queue.Count > 0)
            {
                var id = queue.Dequeue();
                if (id == loopId || !seen.Add(id)) continue;
                foreach (var n in next.GetValueOrDefault(id) ?? []) queue.Enqueue(n);
            }
            return seen;
        }
        var each = edges.GetValueOrDefault(loopId + "\0each");
        var outside = each != null ? Reach([each], forward) : [];
        var back = Reach(backward.GetValueOrDefault(loopId) ?? [], backward);
        outside.IntersectWith(back);
        return outside;
    }

    private static JsonNode? Own(JsonNode? value) => value?.Parent == null ? value : value.DeepClone();

    private static FlowConfigRenderer CompileValue(JsonNode? value, JsonObject? schema, FlowExpressionCache cache)
    {
        if (FlowExpression.IsString(value, out var text))
        {
            // A verbatim field (the SQL of databases.query) is never a template: the text goes to the step as written
            if (schema?["verbatim"] is JsonValue v && v.TryGetValue(out bool verbatim) && verbatim) return (_, _) => JsonValue.Create(text);
            if (schema?["format"] is JsonValue c && c.TryGetValue(out string? commandFormat) && commandFormat == "command")
            {
                // Parsed now, so a template that does not parse is a compile error rendered later, as for any other field
                FlowExpression.ParseTemplate(text, cache);
                return (context, options) => JsonValue.Create(FlowExpression.RenderCommandTemplate(text, context, options));
            }
            if (schema?["format"] is JsonValue f && f.TryGetValue(out string? format) && format == "expression")
            {
                if (text.Trim().Length == 0) return (_, _) => JsonValue.Create("");
                var expression = FlowExpression.Parse(text, cache);
                return (context, options) => Own(FlowExpression.Evaluate(expression, context, options));
            }
            var template = FlowExpression.ParseTemplate(text, cache);
            if (template.Parts.All(p => p.Node == null))
            {
                var literal = string.Concat(template.Parts.Select(p => p.Text));
                return (_, _) => JsonValue.Create(literal);
            }
            var wantsText = schema?["type"] is JsonValue t && t.TryGetValue(out string? type) && type == "string";
            if (template.Single)
            {
                var node = template.Parts[0].Node!;
                // A whole-value placeholder keeps its type, except in a text field, which takes the text of a number or flag
                return (context, options) =>
                {
                    var result = FlowExpression.Evaluate(node, context, options);
                    if (wantsText && (FlowExpression.IsNumber(result, out _) || FlowExpression.IsBool(result, out _))) return JsonValue.Create(FlowExpression.ToText(result));
                    return Own(result);
                };
            }
            var parts = template.Parts;
            return (context, options) =>
            {
                var sb = new System.Text.StringBuilder();
                foreach (var (partText, partNode) in parts) sb.Append(partText ?? FlowExpression.ToText(FlowExpression.Evaluate(partNode!, context, options)));
                return JsonValue.Create(sb.ToString());
            };
        }
        if (value is JsonArray array)
        {
            var items = schema?["items"] as JsonObject;
            var renderers = array.Select(item => CompileValue(item, items, cache)).ToList();
            return (context, options) => new JsonArray([.. renderers.Select(r => r(context, options))]);
        }
        if (value is JsonObject obj)
        {
            var properties = schema?["properties"] as JsonObject;
            var entries = obj.Select(kv => (kv.Key, Render: CompileValue(kv.Value, properties?[kv.Key] as JsonObject, cache))).ToList();
            return (context, options) =>
            {
                var result = new JsonObject();
                foreach (var (key, render) in entries) result[key] = render(context, options);
                return result;
            };
        }
        var constant = value;
        return (_, _) => constant?.DeepClone();
    }

    private static string? TextOf(JsonNode? node, string key) => FlowModel.Text(node, key);

    private static CompiledNode CompileNode(JsonObject node, bool hasErrorEdge, FlowStepRegistry registry)
    {
        var id = TextOf(node, "id") ?? "";
        var type = TextOf(node, "type") ?? "";
        var step = registry.Get(type);
        var schema = step?.ConfigSchema;
        var config = node["config"] as JsonObject ?? new JsonObject();
        FlowConfigRenderer render;
        try
        {
            render = CompileValue(config, schema, registry.Expressions);
        }
        catch (Exception error)
        {
            var message = error.Message;
            render = (_, _) => throw new InvalidOperationException(message);
        }
        var policy = node["policy"] as JsonObject ?? new JsonObject();
        int Number(string key, int fallback) => FlowExpression.IsNumber(policy[key], out var n) ? (int)n : fallback;
        long Duration(string key, string fallback, long invalid) => FlowModel.ParseDuration(TextOf(policy, key) ?? fallback) is { } ms ? (long)Math.Round(ms) : invalid;
        return new CompiledNode
        {
            Id = id,
            Type = type,
            Config = config,
            Schema = schema,
            Inline = step?.Inline == true,
            Secrets = step?.Secrets == true,
            Policy = new CompiledPolicy(
                Number("retries", FlowModel.DefaultRetries),
                Duration("retryDelay", FlowModel.DefaultRetryDelay, 30_000),
                TextOf(policy, "retryStrategy") ?? FlowModel.DefaultRetryStrategy,
                Duration("timeout", FlowModel.DefaultTimeout(type), 300_000),
                TextOf(policy, "onError") ?? (hasErrorEdge ? "branch" : "fail")),
            Render = render,
            RenderWhileLooping = type == "control.loop" ? LoopRenderer(config, schema, registry.Expressions) : null,
        };
    }

    private static FlowConfigRenderer? LoopRenderer(JsonObject config, JsonObject? schema, FlowExpressionCache cache)
    {
        try
        {
            var copy = (JsonObject)config.DeepClone();
            copy["items"] = new JsonArray();
            return CompileValue(copy, schema, cache);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Compiles a definition against a registry.</summary>
    public static CompiledGraph Compile(JsonObject definition, FlowStepRegistry registry)
    {
        var edges = new Dictionary<string, string>(StringComparer.Ordinal);
        var errorFrom = new HashSet<string>(StringComparer.Ordinal);
        foreach (var edge in (definition["edges"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var from = TextOf(edge, "from") ?? "";
            var port = TextOf(edge, "port") ?? "";
            edges[from + "\0" + port] = TextOf(edge, "to") ?? "";
            if (port == "error") errorFrom.Add(from);
        }
        var nodes = new Dictionary<string, CompiledNode>(StringComparer.Ordinal);
        foreach (var node in (definition["nodes"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var compiled = CompileNode(node, errorFrom.Contains(TextOf(node, "id") ?? ""), registry);
            if (compiled.Type == "control.loop") compiled.Body = BodyOf(compiled.Id, edges);
            nodes[compiled.Id] = compiled;
        }
        var limits = definition["limits"] as JsonObject;
        int Limit(string key, int fallback) => FlowExpression.IsNumber(limits?[key], out var n) ? (int)n : fallback;
        var permissions = (definition["permissions"] as JsonArray ?? []).Select(p => FlowExpression.IsString(p, out var s) ? s : null).OfType<string>().ToList();
        return new CompiledGraph(
            definition, new System.Collections.ObjectModel.ReadOnlyDictionary<string, CompiledNode>(nodes), edges,
            new CompiledLimits(Limit("maxConcurrentRuns", FlowModel.DefaultMaxConcurrentRuns), TextOf(limits, "overlap") ?? FlowModel.DefaultOverlap, Limit("maxQueued", FlowModel.DefaultMaxQueued)),
            permissions, definition["variables"] as JsonObject ?? new JsonObject());
    }
}

/// <summary>The compiled graphs by flow and version: the 200 most recently used; a draft run's graph is keyed by its run id.</summary>
public sealed class CompiledCache(FlowStepRegistry registry, int max = 200)
{
    private readonly Dictionary<string, LinkedListNode<(string Key, CompiledGraph Graph)>> _graphs = new(StringComparer.Ordinal);
    private readonly LinkedList<(string Key, CompiledGraph Graph)> _order = new();
    private readonly Dictionary<string, int> _limitsByFlow = new(StringComparer.Ordinal);
    private readonly object _lock = new();
    private int _compiles;

    /// <summary>How many definitions were compiled (tests count it).</summary>
    public int Compiles => Volatile.Read(ref _compiles);

    public FlowStepRegistry Registry { get; } = registry;

    public static string Key(string flowId, int version, string runId) => version == 0 ? $"draft:{runId}" : $"{flowId}:{version}";

    private long _hits, _misses;

    /// <summary>Reads that found a graph and reads that did not (the Cache tab).</summary>
    public long Hits => Interlocked.Read(ref _hits);

    public long Misses => Interlocked.Read(ref _misses);

    public CompiledGraph? Peek(string key)
    {
        lock (_lock)
        {
            if (!_graphs.TryGetValue(key, out var hit))
            {
                Interlocked.Increment(ref _misses);
                return null;
            }
            Interlocked.Increment(ref _hits);
            _order.Remove(hit);
            _order.AddLast(hit);
            return hit.Value.Graph;
        }
    }

    public CompiledGraph Compile(string key, string flowId, JsonObject definition)
    {
        var graph = FlowCompiler.Compile(definition, Registry);
        Interlocked.Increment(ref _compiles);
        lock (_lock)
        {
            if (_graphs.Remove(key, out var old)) _order.Remove(old);
            _graphs[key] = _order.AddLast((key, graph));
            if (!key.StartsWith("draft:", StringComparison.Ordinal)) _limitsByFlow[flowId] = graph.Limits.MaxConcurrentRuns;
            while (_graphs.Count > max)
            {
                _graphs.Remove(_order.First!.Value.Key);
                _order.RemoveFirst();
            }
        }
        return graph;
    }

    /// <summary>Drops every graph (a custom action changed: the graphs hold the settings of its type as they were).</summary>
    public void Clear()
    {
        lock (_lock)
        {
            _graphs.Clear();
            _order.Clear();
        }
    }

    /// <summary>Drops a graph (a draft run's, when the run ends).</summary>
    public void Drop(string key)
    {
        lock (_lock)
            if (_graphs.Remove(key, out var node)) _order.Remove(node);
    }

    /// <summary><c>maxConcurrentRuns</c> of the flow's newest compiled published version, else the default.</summary>
    public int MaxConcurrentRuns(string flowId)
    {
        lock (_lock) return _limitsByFlow.GetValueOrDefault(flowId, FlowModel.DefaultMaxConcurrentRuns);
    }

    public int Size
    {
        get
        {
            lock (_lock) return _graphs.Count;
        }
    }
}
