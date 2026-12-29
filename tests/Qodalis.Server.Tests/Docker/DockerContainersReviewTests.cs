using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Plugin.Docker;

namespace Qodalis.Server.Tests.Docker;

/// <summary>The rules found in review (the <c>describe('rules found in review')</c> block of Node's <c>docker-containers.test.ts</c>).</summary>
public sealed class DockerContainersReviewTests
{
    private const string Old = "bed3af926db9996933a56c0724f164c7e7328e1c6a3c43c4fd2b4008085a92b9";

    private static DockerHarnessOptions With(Func<DockerSettings, DockerSettings> settings) => new() { Settings = settings };

    private static DockerHarnessOptions Engine(FakeEngine.Options engine) => new() { Engine = engine };

    private static readonly Func<DockerSettings, DockerSettings> HidePrivate = s => s with { Hide = ["internal-*"], Protect = ["postgres*"] };

    /// <summary>The spec with a change (a copy: the original stays as read).</summary>
    private static JsonObject Changed(JsonObject spec, Action<JsonObject> change)
    {
        var copy = (JsonObject)spec.DeepClone();
        change(copy);
        return copy;
    }

    private static JsonObject Spec(string json) => JsonNode.Parse(json)!.AsObject();

    private static string Hex(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    private static string Anon(IEnumerable<string> changes) => string.Join("\n", changes.Select(c => Regex.Replace(c, "[0-9a-f]{64}", "<id>")));

    private static JsonObject Mount(string source, bool? readOnly = null)
    {
        var mount = new JsonObject { ["type"] = "volume", ["source"] = source, ["destination"] = "/d" };
        if (readOnly != null) mount["readOnly"] = readOnly;
        return new JsonObject { ["spec"] = new JsonObject { ["image"] = "nginx:1.27", ["mounts"] = new JsonArray(mount) } };
    }

    [Fact]
    public async Task Rule1_AutoRemove_ARecreateIs409_AnInPlaceUpdateStillWorks_TheRefusalIsAudited()
    {
        await using var c = await ContainersCtx.Start();
        await c.Create(Spec("""{"name":"tmp","image":"alpine:3.20","command":["sleep","60"],"autoRemove":true}"""));
        var spec = await c.SpecOf("tmp");
        Assert.True(spec["autoRemove"]!.GetValue<bool>());
        var from = c.Mark;
        var res = await c.Put("/admin/containers/tmp", ContainersCtx.Body(Changed(spec, s => s["workdir"] = "/srv")));
        Assert.Equal((409, "container tmp removes itself when stopped (autoRemove); it cannot be recreated"), (res.Status, res.Error));
        // dropping autoRemove is a recreate too
        Assert.Equal(409, (await c.Put("/admin/containers/tmp", ContainersCtx.Body(Changed(spec, s => s["autoRemove"] = false)))).Status);
        Assert.Empty(c.Changes(from));
        var last = (await c.Audit()).Last();
        Assert.Equal(("docker.container.update", "docker:local/container/tmp"), (last.Event, last.Target));
        Assert.Contains("autoRemove", CJ.Prop(last, "error"));
        var op = await c.Edit("tmp", s =>
        {
            s["memoryBytes"] = 67108864;
            s["restartPolicy"] = "no";
        });
        CJ.AssertHas(op, """{"state":"done","message":"updated in place"}""");
    }

    [Fact]
    public async Task Rule2_ContainerModes_AreResolvedThroughTheVisibleList_HiddenAndUnknownAre404_ProtectedIs409()
    {
        await using var c = await ContainersCtx.Start(With(HidePrivate));
        foreach (var field in new[] { "networkMode", "pidMode", "ipcMode" })
        {
            JsonObject Body(string target) => new() { ["spec"] = new JsonObject { ["image"] = "nginx:1.27", [field] = $"container:{target}" } };
            var res = await c.Post("/admin/containers", Body("internal-agent"));
            Assert.Equal((field, 404, "no such container: internal-agent"), (field, res.Status, res.Error));
            res = await c.Post("/admin/containers", Body("nope"));
            Assert.Equal((field, 404), (field, res.Status));
            res = await c.Post("/admin/containers", Body("postgres-prod"));
            Assert.Equal((field, 409, "container postgres-prod is protected"), (field, res.Status, res.Error));
            res = await c.Post("/admin/containers", Body("web"));
            Assert.Equal((field, 202), (field, res.Status));
        }
    }

    [Fact]
    public async Task Rule2_ATargetThatIsPrivilegedOrUsesAHostNamespace_NeedsAllowPrivileged_TheTargetsIdAndPrefixesResolveToo()
    {
        await using var c = await ContainersCtx.Start(With(s => s with { AllowPrivileged = true }));
        await c.Create(Spec("""{"name":"priv","image":"nginx:1.27","privileged":true}"""));
        foreach (var mode in new[] { "networkMode", "pidMode", "ipcMode", "usernsMode", "cgroupnsMode" })
            await c.Create(new JsonObject { ["name"] = $"host-{mode}", ["image"] = "nginx:1.27", [mode] = "host" });
        c.Settings(s => s with { AllowPrivileged = false });
        foreach (var target in new[] { "priv", "host-networkMode", "host-pidMode", "host-ipcMode", "host-usernsMode", "host-cgroupnsMode" })
            foreach (var field in new[] { "networkMode", "pidMode", "ipcMode" })
            {
                var res = await c.Post("/admin/containers", new JsonObject { ["spec"] = new JsonObject { ["image"] = "nginx:1.27", [field] = $"container:{target}" } });
                Assert.Equal((target, field, 400, $"{field} needs the allowPrivileged setting"), (target, field, res.Status, res.Error));
            }
        var id = (await c.H.Service.ListContainersAsync()).Containers.First(x => x.Name == "priv").Id;
        Assert.Equal(400, (await c.Post("/admin/containers", new JsonObject { ["spec"] = new JsonObject { ["image"] = "nginx:1.27", ["pidMode"] = $"container:{id[..8]}" } })).Status);
        c.Settings(s => s with { AllowPrivileged = true });
        Assert.Equal(202, (await c.Post("/admin/containers", new JsonObject { ["spec"] = new JsonObject { ["image"] = "nginx:1.27", ["pidMode"] = "container:priv" } })).Status);
    }

    [Fact]
    public async Task Rule2_OnAnEdit_AContainerModeTheContainerAlreadyHasIsKept_TheTargetMayHaveBecomeProtectedSince()
    {
        await using var c = await ContainersCtx.Start();
        await c.Create(Spec("""{"name":"sidecar","image":"nginx:1.27","networkMode":"container:web"}"""));
        c.Settings(s => s with { Protect = ["web"] });
        Assert.Equal("done", (await c.Edit("sidecar", s => s["workdir"] = "/srv"))["state"]!.ToString());
        var spec = await c.SpecOf("sidecar");
        Assert.Equal(409, (await c.Put("/admin/containers/sidecar", ContainersCtx.Body(Changed(spec, s => s["ipcMode"] = "container:web")))).Status);
    }

    [Fact]
    public async Task Rule3_AVolumeUsedByAHiddenContainerIs404_ByAProtectedOneOnlyReadOnly_409Otherwise_AVolumeNobodyUsesIsFree()
    {
        await using var c = await ContainersCtx.Start(With(HidePrivate));
        var res = await c.Post("/admin/containers", Mount("agent_data"));
        Assert.Equal((404, "no such volume: agent_data"), (res.Status, res.Error));
        res = await c.Post("/admin/containers", Mount("agent_data", true));
        Assert.Equal(404, res.Status);
        res = await c.Post("/admin/containers", Mount("prod_pgdata"));
        Assert.Equal((409, "volume prod_pgdata belongs to protected container postgres-prod"), (res.Status, res.Error));
        Assert.Equal(202, (await c.Post("/admin/containers", Mount("prod_pgdata", true))).Status);
        Assert.Equal(202, (await c.Post("/admin/containers", Mount("fresh_volume"))).Status);
        // tmpfs, binds and anonymous volumes are not volume names
        var anon = await c.Create(Spec("""{"name":"anon","image":"nginx:1.27","mounts":[{"type":"volume","destination":"/a"}]}"""));
        Assert.Equal("done", anon["state"]!.ToString());
    }

    [Fact]
    public async Task Rule3_AnEditKeepsTheMountsTheContainerHas_NotWidenedToReadWrite_AndChecksNewOnes()
    {
        await using var c = await ContainersCtx.Start(With(s => s with { Protect = ["postgres*"] }));
        await c.Create(Spec("""{"name":"reader","image":"nginx:1.27","mounts":[{"type":"volume","source":"prod_pgdata","destination":"/d","readOnly":true}]}"""));
        Assert.Equal("done", (await c.Edit("reader", s => s["workdir"] = "/srv"))["state"]!.ToString());
        var spec = await c.SpecOf("reader");
        var res = await c.Put("/admin/containers/reader", ContainersCtx.Body(Changed(spec, s => s["mounts"]![0]!["readOnly"] = false)));
        Assert.Equal((409, "volume prod_pgdata belongs to protected container postgres-prod"), (res.Status, res.Error));
        res = await c.Put("/admin/containers/reader", ContainersCtx.Body(Changed(spec, s => s["mounts"]!.AsArray().Add(Spec("""{"type":"volume","source":"prod_pgdata","destination":"/e"}""")))));
        Assert.Equal(409, res.Status);
        Assert.Contains(await c.Audit(), a => CJ.Prop(a, "error") == "volume prod_pgdata belongs to protected container postgres-prod");
    }

    [Fact]
    public async Task Rule4_AContainerThatAlreadyHasPrivilegedFields_ChangingImageCommandEntrypointOrUserNeedsTheSetting_OtherChangesDoNot()
    {
        await using var c = await ContainersCtx.Start(With(s => s with { AllowPrivileged = false }));
        var spec = await c.SpecOf("toolbox");
        var tries = new (string Field, Action<JsonObject> Change)[]
        {
            ("image", s => s["image"] = "alpine:3.19"), ("command", s => s["command"] = JsonNode.Parse("""["sh"]""")),
            ("entrypoint", s => s["entrypoint"] = JsonNode.Parse("""["cat"]""")), ("user", s => s["user"] = "root"),
        };
        foreach (var (field, change) in tries)
        {
            var res = await c.Put("/admin/containers/toolbox", ContainersCtx.Body(Changed(spec, change)));
            Assert.Equal((field, 400, $"{field} needs the allowPrivileged setting"), (field, res.Status, res.Error));
        }
        Assert.Equal(4, (await c.Audit()).Count(a => CJ.Prop(a, "error")?.Contains("needs the allowPrivileged") == true));
        // every edit that recreates it needs the setting (rule 9); an in-place one does not
        var other = await c.Put("/admin/containers/toolbox", ContainersCtx.Body(Changed(spec, s => s["env"]!.AsArray().Add("X=1"))));
        Assert.Equal((400, "env needs the allowPrivileged setting"), (other.Status, other.Error));
        var kept = await c.Edit("toolbox", s => s["memoryBytes"] = 67108864);
        Assert.Equal("done", kept["state"]!.ToString());
        c.Settings(s => s with { AllowPrivileged = true });
        var allowed = await c.Edit("toolbox", s =>
        {
            s["user"] = "root";
            s["command"] = JsonNode.Parse("""["sh"]""");
        });
        Assert.Equal("done", allowed["state"]!.ToString());
    }

    [Fact]
    public async Task Rule9_AContainerThatHasPowersOnlyThroughAContainerTarget_AlsoAChainOfThem_CountsTheSame()
    {
        await using var c = await ContainersCtx.Start(With(s => s with { AllowPrivileged = true }));
        await c.Create(Spec("""{"name":"hostbox","image":"nginx:1.27","pidMode":"host"}"""));
        await c.Create(Spec("""{"name":"hop1","image":"nginx:1.27","pidMode":"container:hostbox"}"""));
        await c.Create(Spec("""{"name":"hop2","image":"nginx:1.27","pidMode":"container:hop1"}"""));
        c.Settings(s => s with { AllowPrivileged = false });
        foreach (var name in new[] { "hop1", "hop2" })
        {
            var spec = await c.SpecOf(name);
            var res = await c.Put($"/admin/containers/{name}", ContainersCtx.Body(Changed(spec, s => s["workdir"] = "/srv")));
            Assert.Equal((name, 400, "workdir needs the allowPrivileged setting"), (name, res.Status, res.Error));
            var inPlace = await c.Put($"/admin/containers/{name}", ContainersCtx.Body(Changed(spec, s => s["memoryBytes"] = 67108864)));
            Assert.Equal((name, 202), (name, inPlace.Status));
            await c.Wait(inPlace["operation"]!["id"]!.ToString());
        }
    }

    [Fact]
    public async Task Rule8_ContainerChainsAreFollowed_FiveStepsAtMost_TheLastTargetsPowersCount()
    {
        await using var c = await ContainersCtx.Start(With(s => s with { AllowPrivileged = true }));
        await c.Create(Spec("""{"name":"c0","image":"nginx:1.27","networkMode":"host"}"""));
        for (var i = 1; i <= 6; i++) await c.Create(new JsonObject { ["name"] = $"c{i}", ["image"] = "nginx:1.27", ["networkMode"] = $"container:c{i - 1}" });
        c.Settings(s => s with { AllowPrivileged = false });
        Task<DockerRes> Make(string target) => c.Post("/admin/containers", new JsonObject { ["spec"] = new JsonObject { ["image"] = "nginx:1.27", ["networkMode"] = $"container:{target}" } });
        foreach (var target in new[] { "c0", "c1", "c3", "c4" })
            Assert.Equal((target, "networkMode needs the allowPrivileged setting"), (target, (await Make(target)).Error));
        // a chain longer than 5 steps counts as powerful as well
        Assert.Equal("networkMode needs the allowPrivileged setting", (await Make("c6")).Error);
        c.Settings(s => s with { AllowPrivileged = true });
        Assert.Equal(202, (await Make("c3")).Status);
    }

    [Fact]
    public async Task Rule3_ANetworkNamedHost_OrTheHostNetworksId_IsTheHostNetwork()
    {
        await using var c = await ContainersCtx.Start(With(s => s with { AllowPrivileged = false }));
        const string Needs = "networkMode needs the allowPrivileged setting";
        var res = await c.Post("/admin/containers", Spec("""{"spec":{"image":"nginx:1.27","networks":[{"name":"host"}]}}"""));
        Assert.Equal((400, Needs), (res.Status, res.Error));
        res = await c.Post("/admin/containers", Spec("""{"spec":{"image":"nginx:1.27","networkMode":"host"}}"""));
        Assert.Equal(400, res.Status);
        var spec = await c.SpecOf("toolbox");
        res = await c.Put("/admin/containers/toolbox", ContainersCtx.Body(Changed(spec, s =>
        {
            s.Remove("networkMode");
            s["networks"] = JsonNode.Parse("""[{"name":"host"}]""");
        })));
        Assert.Equal((400, Needs), (res.Status, res.Error));
        res = await c.Post("/admin/containers", Spec("""{"spec":{"image":"nginx:1.27","networks":[{"name":"084047555d8af3660ca7a5c51374ba3d467cbeeb4c9745a8aa6a413ddeb20424"}]}}"""));
        Assert.Equal((400, Needs), (res.Status, res.Error));
        c.Settings(s => s with { AllowPrivileged = true });
        Assert.Equal(202, (await c.Post("/admin/containers", Spec("""{"spec":{"image":"nginx:1.27","networks":[{"name":"host"}]}}"""))).Status);
    }

    [Fact]
    public async Task Rule7_AnEditOfTheOldNewNextOrOldContainerWhileARecreateRuns_Is409_ContainerNameIsBeingUpdated()
    {
        await using var c = await ContainersCtx.Start(Engine(new FakeEngine.Options { Hang = StopOfAnId }));
        var spec = await c.SpecOf("toolbox");
        var first = await c.Put("/admin/containers/toolbox", ContainersCtx.Body(Changed(spec, s => s["workdir"] = "/srv")));
        Assert.Equal(202, first.Status);
        await DockerHarness.UntilAsync(() => c.Engine.Calls("POST", "/containers/").Any(r => r.Path.EndsWith("/stop", StringComparison.Ordinal)));
        foreach (var reference in new[] { "toolbox", Old })
        {
            var res = await c.Put($"/admin/containers/{reference}", ContainersCtx.Body(Changed(spec, s => s["workdir"] = "/other")));
            Assert.Equal((reference, 409, "container toolbox is being updated"), (reference, res.Status, res.Error));
        }
        var next = await c.Put("/admin/containers/toolbox-next-000001", Spec("""{"spec":{"image":"nginx:1.27"}}"""));
        Assert.Equal((409, "container toolbox-next-000001 is being updated"), (next.Status, next.Error));
        var last = (await c.Audit()).Last();
        Assert.Equal("docker.container.update", last.Event);
        Assert.Equal("container toolbox-next-000001 is being updated", CJ.Prop(last, "error"));
    }

    [Fact]
    public async Task Rule4_AContainerWithoutSuchFieldsIsNotAffected()
    {
        await using var c = await ContainersCtx.Start();
        await c.Create(Spec("""{"name":"plain","image":"nginx:1.27"}"""));
        var op = await c.Edit("plain", s =>
        {
            s["command"] = JsonNode.Parse("""["nginx"]""");
            s["user"] = "nobody";
        });
        Assert.Equal("done", op["state"]!.ToString());
    }

    [Fact]
    public async Task Rule5_ACreateRefusesNameMasked_ThereIsNothingToKeep_AnEditStillKeepsTheValue()
    {
        await using var c = await ContainersCtx.Start();
        var res = await c.Post("/admin/containers", Spec("""{"spec":{"image":"nginx:1.27","env":["A=1","DB_PASSWORD=••••••"]}}"""));
        Assert.Equal((400, "env DB_PASSWORD has no value to keep"), (res.Status, res.Error));
        Assert.Empty(c.Engine.Calls("POST", "/containers/create"));
        // a value that merely contains the mask is a value
        Assert.Equal(202, (await c.Post("/admin/containers", Spec("""{"spec":{"image":"nginx:1.27","env":["A=x••••••"]}}"""))).Status);
        Assert.Equal("done", (await c.Edit("toolbox", s => s["workdir"] = "/srv"))["state"]!.ToString());
    }

    [Fact]
    public void Rule6_TheSpecReadLeavesOutHostnameAndDomainnameWithTheHostNetworkOrAnotherContainers()
    {
        JsonNode Inspect(string mode) => Spec($$$$"""{"Id":"{{{{new string('a', 64)}}}}","Name":"/x","Config":{"Image":"nginx","Hostname":"myhost","Domainname":"d.io"},"HostConfig":{"NetworkMode":"{{{{mode}}}}"},"NetworkSettings":{"Networks":{}}}""");
        foreach (var mode in new[] { "host", "container:web" })
        {
            var spec = DockerContainers.SpecFromInspect(Inspect(mode), new JsonObject()).ToJson();
            Assert.False(spec.ContainsKey("hostname"), mode);
            Assert.False(spec.ContainsKey("domainname"), mode);
        }
        foreach (var mode in new[] { "bridge", "default", "shop_default", "none" })
            CJ.AssertHas(DockerContainers.SpecFromInspect(Inspect(mode), new JsonObject()).ToJson(), """{"hostname":"myhost","domainname":"d.io"}""");
    }

    private static Regex StopOfAnId => new(@"/containers/[0-9a-f]+/stop$");

    [Fact]
    public async Task Rule7_WhileAnUpdateRuns_TheContainersItWorksOnAre409_ContainerIsBeingUpdated_ActionsRmExecPrune()
    {
        // the stop of the old container never answers: the new -next- container exists and the old one is still named toolbox
        await using var c = await ContainersCtx.Start(Engine(new FakeEngine.Options { Hang = StopOfAnId }));
        var spec = await c.SpecOf("toolbox");
        Assert.Equal(202, (await c.Put("/admin/containers/toolbox", ContainersCtx.Body(Changed(spec, s => s["workdir"] = "/srv")))).Status);
        await DockerHarness.UntilAsync(() => c.Engine.Calls("POST", "/containers/").Any(r => r.Path.EndsWith("/stop", StringComparison.Ordinal)));
        foreach (var name in new[] { "toolbox", Old, "toolbox-next-000001" })
        {
            var expected = name.Length > 40 ? "toolbox" : name;
            var restart = await c.Post($"/containers/{name}/restart");
            Assert.Equal((name, $"container {expected} is being updated"), (name, restart.Error));
            Assert.Equal(409, (await c.Post($"/containers/{name}/stop")).Status);
            Assert.Equal(409, (await c.Post($"/exec/{name}", new { command = new[] { "id" } })).Status);
            Assert.Equal(409, (await c.Api.Del($"/admin/containers/{name}?force=true")).Status);
        }
        // the engine's list shows the new container created: prune must not take it
        var before = c.Engine.Calls("DELETE", "/containers/").Count;
        var pruned = await c.Post("/admin/containers/prune");
        var removed = CJ.Strings(pruned["removed"]);
        Assert.DoesNotContain("toolbox-next-000001", removed);
        Assert.Equal(before + removed.Count, c.Engine.Calls("DELETE", "/containers/").Count);
        // an edit or create onto the same names is 409 as before
        Assert.Equal(409, (await c.Post("/admin/containers", Spec("""{"spec":{"name":"toolbox","image":"nginx:1.27"}}"""))).Status);
        // other containers are not affected
        Assert.Equal(200, (await c.Post("/containers/postgres-prod/restart")).Status);
        Assert.Contains(await c.Audit(), a => a.Event == "docker.container.restart" && CJ.Prop(a, "error") == "container toolbox is being updated");
    }

    [Fact]
    public async Task Rule7_TheInteractiveExecChecksTheLockToo()
    {
        await using var c = await ContainersCtx.Start(Engine(new FakeEngine.Options { Hang = StopOfAnId }));
        var spec = await c.SpecOf("toolbox");
        Assert.Equal(202, (await c.Put("/admin/containers/toolbox", ContainersCtx.Body(Changed(spec, s => s["workdir"] = "/srv")))).Status);
        await DockerHarness.UntilAsync(() => c.Engine.Calls("POST", "/containers/").Any(r => r.Path.EndsWith("/stop", StringComparison.Ordinal)));
        var ex = await Assert.ThrowsAsync<DockerEngineException>(() => c.H.Service.CheckExecAsync(null, "toolbox"));
        Assert.Equal((409, "container toolbox is being updated"), (ex.Status, ex.Message));
        var session = await Assert.ThrowsAsync<DockerEngineException>(() => c.H.Service.PrepareExecSessionAsync(null, "toolbox", []));
        Assert.Equal(409, session.Status);
    }

    [Fact]
    public async Task Rule7_ALockedNameIsReleasedWhenTheOperationFails_Too()
    {
        await using var c = await ContainersCtx.Start(Engine(new FakeEngine.Options { FailCreatedStart = true }));
        var op = await c.Edit("toolbox", s => s["workdir"] = "/srv");
        Assert.Equal("failed", op["state"]!.ToString());
        Assert.Equal(200, (await c.Post("/containers/toolbox/restart")).Status);
        Assert.Single(c.Engine.Calls("POST", "/containers/").Where(r => r.Path.EndsWith("/restart", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Rule7_AFailureWhileReadingTheNewContainerBack_AfterTheSwap_PutsTheOldOneBack()
    {
        var newId = Hex("created:1");
        var hiccup = new FakeEngine.FailRequest
        {
            Method = "GET", Path = new Regex(@"^/containers/json$"), Query = new Dictionary<string, Regex> { ["filters"] = new Regex(newId[..8]) }, Message = "engine hiccup",
        };
        await using var c = await ContainersCtx.Start(Engine(new FakeEngine.Options { FailRequests = [hiccup] }));
        var op = await c.Edit("toolbox", s => s["workdir"] = "/srv");
        CJ.AssertHas(op, """{"state":"failed","error":"engine hiccup; the old container was restored"}""");
        CJ.AssertHas(op["result"]!["container"], $$"""{"id":"{{Old}}","name":"toolbox"}""");
        var sequence = c.Changes().Where(x => !x.Contains("/create", StringComparison.Ordinal)).ToList();
        Assert.Matches(@"^DELETE /containers/4a426a2e", sequence[^3]);
        Assert.Equal($"POST /containers/{Old}/rename?name=toolbox", sequence[^2]);
        Assert.Equal($"POST /containers/{Old}/start", sequence[^1]);
    }

    [Fact]
    public async Task Rule7_APausedContainerIsPausedAgainAfterTheRecreate()
    {
        await using var c = await ContainersCtx.Start();
        await c.Create(Spec("""{"name":"pz","image":"nginx:1.27"}"""));
        Assert.Equal(200, (await c.Post("/containers/pz/pause")).Status);
        var op = await c.Edit("pz", s => s["workdir"] = "/srv");
        Assert.True(op["state"]!.ToString() == "done", op.ToJsonString());
        CJ.AssertHas(op["result"]!["container"], """{"name":"pz","state":"paused"}""");
        var sequence = c.Changes().Where(x => Regex.IsMatch(x, "unpause|stop|start|pause")).Select(x => Regex.Replace(x, "[0-9a-f]{64}", "<id>")).ToList();
        Assert.Equal(["POST /containers/<id>/unpause", "POST /containers/<id>/stop", "POST /containers/<id>/start", "POST /containers/<id>/pause"], sequence.TakeLast(4).ToList());
    }

    [Fact]
    public async Task Rule7_TheRestoreOfAPausedContainerPausesItAgain()
    {
        // the second container the fake creates is the -next- one: its start fails
        var nextId = Hex("created:2");
        var cannot = new FakeEngine.FailRequest { Method = "POST", Path = new Regex($"^/containers/{nextId}/start$"), Message = "cannot start" };
        await using var c = await ContainersCtx.Start(Engine(new FakeEngine.Options { FailRequests = [cannot] }));
        await c.Create(Spec("""{"name":"pz","image":"nginx:1.27"}"""));
        Assert.Equal(200, (await c.Post("/containers/pz/pause")).Status);
        var op = await c.Edit("pz", s => s["workdir"] = "/srv");
        Assert.Equal("failed", op["state"]!.ToString());
        Assert.Equal("cannot start; the old container was restored", op["error"]!.ToString());
        var sequence = c.Changes().Select(x => Regex.Replace(x, "[0-9a-f]{64}", "<id>")).ToList();
        Assert.Equal(["POST /containers/<id>/rename?name=pz", "POST /containers/<id>/start", "POST /containers/<id>/pause"], sequence.TakeLast(3).ToList());
        Assert.Equal("paused", (await c.H.Service.ListContainersAsync()).Containers.First(x => x.Name == "pz").State);
    }

    private static ParsedLine ParseRun(string line) =>
        DockerRunOptions.Parse(DockerRunOptions.WordsAfterVerb(QdValueHelpers.SplitShellWords($"docker run {line}"), "run").Words, false);

    [Fact]
    public void Rule8_DurationsAcceptGosCompoundForm()
    {
        Assert.Equal([90d, 3720, 120.5, 1.5, 3661, 30, 60], new[] { "1m30s", "1h2m", "2m500ms", "1.5s", "1h1m1s", "30s", "1m" }.Select(DockerRunOptions.ParseDuration).ToList());
        foreach (var bad in new[] { "", "1m30", "m", "1 m", "1x", "1m 30s", "-1s" })
        {
            var ex = Assert.Throws<DockerEngineException>(() => DockerRunOptions.ParseDuration(bad));
            Assert.Contains("invalid duration", ex.Message);
        }
        ParseRun("--health-interval 1m30s --health-cmd x img");
        CJ.AssertHas(ParseRun("--health-cmd x --health-interval 1m30s --health-start-period 2h img").Spec["healthcheck"], """{"intervalSeconds":90,"startPeriodSeconds":7200}""");
    }

    // ---- the rules found in the third review ----

    [Fact]
    public async Task Third4_WithinOneContainerSpecNoBindLiesInsideAReadWriteBind()
    {
        await using var c = await ContainersCtx.Start(With(s => s with { BindMounts = ["/data"] }));
        JsonObject Mounts(params JsonObject[] m) => new() { ["spec"] = new JsonObject { ["image"] = "nginx:1.27", ["mounts"] = new JsonArray(m.Select(x => (JsonNode)x).ToArray()) } };
        JsonObject Bind(string source, string destination, bool readOnly = false)
        {
            var o = new JsonObject { ["type"] = "bind", ["source"] = source, ["destination"] = destination };
            if (readOnly) o["readOnly"] = true;
            return o;
        }
        var res = await c.Post("/admin/containers", Mounts(Bind("/data/a", "/a"), Bind("/data/a/b", "/b")));
        Assert.Equal((400, "bind mount /data/a/b lies inside the read-write bind /data/a"), (res.Status, res.Error));
        res = await c.Post("/admin/containers", Mounts(Bind("/data/a/b", "/b"), Bind("/data/a/../a", "/a")));
        Assert.Equal(400, res.Status);
        Assert.Equal(202, (await c.Post("/admin/containers", Mounts(Bind("/data/a", "/a", true), Bind("/data/a/b", "/b")))).Status);
        Assert.Equal(202, (await c.Post("/admin/containers", Mounts(Bind("/data/a", "/a"), Bind("/data/c", "/c")))).Status);
    }

    [Fact]
    public void Third5_TheEditRuleCountsWhatASpecCannotExpress_AndBindsOutsideBindMounts()
    {
        static JsonNode Host(string json) => JsonNode.Parse($$"""{"HostConfig":{{json}}}""")!;
        Assert.False(DockerContainers.HasGatedPowers(Host("{}")));
        foreach (var power in new[] { """{"DeviceCgroupRules":["c 1:3 mr"]}""", """{"DeviceRequests":[{"Driver":"nvidia"}]}""", """{"UTSMode":"host"}""", """{"Runtime":"nvidia"}""", """{"CgroupParent":"g"}""", """{"GroupAdd":["1"]}""", """{"CapAdd":["X"]}""", """{"Privileged":true}""" })
            Assert.True(DockerContainers.HasGatedPowers(Host(power)), power);
        foreach (var none in new[] { """{"Runtime":"runc"}""", """{"Runtime":""}""", """{"UTSMode":""}""", """{"GroupAdd":[]}""", """{"DeviceRequests":null}""" })
            Assert.False(DockerContainers.HasGatedPowers(Host(none)), none);
        var withBind = JsonNode.Parse("""{"Mounts":[{"Type":"bind","Source":"/etc"},{"Type":"volume","Name":"v"}]}""");
        Assert.True(DockerContainers.HasBindOutside(withBind, ["/data"]));
        Assert.False(DockerContainers.HasBindOutside(withBind, ["/etc"]));
        Assert.False(DockerContainers.HasBindOutside(JsonNode.Parse("""{"Mounts":[{"Type":"volume","Name":"v"}]}"""), []));
    }

    [Fact]
    public async Task Third5_AContainerWithABindOutsideBindMountsNeedsAllowPrivilegedForARecreate_InPlaceStaysFree()
    {
        await using var c = await ContainersCtx.Start(With(s => s with { BindMounts = ["/data"], AllowPrivileged = false }));
        CJ.AssertHas(await c.Create(Spec("""{"name":"binder","image":"nginx:1.27","mounts":[{"type":"bind","source":"/data/x","destination":"/x"}]}""")), """{"state":"done"}""");
        // while its bind is allowed a recreate is fine
        CJ.AssertHas(await c.Edit("binder", s => s["workdir"] = "/srv"), """{"state":"done"}""");
        c.Settings(s => s with { BindMounts = [] });
        var spec = await c.SpecOf("binder");
        spec["workdir"] = "/other";
        var res = await c.Put("/admin/containers/binder", ContainersCtx.Body(spec));
        Assert.Equal((400, "workdir needs the allowPrivileged setting"), (res.Status, res.Error));
        CJ.AssertHas(await c.Edit("binder", s => s["memoryBytes"] = 67108864), """{"state":"done"}""");
        c.Settings(s => s with { AllowPrivileged = true });
        CJ.AssertHas(await c.Edit("binder", s => s["workdir"] = "/other"), """{"state":"done"}""");
    }
}
