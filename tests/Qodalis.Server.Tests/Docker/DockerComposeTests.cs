using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Docker;

namespace Qodalis.Server.Tests.Docker;

/// <summary>
/// Compose support of the Docker plugin against the fake compose CLI (<c>fixtures/compose/fake-compose.sh</c>), the port of
/// Node's <c>docker-compose.test.ts</c>: discovery of stacks under <c>composeRoots</c>, the compose-file rule and the path
/// attacks on it, <c>GET /compose</c>, the write, <c>up</c> (an operation with a log), compose <c>down</c>, deleting the file,
/// the refusals, the audit, permissions and commands.
/// </summary>
public sealed class DockerComposeTests : ComposeTestBase
{
    private static JsonNode DownStacks(JsonNode? body) =>
        new JsonArray((body!["stacks"]!.AsArray().Where(s => s!["state"]!.ToString() == "down").Select(s => s!.DeepClone())).ToArray());

    private static List<string> DownNames(JsonNode? body) => J.Strings(DownStacks(body), "name");

    // ---- settings ----

    [Fact]
    public void ComposeCommand_DefaultsToDockerCompose_AndComposeTimeoutSecondsIs10To3600_Default900()
    {
        var none = DockerSettingsReader.Read(_ => null);
        Assert.Equal(("docker compose", 900d), (none.ComposeCommand, none.ComposeTimeoutSeconds));
        var set = DockerSettingsReader.Read(k => k switch { "composeCommand" => JsonValue.Create(" docker-compose "), "composeTimeoutSeconds" => JsonValue.Create(5), _ => null });
        Assert.Equal(("docker-compose", 900d), (set.ComposeCommand, set.ComposeTimeoutSeconds));
        Assert.Equal(3600d, DockerSettingsReader.Read(k => k == "composeTimeoutSeconds" ? JsonValue.Create(99999) : null).ComposeTimeoutSeconds);
    }

    [Fact]
    public void TheCompose_SettingsAreDeclared_WithTheirTypesAndDefaults_AndComposeHostsDefaultsToLocal()
    {
        var defs = DockerSettingsReader.Definitions.ToDictionary(d => d.Key);
        Assert.Equal(20, defs.Count);
        Assert.Equal(("string", "docker compose"), (defs["composeCommand"].Type, defs["composeCommand"].Default!.ToString()));
        Assert.Equal(("string[]", "[\"local\"]"), (defs["composeHosts"].Type, defs["composeHosts"].Default!.ToJsonString()));
        Assert.Equal(("string[]", "[]"), (defs["composeEnv"].Type, defs["composeEnv"].Default!.ToJsonString()));
        Assert.Equal(("number", "900", 10d, 3600d), (defs["composeTimeoutSeconds"].Type, defs["composeTimeoutSeconds"].Default!.ToString(), defs["composeTimeoutSeconds"].Validation!.Min, defs["composeTimeoutSeconds"].Validation!.Max));
        var none = DockerSettingsReader.Read(_ => null);
        Assert.Equal(["local"], none.ComposeHosts);
        Assert.Empty(none.ComposeEnv);
        Assert.Equal(["a", "b"], DockerSettingsReader.Read(k => k == "composeHosts" ? JsonNode.Parse("""["a"," b "]""") : null).ComposeHosts.Select(x => x.Trim()));
        Assert.Empty(DockerSettingsReader.Read(k => k == "composeHosts" ? JsonNode.Parse("[]") : null).ComposeHosts);
    }

    // ---- GET /compose ----

    [Fact]
    public async Task GetCompose_SaysWhetherTheQdAnswers_WithItsVersionAndTheRoots_CachedFor60Seconds()
    {
        var (h, api) = await Start();
        var res = await api.Get("/compose");
        Assert.Equal(200, res.Status);
        J.Eq($$"""{"available":true,"version":"v5.7.1","roots":["{{h.ComposeRoot}}"],"bindMounts":[],"allowPrivileged":false}""", res.Body);
        Assert.Equal(200, (await api.Get("/compose")).Status);
        var versions = h.ComposeCalls().Where(c => c.Has("version")).ToList();
        Assert.Single(versions);
        Assert.Equal(["version", "--short"], versions[0].Own);
    }

    [Fact]
    public async Task GetCompose_ACliThatCannotBeStarted_AndEmptyRoots_SaySo()
    {
        var (h, api) = await Start(With(s => s with { ComposeCommand = "/nonexistent/docker compose" }));
        J.Eq($$"""{"available":false,"roots":["{{h.ComposeRoot}}"],"error":"the docker compose CLI was not found on this server","bindMounts":[],"allowPrivileged":false}""", (await api.Get("/compose")).Body);
        h.Settings = h.Settings with { ComposeCommand = "/nonexistent/other", ComposeRoots = [] };
        J.Eq("""{"available":false,"roots":[],"error":"no composeRoots are set","bindMounts":[],"allowPrivileged":false}""", (await api.Get("/compose")).Body);
    }

    [Fact]
    public async Task GetCompose_NeedsDockerReadOnly()
    {
        var (h, api) = await Start(new DockerHarnessOptions { Protect = true, Settings = s => s with { AllowUnprotected = false } });
        var reader = await h.Users.UserWithPermissionsAsync(await h.Users.RootTokenAsync(), "reader", "commands:execute", "docker:read");
        Assert.Equal(200, (await api.Get("/compose", reader)).Status);
    }

    // ---- stacks of the roots ----

    [Fact]
    public async Task AFolderUnderARootWithOneOfTheFourFilesAndAValidName_IsADownStack_TheFirstFileNameWins()
    {
        var root = Folder();
        StackFile(root, "alpha", "compose.yml", "services:\n  a:\n    image: a\n");
        StackFile(root, "beta", "docker-compose.yaml");
        StackFile(root, "both", "docker-compose.yml", "second: 1\n");
        StackFile(root, "both", "compose.yaml", "first: 1\n");
        StackFile(root, "Bad_Name", "compose.yaml"); // not a valid name
        StackFile(root, "other", "readme.yaml"); // not one of the four
        Directory.CreateDirectory(Path.Combine(root, "empty"));
        Directory.CreateDirectory(Path.Combine(root, "deep", "nested"));
        File.WriteAllText(Path.Combine(root, "deep", "nested", "compose.yaml"), "x: 1\n"); // only immediate sub-folders count
        var (_, api) = await Start(With(s => s with { ComposeRoots = [root] }));
        var list = await api.Get("/stacks");
        Assert.Equal(200, list.Status);
        var stacks = DownStacks(list.Body);
        Assert.Equal(["alpha", "beta", "both"], DownNames(list.Body));
        J.Eq($$"""{"name":"alpha","state":"down","containers":0,"running":0,"services":[],"workingDir":"{{Path.Combine(root, "alpha")}}","configFiles":["{{Path.Combine(root, "alpha", "compose.yml")}}"],"composeFile":"{{Path.Combine(root, "alpha", "compose.yml")}}","editable":true}""", stacks[0]);
        Assert.Equal(Path.Combine(root, "both", "compose.yaml"), stacks[2]!["composeFile"]!.ToString());
        var one = (await api.Get("/stacks/alpha")).Body!;
        Assert.Equal("local", one["host"]!.ToString());
        Assert.Empty(one["containers"]!.AsArray());
        Assert.Equal(("alpha", "down"), (one["stack"]!["name"]!.ToString(), one["stack"]!["state"]!.ToString()));
        J.Eq($$"""{"path":"{{Path.Combine(root, "alpha", "compose.yml")}}","content":"services:\n  a:\n    image: a\n"}""", one["composeFile"]);
        Assert.Equal(404, (await api.Get("/stacks/nope")).Status);
    }

    [Fact]
    public async Task WithSeveralRootsTheFirstWins_AtMost200SubFoldersPerRootAreLookedAt()
    {
        var a = Folder();
        var b = Folder();
        StackFile(a, "dup", "compose.yaml", "from: a\n");
        StackFile(b, "dup", "compose.yaml", "from: b\n");
        StackFile(b, "only-b");
        var (_, api) = await Start(With(s => s with { ComposeRoots = [a, b] }));
        Assert.Equal("from: a\n", (await api.Get("/stacks/dup"))["composeFile"]!["content"]!.ToString());
        Assert.Equal("down", (await api.Get("/stacks/only-b"))["stack"]!["state"]!.ToString());
        var many = Folder();
        for (var i = 0; i < 205; i++) StackFile(many, $"s{i:D3}");
        var (_, t) = await Start(With(s => s with { ComposeRoots = [many] }));
        var names = DownNames((await t.Get("/stacks")).Body);
        Assert.Equal(200, names.Count);
        Assert.DoesNotContain("s204", names);
    }

    [Fact]
    public async Task AStackWithContainers_HasTheFileOfItsLabel_OnAUnixSocketHost_OrOfTheRoots_DownIsNotItsState()
    {
        var (h, api) = await Start(new DockerHarnessOptions { Unix = true });
        var stacks = (await api.Get("/stacks")).Body!["stacks"]!;
        var shop = J.Find(stacks, "name", "shop")!;
        Assert.Equal("partial", shop["state"]!.ToString());
        Assert.Equal($"{h.ComposeRoot}/shop/docker-compose.yml", shop["composeFile"]!.ToString());
        Assert.Null(J.Find(stacks, "name", "jobs")!["composeFile"]);
        var analytics = J.Find(stacks, "name", "analytics")!;
        Assert.Equal(("down", $"{h.ComposeRoot}/analytics/compose.yaml"), (analytics["state"]!.ToString(), analytics["composeFile"]!.ToString()));
    }

    [Fact]
    public async Task ThePathAttacksOfTheComposeFileRule_ApplyToTheSubFoldersOfTheRoots_LinksOutOfTheRootBigFilesOtherExtensionsAndEmptyRootsAreNotStacks()
    {
        var root = Folder();
        var outside = Folder();
        File.WriteAllText(Path.Combine(outside, "secret.yaml"), "password: hunter2\n");
        Directory.CreateDirectory(Path.Combine(outside, "dir"));
        File.WriteAllText(Path.Combine(outside, "dir", "compose.yaml"), "x: 1\n");
        Directory.CreateDirectory(Path.Combine(root, "linkfile"));
        File.CreateSymbolicLink(Path.Combine(root, "linkfile", "compose.yaml"), Path.Combine(outside, "secret.yaml"));
        File.CreateSymbolicLink(Path.Combine(root, "linkdir"), Path.Combine(outside, "dir"));
        StackFile(root, "big", "compose.yaml", new string('x', 256 * 1024 + 1));
        Directory.CreateDirectory(Path.Combine(root, "asdir", "compose.yaml"));
        StackFile(root, "good");
        var sibling = $"{root}-sibling";
        StackFile(sibling, "inside");
        OnDispose(() => Directory.Delete(sibling, true));
        var (_, api) = await Start(With(s => s with { ComposeRoots = [root] }));
        Assert.Equal(["good"], DownNames((await api.Get("/stacks")).Body));
        foreach (var name in new[] { "linkfile", "linkdir", "big", "asdir", "inside" }) Assert.Equal((name, 404), (name, (await api.Get($"/stacks/{name}")).Status));
        var (_, none) = await Start(With(s => s with { ComposeRoots = [] }));
        Assert.Empty(DownStacks((await none.Get("/stacks")).Body).AsArray());
    }

    // ---- PUT /admin/stacks/:name/compose ----

    [Fact]
    public async Task Put_ANewStack_TheFolderAndComposeYamlUnderTheFirstRoot_ValidatedWithConfigQuietOnATempFileInTheSameFolder()
    {
        var root = Folder();
        var (h, api) = await Start(With(s => s with { ComposeRoots = [root] }));
        const string content = "services:\n  web:\n    image: nginx\n";
        var res = await api.Put("/admin/stacks/newapp/compose", new { content });
        Assert.Equal(200, res.Status);
        J.Eq($$"""{"path":"{{Path.Combine(root, "newapp", "compose.yaml")}}","content":"services:\n  web:\n    image: nginx\n"}""", res["composeFile"]);
        Assert.Equal(("newapp", "down", Path.Combine(root, "newapp", "compose.yaml")), (res["stack"]!["name"]!.ToString(), res["stack"]!["state"]!.ToString(), res["stack"]!["composeFile"]!.ToString()));
        Assert.Equal(content, File.ReadAllText(Path.Combine(root, "newapp", "compose.yaml")));
        var config = h.ComposeCalls().First(c => c.Has("config"));
        Assert.Equal(Path.Combine(root, "newapp"), config.Cwd);
        Assert.Equal("--project-name=newapp", config.Own[0]);
        Assert.Matches($"^--file={Escape(Path.Combine(root, "newapp"))}/\\.qd-newapp-", config.Own[1]);
        Assert.Equal(["config", "--quiet"], config.Own.Skip(2));
        Assert.Equal(["compose.yaml"], Directory.GetFileSystemEntries(Path.Combine(root, "newapp")).Select(Path.GetFileName)); // no temp file left
        Assert.Equal(content, (await api.Get("/stacks/newapp"))["composeFile"]!["content"]!.ToString());
    }

    [Fact]
    public async Task Put_AnExistingFileIsReplacedInPlace_TheLabelFileUnderARootElseTheRulesFile()
    {
        var (h, api) = await Start(new DockerHarnessOptions { Unix = true });
        Assert.Equal(200, (await api.Put("/admin/stacks/shop/compose", new { content = "services:\n  web:\n    image: nginx:1.28\n" })).Status);
        Assert.Contains("nginx:1.28", File.ReadAllText(Path.Combine(h.ComposeRoot, "shop", "docker-compose.yml")));
        Assert.Equal(["docker-compose.yml"], Directory.GetFileSystemEntries(Path.Combine(h.ComposeRoot, "shop")).Select(Path.GetFileName));
        Assert.Equal(200, (await api.Put("/admin/stacks/analytics/compose", new { content = "services: {}\n" })).Status);
        Assert.Equal("services: {}\n", File.ReadAllText(Path.Combine(h.ComposeRoot, "analytics", "compose.yaml")));
    }

    [Fact]
    public async Task Put_AnInvalidFileIs400WithComposesMessage_AndNothingChanges_NoFileNoFolderNoTempFile()
    {
        var root = Folder();
        var (_, api) = await Start(With(s => s with { ComposeRoots = [root] }));
        var bad = await api.Put("/admin/stacks/broken/compose", new { content = "services:\n  web:\n    image: INVALID\n" });
        Assert.Equal((400, "services.web.image must be a string: INVALID"), (bad.Status, bad.Error));
        Assert.False(Directory.Exists(Path.Combine(root, "broken")));
        StackFile(root, "kept", "compose.yaml", "old: 1\n");
        Assert.Equal(400, (await api.Put("/admin/stacks/kept/compose", new { content = "INVALID" })).Status);
        Assert.Equal("old: 1\n", File.ReadAllText(Path.Combine(root, "kept", "compose.yaml")));
        Assert.Equal(["compose.yaml"], Directory.GetFileSystemEntries(Path.Combine(root, "kept")).Select(Path.GetFileName));
    }

    [Fact]
    public async Task Put_ValidatesTheNameAndTheContent_TooLargeIs400()
    {
        var root = Folder();
        var (_, api) = await Start(With(s => s with { ComposeRoots = [root] }));
        foreach (var name in new[] { "Bad", "-x", new string('a', 64), "a.b" })
        {
            var res = await api.Put($"/admin/stacks/{name}/compose", new { content = "services: {}\n" });
            Assert.Equal((name, 400, "invalid stack name"), (name, res.Status, res.Error));
        }
        Assert.Equal("content must be the compose file as text", (await api.Put("/admin/stacks/ok/compose", new { })).Error);
        Assert.Equal(400, (await api.Put("/admin/stacks/ok/compose", new { content = 5 })).Status);
        var big = await api.Put("/admin/stacks/ok/compose", new { content = string.Concat(Enumerable.Repeat("a: 1\n", 60_000)) });
        Assert.Equal((400, "the compose file is too large (256 KB at most)"), (big.Status, big.Error));
        Assert.Empty(Directory.GetFileSystemEntries(root));
    }

    [Fact]
    public async Task Put_NeverWritesThroughALink_ASymlinkedTargetOrFolderIsRefused_NothingOutsideTheRootChanges()
    {
        var root = Folder();
        var outside = Folder();
        File.WriteAllText(Path.Combine(outside, "target.yaml"), "keep: me\n");
        Directory.CreateDirectory(Path.Combine(root, "linked"));
        File.CreateSymbolicLink(Path.Combine(root, "linked", "compose.yaml"), Path.Combine(outside, "target.yaml"));
        Directory.CreateSymbolicLink(Path.Combine(root, "folderlink"), outside);
        var (_, api) = await Start(With(s => s with { ComposeRoots = [root] }));
        // the link points out of the root, so the stack has no file by the rule and the target would be the link
        var a = await api.Put("/admin/stacks/linked/compose", new { content = "services: {}\n" });
        Assert.Equal((400, "the compose file is a symbolic link"), (a.Status, a.Error));
        Assert.Equal(400, (await api.Put("/admin/stacks/folderlink/compose", new { content = "services: {}\n" })).Status);
        Assert.Equal("keep: me\n", File.ReadAllText(Path.Combine(outside, "target.yaml")));
        Assert.Equal(["target.yaml"], Directory.GetFileSystemEntries(outside).Select(Path.GetFileName));
    }

    [Fact]
    public async Task Put_IsRefusedInReadOnlyModeWithoutRootsAndWithoutTheQd()
    {
        var (h, api) = await Start();
        h.Settings = h.Settings with { ReadOnly = true };
        Assert.Equal("the Docker plugin is read-only", (await api.Put("/admin/stacks/x/compose", new { content = "services: {}\n" })).Error);
        h.Settings = h.Settings with { ReadOnly = false, ComposeRoots = [] };
        Assert.Equal("no composeRoots are set", (await api.Put("/admin/stacks/x/compose", new { content = "services: {}\n" })).Error);
        h.Settings = h.Settings with { ComposeRoots = [h.ComposeRoot], ComposeCommand = "/nonexistent/docker compose" };
        var res = await api.Put("/admin/stacks/x/compose", new { content = "services: {}\n" });
        Assert.Equal((409, "the docker compose CLI was not found on this server"), (res.Status, res.Error));
    }

    [Fact]
    public async Task Put_IsAudited_WithoutTheContent_RefusalsToo()
    {
        var (h, api) = await Start();
        Assert.Equal(200, (await api.Put("/admin/stacks/audited/compose", new { content = "services:\n  secret: here\n" })).Status);
        var audit = (await h.AuditAsync()).Where(a => a.Event.StartsWith("docker.")).ToList();
        var entry = Assert.Single(audit);
        Assert.Equal(("docker.stack.compose.write", "docker:local/stack/audited", "write the compose file of stack audited"), (entry.Event, entry.Target, entry.Details));
        Assert.Equal(("local", "audited", Path.Combine(h.ComposeRoot, "audited", "compose.yaml")), ((string)entry.Properties!["host"]!, (string)entry.Properties["stack"]!, (string)entry.Properties["file"]!));
        Assert.DoesNotContain("secret", System.Text.Json.JsonSerializer.Serialize(audit.Select(a => (a.Details, a.Properties))));
        h.Settings = h.Settings with { ReadOnly = true };
        await api.Put("/admin/stacks/audited/compose", new { content = "services: {}\n" });
        var refused = (await h.AuditAsync()).Where(a => a.Event.StartsWith("docker.")).ToList()[1];
        Assert.Equal(("docker.stack.compose.write", "the Docker plugin is read-only"), (refused.Event, (string)refused.Properties!["error"]!));
    }

    // ---- POST /admin/stacks/:name/up ----

    [Fact]
    public async Task Up_202WithAStackUpOperation_RunsComposeUpInTheFilesFolder_WithTheEnvironmentOfTheContract_LogAndMessage()
    {
        var (h, api) = await Start();
        var res = await api.Post("/admin/stacks/analytics/up", new { });
        Assert.Equal(202, res.Status);
        var started = res["operation"]!;
        Assert.Equal(("op-1", "stack-up", "Deploy stack analytics", "running", "local"), (started["id"]!.ToString(), started["kind"]!.ToString(), started["title"]!.ToString(), started["state"]!.ToString(), started["host"]!.ToString()));
        // the operation started on its own thread: how much of its log the 202 already shows depends on how fast this machine is, so the snapshot only has to be a start of the final log
        var atStart = J.Strings(started["log"]);
        Assert.Null(started["progress"]);
        var op = await WaitOp(api, "op-1");
        Assert.Equal(J.Strings(op["log"]).Take(atStart.Count), atStart);
        Assert.Equal(("done", " Container analytics-web  Started"), (op["state"]!.ToString(), op["message"]!.ToString()));
        Assert.Equal([" Container analytics-web  Creating", " Container analytics-web  Created", " Container analytics-web  Started"], J.Strings(op["log"]));
        var call = UpCalls(h)[0];
        AssertUp(call.Own, "analytics", Path.Combine(h.ComposeRoot, "analytics", "compose.yaml"));
        Assert.Equal(DockerCompose.RealPath(Path.Combine(h.ComposeRoot, "analytics")), call.Cwd);
        Assert.Equal(("1", "1", "false"), (call.Env["NO_COLOR"], call.Env["COMPOSE_INTERACTIVE_NO_CLI"], call.Env["COMPOSE_MENU"]));
    }

    [Fact]
    public async Task Up_PullAddsPullAlways_AFailedRunIsFailedWithItsOutput_AnsiStrippedLongLinesCut_AtMost200Lines()
    {
        var (h, api) = await Start();
        StackFile(h.ComposeRoot, "fail-one");
        StackFile(h.ComposeRoot, "ansi-one");
        StackFile(h.ComposeRoot, "many-one");
        Assert.Equal(202, (await api.Post("/admin/stacks/analytics/up", new { pull = true })).Status);
        await WaitOp(api, "op-1");
        AssertUp(UpCalls(h)[0].Own, "analytics", Path.Combine(h.ComposeRoot, "analytics", "compose.yaml"), "--pull", "always");
        Assert.Equal(202, (await api.Post("/admin/stacks/fail-one/up", new { })).Status);
        var failed = await WaitOp(api, "op-2");
        Assert.Equal(("failed", "compose exited with code 1", "Error: boom"), (failed["state"]!.ToString(), failed["error"]!.ToString(), failed["message"]!.ToString()));
        Assert.Equal([" Container fail-one-web  Creating", "Error: boom"], J.Strings(failed["log"]));
        Assert.Equal(202, (await api.Post("/admin/stacks/ansi-one/up", new { })).Status);
        var ansi = await WaitOp(api, "op-3");
        Assert.Equal(" Container ansi-one-web  Created", ansi["log"]![0]!.ToString());
        Assert.Equal($"{new string('x', 2000)}…", ansi["log"]![1]!.ToString());
        Assert.Equal(202, (await api.Post("/admin/stacks/many-one/up", new { })).Status);
        var many = await WaitOp(api, "op-4");
        var log = J.Strings(many["log"]);
        Assert.Equal(200, log.Count);
        Assert.Equal(("line 51", "line 250", "line 250"), (log[0], log[^1], many["message"]!.ToString()));
    }

    [Fact]
    public async Task Up_TheTimeLimitKillsTheProcess_FailedComposeDidNotFinishInNSeconds()
    {
        var (h, api) = await Start(With(s => s, composeTimeout: TimeSpan.FromMilliseconds(400)));
        StackFile(h.ComposeRoot, "slow-one");
        var started = Environment.TickCount64;
        Assert.Equal(202, (await api.Post("/admin/stacks/slow-one/up", new { })).Status);
        var op = await WaitOp(api, "op-1");
        Assert.Equal(("failed", "compose did not finish in 0.4 s"), (op["state"]!.ToString(), op["error"]!.ToString()));
        Assert.True(Environment.TickCount64 - started < 25000); // not the 30 s the fake sleeps (a busy machine needs seconds for the processes)
    }

    [Fact]
    public async Task Up_AStackHasAtMostOneRunningUp_TheOthersAreFree_ItCountsTowardsTheFiveRunningOperations()
    {
        // the fake compose sleeps 30 s and the timeout ends each run: long enough that no run ends before the sixth request, even on a busy machine
        var (h, api) = await Start(With(s => s, composeTimeout: TimeSpan.FromSeconds(8)));
        foreach (var n in new[] { "slow-a", "slow-b", "slow-c", "slow-d", "slow-e", "slow-f" }) StackFile(h.ComposeRoot, n);
        Assert.Equal(202, (await api.Post("/admin/stacks/slow-a/up", new { })).Status);
        var again = await api.Post("/admin/stacks/slow-a/up", new { });
        Assert.Equal((409, "stack slow-a is already being updated"), (again.Status, again.Error));
        foreach (var n in new[] { "slow-b", "slow-c", "slow-d", "slow-e" }) Assert.Equal(202, (await api.Post($"/admin/stacks/{n}/up", new { })).Status);
        var sixth = await api.Post("/admin/stacks/slow-f/up", new { });
        Assert.Equal((409, "too many operations are running (5 at most)"), (sixth.Status, sixth.Error));
        await DockerApi.UntilAsync(async () => (await api.Get("/operations"))["operations"]!.AsArray().All(o => o!["state"]!.ToString() != "running"), 40000);
        Assert.Equal(202, (await api.Post("/admin/stacks/slow-a/up", new { })).Status); // free again
    }

    [Fact]
    public async Task Up_AStackWithoutAFileIs400_FileServesAStackWithoutOneByTheRule_AndMustPassTheChecks_AStackWithOneIgnoresIt()
    {
        var (h, api) = await Start();
        Assert.Equal("stack nofile has no compose file under composeRoots", (await api.Post("/admin/stacks/nofile/up", new { })).Error);
        var custom = Path.Combine(h.ComposeRoot, "custom", "my.yml");
        Directory.CreateDirectory(Path.Combine(h.ComposeRoot, "custom"));
        File.WriteAllText(custom, "services: {}\n");
        Assert.Equal(202, (await api.Post("/admin/stacks/nofile/up", new { file = custom })).Status);
        await WaitOp(api, "op-1");
        AssertUp(UpCalls(h)[0].Own, "nofile", custom);
        var outside = Folder();
        File.WriteAllText(Path.Combine(outside, "x.yaml"), "services: {}\n");
        foreach (var file in new[] { Path.Combine(outside, "x.yaml"), "relative.yaml", "/etc/passwd", Path.Combine(h.ComposeRoot, "..", "x.yaml"), $"{h.ComposeRoot}/custom/missing.yml" })
        {
            var res = await api.Post("/admin/stacks/nofile/up", new { file });
            Assert.Equal((file, 400, "file must be a compose file under composeRoots"), (file, res.Status, res.Error));
        }
        Assert.Equal(400, (await api.Post("/admin/stacks/nofile/up", new { file = 5 })).Status);
        Assert.Equal("pull must be true or false", (await api.Post("/admin/stacks/nofile/up", new { pull = "yes" })).Error);
        Assert.Equal("invalid stack name", (await api.Post("/admin/stacks/Bad/up", new { })).Error);
        Assert.Equal(202, (await api.Post("/admin/stacks/analytics/up", new { file = custom })).Status);
        await WaitOp(api, "op-2");
        Assert.Equal($"--project-directory={Path.Combine(h.ComposeRoot, "analytics")}", UpCalls(h)[^1].Own[2]);
    }

    [Fact]
    public async Task Up_AStackWithAProtectedContainerRunningOrNotOrAHiddenOneIs409_NothingRuns_Audited()
    {
        var (p, protectedApi) = await Start(With(s => s with { Protect = ["db"] }));
        var a = await protectedApi.Post("/admin/stacks/shop/up", new { });
        Assert.Equal((409, "container db is protected"), (a.Status, a.Error));
        Assert.Empty(UpCalls(p));
        var first = (await p.AuditAsync()).First(e => e.Event.StartsWith("docker."));
        Assert.Equal(("docker.stack.up", "container db is protected"), (first.Event, (string)first.Properties!["error"]!));
        var (stopped, stoppedApi) = await Start(With(s => s with { Protect = ["worker"] }));
        StackFile(stopped.ComposeRoot, "jobs");
        Assert.Equal("container worker is protected", (await stoppedApi.Post("/admin/stacks/jobs/up", new { })).Error);
        var (_, hiddenApi) = await Start(With(s => s with { Hide = ["cache"] }));
        var c = await hiddenApi.Post("/admin/stacks/shop/up", new { });
        Assert.Equal((409, "stack shop has containers this plugin may not change"), (c.Status, c.Error));
    }

    [Fact]
    public async Task Up_IsRefusedInReadOnlyModeWithoutTheQdAndWithoutRoots_TheSignInRuleHolds()
    {
        var (h, api) = await Start();
        h.Settings = h.Settings with { ReadOnly = true };
        Assert.Equal("the Docker plugin is read-only", (await api.Post("/admin/stacks/analytics/up", new { })).Error);
        h.Settings = h.Settings with { ReadOnly = false, ComposeCommand = "/nonexistent/docker compose" };
        Assert.Equal("the docker compose CLI was not found on this server", (await api.Post("/admin/stacks/analytics/up", new { })).Error);
        h.Settings = h.Settings with { AllowUnprotected = false };
        Assert.Equal(403, (await api.Post("/admin/stacks/analytics/up", new { })).Status);
    }

    [Fact]
    public async Task Up_IsAuditedWhenItEnds_WithTheFileNotTheLog_AFailureCarriesTheError_TheBusGetsTheOperationWithItsLog()
    {
        var (h, api) = await Start();
        StackFile(h.ComposeRoot, "fail-audit");
        await api.Post("/admin/stacks/analytics/up", new { });
        await WaitOp(api, "op-1");
        await api.Post("/admin/stacks/fail-audit/up", new { });
        await WaitOp(api, "op-2");
        await DockerHarness.UntilAsync(() => h.AuditAsync().Result.Count(e => e.Event.StartsWith("docker.")) == 2);
        var audit = (await h.AuditAsync()).Where(e => e.Event.StartsWith("docker.")).ToList();
        Assert.Equal(("docker.stack.up", "docker:local/stack/analytics", "deploy stack analytics"), (audit[0].Event, audit[0].Target, audit[0].Details));
        Assert.Equal(("local", "analytics", false, Path.Combine(h.ComposeRoot, "analytics", "compose.yaml")), ((string)audit[0].Properties!["host"]!, (string)audit[0].Properties["stack"]!, (bool)audit[0].Properties["pull"]!, (string)audit[0].Properties["file"]!));
        Assert.Equal("compose exited with code 1", (string)audit[1].Properties!["error"]!);
        Assert.Contains(h.Events, e => e.Type == "docker:operation" && e.Data["kind"] as string == "stack-up" && e.Data["state"] as string == "done"
            && e.Data["log"] is System.Text.Json.JsonElement log && log.GetArrayLength() == 3);
    }

    // ---- compose down and deleting the file ----

    [Fact]
    public async Task Down_AStackWithAFileGoesDownThroughTheQd_VolumesAddsVolumes_TheAnswerListsWhatTheEngineNoLongerHas()
    {
        var (h, api) = await Start();
        var res = await api.Post("/admin/stacks/shop/down", new { volumes = true });
        Assert.Equal(200, res.Status);
        J.Eq("""{"ok":true,"removedContainers":["cache","db","web"],"removedNetworks":["shop_default"],"errors":[]}""", res.Body);
        var call = h.ComposeCalls().First(c => c.Has("down"));
        Assert.Equal(["--project-name=shop", $"--file={Path.Combine(h.ComposeRoot, "shop", "docker-compose.yml")}", "down", "--volumes"], call.Own);
        Assert.Equal(DockerCompose.RealPath(Path.Combine(h.ComposeRoot, "shop")), call.Cwd);
        Assert.Empty(h.Engine.Calls("DELETE", "/containers/")); // not the Engine API way
        var entry = (await h.AuditAsync()).First(e => e.Event.StartsWith("docker."));
        Assert.Equal("docker.stack.down", entry.Event);
        Assert.Equal(("shop", true, true, 3, 1), (entry.Properties!["stack"]!.ToString(), (bool)entry.Properties["compose"]!, (bool)entry.Properties["volumes"]!, Convert.ToInt32(entry.Properties["removedContainers"]), Convert.ToInt32(entry.Properties["removedNetworks"])));
        Assert.Equal(400, (await api.Post("/admin/stacks/shop/down", new { volumes = "yes" })).Status);
    }

    [Fact]
    public async Task Down_WithoutVolumesTheCallHasNoVolumes_AStackWithoutAFileUsesTheEngineApiWay()
    {
        var (h, api) = await Start();
        Assert.Equal(200, (await api.Post("/admin/stacks/shop/down", new { })).Status);
        Assert.Equal(["--project-name=shop", $"--file={Path.Combine(h.ComposeRoot, "shop", "docker-compose.yml")}", "down"], h.ComposeCalls().First(c => c.Has("down")).Own);
        var (jobs, jobsApi) = await Start();
        Assert.Equal(200, (await jobsApi.Post("/admin/stacks/jobs/down", new { })).Status);
        Assert.DoesNotContain(jobs.ComposeCalls(), c => c.Has("down"));
        Assert.NotEmpty(jobs.Engine.Calls("DELETE", "/containers/"));
    }

    [Fact]
    public async Task Down_ACliThatFailsLeavesOkFalseAndTheExitCodeInErrors_OneOverItsLimitIs504KilledWithItsChildren()
    {
        var (_, failing) = await Start(With(s => s with { ComposeCommand = Cli("exit 3") }));
        var res = await failing.Post("/admin/stacks/shop/down", new { });
        Assert.Equal(200, res.Status);
        J.Eq("""{"ok":false,"removedContainers":[],"removedNetworks":[],"errors":["compose exited with code 3"]}""", res.Body);
        var (_, slow) = await Start(With(s => s with { ComposeCommand = Cli("sleep 30; exit 0") }, composeDownTimeout: TimeSpan.FromMilliseconds(300)));
        var started = Environment.TickCount64;
        var t = await slow.Post("/admin/stacks/shop/down", new { });
        Assert.Equal((504, "compose down did not finish in 0.3 s"), (t.Status, t.Error));
        Assert.True(Environment.TickCount64 - started < 5000);
    }

    [Fact]
    public async Task Down_AProtectedRunningOrNotOrHiddenContainerRefusesTheWholeDownWith409_ADownStackIsTakenDownToo()
    {
        var (p, pApi) = await Start(With(s => s with { Protect = ["db"] }));
        Assert.Equal("container db is protected", (await pApi.Post("/admin/stacks/shop/down", new { })).Error);
        Assert.DoesNotContain(p.ComposeCalls(), c => c.Has("down"));
        var (_, hiddenApi) = await Start(With(s => s with { Hide = ["cache"] }));
        Assert.Equal("stack shop has containers this plugin may not change", (await hiddenApi.Post("/admin/stacks/shop/down", new { })).Error);
        var (h, api) = await Start();
        J.Eq("""{"ok":true,"removedContainers":[],"removedNetworks":[],"errors":[]}""", (await api.Post("/admin/stacks/analytics/down", new { })).Body);
        Assert.Equal("--project-name=analytics", h.ComposeCalls().First(c => c.Has("down")).Own[0]);
    }

    [Fact]
    public async Task DeleteCompose_RemovesTheFileNotTheFolderOfADownStack_AStackWithContainersIs409_NoneIs404_RefusalsAndTheAudit()
    {
        var (h, api) = await Start();
        var ok = await api.Del("/admin/stacks/analytics/compose");
        Assert.Equal(200, ok.Status);
        J.Eq("""{"ok":true}""", ok.Body);
        Assert.False(File.Exists(Path.Combine(h.ComposeRoot, "analytics", "compose.yaml")));
        Assert.True(Directory.Exists(Path.Combine(h.ComposeRoot, "analytics")));
        var entry = (await h.AuditAsync()).First(e => e.Event.StartsWith("docker."));
        Assert.Equal(("docker.stack.compose.remove", "docker:local/stack/analytics", "analytics", Path.Combine(h.ComposeRoot, "analytics", "compose.yaml")),
            (entry.Event, entry.Target, entry.Properties!["stack"]!.ToString(), entry.Properties["file"]!.ToString()));
        var again = await api.Del("/admin/stacks/analytics/compose");
        Assert.Equal((404, "stack analytics has no compose file under composeRoots"), (again.Status, again.Error));
        var busy = await api.Del("/admin/stacks/shop/compose");
        Assert.Equal((409, "stack shop still has containers"), (busy.Status, busy.Error));
        Assert.True(File.Exists(Path.Combine(h.ComposeRoot, "shop", "docker-compose.yml")));
        h.Settings = h.Settings with { ReadOnly = true };
        Assert.Equal("the Docker plugin is read-only", (await api.Del("/admin/stacks/analytics/compose")).Error);
        h.Settings = h.Settings with { ReadOnly = false, ComposeRoots = [] };
        Assert.Equal("no composeRoots are set", (await api.Del("/admin/stacks/analytics/compose")).Error);
    }

    [Fact]
    public async Task DeleteCompose_AStackWhoseOnlyContainersAreHiddenStillHasContainers()
    {
        var (h, api) = await Start(With(s => s with { Hide = ["cache", "db", "web"] }));
        Assert.Equal(409, (await api.Del("/admin/stacks/shop/compose")).Status);
        Assert.True(File.Exists(Path.Combine(h.ComposeRoot, "shop", "docker-compose.yml")));
    }

    // ---- the CLI is started safely ----

    [Fact]
    public async Task TheQdIsStartedWithoutAShell_APathWithSpacesAndShellCharactersStaysOneArgumentAndNothingIsExecuted()
    {
        var root = Folder();
        var marker = Path.Combine(root, "pwned");
        var dir = Path.Combine(root, "sp ace;touch pwned");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "f $(touch pwned).yaml"), "services: {}\n");
        var (h, api) = await Start(With(s => s with { ComposeRoots = [root] }));
        Assert.Equal(202, (await api.Post("/admin/stacks/safe/up", new { file = Path.Combine(dir, "f $(touch pwned).yaml") })).Status);
        await WaitOp(api, "op-1");
        var up = UpCalls(h)[0];
        AssertUp(up.Own, "safe", Path.Combine(dir, "f $(touch pwned).yaml"));
        Assert.Equal(dir, up.Cwd);
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public async Task ATcpHostIsPassedAsHostBeforeTheComposeWords_DockerComposeGetsDockerHost_AndRefusesATlsHost()
    {
        var root = Folder();
        var script = Path.Combine(root, "docker-compose");
        // a wrapper named docker-compose: it records through the fake
        File.WriteAllText(script, $"#!/bin/sh\nexec {DockerHarness.FakeCompose} \"$@\"\n");
        MakeExecutable(script);
        var (h, api) = await Start(With(s => s with { ComposeRoots = [root] }));
        StackFile(root, "one");
        h.Settings = h.Settings with { ComposeCommand = $"{DockerHarness.FakeCompose} compose" };
        Assert.Equal(202, (await api.Post("/admin/stacks/one/up", new { })).Status);
        await DockerHarness.UntilAsync(() => UpCalls(h).Count > 0);
        Assert.Equal(["--host", h.Engine.Endpoint, "compose"], UpCalls(h)[0].Args.Take(3));
        // docker-compose: no flags, DOCKER_HOST
        h.Settings = h.Settings with { ComposeCommand = script };
        await DockerApi.UntilAsync(async () => (await api.Get("/operations"))["operations"]!.AsArray().All(o => o!["state"]!.ToString() != "running"));
        Assert.Equal(202, (await api.Post("/admin/stacks/one/up", new { })).Status);
        await DockerHarness.UntilAsync(() => UpCalls(h).Count == 2);
        var legacy = UpCalls(h)[^1];
        Assert.Equal("--project-name=one", legacy.Args[0]);
        Assert.Equal(h.Engine.Endpoint, legacy.Env["DOCKER_HOST"]);
        // a TLS host with docker-compose
        h.Settings = h.Settings with
        {
            Hosts = new Dictionary<string, DockerHostConfig?> { ["secure"] = new DockerHostConfig { Endpoint = "tcp://127.0.0.1:2376" } },
            ComposeHosts = ["local", "secure"],
        };
        var refused = await api.Post("/admin/stacks/one/up?host=secure", new { });
        Assert.Equal((400, "compose on a TLS host needs \"docker compose\""), (refused.Status, refused.Error));
    }

    // ---- permissions ----

    [Fact]
    public async Task TheComposeRoutesNeedDockerAdmin_DockerManageIsRefused_DockerAdminIsServed()
    {
        var (h, api) = await Start(new DockerHarnessOptions { Protect = true, Settings = s => s with { AllowUnprotected = false } });
        var root = await h.Users.RootTokenAsync();
        var manager = await h.Users.UserWithPermissionsAsync(root, "manager", "commands:execute", "docker:read", "docker:manage");
        var admin = await h.Users.UserWithPermissionsAsync(root, "admin", "commands:execute", "docker:read", "docker:manage", "docker:admin");
        foreach (var (method, path, body) in new (string, string, object?)[]
                 {
                     ("PUT", "/admin/stacks/pp/compose", new { content = "services: {}\n" }), ("POST", "/admin/stacks/analytics/up", new { }),
                     ("POST", "/admin/stacks/analytics/down", new { }), ("DELETE", "/admin/stacks/analytics/compose", null),
                 })
        {
            var denied = method switch { "PUT" => await api.Put(path, body, manager), "POST" => await api.Post(path, body, manager), _ => await api.Del(path, manager) };
            Assert.Equal((path, 403), (path, denied.Status));
        }
        Assert.Equal(200, (await api.Put("/admin/stacks/pp/compose", new { content = "services: {}\n" }, admin)).Status);
        Assert.Equal("admin", (await h.AuditAsync()).First(e => e.Event == "docker.stack.compose.write").Username);
    }

    // ---- commands ----

    [Fact]
    public async Task DockerStacks_ListsTheDownStacks_StacksShowWorksForOneAndPrintsItsFile()
    {
        var (h, _) = await Start();
        var (_, list) = await Command(h, "docker stacks");
        Assert.Equal([("analytics", "down"), ("jobs", "partial"), ("shop", "partial")],
            list[0]!["rows"]!.AsArray().Select(r => (r![0]!.ToString(), r[1]!.ToString())).ToList());
        var (_, show) = await Command(h, "docker stacks show analytics");
        Assert.Equal(("heading", "Stack analytics (down)"), (show[0]!["type"]!.ToString(), show[0]!["text"]!.ToString()));
        Assert.Equal(("code", Path.Combine(h.ComposeRoot, "analytics", "compose.yaml")), (show[^1]!["type"]!.ToString(), show[^1]!["title"]!.ToString()));
    }

    [Fact]
    public async Task DockerStacksUp_AProgressBlockDone_OnFailureTheErrorAndTheLogAsACodeBlock_DockerComposeIsAnAlias()
    {
        var (h, _) = await Start();
        StackFile(h.ComposeRoot, "fail-cmd");
        var (okCode, ok) = await Command(h, "docker stacks up analytics --pull");
        Assert.Equal(0, okCode);
        Assert.Contains("Deployed stack analytics", Text(ok));
        Assert.Equal(["--pull", "always"], UpCalls(h)[0].Args.TakeLast(2));
        Assert.Equal(0, (await Command(h, "docker compose up analytics")).ExitCode);
        var (failedCode, failed) = await Command(h, "docker stacks up fail-cmd");
        Assert.Equal(1, failedCode);
        Assert.Equal(["progress", "text", "code"], failed.Select(o => o!["type"]!.ToString()));
        Assert.Equal(("Error: compose exited with code 1", "error"), (failed[1]!["value"]!.ToString(), failed[1]!["style"]!.ToString()));
        Assert.Equal(("code", "Compose output"), (failed[2]!["type"]!.ToString(), failed[2]!["title"]!.ToString()));
        Assert.Contains("Error: boom", failed[2]!["value"]!.ToString());
        var (nofileCode, nofile) = await Command(h, "docker stacks up nofile");
        Assert.Equal((1, "Error: stack nofile has no compose file under composeRoots"), (nofileCode, nofile[0]!["value"]!.ToString()));
        Assert.Equal(0, (await Command(h, $"docker stacks up nofile --file {Path.Combine(h.ComposeRoot, "analytics", "compose.yaml")}")).ExitCode);
    }

    [Fact]
    public async Task DockerStacksDown_ConfirmsWithVolumes_StacksRmDeletesTheFileOfADownStack_UpIsNoLongerAnAliasOfStart()
    {
        var (h, _) = await Start();
        var (noAnswerCode, noAnswer) = await Command(h, "docker stacks down shop --volumes");
        Assert.Equal(1, noAnswerCode);
        Assert.Contains("Remove the containers, networks and volumes of stack shop?", Text(noAnswer));
        var (_, down) = await Command(h, "docker stacks down shop --volumes --yes");
        Assert.Equal(["Removed containers: cache, db, web", "Removed networks: shop_default"], down.Select(o => o!["value"]!.ToString()));
        Assert.Equal("--volumes", h.ComposeCalls().First(c => c.Has("down")).Args[^1]);
        var (_, rm) = await Command(h, "docker stacks rm analytics --yes");
        Assert.Equal(("Deleted the compose file of stack analytics", "success"), (rm[0]!["value"]!.ToString(), rm[0]!["style"]!.ToString()));
        var (busyCode, busy) = await Command(h, "docker stacks rm jobs --yes");
        Assert.Equal((1, "Error: stack jobs still has containers"), (busyCode, busy[0]!["value"]!.ToString()));
        var start = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<Qodalis.Server.Services.ICliCommandRegistry>(h.Services)
            .FindProcessor("docker")!.Processors!.First(p => p.Command == "stacks").Processors!.First(p => p.Command == "start");
        Assert.DoesNotContain("up", start.Aliases ?? []);
    }
}
