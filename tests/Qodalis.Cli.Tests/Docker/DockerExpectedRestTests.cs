using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Cli.Plugin.Docker;

namespace Qodalis.Cli.Tests.Docker;

/// <summary>
/// The REST answers for the fixtures are the committed <c>expected/rest/*.json</c> of Node (compared as parsed JSON): the same
/// scenarios as <c>transcripts.ts</c>, each on a fresh server on a unix socket, the address of the fake written as
/// <c>unix:///var/run/docker.sock</c> and the temporary folder as <c>/srv/</c>.
/// </summary>
public sealed class DockerExpectedRestTests
{
    /// <summary>The body is <c>{ spec: Change(the spec of Container), ...Extra }</c>, the spec read from <c>GET /admin/containers/&lt;Container&gt;/spec</c> first.</summary>
    private sealed record Edit(string Container, Func<JsonObject, JsonObject> Change, string? Extra = null);

    private sealed record Scenario(string Name, string Method, string Path, string? Body = null, Func<DockerSettings, DockerSettings>? Settings = null, bool WaitOperation = false, Action<DockerHarness>? Setup = null, FakeEngine.Options? Engine = null, Edit? Edit = null);

    /// <summary>A change of the spec in place (the copy is edited, as the spread of Node's change functions).</summary>
    private static Func<JsonObject, JsonObject> S(Action<JsonObject> change) => spec =>
    {
        var copy = (JsonObject)spec.DeepClone();
        change(copy);
        return copy;
    };

    private static void AddEnv(JsonObject spec, string entry) => spec["env"] = Appended(spec["env"], JsonValue.Create(entry)!);

    /// <summary>The array with one more item at its end (the item is added in place when the key does not exist yet: a new array).</summary>
    private static JsonArray Appended(JsonNode? array, JsonNode item)
    {
        var copy = array is JsonArray a ? (JsonArray)a.DeepClone() : [];
        copy.Add(item);
        return copy;
    }

    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>A stack folder with a compose file under the harness's <c>/srv</c> (the fake compose CLI fails <c>up</c> of a <c>fail-*</c> project).</summary>
    private static Action<DockerHarness> WithStack(string name) => h =>
    {
        Directory.CreateDirectory(Path.Combine(h.ComposeRoot, name));
        File.WriteAllText(Path.Combine(h.ComposeRoot, name, "compose.yaml"), "services:\n  web:\n    image: busybox:musl\n");
    };

    private const string NewStack = "services:\n  web:\n    image: nginx:1.27\n";

    private static readonly Func<DockerSettings, DockerSettings> Hide = s => s with { Hide = ["internal-*"] };
    private static readonly Func<DockerSettings, DockerSettings> Protect = s => s with { Protect = ["postgres*"] };

    private static readonly Scenario[] Scenarios =
    [
        new("hosts", "GET", "/hosts"), new("info", "GET", "/info"), new("df", "GET", "/df"),
        new("events", "GET", "/events", Settings: Hide), new("events-day", "GET", "/events?since=86400&limit=3"),
        new("containers", "GET", "/containers", Settings: s => Protect(Hide(s))), new("containers-running", "GET", "/containers?all=false&stack=jobs"),
        new("container-web", "GET", "/containers/web"), new("container-worker", "GET", "/containers/worker"), new("container-ambiguous", "GET", "/containers/aa11bb"),
        new("container-hidden", "GET", "/containers/internal-agent", Settings: Hide),
        new("logs-web", "GET", "/containers/web/logs"), new("logs-web-tail", "GET", "/containers/web/logs?tail=1&timestamps=false"), new("logs-toolbox", "GET", "/containers/toolbox/logs"),
        new("stats", "GET", "/stats"), new("images", "GET", "/images"), new("stacks", "GET", "/stacks"), new("stack-shop", "GET", "/stacks/shop"), new("stack-none", "GET", "/stacks/none"),
        new("volumes", "GET", "/volumes"), new("volume-old", "GET", "/volumes/old_data"),
        new("networks", "GET", "/networks", Settings: Hide), new("network-bridge", "GET", "/networks/bridge", Settings: Hide), new("operations-empty", "GET", "/operations"),
        new("container-stop", "POST", "/containers/web/stop"), new("container-start-running", "POST", "/containers/web/start"),
        new("container-protected", "POST", "/containers/postgres-prod/restart", Settings: Protect),
        new("container-read-only", "POST", "/containers/web/restart", Settings: s => s with { ReadOnly = true }),
        new("container-unpause-running", "POST", "/containers/web/unpause"),
        new("pull", "POST", "/images/pull", """{"image":"busybox:musl"}""", WaitOperation: true),
        new("pull-broken", "POST", "/images/pull", """{"image":"broken/image"}""", WaitOperation: true),
        new("pull-invalid", "POST", "/images/pull", "{}"),
        new("stack-restart", "POST", "/stacks/shop/restart", Settings: s => s with { Protect = ["db"] }),
        new("stack-pull", "POST", "/stacks/jobs/pull", WaitOperation: true),
        new("exec", "POST", "/exec/web", """{"command":["echo","hi"]}"""),
        new("exec-exit-code", "POST", "/exec/web", """{"command":["sh","-c","exit 3"]}"""),
        new("exec-timeout", "POST", "/exec/web", """{"command":["sleep","60"],"timeoutSeconds":1}"""),
        new("exec-invalid", "POST", "/exec/web", """{"command":[]}"""),
        new("container-rm", "DELETE", "/admin/containers/worker"), new("container-rm-running", "DELETE", "/admin/containers/web"),
        new("containers-prune", "POST", "/admin/containers/prune"), new("image-rm", "DELETE", "/admin/images/busybox:musl"),
        new("images-prune", "POST", "/admin/images/prune", """{"all":true}"""),
        new("volume-create", "POST", "/admin/volumes", """{"name":"qd-vol","labels":{"a":"b"}}"""), new("volume-rm-in-use", "DELETE", "/admin/volumes/shop_pgdata"),
        new("volumes-prune", "POST", "/admin/volumes/prune"),
        new("network-create", "POST", "/admin/networks", """{"name":"qd-net","internal":true,"subnet":"10.60.0.0/24"}"""), new("network-rm-builtin", "DELETE", "/admin/networks/bridge"),
        new("networks-prune", "POST", "/admin/networks/prune"),
        new("stack-down", "POST", "/admin/stacks/jobs/down"),
        new("compose", "GET", "/compose"),
        new("compose-unavailable", "GET", "/compose", Settings: s => s with { ComposeCommand = "/nonexistent/docker compose" }),
        new("compose-no-roots", "GET", "/compose", Settings: s => s with { ComposeRoots = [] }),
        new("stack-analytics", "GET", "/stacks/analytics"),
        new("stack-compose-write-new", "PUT", "/admin/stacks/newapp/compose", JsonSerializer.Serialize(new { content = NewStack })),
        new("stack-compose-write-existing", "PUT", "/admin/stacks/analytics/compose", JsonSerializer.Serialize(new { content = NewStack })),
        new("stack-compose-write-invalid", "PUT", "/admin/stacks/newapp/compose", JsonSerializer.Serialize(new { content = "services:\n  web:\n    image: INVALID\n" })),
        new("stack-compose-write-name", "PUT", "/admin/stacks/Bad/compose", JsonSerializer.Serialize(new { content = NewStack })),
        new("stack-compose-write-empty", "PUT", "/admin/stacks/newapp/compose", "{}"),
        new("stack-compose-write-read-only", "PUT", "/admin/stacks/newapp/compose", JsonSerializer.Serialize(new { content = NewStack }), s => s with { ReadOnly = true }),
        new("stack-up", "POST", "/admin/stacks/analytics/up", "{}", WaitOperation: true),
        new("stack-up-pull", "POST", "/admin/stacks/analytics/up", """{"pull":true}""", WaitOperation: true),
        new("stack-up-failed", "POST", "/admin/stacks/fail-demo/up", "{}", WaitOperation: true, Setup: WithStack("fail-demo")),
        new("stack-up-no-file", "POST", "/admin/stacks/nofile/up", "{}"),
        new("stack-up-protected", "POST", "/admin/stacks/shop/up", "{}", s => s with { Protect = ["db"] }),
        new("stack-up-hidden", "POST", "/admin/stacks/shop/up", "{}", s => s with { Hide = ["cache"] }),
        new("stack-down-compose", "POST", "/admin/stacks/shop/down", """{"volumes":true}"""),
        new("stack-down-compose-hidden", "POST", "/admin/stacks/shop/down", "{}", s => s with { Hide = ["cache"] }),
        new("stack-compose-delete", "DELETE", "/admin/stacks/analytics/compose"),
        new("stack-compose-delete-containers", "DELETE", "/admin/stacks/shop/compose"),
        new("stack-compose-delete-none", "DELETE", "/admin/stacks/nofile/compose"),
        new("stack-down-protected-stopped", "POST", "/admin/stacks/jobs/down", Settings: s => s with { Protect = ["worker"] }),
        new("stack-down-hidden", "POST", "/admin/stacks/jobs/down", Settings: s => s with { Hide = ["worker"] }),
        new("unprotected-refused", "GET", "/containers", Settings: s => s with { AllowUnprotected = false }),
        new("unprotected-refused-write", "POST", "/containers/web/restart", Settings: s => s with { AllowUnprotected = false }),
        new("stats-too-many", "GET", $"/stats?ids={string.Join(',', Enumerable.Range(0, 101).Select(i => $"c{i}"))}"),
        new("stats-duplicates", "GET", "/stats?ids=web,aa11bb2,web"),
        new("stack-down-protected", "POST", "/admin/stacks/shop/down", Settings: s => s with { Protect = ["db"] }),
        new("unknown-host", "GET", "/containers?host=nope"),
        // ---- creating and editing containers (section 13) ----
        new("container-spec-toolbox", "GET", "/admin/containers/toolbox/spec", null),
        new("container-spec-stack", "GET", "/admin/containers/web/spec", null),
        new("container-spec-protected", "GET", "/admin/containers/postgres-prod/spec", null, Settings: Protect),
        new("container-spec-hidden", "GET", "/admin/containers/internal-agent/spec", null, Settings: Hide),
        new("container-create", "POST", "/admin/containers", """{"spec":{"name":"demo","image":"nginx:1.27","ports":[{"private":80,"public":8081}],"env":["MODE=test"],"restartPolicy":"unless-stopped"}}""", WaitOperation: true),
        new("container-create-unnamed", "POST", "/admin/containers", """{"spec":{"image":"alpine:3.20","command":["sleep","30"]}}""", WaitOperation: true),
        new("container-create-no-start", "POST", "/admin/containers", """{"spec":{"name":"later","image":"nginx:1.27"},"start":false}""", WaitOperation: true),
        new("container-create-pull", "POST", "/admin/containers", """{"spec":{"name":"older","image":"nginx:1.26"}}""", WaitOperation: true),
        new("container-create-pull-never", "POST", "/admin/containers", """{"spec":{"name":"older","image":"nginx:1.26"},"pull":"never"}""", WaitOperation: true),
        new("container-create-pull-denied", "POST", "/admin/containers", """{"spec":{"image":"nothing/here:1"}}""", WaitOperation: true),
        new("container-create-start-failed", "POST", "/admin/containers", """{"spec":{"name":"boom","image":"nginx:1.27","ports":[{"private":80,"public":8080}]}}""", WaitOperation: true, Engine: new FakeEngine.Options { FailCreatedStart = true }),
        new("container-create-networks", "POST", "/admin/containers", """{"spec":{"name":"nets","image":"nginx:1.27","networks":[{"name":"shop_default","aliases":["app"]},{"name":"backnet"}]}}""", WaitOperation: true),
        new("container-create-bind", "POST", "/admin/containers", """{"spec":{"name":"bound","image":"nginx:1.27","mounts":[{"type":"bind","source":"/srv/data/../data","destination":"/data","readOnly":true},{"type":"volume","source":"bound_data","destination":"/var/lib/data"},{"type":"tmpfs","destination":"/scratch","tmpfsSizeBytes":1048576}]}}""", Settings: s => s with { BindMounts = ["/srv/"] }, WaitOperation: true),
        new("container-create-bind-refused", "POST", "/admin/containers", """{"spec":{"image":"nginx:1.27","mounts":[{"type":"bind","source":"/srv/data","destination":"/data"}]}}"""),
        new("container-create-bind-outside", "POST", "/admin/containers", """{"spec":{"image":"nginx:1.27","mounts":[{"type":"bind","source":"/srv/../etc","destination":"/data"}]}}""", Settings: s => s with { BindMounts = ["/srv"] }),
        new("container-create-privileged-refused", "POST", "/admin/containers", """{"spec":{"image":"nginx:1.27","privileged":true}}"""),
        new("container-create-host-network-refused", "POST", "/admin/containers", """{"spec":{"image":"nginx:1.27","networkMode":"host"}}"""),
        new("container-create-privileged", "POST", "/admin/containers", """{"spec":{"name":"priv","image":"nginx:1.27","privileged":true,"capAdd":["NET_ADMIN"],"networkMode":"host"}}""", Settings: s => s with { AllowPrivileged = true }, WaitOperation: true),
        new("container-create-unknown-field", "POST", "/admin/containers", """{"spec":{"image":"nginx:1.27","colour":"red"}}"""),
        new("container-create-no-image", "POST", "/admin/containers", """{"spec":{"name":"x"}}"""),
        new("container-create-memory", "POST", "/admin/containers", """{"spec":{"image":"nginx:1.27","memoryBytes":1000}}"""),
        new("container-create-labels-reserved", "POST", "/admin/containers", """{"spec":{"image":"nginx:1.27","labels":{"com.docker.compose.project":"x"}}}"""),
        new("container-create-networks-host", "POST", "/admin/containers", """{"spec":{"image":"nginx:1.27","networkMode":"host","networks":[{"name":"backnet"}]}}""", Settings: s => s with { AllowPrivileged = true }),
        new("container-create-unknown-network", "POST", "/admin/containers", """{"spec":{"image":"nginx:1.27","networks":[{"name":"nope"}]}}"""),
        new("container-create-name-conflict", "POST", "/admin/containers", """{"spec":{"name":"web","image":"nginx:1.27"}}"""),
        new("container-create-hidden-name", "POST", "/admin/containers", """{"spec":{"name":"internal-x","image":"nginx:1.27"}}""", Settings: Hide),
        new("container-create-protected-name", "POST", "/admin/containers", """{"spec":{"name":"postgres-test","image":"postgres:17"}}""", Settings: Protect),
        new("container-create-hidden-label", "POST", "/admin/containers", """{"spec":{"name":"sneaky","image":"nginx:1.27","labels":{"qodalis.hidden":"true"}}}""", Settings: s => s with { Hide = ["label:qodalis.hidden=true"] }),
        new("container-create-read-only", "POST", "/admin/containers", """{"spec":{"image":"nginx:1.27"}}""", Settings: s => s with { ReadOnly = true }),
        new("container-create-unprotected-refused", "POST", "/admin/containers", """{"spec":{"image":"nginx:1.27"}}""", Settings: s => s with { AllowUnprotected = false }),
        new("container-update-in-place", "PUT", "/admin/containers/toolbox", null, Edit: new Edit("toolbox", S(s => { s["restartPolicy"] = "always"; s.Remove("maxRetries"); s["memoryBytes"] = 536870912; s["cpus"] = 1; s["pidsLimit"] = 200; })), WaitOperation: true),
        new("container-update-unchanged", "PUT", "/admin/containers/toolbox", null, Edit: new Edit("toolbox", S(_ => { })), WaitOperation: true),
        new("container-update-recreate", "PUT", "/admin/containers/toolbox", null, Edit: new Edit("toolbox", S(s => { s["workdir"] = "/srv"; AddEnv(s, "EXTRA=1"); s["ports"] = JsonNode.Parse("""[{"private":22,"public":2223,"ip":"127.0.0.1"}]"""); })), WaitOperation: true),
        new("container-update-rename", "PUT", "/admin/containers/toolbox", null, Edit: new Edit("toolbox", S(s => s["name"] = "toolbox2")), WaitOperation: true),
        new("container-update-limit-removed", "PUT", "/admin/containers/toolbox", null, Edit: new Edit("toolbox", S(s => { s.Remove("memoryBytes"); s.Remove("memorySwapBytes"); })), WaitOperation: true),
        new("container-update-pull-always", "PUT", "/admin/containers/toolbox", null, Edit: new Edit("toolbox", S(_ => { }), Extra: """{"pull":"always"}"""), WaitOperation: true),
        new("container-update-restore", "PUT", "/admin/containers/toolbox", null, Edit: new Edit("toolbox", S(s => s["workdir"] = "/srv")), WaitOperation: true, Engine: new FakeEngine.Options { FailCreatedStart = true }),
        new("container-update-privileged-kept", "PUT", "/admin/containers/toolbox", null, Edit: new Edit("toolbox", S(s => AddEnv(s, "EXTRA=1"))), WaitOperation: true),
        new("container-update-privileged-added", "PUT", "/admin/containers/toolbox", null, Edit: new Edit("toolbox", S(s => s["capAdd"] = Appended(s["capAdd"], "SYS_ADMIN")))),
        new("container-update-bind-added", "PUT", "/admin/containers/toolbox", null, Edit: new Edit("toolbox", S(s => s["mounts"] = Appended(s["mounts"], JsonNode.Parse("""{"type":"bind","source":"/etc","destination":"/host-etc"}""")!)))),
        new("container-update-masked-missing", "PUT", "/admin/containers/toolbox", null, Edit: new Edit("toolbox", S(s => AddEnv(s, "NOPE_TOKEN=••••••")))),
        new("container-update-name-conflict", "PUT", "/admin/containers/toolbox", null, Edit: new Edit("toolbox", S(s => s["name"] = "web"))),
        new("container-update-protected", "PUT", "/admin/containers/postgres-prod", """{"spec":{"image":"postgres:17"}}""", Settings: Protect),
        new("container-update-stack", "PUT", "/admin/containers/web", """{"spec":{"image":"nginx:1.27"}}"""),
        new("container-update-hidden", "PUT", "/admin/containers/internal-agent", """{"spec":{"image":"qodalis/agent:1"}}""", Settings: Hide),
        new("container-update-unknown", "PUT", "/admin/containers/nope", """{"spec":{"image":"nginx:1.27"}}"""),
        new("container-update-invalid", "PUT", "/admin/containers/toolbox", """{"spec":{"image":"alpine:3.20","cpus":5000}}"""),
        new("container-update-read-only", "PUT", "/admin/containers/toolbox", """{"spec":{"image":"alpine:3.20"}}""", Settings: s => s with { ReadOnly = true }),
    ];

    private static readonly string ExpectedDir = Path.Combine(FakeEngine.FixturesDir, "expected", "rest");

    public static IEnumerable<object[]> Names() => Scenarios.Select(s => new object[] { s.Name });

    [Fact]
    public void NoFileIsLeftOver_AndEveryScenarioHasOne() =>
        Assert.Equal(Scenarios.Select(s => $"{s.Name}.json").Order(StringComparer.Ordinal).ToList(), Directory.GetFiles(ExpectedDir).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToList()!);

    [Theory]
    [MemberData(nameof(Names))]
    public async Task TheRestAnswer_EqualsTheCommittedFile(string name)
    {
        var s = Scenarios.Single(x => x.Name == name);
        await using var h = await DockerHarness.StartAsync(new DockerHarnessOptions { Unix = true, Settings = s.Settings, Engine = s.Engine });
        s.Setup?.Invoke(h);
        var api = new DockerApi(h);
        var body = s.Body;
        if (s.Edit != null)
        {
            var read = await api.Get($"/admin/containers/{s.Edit.Container}/spec");
            var edited = new JsonObject { ["spec"] = s.Edit.Change((JsonObject)read["spec"]!.DeepClone()) };
            if (s.Edit.Extra != null)
                foreach (var (k, v) in JsonNode.Parse(s.Edit.Extra)!.AsObject()) edited[k] = v?.DeepClone();
            body = edited.ToJsonString(Relaxed);
        }
        var res = s.Method switch
        {
            "GET" => await api.Get(s.Path),
            "DELETE" => await api.Del(s.Path),
            "PUT" => await api.Put(s.Path, body == null ? null : JsonNode.Parse(body)),
            _ => await api.Post(s.Path, body == null ? null : JsonNode.Parse(body)),
        };
        var entry = new JsonObject { ["request"] = $"{s.Method} {s.Path}{(body != null ? $" {body}" : "")}", ["status"] = res.Status, ["body"] = res.Body?.DeepClone() };
        if (s.WaitOperation)
        {
            await DockerApi.UntilAsync(async () => (await api.Get("/operations/op-1"))["operation"]!["state"]!.ToString() != "running");
            entry["operation"] = (await api.Get("/operations/op-1"))["operation"]!.DeepClone();
        }
        var text = DockerHarness.NormalizeEndpoint(entry.ToJsonString(), h.Engine.Endpoint, h.ComposeRoot);
        var expected = JsonNode.Parse(File.ReadAllText(Path.Combine(ExpectedDir, $"{name}.json")));
        Assert.True(J.Same(expected, JsonNode.Parse(text)), $"{name}\nexpected {expected!.ToJsonString()}\nactual   {text}");
    }
}
