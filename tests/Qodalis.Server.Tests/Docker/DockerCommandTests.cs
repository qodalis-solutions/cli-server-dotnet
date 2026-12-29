using Qodalis.Server.Abstractions.Helpers;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Output;
using Qodalis.Server.Models;
using Qodalis.Server.Plugin.Docker;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Config;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests.Docker;

/// <summary>
/// The <c>docker</c> terminal commands beyond the transcripts (the port of Node's <c>docker-commands.test.ts</c> and the
/// command parts of <c>docker-permissions</c>, <c>docker-review</c> and <c>docker-mcp</c>): confirmations (interactive
/// answers, <c>--yes</c>, <c>-y</c>), streaming (<c>logs --follow</c>, <c>stats --watch</c>, <c>system events --follow</c>),
/// <c>--json</c> equal to the routes' answers, the audit entries a command writes, permissions through <c>/execute</c>,
/// the root command, the sign-in rule and the commands as MCP tools.
/// </summary>
public sealed class DockerCommandTests
{
    private static ICliCommandRegistry Registry(DockerHarness h) => h.Services.GetRequiredService<ICliCommandRegistry>();

    /// <summary>A command line through <c>/execute</c> (output version <paramref name="version"/>): status, exit code and the outputs.</summary>
    private static async Task<(int Status, int ExitCode, JsonArray Outputs)> ExecuteAsync(DockerHarness h, string line, string? token = null, int? version = 2, bool sessions = false)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/qd/execute")
        {
            Content = JsonContent.Create(DockerCommandTranscriptTests.Body(Registry(h), line, version, sessions)),
        };
        if (token != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var res = await h.Client.SendAsync(request);
        var body = JsonNode.Parse(await res.Content.ReadAsStringAsync()) as JsonObject;
        return ((int)res.StatusCode, body?["exitCode"]?.GetValue<int>() ?? 0, body?["outputs"] as JsonArray ?? []);
    }

    private static async Task<string> PlainAsync(DockerHarness h, string line, string? token = null) =>
        (await ConfigCommands.PlainAsync(h.Client, Registry(h), line, token)).Text;

    private static async Task<OutputCommands.Result> InteractiveAsync(DockerHarness h, string line, Func<JsonElement, object?>? answer = null) =>
        await OutputCommands.StreamAsync(h.Client, Registry(h), line, answer);

    private static string Value(JsonNode? block) => block?["value"]?.GetValue<string>() ?? "";

    // ---- confirmations ----

    [Fact]
    public async Task Confirmation_AnInteractiveTerminalIsAsked_AndAYesRunsIt()
    {
        await using var h = await DockerHarness.StartAsync();
        var r = await InteractiveAsync(h, "docker rm worker", _ => true);
        var prompt = Assert.Single(r.Prompts);
        Assert.Equal(("confirm", "Remove container worker?"), (prompt.GetProperty("kind").GetString(), prompt.GetProperty("message").GetString()));
        Assert.Equal(("worker: removed", 0), (r.Text, r.ExitCode));
        Assert.Single(h.Engine.Calls("DELETE", "/containers/"));
    }

    [Theory]
    [InlineData("docker rm worker", "Not removed.", "/containers/")]
    [InlineData("docker rmi busybox:musl", "Not removed.", "/images/")]
    [InlineData("docker images prune", "Nothing removed.", "/images/prune")]
    [InlineData("docker images prune --all", "Nothing removed.", "/images/prune")]
    [InlineData("docker stacks down jobs", "Not removed.", "/containers/")]
    [InlineData("docker volumes rm old_data", "Not removed.", "/volumes/")]
    [InlineData("docker volumes prune", "Nothing removed.", "/volumes/prune")]
    [InlineData("docker networks rm backnet", "Not removed.", "/networks/")]
    [InlineData("docker networks prune", "Nothing removed.", "/networks/prune")]
    public async Task Confirmation_ANoOrACancelChangesNothing(string line, string text, string prefix)
    {
        foreach (var answer in new Func<JsonElement, object?>[] { _ => false, _ => null })
        {
            await using var h = await DockerHarness.StartAsync();
            var r = await InteractiveAsync(h, line, answer);
            Assert.Equal((text, 0), (r.Text, r.ExitCode));
            Assert.DoesNotContain(h.Engine.Requests, x => x.Method != "GET" && x.Path.StartsWith(prefix, StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task Confirmation_YesAndDashYAnswerWithoutAsking()
    {
        await using var h = await DockerHarness.StartAsync();
        var a = await InteractiveAsync(h, "docker rm worker --yes", _ => null);
        Assert.Empty(a.Prompts);
        Assert.Equal("worker: removed", a.Text);
        var b = await InteractiveAsync(h, "docker volumes rm old_data -y", _ => null);
        Assert.Empty(b.Prompts);
        Assert.Equal("old_data: removed", b.Text);
    }

    [Fact]
    public async Task Confirmation_ARequestThatCannotAnswer_EndsWithTheErrorAndExit1_NothingChanged()
    {
        await using var h = await DockerHarness.StartAsync();
        var r = await ExecuteAsync(h, "docker volumes prune");
        Assert.Equal(1, r.ExitCode);
        Assert.Equal("This command needs an answer (Remove every unused volume?). Run it in an interactive terminal, or pass --yes", Value(r.Outputs[0]));
        Assert.DoesNotContain(h.Engine.Requests, x => x.Method == "POST");
    }

    [Fact]
    public async Task Confirmation_ReadOnlyIsRefusedBeforeAsking()
    {
        await using var h = await DockerHarness.StartAsync(new DockerHarnessOptions { Settings = s => s with { ReadOnly = true } });
        var r = await InteractiveAsync(h, "docker rm worker", _ => true);
        Assert.Empty(r.Prompts);
        Assert.Equal(("Error: the Docker plugin is read-only", 1), (r.Text, r.ExitCode));
    }

    // ---- output ----

    [Fact]
    public async Task Json_PrintsTheRoutesAnswer_IndentedBy2_AsOneTextBlock()
    {
        await using var h = await DockerHarness.StartAsync();
        var api = new DockerApi(h);
        (string Line, string Path)[] pairs =
        [
            ("docker ps --all --json", "/containers"), ("docker images --json", "/images"), ("docker stacks --json", "/stacks"), ("docker volumes --json", "/volumes"),
            ("docker networks --json", "/networks"), ("docker system info --json", "/info"), ("docker system df --json", "/df"), ("docker inspect web --json", "/containers/web"),
            ("docker stats web --json", "/stats?ids=web"), ("docker volumes inspect old_data --json", "/volumes/old_data"),
        ];
        foreach (var (line, path) in pairs)
        {
            var command = await ExecuteAsync(h, line);
            var rest = await api.Get(path);
            var block = Assert.Single(command.Outputs)!;
            Assert.Equal("text", block["type"]!.GetValue<string>());
            var expected = JsonSerializer.Serialize(JsonDocument.Parse(rest.Body!.ToJsonString()).RootElement, new JsonSerializerOptions { WriteIndented = true, NewLine = "\n", Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
            Assert.True(expected == Value(block), $"{line}\nexpected {expected}\nactual   {Value(block)}");
        }
    }

    [Fact]
    public async Task Ps_IsATypedTable_StatusTonesForStateAndHealth_ARowOpensTheContainer()
    {
        await using var h = await DockerHarness.StartAsync();
        var table = (await ExecuteAsync(h, "docker ps")).Outputs[0]!;
        var columns = table["columns"]!.AsArray();
        Assert.Equal(
            ["Name|text", "Image|text", "State|status", "Status|text", "Health|status", "Ports|text", "Stack|text"],
            columns.Select(c => $"{c!["title"]}|{c["type"]}").ToList());
        J.Eq("""{"running":"success","paused":"warning","restarting":"warning","removing":"warning","created":"muted","exited":"muted","dead":"error"}""", columns[2]!["tones"]);
        J.Eq("""{"healthy":"success","unhealthy":"error","starting":"warning"}""", columns[4]!["tones"]);
        Assert.Equal("docker inspect cache", table["rowCommands"]![0]!.GetValue<string>());
        Assert.Equal("8080->80/tcp", table["rows"]!.AsArray().First(r => r![0]!.GetValue<string>() == "web")![5]!.GetValue<string>());
    }

    [Fact]
    public async Task Exec_StdoutThenStderrWarningToned_TheCommandsExitCode_ALongOutputIsFlagged()
    {
        await using var h = await DockerHarness.StartAsync();
        var r = await ExecuteAsync(h, "docker exec web echo hi");
        J.Eq("""[{"type":"text","value":"hello from the container"},{"type":"text","value":"warning: demo","style":"warning"}]""", r.Outputs);
        var big = await ExecuteAsync(h, "docker exec web yes");
        Assert.Equal("The output was cut at 1 MB.", Value(big.Outputs.Last()));
    }

    [Fact]
    public async Task TheRootCommand_ListsTheHosts_TheDefaultHost_AndTheSubCommands()
    {
        await using var h = await DockerHarness.StartAsync(new DockerHarnessOptions { Settings = s => s with { ReadOnly = true } });
        var r = await ExecuteAsync(h, "docker");
        Assert.Equal(["heading", "table", "key-value", "heading", "table"], r.Outputs.Select(o => o!["type"]!.GetValue<string>()).ToList());
        Assert.Contains(r.Outputs[2]!["entries"]!.AsArray(), e => e!["key"]!.GetValue<string>() == "Mode" && e["value"]!.GetValue<string>() == "read only");
        Assert.Contains("stacks", r.Outputs[4]!["rows"]!.AsArray().Select(row => row![0]!.GetValue<string>()));
    }

    [Fact]
    public async Task WithoutAnEndpoint_TheRootSaysNoHostIsConfigured()
    {
        await using var h = await DockerHarness.StartAsync(new DockerHarnessOptions { Settings = s => s with { Endpoint = "" } });
        var r = await ExecuteAsync(h, "docker");
        Assert.Equal(("text", "warning"), (r.Outputs[1]!["type"]!.GetValue<string>(), r.Outputs[1]!["style"]!.GetValue<string>()));
        Assert.Equal("Error: the Docker plugin needs configuration: set its endpoint", await PlainAsync(h, "docker ps"));
    }

    // ---- streaming (the processor is run as a streaming terminal does: interactive, with an abort) ----

    private sealed class Run
    {
        public required CliCollectingOutput Output { get; init; }
        public required CancellationTokenSource Abort { get; init; }
        public required Task<int> Done { get; init; }

        /// <summary>The blocks written so far (the command writes them on its own thread).</summary>
        public List<CliServerOutput> Blocks()
        {
            while (true)
            {
                try
                {
                    return [.. Output.Blocks];
                }
                catch (InvalidOperationException)
                {
                }
            }
        }
    }

    private static Run Stream(DockerHarness h, string line)
    {
        var body = DockerCommandTranscriptTests.Body(Registry(h), line, 2);
        var chain = (List<string>)body["chainCommands"]!;
        var command = new CliProcessCommand
        {
            Command = (string)body["command"]!, ChainCommands = chain, RawCommand = line, Positionals = (List<string>)body["positionals"]!,
            Value = (string?)body["value"], Args = ((Dictionary<string, object>)body["args"]!), Interactive = true, OutputVersion = 2,
        };
        ICliCommandProcessor processor = Registry(h).FindProcessor(command.Command)!;
        foreach (var sub in chain) processor = CliCommandNames.Find(processor.Processors, sub)!;
        var output = new CliCollectingOutput(2, command);
        var abort = new CancellationTokenSource();
        var done = Task.Run(() => ((ICliOutputCommandProcessor)processor).HandleOutputAsync(command, output, abort.Token));
        return new Run { Output = output, Abort = abort, Done = done };
    }

    [Fact]
    public async Task LogsFollow_PrintsTheTail_ThenNewLinesAsTheyCome_UntilAborted_Exit0()
    {
        await using var h = await DockerHarness.StartAsync();
        var run = Stream(h, "docker logs web --follow");
        await DockerHarness.UntilAsync(() => run.Blocks().Count > 0, 5000);
        h.Engine.PushLog("web", "stdout", "a fresh line");
        h.Engine.PushLog("web", "stderr", "a fresh problem");
        await DockerHarness.UntilAsync(() => run.Blocks().OfType<TextOutput>().Any(b => b.Value == "a fresh problem"), 5000);
        var blocks = run.Blocks().OfType<TextOutput>().ToList();
        Assert.Contains(blocks, b => b.Value == "a fresh line" && b.Style == null);
        Assert.Equal("warning", blocks.First(b => b.Value == "a fresh problem").Style);
        run.Abort.Cancel();
        Assert.Equal(0, await run.Done);
    }

    [Fact]
    public async Task StatsWatch_ReplacesTheSameTable_EveryTwoSeconds_UntilAborted()
    {
        await using var h = await DockerHarness.StartAsync();
        var run = Stream(h, "docker stats web --watch");
        // the collected blocks keep one table of the id, so count the samples the engine was asked for
        await DockerHarness.UntilAsync(() => h.Engine.Calls("GET", "/containers/").Count(r => r.Path.EndsWith("/stats")) >= 4, 8000);
        var tables = run.Blocks().OfType<TableOutput>().ToList();
        Assert.Equal("docker-stats", Assert.Single(tables).Id);
        run.Abort.Cancel();
        Assert.Equal(0, await run.Done);
    }

    [Fact]
    public async Task SystemEventsFollow_PrintsTheRecentEvents_ThenThoseThatArrive()
    {
        await using var h = await DockerHarness.StartAsync();
        var run = Stream(h, "docker system events --follow");
        await DockerHarness.UntilAsync(() => h.Engine.Calls("GET", "/events").Count >= 2, 5000);
        // the follower may register just after its request is seen: push until the event shows
        await DockerHarness.UntilAsync(() =>
        {
            h.Engine.PushEvent(new { Type = "container", Action = "start", Actor = new { ID = "abc123abc123abc123", Attributes = new { name = "newbie" } }, time = 1796000000 });
            Thread.Sleep(50);
            return run.Blocks().OfType<TableOutput>().Any(b => b.Rows!.Any(r => r.Contains("newbie")));
        }, 5000);
        run.Abort.Cancel();
        Assert.Equal(0, await run.Done);
    }

    // ---- audit, identity and permissions ----

    private static async Task<(DockerHarness H, Dictionary<string, string> Tokens)> ProtectedAsync(Func<DockerSettings, DockerSettings>? settings = null, bool mcp = false, params (string Name, string[] Permissions)[] users)
    {
        var h = await DockerHarness.StartAsync(new DockerHarnessOptions { Protect = true, Mcp = mcp, Settings = settings });
        var root = await h.Users.RootTokenAsync();
        var tokens = new Dictionary<string, string>();
        foreach (var (name, permissions) in users) tokens[name] = await h.Users.UserWithPermissionsAsync(root, name, permissions);
        return (h, tokens);
    }

    [Fact]
    public async Task Audit_ACommandThatChangesSomething_WritesTheSameEntryAsTheRoute_WithTheSignedInUser()
    {
        var (h, tokens) = await ProtectedAsync(null, false, ("ops", ["commands:execute", "docker:read", "docker:manage", "docker:exec", "docker:admin"]));
        await using var _ = h;
        Assert.Equal("web: restarted", await PlainAsync(h, "docker restart web", tokens["ops"]));
        var entries = (await h.AuditAsync()).Where(a => a.Event.StartsWith("docker.")).ToList();
        var restart = Assert.Single(entries);
        Assert.Equal(("docker.container.restart", "ops", "docker:local/container/web"), (restart.Event, restart.Username, restart.Target));
        Assert.Equal(("local", "web"), (restart.Properties!["host"]!.ToString(), restart.Properties["container"]!.ToString()));
        Assert.Equal("root", await PlainAsync(h, "docker exec web \"id -un\"", tokens["ops"]));
        entries = (await h.AuditAsync()).Where(a => a.Event.StartsWith("docker.")).ToList();
        Assert.Equal(("docker.exec.run", "ops"), (entries[1].Event, entries[1].Username));
        Assert.Equal("""["id","-un"]""", JsonSerializer.Serialize(entries[1].Properties!["command"]));
        Assert.Equal("0", entries[1].Properties!["exitCode"]!.ToString());
        Assert.DoesNotContain("\"stdout\"", JsonSerializer.Serialize(entries[1]));
    }

    [Fact]
    public async Task Exec_AnInteractiveSessionIsASessionBlock_AnErrorOtherwise_CapabilitiesSaySessions()
    {
        await using var h = await DockerHarness.StartAsync();
        var caps = JsonNode.Parse(await h.Client.GetStringAsync("/api/v1/qd/capabilities"))!;
        Assert.True(caps["sessions"]!.GetValue<bool>());
        async Task<(int ExitCode, JsonArray Outputs)> Send(object body)
        {
            var res = await h.Client.PostAsJsonAsync("/api/v1/qd/execute", body);
            var json = JsonNode.Parse(await res.Content.ReadAsStringAsync())!;
            return (json["exitCode"]!.GetValue<int>(), json["outputs"]!.AsArray());
        }
        object Body(string raw, string[] positionals, object args, bool sessions = false, int version = 2) =>
            new Dictionary<string, object?>
            {
                ["command"] = "docker", ["chainCommands"] = new[] { "exec" }, ["outputVersion"] = version, ["rawCommand"] = raw, ["positionals"] = positionals, ["args"] = args,
                ["sessions"] = sessions ? true : null,
            };
        var without = await Send(Body("docker exec web", ["web"], new { }));
        Assert.Equal(1, without.ExitCode);
        Assert.Contains("interactive session", Value(without.Outputs[0]));
        var withSessions = await Send(Body("docker exec web", ["web"], new { }, sessions: true));
        J.Eq("""[{"type":"session","path":"/ws/v1/qd/docker/exec","params":{"host":"local","container":"web"},"title":"web"}]""", withSessions.Outputs);
        // -it swallowed the container: the words are read again from the raw command line
        var it = await Send(Body("docker exec -it web sh", ["sh"], new { it = "web" }, sessions: true));
        Assert.Equal("web", it.Outputs[0]!["params"]!["container"]!.GetValue<string>());
        Assert.Equal("sh", it.Outputs[0]!["params"]!["cmd"]!.GetValue<string>());
        // a stopped container and read-only mode are refused before any session block
        var stopped = await Send(Body("docker exec worker", ["worker"], new { }, sessions: true));
        Assert.Equal((1, "Error: container worker is not running"), (stopped.ExitCode, Value(stopped.Outputs[0])));
        // v1 downgrade: text
        var v1 = await Send(Body("docker exec web", ["web"], new { }, sessions: true, version: 1));
        Assert.Contains("Interactive session", v1.Outputs.ToJsonString());
    }

    private static string Joined(JsonArray outputs) => string.Join("\n", outputs.Select(o => Value(o)));

    private static List<string> LastCmd(DockerHarness h) =>
        h.Engine.Calls("POST", "/containers/").Last().Body!["Cmd"]!.AsArray().Select(x => x!.GetValue<string>()).ToList();

    [Fact]
    public async Task Exec_TheFlagsOfTheCommandAreKept_UnameA_LsLaSlash_ShC()
    {
        await using var h = await DockerHarness.StartAsync();
        Assert.Equal("Linux web 6.1.0 #1 SMP x86_64 GNU/Linux", Joined((await ExecuteAsync(h, "docker exec web uname -a")).Outputs));
        Assert.Equal(["uname", "-a"], LastCmd(h));
        Assert.Equal("total 0", Joined((await ExecuteAsync(h, "docker exec web ls -la /")).Outputs));
        Assert.Equal(["ls", "-la", "/"], LastCmd(h));
        var sh = await ExecuteAsync(h, "docker exec web sh -c \"echo a; exit 3\"");
        Assert.Equal((3, "a"), (sh.ExitCode, Joined(sh.Outputs)));
        Assert.Equal(["sh", "-c", "echo a; exit 3"], LastCmd(h));
    }

    [Fact]
    public async Task Exec_AnOptionAfterTheContainerBelongsToTheCommand_BeforeItItIsOurs()
    {
        await using var h = await DockerHarness.StartAsync();
        Assert.Equal("--host remote", Joined((await ExecuteAsync(h, "docker exec web echo --host remote")).Outputs));
        Assert.Equal(["echo", "--host", "remote"], LastCmd(h));
        Assert.Equal("Error: unknown Docker host: nope", Joined((await ExecuteAsync(h, "docker exec --host nope web ls")).Outputs));
        Assert.Equal("root", Joined((await ExecuteAsync(h, "docker exec -u root --workdir /tmp web id -un")).Outputs));
        var create = h.Engine.Calls("POST", "/containers/").Last().Body!;
        Assert.Equal(["id", "-un"], create["Cmd"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Equal("root", create["User"]!.GetValue<string>());
        Assert.Equal("/tmp", create["WorkingDir"]!.GetValue<string>());
        Assert.Equal("Error: --timeout must be a whole number from 1 to 300", Joined((await ExecuteAsync(h, "docker exec --timeout=0 web ls")).Outputs));
        Assert.Equal("Error: the command did not finish in 1 s", Joined((await ExecuteAsync(h, "docker exec --timeout 1 web \"sleep 60\"")).Outputs));
    }

    [Fact]
    public async Task Exec_TheSessionBlockCarriesTheCommandVerbatim_ItWordsSplitBackToWhatWasTyped()
    {
        await using var h = await DockerHarness.StartAsync();
        var res = await h.Client.PostAsJsonAsync("/api/v1/qd/execute", new Dictionary<string, object?>
        {
            ["command"] = "docker", ["chainCommands"] = new[] { "exec" }, ["rawCommand"] = "docker exec -it web sh -c \"echo a; exit 3\"",
            ["positionals"] = Array.Empty<string>(), ["args"] = new Dictionary<string, object> { ["it"] = "web", ["c"] = "echo a; exit 3" },
            ["outputVersion"] = 2, ["sessions"] = true,
        });
        var block = JsonNode.Parse(await res.Content.ReadAsStringAsync())!["outputs"]![0]!;
        Assert.Equal("session", block["type"]!.GetValue<string>());
        Assert.Equal("web", block["params"]!["container"]!.GetValue<string>());
        Assert.Equal("sh \"-c\" \"echo a; exit 3\"", block["params"]!["cmd"]!.GetValue<string>());
        Assert.Equal(["sh", "-c", "echo a; exit 3"], QdValueHelpers.SplitShellWords(block["params"]!["cmd"]!.GetValue<string>()));
    }

    [Fact]
    public async Task Exec_ACommandThatCannotOpenASession_EndsWithTheTextAndNoErrorPrefix()
    {
        await using var h = await DockerHarness.StartAsync();
        var r = await ExecuteAsync(h, "docker exec web");
        J.Eq("""[{"type":"text","value":"This command opens an interactive session (web). Run it in a web CLI terminal, version 2.12 or newer","style":"error"}]""", r.Outputs);
    }

    [Fact]
    public async Task Permissions_AreEnforcedThroughExecute_TheRootNeedsDockerRead_ASubCommandAddsItsOwn()
    {
        var (h, tokens) = await ProtectedAsync(null, false,
            ("none", ["commands:execute"]),
            ("reader", ["commands:execute", "docker:read"]),
            ("manager", ["commands:execute", "docker:read", "docker:manage"]),
            ("admin", ["commands:execute", "docker:read", "docker:admin"]),
            ("exec", ["commands:execute", "docker:read", "docker:exec"]));
        await using var _ = h;
        async Task<int> Status(string line, string role) => (await ExecuteAsync(h, line, tokens[role])).Status;
        Assert.Equal(403, await Status("docker ps", "none"));
        Assert.Equal(200, await Status("docker ps", "reader"));
        Assert.Equal(403, await Status("docker stop web", "reader"));
        Assert.Equal(200, await Status("docker stop web", "manager"));
        Assert.Equal(200, await Status("docker pull busybox:musl", "manager"));
        Assert.Equal(403, await Status("docker rm worker --yes", "manager"));
        Assert.Equal(200, await Status("docker rm worker --yes", "admin"));
        Assert.Equal(403, await Status("docker exec web ls", "admin"));
        Assert.Equal(200, await Status("docker exec web ls", "exec"));
        Assert.Equal(403, await Status("docker stacks down jobs --yes", "manager"));
        Assert.Equal(200, await Status("docker stacks start jobs", "manager"));
        Assert.Equal(403, await Status("docker volumes create x", "manager"));
        Assert.Equal(403, await Status("docker images prune --yes", "reader"));
    }

    [Fact]
    public async Task Permissions_TheCommands_DockerNeedsDockerRead_EachSubCommandAddsItsOwn()
    {
        await using var h = await DockerHarness.StartAsync();
        var root = Registry(h).FindProcessor("docker")!;
        Assert.Equal(["docker:read"], root.RequiredPermissions);
        var perms = new Dictionary<string, string?>();
        void Walk(ICliCommandProcessor p, string prefix)
        {
            foreach (var sub in p.Processors ?? [])
            {
                perms[$"{prefix}{sub.Command}"] = sub.RequiredPermissions == null ? null : string.Join(",", sub.RequiredPermissions);
                Walk(sub, $"{prefix}{sub.Command} ");
            }
        }
        Walk(root, "");
        foreach (var name in new[] { "hosts", "ps", "inspect", "logs", "stats", "images", "stacks", "volumes", "networks", "system" }) Assert.Null(perms[name]);
        foreach (var name in new[] { "start", "stop", "restart", "kill", "pause", "unpause", "pull", "stacks start", "stacks stop", "stacks restart", "stacks pull" }) Assert.Equal("docker:manage", perms[name]);
        foreach (var name in new[] { "rm", "rmi", "images prune", "stacks down", "volumes create", "volumes rm", "volumes prune", "networks create", "networks rm", "networks prune", "networks connect", "networks disconnect", "registries", "login", "logout" }) Assert.Equal("docker:admin", perms[name]);
        Assert.Equal("docker:exec", perms["exec"]);
    }

    // ---- the sign-in rule ----

    [Fact]
    public async Task SignIn_CommandsEndWithErrorAndTheSameText_ForAReadAndForAChange_AndForEveryContainerOfDockerStop()
    {
        await using var h = await DockerHarness.StartAsync(new DockerHarnessOptions { Settings = s => s with { AllowUnprotected = false } });
        foreach (var line in new[] { "docker ps", "docker hosts", "docker stop web db", "docker exec web ls", "docker volumes" })
        {
            var r = await ExecuteAsync(h, line);
            Assert.Equal(1, r.ExitCode);
            J.Eq($$"""[{"type":"text","value":"Error: {{DockerService.UnprotectedText}}","style":"error"}]""", r.Outputs);
        }
        Assert.Empty(h.Engine.Requests);
    }

    // ---- the commands as MCP tools ----

    [Fact]
    public async Task Mcp_TheCommandsAreToolsToo_WithTheirOwnPermissions()
    {
        await using var h = await DockerHarness.StartAsync(new DockerHarnessOptions { Mcp = true });
        var res = await Mcp.RpcAsync(h.Client, "tools/list", new { });
        var all = res.GetProperty("result").GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()!).ToList();
        foreach (var name in new[] { "docker", "docker_ps", "docker_rm", "docker_system_df" }) Assert.Contains(name, all);
    }
}
