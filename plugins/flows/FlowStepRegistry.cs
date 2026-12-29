using Qodalis.Server.Expressions;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Flows;

namespace Qodalis.Server.Plugin.Flows;

/// <summary>One row of <c>GET /flows/steps</c>.</summary>
public sealed record FlowStepCatalogEntry(
    string Type, string Title, string Group,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Icon,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Description,
    IReadOnlyList<string> Ports, JsonObject ConfigSchema,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] JsonObject? OutputSchema,
    IReadOnlyList<string> RequiredPermissions, bool Available,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? UnavailableReason, string Plugin,
    [property: System.Text.Json.Serialization.JsonPropertyName("actionPermissions"), System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? ActionPermissions = null,
    [property: System.Text.Json.Serialization.JsonPropertyName("secrets"), System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] bool? Secrets = null);

/// <summary>The step types flows can use: the built-in ones, and those plugins and the host add.</summary>
public sealed class FlowStepRegistry
{
    private readonly Dictionary<string, (FlowStepType Step, string Plugin)> _steps = new(StringComparer.Ordinal);
    private readonly object _lock = new();
    private int _changes;

    /// <summary>The parsed expressions and templates of this host's flows (one registry per host): its numbers on the Cache tab, cleared by it, never shared with another host in the process.</summary>
    public FlowExpressionCache Expressions { get; } = new();

    /// <summary>Adds a type, or replaces the one of the same name (a plugin collected again after <c>server:plugins-changed</c>).</summary>
    public void Register(FlowStepType step, string plugin = "flows")
    {
        lock (_lock)
        {
            _steps[step.Type] = (step, plugin);
            _changes++;
        }
    }

    public bool Unregister(string type)
    {
        lock (_lock)
        {
            _changes++;
            return _steps.Remove(type);
        }
    }

    /// <summary>
    /// Changes with every registration and with the availability of any type (the notify type follows its service), so a catalog built for one
    /// signature is good until the next: the <c>ETag</c> of <c>GET /steps</c> is derived from it.
    /// </summary>
    public string Signature()
    {
        lock (_lock)
        {
            var sb = new System.Text.StringBuilder(_changes.ToString(System.Globalization.CultureInfo.InvariantCulture));
            foreach (var (step, _) in _steps.Values) sb.Append(step.Available?.Invoke() ?? true ? '1' : '0');
            return sb.ToString();
        }
    }

    public FlowStepType? Get(string type)
    {
        lock (_lock) return _steps.TryGetValue(type, out var e) ? e.Step : null;
    }

    public bool Has(string type)
    {
        lock (_lock) return _steps.ContainsKey(type);
    }

    public string? PluginOf(string type)
    {
        lock (_lock) return _steps.TryGetValue(type, out var e) ? e.Plugin : null;
    }

    /// <summary>The type is registered and available (a type whose plugin is gone is listed but cannot be used).</summary>
    public bool IsAvailable(string type) => Get(type) is { } step && (step.Available?.Invoke() ?? true);

    /// <summary>The output ports of a type for a config.</summary>
    public IReadOnlyList<string> Ports(string type, JsonObject? config = null)
    {
        if (Get(type) is not { } step) return [];
        return step.PortsOf != null ? step.PortsOf(config ?? new JsonObject()) : [.. step.Ports];
    }

    /// <summary>The ports a node can have: its type's, plus <c>error</c> unless it is a trigger, <c>control.end</c> or <c>control.fail</c>.</summary>
    public IReadOnlyList<string> NodePorts(string type, JsonObject? config = null)
    {
        if (Get(type) is not { } step) return [];
        var ports = Ports(type, config);
        return step.Group == "trigger" || type is "control.end" or "control.fail" ? ports : [.. ports, "error"];
    }

    private readonly object _catalogLock = new();
    private string? _catalogSignature;
    private IReadOnlyList<FlowStepCatalogEntry> _catalog = [];
    private int _catalogBuilds;

    /// <summary>How many times the catalog was built (it is built once per <see cref="Signature"/>); for the counted tests.</summary>
    public int CatalogBuilds => Volatile.Read(ref _catalogBuilds);

    /// <summary>
    /// <c>GET /flows/steps</c>: every type, sorted by group then type (ordinal). Built once per registry signature (a registration, an unregistration or a change of
    /// availability builds it again) and answered from memory until then: the same list instance, never changed.
    /// </summary>
    public IReadOnlyList<FlowStepCatalogEntry> Catalog()
    {
        var signature = Signature();
        lock (_catalogLock)
        {
            if (_catalogSignature == signature) return _catalog;
            List<(FlowStepType Step, string Plugin)> all;
            lock (_lock) all = [.. _steps.Values];
            _catalog = all
                .Select(x => new FlowStepCatalogEntry(
                    x.Step.Type, x.Step.Title, x.Step.Group, x.Step.Icon, x.Step.Description, Ports(x.Step.Type), x.Step.ConfigSchema, x.Step.OutputSchema,
                    [.. x.Step.RequiredPermissions], x.Step.Available?.Invoke() ?? true, x.Step.UnavailableReason?.Invoke(), x.Plugin, x.Step.ActionPermissions is { } ap ? [.. ap] : null, x.Step.Secrets ? true : null))
                .OrderBy(e => e.Group, StringComparer.Ordinal).ThenBy(e => e.Type, StringComparer.Ordinal)
                .ToArray();
            _catalogSignature = signature;
            Interlocked.Increment(ref _catalogBuilds);
            return _catalog;
        }
    }
}

/// <summary>The built-in step types: their metadata and executors (the <c>action.*</c> ones when their dependencies are given).</summary>
public static class FlowBuiltInSteps
{
    private static JsonObject Str(string title, JsonObject? extra = null)
    {
        var o = new JsonObject { ["type"] = "string", ["title"] = title };
        if (extra != null) foreach (var (k, v) in extra.ToList()) { extra.Remove(k); o[k] = v; }
        return o;
    }

    private static JsonObject Obj(JsonObject properties, params string[] required)
    {
        var o = new JsonObject { ["type"] = "object", ["properties"] = properties };
        if (required.Length > 0) o["required"] = new JsonArray([.. required.Select(r => (JsonNode?)JsonValue.Create(r))]);
        return o;
    }

    private static JsonObject Props(params (string Key, JsonObject Schema)[] items)
    {
        var o = new JsonObject();
        foreach (var (k, v) in items) o[k] = v;
        return o;
    }

    private static JsonObject J(params (string Key, JsonNode? Value)[] items)
    {
        var o = new JsonObject();
        foreach (var (k, v) in items) o[k] = v;
        return o;
    }

    private static JsonObject EventTypes() => FlowSchemaChoices.Of("event-types", allowCustom: true);

    private static JsonArray Arr(params string[] items) => new([.. items.Select(i => (JsonNode?)JsonValue.Create(i))]);

    /// <summary>The <c>cache</c> option of <c>action.http</c> (GET) and <c>action.command</c> (contract 35.6): the key is a template, the entry lives <c>ttlSeconds</c>.</summary>
    private static JsonObject StepCacheSchema() => new()
    {
        ["type"] = "object",
        ["title"] = "Cache the result",
        ["description"] = "Keeps a successful result under the key for ttlSeconds (1 to 86400): the same key answers from the cache without the call, with `cached: true` in the output. The key is evaluated per run; the entries of a flow are dropped when it is published again, disabled or deleted. HTTP: GET only",
        ["properties"] = Props(
            ("key", Str("Key", J(("description", "A template, for example {{ trigger.input.code }}; text around a single placeholder keeps the key text")))),
            ("ttlSeconds", J(("type", "integer"), ("title", "Lifetime (seconds)"), ("minimum", 1), ("maximum", 86400)))),
        ["required"] = Arr("key", "ttlSeconds"),
    };

    private static JsonObject CachedOutput() => J(("type", "boolean"), ("description", "true when the result came from the cache"));

    /// <summary>
    /// Registers the built-in types. <paramref name="scheduleAvailable"/>: <c>trigger.schedule</c> is available only with the jobs plugin (default: available).
    /// <paramref name="deps"/>: the action steps' dependencies; without it (a registry made only to validate definitions) the action types are metadata that
    /// stays available, with it a type whose dependency is missing is unavailable, with the reason.
    /// </summary>
    public static void Register(FlowStepRegistry registry, Func<bool>? scheduleAvailable = null, FlowStepDeps? deps = null)
    {
        void Trigger(string type, string title, string icon, string description, JsonObject schema, Func<bool>? available = null) =>
            registry.Register(new FlowStepType { Type = type, Title = title, Group = "trigger", Icon = icon, Description = description, Ports = ["out"], ConfigSchema = schema, Available = available });

        Trigger("trigger.manual", "Manual", "▶️", "Starts when someone runs the flow: the Console, `flows run`, the API, MCP or a job",
            Obj(Props(
                ("params", J(("type", "array"), ("title", "Parameters"), ("description", "What a run is asked for (name, title, type, required, default, options): the values arrive as trigger.input. Instead of an input schema"),
                    ("items", J(("type", "object"), ("additionalProperties", true))))),
                ("inputSchema", J(("type", "object"), ("title", "Input schema"), ("description", "The schema (subset) the run input is checked against; not together with parameters"))))));
        Trigger("trigger.event", "Event", "⚡", "Starts when a matching event is published and the filter is true",
            Obj(Props(
                ("event", Str("Event", J(("format", "event-type"), ("choices", EventTypes()), ("description", "An exact event type, or `ns:*`")))),
                ("filter", Str("Filter", J(("format", "expression"), ("description", "An expression over { event, data, id, timestamp, source }"))))), "event"));
        Trigger("trigger.schedule", "Schedule", "⏰", "Starts when the time comes (needs the jobs plugin)",
            Obj(Props(
                ("cron", Str("Cron", J(("format", "cron"), ("description", "5 fields: minute hour day-of-month month day-of-week")))),
                ("timeZone", Str("Time zone", J(("format", "time-zone"), ("choices", FlowSchemaChoices.Of("time-zones", allowCustom: true)), ("description", "An IANA time zone, UTC by default")))),
                ("input", J(("type", "object"), ("title", "Input"), ("description", "Fixed values passed to every run as trigger.input (the run also gets scheduledAt)")))), "cron"),
            scheduleAvailable);

        Trigger("trigger.webhook", "Webhook", "🪝", "Starts when `POST /api/qd/flows/hooks/<token>` is called (the token is the credential; `GET /flows/{id}/webhook` shows it to who may edit). The JSON body is trigger.data, the headers trigger.headers",
            Obj(Props(("secret", Str("Secret", J(("description", "Optional: calls must carry X-Signature: sha256=<hmac of the body>. Write {{ secrets.NAME }} to use a secret of the server")))))));

        void Step(string type, string title, string group, string icon, string description, IReadOnlyList<string> ports, JsonObject schema, JsonObject? output = null, bool inline = false, string[]? permissions = null, Func<JsonObject, IReadOnlyList<string>>? portsOf = null, bool secrets = false) =>
            registry.Register(new FlowStepType { Type = type, Title = title, Group = group, Icon = icon, Description = description, Ports = ports, PortsOf = portsOf, Inline = inline, Secrets = secrets, ConfigSchema = schema, OutputSchema = output, RequiredPermissions = permissions ?? [] });

        Step("control.set", "Set variables", "control", "📝", "Sets variables: the rendered values are merged into `vars`", ["out"],
            Obj(Props(("values", J(("type", "object"), ("title", "Values"), ("description", "Name to value; strings are templates")))), "values"), J(("type", "object")), inline: true);
        Step("control.if", "If", "control", "🔀", "Follows `true` or `false` by the truthiness of the condition", ["true", "false"],
            Obj(Props(("condition", Str("Condition", J(("format", "expression"))))), "condition"), Obj(Props(("result", J(("type", "boolean"))))), inline: true);
        Step("control.switch", "Switch", "control", "🔱", "Follows the case equal to the value's text, else `default`", ["default"],
            Obj(Props(("value", Str("Value", J(("format", "expression")))), ("cases", J(("type", "array"), ("title", "Cases"), ("items", J(("type", "string")))))), "value", "cases"),
            Obj(Props(("matched", J(("type", "string"))))), inline: true,
            portsOf: config =>
            {
                var cases = config["cases"] is JsonArray a ? a.Select(c => FlowExpression.IsString(c, out var s) ? s : null).OfType<string>() : [];
                return [.. cases.Distinct(StringComparer.Ordinal).Select(c => $"case:{c}"), "default"];
            });
        Step("control.wait", "Wait", "control", "⏳", "Waits for a duration, or until a time (at most 30 days); exactly one of the two", ["out"],
            Obj(Props(
                ("duration", Str("Duration", J(("format", "duration"), ("description", "For example 30s, 5m, 1.5h")))),
                ("until", Str("Until", J(("description", "A template giving an ISO time")))))),
            Obj(Props(("resumedAt", J(("type", "string"))))));
        Step("control.assert", "Check", "control", "✅", "Continues when the condition is true; otherwise fails the step with `check_failed` (the error branch or the run decides)", ["out"],
            Obj(Props(("condition", Str("Condition", J(("format", "expression")))), ("message", Str("Message", J(("description", "What a failure says"))))), "condition"),
            Obj(Props(("result", J(("type", "boolean"))))), inline: true);
        Step("control.end", "End", "control", "🏁", "Completes the run with this output", [],
            Obj(Props(("output", J(("title", "Output"), ("description", "Any JSON value; strings are templates"))))), inline: true);
        Step("control.fail", "Fail", "control", "🛑", "Fails the run with `{ code: \"failed\", message }`", [],
            Obj(Props(("message", Str("Message"))), "message"), inline: true);

        Step("action.command", "Run a command", "action", "💻", "Runs a terminal command as the flow; a non-zero exit is the error `command_failed`", ["out"],
            Obj(Props(("command", Str("Command", J(("format", "command")))), ("cache", StepCacheSchema())), "command"),
            Obj(Props(("exitCode", J(("type", "integer"))), ("outputs", J(("type", "array"))), ("text", J(("type", "string"))), ("cached", CachedOutput()))), permissions: ["commands:execute"], secrets: true);
        Step("action.http", "HTTP request", "action", "🌐", "Calls an HTTP API (public hosts only; `httpAllowedHosts` narrows them)", ["out"],
            Obj(Props(
                ("method", Str("Method", J(("enum", Arr("GET", "POST", "PUT", "PATCH", "DELETE", "HEAD", "OPTIONS")), ("default", "GET")))),
                ("url", Str("URL")),
                ("headers", J(("type", "object"), ("title", "Headers"))),
                ("body", J(("title", "Body"), ("description", "A string is sent as is, anything else as JSON"))),
                ("expectStatus", J(("type", "array"), ("title", "Expected status"), ("description", "Codes or classes such as 200, \"2xx\"; default 2xx"), ("items", J(("type", "string"))))),
                ("cache", StepCacheSchema())), "url"),
            Obj(Props(("status", J(("type", "integer"))), ("headers", J(("type", "object"))), ("body", new JsonObject()), ("truncated", J(("type", "boolean"))), ("cached", CachedOutput()))), permissions: ["http:request"], secrets: true);
        Step("cache.invalidate", "Invalidate the cache", "action", "🧹", "Deletes cache entries of a namespace by tag and by key: `flows.steps` (the results kept by the `cache` option of steps) or a namespace named in the plugin option `cacheNamespaces`. At most 50 tags and 50 keys; the flow must grant flows:cache", ["out"],
            Obj(Props(
                ("namespace", Str("Namespace", J(("verbatim", true), ("choices", FlowSchemaChoices.Of("flows.cache-namespaces")), ("description", "flows.steps, or a namespace of the option cacheNamespaces; written out, not a template")))),
                ("tags", J(("type", "array"), ("title", "Tags"), ("description", "Tags of the namespace; every entry with one is deleted (at most 50)"), ("items", J(("type", "string"))))),
                ("keys", J(("type", "array"), ("title", "Keys"), ("description", "Keys of the namespace (at most 50)"), ("items", J(("type", "string")))))), "namespace"),
            Obj(Props(("namespace", J(("type", "string"))), ("deleted", J(("type", "integer"))))), permissions: ["flows:cache"]);
        Step("action.publishEvent", "Publish an event", "action", "📣", "Publishes an event on the server's bus (source `flows`)", ["out"],
            Obj(Props(("event", Str("Event", J(("format", "event-type"), ("choices", EventTypes())))), ("data", J(("type", "object"), ("title", "Data"))),
                ("delaySeconds", J(("type", "number"), ("title", "Delay (seconds)"), ("description", "Deliver the event after this many seconds, at most 7 days; it waits in the scheduled events store")))), "event"),
            Obj(Props(("id", J(("type", "string"))), ("notBefore", J(("type", "string"))))), permissions: ["events:publish"]);
        Step("action.notify", "Notify", "action", "🔔", "Creates a system notification with the key `flows:<flowId>:<nodeId>`", ["out"],
            Obj(Props(
                ("severity", Str("Severity", J(("enum", Arr("info", "warning", "error")), ("default", "info")))),
                ("title", Str("Title")),
                ("message", Str("Message", J(("format", "multiline")))),
                ("link", Str("Link")),
                ("requiredPermission", Str("Required permission", J(("format", "permission"), ("choices", FlowSchemaChoices.Of("permissions", allowCustom: true)))))), "title", "message"),
            Obj(Props(("key", J(("type", "string"))))));

        Step("action.log", "Write to the log", "action", "📜", "Writes a line to the server log (source flows) and to the run's step row", ["out"],
            Obj(Props(
                ("level", Str("Level", J(("enum", Arr("debug", "info", "warning", "error")), ("default", "info")))),
                ("message", Str("Message", J(("description", "A template")))),
                ("data", J(("type", "object"), ("title", "Data"), ("description", "Values to log with the message; strings are templates")))), "message"),
            Obj(Props(("level", J(("type", "string"))), ("message", J(("type", "string"))), ("data", J(("type", "object"))))), inline: true);
        Step("control.subflow", "Run a flow", "control", "🔁", "Starts another flow with this input. With `wait` (default) the step ends with that run's output, or fails with `subflow_failed`; cancelling this run cancels it. Counts against the depth limit of flows that start flows", ["out"],
            Obj(Props(("flow", Str("Flow", J(("format", "flow"), ("choices", FlowSchemaChoices.Of("flows"))))), ("input", J(("type", "object"), ("title", "Input"), ("description", "Strings are templates"))), ("wait", J(("type", "boolean"), ("title", "Wait"), ("default", true)))), "flow"),
            J(("type", "object")), permissions: ["flows:run"]);
        Step("control.loop", "For each", "control", "🔂", "Goes through a list, one item at a time: leaves by `each` with `vars.<as>` and `vars.<as>_index` set (lead the body back to this step), then by `done` with `{ count }`. At most 1,000 items; every pass counts toward the run's step limit", ["each", "done"],
            Obj(Props(("items", Str("Items", J(("format", "expression"), ("description", "An expression giving a list")))), ("as", Str("Variable", J(("description", "The variable name of the current item (default item)"), ("default", "item"))))), "items"),
            Obj(Props(("index", J(("type", "integer"))), ("count", J(("type", "integer"))))), inline: true);
        Step("control.waitForEvent", "Wait for an event", "control", "📡", "Waits until an event matches (a type or `ns:*`, the `match` values and the filter, an expression over `event`), at most `timeout` (30 days at most); then leaves by `out` with `{ event }`, or by `timeout`", ["out", "timeout"],
            Obj(Props(
                ("event", Str("Event", J(("format", "event-type"), ("choices", EventTypes()), ("description", "An exact event type, or `ns:*`")))),
                ("match", J(("type", "object"), ("title", "Match"), ("description", "Event paths and the values they must equal, for example data.jobId: abc; the values are templates rendered when the wait starts, compared by equality when an event arrives"), ("additionalProperties", true))),
                ("filter", Str("Filter", J(("format", "event-filter"), ("description", "An expression over { event: { type, id, data, timestamp, source }, data }; written without braces")))),
                ("timeout", Str("Timeout", J(("format", "duration"), ("description", "How long to wait, for example 30m or 2d (at most 30 days)"))))), "event", "timeout"),
            Obj(Props(("event", J(("type", "object"))))));

        if (deps != null)
        {
            void Attach(string type, bool ready, string reason, Func<Func<FlowStepContext, CancellationToken, Task<FlowStepResult>>> execute)
            {
                if (registry.Get(type) is not { } step) return;
                registry.Register(ready ? step with { Execute = execute() } : step with { Available = () => false, UnavailableReason = () => reason });
            }
            var stepCache = deps.StepCache ?? (() => null);
            var stepKey = deps.StepCacheKey ?? (() => Task.FromResult<byte[]?>(null));
            Attach("action.command", deps.Executor != null, "the server has no command executor (commands.executor)", () => FlowStepCache.Wrap(FlowActionSteps.Command(deps.Executor!), stepCache, FlowStepCacheKind.Command, stepKey));
            Attach("action.http", deps.Http != null, "the HTTP step is not configured", () => FlowStepCache.Wrap(FlowActionSteps.Http(deps.Http!), stepCache, FlowStepCacheKind.Http, stepKey));
            // The cache service may come up after the types are registered: the type follows it
            if (registry.Get("cache.invalidate") is { } invalidate)
            {
                var service = deps.CacheService ?? (() => null);
                registry.Register(invalidate with
                {
                    Execute = FlowCacheInvalidateStep.Create(service, deps.CacheNamespaces ?? (() => [])),
                    Available = () => service() != null,
                    UnavailableReason = () => service() != null ? null : "the server has no cache service",
                });
            }
            Attach("action.publishEvent", deps.EventBus != null, "the server has no event bus", () => FlowActionSteps.PublishEvent(deps.EventBus!, deps.Catalog));
            // Notifications may come up after the types are registered: the type follows the service
            if (registry.Get("action.notify") is { } notify)
            {
                var service = deps.Notifications ?? (() => null);
                registry.Register(notify with
                {
                    Execute = FlowActionSteps.Notify(service),
                    Available = () => service() != null,
                    UnavailableReason = () => service() != null ? null : "the server has no notifications service",
                });
            }
        }

        // Attach the control executors, as the registry carries them with their metadata
        foreach (var (type, execute) in FlowControlSteps.Executors)
            if (registry.Get(type) is { } step) registry.Register(step with { Execute = execute });
    }
}
