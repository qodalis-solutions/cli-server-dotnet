using Qodalis.Cli.Plugin.Docker;
using System.Text.RegularExpressions;
using System.Text.Json.Nodes;

namespace Qodalis.Cli.Tests.Docker;

/// <summary>
/// Editing containers (section 13 of the contract): in place, by recreate, the restore, the refusals, and the contract
/// amendments the REST routes show (the second half of Node's <c>docker-containers.test.ts</c>).
/// </summary>
public sealed class DockerContainersEditTests
{
    private const string Old = "bed3af926db9996933a56c0724f164c7e7328e1c6a3c43c4fd2b4008085a92b9";

    private static DockerHarnessOptions With(Func<DockerSettings, DockerSettings> settings) => new() { Settings = settings };

    private static DockerHarnessOptions Engine(FakeEngine.Options engine) => new() { Engine = engine };

    private static string Query(FakeEngine.RecordedRequest r) => string.Join(",", r.Query.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}={p.Value}"));

    private static FakeEngine.FailRequest Fail(string method, string pathRegex, string message) => new() { Method = method, Path = new Regex(pathRegex), Message = message };

    // ---------------------------------------------------------------------------------------------------------------
    // in place

    [Fact]
    public async Task InPlace_OnlyTheRestartPolicyAndTheResourcesDiffer_TheEngineUpdateCallWithTheDifferingFields_NoRestart()
    {
        await using var c = await ContainersCtx.Start();
        var from = c.Mark;
        var op = await c.Edit("toolbox", s =>
        {
            s["restartPolicy"] = "always";
            s.Remove("maxRetries");
            s["memoryBytes"] = 536870912;
            s["cpus"] = 1;
            s["pidsLimit"] = 200;
        });
        CJ.AssertHas(op, """{"kind":"container-update","title":"Update toolbox","state":"done","message":"updated in place"}""");
        Assert.Equal("toolbox", op["result"]!["container"]!["name"]!.ToString());
        var id = op["result"]!["container"]!["id"]!.ToString();
        Assert.Equal([$"POST /containers/{id}/update"], c.Changes(from));
        J.Eq("""{"RestartPolicy":{"Name":"always","MaximumRetryCount":0},"Memory":536870912,"NanoCpus":1000000000,"PidsLimit":200}""", c.Engine.Calls("POST", $"/containers/{id}/update")[0].Body);
    }

    [Fact]
    public async Task InPlace_EachFieldOfTheListHasItsOwnKey_APidsLimitIsRemovedWithMinus1()
    {
        await using var c = await ContainersCtx.Start();
        await c.Edit("toolbox", s =>
        {
            s["restartPolicy"] = "on-failure";
            s["maxRetries"] = 7;
            s["memoryReservationBytes"] = 1048576;
            s["memorySwapBytes"] = -1;
            s["cpuShares"] = 1;
            s["cpusetCpus"] = "0";
            s.Remove("pidsLimit");
        });
        J.Eq("""{"RestartPolicy":{"Name":"on-failure","MaximumRetryCount":7},"MemoryReservation":1048576,"MemorySwap":-1,"CpuShares":1,"CpusetCpus":"0","PidsLimit":-1}""", c.Engine.Calls("POST", "/containers/")[0].Body);
    }

    [Fact]
    public async Task InPlace_NothingChanged_ANoOpWithoutAnEngineChange_APullAlwaysRecreatesItToUseThePulledImage()
    {
        await using var c = await ContainersCtx.Start();
        var from = c.Mark;
        var op = await c.Edit("toolbox", _ => { });
        CJ.AssertHas(op, """{"state":"done","message":"updated in place"}""");
        Assert.Empty(c.Changes(from));
        var again = await c.Edit("toolbox", _ => { }, new { pull = "always" });
        CJ.AssertHas(again, """{"state":"done","message":"recreated toolbox"}""");
    }

    [Fact]
    public async Task InPlace_RemovingALimitCannotBeDoneInPlace_TheContainerIsRecreated()
    {
        await using var c = await ContainersCtx.Start();
        var op = await c.Edit("toolbox", s =>
        {
            s.Remove("memoryBytes");
            s.Remove("memorySwapBytes");
        });
        Assert.Equal("recreated toolbox", op["message"]!.ToString());
        var created = Assert.Single(c.Engine.Calls("POST", "/containers/create"));
        Assert.Null(created.Body!["HostConfig"]!["Memory"]);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // recreate

    [Fact]
    public async Task Recreate_TheNewContainerIsMadeAsNameNextHex_TheOldOneStoppedRenamedOld_TheNewOneRenamedAndStarted_TheOldOneRemoved()
    {
        await using var c = await ContainersCtx.Start();
        var from = c.Mark;
        var op = await c.Edit("toolbox", s =>
        {
            s["workdir"] = "/srv";
            s["env"] = JsonNode.Parse("""["API_KEY=••••••","LOG_LEVEL=debug","EXTRA=1"]""");
            s["ports"] = JsonNode.Parse("""[{"private":22,"public":2223,"ip":"127.0.0.1"}]""");
        });
        CJ.AssertHas(op, """{"state":"done","message":"recreated toolbox","title":"Update toolbox"}""");
        var fresh = op["result"]!["container"]!;
        Assert.NotEqual(Old, fresh["id"]!.ToString());
        CJ.AssertHas(fresh, """{"name":"toolbox","state":"running"}""");
        var freshId = fresh["id"]!.ToString();
        Assert.Equal(
            [
                "POST /containers/create?name=toolbox-next-000001",
                $"POST /containers/{Old}/stop",
                $"POST /containers/{Old}/rename?name=toolbox-old-000001",
                $"POST /containers/{freshId}/rename?name=toolbox",
                $"POST /containers/{freshId}/start",
                $"DELETE /containers/{Old}",
            ],
            c.Changes(from));
        Assert.Equal("force=0,v=0", Query(c.Engine.Calls("DELETE", $"/containers/{Old}")[0]));
        // the masked secret kept its value, the spec's fields were applied
        var body = c.Engine.Calls("POST", "/containers/create")[0].Body!;
        Assert.Equal(["API_KEY=very-secret", "LOG_LEVEL=debug", "EXTRA=1"], CJ.Strings(body["Env"]));
        Assert.Equal("/srv", body["WorkingDir"]!.ToString());
        J.Eq("""{"22/tcp":[{"HostIp":"127.0.0.1","HostPort":"2223"}]}""", body["HostConfig"]!["PortBindings"]);
    }

    [Fact]
    public async Task Recreate_KeepsWhatTheSpecDoesNotExpress_SettingsOfAnotherTool_AndDropsWhatItReplaces()
    {
        await using var c = await ContainersCtx.Start();
        await c.Edit("toolbox", s => s["workdir"] = "/srv");
        var body = c.Engine.Calls("POST", "/containers/create")[0].Body!;
        var host = body["HostConfig"]!;
        // not expressed by a spec: kept from the old container's configuration
        Assert.Equal(true, host["OomKillDisable"]!.GetValue<bool>());
        J.Eq("""["audio"]""", host["GroupAdd"]);
        Assert.Null(host["Binds"]);
        // expressed: replaced by what the spec says (the image's PATH is not sent, the engine merges it)
        Assert.Equal(["API_KEY=very-secret", "LOG_LEVEL=debug"], CJ.Strings(body["Env"]));
        Assert.Null(body["Hostname"]);
        Assert.Equal(
            [$"volume||{Digest}||/cache", "volume||tools_data||/data", "tmpfs||||/scratch", "bind||/srv/tools||/srv/tools"],
            host["Mounts"]!.AsArray().Select(m => $"{m!["Type"]}||{m["Source"]}||{m["Target"]}").ToList());
        Assert.Equal("alpine:3.20", body["Image"]!.ToString());
        J.Eq("""["infinity"]""", body["Cmd"]);
        J.Eq("""["sleep"]""", body["Entrypoint"]);
    }

    private const string Digest = "09dc7ce4181304e69bba51165964198bba43fdb169e4373652b888357db7eba7";

    [Fact]
    public async Task Recreate_ARenameIsAnEditLikeAnyOther()
    {
        await using var c = await ContainersCtx.Start();
        var op = await c.Edit("toolbox", s => s["name"] = "toolbox2");
        Assert.Equal("toolbox2", op["result"]!["container"]!["name"]!.ToString());
        Assert.Equal("name=toolbox2-next-000001", Query(c.Engine.Calls("POST", "/containers/create")[0]));
        // the old one is renamed after its own name, the new one gets the new name
        Assert.Equal(["toolbox-old-000001", "toolbox2"], c.Engine.Calls("POST", "/containers/").Where(r => r.Path.EndsWith("/rename", StringComparison.Ordinal)).Select(r => r.Query["name"]).ToList());
    }

    [Fact]
    public async Task Recreate_AContainerThatIsNotRunningIsRecreatedWithoutStoppingTheOldOneOrStartingTheNewOne()
    {
        await using var c = await ContainersCtx.Start();
        await c.Create(new { name = "idle", image = "nginx:1.27" }, new { start = false });
        var from = c.Mark;
        var op = await c.Edit("idle", s => s["workdir"] = "/srv");
        CJ.AssertHas(op, """{"state":"done","message":"recreated idle"}""");
        CJ.AssertHas(op["result"]!["container"], """{"name":"idle","state":"created"}""");
        Assert.Equal(
            ["POST /containers/create?name=idle-next-000001", "POST /containers/<id>/rename?name=idle-old-000001", "POST /containers/<id>/rename?name=idle", "DELETE /containers/<id>"],
            c.Changes(from).Select(x => Regex.Replace(x, "[0-9a-f]{64}", "<id>")).ToList());
    }

    [Fact]
    public async Task Recreate_TheMaskingRoundTrip_KeepsTheContainersValue_ANameItDoesNotHaveIs400()
    {
        await using var c = await ContainersCtx.Start();
        await c.Edit("toolbox", s => s["workdir"] = "/tmp");
        Assert.Contains("API_KEY=very-secret", CJ.Strings(c.Engine.Calls("POST", "/containers/create")[0].Body!["Env"]));
        var spec = await c.SpecOf("toolbox");
        var env = spec["env"]!.AsArray().Select(e => e!.ToString()).Append("NOPE_TOKEN=••••••").ToList();
        spec["env"] = new JsonArray(env.Select(e => (JsonNode?)JsonValue.Create(e)).ToArray());
        var res = await c.Put("/admin/containers/toolbox", ContainersCtx.Body(spec));
        Assert.Equal(400, res.Status);
        J.Eq("""{"error":"env NOPE_TOKEN has no value to keep"}""", res.Body);
        // a new value replaces it
        var op = await c.Edit("toolbox", s => s["env"] = JsonNode.Parse("""["API_KEY=new-value","LOG_LEVEL=debug"]"""));
        Assert.Equal("done", op["state"]!.ToString());
        Assert.Equal(["API_KEY=new-value", "LOG_LEVEL=debug"], CJ.Strings(c.Engine.Calls("POST", "/containers/create").Last().Body!["Env"]));
    }

    // ---------------------------------------------------------------------------------------------------------------
    // restore

    [Fact]
    public async Task Restore_AFailedStartPutsTheOldContainerBack_NewOneRemoved_OldOneRenamedBackAndStarted_AndSaysSo()
    {
        await using var c = await ContainersCtx.Start(Engine(new FakeEngine.Options { FailCreatedStart = true }));
        var from = c.Mark;
        var op = await c.Edit("toolbox", s => s["workdir"] = "/srv");
        Assert.NotEmpty(c.Engine.Calls("POST", "/containers/create"));
        Assert.Equal("failed", op["state"]!.ToString());
        Assert.Equal("driver failed programming external connectivity on endpoint toolbox: Bind for 0.0.0.0:8080 failed: port is already allocated; the old container was restored", op["error"]!.ToString());
        CJ.AssertHas(op["result"]!["container"], $$"""{"id":"{{Old}}","name":"toolbox"}""");
        var sequence = c.Changes(from);
        Assert.Equal(["POST /containers/create?name=toolbox-next-000001", $"POST /containers/{Old}/stop", $"POST /containers/{Old}/rename?name=toolbox-old-000001"], sequence.Take(3).ToList());
        Assert.Matches(new Regex(@"/rename\?name=toolbox$"), sequence[3]);
        Assert.Matches(new Regex(@"/start$"), sequence[4]);
        Assert.Matches(new Regex(@"^DELETE /containers/[0-9a-f]{64}$"), sequence[5]);
        Assert.Equal([$"POST /containers/{Old}/rename?name=toolbox", $"POST /containers/{Old}/start"], sequence.Skip(6).ToList());
        Assert.Equal("force=1,v=0", Query(c.Engine.Calls("DELETE", "/containers/")[0]));
        // the old one is the one and only toolbox again
        var list = (await c.Get("/containers?all=true"))["containers"]!.AsArray().Select(x => x!["name"]!.ToString()).Where(n => n.StartsWith("toolbox", StringComparison.Ordinal)).ToList();
        Assert.Equal(["toolbox"], list);
    }

    [Fact]
    public async Task Restore_AFailureBeforeTheOldContainerWasTouched_RemovesTheNewOneAndDoesNotClaimARestore()
    {
        await using var c = await ContainersCtx.Start(Engine(new FakeEngine.Options { FailRequests = [Fail("POST", @"/networks/backnet/connect", "endpoint is not available")] }));
        var from = c.Mark;
        var op = await c.Edit("toolbox", s => s["networks"] = JsonNode.Parse("""[{"name":"bridge"},{"name":"backnet"}]"""));
        CJ.AssertHas(op, """{"state":"failed","error":"endpoint is not available"}""");
        Assert.Empty(c.Changes(from).Where(x => Regex.IsMatch(x, "stop|rename")));
        Assert.Single(c.Engine.Calls("DELETE", "/containers/"));
    }

    [Fact]
    public async Task Restore_AFailedRenameOfTheOldContainerAfterItWasStopped_StartsItAgain()
    {
        await using var c = await ContainersCtx.Start(Engine(new FakeEngine.Options { FailRequests = [Fail("POST", @"/containers/[0-9a-f]+/rename", "rename is not possible")] }));
        var from = c.Mark;
        var op = await c.Edit("toolbox", s => s["workdir"] = "/srv");
        Assert.Equal("rename is not possible; the old container was restored", op["error"]!.ToString());
        Assert.Equal(Old, op["result"]!["container"]!["id"]!.ToString());
        var sequence = c.Changes(from).Where(x => !x.Contains("/rename")).ToList();
        Assert.Equal(4, sequence.Count);
        Assert.Equal(["POST /containers/create?name=toolbox-next-000001", $"POST /containers/{Old}/stop"], sequence.Take(2).ToList());
        Assert.Matches(new Regex(@"^DELETE /containers/[0-9a-f]{64}$"), sequence[2]);
        Assert.Equal($"POST /containers/{Old}/start", sequence[3]);
    }

    [Fact]
    public async Task Restore_WhenPuttingTheOldContainerBackFailsToo_TheErrorSaysSo_AndStillListsWhatWasTried()
    {
        await using var c = await ContainersCtx.Start(Engine(new FakeEngine.Options
        {
            FailCreatedStart = true,
            FailRequests = [new FakeEngine.FailRequest { Method = "POST", Path = new Regex(@"/containers/bed3af[0-9a-f]+/rename"), Message = "cannot rename back", Query = new() { ["name"] = new Regex("^toolbox$") } }],
        }));
        var op = await c.Edit("toolbox", s => s["workdir"] = "/srv");
        Assert.Equal("failed", op["state"]!.ToString());
        Assert.Equal("driver failed programming external connectivity on endpoint toolbox: Bind for 0.0.0.0:8080 failed: port is already allocated; restoring the old container failed: cannot rename back", op["error"]!.ToString());
        // it still started the old one (its name is the temporary one)
        Assert.Single(c.Engine.Calls("POST", "/containers/bed3af").Where(r => r.Path.EndsWith("/start", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Restore_AFailureToRemoveTheOldContainerAfterTheNewOneRuns_FailsTheOperationAndNamesTheLeftover_TheNewContainerIsTheResult()
    {
        await using var c = await ContainersCtx.Start(Engine(new FakeEngine.Options { FailRequests = [Fail("DELETE", @"/containers/bed3af", "device or resource busy")] }));
        var op = await c.Edit("toolbox", s => s["workdir"] = "/srv");
        CJ.AssertHas(op, """{"state":"failed","error":"device or resource busy; the old container remains as toolbox-old-000001"}""");
        CJ.AssertHas(op["result"]!["container"], """{"name":"toolbox","state":"running"}""");
        Assert.Single(c.Engine.Calls("POST", "/containers/").Where(r => r.Path.EndsWith("/start", StringComparison.Ordinal)));
    }

    // ---------------------------------------------------------------------------------------------------------------
    // the checks of an edit

    [Fact]
    public async Task Checks_AnEditThatAddsABindMountOrAPrivilegedValueIsChecked_OneThatKeepsTheContainersOwnIsNot()
    {
        await using var c = await ContainersCtx.Start(With(s => s with { AllowPrivileged = false }));
        var spec = await c.SpecOf("toolbox");
        JsonObject Changed(Action<JsonObject> change)
        {
            var copy = (JsonObject)spec.DeepClone();
            change(copy);
            return copy;
        }
        // toolbox already has a bind mount, cap NET_ADMIN and no-new-privileges: sending them back is fine without the settings (an in-place edit)
        var kept = await c.Edit("toolbox", s => s["memoryBytes"] = 67108864);
        Assert.Equal("done", kept["state"]!.ToString());
        // widening the existing read-only bind to read-write is a new bind mount
        var res = await c.Put("/admin/containers/toolbox", ContainersCtx.Body(Changed(s =>
        {
            foreach (var m in s["mounts"]!.AsArray()) if (m!["type"]!.ToString() == "bind") m["readOnly"] = false;
        })));
        Assert.Equal((400, "bind mounts are not allowed (see the bindMounts setting)"), (res.Status, res.Error));
        res = await c.Put("/admin/containers/toolbox", ContainersCtx.Body(Changed(s => s["mounts"]!.AsArray().Add(CJ.Obj("""{"type":"bind","source":"/etc","destination":"/host"}""")))));
        Assert.Equal(400, res.Status);
        res = await c.Put("/admin/containers/toolbox", ContainersCtx.Body(Changed(s => s["capAdd"] = JsonNode.Parse("""["NET_ADMIN","SYS_ADMIN"]"""))));
        Assert.Equal((400, "capAdd needs the allowPrivileged setting"), (res.Status, res.Error));
        res = await c.Put("/admin/containers/toolbox", ContainersCtx.Body(Changed(s => s["privileged"] = true)));
        Assert.Equal((400, "privileged needs the allowPrivileged setting"), (res.Status, res.Error));
        res = await c.Put("/admin/containers/toolbox", ContainersCtx.Body(Changed(s => s["securityOpt"] = JsonNode.Parse("""["no-new-privileges","seccomp=unconfined"]"""))));
        Assert.Equal("securityOpt needs the allowPrivileged setting", res.Error);
        res = await c.Put("/admin/containers/toolbox", ContainersCtx.Body(Changed(s => s["devices"] = JsonNode.Parse("""[{"host":"/dev/x"}]"""))));
        Assert.Equal("devices needs the allowPrivileged setting", res.Error);
        res = await c.Put("/admin/containers/toolbox", ContainersCtx.Body(Changed(s =>
        {
            s["networkMode"] = "host";
            s.Remove("networks");
        })));
        Assert.Equal("networkMode needs the allowPrivileged setting", res.Error);
    }

    [Fact]
    public async Task Checks_APrivilegedContainerStaysPrivilegedWhenItsSpecIsSentBackUnchanged_WithAllowPrivilegedTurnedOffAfterwards()
    {
        await using var c = await ContainersCtx.Start(With(s => s with { AllowPrivileged = true }));
        var created = await c.Create(CJ.Obj("""{"name":"priv","image":"nginx:1.27","privileged":true,"networkMode":"host","pidMode":"host"}"""));
        Assert.Equal("done", created["state"]!.ToString());
        c.Settings(s => s with { AllowPrivileged = false });
        var spec = await c.SpecOf("priv");
        CJ.AssertHas(spec, """{"privileged":true,"networkMode":"host","pidMode":"host"}""");
        // in place, still allowed; a recreate is not (it has powers over the host)
        var op = await c.Edit("priv", s => s["memoryBytes"] = 67108864);
        Assert.True(op["state"]!.ToString() == "done", op["error"]?.ToString());
        var recreate = (JsonObject)spec.DeepClone();
        recreate["env"] = JsonNode.Parse("""["A=1"]""");
        var res = await c.Put("/admin/containers/priv", ContainersCtx.Body(recreate));
        Assert.Equal((400, "env needs the allowPrivileged setting"), (res.Status, res.Error));
        Assert.Single(c.Engine.Calls("POST", "/containers/create"));
        // adding another one is refused
        var more = (JsonObject)spec.DeepClone();
        more["ipcMode"] = "host";
        res = await c.Put("/admin/containers/priv", ContainersCtx.Body(more));
        Assert.Equal("ipcMode needs the allowPrivileged setting", res.Error);
    }

    [Fact]
    public async Task Checks_HiddenIs404_ProtectedAndStackContainersAre409WithTheReason_AnUnknownOneIs404()
    {
        await using var c = await ContainersCtx.Start(With(s => s with { Hide = ["internal-*"], Protect = ["postgres*"] }));
        static object Body(string image) => new { spec = new { image } };
        var res = await c.Put("/admin/containers/internal-agent", Body("qodalis/agent:1"));
        Assert.Equal((404, "no such container: internal-agent"), (res.Status, res.Error));
        res = await c.Put("/admin/containers/postgres-prod", Body("postgres:17"));
        Assert.Equal((409, "container postgres-prod is protected"), (res.Status, res.Error));
        res = await c.Put("/admin/containers/web", Body("nginx:1.27"));
        Assert.Equal((409, "container web belongs to stack shop; change the stack's compose file"), (res.Status, res.Error));
        res = await c.Put("/admin/containers/aa11bb", Body("nginx:1.27"));
        Assert.Equal((400, "more than one container matches aa11bb"), (res.Status, res.Error));
        res = await c.Put("/admin/containers/nope", Body("nginx:1.27"));
        Assert.Equal(404, res.Status);
        res = await c.Put("/admin/containers/toolbox", new { spec = new { image = "alpine:3.20", cpus = 5000 } });
        Assert.Equal((400, "cpus must be 0 (no limit) or a number from 0.01 to 1024"), (res.Status, res.Error));
    }

    [Fact]
    public async Task Checks_ANewNameThatAPatternWouldHideOrProtect_OrThatExists_Is409()
    {
        await using var c = await ContainersCtx.Start(With(s => s with { Hide = ["internal-*"] }));
        var spec = await c.SpecOf("toolbox");
        var renamed = (JsonObject)spec.DeepClone();
        renamed["name"] = "internal-box";
        var res = await c.Put("/admin/containers/toolbox", ContainersCtx.Body(renamed));
        Assert.Equal((409, "container internal-box would be hidden or protected"), (res.Status, res.Error));
        renamed = (JsonObject)spec.DeepClone();
        renamed["name"] = "web";
        res = await c.Put("/admin/containers/toolbox", ContainersCtx.Body(renamed));
        Assert.Equal((409, "a container named web already exists"), (res.Status, res.Error));
        // its own name is not a conflict
        Assert.Equal(202, (await c.Put("/admin/containers/toolbox", ContainersCtx.Body(spec))).Status);
    }

    [Fact]
    public async Task Checks_ASpecWithoutANameKeepsTheContainersName()
    {
        await using var c = await ContainersCtx.Start();
        var op = await c.Edit("toolbox", s =>
        {
            s.Remove("name");
            s["workdir"] = "/srv";
        });
        Assert.Equal("toolbox", op["result"]!["container"]!["name"]!.ToString());
        Assert.Equal("name=toolbox-next-000001", Query(c.Engine.Calls("POST", "/containers/create")[0]));
    }

    // ---------------------------------------------------------------------------------------------------------------
    // contract amendments

    [Fact]
    public async Task Amendment1_AFieldLeftOutOfAnEditMeansTheImagesOrEnginesDefault()
    {
        await using var c = await ContainersCtx.Start(With(s => s with { AllowPrivileged = true }));
        await c.Edit("toolbox", s =>
        {
            foreach (var key in new[] { "command", "user", "workdir", "memoryBytes", "cpus", "restartPolicy", "maxRetries", "labels", "ports", "tty", "dns" }) s.Remove(key);
        });
        var body = c.Engine.Calls("POST", "/containers/create")[0].Body!.AsObject();
        // the image's command, user and workdir apply again: nothing is sent for them, and the old container's values are not carried over
        foreach (var key in new[] { "Cmd", "User", "WorkingDir", "Tty" }) Assert.False(body.ContainsKey(key), key);
        Assert.Null(body["Labels"]);
        var host = body["HostConfig"]!.AsObject();
        foreach (var key in new[] { "Memory", "NanoCpus", "RestartPolicy", "PortBindings", "Dns" }) Assert.False(host.ContainsKey(key), key);
        // only what a spec cannot express is kept
        CJ.AssertHas(host, """{"OomKillDisable":true,"GroupAdd":["audio"]}""");
        var fresh = await c.SpecOf("toolbox");
        Assert.False(fresh.ContainsKey("memoryBytes"));
        Assert.False(fresh.ContainsKey("workdir"));
    }

    [Fact]
    public async Task Amendment1_ALimitLeftOutIsRemoved_TheContainerIsRecreatedWithoutIt_TheOldValuesAreGoneFromTheNewSpec()
    {
        await using var c = await ContainersCtx.Start();
        var op = await c.Edit("toolbox", s =>
        {
            s["memoryBytes"] = 0;
            s["cpus"] = 0;
            s.Remove("pidsLimit");
            s.Remove("cpuShares");
        });
        Assert.Equal("recreated toolbox", op["message"]!.ToString());
        var host = c.Engine.Calls("POST", "/containers/create")[0].Body!["HostConfig"]!.AsObject();
        foreach (var key in new[] { "Memory", "NanoCpus", "PidsLimit", "CpuShares" }) Assert.False(host.ContainsKey(key), key);
        var spec = await c.SpecOf("toolbox");
        foreach (var key in new[] { "memoryBytes", "cpus", "pidsLimit", "cpuShares" }) Assert.False(spec.ContainsKey(key), key);
    }

    [Fact]
    public async Task Amendment2_ABindMountTheContainerAlreadyHasIsKeptWithoutTheBindMountsCheck_ANewOrChangedSourceIsChecked()
    {
        await using var c = await ContainersCtx.Start(With(s => s with { BindMounts = ["/data"] }));
        // toolbox has /srv/tools -> /srv/tools (read-only), outside the allowed folders: sending it back is fine
        var kept = await c.Edit("toolbox", s => s["env"] = new JsonArray(s["env"]!.AsArray().Select(e => (JsonNode?)JsonValue.Create(e!.ToString())).Append(JsonValue.Create("X=1")).ToArray()));
        Assert.Equal("done", kept["state"]!.ToString());
        var spec = await c.SpecOf("toolbox");
        var bind = spec["mounts"]!.AsArray().First(m => m!["type"]!.ToString() == "bind")!.AsObject();
        JsonObject WithMounts(Func<List<JsonNode>, List<JsonNode>> change)
        {
            var copy = (JsonObject)spec.DeepClone();
            copy["mounts"] = new JsonArray(change(spec["mounts"]!.AsArray().Select(m => m!.DeepClone()).ToList()).ToArray());
            return copy;
        }
        JsonNode Bind(Action<JsonObject> change)
        {
            var copy = (JsonObject)bind.DeepClone();
            change(copy);
            return copy;
        }
        bool IsBind(JsonNode m) => m["type"]!.ToString() == "bind";
        // the same destination from another source, a second destination of the same source, and a widened mount are new
        var res = await c.Put("/admin/containers/toolbox", ContainersCtx.Body(WithMounts(m => [.. m.Where(x => !IsBind(x)), Bind(b => b["source"] = "/srv/other")])));
        Assert.Equal((400, "bind mount /srv/other is outside the allowed folders"), (res.Status, res.Error));
        res = await c.Put("/admin/containers/toolbox", ContainersCtx.Body(WithMounts(m => [.. m, Bind(b => b["destination"] = "/elsewhere")])));
        Assert.Equal((400, "bind mount /srv/tools is outside the allowed folders"), (res.Status, res.Error));
        res = await c.Put("/admin/containers/toolbox", ContainersCtx.Body(WithMounts(m => [.. m.Where(x => !IsBind(x)), Bind(b => b["readOnly"] = false)])));
        Assert.Equal(400, res.Status);
        // a source inside an allowed folder is fine
        res = await c.Put("/admin/containers/toolbox", ContainersCtx.Body(WithMounts(m => [.. m, CJ.Obj("""{"type":"bind","source":"/data/x","destination":"/x"}""")])));
        Assert.Equal(202, res.Status);
    }

    [Fact]
    public async Task Amendment4_AFractionalHealthCheckIsAcceptedByCreateAndReadBackInSeconds()
    {
        await using var c = await ContainersCtx.Start();
        var op = await c.Create(CJ.Obj("""{"name":"hc","image":"nginx:1.27","healthcheck":{"test":["CMD-SHELL","true"],"intervalSeconds":0.5,"timeoutSeconds":2.5,"retries":3}}"""), new { start = false });
        Assert.True(op["state"]!.ToString() == "done", op["error"]?.ToString());
        J.Eq("""{"test":["CMD-SHELL","true"],"intervalSeconds":0.5,"timeoutSeconds":2.5,"retries":3}""", (await c.SpecOf("hc"))["healthcheck"]);
    }

    [Fact]
    public async Task Amendment_TheMaskedValueSentBackKeepsTheValueOnEdit_AlsoWhenTheEnvOrderChanges()
    {
        await using var c = await ContainersCtx.Start();
        await c.Edit("toolbox", s =>
        {
            s["env"] = JsonNode.Parse("""["LOG_LEVEL=debug","API_KEY=••••••"]""");
            s["workdir"] = "/x";
        });
        Assert.Equal(["LOG_LEVEL=debug", "API_KEY=very-secret"], CJ.Strings(c.Engine.Calls("POST", "/containers/create")[0].Body!["Env"]));
    }

    [Fact]
    public async Task Amendment3_GetComposeAlwaysAnswersBindMountsAndAllowPrivileged()
    {
        await using var c = await ContainersCtx.Start(With(s => s with { BindMounts = ["/srv/a/"], AllowPrivileged = true }));
        const string policy = "\"bindMounts\":[\"/srv/a\"],\"allowPrivileged\":true";
        CJ.AssertHas((await c.Get("/compose")).Body, $$"""{"available":true,{{policy}} }""");
        Assert.Equal(404, (await c.Get("/compose?host=other")).Status);
        c.Settings(s => s with { Hosts = new Dictionary<string, DockerHostConfig?> { ["other"] = new DockerHostConfig { Endpoint = c.Engine.Endpoint } } });
        var roots = $"[\"{c.H.ComposeRoot}\"]";
        J.Eq($$"""{"available":false,"roots":{{roots}},"error":"compose is not enabled for host other",{{policy}} }""", (await c.Get("/compose?host=other")).Body);
        c.Settings(s => s with { ComposeCommand = "/nonexistent/docker compose" });
        CJ.AssertHas((await c.Get("/compose")).Body, $$"""{"available":false,"error":"the docker compose CLI was not found on this server",{{policy}} }""");
        c.Settings(s => s with { ComposeRoots = [], AllowPrivileged = false });
        J.Eq("""{"available":false,"roots":[],"error":"no composeRoots are set","bindMounts":["/srv/a"],"allowPrivileged":false}""", (await c.Get("/compose")).Body);
    }
}
