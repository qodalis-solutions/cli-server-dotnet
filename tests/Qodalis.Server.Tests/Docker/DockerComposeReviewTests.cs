using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Docker;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests.Docker;

/// <summary>
/// The compose review findings of the Docker plugin (the port of Node's <c>docker-compose-review.test.ts</c>): the host as
/// docker's global flags and the minimal environment of the CLI (H1, H2), <c>composeHosts</c> (H2), stack folders that are
/// real folders (M1), a project whose containers are all hidden (M2), the compose log only for docker:admin (M3), usable
/// roots (M4), <c>volumes</c> without a file (L1), the mode of a replaced file (L2), the cap of a line that never ends (L3),
/// shared version checks and one <c>up</c> at a time (L4), the real path given to the CLI (L6), stopping the CLI processes
/// with the plugin (L7) and <c>--host</c> before <c>exec</c> (E1).
/// </summary>
public sealed class DockerComposeReviewTests : ComposeTestBase
{
    // ---- H1 ----

    [Fact]
    public async Task H1_TheDefaultUnixSocketIsAHostFlagToo_DockerHostDockerContextAndComposeFileOfTheServerNeverReachTheQd()
    {
        var (h, api) = await Start(new DockerHarnessOptions { Unix = true });
        h.Env["DOCKER_HOST"] = "tcp://evil.example:2375";
        h.Env["DOCKER_CONTEXT"] = "evil";
        h.Env["COMPOSE_FILE"] = "/etc/evil.yml";
        h.Env["TEST_SECRET"] = "leak";
        Assert.Equal(202, (await api.Post("/admin/stacks/analytics/up", new { })).Status);
        await WaitOp(api, "op-1");
        var call = UpCalls(h)[0];
        Assert.Equal(["--host", h.Engine.Endpoint], call.Args.Take(2));
        Assert.StartsWith("unix://", h.Engine.Endpoint);
        Assert.Equal(["", "", "", ""], [call.Env["DOCKER_HOST"], call.Env["DOCKER_CONTEXT"], call.Env["COMPOSE_FILE"], call.Env["TEST_SECRET"]]);
        // the version check goes to the same engine
        Assert.Equal(["--host", h.Engine.Endpoint], h.ComposeCalls().First(c => c.Has("version")).Args.Take(2));
    }

    [Fact]
    public async Task H1_DockerComposeNoGlobalFlagsGetsDockerHostOfTheHost_NeverTheServers()
    {
        var root = Folder();
        var script = Path.Combine(root, "docker-compose");
        File.WriteAllText(script, $"#!/bin/sh\nexec {DockerHarness.FakeCompose} \"$@\"\n");
        MakeExecutable(script);
        var (h, api) = await Start(With(s => s with { ComposeRoots = [root], ComposeCommand = script }, unix: true));
        h.Env["DOCKER_HOST"] = "tcp://evil.example:2375";
        StackFile(root, "one");
        Assert.Equal(202, (await api.Post("/admin/stacks/one/up", new { })).Status);
        await WaitOp(api, "op-1");
        var call = UpCalls(h)[0];
        Assert.Equal("--project-name=one", call.Args[0]);
        Assert.Equal(h.Engine.Endpoint, call.Env["DOCKER_HOST"]);
    }

    // ---- H2 ----

    [Fact]
    public async Task H2_OnlyPathHomeUserLangTmpdirTheNamesOfComposeEnvAndTheThreeFixedVariables_DockerAndComposeNamesInComposeEnvAreIgnored()
    {
        var (h, api) = await Start();
        h.Env["TEST_LISTED"] = "yes";
        h.Env["TEST_SECRET"] = "no";
        h.Env["COMPOSE_FILE"] = "/x.yml";
        h.Env["DOCKER_CONTEXT"] = "x";
        h.Settings = h.Settings with { ComposeEnv = ["FAKE_COMPOSE_LOG", "TEST_LISTED", "COMPOSE_FILE", "DOCKER_CONTEXT", "docker_host", "not a name"] };
        Assert.Equal(202, (await api.Post("/admin/stacks/analytics/up", new { })).Status);
        await WaitOp(api, "op-1");
        var env = UpCalls(h)[0].Env;
        Assert.Equal(("yes", "", "", "", "1", "1", "false"), (env["TEST_LISTED"], env["TEST_SECRET"], env["COMPOSE_FILE"], env["DOCKER_CONTEXT"], env["NO_COLOR"], env["COMPOSE_INTERACTIVE_NO_CLI"], env["COMPOSE_MENU"]));
        Assert.Equal(Environment.GetEnvironmentVariable("PATH"), env["PATH"]);
        Assert.Equal(Environment.GetEnvironmentVariable("HOME") ?? "", env["HOME"]);
    }

    [Fact]
    public async Task H2_ComposeHosts_WriteUpComposeDownAndDeleteAre409ForAnotherHost_GetComposeSaysSo_TheEngineApiWayOfDownStillWorks()
    {
        var (h, api) = await Start();
        h.Settings = h.Settings with { Hosts = new Dictionary<string, DockerHostConfig?> { ["other"] = new DockerHostConfig { Endpoint = h.Engine.Endpoint } } };
        J.Eq($$"""{"available":false,"roots":["{{h.ComposeRoot}}"],"error":"compose is not enabled for host other","bindMounts":[],"allowPrivileged":false}""", (await api.Get("/compose?host=other")).Body);
        foreach (var res in new[]
                 {
                     await api.Put("/admin/stacks/newone/compose?host=other", new { content = "services: {}\n" }),
                     await api.Post("/admin/stacks/analytics/up?host=other", new { }),
                     await api.Del("/admin/stacks/analytics/compose?host=other"),
                 })
            Assert.Equal((409, "compose is not enabled for host other"), (res.Status, res.Error));
        Assert.False(Directory.Exists(Path.Combine(h.ComposeRoot, "newone")));
        Assert.Empty(NonVersionCalls(h));
        // jobs has no compose file: down through the Engine API, on any host
        var down = await api.Post("/admin/stacks/jobs/down?host=other", new { });
        Assert.Equal(200, down.Status);
        Assert.Equal(["scheduler", "worker"], J.Strings(down["removedContainers"]));
        // listed: served
        h.Settings = h.Settings with { ComposeHosts = ["local", "other"] };
        Assert.True((await api.Get("/compose?host=other"))["available"]!.GetValue<bool>());
        Assert.Equal(202, (await api.Post("/admin/stacks/analytics/up?host=other", new { })).Status);
    }

    // ---- M1 ----

    [Fact]
    public async Task M1_ALinkIsNoStack_NotDiscovered_NoUp_NoDelete_NoWrite()
    {
        var root = Folder();
        var elsewhere = Folder();
        StackFile(elsewhere, "real");
        StackFile(root, "plain");
        Directory.CreateSymbolicLink(Path.Combine(root, "linked"), Path.Combine(elsewhere, "real")); // a link to a folder outside the root
        Directory.CreateSymbolicLink(Path.Combine(root, "alias"), Path.Combine(root, "plain")); // a link to a folder inside the root
        var (h, api) = await Start(With(s => s with { ComposeRoots = [root, elsewhere] }));
        var list = await api.Get("/stacks");
        Assert.Equal(200, list.Status);
        var names = J.Strings(new JsonArray(list.Body!["stacks"]!.AsArray().Where(s => s!["state"]!.ToString() == "down").Select(s => (JsonNode)s!["name"]!.ToString()).ToArray()));
        Assert.Contains("plain", names);
        Assert.Contains("real", names); // directly under the second root
        Assert.DoesNotContain("linked", names);
        Assert.DoesNotContain("alias", names);
        Assert.Equal(404, (await api.Get("/stacks/linked")).Status);
        Assert.Equal(404, (await api.Get("/stacks/alias")).Status);
        foreach (var name in new[] { "linked", "alias" })
        {
            var up = await api.Post($"/admin/stacks/{name}/up", new { });
            Assert.Equal((name, 400, $"stack {name} has no compose file under composeRoots"), (name, up.Status, up.Error));
            Assert.Equal((name, 404), (name, (await api.Del($"/admin/stacks/{name}/compose")).Status));
            Assert.Equal((name, 400), (name, (await api.Put($"/admin/stacks/{name}/compose", new { content = "services: {}\n" })).Status));
        }
        Assert.True(File.Exists(Path.Combine(root, "plain", "compose.yaml")));
        Assert.Equal("services: {}\n", File.ReadAllText(Path.Combine(elsewhere, "real", "compose.yaml")));
        Assert.Empty(NonVersionCalls(h));
    }

    // ---- M2 ----

    [Fact]
    public async Task M2_AFolderWhoseProjectHasOnlyHiddenContainersIsNotListed_AndGetStackIs404()
    {
        var root = Folder();
        StackFile(root, "jobs"); // the fixtures' project `jobs`: scheduler and worker
        StackFile(root, "fresh");
        var (_, api) = await Start(With(s => s with { ComposeRoots = [root], Hide = ["scheduler", "worker"] }));
        var stacks = (await api.Get("/stacks")).Body!["stacks"]!;
        Assert.Contains("fresh", J.Strings(stacks, "name"));
        Assert.DoesNotContain("jobs", J.Strings(stacks, "name"));
        Assert.Equal(404, (await api.Get("/stacks/jobs")).Status);
        Assert.Equal("down", (await api.Get("/stacks/fresh"))["stack"]!["state"]!.ToString());
        // visible again: it is the running stack, not a down one
        var (_, visible) = await Start(With(s => s with { ComposeRoots = [root] }));
        Assert.NotEqual("down", J.Find((await visible.Get("/stacks")).Body!["stacks"], "name", "jobs")!["state"]!.ToString());
    }

    // ---- M3 ----

    private async Task<(DockerHarness H, DockerApi Api, string Admin, string Reader)> Readers()
    {
        var (h, api) = await Start(new DockerHarnessOptions { Protect = true, RealEventSockets = true, Settings = s => s with { AllowUnprotected = false } });
        var root = await h.Users.RootTokenAsync();
        var admin = await h.Users.UserWithPermissionsAsync(root, "admin", "commands:execute", "docker:read", "docker:admin");
        var reader = await h.Users.UserWithPermissionsAsync(root, "reader", "commands:execute", "docker:read");
        return (h, api, admin, reader);
    }

    [Fact]
    public async Task M3_GetOperationsBlankLogAndMessageForAReader_TheAdminSeesThem_TheAuditHasTheFixedText()
    {
        var (_, api, admin, reader) = await Readers();
        var up = await api.Post("/admin/stacks/analytics/up", new { }, admin);
        Assert.Equal(202, up.Status);
        var id = up["operation"]!["id"]!.ToString();
        await DockerApi.UntilAsync(async () => (await api.Get($"/operations/{id}", admin))["operation"]!["state"]!.ToString() != "running", 10000);
        var seen = (await api.Get($"/operations/{id}", admin))["operation"]!;
        Assert.NotEmpty(seen["log"]!.AsArray());
        Assert.False(string.IsNullOrEmpty(seen["message"]?.ToString()));
        var read = (await api.Get($"/operations/{id}", reader))["operation"]!;
        Assert.Equal("done", read["state"]!.ToString());
        Assert.Empty(read["log"]!.AsArray());
        Assert.Null(read["message"]);
        var list = (await api.Get("/operations", reader))["operations"]!;
        var mine = J.Find(list, "id", id)!;
        Assert.Empty(mine["log"]!.AsArray());
        Assert.Null(mine["message"]);
        Assert.NotEmpty(J.Find((await api.Get("/operations", admin))["operations"], "id", id)!["log"]!.AsArray());
    }

    [Fact]
    public async Task M3_TheOperationEvent_ThePluginBlanksItForSocketsWithoutDockerAdmin_OneMessagePerSocketNeverTwoForAnAdmin()
    {
        var (h, api, admin, reader) = await Readers();
        async Task<WsSession> Connect(string token) =>
            await WsSession.OpenAsync(h.Users.Host, $"/ws/v1/qd/events?ticket={await h.Users.TicketAsync(token)}");
        await using var adminSocket = await Connect(admin);
        await using var readerSocket = await Connect(reader);
        Assert.Equal(202, (await api.Post("/admin/stacks/analytics/up", new { }, admin)).Status);
        static bool Done(JsonElement m) => WsSession.Type(m) == "docker:operation" && m.GetProperty("state").GetString() == "done";
        await adminSocket.UntilAsync(Done);
        await readerSocket.UntilAsync(Done);
        static List<JsonElement> Operations(WsSession s) => s.Messages.Where(m => WsSession.Type(m) == "docker:operation").ToList();
        var finalAdmin = Operations(adminSocket).Where(Done).ToList();
        Assert.Single(finalAdmin);
        Assert.True(finalAdmin[0].GetProperty("log").GetArrayLength() > 0);
        Assert.Contains(Operations(adminSocket), m => m.TryGetProperty("message", out _));
        foreach (var m in Operations(readerSocket))
        {
            Assert.Equal(0, m.GetProperty("log").GetArrayLength());
            Assert.False(m.TryGetProperty("message", out _));
        }
        Assert.Single(Operations(readerSocket).Where(Done));
    }

    [Fact]
    public async Task M3_DockerStacksUpKeepsShowingTheLogToAnAdmin_AFailedWriteOrUpIsAuditedWithTheFixedText_NeverComposesMessage()
    {
        var (h, api) = await Start();
        var (code, outputs) = await Command(h, "docker stacks up fail-x --file " + StackFile(h.ComposeRoot, "fail-x"));
        Assert.Equal(1, code);
        Assert.Contains("Compose output", Text(outputs));
        Assert.Equal(400, (await api.Put("/admin/stacks/broken/compose", new { content = "services:\n  web:\n    image: INVALID\n" })).Status);
        var audit = (await h.AuditAsync()).Where(e => e.Event.StartsWith("docker.")).ToList();
        var write = audit.First(e => e.Event == "docker.stack.compose.write");
        Assert.Equal("compose exited with code 1", (string)write.Properties!["error"]!);
        Assert.DoesNotContain("INVALID", JsonSerializer.Serialize(audit.Select(a => (a.Details, a.Properties))));
    }

    // ---- M4 ----

    [Fact]
    public async Task M4_ARelativeRootIsIgnored_ANewStackGoesUnderTheFirstRootThatExists_NoFolderIsMadeOutsideARoot()
    {
        var root = Folder();
        var missing = Path.Combine(Folder(), "missing");
        var (_, api) = await Start(With(s => s with { ComposeRoots = ["relative/dir", missing, root] }));
        Assert.Equal([missing, root], J.Strings((await api.Get("/compose"))["roots"]));
        var res = await api.Put("/admin/stacks/newone/compose", new { content = "services: {}\n" });
        Assert.Equal(200, res.Status);
        Assert.True(File.Exists(Path.Combine(root, "newone", "compose.yaml")));
        Assert.False(Directory.Exists(missing));
        Assert.False(Directory.Exists("relative"));
    }

    [Fact]
    public async Task M4_OnlyRelativeRoots_NoComposeRootsAreSet()
    {
        var (_, api) = await Start(With(s => s with { ComposeRoots = ["relative/dir"] }));
        J.Eq("""{"available":false,"roots":[],"error":"no composeRoots are set","bindMounts":[],"allowPrivileged":false}""", (await api.Get("/compose")).Body);
        var res = await api.Put("/admin/stacks/newone/compose", new { content = "services: {}\n" });
        Assert.Equal((409, "no composeRoots are set"), (res.Status, res.Error));
    }

    [Fact]
    public async Task M4_RootsThatDoNotExist_ANewStackIsRefused_AndNothingIsCreated()
    {
        var missing = Path.Combine(Folder(), "nope");
        var (_, api) = await Start(With(s => s with { ComposeRoots = [missing] }));
        var res = await api.Put("/admin/stacks/newone/compose", new { content = "services: {}\n" });
        Assert.Equal(409, res.Status);
        Assert.False(Directory.Exists(missing));
    }

    // ---- L1 ----

    [Fact]
    public async Task L1_RestAndTheCommandRefuseVolumesWithoutAFile_TheCommandBeforeTheConfirm()
    {
        var (h, api) = await Start();
        var res = await api.Post("/admin/stacks/jobs/down", new { volumes = true });
        Assert.Equal((400, "volumes needs a compose file"), (res.Status, res.Error));
        var (code, outputs) = await Command(h, "docker stacks down jobs --volumes");
        Assert.Equal((1, "Error: volumes needs a compose file"), (code, outputs[0]!["value"]!.ToString()));
        Assert.DoesNotContain("Remove the containers", Text(outputs));
        Assert.Empty(NonVersionCalls(h));
    }

    // ---- L2 ----

    [Fact]
    public async Task L2_KeepsTheModeOfTheFileItReplaces_ANewFileIs0644()
    {
        var root = Folder();
        var file = StackFile(root, "kept", "compose.yaml", "old: 1\n");
        File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var (_, api) = await Start(With(s => s with { ComposeRoots = [root] }));
        Assert.Equal(200, (await api.Put("/admin/stacks/kept/compose", new { content = "services: {}\n" })).Status);
        Assert.Equal(Convert.ToInt32("600", 8), (int)File.GetUnixFileMode(file) & 0x1FF);
        Assert.Equal(200, (await api.Put("/admin/stacks/brandnew/compose", new { content = "services: {}\n" })).Status);
        Assert.Equal(Convert.ToInt32("644", 8), (int)File.GetUnixFileMode(Path.Combine(root, "brandnew", "compose.yaml")) & 0x1FF);
    }

    // ---- L3 ----

    [Fact]
    public async Task L3_ALineThatNeverEndsIsCutAt2000CharactersAndTheRestIsDropped_MemoryStaysBounded()
    {
        var res = await DockerCompose.RunAsync(new ComposeRunOptions
        {
            Argv = ["sh", "-c", "head -c 3000000 /dev/zero | tr \"\\0\" x; echo; echo done"],
            Cwd = Path.GetTempPath(),
            Env = new Dictionary<string, string> { ["PATH"] = Environment.GetEnvironmentVariable("PATH")! },
            Timeout = TimeSpan.FromSeconds(20),
        });
        Assert.Equal(0, res.ExitCode);
        Assert.Equal(2, res.Lines.Count);
        Assert.True(res.Lines[0].Length <= 2001);
        Assert.Equal("done", res.Lines[1]);
        Assert.True(res.Text.Length < 5000);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task L3_APasswordThatStraddlesTheCutOfALongLineIsScrubbedBeforeTheCut(bool splitAcrossReads)
    {
        const string secret = "SECRETPASSWORD123";
        var script = splitAcrossReads
            ? "printf '%1995s' '' | tr ' ' x; printf SECRETPA; sleep 0.5; printf SSWORD123; head -c 3000 /dev/zero | tr '\\0' y; echo; echo done"
            : "printf '%1995s' '' | tr ' ' x; printf SECRETPASSWORD123; head -c 3000 /dev/zero | tr '\\0' y; echo; echo done";
        var res = await DockerCompose.RunAsync(new ComposeRunOptions
        {
            Argv = ["sh", "-c", script],
            Cwd = Path.GetTempPath(),
            Env = new Dictionary<string, string> { ["PATH"] = Environment.GetEnvironmentVariable("PATH")! },
            Timeout = TimeSpan.FromSeconds(20),
            Secrets = [secret],
        });
        Assert.Equal(0, res.ExitCode);
        var all = string.Join("\n", res.Lines) + res.Text;
        for (var n = 3; n <= secret.Length; n++)
            Assert.DoesNotContain(secret[..n], all);
        Assert.Contains("***", res.Lines[0]);
    }

    // ---- L4 ----

    [Fact]
    public async Task L4_ConcurrentGetComposeShareOneVersionCheck()
    {
        var (h, api) = await Start();
        var all = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => api.Get("/compose")));
        Assert.All(all, r => Assert.True(r["available"]!.GetValue<bool>()));
        Assert.Single(h.ComposeCalls().Where(c => c.Has("version")));
    }

    [Fact]
    public async Task L4_WhileAnUpRuns_DownWriteDeleteAndAnotherUpOfTheStackAre409_StackIsAlreadyBeingUpdated()
    {
        var root = Folder();
        StackFile(root, "slow-a");
        var (h, api) = await Start(With(s => s with { ComposeRoots = [root] }));
        Assert.Equal(202, (await api.Post("/admin/stacks/slow-a/up", new { })).Status);
        await DockerHarness.UntilAsync(() => UpCalls(h).Count == 1);
        foreach (var res in new[]
                 {
                     await api.Post("/admin/stacks/slow-a/down", new { }), await api.Put("/admin/stacks/slow-a/compose", new { content = "services: {}\n" }),
                     await api.Del("/admin/stacks/slow-a/compose"), await api.Post("/admin/stacks/slow-a/up", new { }),
                 })
            Assert.Equal((409, "stack slow-a is already being updated"), (res.Status, res.Error));
        h.Service.Dispose();
    }

    [Fact]
    public async Task L4_AtMostFiveComposeProcessesRunOutsideOperations_TheOthersWait()
    {
        var root = Folder();
        var log = Path.Combine(root, "concurrency.log");
        var script = Path.Combine(root, "cli");
        File.WriteAllText(script, $"#!/bin/sh\ncase \"$*\" in *version*) echo v5.7.1; exit 0;; esac\ncase \"$*\" in *json*) echo '{{\"services\":{{}}}}'; exit 0;; esac\necho s >> {log}\nsleep 0.5\necho e >> {log}\nexit 0\n");
        MakeExecutable(script);
        var (_, api) = await Start(With(s => s with { ComposeRoots = [root], ComposeCommand = script }));
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => api.Put($"/admin/stacks/n{i}/compose", new { content = "services: {}\n" })));
        Assert.Equal(Enumerable.Repeat(200, 8), results.Select(r => r.Status));
        int running = 0, max = 0;
        foreach (var line in File.ReadAllLines(log).Where(l => l.Length > 0))
        {
            running += line == "s" ? 1 : -1;
            max = Math.Max(max, running);
        }
        Assert.True(max > 1);
        Assert.True(max <= 5);
    }

    // ---- L6 ----

    [Fact]
    public async Task L6_ARootThatIsALink_FileAndTheWorkingFolderAreRealPaths()
    {
        var real = Folder();
        var link = Path.Combine(Folder(), "link");
        Directory.CreateSymbolicLink(link, real);
        StackFile(real, "app");
        var (h, api) = await Start(With(s => s with { ComposeRoots = [link] }));
        Assert.Equal(202, (await api.Post("/admin/stacks/app/up", new { })).Status);
        await WaitOp(api, "op-1");
        var call = UpCalls(h)[0];
        Assert.Equal($"--project-directory={Path.Combine(real, "app")}", call.Own[2]);
        Assert.Equal(Path.Combine(real, "app"), call.Cwd);
    }

    // ---- L7 ----

    [Fact]
    public async Task L7_DisposeKillsARunningUp_TheOperationFails_NothingKeepsRunning()
    {
        var root = Folder();
        StackFile(root, "slow-b");
        var (h, api) = await Start(With(s => s with { ComposeRoots = [root] }));
        var up = await api.Post("/admin/stacks/slow-b/up", new { });
        Assert.Equal(202, up.Status);
        await DockerHarness.UntilAsync(() => UpCalls(h).Count == 1);
        var started = Environment.TickCount64;
        h.Service.Dispose();
        var op = await WaitOp(api, up["operation"]!["id"]!.ToString());
        Assert.Equal("failed", op["state"]!.ToString());
        Assert.True(Environment.TickCount64 - started < 10000);
    }

    // ---- E1 ----

    [Fact]
    public async Task E1_DockerHostNameExecContainer_TakesTheHostFromBeforeExecWhenNoneFollowsTheContainer()
    {
        var (h, _) = await Start();
        h.Settings = h.Settings with { Hosts = new Dictionary<string, DockerHostConfig?> { ["prod"] = new DockerHostConfig { Endpoint = h.Engine.Endpoint } } };
        var (_, missing) = await Command(h, "docker --host nohost exec web");
        Assert.Contains("nohost", Text(missing));
        var (_, known) = await Command(h, "docker --host prod exec web");
        Assert.Contains("This command opens an interactive session (web)", Text(known));
        // a --host after exec still wins
        var (_, after) = await Command(h, "docker --host nohost exec --host prod web");
        Assert.Contains("This command opens an interactive session (web)", Text(after));
    }

    // ---- the temp file of config --quiet ----

    [Fact]
    public async Task TheTempFileOfConfigQuietIsNotShown_ComposesMessageNamesComposeYaml_AsGivenAndReal()
    {
        var real = Folder();
        var link = Path.Combine(Folder(), "link");
        Directory.CreateSymbolicLink(link, real);
        var script = Path.Combine(real, "cli");
        File.WriteAllText(script, "#!/bin/sh\ncase \"$*\" in *version*) echo v5.7.1; exit 0;; esac\nf=\"${@#--file=}\"\nfor a in \"$@\"; do case \"$a\" in --file=*) f=\"${a#--file=}\";; esac; done\necho \"failed to parse $f: yaml: line 4: bad\" >&2\necho \"again $f\" >&2\nexit 1\n");
        MakeExecutable(script);
        var (_, api) = await Start(With(s => s with { ComposeRoots = [link], ComposeCommand = script }));
        var res = await api.Put("/admin/stacks/bad/compose", new { content = "x: 1\n" });
        Assert.Equal(400, res.Status);
        // the 400 carries only compose's first line
        Assert.Equal("failed to parse compose.yaml: yaml: line 4: bad", res.Error);
        Assert.DoesNotContain(".qd-", res.Error);
    }
}
