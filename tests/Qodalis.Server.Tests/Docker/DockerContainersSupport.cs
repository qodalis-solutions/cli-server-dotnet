using Qodalis.Server.Plugin.Docker;
using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Audit;

namespace Qodalis.Server.Tests.Docker;

/// <summary>
/// A server with the Docker plugin on the fake engine plus the calls the container tests make against
/// <c>/admin/containers</c> (the port of the <c>start()</c> helper of Node's <c>docker-containers.test.ts</c>).
/// </summary>
internal sealed class ContainersCtx : IAsyncDisposable
{
    public DockerHarness H { get; }
    public DockerApi Api { get; }

    private ContainersCtx(DockerHarness h)
    {
        H = h;
        Api = new DockerApi(h);
    }

    public static async Task<ContainersCtx> Start(DockerHarnessOptions? options = null) => new(await DockerHarness.StartAsync(AllowPrivilegedByDefault(options)));

    /// <summary>
    /// The options with <c>allowPrivileged</c> on unless the test's own settings say otherwise (Node's <c>start()</c>: the fixture
    /// container <c>toolbox</c> has fields the setting gates, so its recreating edits need it).
    /// </summary>
    public static DockerHarnessOptions AllowPrivilegedByDefault(DockerHarnessOptions? options)
    {
        options ??= new DockerHarnessOptions();
        var own = options.Settings;
        return new DockerHarnessOptions
        {
            Settings = s =>
            {
                var withDefault = s with { AllowPrivileged = true };
                return own == null ? withDefault : own(withDefault);
            },
            Engine = options.Engine, Unix = options.Unix, Protect = options.Protect, Mcp = options.Mcp, Users = options.Users,
            RealEventSockets = options.RealEventSockets, PullSilence = options.PullSilence, ComposeTimeout = options.ComposeTimeout, ComposeDownTimeout = options.ComposeDownTimeout,
        };
    }

    public Task<DockerRes> Get(string path) => Api.Get(path);
    public Task<DockerRes> Post(string path, object? body = null) => Api.Post(path, body);
    public Task<DockerRes> Put(string path, object? body = null) => Api.Put(path, body);

    public FakeEngine Engine => H.Engine;

    /// <summary>The number of engine requests so far (the <c>from</c> of <see cref="Changes"/>).</summary>
    public int Mark => H.Engine.Requests.Count;

    public static JsonNode N(object value) => value is JsonNode n ? n.DeepClone() : JsonSerializer.SerializeToNode(value)!;

    /// <summary>The body of create and edit: the spec plus the extra fields (<c>start</c>, <c>pull</c>).</summary>
    public static JsonObject Body(object spec, object? extra = null)
    {
        var body = new JsonObject { ["spec"] = N(spec) };
        if (extra != null)
            foreach (var (key, value) in N(extra).AsObject()) body[key] = value?.DeepClone();
        return body;
    }

    /// <summary>Waits for an operation to leave <c>running</c> and returns it (the <c>operation</c> object).</summary>
    public async Task<JsonNode> Wait(string id)
    {
        JsonNode? op = null;
        await DockerApi.UntilAsync(async () =>
        {
            op = (await Api.Get($"/operations/{id}"))["operation"];
            return op?["state"]?.ToString() != "running";
        });
        return op!;
    }

    /// <summary>Creates a container and waits for the operation.</summary>
    public async Task<JsonNode> Create(object spec, object? extra = null)
    {
        var res = await Api.Post("/admin/containers", Body(spec, extra));
        Assert.True(res.Status == 202, $"{res.Status} {res.Body?.ToJsonString()}");
        return await Wait(res["operation"]!["id"]!.ToString());
    }

    /// <summary>The spec of a container as the Console would load it.</summary>
    public async Task<JsonObject> SpecOf(string reference)
    {
        var res = await Api.Get($"/admin/containers/{reference}/spec");
        Assert.Equal(200, res.Status);
        return res["spec"]!.AsObject();
    }

    /// <summary>Loads the spec, changes it and sends it back with PUT, then waits for the operation.</summary>
    public async Task<JsonNode> Edit(string reference, Action<JsonObject> change, object? extra = null)
    {
        var spec = await SpecOf(reference);
        change(spec);
        var res = await Api.Put($"/admin/containers/{reference}", Body(spec, extra));
        Assert.True(res.Status == 202, $"{res.Status} {res.Body?.ToJsonString()}");
        return await Wait(res["operation"]!["id"]!.ToString());
    }

    /// <summary>The engine requests that change something (everything but reads), as <c>METHOD path</c>.</summary>
    public List<string> Changes(int from = 0) => H.Engine.Requests.Skip(from).Where(r => r.Method != "GET")
        .Select(r => $"{r.Method} {r.Path}{(r.Query.TryGetValue("name", out var name) ? $"?name={name}" : "")}").ToList();

    /// <summary>Changes the settings the plugin reads on every call.</summary>
    public void Settings(Func<DockerSettings, DockerSettings> change) => H.Settings = change(H.Settings);

    public async Task<List<AuditEntry>> Audit() => (await H.AuditAsync()).Where(a => a.Event.StartsWith("docker.", StringComparison.Ordinal)).ToList();

    public ValueTask DisposeAsync() => H.DisposeAsync();
}

/// <summary>Reading helpers of the container tests.</summary>
internal static class CJ
{
    public static string Dec(string path) => Uri.UnescapeDataString(path);

    /// <summary>A property of an audit entry as text (strings as they are, others as JSON), null when missing.</summary>
    public static string? Prop(AuditEntry e, string key)
    {
        if (e.Properties == null || !e.Properties.TryGetValue(key, out var value) || value == null) return null;
        var node = JsonSerializer.SerializeToNode(value);
        return node is JsonValue v && v.TryGetValue<string>(out var s) ? s : node?.ToJsonString();
    }

    /// <summary>The audit events as (event, target, error, recreated), the shape Node's tests compare.</summary>
    public static List<(string Event, string Target, string? Error, string? Recreated)> Events(IEnumerable<AuditEntry> entries) =>
        entries.Select(a => (a.Event, a.Target ?? "", Prop(a, "error"), Prop(a, "recreated"))).ToList();

    /// <summary>
    /// True when <paramref name="actual"/> contains <paramref name="expected"/>: objects by the expected keys (recursively),
    /// arrays of the same length element by element, values by JSON value (numbers by value). Node's <c>toMatchObject</c>.
    /// </summary>
    public static bool Has(JsonNode? actual, JsonNode? expected)
    {
        if (expected is null) return actual is null;
        if (actual is null) return false;
        switch (expected)
        {
            case JsonObject eo:
                return actual is JsonObject ao && eo.All(p => ao.ContainsKey(p.Key) && Has(ao[p.Key], p.Value));
            case JsonArray ea:
                return actual is JsonArray aa && aa.Count == ea.Count && aa.Zip(ea).All(p => Has(p.First, p.Second));
            default:
                return J.Same(actual, expected);
        }
    }

    public static void AssertHas(JsonNode? actual, string expectedJson) =>
        Assert.True(Has(actual, JsonNode.Parse(expectedJson)), $"expected (subset) {expectedJson}\nactual   {actual?.ToJsonString()}");

    public static List<string> Strings(JsonNode? array) => (array as JsonArray ?? []).Select(i => i?.ToString() ?? "").ToList();

    public static JsonObject Obj(string json) => JsonNode.Parse(json)!.AsObject();
}
