using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Docker;

namespace Qodalis.Server.Tests.Docker;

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

    /// <summary>As Node's <c>start()</c>: <c>allowPrivileged</c> is on unless a test says otherwise.</summary>
    private new Task<(DockerHarness H, DockerApi Api)> Start(DockerHarnessOptions? options = null) => base.Start(ContainersCtx.AllowPrivilegedByDefault(options));

    private static object Put(string content) => new { content };

    [Fact]
    public async Task PrivilegedFields_AreRefusedWithTheServiceAndTheField_TheWriteChangesNothing()
    {
        var (h, api) = await Start(With(s => s with { AllowPrivileged = false }));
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
        Assert.Equal(3, calls.Count);
        Assert.Equal(["config", "--quiet"], calls[0].Args.TakeLast(2).ToList());
        // 1. config --quiet; 2. the one resolution of the file (paths kept); 3. that resolved again from a private copy, reading only what was checked
        Assert.Equal(["json", "--no-env-resolution"], calls[1].Args.TakeLast(2).ToList());
        Assert.Equal(["--format", "json"], calls[2].Args.TakeLast(2).ToList());
        Assert.Equal(calls[0].Args.First(a => a.StartsWith("--file=", StringComparison.Ordinal)), calls[1].Args.First(a => a.StartsWith("--file=", StringComparison.Ordinal)));
        Assert.Equal(Path.Combine(h.ComposeRoot, "newapp"), calls[1].Cwd);
        var third = calls[2].Args;
        Assert.Matches(@"^--file=.*/plugin-data/docker/tmp/c-[^/]+/stack\.json$", third.First(a => a.StartsWith("--file=", StringComparison.Ordinal)));
        Assert.Contains($"--project-directory={Path.Combine(h.ComposeRoot, "newapp")}", third);
        Assert.Contains("--env-file=/dev/null", third);
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(h.DataDir, "plugin-data", "docker", "tmp")));
        Assert.Equal(["compose.yaml"], Directory.GetFileSystemEntries(Path.Combine(h.ComposeRoot, "newapp")).Select(Path.GetFileName).ToList());
    }

    [Fact]
    public async Task ARefusedWrite_LeavesAnExistingFileAsItWas_AndNoTempFile()
    {
        var (h, api) = await Start(With(s => s with { AllowPrivileged = false }));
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
    public async Task BindSources_MustBeUnderBindMountsOrTheStacksOwnFolder_WhichMustExist_LinksAreResolved()
    {
        var (h, api) = await Start(With(s => s with { BindMounts = ["/data/shared"] }));
        string Bind(string source) => Cfg($$$$"""{"web":{"volumes":[{"type":"bind","source":{{{{JsonValue.Create(source)!.ToJsonString(Relaxed)}}}},"target":"/d"}]}}""");
        var own = Path.Combine(h.ComposeRoot, "newapp");
        Directory.CreateDirectory(Path.Combine(own, "data"));
        Directory.CreateDirectory(Path.Combine(h.ComposeRoot, "other"));
        Directory.CreateSymbolicLink(Path.Combine(own, "escape"), Path.Combine(h.ComposeRoot, "other"));
        foreach (var ok in new[] { $"{own}/data", "/data/shared", "/data/shared/x/../y" })
            Assert.Equal((ok, 200), (ok, (await api.Put("/admin/stacks/newapp/compose", Put(Bind(ok)))).Status));
        // the stack folder itself is never a source
        var folder = await api.Put("/admin/stacks/newapp/compose", Put(Bind(own)));
        Assert.Equal((400, $"service web: bind mount {own} would expose the stack folder"), (folder.Status, folder.Error));
        // outside the folders, a path under the stack folder that does not exist, and a link that leaves the folder
        foreach (var no in new[] { "/etc", $"{h.ComposeRoot}/other/data", $"{own}/../other", "/data/sharedx", "/", $"{own}/missing", $"{own}/escape", $"{own}/escape/x" })
        {
            var res = await api.Put("/admin/stacks/newapp/compose", Put(Bind(no)));
            Assert.Equal((no, 400, $"service web: bind mount {no} is outside the allowed folders"), (no, res.Status, res.Error));
        }
        // a relative source is resolved by compose against the folder: the fake answers it absolute
        Directory.CreateDirectory(Path.Combine(own, "rel"));
        Assert.Equal(200, (await api.Put("/admin/stacks/newapp/compose", Put(Bind("@CWD@/rel")))).Status);
        // the folder of a stack that is not <root>/<name> is not a bind root (a file served by a label from elsewhere): another name
        var plain = Path.Combine(h.ComposeRoot, "plain");
        Directory.CreateDirectory(plain);
        Assert.Equal(400, (await api.Put("/admin/stacks/other/compose", Put(Bind(plain)))).Status);
    }

    [Fact]
    public async Task Rule1_SecretsAndConfigsWithAFileFollowTheBindRule_EnvironmentAndContentEntriesAreFine()
    {
        var (h, api) = await Start(With(s => s with { BindMounts = ["/data/shared"] }));
        var own = Path.Combine(h.ComposeRoot, "newapp");
        Directory.CreateDirectory(own);
        File.WriteAllText(Path.Combine(own, "token.txt"), "x");
        string Text(string secrets, string configs = "{}") => Cfg("""{"web":{}}""", $$$$"""{"secrets":{{{{secrets}}}},"configs":{{{{configs}}}}}""");
        string Json(string value) => JsonValue.Create(value)!.ToJsonString(Relaxed);
        var token = Json($"{own}/token.txt");
        foreach (var secrets in new[] { $$$$"""{"t":{"file":{{{{token}}}}}}""", """{"t":{"environment":"TOKEN"}}""" })
            Assert.Equal(200, (await api.Put("/admin/stacks/newapp/compose", Put(Text(secrets)))).Status);
        Assert.Equal(200, (await api.Put("/admin/stacks/newapp/compose", Put(Text("{}", """{"c":{"content":"hello"}}""")))).Status);
        var res = await api.Put("/admin/stacks/newapp/compose", Put(Text("""{"t":{"file":"/etc/shadow"}}""")));
        Assert.Equal((400, "secret t: file /etc/shadow is outside the allowed folders"), (res.Status, res.Error));
        res = await api.Put("/admin/stacks/newapp/compose", Put(Text("{}", """{"c":{"file":"/etc/passwd"}}""")));
        Assert.Equal((400, "config c: file /etc/passwd is outside the allowed folders"), (res.Status, res.Error));
        var missing = Json($"{own}/missing");
        Assert.Equal(400, (await api.Put("/admin/stacks/newapp/compose", Put(Text($$$$"""{"t":{"file":{{{{missing}}}}}}""")))).Status);
    }

    [Fact]
    public async Task Rule2_ATopLevelVolumeWithDriverOptsOrADriverOtherThanLocal_NeedsAllowPrivileged()
    {
        var (h, api) = await Start(With(s => s with { AllowPrivileged = false }));
        string Vol(string def) => Cfg("""{"web":{}}""", $$$$"""{"volumes":{"data":{{{{def}}}}}}""");
        Assert.Equal(200, (await api.Put("/admin/stacks/newapp/compose", Put(Vol("""{"driver":"local"}""")))).Status);
        foreach (var def in new[] { """{"driver_opts":{"type":"nfs","device":":/x"}}""", """{"driver":"local","driver_opts":{"o":"bind","device":"/etc","type":"none"}}""", """{"driver":"rexray"}""" })
        {
            var res = await api.Put("/admin/stacks/newapp/compose", Put(Vol(def)));
            Assert.Equal((def, 400, "volume data: driver options need the allowPrivileged setting"), (def, res.Status, res.Error));
        }
        h.Settings = h.Settings with { AllowPrivileged = true };
        Assert.Equal(200, (await api.Put("/admin/stacks/newapp/compose", Put(Vol("""{"driver_opts":{"o":"bind"}}""")))).Status);
    }

    [Fact]
    public async Task Rule3_AComposeNetworkNamedHost_OrTheHostNetworksId_IsNetworkModeHost()
    {
        var (h, api) = await Start(With(s => s with { AllowPrivileged = false }));
        var cases = new (string Services, string Networks)[]
        {
            ("""{"web":{"networks":{"host":null}}}""", """{"host":{"name":"host","external":true}}"""),
            ("""{"web":{"networks":["front"]}}""", """{"front":{"name":"host","external":true}}"""),
            ("""{"web":{"networks":["front"]}}""", """{"front":{"name":"084047555d8af3660ca7a5c51374ba3d467cbeeb4c9745a8aa6a413ddeb20424","external":true}}"""),
        };
        string Nets(string services, string networks) => Cfg(services, $$$$"""{"networks":{{{{networks}}}}}""");
        foreach (var (services, networks) in cases)
        {
            var res = await api.Put("/admin/stacks/newapp/compose", Put(Nets(services, networks)));
            Assert.Equal((networks, 400, "service web: network_mode needs the allowPrivileged setting"), (networks, res.Status, res.Error));
        }
        Assert.Equal(200, (await api.Put("/admin/stacks/newapp/compose", Put(Nets("""{"web":{"networks":["front"]}}""", """{"front":{"name":"shop_default","external":true}}""")))).Status);
        h.Settings = h.Settings with { AllowPrivileged = true };
        Assert.Equal(200, (await api.Put("/admin/stacks/newapp/compose", Put(Nets("""{"web":{"networks":["front"]}}""", """{"front":{"name":"host","external":true}}""")))).Status);
    }

    [Fact]
    public async Task Rule4_MorePrivilegedComposeFields_DeviceCgroupRulesUtsHostRuntimeCgroupParentGpusReservedDevices()
    {
        var (h, api) = await Start(With(s => s with { AllowPrivileged = false }));
        var cases = new (string Field, string Def)[]
        {
            ("device_cgroup_rules", """{"device_cgroup_rules":["c 1:3 mr"]}"""), ("uts", """{"uts":"host"}"""), ("runtime", """{"runtime":"nvidia"}"""), ("cgroup_parent", """{"cgroup_parent":"m-group"}"""),
            ("gpus", """{"gpus":[{"driver":"nvidia","count":1}]}"""), ("deploy.resources.reservations.devices", """{"deploy":{"resources":{"reservations":{"devices":[{"capabilities":["gpu"]}]}}}}"""),
        };
        foreach (var (field, def) in cases)
        {
            var res = await api.Put("/admin/stacks/newapp/compose", Put(Cfg($$$$"""{"web":{{{{def}}}}}""")));
            Assert.Equal((field, 400, $"service web: {field} needs the allowPrivileged setting"), (field, res.Status, res.Error));
        }
        Assert.Equal(200, (await api.Put("/admin/stacks/newapp/compose", Put(Cfg("""{"web":{"ipc":"private","deploy":{"resources":{"limits":{"memory":"1g"}}}}}""")))).Status);
        h.Settings = h.Settings with { AllowPrivileged = true };
        foreach (var (_, def) in cases) Assert.Equal(200, (await api.Put("/admin/stacks/newapp/compose", Put(Cfg($$$$"""{"web":{{{{def}}}}}""")))).Status);
    }

    [Fact]
    public async Task Rule6_Build_TheContextAndAdditionalContextsUnderTheStackFolder_SshSecretsEntitlementsPrivilegedAndNetworkHostAreRefused()
    {
        var (h, api) = await Start();
        var own = Path.Combine(h.ComposeRoot, "newapp");
        Directory.CreateDirectory(Path.Combine(own, "app"));
        File.WriteAllText(Path.Combine(own, "Dockerfile"), "FROM x");
        File.WriteAllText(Path.Combine(own, "app", "Dockerfile"), "FROM x");
        string Json(string value) => JsonValue.Create(value)!.ToJsonString(Relaxed);
        string Build(string def) => Cfg($$$$"""{"web":{"build":{{{{def}}}}}}""");
        foreach (var ok in new[]
        {
            $$$$"""{"context":{{{{Json(own)}}}}}""", $$$$"""{"context":{{{{Json($"{own}/app")}}}}}""",
            $$$$"""{"context":{{{{Json(own)}}}},"additional_contexts":{"base":{{{{Json($"{own}/app")}}}},"img":"docker-image://alpine","other":"service:db"}}""",
            $$$$"""{"context":{{{{Json(own)}}}},"args":{"A":"1"},"target":"prod","cache_from":["alpine:3.20","type=registry,ref=example.com/cache"]}""",
        })
        {
            var res = await api.Put("/admin/stacks/newapp/compose", Put(Build(ok)));
            Assert.Equal((ok, 200, ""), (ok, res.Status, res.Body?["error"]?.ToString() ?? ""));
        }
        foreach (var bad in new[] { "/etc", $"{own}/missing", "https://example.com/repo.git", h.ComposeRoot })
        {
            var res = await api.Put("/admin/stacks/newapp/compose", Put(Build($$$$"""{"context":{{{{Json(bad)}}}}}""")));
            Assert.Equal((bad, 400, $"service web: build context {bad} is outside the stack folder"), (bad, res.Status, res.Error));
        }
        var extra = await api.Put("/admin/stacks/newapp/compose", Put(Build($$$$"""{"context":{{{{Json(own)}}}},"additional_contexts":{"x":"/etc"}}""")));
        Assert.Equal("service web: build context /etc is outside the stack folder", extra.Error);
        foreach (var (field, def) in new[] { ("ssh", "\"ssh\":[\"default\"]"), ("secrets", "\"secrets\":[\"s\"]"), ("entitlements", "\"entitlements\":[\"network.host\"]"), ("privileged", "\"privileged\":true"), ("network", "\"network\":\"host\"") })
        {
            var r = await api.Put("/admin/stacks/newapp/compose", Put(Build($$$$"""{"context":{{{{Json(own)}}}},{{{{def}}}}}""")));
            Assert.Equal((field, 400, $"service web: build.{field} is not allowed"), (field, r.Status, r.Error));
        }
        // allowPrivileged does not lift these
        h.Settings = h.Settings with { AllowPrivileged = true };
        Assert.Equal(400, (await api.Put("/admin/stacks/newapp/compose", Put(Build($$$$"""{"context":{{{{Json(own)}}}},"ssh":["default"]}""")))).Status);
    }

    [Fact]
    public async Task Rule10_VolumesFromContainerX_IsRefusedWhenXHasBindsOutsideTheAllowedFoldersOrPowersAllowPrivilegedGates()
    {
        var (h, api) = await Start(With(s => s with { AllowPrivileged = false, BindMounts = ["/srv/data"] }));
        string From(string x) => Cfg($$$$"""{"web":{"volumes_from":["container:{{{{x}}}}"]}}""");
        // toolbox has a bind mount and capabilities
        var res = await api.Put("/admin/stacks/newapp/compose", Put(From("toolbox")));
        Assert.Equal((400, "service web: volumes_from toolbox needs the allowPrivileged setting"), (res.Status, res.Error));
        // web (no powers; its bind is /srv/shop/...: outside)
        Assert.Equal(400, (await api.Put("/admin/stacks/newapp/compose", Put(From("web")))).Status);
        Assert.Equal(200, (await api.Put("/admin/stacks/newapp/compose", Put(From("db")))).Status);
        h.Settings = h.Settings with { AllowPrivileged = true };
        Assert.Equal(200, (await api.Put("/admin/stacks/newapp/compose", Put(From("toolbox")))).Status);
    }

    [Fact]
    public async Task Rule11_Replicas_EveryProjectServiceNUpToScaleOrDeployReplicas_100AtMost_IsCheckedAgainstHideAndProtect()
    {
        var (_, api) = await Start(With(s => s with { Protect = ["newapp-web-3", "newapp-api-100"] }));
        var res = await api.Put("/admin/stacks/newapp/compose", Put(Cfg("""{"web":{"scale":3}}""")));
        Assert.Equal((409, "service web: container newapp-web-3 would be hidden or protected"), (res.Status, res.Error));
        res = await api.Put("/admin/stacks/newapp/compose", Put(Cfg("""{"web":{"deploy":{"replicas":5}}}""")));
        Assert.Equal(409, res.Status);
        Assert.Equal(200, (await api.Put("/admin/stacks/newapp/compose", Put(Cfg("""{"web":{"scale":2}}""")))).Status);
        Assert.Equal(200, (await api.Put("/admin/stacks/newapp/compose", Put(Cfg("""{"web":{}}""")))).Status);
        res = await api.Put("/admin/stacks/newapp/compose", Put(Cfg("""{"api":{"scale":5000}}""")));
        Assert.Equal((409, "service api: container newapp-api-100 would be hidden or protected"), (res.Status, res.Error));
        // a container_name wins over the replica names
        Assert.Equal(200, (await api.Put("/admin/stacks/newapp/compose", Put(Cfg("""{"web":{"scale":3,"container_name":"single"}}""")))).Status);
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
        var (h, api) = await Start(With(s => s with { AllowPrivileged = false }));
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
        var (h, api) = await Start(With(s => s with { AllowPrivileged = false }));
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
        var failing = Cli("case \"$*\" in *json*) echo \"boom\" >&2; exit 3;; esac\nexit 0", "qd2");
        h.Settings = h.Settings with { ComposeCommand = failing };
        var fail = await api.Put("/admin/stacks/newapp/compose", Put("services: {}\n"));
        Assert.Equal(1, fail.Body!.AsObject().Count);
        Assert.Equal("boom", fail.Error);
    }

    // ---- the rules found in the third review ----

    private static string JsonOf(string value) => JsonValue.Create(value)!.ToJsonString(Relaxed);

    [Fact]
    public async Task Third1_UpRunsTheCheckedConfigFromAPrivate0600FileOutsideTheStackFolder_WithTheProjectDirectoryAndNoEnv_TheFileIsRemovedAfter()
    {
        var (h, api) = await Start();
        var dir = Path.Combine(h.ComposeRoot, "priv");
        Directory.CreateDirectory(dir);
        var checkedConfig = """{"name":"priv","services":{"web":{"image":"nginx"}}}""";
        File.WriteAllText(Path.Combine(dir, "compose.yaml"), $"services: {{}}\n# fake-config: {checkedConfig}\n");
        var res = await api.Post("/admin/stacks/priv/up", new { });
        Assert.Equal(202, res.Status);
        await h.Service.WaitOperationAsync(res["operation"]!["id"]!.ToString());
        var up = h.ComposeCalls().First(c => c.Has("up"));
        var file = up.Args.First(a => a.StartsWith("--file=", StringComparison.Ordinal))["--file=".Length..];
        Assert.Equal(["--project-name=priv", $"--project-directory={Path.Combine(h.ComposeRoot, "priv")}", "--env-file=/dev/null", "up", "-d", "--remove-orphans"], up.Own.Where(a => !a.StartsWith("--file=", StringComparison.Ordinal)).ToList());
        Assert.False(file.StartsWith(h.ComposeRoot, StringComparison.Ordinal));
        var log = File.ReadAllText(Path.Combine(h.ComposeRoot, ".compose-calls.log"));
        Assert.Contains("up-file-mode=-rw-------", log);
        // exactly what config printed (the fake prints the line), not the file on disk
        Assert.Contains($"up-file-content={checkedConfig}", log);
        Assert.False(File.Exists(file));
        Assert.False(Directory.Exists(Path.GetDirectoryName(file)));
    }

    [Fact]
    public async Task Third1_ARefusedOrFailedUp_LeavesNoPrivateFileBehind()
    {
        var (h, api) = await Start(With(s => s with { AllowPrivileged = false }));
        StackFile(h.ComposeRoot, "bad", content: Cfg("""{"web":{"privileged":true}}"""));
        StackFile(h.ComposeRoot, "fail-x", content: Cfg("""{"web":{}}"""));
        // a refused up never runs compose up at all
        Assert.Equal(400, (await api.Post("/admin/stacks/bad/up", new { })).Status);
        Assert.Empty(h.ComposeCalls().Where(c => c.Has("up")));
        var failing = await api.Post("/admin/stacks/fail-x/up", new { });
        Assert.Equal("failed", (await h.Service.WaitOperationAsync(failing["operation"]!["id"]!.ToString())).State);
        var file = h.ComposeCalls().First(c => c.Has("up")).Args.First(a => a.StartsWith("--file=", StringComparison.Ordinal))["--file=".Length..];
        Assert.False(Directory.Exists(Path.GetDirectoryName(file)));
    }

    [Fact]
    public async Task Third2_TopLevel_OnlyNameServicesNetworksVolumesSecretsAndConfigs_AndXExtensions_AnythingElseNeedsAllowPrivileged()
    {
        var (h, api) = await Start(With(s => s with { AllowPrivileged = false }));
        var res = await api.Put("/admin/stacks/newapp/compose", Put(Cfg("""{"web":{}}""", """{"include":[{"path":"x.yml"}]}""")));
        Assert.Equal((400, "include is not supported"), (res.Status, res.Error));
        res = await api.Put("/admin/stacks/newapp/compose", Put(Cfg("""{"web":{}}""", """{"models":{"m":{}}}""")));
        Assert.Equal("models is not supported", res.Error);
        Assert.Equal(200, (await api.Put("/admin/stacks/newapp/compose", Put(Cfg("""{"web":{}}""", """{"x-common":{"a":1}}""")))).Status);
        h.Settings = h.Settings with { AllowPrivileged = true };
        Assert.Equal(200, (await api.Put("/admin/stacks/newapp/compose", Put(Cfg("""{"web":{}}""", """{"models":{"m":{}}}""")))).Status);
    }

    [Fact]
    public async Task Third2_ServiceKeysOutsideTheListNeedAllowPrivileged_AlsoUnknownFutureKeys_NullValuesAreAbsent()
    {
        var (h, api) = await Start(With(s => s with { AllowPrivileged = false }));
        var keys = new (string Key, string Def)[]
        {
            ("use_api_socket", """{"use_api_socket":true}"""), ("provider", """{"provider":{"type":"x"}}"""), ("models", """{"models":{"m":{}}}"""), ("isolation", """{"isolation":"hyperv"}"""),
            ("credential_spec", """{"credential_spec":{"file":"x"}}"""), ("storage_opt", """{"storage_opt":{"size":"1G"}}"""), ("oom_kill_disable", """{"oom_kill_disable":true}"""), ("group_add", """{"group_add":["1"]}"""),
            ("uts", """{"uts":"private"}"""), ("userns_mode", """{"userns_mode":"x"}"""), ("future_key", """{"future_key":1}"""), ("privileged", """{"privileged":true}"""),
            ("post_start", """{"post_start":[{"command":"x","privileged":true}]}"""), ("pre_stop", """{"pre_stop":[{"command":"x","privileged":true}]}"""),
            ("deploy.endpoint_mode", """{"deploy":{"endpoint_mode":"dnsrr"}}"""), ("deploy.mode", """{"deploy":{"mode":"replicated-job"}}"""),
            ("deploy.resources.reservations.devices", """{"deploy":{"resources":{"reservations":{"devices":[{"capabilities":["gpu"]}]}}}}"""),
        };
        foreach (var (key, def) in keys)
        {
            var res = await api.Put("/admin/stacks/newapp/compose", Put(Cfg($$$$"""{"web":{{{{def}}}}}""")));
            Assert.Equal((key, 400, $"service web: {key} needs the allowPrivileged setting"), (key, res.Status, res.Error));
        }
        const string fine = """{"image":"nginx","command":null,"x-note":1,"post_start":[{"command":"x","privileged":false}],"deploy":{"mode":"global","replicas":2,"resources":{"limits":{"cpus":"1"},"reservations":{"memory":"1g"}},"restart_policy":{"condition":"any"}},"ipc":"shareable","healthcheck":{"test":["CMD","true"]}}""";
        Assert.Equal(200, (await api.Put("/admin/stacks/newapp/compose", Put(Cfg($$$$"""{"web":{{{{fine}}}}}""")))).Status);
        h.Settings = h.Settings with { AllowPrivileged = true };
        foreach (var (_, def) in keys.Take(12)) Assert.Equal(200, (await api.Put("/admin/stacks/newapp/compose", Put(Cfg($$$$"""{"web":{{{{def}}}}}""")))).Status);
    }

    [Fact]
    public async Task Third2_BuildKeys_TheAllowedOnesOnly_CacheFromAndCacheToOfARegistryTypeAreFine()
    {
        var (h, api) = await Start();
        var own = Path.Combine(h.ComposeRoot, "newapp");
        Directory.CreateDirectory(own);
        File.WriteAllText(Path.Combine(own, "Dockerfile"), "FROM x");
        string Build(string def) => Cfg($$$$"""{"web":{"build":{"context":{{{{JsonOf(own)}}}},{{{{def}}}}}}}""");
        foreach (var (key, field, def) in new[] { ("isolation", "isolation", "\"isolation\":\"x\""), ("ulimits", "ulimits", "\"ulimits\":{\"nofile\":1}"), ("cache_to_local", "cache_to", "\"cache_to\":[\"type=local,dest=/tmp/x\"]") })
        {
            var res = await api.Put("/admin/stacks/newapp/compose", Put(Build(def)));
            Assert.Equal((key, 400, $"service web: build.{field} is not allowed"), (key, res.Status, res.Error));
        }
        Assert.Equal("service web: build.cache_from is not allowed", (await api.Put("/admin/stacks/newapp/compose", Put(Build("\"cache_from\":[\"type=local,src=/x\"]")))).Error);
        Assert.Equal(200, (await api.Put("/admin/stacks/newapp/compose", Put(Build("""
            "cache_from":["alpine:3.20","type=registry,ref=r/x"],"cache_to":["type=registry,ref=r/x"],"dockerfile_inline":"FROM x","tags":["a:b"],"platforms":["linux/amd64"],"no_cache":true,"pull":true
            """)))).Status);
        h.Settings = h.Settings with { AllowPrivileged = true };
        Assert.Equal(400, (await api.Put("/admin/stacks/newapp/compose", Put(Build("\"isolation\":\"x\"")))).Status);
    }

    [Fact]
    public async Task Third2_TopLevelNetworks_DriverBridgeAndThePlainKeysAreFine_DriverOptsOrAnotherDriverNeedsAllowPrivileged()
    {
        var (h, api) = await Start(With(s => s with { AllowPrivileged = false }));
        string Nets(string def) => Cfg("""{"web":{}}""", $$$$"""{"networks":{"n":{{{{def}}}}}}""");
        Assert.Equal(200, (await api.Put("/admin/stacks/newapp/compose", Put(Nets("""{"driver":"bridge","internal":true,"attachable":true,"labels":{"a":"b"},"ipam":{"config":[{"subnet":"10.9.0.0/24","gateway":"10.9.0.1"}]}}""")))).Status);
        foreach (var def in new[] { """{"driver":"macvlan"}""", """{"driver_opts":{"parent":"eth0"}}""", """{"driver":"bridge","driver_opts":{"com.docker.network.bridge.name":"br9"}}""" })
        {
            var res = await api.Put("/admin/stacks/newapp/compose", Put(Nets(def)));
            Assert.Equal((400, "network n: driver options need the allowPrivileged setting"), (res.Status, res.Error));
        }
        foreach (var def in new[] { """{"ipam":{"driver":"custom"}}""", """{"ipam":{"config":[{"subnet":"10.9.0.0/24","aux_addresses":{"h":"10.9.0.9"}}]}}""" })
            Assert.Equal("network n: ipam needs the allowPrivileged setting", (await api.Put("/admin/stacks/newapp/compose", Put(Nets(def)))).Error);
        Assert.Equal("network n: x_unknown needs the allowPrivileged setting", (await api.Put("/admin/stacks/newapp/compose", Put(Nets("""{"x_unknown":true}""")))).Error);
        h.Settings = h.Settings with { AllowPrivileged = true };
        Assert.Equal(200, (await api.Put("/admin/stacks/newapp/compose", Put(Nets("""{"driver":"macvlan"}""")))).Status);
    }

    [Fact]
    public async Task Third3_EnvFileLabelFileAndBuildDockerfile_FromConfigNoEnvResolution_MustResolveUnderTheStackFolder()
    {
        var (h, api) = await Start();
        var own = Path.Combine(h.ComposeRoot, "newapp");
        Directory.CreateDirectory(Path.Combine(own, "app"));
        File.WriteAllText(Path.Combine(own, "app.env"), "A=1");
        File.WriteAllText(Path.Combine(own, "app", "Dockerfile"), "FROM x");
        File.WriteAllText(Path.Combine(h.ComposeRoot, "outside.env"), "S=1");
        // fine: inside, a relative dockerfile (joined to the context), an optional file that is missing
        var ok = $$$$"""{"web":{"env_file":[{"path":{{{{JsonOf($"{own}/app.env")}}}}},{"path":{{{{JsonOf($"{own}/gone.env")}}}},"required":false}],"label_file":[{{{{JsonOf($"{own}/app.env")}}}}],"build":{"context":{{{{JsonOf($"{own}/app")}}}},"dockerfile":"Dockerfile"}}}""";
        Assert.Equal(200, (await api.Put("/admin/stacks/newapp/compose", Put(Cfg(ok)))).Status);
        var outside = $"{h.ComposeRoot}/outside.env";
        var bad = new (string Key, string Def, string Path)[]
        {
            ("env_file", $$$$"""{"env_file":[{"path":{{{{JsonOf(outside)}}}}}]}""", outside),
            ("env_file", $$$$"""{"env_file":[{{{{JsonOf(outside)}}}}]}""", outside),
            ("env_file", $$$$"""{"env_file":[{"path":{{{{JsonOf($"{own}/missing.env")}}}}}]}""", $"{own}/missing.env"),
            ("label_file", $$$$"""{"label_file":[{{{{JsonOf(outside)}}}}]}""", outside),
            ("build.dockerfile", $$$$"""{"build":{"context":{{{{JsonOf($"{own}/app")}}}},"dockerfile":"../../outside.env"}}""", outside),
            ("build.dockerfile", $$$$"""{"build":{"context":{{{{JsonOf($"{own}/app")}}}},"dockerfile":"/etc/passwd"}}""", "/etc/passwd"),
        };
        foreach (var (key, def, path) in bad)
        {
            var res = await api.Put("/admin/stacks/newapp/compose", Put(Cfg($$$$"""{"web":{{{{def}}}}}""")));
            Assert.Equal((key, 400, $"service web: {key} {path} is outside the stack folder"), (key, res.Status, res.Error));
        }
        var calls = h.ComposeCalls().Where(c => c.Has("--no-env-resolution")).ToList();
        Assert.NotEmpty(calls);
        Assert.Equal(["config", "--format", "json", "--no-env-resolution"], calls[0].Args.TakeLast(4).ToList());
    }

    [Fact]
    public async Task Third3_AComposeOlderThan224Is409_NewerOnesPass()
    {
        var dir = Folder();
        var old = Path.Combine(dir, "old");
        File.WriteAllText(old, "#!/bin/sh\ncase \"$*\" in *version*) echo 2.23.3;; *json*) echo \"{}\";; esac\nexit 0\n");
        MakeExecutable(old);
        var (h, api) = await Start(With(s => s with { ComposeCommand = old }));
        var res = await api.Put("/admin/stacks/newapp/compose", Put("services: {}\n"));
        Assert.Equal((409, "compose 2.23.3 is too old (2.24 or newer)"), (res.Status, res.Error));
        Assert.False(Directory.Exists(Path.Combine(h.ComposeRoot, "newapp")));
        var recent = Path.Combine(dir, "recent");
        File.WriteAllText(recent, "#!/bin/sh\ncase \"$*\" in *version*) echo v2.24.0;; *json*) echo \"{}\";; esac\nexit 0\n");
        MakeExecutable(recent);
        h.Settings = h.Settings with { ComposeCommand = recent };
        await Task.Delay(5);
    }

    [Fact]
    public async Task Third4_NoBindOfAStackLiesInsideAReadWriteBindOfIt_TheSameSourceTwiceOrInsideAReadOnlyBindIsFine()
    {
        var (h, api) = await Start();
        var own = Path.Combine(h.ComposeRoot, "newapp");
        Directory.CreateDirectory(Path.Combine(own, "data", "sub"));
        Directory.CreateDirectory(Path.Combine(own, "other"));
        string Vol(string source, bool readOnly = false) => $$$$"""{"type":"bind","source":{{{{JsonOf(source)}}}},"target":"/m{{{{source.Length}}}}"{{{{(readOnly ? ",\"read_only\":true" : "")}}}}}""";
        string Stack(string[] web, string[]? db = null) => Cfg($$$$"""{"web":{"volumes":[{{{{string.Join(",", web)}}}}]},"db":{"volumes":[{{{{string.Join(",", db ?? [])}}}}]}}""");
        var res = await api.Put("/admin/stacks/newapp/compose", Put(Stack([Vol($"{own}/data")], [Vol($"{own}/data/sub")])));
        Assert.Equal((400, $"service db: bind mount {own}/data/sub lies inside the read-write bind {own}/data"), (res.Status, res.Error));
        // the same service too, and the order does not matter
        Assert.Equal(400, (await api.Put("/admin/stacks/newapp/compose", Put(Stack([Vol($"{own}/data/sub"), Vol($"{own}/data")])))).Status);
        Assert.Equal(200, (await api.Put("/admin/stacks/newapp/compose", Put(Stack([Vol($"{own}/data", true)], [Vol($"{own}/data/sub")])))).Status);
        Assert.Equal(200, (await api.Put("/admin/stacks/newapp/compose", Put(Stack([Vol($"{own}/data")], [Vol($"{own}/data"), Vol($"{own}/other")])))).Status);
    }

    [Fact]
    public async Task Third6_AComposeErrorInA400IsCutToItsFirstLine_300CharactersAtMost()
    {
        var script = Cli($"echo \"{new string('x', 500)}\" >&2\necho \"second line with a secret\" >&2\nexit 1");
        var (h, api) = await Start(With(s => s with { ComposeCommand = script }));
        var res = await api.Put("/admin/stacks/newapp/compose", Put("services: {}\n"));
        Assert.Equal(400, res.Status);
        Assert.Equal(new string('x', 300), res.Error);
        // the config --format json failure is cut the same way
        h.Settings = h.Settings with { ComposeCommand = Cli("case \"$*\" in *--quiet*) exit 0;; esac\necho \"first\" >&2\necho \"second\" >&2\nexit 1", "qd2") };
        Assert.Equal("first", (await api.Put("/admin/stacks/newapp/compose", Put("services: {}\n"))).Error);
    }

    // ---- the rules found in the fourth review ----

    private static string PrivateTmp(DockerHarness h) => Path.Combine(h.DataDir, "plugin-data", "docker", "tmp");

    private sealed class ListLogger(List<string> messages) : Microsoft.Extensions.Logging.ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => messages.Add(formatter(state, exception));
    }

    [Fact]
    public async Task Fourth1_LabelFileIsMergedIntoLabelsAndTheDockerfileReadIntoDockerfileInline_TheFileThatIsResolvedAndRunHasNeitherPath()
    {
        var (h, api) = await Start();
        var dir = Path.Combine(h.ComposeRoot, "inl");
        Directory.CreateDirectory(Path.Combine(dir, "app"));
        File.WriteAllText(Path.Combine(dir, "labels.env"), "# comment\nfile.label=from-file\nboth=file\n");
        File.WriteAllText(Path.Combine(dir, "app", "Dockerfile"), "FROM alpine\nRUN echo hi\n");
        var raw = new JsonObject
        {
            ["name"] = "inl",
            ["services"] = new JsonObject
            {
                ["web"] = new JsonObject
                {
                    ["image"] = "nginx", ["labels"] = new JsonObject { ["both"] = "explicit" }, ["label_file"] = new JsonArray($"{dir}/labels.env"),
                    ["build"] = new JsonObject { ["context"] = $"{dir}/app", ["dockerfile"] = "Dockerfile" },
                },
            },
        };
        File.WriteAllText(Path.Combine(dir, "compose.yaml"), $"services: {{}}\n# fake-config: {raw.ToJsonString(Relaxed)}\n");
        var res = await api.Post("/admin/stacks/inl/up", new { });
        Assert.Equal(202, res.Status);
        await h.Service.WaitOperationAsync(res["operation"]!["id"]!.ToString());
        var log = File.ReadAllText(Path.Combine(h.ComposeRoot, ".compose-calls.log"));
        var content = System.Text.RegularExpressions.Regex.Match(log, "up-file-content=(.*)").Groups[1].Value;
        var run = JsonNode.Parse(content)!;
        var web = run["services"]!["web"]!;
        J.Eq("""{"file.label":"from-file","both":"explicit"}""", web["labels"]);
        Assert.Null(web["label_file"]);
        J.Eq($$$"""{"context":{{{JsonOf($"{dir}/app")}}},"dockerfile_inline":"FROM alpine\nRUN echo hi\n"}""", web["build"]);
        // the checks ran on the resolved copy, not on the stack folder: one --no-env-resolution and one from the private file
        var configs = h.ComposeCalls().Where(c => c.Has("config")).ToList();
        Assert.Equal([true, false], configs.Select(c => c.Has("--no-env-resolution")).ToList());
        Assert.Matches(@"^--file=.*/plugin-data/docker/tmp/c-[^/]+/stack\.json$", configs[1].Args.First(a => a.StartsWith("--file=", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Fourth1_ADockerfileOver1MBOrOneThatIsNotAFile_Is400_AMissingDefaultDockerfileIsOutsideTheStackFolder()
    {
        var (h, api) = await Start();
        var own = Path.Combine(h.ComposeRoot, "newapp");
        Directory.CreateDirectory(Path.Combine(own, "app"));
        File.WriteAllText(Path.Combine(own, "app", "Dockerfile"), new string('x', 1024 * 1024 + 1));
        string Build(string def) => Cfg($$$$"""{"web":{"build":{{{{def}}}}}}""");
        var res = await api.Put("/admin/stacks/newapp/compose", Put(Build($$$$"""{"context":{{{{JsonOf($"{own}/app")}}}}}""")));
        Assert.Equal((400, $"service web: build.dockerfile {own}/app/Dockerfile is not a file of 1 MB or less"), (res.Status, res.Error));
        Directory.CreateDirectory(Path.Combine(own, "noimg"));
        res = await api.Put("/admin/stacks/newapp/compose", Put(Build($$$$"""{"context":{{{{JsonOf($"{own}/noimg")}}}}}""")));
        Assert.Equal((400, $"service web: build.dockerfile {own}/noimg/Dockerfile is outside the stack folder"), (res.Status, res.Error));
        // dockerfile_inline needs no file
        Assert.Equal(200, (await api.Put("/admin/stacks/newapp/compose", Put(Build($$$$"""{"context":{{{{JsonOf($"{own}/noimg")}}}},"dockerfile_inline":"FROM x"}""")))).Status);
        Assert.NotEmpty(h.ComposeCalls());
    }

    [Fact]
    public async Task Fourth2_ABuildContextAnAdditionalContextOrASecretConfigFileInsideAReadWriteBindOfTheStack_Is400()
    {
        var (h, api) = await Start();
        var own = Path.Combine(h.ComposeRoot, "newapp");
        Directory.CreateDirectory(Path.Combine(own, "data", "sub"));
        File.WriteAllText(Path.Combine(own, "data", "sub", "Dockerfile"), "FROM x");
        File.WriteAllText(Path.Combine(own, "data", "token.txt"), "x");
        string Files(string kind, string id, string file) => new JsonObject { [kind] = new JsonObject { [id] = new JsonObject { ["file"] = file } } }.ToJsonString(Relaxed);
        string Bind(bool readOnly = false) => $$$$"""{"type":"bind","source":{{{{JsonOf($"{own}/data")}}}},"target":"/d"{{{{(readOnly ? ",\"read_only\":true" : "")}}}}}""";
        var res = await api.Put("/admin/stacks/newapp/compose", Put(Cfg($$$$"""{"web":{"volumes":[{{{{Bind()}}}}],"build":{"context":{{{{JsonOf($"{own}/data/sub")}}}}}}}""")));
        Assert.Equal((400, $"service web: build context {own}/data/sub lies inside the read-write bind {own}/data"), (res.Status, res.Error));
        res = await api.Put("/admin/stacks/newapp/compose", Put(Cfg("{\"web\":{\"volumes\":[" + Bind() + "],\"build\":{\"context\":" + JsonOf(own) + ",\"dockerfile_inline\":\"FROM x\",\"additional_contexts\":{\"x\":" + JsonOf($"{own}/data/sub") + "}}}}")));
        Assert.Equal($"service web: build context {own}/data/sub lies inside the read-write bind {own}/data", res.Error);
        res = await api.Put("/admin/stacks/newapp/compose", Put(Cfg($$$$"""{"web":{"volumes":[{{{{Bind()}}}}]}}""", Files("secrets", "t", $"{own}/data/token.txt"))));
        Assert.Equal($"secret t: file {own}/data/token.txt lies inside the read-write bind {own}/data", res.Error);
        res = await api.Put("/admin/stacks/newapp/compose", Put(Cfg($$$$"""{"web":{"volumes":[{{{{Bind()}}}}]}}""", Files("configs", "c", $"{own}/data/token.txt"))));
        Assert.Equal($"config c: file {own}/data/token.txt lies inside the read-write bind {own}/data", res.Error);
        // a read-only bind, or no bind, is fine
        Assert.Equal(200, (await api.Put("/admin/stacks/newapp/compose", Put(Cfg($$$$"""{"web":{"volumes":[{{{{Bind(true)}}}}]}}""", Files("secrets", "t", $"{own}/data/token.txt"))))).Status);
        Assert.Equal(200, (await api.Put("/admin/stacks/newapp/compose", Put(Cfg($$$$"""{"web":{"build":{"context":{{{{JsonOf($"{own}/data/sub")}}}}}}}""")))).Status);
    }

    [Fact]
    public async Task Fourth3_LoggingDrivers_JsonFileLocalJournaldAndNoneAreFree_AnyOtherNeedsAllowPrivileged_InComposeAndInASpec()
    {
        var (h, api) = await Start(With(s => s with { AllowPrivileged = false }));
        foreach (var driver in new[] { "json-file", "local", "journald", "none" })
            Assert.Equal((driver, 200), (driver, (await api.Put("/admin/stacks/newapp/compose", Put(Cfg("{\"web\":{\"logging\":{\"driver\":\"" + driver + "\",\"options\":{\"max-size\":\"1m\"}}}}")))).Status));
        var res = await api.Put("/admin/stacks/newapp/compose", Put(Cfg("""{"web":{"logging":{"driver":"gelf"}}}""")));
        Assert.Equal((400, "service web: logging driver gelf needs the allowPrivileged setting"), (res.Status, res.Error));
        res = await api.Post("/admin/containers", new { spec = new { image = "nginx:1.27", logDriver = "syslog" } });
        Assert.Equal((400, "logDriver syslog needs the allowPrivileged setting"), (res.Status, res.Error));
        foreach (var driver in new[] { "json-file", "local", "journald", "none" })
            Assert.Equal((driver, 202), (driver, (await api.Post("/admin/containers", new { spec = new { image = "nginx:1.27", logDriver = driver, logOptions = new { a = "b" } } })).Status));
        h.Settings = h.Settings with { AllowPrivileged = true };
        Assert.Equal(202, (await api.Post("/admin/containers", new { spec = new { image = "nginx:1.27", logDriver = "syslog" } })).Status);
    }

    [Fact]
    public async Task Fourth3_ALogDriverTheContainerAlreadyHas_IsKeptOnAnEdit()
    {
        await using var c = await ContainersCtx.Start(With(s => s with { AllowPrivileged = true }));
        await c.Create(new { name = "logger", image = "nginx:1.27", logDriver = "syslog" });
        c.Settings(s => s with { AllowPrivileged = false });
        // the existing syslog driver is a power now (the edit rule), so only in-place edits stay free
        Assert.Equal("done", (await c.Edit("logger", s => s["memoryBytes"] = 67108864))["state"]!.ToString());
    }

    [Fact]
    public async Task Fourth4_AnnotationsRunOciAndIoContainerdNeedAllowPrivileged()
    {
        var (h, api) = await Start(With(s => s with { AllowPrivileged = false }));
        foreach (var key in new[] { "run.oci.keep_original_groups", "io.containerd.cri.runtime-handler" })
        {
            var res = await api.Put("/admin/stacks/newapp/compose", Put(Cfg($$$$"""{"web":{"annotations":{"{{{{key}}}}":"1"}}}""")));
            Assert.Equal((key, 400, $"service web: annotation {key} needs the allowPrivileged setting"), (key, res.Status, res.Error));
        }
        // the list form too
        Assert.Equal(400, (await api.Put("/admin/stacks/newapp/compose", Put(Cfg("""{"web":{"annotations":["run.oci.x=1"]}}""")))).Status);
        Assert.Equal(200, (await api.Put("/admin/stacks/newapp/compose", Put(Cfg("""{"web":{"annotations":{"com.example.note":"x"}}}""")))).Status);
        h.Settings = h.Settings with { AllowPrivileged = true };
        Assert.Equal(200, (await api.Put("/admin/stacks/newapp/compose", Put(Cfg("""{"web":{"annotations":{"run.oci.x":"1"}}}""")))).Status);
    }

    [Fact]
    public async Task Fourth5_AnExternalNetworkWhoseEngineDriverIsNotBridgeOrOverlayNeedsAllowPrivileged_ComposeAndSpecNetworks()
    {
        var (h, api) = await Start(With(s => s with { AllowPrivileged = false }));
        string Ext(string name) => Cfg("""{"web":{"networks":["front"]}}""", $$$$"""{"networks":{"front":{"name":"{{{{name}}}}","external":true}}}""");
        var res = await api.Put("/admin/stacks/newapp/compose", Put(Ext("lan")));
        Assert.Equal((400, "network lan: driver macvlan needs the allowPrivileged setting"), (res.Status, res.Error));
        foreach (var fine in new[] { "shop_default", "backnet", "not-created-yet" })
            Assert.Equal((fine, 200), (fine, (await api.Put("/admin/stacks/newapp/compose", Put(Ext(fine)))).Status));
        res = await api.Post("/admin/containers", new { spec = new { image = "nginx:1.27", networks = new[] { new { name = "lan" } } } });
        Assert.Equal((400, "network lan: driver macvlan needs the allowPrivileged setting"), (res.Status, res.Error));
        // by its id too, and a network mode naming it
        var id = "c4e8a1d2f3b4950617283a4b5c6d7e8f9a0b1c2d3e4f5061728394a5b6c7d8e9";
        Assert.Equal(400, (await api.Post("/admin/containers", new { spec = new { image = "nginx:1.27", networks = new[] { new { name = id } } } })).Status);
        Assert.Equal(400, (await api.Post("/admin/containers", new { spec = new { image = "nginx:1.27", networkMode = "lan" } })).Status);
        Assert.Equal(202, (await api.Post("/admin/containers", new { spec = new { image = "nginx:1.27", networks = new[] { new { name = "shop_default" } } } })).Status);
        h.Settings = h.Settings with { AllowPrivileged = true };
        Assert.Equal(202, (await api.Post("/admin/containers", new { spec = new { image = "nginx:1.27", networks = new[] { new { name = "lan" } } } })).Status);
        Assert.Equal(200, (await api.Put("/admin/stacks/newapp/compose", Put(Ext("lan")))).Status);
    }

    [Fact]
    public async Task Fourth6_ThePrivateFilesLiveUnderDataDirPluginDataDockerTmp0700_OneFolderPerCheckOrUp_RemovedAfter()
    {
        var (h, api) = await Start();
        var root = PrivateTmp(h);
        Assert.Equal(200, (await api.Put("/admin/stacks/newapp/compose", Put(Cfg("""{"web":{"image":"nginx"}}""")))).Status);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(root));
        Assert.Empty(Directory.GetFileSystemEntries(root));
        Directory.CreateDirectory(Path.Combine(h.ComposeRoot, "p6"));
        File.WriteAllText(Path.Combine(h.ComposeRoot, "p6", "compose.yaml"), Cfg("""{"web":{}}"""));
        var res = await api.Post("/admin/stacks/p6/up", new { });
        Assert.Equal(202, res.Status);
        await h.Service.WaitOperationAsync(res["operation"]!["id"]!.ToString());
        Assert.Empty(Directory.GetFileSystemEntries(root));
        var up = h.ComposeCalls().First(c => c.Has("up"));
        Assert.StartsWith($"--file={root}/c-", up.Args.First(a => a.StartsWith("--file=", StringComparison.Ordinal)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Fourth6_ABindMountsEntryThatCoversTheServerDataFolder_IsIgnoredAndLogged_TheOthersStay()
    {
        var warnings = new List<string>();
        var (h, api) = await Start(With(s => s with { BindMounts = ["/", "/data"] }));
        // the harness server data folder is under the temp folder: '/' covers it, '/data' does not
        var service = new DockerService(h.Service.Options, h.Services, new ListLogger(warnings));
        Assert.Equal(["/data"], service.BindMounts());
        Assert.Equal(["docker: the bindMounts entry / covers the server's data folder and is ignored"], warnings);
        service.BindMounts();
        Assert.Single(warnings);
        var res = await api.Post("/admin/containers", new { spec = new { image = "nginx:1.27", mounts = new[] { new { type = "bind", source = h.DataDir, destination = "/x" } } } });
        Assert.Equal((400, $"bind mount {h.DataDir} is outside the allowed folders"), (res.Status, res.Error));
        res = await api.Post("/admin/containers", new { spec = new { image = "nginx:1.27", mounts = new[] { new { type = "bind", source = "/data/x", destination = "/x" } } } });
        Assert.Equal(202, res.Status);
        J.Eq("""["/data"]""", (await api.Get("/compose"))["bindMounts"]);
    }

    private async Task<JsonNode> UpRun(DockerHarness h, DockerApi api, string stack)
    {
        var res = await api.Post($"/admin/stacks/{stack}/up", new { });
        Assert.Equal(202, res.Status);
        await h.Service.WaitOperationAsync(res["operation"]!["id"]!.ToString());
        var log = File.ReadAllText(Path.Combine(h.ComposeRoot, ".compose-calls.log"));
        return JsonNode.Parse(System.Text.RegularExpressions.Regex.Match(log, "up-file-content=(.*)").Groups[1].Value)!;
    }

    [Fact]
    public async Task Fifth1_TextPutIntoDockerfileInlineAndLabelsKeepsEveryDollarLiteral_EachIsDoubled()
    {
        var (h, api) = await Start();
        var dir = Path.Combine(h.ComposeRoot, "lit");
        Directory.CreateDirectory(Path.Combine(dir, "app"));
        File.WriteAllText(Path.Combine(dir, "app", "Dockerfile"), "ARG V=3\nFROM alpine:${V}\nRUN echo $HOME\n");
        File.WriteAllText(Path.Combine(dir, "labels.env"), "home=${HOME}\nprice=$5\n");
        var raw = new JsonObject
        {
            ["name"] = "lit",
            ["services"] = new JsonObject
            {
                ["web"] = new JsonObject
                {
                    ["image"] = "nginx", ["labels"] = new JsonObject { ["explicit"] = "$$kept" }, ["label_file"] = new JsonArray($"{dir}/labels.env"),
                    ["build"] = new JsonObject { ["context"] = $"{dir}/app", ["dockerfile"] = "Dockerfile" },
                },
            },
        };
        File.WriteAllText(Path.Combine(dir, "compose.yaml"), $"services: {{}}\n# fake-config: {raw.ToJsonString(Relaxed)}\n");
        var web = (await UpRun(h, api, "lit"))["services"]!["web"]!;
        Assert.Equal("ARG V=3\nFROM alpine:$${V}\nRUN echo $$HOME\n", web["build"]!["dockerfile_inline"]!.ToString());
        // the explicit label is what compose printed (already escaped); the file's values are doubled
        J.Eq("""{"home":"$${HOME}","price":"$$5","explicit":"$$kept"}""", web["labels"]);
    }

    [Fact]
    public async Task Fifth2_FilesAreReadSafely_AFinalSymlinkALinkOutOfTheStackFolderADirectoryAndAFileOver1MBAreRefused()
    {
        var (h, api) = await Start();
        var own = Path.Combine(h.ComposeRoot, "newapp");
        Directory.CreateDirectory(Path.Combine(own, "app"));
        File.WriteAllText(Path.Combine(own, "real.env"), "A=1");
        File.WriteAllText(Path.Combine(h.ComposeRoot, "secret.env"), "S=1");
        File.CreateSymbolicLink(Path.Combine(own, "inside-link.env"), Path.Combine(own, "real.env"));
        File.CreateSymbolicLink(Path.Combine(own, "out-link.env"), Path.Combine(h.ComposeRoot, "secret.env"));
        Directory.CreateDirectory(Path.Combine(own, "dir.env"));
        File.WriteAllText(Path.Combine(own, "big.env"), new string('x', 1024 * 1024 + 1));
        string At(string def) => Cfg("{\"web\":" + def + "}");
        string EnvFile(string file) => At("{\"env_file\":[{\"path\":" + JsonOf($"{own}/{file}") + "}]}");
        foreach (var link in new[] { "inside-link.env", "out-link.env" })
        {
            var res = await api.Put("/admin/stacks/newapp/compose", Put(EnvFile(link)));
            Assert.Equal((link, 400, $"service web: env_file {own}/{link} is outside the stack folder"), (link, res.Status, res.Error));
        }
        // a Dockerfile that is a link
        File.WriteAllText(Path.Combine(own, "app", "Real"), "FROM x");
        File.CreateSymbolicLink(Path.Combine(own, "app", "Dockerfile"), Path.Combine(own, "app", "Real"));
        var r = await api.Put("/admin/stacks/newapp/compose", Put(At("{\"build\":{\"context\":" + JsonOf($"{own}/app") + "}}")));
        Assert.Equal((400, $"service web: build.dockerfile {own}/app/Dockerfile is outside the stack folder"), (r.Status, r.Error));
        r = await api.Put("/admin/stacks/newapp/compose", Put(EnvFile("dir.env")));
        Assert.Equal($"service web: env_file {own}/dir.env is not a file of 1 MB or less", r.Error);
        r = await api.Put("/admin/stacks/newapp/compose", Put(EnvFile("big.env")));
        Assert.Equal($"service web: env_file {own}/big.env is not a file of 1 MB or less", r.Error);
        Assert.Equal(200, (await api.Put("/admin/stacks/newapp/compose", Put(EnvFile("real.env")))).Status);
    }

    [Fact]
    public async Task Fifth3_EnvFilesAreCopiedIntoThePrivateFolderAndEnvFilePointsAtTheCopies_TheSecondConfigReadsNothingFromTheStackFolder()
    {
        var (h, api) = await Start();
        var dir = Path.Combine(h.ComposeRoot, "envs");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "a.env"), "A=1\n");
        File.WriteAllText(Path.Combine(dir, "b.env"), "B=2\n");
        var raw = new JsonObject
        {
            ["name"] = "envs",
            ["services"] = new JsonObject
            {
                ["web"] = new JsonObject
                {
                    ["image"] = "nginx",
                    ["env_file"] = new JsonArray(new JsonObject { ["path"] = $"{dir}/a.env" }, new JsonObject { ["path"] = $"{dir}/b.env", ["required"] = true }, new JsonObject { ["path"] = $"{dir}/gone.env", ["required"] = false }),
                },
            },
        };
        File.WriteAllText(Path.Combine(dir, "compose.yaml"), $"services: {{}}\n# fake-config: {raw.ToJsonString(Relaxed)}\n");
        var run = await UpRun(h, api, "envs");
        // the fake renders the private copy as it is: the entries point into the private folder, the missing optional one is gone
        var env = run["services"]!["web"]!["env_file"]!.AsArray();
        Assert.Equal(2, env.Count);
        foreach (var e in env)
        {
            var path = e!["path"]!.ToString();
            Assert.StartsWith($"{PrivateTmp(h)}/c-", path, StringComparison.Ordinal);
            Assert.DoesNotContain(dir, path);
        }
        Assert.True(env[1]!["required"]!.GetValue<bool>());
        // the copies are gone afterwards
        Assert.Empty(Directory.GetFileSystemEntries(PrivateTmp(h)));
    }

    [Fact]
    public async Task Fifth4_WithoutADataFolderThePrivateFilesGoToAFresh0700FolderStraightUnderTheSystemTemporaryFolder()
    {
        var (h, api) = await Start();
        // the plugin has no data folder (library use)
        h.Service.Options.DataDir = null;
        var dir = Path.Combine(h.ComposeRoot, "nodata");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "compose.yaml"), Cfg("""{"web":{}}"""));
        var res = await api.Post("/admin/stacks/nodata/up", new { });
        Assert.Equal(202, res.Status);
        await h.Service.WaitOperationAsync(res["operation"]!["id"]!.ToString());
        var file = h.ComposeCalls().First(c => c.Has("up")).Args.First(a => a.StartsWith("--file=", StringComparison.Ordinal))["--file=".Length..];
        var folder = Path.GetDirectoryName(file)!;
        Assert.Matches(@"/qd-docker-[^/]+$", folder);
        Assert.Equal(Path.GetFullPath(Path.GetTempPath()).TrimEnd('/'), Path.GetDirectoryName(folder)!.TrimEnd('/'));
        Assert.False(Directory.Exists(folder));
    }
}
