using Qodalis.Cli.Plugin.Docker;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Qodalis.Cli.Tests.Docker;

/// <summary>
/// Creating containers (section 13 of the contract) through the REST routes and the fake engine: the spec read, create
/// and the rules of the settings and the names (the first half of Node's <c>docker-containers.test.ts</c>).
/// </summary>
public sealed class DockerContainersApiTests
{
    private const string Digest = "09dc7ce4181304e69bba51165964198bba43fdb169e4373652b888357db7eba7";

    private static DockerHarnessOptions With(Func<DockerSettings, DockerSettings> settings) => new() { Settings = settings };

    private static string Query(FakeEngine.RecordedRequest r) => string.Join(",", r.Query.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}={p.Value}"));

    // ---------------------------------------------------------------------------------------------------------------
    // the spec of a container

    [Fact]
    public async Task Spec_LeavesOutWhatTheImageOrTheEngineSets_MasksSecrets_AndTheAnonymousVolumeKeepsItsName()
    {
        await using var c = await ContainersCtx.Start();
        var res = await c.Get("/admin/containers/toolbox/spec");
        Assert.Equal(200, res.Status);
        Assert.Equal(("local", true), (res["host"]!.ToString(), res["editable"]!.GetValue<bool>()));
        Assert.Null(res["stack"]);
        var spec = res["spec"]!.AsObject();
        // PATH comes from the image, Cmd [/bin/sh] of the image is replaced by `infinity`, the hostname is the id
        Assert.Equal(["API_KEY=••••••", "LOG_LEVEL=debug"], CJ.Strings(spec["env"]));
        Assert.False(spec.ContainsKey("hostname"));
        Assert.False(spec.ContainsKey("networkMode"));
        Assert.False(spec.ContainsKey("memorySwapBytes")); // twice the memory: the engine's
        Assert.Equal(["sleep"], CJ.Strings(spec["entrypoint"]));
        var mounts = spec["mounts"]!.AsArray().Select(m => $"{m!["type"]}|{m["source"]}|{m["destination"]}|{(m["readOnly"]?.GetValue<bool>() ?? false)}").ToList();
        Assert.Equal([$"volume|{Digest}|/cache|False", "volume|tools_data|/data|False", "tmpfs||/scratch|False", "bind|/srv/tools|/srv/tools|True"], mounts);
        Assert.Equal(0.5, spec["cpus"]!.GetValue<double>());
        Assert.DoesNotContain("very-secret", spec.ToJsonString());
    }

    [Fact]
    public async Task Spec_AProtectedContainerOrOneOfAStackIsNotEditable_WithTheReason_AHiddenOneIs404()
    {
        await using var c = await ContainersCtx.Start(With(s => s with { Protect = ["postgres*"], Hide = ["internal-*"] }));
        var protectedOne = await c.Get("/admin/containers/postgres-prod/spec");
        CJ.AssertHas(protectedOne.Body, """{"editable":false,"reason":"container postgres-prod is protected","stack":null}""");
        var stacked = await c.Get("/admin/containers/web/spec");
        CJ.AssertHas(stacked.Body, """{"editable":false,"reason":"container web belongs to stack shop; change the stack's compose file","stack":"shop"}""");
        Assert.Equal(404, (await c.Get("/admin/containers/internal-agent/spec")).Status);
        Assert.Equal(404, (await c.Get("/admin/containers/nope/spec")).Status);
        // the compose labels are not part of the spec: they cannot be set
        var labels = stacked["spec"]?["labels"];
        Assert.True(labels == null || labels.AsObject().Count == 0);
    }

    [Fact]
    public async Task Spec_AContainerCreatedFromASpecReadsBackAsThatSpec_AndApplyingASpecReadChangesNothing()
    {
        await using var c = await ContainersCtx.Start(With(s => s with { BindMounts = ["/srv"], AllowPrivileged = true }));
        var wanted = CJ.Obj("""
            {"name":"roundtrip","image":"nginx:1.27","command":["nginx","-g","daemon off;","-q"],"workdir":"/work","user":"nobody","env":["MODE=test","DB_PASSWORD=s3cret"],"labels":{"team":"web"},"tty":true,
             "ports":[{"private":80,"public":8081,"ip":"127.0.0.1"},{"private":53,"type":"udp"}],
             "mounts":[{"type":"volume","source":"rt_data","destination":"/data"},{"type":"bind","source":"/srv/x","destination":"/x","readOnly":true},{"type":"tmpfs","destination":"/t","tmpfsSizeBytes":2097152}],
             "networks":[{"name":"shop_default","aliases":["rt"]},{"name":"backnet"}],"dns":["1.1.1.1"],"restartPolicy":"on-failure","maxRetries":2,"memoryBytes":67108864,"cpus":2,"pidsLimit":20,"ulimits":[{"name":"nofile","soft":1,"hard":2}],
             "healthcheck":{"test":["CMD-SHELL","true"],"intervalSeconds":10,"retries":2},"stopSignal":"SIGINT","stopTimeoutSeconds":5,"init":true,"logDriver":"local","logOptions":{"max-size":"1m"},"capAdd":["NET_ADMIN"],"privileged":true}
            """);
        var op = await c.Create(wanted);
        Assert.True(op["state"]!.ToString() == "done", op["error"]?.ToString());
        var spec = await c.SpecOf("roundtrip");
        Assert.Equal(["MODE=test", "DB_PASSWORD=••••••"], CJ.Strings(spec["env"]));
        // the spec read back is the spec sent (compared as canonical specs: the order of the ports is the engine's), secret aside
        var withSecret = (JsonObject)wanted.DeepClone();
        var readBack = (JsonObject)spec.DeepClone();
        readBack["env"] = JsonNode.Parse("""["MODE=test","DB_PASSWORD=s3cret"]""");
        Assert.Empty(DockerContainers.ChangedFields(DockerContainers.Validate(withSecret), DockerContainers.Validate(readBack)));
        // sending the spec read back unchanged (the secret still masked) changes nothing: an in-place no-op, no engine change
        var from = c.Mark;
        var same = await c.Edit("roundtrip", _ => { });
        CJ.AssertHas(same, """{"state":"done","message":"updated in place"}""");
        Assert.Empty(c.Changes(from));
    }

    // ---------------------------------------------------------------------------------------------------------------
    // create

    [Fact]
    public async Task Create_CreatesAndStarts_TheImageIsLookedUp_TheContainerCreatedWithItsNameAndBody_ThenStarted()
    {
        await using var c = await ContainersCtx.Start();
        var from = c.Mark;
        var op = await c.Create(new { name = "demo", image = "nginx:1.27", ports = new[] { new { @private = 80, @public = 8081 } }, env = new[] { "MODE=test" } });
        CJ.AssertHas(op, """{"kind":"container-create","title":"Create demo","state":"done","message":"created demo","host":"local"}""");
        CJ.AssertHas(op["result"]!["container"], """{"name":"demo","state":"running","image":"nginx:1.27","ports":[{"ip":"0.0.0.0","private":80,"public":8081,"type":"tcp"}]}""");
        var seen = c.Engine.Requests.Skip(from).ToList();
        Assert.Contains("/images/nginx:1.27/json", seen.Select(r => CJ.Dec(r.Path)));
        var created = seen.Single(r => r.Path == "/containers/create");
        Assert.Equal("name=demo", Query(created));
        J.Eq("""{"Image":"nginx:1.27","Env":["MODE=test"],"AttachStdin":false,"ExposedPorts":{"80/tcp":{}},"HostConfig":{"PortBindings":{"80/tcp":[{"HostIp":"","HostPort":"8081"}]}}}""", created.Body);
        var id = op["result"]!["container"]!["id"]!.ToString();
        Assert.Equal(["POST /containers/create?name=demo", $"POST /containers/{id}/start"], c.Changes(from));
    }

    [Fact]
    public async Task Create_StartFalseLeavesItCreated_AnUnnamedContainerGetsTheEngineName()
    {
        await using var c = await ContainersCtx.Start();
        var op = await c.Create(new { image = "alpine:3.20", command = new[] { "sleep", "30" } }, new { start = false });
        CJ.AssertHas(op["result"]!["container"], """{"name":"fake_1","state":"created"}""");
        var created = c.Engine.Calls("POST", "/containers/create")[0];
        Assert.Equal("", Query(created));
        Assert.Equal(["sleep", "30"], CJ.Strings(created.Body!["Cmd"]));
        Assert.Empty(c.Engine.Calls("POST", "/containers/").Where(r => r.Path.EndsWith("/start", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Create_Pull_MissingPullsOnlyWhenTheHostLacksTheImage_AlwaysPulls_NeverFailsWithoutIt()
    {
        await using var a = await ContainersCtx.Start();
        var op = await a.Create(new { name = "p1", image = "nginx:1.27" });
        Assert.Equal("done", op["state"]!.ToString());
        Assert.Empty(a.Engine.Calls("POST", "/images/create"));
        op = await a.Create(new { name = "p2", image = "nginx:1.26" });
        Assert.True(op["state"]!.ToString() == "done", op["error"]?.ToString());
        Assert.Equal(["fromImage=nginx,tag=1.26"], a.Engine.Calls("POST", "/images/create").Select(Query).ToList());
        // the pulled image is there now
        await using var b = await ContainersCtx.Start();
        op = await b.Create(new { name = "p3", image = "nginx:1.27" }, new { pull = "always" });
        Assert.Equal("done", op["state"]!.ToString());
        Assert.Single(b.Engine.Calls("POST", "/images/create"));
        op = await b.Create(new { name = "p4", image = "nginx:1.25" }, new { pull = "never" });
        CJ.AssertHas(op, """{"state":"failed","error":"image nginx:1.25 is not on host local"}""");
        Assert.Single(b.Engine.Calls("POST", "/containers/create"));
    }

    [Fact]
    public async Task Create_APullReportsItsProgressAndTheStepOnTheOperation_AndTheEvents()
    {
        await using var c = await ContainersCtx.Start();
        c.Engine.HoldPulls();
        var res = await c.Post("/admin/containers", new { spec = new { name = "slow", image = "nginx:1.26" } });
        Assert.Equal(202, res.Status);
        var id = res["operation"]!["id"]!.ToString();
        await DockerApi.UntilAsync(async () => (await c.Get($"/operations/{id}"))["operation"]!["progress"] != null);
        var running = (await c.Get($"/operations/{id}"))["operation"]!;
        Assert.Equal("running", running["state"]!.ToString());
        Assert.Matches(new Regex("^pulling nginx:1.26|Downloading|Pulling"), running["message"]!.ToString());
        Assert.True(running["progress"]!["total"]!.GetValue<double>() > 0);
        c.Engine.ReleasePulls();
        var done = await c.Wait(id);
        CJ.AssertHas(done, """{"state":"done","message":"created slow","progress":null}""");
        Assert.True(c.H.Events.Count(e => e.Type == "docker:operation") > 1);
    }

    [Fact]
    public async Task Create_AFailedPullFailsTheOperationWithTheEngineMessage_NothingIsCreated()
    {
        await using var c = await ContainersCtx.Start();
        var op = await c.Create(new { image = "nothing/here:1" });
        Assert.Equal("failed", op["state"]!.ToString());
        Assert.Contains("pull access denied", op["error"]!.ToString());
        Assert.Empty(c.Engine.Calls("POST", "/containers/create"));
    }

    [Fact]
    public async Task Create_AFailedStartLeavesTheCreatedContainer_TheOperationFailsWithTheEngineMessageAndCarriesTheResult()
    {
        await using var c = await ContainersCtx.Start(new DockerHarnessOptions { Engine = new FakeEngine.Options { FailCreatedStart = true } });
        var op = await c.Create(new { name = "boom", image = "nginx:1.27" });
        Assert.Equal("failed", op["state"]!.ToString());
        Assert.Contains("port is already allocated", op["error"]!.ToString());
        CJ.AssertHas(op["result"]!["container"], """{"name":"boom","state":"created"}""");
        Assert.Empty(c.Engine.Calls("DELETE", "/containers/"));
    }

    [Fact]
    public async Task Create_TheOtherNetworksAreConnectedBeforeTheStart_TheFirstOneIsUsedAtCreate()
    {
        await using var c = await ContainersCtx.Start();
        var from = c.Mark;
        var op = await c.Create(CJ.Obj("""{"name":"nets","image":"nginx:1.27","networks":[{"name":"shop_default","aliases":["app"]},{"name":"backnet","ipv4Address":"10.9.0.4"}]}"""));
        Assert.True(op["state"]!.ToString() == "done", op["error"]?.ToString());
        var id = op["result"]!["container"]!["id"]!.ToString();
        var created = c.Engine.Calls("POST", "/containers/create")[0];
        Assert.Equal("shop_default", created.Body!["HostConfig"]!["NetworkMode"]!.ToString());
        J.Eq("""{"EndpointsConfig":{"shop_default":{"Aliases":["app"]}}}""", created.Body["NetworkingConfig"]);
        Assert.Equal(["POST /containers/create?name=nets", "POST /networks/backnet/connect", $"POST /containers/{id}/start"], c.Changes(from));
        J.Eq("""{"Container":"ID","EndpointConfig":{"IPAMConfig":{"IPv4Address":"10.9.0.4"}}}""".Replace("ID", id), c.Engine.Calls("POST", "/networks/backnet/connect")[0].Body);
    }

    [Fact]
    public async Task Create_ANetworkThatCannotBeConnectedRemovesTheContainerAgainAndFails()
    {
        await using var c = await ContainersCtx.Start(new DockerHarnessOptions { Engine = new FakeEngine.Options { FailRequests = [new FakeEngine.FailRequest { Method = "POST", Path = new Regex(@"/networks/backnet/connect"), Message = "endpoint is not available" }] } });
        var op = await c.Create(CJ.Obj("""{"name":"nets","image":"nginx:1.27","networks":[{"name":"shop_default"},{"name":"backnet"}]}"""));
        CJ.AssertHas(op, """{"state":"failed","error":"endpoint is not available"}""");
        Assert.Null(op["result"]);
        Assert.Equal(["force=1,v=0"], c.Engine.Calls("DELETE", "/containers/").Select(Query).ToList());
    }

    [Fact]
    public async Task Create_Is202WithTheOperation_ListedByOperations_TheBodyMustBeAnObjectWithASpec()
    {
        await using var c = await ContainersCtx.Start();
        var res = await c.Post("/admin/containers", new { spec = new { image = "nginx:1.27", name = "listed" } });
        Assert.Equal(202, res.Status);
        CJ.AssertHas(res["operation"], """{"kind":"container-create","state":"running"}""");
        var id = res["operation"]!["id"]!.ToString();
        await DockerApi.UntilAsync(async () => (await c.Get($"/operations/{id}"))["operation"]!["state"]!.ToString() != "running");
        Assert.Equal([id], (await c.Get("/operations"))["operations"]!.AsArray().Select(o => o!["id"]!.ToString()).ToList());
        J.Eq("""{"error":"spec must be an object"}""", (await c.Post("/admin/containers", new { start = true })).Body);
        J.Eq("""{"error":"start must be true or false"}""", (await c.Post("/admin/containers", new { spec = new { image = "a" }, start = "yes" })).Body);
        J.Eq("""{"error":"pull must be missing, always or never"}""", (await c.Post("/admin/containers", new { spec = new { image = "a" }, pull = "sometimes" })).Body);
        Assert.NotEmpty((await c.Post("/admin/containers", Array.Empty<object>())).Error);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // the rules of the settings and the names

    [Fact]
    public async Task Rules_BindMounts_EmptyRefusesBindMounts_OutsideTheListIsRefused_UnderItNormalizedIsAllowed()
    {
        await using var a = await ContainersCtx.Start();
        static object Bind(string source) => new { image = "nginx:1.27", mounts = new[] { new { type = "bind", source, destination = "/x" } } };
        var refused = await a.Post("/admin/containers", new { spec = Bind("/srv/data") });
        Assert.Equal(400, refused.Status);
        J.Eq("""{"error":"bind mounts are not allowed (see the bindMounts setting)"}""", refused.Body);
        await using var b = await ContainersCtx.Start(With(s => s with { BindMounts = ["/srv", "/data/shared/"] }));
        var etc = await b.Post("/admin/containers", new { spec = Bind("/etc") });
        Assert.Equal(400, etc.Status);
        J.Eq("""{"error":"bind mount /etc is outside the allowed folders"}""", etc.Body);
        var climbing = await b.Post("/admin/containers", new { spec = Bind("/srv/../etc") });
        Assert.Equal(400, climbing.Status);
        Assert.Contains("outside the allowed folders", climbing.Error);
        var prefix = await b.Post("/admin/containers", new { spec = Bind("/srvx") });
        Assert.Equal(400, prefix.Status);
        Assert.Contains("outside", prefix.Error);
        var root = await b.Post("/admin/containers", new { spec = Bind("/..") });
        Assert.Equal(400, root.Status);
        Assert.Contains("outside", root.Error);
        foreach (var source in new[] { "/srv", "/srv/a/../b", "/data/shared/x//y/" })
        {
            var op = await b.Create(Bind(source), new { start = false });
            Assert.True(op["state"]!.ToString() == "done", source);
        }
        // what the engine received is the normalized source
        Assert.Equal(["/srv", "/srv/b", "/data/shared/x/y"], b.Engine.Calls("POST", "/containers/create").Select(r => r.Body!["HostConfig"]!["Mounts"]![0]!["Source"]!.ToString()).ToList());
        // tmpfs and volumes never need the setting
        await using var c = await ContainersCtx.Start();
        var plain = await c.Create(CJ.Obj("""{"image":"nginx:1.27","mounts":[{"type":"tmpfs","destination":"/t"},{"type":"volume","source":"v","destination":"/v"}]}"""), new { start = false });
        Assert.Equal("done", plain["state"]!.ToString());
    }

    [Fact]
    public async Task Rules_AllowPrivileged_EveryFieldOfTheListIsRefusedWithItsOwnName_AllowedWithTheSetting()
    {
        await using var a = await ContainersCtx.Start(With(s => s with { AllowPrivileged = false }));
        var refused = new (string Field, string Extra)[]
        {
            ("privileged", """{"privileged":true}"""), ("capAdd", """{"capAdd":["NET_ADMIN"]}"""), ("devices", """{"devices":[{"host":"/dev/fuse"}]}"""), ("securityOpt", """{"securityOpt":["seccomp=unconfined"]}"""),
            ("networkMode", """{"networkMode":"host"}"""), ("pidMode", """{"pidMode":"host"}"""), ("ipcMode", """{"ipcMode":"host"}"""), ("usernsMode", """{"usernsMode":"host"}"""), ("cgroupnsMode", """{"cgroupnsMode":"host"}"""),
        };
        JsonObject SpecWith(string extra)
        {
            var spec = CJ.Obj("""{"image":"nginx:1.27"}""");
            foreach (var (key, value) in CJ.Obj(extra)) spec[key] = value!.DeepClone();
            return spec;
        }
        foreach (var (field, extra) in refused)
        {
            var res = await a.Post("/admin/containers", new { spec = SpecWith(extra) });
            Assert.True(J.Same(JsonNode.Parse($$"""{"error":"{{field}} needs the allowPrivileged setting"}"""), res.Body), $"{field}: {res.Body?.ToJsonString()}");
        }
        // values that do not give power are fine
        var fine = await a.Create(CJ.Obj("""{"image":"nginx:1.27","privileged":false,"capDrop":["ALL"],"pidMode":"container:web","ipcMode":"private","networkMode":"bridge"}"""), new { start = false });
        Assert.Equal("done", fine["state"]!.ToString());
        await using var b = await ContainersCtx.Start(With(s => s with { AllowPrivileged = true }));
        foreach (var (field, extra) in refused)
        {
            var op = await b.Create(SpecWith(extra), new { start = false });
            Assert.Equal((field, "done", (string?)null), (field, op["state"]!.ToString(), op["error"]?.ToString()));
        }
    }

    [Fact]
    public async Task Rules_ANameThatAHideOrProtectPatternWouldMatch_OrLabelsALabelPatternWouldMatch_Is409AndNothingIsCreated()
    {
        await using var a = await ContainersCtx.Start(With(s => s with { Hide = ["internal-*"], Protect = ["postgres*", "label:keep=yes"] }));
        foreach (var spec in new object[]
        {
            new { name = "internal-x", image = "a" }, new { name = "postgres-2", image = "a" }, new { name = "ok", image = "a", labels = new { keep = "yes" } },
        })
        {
            var name = JsonSerializer.SerializeToNode(spec)!["name"]!.ToString();
            var res = await a.Post("/admin/containers", new { spec });
            Assert.Equal((409, $"container {name} would be hidden or protected"), (res.Status, res.Error));
        }
        var fine = await a.Create(new { name = "fine", image = "nginx:1.27", labels = new { keep = "no" } }, new { start = false });
        Assert.Equal("done", fine["state"]!.ToString());
        Assert.Single(a.Engine.Calls("POST", "/containers/create"));
        // an unnamed container is checked by its labels only
        var unnamed = await a.Post("/admin/containers", new { spec = new { image = "nginx:1.27", labels = new { keep = "yes" } } });
        Assert.Equal((409, "container nginx:1.27 would be hidden or protected"), (unnamed.Status, unnamed.Error));
    }

    [Fact]
    public async Task Rules_AnExistingContainerWithTheName_HiddenOnesToo_Is409_AnUnknownNetworkIs404()
    {
        await using var a = await ContainersCtx.Start(With(s => s with { Hide = ["label:qodalis.hidden"] }));
        var res = await a.Post("/admin/containers", new { spec = new { name = "web", image = "nginx:1.27" } });
        Assert.Equal((409, "a container named web already exists"), (res.Status, res.Error));
        res = await a.Post("/admin/containers", new { spec = new { name = "internal-agent", image = "nginx:1.27" } });
        Assert.Equal((409, "a container named internal-agent already exists"), (res.Status, res.Error));
        res = await a.Post("/admin/containers", new { spec = CJ.Obj("""{"image":"nginx:1.27","networks":[{"name":"shop_default"},{"name":"nope"}]}""") });
        Assert.Equal((404, "no such network: nope"), (res.Status, res.Error));
        res = await a.Post("/admin/containers", new { spec = new { image = "nginx:1.27", networkMode = "ghost" } });
        Assert.Equal((404, "no such network: ghost"), (res.Status, res.Error));
        Assert.Equal(202, (await a.Post("/admin/containers", new { spec = new { image = "nginx:1.27", networkMode = "container:web" } })).Status);
    }

    [Fact]
    public async Task Rules_OneOperationPerContainerName_ASecondCreateOrEditOfANameAnOperationHoldsIs409()
    {
        await using var c = await ContainersCtx.Start();
        c.Engine.HoldPulls();
        var first = await c.Post("/admin/containers", new { spec = new { name = "busy", image = "nginx:1.26" } });
        Assert.Equal(202, first.Status);
        J.Eq("""{"error":"container busy is already being updated"}""", (await c.Post("/admin/containers", new { spec = new { name = "busy", image = "nginx:1.27" } })).Body);
        // another name is fine; an unnamed container never clashes
        Assert.Equal(202, (await c.Post("/admin/containers", new { spec = new { name = "other", image = "nginx:1.27" } })).Status);
        Assert.Equal(202, (await c.Post("/admin/containers", new { spec = new { image = "nginx:1.27" } })).Status);
        // an edit that renames onto a name an operation holds
        var spec = (await c.Get("/admin/containers/toolbox/spec"))["spec"]!.AsObject();
        var renamed = (JsonObject)spec.DeepClone();
        renamed["name"] = "busy";
        J.Eq("""{"error":"container busy is already being updated"}""", (await c.Put("/admin/containers/toolbox", ContainersCtx.Body(renamed))).Body);
        // two edits of one container: the second finds the first running (its pull is held)
        var edit = await c.Put("/admin/containers/toolbox", ContainersCtx.Body(spec, new { pull = "always" }));
        Assert.Equal(202, edit.Status);
        J.Eq("""{"error":"container toolbox is being updated"}""", (await c.Put("/admin/containers/toolbox", ContainersCtx.Body(spec))).Body);
        // a create onto the name the edit renames to is refused too
        var renaming = (await c.Get("/admin/containers/toolbox/spec"))["spec"]!;
        Assert.Equal(409, (await c.Post("/admin/containers", new { spec = new { name = renaming["name"]!.ToString(), image = "nginx:1.27" } })).Status);
        c.Engine.ReleasePulls();
        await c.Wait(first["operation"]!["id"]!.ToString());
        await c.Wait(edit["operation"]!["id"]!.ToString());
        // when they are done the names are free again
        Assert.Equal(202, (await c.Post("/admin/containers", new { spec = new { name = "busy2", image = "nginx:1.27" } })).Status);
    }

    [Fact]
    public async Task Rules_AtMost5OperationsRunAtOnce_CreatesCountTowardsTheLimit()
    {
        await using var c = await ContainersCtx.Start();
        c.Engine.HoldPulls();
        for (var i = 0; i < 5; i++) Assert.Equal(202, (await c.Post("/admin/containers", new { spec = new { name = $"n{i}", image = $"nginx:1.2{i}" } })).Status);
        J.Eq("""{"error":"too many operations are running (5 at most)"}""", (await c.Post("/admin/containers", new { spec = new { name = "n5", image = "nginx:1.29" } })).Body);
        c.Engine.ReleasePulls();
    }
}
