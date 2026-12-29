using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Docker;

namespace Qodalis.Server.Tests.Docker;

/// <summary>
/// The REST answers for the fixtures are the committed <c>expected/rest/*.json</c> of Node (compared as parsed JSON): the same
/// scenarios as <c>transcripts.ts</c>, each on a fresh server on a unix socket, the address of the fake written as
/// <c>unix:///var/run/docker.sock</c> and the temporary folder as <c>/srv/</c>.
/// </summary>
public sealed partial class DockerExpectedRestTests
{
    /// <summary>The body is <c>{ spec: Change(the spec of Container), ...Extra }</c>, the spec read from <c>GET /admin/containers/&lt;Container&gt;/spec</c> first.</summary>
    private sealed record Edit(string Container, Func<JsonObject, JsonObject> Change, string? Extra = null);

    private sealed record Scenario(string Name, string Method, string Path, string? Body = null, Func<DockerSettings, DockerSettings>? Settings = null, bool WaitOperation = false, Func<DockerHarness, Task>? Setup = null, FakeEngine.Options? Engine = null, Edit? Edit = null, int PriorOps = 0);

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

    private static Func<DockerHarness, Task> WithStack(string name, string? content = null) =>
        content == null ? DockerCommandTranscriptTests.WithStack(name) : DockerCommandTranscriptTests.WithStack(name, content);

    private static Func<DockerHarness, Task> Made(string specJson, bool privileged = false) => DockerCommandTranscriptTests.Made(specJson, privileged);

    private static string ComposeWith(string configJson) => DockerCommandTranscriptTests.ComposeWith(configJson);

    /// <summary>The body of a compose write: <c>{ content }</c> of a file whose config the fake answers with this object.</summary>
    private static string Write(string configJson) => JsonSerializer.Serialize(new { content = ComposeWith(configJson) }, Relaxed);

    /// <summary>Files and folders in the folder of the stack <c>newapp</c> (it exists before the write, as a stack folder with no compose file); a trailing <c>/</c> makes a folder.</summary>
    private static Func<DockerHarness, Task> OwnFolder(params string[] paths) => h =>
    {
        Directory.CreateDirectory(Path.Combine(h.ComposeRoot, "newapp"));
        foreach (var path in paths)
        {
            if (path.EndsWith('/')) Directory.CreateDirectory(Path.Combine(h.ComposeRoot, "newapp", path));
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(h.ComposeRoot, "newapp", path))!);
                File.WriteAllText(Path.Combine(h.ComposeRoot, "newapp", path), "x");
            }
        }
        return Task.CompletedTask;
    };

    private const string NewStack = "services:\n  web:\n    image: nginx:1.27\n";

    private static readonly Func<DockerSettings, DockerSettings> Hide = s => s with { Hide = ["internal-*"] };
    private static readonly Func<DockerSettings, DockerSettings> Protect = s => s with { Protect = ["postgres*"] };

    private static readonly Scenario[] CoreScenarios =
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
        new("container-update-recreate", "PUT", "/admin/containers/toolbox", null, Edit: new Edit("toolbox", S(s => { s["workdir"] = "/srv"; AddEnv(s, "EXTRA=1"); s["ports"] = JsonNode.Parse("""[{"private":22,"public":2223,"ip":"127.0.0.1"}]"""); })), Settings: s => s with { AllowPrivileged = true }, WaitOperation: true),
        new("container-update-rename", "PUT", "/admin/containers/toolbox", null, Edit: new Edit("toolbox", S(s => s["name"] = "toolbox2")), Settings: s => s with { AllowPrivileged = true }, WaitOperation: true),
        new("container-update-limit-removed", "PUT", "/admin/containers/toolbox", null, Edit: new Edit("toolbox", S(s => { s.Remove("memoryBytes"); s.Remove("memorySwapBytes"); })), Settings: s => s with { AllowPrivileged = true }, WaitOperation: true),
        new("container-update-pull-always", "PUT", "/admin/containers/toolbox", null, Edit: new Edit("toolbox", S(_ => { }), Extra: """{"pull":"always"}"""), Settings: s => s with { AllowPrivileged = true }, WaitOperation: true),
        new("container-update-restore", "PUT", "/admin/containers/toolbox", null, Edit: new Edit("toolbox", S(s => s["workdir"] = "/srv")), Settings: s => s with { AllowPrivileged = true }, WaitOperation: true, Engine: new FakeEngine.Options { FailCreatedStart = true }),
        new("container-update-privileged-kept", "PUT", "/admin/containers/toolbox", null, Edit: new Edit("toolbox", S(s => s["memoryBytes"] = 67108864)), WaitOperation: true),
        new("container-update-privileged-recreate", "PUT", "/admin/containers/toolbox", null, Edit: new Edit("toolbox", S(s => AddEnv(s, "EXTRA=1")))),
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
        // ---- rules found in review ----
        new("container-create-masked", "POST", "/admin/containers", """{"spec":{"image":"nginx:1.27","env":["API_KEY=••••••"]}}"""),
        new("container-create-container-mode", "POST", "/admin/containers", """{"spec":{"name":"sidecar","image":"nginx:1.27","networkMode":"container:web","pidMode":"container:web"}}""", WaitOperation: true),
        new("container-create-container-mode-hidden", "POST", "/admin/containers", """{"spec":{"image":"nginx:1.27","networkMode":"container:internal-agent"}}""", Settings: Hide),
        new("container-create-container-mode-unknown", "POST", "/admin/containers", """{"spec":{"image":"nginx:1.27","ipcMode":"container:nope"}}"""),
        new("container-create-container-mode-protected", "POST", "/admin/containers", """{"spec":{"image":"nginx:1.27","networkMode":"container:postgres-prod"}}""", Settings: Protect),
        new("container-create-container-mode-privileged", "POST", "/admin/containers", """{"spec":{"image":"nginx:1.27","pidMode":"container:priv"}}""", Setup: Made("""{"name":"priv","image":"nginx:1.27","privileged":true}""", true)),
        new("container-create-container-mode-host-network", "POST", "/admin/containers", """{"spec":{"image":"nginx:1.27","networkMode":"container:hostnet"}}""", Setup: Made("""{"name":"hostnet","image":"nginx:1.27","networkMode":"host"}""", true)),
        new("container-create-volume-hidden", "POST", "/admin/containers", """{"spec":{"image":"nginx:1.27","mounts":[{"type":"volume","source":"agent_data","destination":"/d"}]}}""", Settings: Hide),
        new("container-create-volume-protected", "POST", "/admin/containers", """{"spec":{"image":"nginx:1.27","mounts":[{"type":"volume","source":"prod_pgdata","destination":"/d"}]}}""", Settings: Protect),
        new("container-create-volume-protected-read-only", "POST", "/admin/containers", """{"spec":{"name":"reader","image":"nginx:1.27","mounts":[{"type":"volume","source":"prod_pgdata","destination":"/d","readOnly":true}]}}""", Settings: Protect, WaitOperation: true),
        new("container-update-auto-remove", "PUT", "/admin/containers/tmp", null, Edit: new Edit("tmp", S(s => s["workdir"] = "/srv")), Setup: Made("""{"name":"tmp","image":"alpine:3.20","command":["sleep","60"],"autoRemove":true}""")),
        new("container-update-auto-remove-in-place", "PUT", "/admin/containers/tmp", null, Edit: new Edit("tmp", S(s => s["memoryBytes"] = 67108864)), Setup: Made("""{"name":"tmp","image":"alpine:3.20","command":["sleep","60"],"autoRemove":true}"""), WaitOperation: true, PriorOps: 1),
        new("container-update-privileged-image", "PUT", "/admin/containers/toolbox", null, Edit: new Edit("toolbox", S(s => s["image"] = "alpine:3.19"))),
        new("container-update-privileged-user", "PUT", "/admin/containers/toolbox", null, Edit: new Edit("toolbox", S(s => s["user"] = "root"))),
        new("container-update-privileged-image-allowed", "PUT", "/admin/containers/toolbox", null, Edit: new Edit("toolbox", S(s => { s["image"] = "alpine:3.20"; s["command"] = JsonNode.Parse("""["infinity","1"]"""); })), Settings: s => s with { AllowPrivileged = true }, WaitOperation: true),
        new("stack-compose-write-privileged", "PUT", "/admin/stacks/newapp/compose", Write("""{"name":"newapp","services":{"web":{"privileged":true}}}""")),
        new("stack-compose-write-cap-add", "PUT", "/admin/stacks/newapp/compose", Write("""{"name":"newapp","services":{"web":{},"db":{"cap_add":["NET_ADMIN"]}}}""")),
        new("stack-compose-write-host-network", "PUT", "/admin/stacks/newapp/compose", Write("""{"name":"newapp","services":{"web":{"network_mode":"host"}}}""")),
        new("stack-compose-write-privileged-allowed", "PUT", "/admin/stacks/newapp/compose", Write("""{"name":"newapp","services":{"web":{"privileged":true,"network_mode":"host"}}}"""), s => s with { AllowPrivileged = true }),
        new("stack-compose-write-bind-outside", "PUT", "/admin/stacks/newapp/compose", Write("""{"name":"newapp","services":{"web":{"volumes":[{"type":"bind","source":"/etc","target":"/host"}]}}}""")),
        new("stack-compose-write-bind-own-folder", "PUT", "/admin/stacks/newapp/compose", Write("""{"name":"newapp","services":{"web":{"volumes":[{"type":"bind","source":"@CWD@/data","target":"/d"}]}}}"""), Setup: OwnFolder("data")),
        new("stack-compose-write-bind-own-folder-missing", "PUT", "/admin/stacks/newapp/compose", Write("""{"name":"newapp","services":{"web":{"volumes":[{"type":"bind","source":"@CWD@/data","target":"/d"}]}}}""")),
        new("stack-compose-write-bind-allowed-folder", "PUT", "/admin/stacks/newapp/compose", Write("""{"name":"newapp","services":{"web":{"volumes":[{"type":"bind","source":"/data/shared/x","target":"/d"}]}}}"""), s => s with { BindMounts = ["/data/shared"] }),
        new("stack-compose-write-volume-protected", "PUT", "/admin/stacks/newapp/compose", Write("""{"name":"newapp","services":{"web":{"volumes":[{"type":"volume","source":"data","target":"/d"}]}},"volumes":{"data":{"name":"prod_pgdata","external":true}}}"""), Protect),
        new("stack-compose-write-volume-hidden", "PUT", "/admin/stacks/newapp/compose", Write("""{"name":"newapp","services":{"web":{"volumes":[{"type":"volume","source":"data","target":"/d","read_only":true}]}},"volumes":{"data":{"name":"agent_data","external":true}}}"""), Hide),
        new("stack-compose-write-volume-protected-read-only", "PUT", "/admin/stacks/newapp/compose", Write("""{"name":"newapp","services":{"web":{"volumes":[{"type":"volume","source":"data","target":"/d","read_only":true}]}},"volumes":{"data":{"name":"prod_pgdata","external":true}}}"""), Protect),
        new("stack-compose-write-name-protected", "PUT", "/admin/stacks/newapp/compose", Write("""{"name":"newapp","services":{"web":{"container_name":"postgres-new"}}}"""), Protect),
        new("stack-compose-write-label-hidden", "PUT", "/admin/stacks/newapp/compose", Write("""{"name":"newapp","services":{"web":{"labels":{"qodalis.hidden":"true"}}}}"""), s => s with { Hide = ["label:qodalis.hidden"] }),
        new("stack-compose-write-mode-hidden", "PUT", "/admin/stacks/newapp/compose", Write("""{"name":"newapp","services":{"web":{"network_mode":"container:internal-agent"}}}"""), Hide),
        new("stack-compose-write-mode-service", "PUT", "/admin/stacks/newapp/compose", Write("""{"name":"newapp","services":{"web":{},"side":{"network_mode":"service:web"}}}""")),
        new("stack-compose-write-volumes-from-protected", "PUT", "/admin/stacks/newapp/compose", Write("""{"name":"newapp","services":{"web":{"volumes_from":["container:postgres-prod:ro"]}}}"""), Protect),
        new("container-create-network-host-named", "POST", "/admin/containers", """{"spec":{"image":"nginx:1.27","networks":[{"name":"host"}]}}"""),
        new("container-create-mode-chain", "POST", "/admin/containers", """{"spec":{"image":"nginx:1.27","networkMode":"container:hop"}}""", Setup: async h =>
        {
            await Made("""{"name":"hostbox","image":"nginx:1.27","networkMode":"host"}""", true)(h);
            await Made("""{"name":"hop","image":"nginx:1.27","networkMode":"container:hostbox"}""", true)(h);
        }),
        new("stack-compose-write-secret-outside", "PUT", "/admin/stacks/newapp/compose", Write("""{"name":"newapp","services":{"web":{}},"secrets":{"token":{"file":"/etc/shadow"}}}""")),
        new("stack-compose-write-secret-own-folder", "PUT", "/admin/stacks/newapp/compose", Write("""{"name":"newapp","services":{"web":{}},"secrets":{"token":{"file":"@CWD@/token.txt"}}}"""), Setup: OwnFolder("token.txt")),
        new("stack-compose-write-config-outside", "PUT", "/admin/stacks/newapp/compose", Write("""{"name":"newapp","services":{"web":{}},"configs":{"app":{"file":"/etc/passwd"}}}""")),
        new("stack-compose-write-volume-driver-opts", "PUT", "/admin/stacks/newapp/compose", Write("""{"name":"newapp","services":{"web":{}},"volumes":{"data":{"driver_opts":{"type":"nfs","device":":/export"}}}}""")),
        new("stack-compose-write-network-host-named", "PUT", "/admin/stacks/newapp/compose", Write("""{"name":"newapp","services":{"web":{"networks":["front"]}},"networks":{"front":{"name":"host","external":true}}}""")),
        new("stack-compose-write-runtime", "PUT", "/admin/stacks/newapp/compose", Write("""{"name":"newapp","services":{"web":{"runtime":"nvidia"}}}""")),
        new("stack-compose-write-gpus", "PUT", "/admin/stacks/newapp/compose", Write("""{"name":"newapp","services":{"web":{"gpus":[{"driver":"nvidia","count":1}]}}}""")),
        new("stack-compose-write-build-outside", "PUT", "/admin/stacks/newapp/compose", Write("""{"name":"newapp","services":{"web":{"build":{"context":"/srv/other"}}}}""")),
        new("stack-compose-write-build-ssh", "PUT", "/admin/stacks/newapp/compose", Write("""{"name":"newapp","services":{"web":{"build":{"context":"@CWD@","ssh":["default"]}}}}"""), Setup: OwnFolder("Dockerfile")),
        new("stack-compose-write-build-ok", "PUT", "/admin/stacks/newapp/compose", Write("""{"name":"newapp","services":{"web":{"build":{"context":"@CWD@","additional_contexts":{"base":"docker-image://alpine"}}}}}"""), Setup: OwnFolder("Dockerfile")),
        new("stack-compose-write-volumes-from-privileged", "PUT", "/admin/stacks/newapp/compose", Write("""{"name":"newapp","services":{"web":{"volumes_from":["container:toolbox"]}}}""")),
        new("stack-compose-write-replica-protected", "PUT", "/admin/stacks/newapp/compose", Write("""{"name":"newapp","services":{"web":{"scale":3}}}"""), s => s with { Protect = ["newapp-web-3"] }),
        new("stack-compose-write-top-level-key", "PUT", "/admin/stacks/newapp/compose", Write("""{"name":"newapp","services":{"web":{}},"include":[{"path":"other.yml"}]}""")),
        new("stack-compose-write-service-key", "PUT", "/admin/stacks/newapp/compose", Write("""{"name":"newapp","services":{"web":{"use_api_socket":true}}}""")),
        new("stack-compose-write-hook-privileged", "PUT", "/admin/stacks/newapp/compose", Write("""{"name":"newapp","services":{"web":{"post_start":[{"command":"chown 1:1 /d","privileged":true}]}}}""")),
        new("stack-compose-write-build-cache-local", "PUT", "/admin/stacks/newapp/compose", Write("""{"name":"newapp","services":{"web":{"build":{"context":"@CWD@","cache_to":["type=local,dest=/cache"]}}}}"""), Setup: OwnFolder("Dockerfile")),
        new("stack-compose-write-network-driver-opts", "PUT", "/admin/stacks/newapp/compose", Write("""{"name":"newapp","services":{"web":{}},"networks":{"front":{"driver":"macvlan","driver_opts":{"parent":"eth0"}}}}""")),
        new("stack-compose-write-env-file-outside", "PUT", "/admin/stacks/newapp/compose", Write("""{"name":"newapp","services":{"web":{"env_file":[{"path":"/etc/shadow"}]}}}""")),
        new("stack-compose-write-env-file-own-folder", "PUT", "/admin/stacks/newapp/compose", Write("""{"name":"newapp","services":{"web":{"env_file":[{"path":"@CWD@/app.env"}]}}}"""), Setup: OwnFolder("app.env")),
        new("stack-compose-write-dockerfile-outside", "PUT", "/admin/stacks/newapp/compose", Write("""{"name":"newapp","services":{"web":{"build":{"context":"@CWD@","dockerfile":"/etc/passwd"}}}}""")),
        new("stack-compose-write-bind-stack-folder", "PUT", "/admin/stacks/newapp/compose", Write("""{"name":"newapp","services":{"web":{"volumes":[{"type":"bind","source":"@CWD@","target":"/d"}]}}}""")),
        new("stack-compose-write-bind-nested", "PUT", "/admin/stacks/newapp/compose", Write("""{"name":"newapp","services":{"web":{"volumes":[{"type":"bind","source":"@CWD@/data","target":"/d"}]},"db":{"volumes":[{"type":"bind","source":"@CWD@/data/sub","target":"/s"}]}}}"""), Setup: OwnFolder("data/sub/")),
        new("container-create-bind-nested", "POST", "/admin/containers", """{"spec":{"image":"nginx:1.27","mounts":[{"type":"bind","source":"/data/shared/a","destination":"/a"},{"type":"bind","source":"/data/shared/a/b","destination":"/b"}]}}""", s => s with { BindMounts = ["/data/shared"] }),
        new("stack-compose-write-logging-driver", "PUT", "/admin/stacks/newapp/compose", Write("""{"name":"newapp","services":{"web":{"logging":{"driver":"gelf","options":{"gelf-address":"udp://logs:12201"}}}}}""")),
        new("stack-compose-write-logging-driver-allowed", "PUT", "/admin/stacks/newapp/compose", Write("""{"name":"newapp","services":{"web":{"logging":{"driver":"json-file","options":{"max-size":"10m"}}}}}""")),
        new("stack-compose-write-annotation", "PUT", "/admin/stacks/newapp/compose", Write("""{"name":"newapp","services":{"web":{"annotations":{"run.oci.keep_original_groups":"1"}}}}""")),
        new("stack-compose-write-external-network-macvlan", "PUT", "/admin/stacks/newapp/compose", Write("""{"name":"newapp","services":{"web":{"networks":["front"]}},"networks":{"front":{"name":"lan","external":true}}}""")),
        new("stack-compose-write-build-context-nested", "PUT", "/admin/stacks/newapp/compose", Write("""{"name":"newapp","services":{"web":{"volumes":[{"type":"bind","source":"@CWD@/data","target":"/d"}],"build":{"context":"@CWD@/data/sub"}}}}"""), Setup: OwnFolder("data/sub/", "data/sub/Dockerfile")),
        new("stack-compose-write-secret-nested", "PUT", "/admin/stacks/newapp/compose", Write("""{"name":"newapp","services":{"web":{"volumes":[{"type":"bind","source":"@CWD@/data","target":"/d"}]}},"secrets":{"token":{"file":"@CWD@/data/token.txt"}}}"""), Setup: OwnFolder("data/token.txt")),
        new("container-create-log-driver", "POST", "/admin/containers", """{"spec":{"image":"nginx:1.27","logDriver":"gelf","logOptions":{"gelf-address":"udp://logs:12201"}}}"""),
        new("container-create-network-macvlan", "POST", "/admin/containers", """{"spec":{"image":"nginx:1.27","networks":[{"name":"lan"}]}}"""),
        new("stack-up-privileged", "POST", "/admin/stacks/priv-demo/up", "{}", Setup: WithStack("priv-demo", ComposeWith("""{"name":"priv-demo","services":{"web":{"privileged":true}}}"""))),
        new("stack-up-bind-outside", "POST", "/admin/stacks/bind-demo/up", "{}", Setup: WithStack("bind-demo", ComposeWith("""{"name":"bind-demo","services":{"web":{"volumes":[{"type":"bind","source":"/etc","target":"/host"}]}}}"""))),
        new("stack-up-rules-ok", "POST", "/admin/stacks/ok-demo/up", "{}", Setup: async h =>
        {
            await WithStack("ok-demo", ComposeWith("""{"name":"ok-demo","services":{"web":{"volumes":[{"type":"bind","source":"@CWD@/html","target":"/h"}]}}}"""))(h);
            Directory.CreateDirectory(Path.Combine(h.ComposeRoot, "ok-demo", "html"));
        }, WaitOperation: true),
    ];

    private static readonly Scenario[] Scenarios = [.. CoreScenarios, .. RegistryScenarios()];

    private static JsonNode? MaskPasswords(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject o:
                var copy = new JsonObject();
                foreach (var (key, child) in o) copy[key] = key == "password" ? "***" : MaskPasswords(child);
                return copy;
            case JsonArray a:
                return new JsonArray(a.Select(MaskPasswords).ToArray());
            default:
                return node?.DeepClone();
        }
    }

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
        if (s.Setup != null) await s.Setup(h);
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
        // The operation of a 202 waits for the engine and compose until the answer is read: its state in the answer
        // cannot depend on how fast it ran. The answer below is what it shows right after it started.
        if (s.WaitOperation) h.HoldOperations(s.PriorOps);
        var res = s.Method switch
        {
            "GET" => await api.Get(s.Path),
            "DELETE" => await api.Del(s.Path),
            "PUT" => await api.Put(s.Path, body == null ? null : JsonNode.Parse(body)),
            _ => await api.Post(s.Path, body == null ? null : JsonNode.Parse(body)),
        };
        // a password in a request body is never written down, not even in the expected files
        var shown = body != null && body.Contains("\"password\"") ? MaskPasswords(JsonNode.Parse(body))!.ToJsonString(Relaxed) : body;
        var entry = new JsonObject { ["request"] = $"{s.Method} {s.Path}{(shown != null ? $" {shown}" : "")}", ["status"] = res.Status, ["body"] = res.Body?.DeepClone() };
        if (s.WaitOperation)
        {
            h.ReleaseOperations();
            var opId = $"op-{s.PriorOps + 1}";
            await DockerApi.UntilAsync(async () => (await api.Get($"/operations/{opId}"))["operation"]!["state"]!.ToString() != "running");
            entry["operation"] = (await api.Get($"/operations/{opId}"))["operation"]!.DeepClone();
        }
        var text = DockerHarness.NormalizeEndpoint(entry.ToJsonString(), h.Engine.Endpoint, h.ComposeRoot);
        var expected = JsonNode.Parse(File.ReadAllText(Path.Combine(ExpectedDir, $"{name}.json")));
        var actual = JsonNode.Parse(text);
        if (s.WaitOperation)
        {
            // The 202 answer shows the operation while it runs: its message is whichever step it reached when the
            // answer was written ("pulling ..." or already "creating ..." on a busy runner). The finished operation
            // below is compared in full.
            StripRunningMessage(expected);
            StripRunningMessage(actual);
        }
        Assert.True(J.Same(expected, actual), $"{name}\nexpected {expected!.ToJsonString()}\nactual   {text}");
    }

    private static void StripRunningMessage(JsonNode? entry)
    {
        if (entry?["body"]?["operation"] is JsonObject op && op["state"]?.ToString() == "running") op.Remove("message");
    }
}
