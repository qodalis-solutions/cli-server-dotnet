using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Plugin.Docker;

namespace Qodalis.Server.Tests.Docker;

/// <summary>
/// The rules the review added (the port of Node's <c>docker-review.test.ts</c>, the REST, service and MCP parts): the
/// sign-in rule, bounds on stats, pulls that fail or are limited, hidden containers in events, TLS files, long log
/// lines, container names, the networks prune, <c>stacks down</c> with hidden containers, exit codes and the audit of
/// refusals. The terminal-command parts (the sign-in text after <c>Error: </c>, the session block) belong to the commands.
/// </summary>
public sealed class DockerReviewTests
{
    private static async Task<(DockerHarness H, DockerApi Api)> Start(DockerHarnessOptions? options = null)
    {
        var h = await DockerHarness.StartAsync(options);
        return (h, new DockerApi(h));
    }

    private static DockerHarnessOptions With(Func<DockerSettings, DockerSettings> settings, FakeEngine.Options? engine = null) => new() { Settings = settings, Engine = engine };

    // ---- the sign-in rule ----

    [Fact]
    public void TheSignInText_IsInTheContract() =>
        Assert.Equal("the Docker plugin needs a protected server (sign-in); see its allowUnprotected setting", DockerService.UnprotectedText);

    [Fact]
    public async Task AnUnprotectedServer_RefusesEveryRouteWith403_UnlessAllowUnprotectedIsOn_ReadPerCall()
    {
        var (h, api) = await Start(With(s => s with { AllowUnprotected = false }));
        await using var _ = h;
        foreach (var res in new[]
                 {
                     await api.Get("/containers"), await api.Get("/hosts"), await api.Post("/containers/web/restart"),
                     await api.Post("/exec/web", new { command = new[] { "ls" } }), await api.Del("/admin/volumes/old_data"),
                 })
            Assert.Equal((403, DockerService.UnprotectedText), (res.Status, res.Error));
        Assert.Empty(h.Engine.Requests); // nothing reached the engine
        Assert.Empty((await h.AuditAsync()).Where(a => a.Event.StartsWith("docker.")));
        h.Settings = h.Settings with { AllowUnprotected = true };
        Assert.Equal(200, (await api.Get("/containers")).Status);
    }

    [Fact]
    public async Task ASignedInCaller_IsServedWithoutTheSetting_AProtectedServer()
    {
        var (h, api) = await Start(new DockerHarnessOptions { Protect = true, Settings = s => s with { AllowUnprotected = false } });
        await using var _ = h;
        var token = await h.Users.UserWithPermissionsAsync(await h.Users.RootTokenAsync(), "ops", "commands:execute", "docker:read", "docker:manage");
        Assert.Equal(200, (await api.Get("/containers", token)).Status);
        Assert.Equal(200, (await api.Post("/containers/web/restart", null, token)).Status);
        Assert.Equal("ops", (await h.AuditAsync()).First(a => a.Event.StartsWith("docker.")).Username);
    }

    [Fact]
    public async Task McpTools_AnswerTheSameError()
    {
        await using var h = await DockerHarness.StartAsync(new DockerHarnessOptions { Mcp = true, Settings = s => s with { AllowUnprotected = false } });
        foreach (var (name, args) in new (string, object)[] { ("docker_list_containers", new { }), ("docker_stop", new { container = "web" }), ("docker_exec", new { container = "web", command = new[] { "ls" } }) })
        {
            var body = await Mcp.RpcAsync(h.Client, "tools/call", new { name, arguments = args });
            Assert.Contains(DockerService.UnprotectedText, body.GetRawText());
            Assert.True(!body.TryGetProperty("result", out var result) || result.GetProperty("isError").GetBoolean());
        }
        Assert.Empty(h.Engine.Requests);
    }

    // ---- stats bounds ----

    [Fact]
    public async Task Stats_MoreThan100IdsIs400_TheSameContainerNamedTwiceIsSampledOnce()
    {
        var (h, api) = await Start();
        await using var _ = h;
        var many = string.Join(',', Enumerable.Range(0, 101).Select(i => $"c{i}"));
        Assert.Equal("too many ids (100 at most)", (await api.Get($"/stats?ids={many}")).Error);
        var res = await api.Get("/stats?ids=web,aa11bb2,web");
        Assert.Equal(200, res.Status);
        Assert.Equal(["web"], J.Strings(res["stats"], "name"));
        // one container list for the three references, two samples of the one container
        Assert.Single(h.Engine.Calls("GET", "/containers/json"));
        Assert.Equal(2, h.Engine.Calls("GET", "/containers/").Count(r => r.Path.EndsWith("/stats")));
    }

    [Fact]
    public async Task Stats_AtMost10ContainersAreSampledAtATime_WithIdsAndWithout()
    {
        var (h, api) = await Start(With(s => s, new FakeEngine.Options { CloneRunning = 24, StatsDelayMs = 15 }));
        await using var _ = h;
        var all = (await api.Get("/stats"))["stats"]!.AsArray();
        Assert.Equal(6 + 24, all.Count); // the running containers of the fixtures (6 incl. the hidden one) and the clones
        Assert.InRange(h.Engine.StatsPeak, 2, 10);
        h.Engine.StatsPeak = 0;
        var ids = string.Join(',', Enumerable.Range(1, 24).Select(i => $"clone-{i}"));
        Assert.Equal(24, (await api.Get($"/stats?ids={ids}"))["stats"]!.AsArray().Count);
        Assert.InRange(h.Engine.StatsPeak, 0, 10);
    }

    // ---- pulls ----

    [Fact]
    public async Task APull_WhoseConnectionDropsBeforeTheEndOfTheStreamFails()
    {
        var (h, api) = await Start(new DockerHarnessOptions { Engine = new FakeEngine.Options { PullDrops = true } });
        await using var _ = h;
        var id = (await api.Post("/images/pull", new { image = "busybox:musl" }))["operation"]!["id"]!.ToString();
        await DockerApi.UntilAsync(async () => (await api.Get($"/operations/{id}"))["operation"]!["state"]!.ToString() == "failed");
        Assert.Equal("the engine closed the connection before the pull ended", (await api.Get($"/operations/{id}"))["operation"]!["error"]!.ToString());
        await DockerHarness.UntilAsync(() => h.AuditAsync().Result.Any(a => a.Event == "docker.image.pull"));
        var entry = (await h.AuditAsync()).Last(a => a.Event == "docker.image.pull");
        Assert.Equal("the engine closed the connection before the pull ended", entry.Properties!["error"]);
    }

    [Fact]
    public async Task AnEngineThatGoesSilent_FailsThePull_AfterPullSilence()
    {
        var (h, api) = await Start(new DockerHarnessOptions { Engine = new FakeEngine.Options { PullSilent = true }, PullSilence = TimeSpan.FromMilliseconds(150) });
        await using var _ = h;
        var id = (await api.Post("/images/pull", new { image = "busybox:musl" }))["operation"]!["id"]!.ToString();
        await DockerApi.UntilAsync(async () => (await api.Get($"/operations/{id}"))["operation"]!["state"]!.ToString() == "failed");
        Assert.StartsWith("the engine sent nothing for ", (await api.Get($"/operations/{id}"))["operation"]!["error"]!.ToString());
    }

    [Fact]
    public async Task AtMost5OperationsRunAtOnce_TheSixthIs409()
    {
        var (h, api) = await Start();
        await using var _ = h;
        h.Engine.HoldPulls();
        for (var i = 0; i < 5; i++) Assert.Equal(202, (await api.Post("/images/pull", new { image = "busybox:musl" })).Status);
        var sixth = await api.Post("/images/pull", new { image = "busybox:musl" });
        Assert.Equal((409, "too many operations are running (5 at most)"), (sixth.Status, sixth.Error));
        Assert.Equal(409, (await api.Post("/stacks/jobs/pull")).Status);
        h.Engine.ReleasePulls();
        await DockerApi.UntilAsync(async () => J.Strings((await api.Get("/operations"))["operations"], "state").All(s => s != "running"));
        Assert.Equal(202, (await api.Post("/images/pull", new { image = "busybox:musl" })).Status);
    }

    // ---- events ----

    [Fact]
    public async Task Events_DropTheEventsOfOtherTypesThatNameAHiddenContainerInTheirAttributes()
    {
        var (h, api) = await Start(With(s => s with { Hide = ["internal-*"] }));
        await using var _ = h;
        static List<string> Kinds(DockerRes r) => (r["events"] as JsonArray)!.Select(e => $"{e!["type"]}:{e["action"]}").ToList();
        Assert.DoesNotContain("network:connect", Kinds(await api.Get("/events?since=86400")));
        h.Settings = h.Settings with { Hide = [] };
        Assert.Contains("network:connect", Kinds(await api.Get("/events?since=86400")));
    }

    // ---- TLS files ----

    [Fact]
    public async Task AnUnreadableTlsFile_IsCannotReadTheTlsFilesOfTheHost_WithNoPath()
    {
        var (h, api) = await Start();
        await using var _ = h;
        h.Settings = h.Settings with
        {
            Hosts = new Dictionary<string, DockerHostConfig?> { ["remote"] = new() { Endpoint = "tcp://127.0.0.1:2376", TlsCa = "/nope/ca.pem", TlsCert = "/nope/cert.pem", TlsKey = "/nope/key.pem" } },
        };
        var hosts = (await api.Get("/hosts"))["hosts"]!;
        Assert.Equal(("remote", false, "cannot read the TLS files of remote"), (hosts[1]!["name"]!.ToString(), hosts[1]!["reachable"]!.GetValue<bool>(), hosts[1]!["error"]!.ToString()));
        var res = await api.Get("/containers?host=remote");
        Assert.Equal((502, "cannot read the TLS files of remote"), (res.Status, res.Error));
        Assert.DoesNotContain("/nope", hosts.ToJsonString() + res.Body!.ToJsonString());
        Assert.Equal(8, (await api.Get("/containers"))["containers"]!.AsArray().Count);
    }

    // ---- logs and names ----

    [Fact]
    public async Task ALineLongerThan16Kb_IsCutAndEndsWithAnEllipsis()
    {
        var (h, api) = await Start(new DockerHarnessOptions { Engine = new FakeEngine.Options { LongLogLine = 20_000 } });
        await using var _ = h;
        var lines = (await api.Get("/containers/web/logs?tail=2000"))["lines"] as JsonArray;
        var longLine = lines!.First(l => l!["text"]!.ToString().StartsWith("xxxx"))!;
        Assert.Equal(new string('x', 16 * 1024) + "…", longLine["text"]!.ToString());
        Assert.All(lines!, l => Assert.True(l!["text"]!.ToString().Length <= 16 * 1024 + 1));
    }

    [Fact]
    public void TheContainerName_IsTheEntryOfNamesWithASingleSlash()
    {
        static string Name(string json) => DockerShapes.ContainerName(JsonNode.Parse(json));
        Assert.Equal("web", Name("""{"Names":["/other/alias","/web"]}"""));
        Assert.Equal("web", Name("""{"Names":["/web","/db/web"]}"""));
        Assert.Equal("only", Name("""{"Names":["/only"]}"""));
        Assert.Equal("a/b", Name("""{"Names":["/a/b"]}""")); // nothing better to show
        Assert.Equal("inspected", Name("""{"Name":"/inspected"}"""));
    }

    // ---- networks prune ----

    private static FakeEngine.Options SchedulerStopped => new() { ContainerOverrides = new() { ["scheduler"] = new() { ["State"] = "exited" } } };

    [Fact]
    public async Task NetworksPrune_RemovesTheUnusedCustomNetworksItself_LeavingThoseAHiddenOrProtectedContainerIsOn()
    {
        var (h, api) = await Start(new DockerHarnessOptions { Engine = SchedulerStopped });
        await using var _ = h;
        // jobs_default: scheduler stopped, worker stopped: no running container; backnet: nobody; lan (macvlan): only the stopped scheduler
        J.Eq("""{"removed":["backnet","jobs_default","lan"]}""", (await api.Post("/admin/networks/prune")).Body);
        Assert.Empty(h.Engine.Calls("POST", "/networks/prune"));
        Assert.Equal(3, h.Engine.Calls("DELETE", "/networks/").Count);
        foreach (var settings in new Func<DockerSettings, DockerSettings>[] { s => s with { Protect = ["worker"] }, s => s with { Hide = ["worker"] } })
        {
            var (t, tApi) = await Start(With(settings, SchedulerStopped));
            await using var __ = t;
            J.Eq("""{"removed":["backnet","lan"]}""", (await tApi.Post("/admin/networks/prune")).Body);
        }
    }

    [Fact]
    public async Task NetworksPrune_ANetworkWithARunningContainerStays()
    {
        var (h, api) = await Start();
        await using var _ = h;
        J.Eq("""{"removed":["backnet"]}""", (await api.Post("/admin/networks/prune")).Body);
    }

    // ---- stacks down ----

    [Fact]
    public async Task StacksDown_AProtectedContainerRunningOrNotRefusesTheWholeDown_Audited()
    {
        var (h, api) = await Start(With(s => s with { Protect = ["worker"] }));
        await using var _ = h;
        Assert.Equal(409, (await api.Post("/admin/stacks/jobs/down")).Status);
        Assert.Empty(h.Engine.Calls("DELETE", "/containers/"));
        var entry = (await h.AuditAsync()).First(a => a.Event == "docker.stack.down");
        Assert.Equal("container worker is protected", entry.Properties!["error"]);
    }

    [Fact]
    public async Task StacksDown_WithHiddenContainersInTheStackTheyAndTheStacksNetworksAreLeftAlone()
    {
        // jobs has no compose file: the Engine API way
        var (h, api) = await Start(With(s => s with { Hide = ["worker"] }));
        await using var _ = h;
        var res = await api.Post("/admin/stacks/jobs/down");
        Assert.Equal(200, res.Status);
        J.Eq("""{"ok":true,"removedContainers":["scheduler"],"removedNetworks":[],"errors":[]}""", res.Body);
        Assert.Empty(h.Engine.Calls("DELETE", "/networks/"));
        // without hidden containers the networks go
        var (t, tApi) = await Start();
        await using var __ = t;
        Assert.Equal(["jobs_default"], J.Strings((await tApi.Post("/admin/stacks/jobs/down"))["removedNetworks"]));
    }

    // ---- exit codes ----

    [Fact]
    public async Task TheOneOffExec_ReadsTheExitCodeOnceTheEngineSaysTheExecStopped_Polled()
    {
        var (h, api) = await Start(new DockerHarnessOptions { Engine = new FakeEngine.Options { ExecRunningPolls = 3 } });
        await using var _ = h;
        var res = await api.Post("/exec/web", new { command = new[] { "sh", "-c", "exit 3" } });
        Assert.Equal(200, res.Status);
        Assert.Equal(3, res["exitCode"]!.GetValue<int>());
        Assert.Equal(4, h.Engine.Calls("GET", "/exec/").Count);
    }

    // ---- refusals are audited ----

    private static async Task<List<(string Event, string? Target, object? Error)>> DockerAudit(DockerHarness h) =>
        (await h.AuditAsync()).Where(a => a.Event.StartsWith("docker.")).Select(a => (a.Event, a.Target, a.Properties?.GetValueOrDefault("error"))).ToList();

    [Fact]
    public async Task ProtectedAndReadOnlyRefusalsOfEveryKindOfChange_WriteAnEntryWithTheError()
    {
        var (h, api) = await Start(With(s => s with { Protect = ["postgres*"] }));
        await using var _ = h;
        await api.Post("/containers/postgres-prod/restart");
        await api.Del("/admin/containers/postgres-prod");
        await api.Post("/exec/postgres-prod", new { command = new[] { "ls" } });
        const string protectedText = "container postgres-prod is protected";
        Assert.Equal(
            [
                ("docker.container.restart", "docker:local/container/postgres-prod", (object?)protectedText),
                ("docker.container.remove", "docker:local/container/postgres-prod", protectedText),
                ("docker.exec.run", "docker:local/container/postgres-prod", protectedText),
            ],
            (await DockerAudit(h)).Select(a => (a.Event, a.Target, a.Error)).ToList());
        await h.Services.GetRequiredService<Qodalis.Server.Abstractions.Audit.IAuditStore>().ClearAsync();
        h.Settings = h.Settings with { ReadOnly = true };
        await api.Post("/images/pull", new { image = "busybox:musl" });
        await api.Post("/admin/volumes", new { name = "qd-v" });
        await api.Post("/admin/networks/prune");
        await api.Post("/admin/stacks/jobs/down");
        await api.Post("/stacks/jobs/pull");
        const string ro = "the Docker plugin is read-only";
        Assert.Equal(
            [("docker.image.pull", ro), ("docker.volume.create", ro), ("docker.networks.prune", ro), ("docker.stack.down", ro), ("docker.stack.pull", ro)],
            (await DockerAudit(h)).Select(a => (a.Event, a.Error?.ToString())).ToList());
    }
}
