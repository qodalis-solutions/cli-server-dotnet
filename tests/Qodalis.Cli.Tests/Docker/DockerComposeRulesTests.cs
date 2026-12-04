using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Cli.Plugin.Docker;

namespace Qodalis.Cli.Tests.Docker;

/// <summary>
/// Compose follows the same rules as containers (the <c>describe('compose follows the same rules')</c> block of Node's
/// <c>docker-containers.test.ts</c>): the file's resolved config (<c>config --format json</c>, which the fake CLI answers from a
/// <c># fake-config:</c> line) is checked before a write and before <c>up</c>.
/// </summary>
public sealed class DockerComposeRulesTests : ComposeTestBase
{
    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>A compose file whose resolved config is the project <c>newapp</c> with these services (and top-level keys).</summary>
    private static string Cfg(string servicesJson, string? extraJson = null)
    {
        var config = new JsonObject { ["name"] = "newapp", ["services"] = JsonNode.Parse(servicesJson) };
        if (extraJson != null)
            foreach (var (key, value) in JsonNode.Parse(extraJson)!.AsObject()) config[key] = value?.DeepClone();
        return DockerCommandTranscriptTests.ComposeWith(config.ToJsonString(Relaxed));
    }

    private static object Put(string content) => new { content };

    [Fact]
    public async Task PrivilegedFields_AreRefusedWithTheServiceAndTheField_TheWriteChangesNothing()
    {
        var (h, api) = await Start();
        var cases = new (string Field, string Def)[]
        {
            ("privileged", """{"privileged":true}"""), ("cap_add", """{"cap_add":["NET_ADMIN"]}"""), ("devices", """{"devices":["/dev/fuse:/dev/fuse:rwm"]}"""),
            ("security_opt", """{"security_opt":["seccomp=unconfined"]}"""), ("network_mode", """{"network_mode":"host"}"""), ("pid", """{"pid":"host"}"""),
            ("ipc", """{"ipc":"host"}"""), ("userns_mode", """{"userns_mode":"host"}"""), ("cgroup", """{"cgroup":"host"}"""),
        };
        foreach (var (field, def) in cases)
        {
            var res = await api.Put("/admin/stacks/newapp/compose", Put(Cfg($$$$"""{"ok":{},"web":{{{{def}}}}}""")));
            Assert.Equal((field, 400, $"service web: {field} needs the allowPrivileged setting"), (field, res.Status, res.Error));
        }
        Assert.False(Directory.Exists(Path.Combine(h.ComposeRoot, "newapp")));
        Assert.Equal(404, (await api.Get("/stacks/newapp")).Status);
        h.Settings = h.Settings with { AllowPrivileged = true };
        foreach (var (_, def) in cases) Assert.Equal(200, (await api.Put("/admin/stacks/newapp/compose", Put(Cfg($$$$"""{"web":{{{{def}}}}}""")))).Status);
    }

    [Fact]
    public async Task TheConfigCheckRunsAfterConfigQuiet_OnTheTempFile_WithTheSameFlags()
    {
        var (h, api) = await Start();
        Assert.Equal(200, (await api.Put("/admin/stacks/newapp/compose", Put("services:\n  web:\n    image: nginx\n"))).Status);
        var calls = h.ComposeCalls().Where(c => c.Args.Contains("config")).ToList();
        Assert.Equal(2, calls.Count);
        Assert.Equal(["config", "--quiet"], calls[0].Args.TakeLast(2).ToList());
        Assert.Equal(["--format", "json"], calls[1].Args.TakeLast(2).ToList());
        Assert.Equal(calls[0].Args.First(a => a.StartsWith("--file=", StringComparison.Ordinal)), calls[1].Args.First(a => a.StartsWith("--file=", StringComparison.Ordinal)));
        Assert.Equal(Path.Combine(h.ComposeRoot, "newapp"), calls[1].Cwd);
        Assert.Equal(["compose.yaml"], Directory.GetFileSystemEntries(Path.Combine(h.ComposeRoot, "newapp")).Select(Path.GetFileName).ToList());
    }

    [Fact]
    public async Task ARefusedWrite_LeavesAnExistingFileAsItWas_AndNoTempFile()
    {
        var (h, api) = await Start();
        var file = Path.Combine(h.ComposeRoot, "analytics", "compose.yaml");
        var before = File.ReadAllText(file);
        var res = await api.Put("/admin/stacks/analytics/compose", Put(Cfg("""{"web":{"privileged":true}}""")));
        Assert.Equal(400, res.Status);
        Assert.Equal(before, File.ReadAllText(file));
        Assert.Equal(["compose.yaml"], Directory.GetFileSystemEntries(Path.Combine(h.ComposeRoot, "analytics")).Select(Path.GetFileName).ToList());
        var last = (await h.AuditAsync()).Last();
        Assert.Equal("docker.stack.compose.write", last.Event);
        Assert.Equal("service web: privileged needs the allowPrivileged setting", CJ.Prop(last, "error"));
    }

    [Fact]
    public async Task BindSources_MustBeUnderBindMountsOrTheStacksOwnFolder()
    {
        var (h, api) = await Start(With(s => s with { BindMounts = ["/data/shared"] }));
        string Bind(string source) => Cfg($$$$"""{"web":{"volumes":[{"type":"bind","source":{{{{JsonValue.Create(source)!.ToJsonString(Relaxed)}}}},"target":"/d"}]}}""");
        var own = Path.Combine(h.ComposeRoot, "newapp");
        foreach (var ok in new[] { $"{own}/data", own, "/data/shared", "/data/shared/x/../y" })
            Assert.Equal((ok, 200), (ok, (await api.Put("/admin/stacks/newapp/compose", Put(Bind(ok)))).Status));
        foreach (var no in new[] { "/etc", $"{h.ComposeRoot}/other/data", $"{own}/../other", "/data/sharedx", "/" })
        {
            var res = await api.Put("/admin/stacks/newapp/compose", Put(Bind(no)));
            Assert.Equal((no, 400, $"service web: bind mount {no} is outside the allowed folders"), (no, res.Status, res.Error));
        }
        // a relative source is resolved by compose against the folder: the fake answers it absolute
        Assert.Equal(200, (await api.Put("/admin/stacks/newapp/compose", Put(Bind("@CWD@/rel")))).Status);
    }

    [Fact]
    public async Task Volumes_HiddenIs404_ProtectedOnlyReadOnly_NamedVolumesResolveThroughTheTopLevelName()
    {
        var (_, api) = await Start(With(s => s with { Hide = ["internal-*"], Protect = ["postgres*"] }));
        string Vol(string name, bool readOnly = false)
        {
            var mount = new JsonObject { ["type"] = "volume", ["source"] = "data", ["target"] = "/d" };
            if (readOnly) mount["read_only"] = true;
            return Cfg(new JsonObject { ["web"] = new JsonObject { ["volumes"] = new JsonArray(mount) } }.ToJsonString(), new JsonObject { ["volumes"] = new JsonObject { ["data"] = new JsonObject { ["name"] = name } } }.ToJsonString());
        }

        var res = await api.Put("/admin/stacks/newapp/compose", Put(Vol("agent_data")));
        Assert.Equal((404, "no such volume: agent_data"), (res.Status, res.Error));
        res = await api.Put("/admin/stacks/newapp/compose", Put(Vol("prod_pgdata")));
        Assert.Equal((409, "volume prod_pgdata belongs to protected container postgres-prod"), (res.Status, res.Error));
        Assert.Equal(200, (await api.Put("/admin/stacks/newapp/compose", Put(Vol("prod_pgdata", true)))).Status);
        Assert.Equal(200, (await api.Put("/admin/stacks/newapp/compose", Put(Vol("newapp_data")))).Status);
        // without a top-level name the volume is <project>_<name>
        var plain = Cfg("""{"web":{"volumes":[{"type":"volume","source":"prod_pgdata","target":"/d"}]}}""");
        Assert.Equal(200, (await api.Put("/admin/stacks/newapp/compose", Put(plain))).Status);
    }

    [Fact]
    public async Task ContainerNameAndLabels_FollowHideAndProtect_ADefaultNameToo_TheRefusalIs409()
    {
        var (_, api) = await Start(With(s => s with { Hide = ["label:qodalis.hidden"], Protect = ["postgres*", "newapp-locked-*"] }));
        var res = await api.Put("/admin/stacks/newapp/compose", Put(Cfg("""{"web":{"container_name":"postgres-2"}}""")));
        Assert.Equal((409, "service web: container postgres-2 would be hidden or protected"), (res.Status, res.Error));
        res = await api.Put("/admin/stacks/newapp/compose", Put(Cfg("""{"web":{"labels":{"qodalis.hidden":"true"}}}""")));
        Assert.Equal((409, "service web: container newapp-web-1 would be hidden or protected"), (res.Status, res.Error));
        res = await api.Put("/admin/stacks/newapp/compose", Put(Cfg("""{"locked":{}}""")));
        Assert.Equal((409, "service locked: container newapp-locked-1 would be hidden or protected"), (res.Status, res.Error));
        Assert.Equal(200, (await api.Put("/admin/stacks/newapp/compose", Put(Cfg("""{"web":{"container_name":"fine","labels":{"a":"b"}}}""")))).Status);
    }

    [Fact]
    public async Task ContainerModesAndVolumesFrom_AreResolvedLikeReferences_ServiceModesAreFine()
    {
        var (_, api) = await Start(With(s => s with { Hide = ["internal-*"], Protect = ["postgres*"] }));
        foreach (var field in new[] { "network_mode", "pid", "ipc" })
        {
            var res = await api.Put("/admin/stacks/newapp/compose", Put(Cfg($$$$"""{"web":{"{{{{field}}}}":"container:internal-agent"}}""")));
            Assert.Equal((field, 404), (field, res.Status));
            res = await api.Put("/admin/stacks/newapp/compose", Put(Cfg($$$$"""{"web":{"{{{{field}}}}":"container:postgres-prod"}}""")));
            Assert.Equal((field, 409, "container postgres-prod is protected"), (field, res.Status, res.Error));
            Assert.Equal(200, (await api.Put("/admin/stacks/newapp/compose", Put(Cfg($$$$"""{"web":{},"side":{"{{{{field}}}}":"service:web"}}""")))).Status);
            Assert.Equal(200, (await api.Put("/admin/stacks/newapp/compose", Put(Cfg($$$$"""{"web":{"{{{{field}}}}":"container:web"}}""")))).Status);
        }
        var from = await api.Put("/admin/stacks/newapp/compose", Put(Cfg("""{"web":{"volumes_from":["container:postgres-prod:ro"]}}""")));
        Assert.Equal((409, "container postgres-prod is protected"), (from.Status, from.Error));
        Assert.Equal(404, (await api.Put("/admin/stacks/newapp/compose", Put(Cfg("""{"web":{"volumes_from":["container:internal-agent"]}}""")))).Status);
        Assert.Equal(200, (await api.Put("/admin/stacks/newapp/compose", Put(Cfg("""{"web":{"volumes_from":["db","container:web:rw"]}}""")))).Status);
    }

    [Fact]
    public async Task Up_ChecksTheFileBeforeItStarts_ARefusalIsTheAnswer_NoOperationNoComposeUp_Audited()
    {
        var (h, api) = await Start();
        StackFile(h.ComposeRoot, "priv", "compose.yaml", Cfg("""{"web":{"privileged":true}}"""));
        var res = await api.Post("/admin/stacks/priv/up", new { });
        Assert.Equal(400, res.Status);
        Assert.Equal("service web: privileged needs the allowPrivileged setting", res.Error);
        Assert.Equal(1, res.Body!.AsObject().Count);
        Assert.Empty(h.Service.Operations().Operations);
        Assert.Empty(UpCalls(h));
        var last = (await h.AuditAsync()).Last();
        Assert.Equal("docker.stack.up", last.Event);
        Assert.Equal("service web: privileged needs the allowPrivileged setting", CJ.Prop(last, "error"));
        // with the setting it deploys; the check ran with the real path of the file
        h.Settings = h.Settings with { AllowPrivileged = true };
        var ok = await api.Post("/admin/stacks/priv/up", new { });
        Assert.Equal(202, ok.Status);
        await h.Service.WaitOperationAsync(ok["operation"]!["id"]!.ToString());
    }

    [Fact]
    public async Task AnExistingStackWhoseFileBreaksARule_CanStillBeStoppedStartedAndTakenDown_ItCannotBeDeployed()
    {
        var (h, api) = await Start();
        var file = Path.Combine(h.ComposeRoot, "shop", "docker-compose.yml");
        File.WriteAllText(file, $"{File.ReadAllText(file)}# fake-config: {{\"name\":\"shop\",\"services\":{{\"web\":{{\"privileged\":true}}}}}}\n");
        Assert.Equal(200, (await api.Post("/stacks/shop/stop")).Status);
        Assert.Equal(200, (await api.Post("/stacks/shop/start")).Status);
        Assert.Equal(200, (await api.Post("/stacks/shop/restart")).Status);
        var up = await api.Post("/admin/stacks/shop/up", new { });
        Assert.Equal((400, "service web: privileged needs the allowPrivileged setting"), (up.Status, up.Error));
        var down = await api.Post("/admin/stacks/shop/down", new { });
        Assert.Equal((200, true), (down.Status, down["ok"]!.GetValue<bool>()));
    }

    [Fact]
    public async Task ACliThatAnswersSomethingThatIsNotJson_OrFails_Is400_AndNothingIsWritten()
    {
        var script = Cli("case \"$*\" in *json*) echo \"not json\";; esac\nexit 0");
        var (h, api) = await Start(With(s => s with { ComposeCommand = script }));
        var res = await api.Put("/admin/stacks/newapp/compose", Put("services: {}\n"));
        Assert.Equal((400, "compose config did not answer JSON"), (res.Status, res.Error));
        Assert.False(Directory.Exists(Path.Combine(h.ComposeRoot, "newapp")));
        var failing = Cli("case \"$*\" in *json*) echo \"boom\" >&2; exit 3;; esac\nexit 0", "cli2");
        h.Settings = h.Settings with { ComposeCommand = failing };
        var fail = await api.Put("/admin/stacks/newapp/compose", Put("services: {}\n"));
        Assert.Equal(1, fail.Body!.AsObject().Count);
        Assert.Equal("boom", fail.Error);
    }
}
