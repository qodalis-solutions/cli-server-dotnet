using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Commands;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Security;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Config;

namespace Qodalis.Server.Tests;

/// <summary>The <c>flows</c> terminal command: every subcommand with --json and as output v2, permissions through the gate and the executor, --yes, --wait, --input.</summary>
public sealed class FlowsCommandsTests
{
    private const string Boom = """{"schema":1,"nodes":[{"id":"trigger","type":"trigger.manual","config":{}},{"id":"bad","type":"control.fail","config":{"message":"no luck"}}],"edges":[{"id":"e1","from":"trigger","to":"bad","port":"out"}]}""";
    private const string Waiter = """{"schema":1,"nodes":[{"id":"trigger","type":"trigger.manual","config":{}},{"id":"w","type":"control.wait","config":{"duration":"1h"}},{"id":"done","type":"control.end","config":{}}],"edges":[{"id":"e1","from":"trigger","to":"w","port":"out"},{"id":"e2","from":"w","to":"done","port":"out"}]}""";

    private static readonly QdPrincipal Sys = FlowsService.SystemCaller;

    private static Task<FlowsApiHost> StartAsync() => FlowsApiHost.StartAsync();

    /// <summary>Runs a command line through <c>/execute</c> as <paramref name="who"/> (none: no sign-in, so the system).</summary>
    private static async Task<(int Status, int ExitCode, string Text, JsonElement Body)> Run(FlowsApiHost h, string line, string? who = null)
    {
        h.Client.DefaultRequestHeaders.Remove("X-Test-User");
        if (who != null) h.Client.DefaultRequestHeaders.Add("X-Test-User", who);
        var (status, text, body) = await ConfigCommands.RunAsync(h.Client, h.Service<ICliCommandRegistry>(), line);
        var exit = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("exitCode", out var e) ? e.GetInt32() : -1;
        return (status, exit, text, body);
    }

    private static JsonNode? Parsed(string text) => JsonNode.Parse(text);

    private static async Task<List<string?>> BlockTypes(FlowsApiHost h, string line)
    {
        var body = JsonSerializer.SerializeToNode(ConfigCommands.Body(line, h.Service<ICliCommandRegistry>()))!.AsObject();
        body["outputVersion"] = 2;
        var res = await h.Client.PostAsync("/api/v1/qd/execute", new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"));
        var json = JsonSerializer.Deserialize<JsonElement>(await res.Content.ReadAsStringAsync());
        return [.. json.GetProperty("outputs").EnumerateArray().Select(o => o.GetProperty("type").GetString())];
    }

    [Fact]
    public async Task ListShowValidateSteps_JsonIsTheServiceAnswer_V2GivesATableOrKeyValue()
    {
        await using var h = await StartAsync();
        await h.MakeAsync("hello", publish: true);
        Assert.True(JsonNode.DeepEquals((await h.Get("")).Body, Parsed((await Run(h, "flows list --json")).Text)));
        Assert.Contains("hello", (await Run(h, "flows list")).Text);
        var flowId = (await h.Get("")).Body!["items"]![0]!["id"]!.GetValue<string>();
        Assert.True(JsonNode.DeepEquals((await h.Get($"/{flowId}")).Body, Parsed((await Run(h, "flows show hello --json")).Text)));
        Assert.Contains("hello", (await Run(h, "flows show hello")).Text);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"valid":true,"issues":[]}"""), Parsed((await Run(h, "flows validate hello --json")).Text)));
        Assert.Contains("valid", (await Run(h, "flows validate hello")).Text);
        Assert.True(JsonNode.DeepEquals((await h.Get("/steps")).Body, Parsed((await Run(h, "flows steps --json")).Text)));
        Assert.Contains("control.if", (await Run(h, "flows steps")).Text);
        var missing = await Run(h, "flows show nope");
        Assert.Equal(1, missing.ExitCode);
        Assert.Matches("Error: ", missing.Text);
        Assert.Equal(1, (await Run(h, "flows show")).ExitCode);
    }

    [Fact]
    public async Task ADebugRun_FromTheTerminal_PausesIsSteppedAndTraced_AndTheListsFilterOnIt()
    {
        await using var h = await StartAsync();
        await h.MakeAsync("hello", publish: true);
        var started = Parsed((await Run(h, "flows run hello --debug --pause first --json")).Text)!;
        var runId = started["runId"]!.GetValue<string>();
        for (var i = 0; i < 100 && !(await Run(h, $"flows run show {runId}")).Text.Contains("the debugger"); i++) await Task.Delay(50);
        Assert.Contains("waiting for the debugger", (await Run(h, $"flows run show {runId}")).Text);
        Assert.Contains(runId, (await Run(h, "flows runs --waiting-for debugger --debug")).Text);
        Assert.Contains("(debug)", (await Run(h, "flows runs --debug")).Text);
        Assert.Equal(0, (await Run(h, $"flows run debug {runId} continue")).ExitCode);
        for (var i = 0; i < 100 && !(await Run(h, $"flows run show {runId}")).Text.Contains("completed"); i++) await Task.Delay(50);
        var trace = await Run(h, $"flows run trace {runId}");
        Assert.Contains("started", trace.Text);
        Assert.NotEmpty(Parsed((await Run(h, $"flows run trace {runId} --json")).Text)!.AsArray());
        // a refused answer is one Error line and exit code 1
        var late = await Run(h, $"flows run debug {runId} step");
        Assert.Equal(1, late.ExitCode);
        Assert.Contains("Error: ", late.Text);
        Assert.Equal(1, (await Run(h, "flows run hello --mock nope")).ExitCode);
    }

    [Fact]
    public async Task Stats_TextAndBlocks_JsonIsTheServiceAnswer_RangeBadRangeAndPermission()
    {
        await using var h = await StartAsync();
        var service = h.Service<FlowsService>();
        await h.MakeAsync("hello", publish: true);
        await h.MakeAsync("boom", Boom, publish: true);
        await service.WaitForRunAsync(Sys, await service.StartRunAsync("hello"));
        await service.WaitForRunAsync(Sys, await service.StartRunAsync("boom"));
        var json = Parsed((await Run(h, "flows stats --json")).Text)!;
        Assert.Equal("24h", json["range"]!.GetValue<string>());
        Assert.Equal(2, json["flows"]!["total"]!.GetValue<int>());
        Assert.Equal(1, json["runs"]!["completed"]!.GetValue<int>());
        Assert.Equal(1, json["runs"]!["failed"]!.GetValue<int>());
        Assert.Equal("1h", Parsed((await Run(h, "flows stats --range 1h --json")).Text)!["range"]!.GetValue<string>());
        Assert.Equal("7d", Parsed((await Run(h, "flows stats --range 7d --json")).Text)!["range"]!.GetValue<string>());

        var text = (await Run(h, "flows stats")).Text;
        foreach (var word in new[] { "Top flows", "Failing flows", "hello", "boom" }) Assert.Contains(word, text);
        Assert.Contains("Flows: the last 24h", text);

        var types = await BlockTypes(h, "flows stats");
        foreach (var expected in new[] { "heading", "key-value", "table" }) Assert.Contains(expected, types);
        Assert.Equal(2, types.Count(t => t == "table"));

        var bad = await Run(h, "flows stats --range 2h");
        Assert.Equal(1, bad.ExitCode);
        Assert.Matches("Error: .*range", bad.Text);
        Assert.Equal(403, (await Run(h, "flows stats", FlowsApiHost.User("nobody", "commands:execute"))).Status);
    }

    [Fact]
    public async Task Stats_WithNoRuns_IsZerosAndNoTables()
    {
        await using var h = await StartAsync();
        Assert.DoesNotContain("table", await BlockTypes(h, "flows stats"));
        var text = (await Run(h, "flows stats")).Text;
        Assert.Contains("No runs in the last 24h.", text);
        Assert.Contains("Total", text);
    }

    [Fact]
    public async Task OutputV2Blocks_ATableForLists_KeyValueForAFlowAndARun()
    {
        await using var h = await StartAsync();
        await h.MakeAsync("hello", publish: true);
        Assert.Contains("table", await BlockTypes(h, "flows list"));
        var types = await BlockTypes(h, "flows show hello");
        foreach (var expected in new[] { "heading", "key-value", "table" }) Assert.Contains(expected, types);
        var service = h.Service<FlowsService>();
        var runId = await service.StartRunAsync("hello");
        await service.WaitForRunAsync(Sys, runId);
        Assert.Contains("table", await BlockTypes(h, "flows runs"));
        var run = await BlockTypes(h, $"flows runs show {runId}");
        Assert.Contains("key-value", run);
        Assert.Contains("table", run);
        Assert.Contains("table", await BlockTypes(h, "flows steps"));
    }

    [Fact]
    public async Task PublishEnableDisableDuplicateDelete_EachChangesTheFlow_DeleteNeedsYes()
    {
        await using var h = await StartAsync();
        var service = h.Service<FlowsService>();
        await h.MakeAsync("hello");
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"version":1,"issues":[]}"""), Parsed((await Run(h, "flows publish hello --note first --json")).Text)));
        Assert.Contains("\"enabled\": true", (await Run(h, "flows enable hello --json")).Text);
        Assert.True((await service.GetAsync(Sys, "hello")).Enabled);
        Assert.Equal(0, (await Run(h, "flows disable hello")).ExitCode);
        Assert.False((await service.GetAsync(Sys, "hello")).Enabled);
        var copy = Parsed((await Run(h, "flows duplicate hello --as hello-copy --json")).Text)!;
        Assert.Equal("hello-copy", copy["name"]!.GetValue<string>());
        var refused = await Run(h, "flows delete hello-copy");
        Assert.Equal(1, refused.ExitCode);
        Assert.Contains("--yes", refused.Text);
        Assert.Equal("hello-copy", (await service.GetAsync(Sys, "hello-copy")).Name);
        Assert.Equal(0, (await Run(h, "flows delete hello-copy --yes")).ExitCode);
        var gone = await Assert.ThrowsAsync<FlowsException>(() => service.GetAsync(Sys, "hello-copy"));
        Assert.Equal("not_found", gone.Code);
        Assert.Equal(1, (await Run(h, "flows duplicate hello")).ExitCode);
    }

    [Fact]
    public async Task Run_Queued_WaitOnCompletedFailedAndCancelled_Input_Draft_InvalidInput()
    {
        await using var h = await StartAsync();
        var service = h.Service<FlowsService>();
        await h.MakeAsync("hello", publish: true);
        await h.MakeAsync("boom", Boom, publish: true);
        await h.MakeAsync("waiter", Waiter, publish: true);
        var queued = Parsed((await Run(h, "flows run hello --json")).Text)!;
        Assert.False(string.IsNullOrEmpty(queued["runId"]?.GetValue<string>()));
        var done = await Run(h, """flows run hello --input '{"name":"Ana Maria"}' --wait""");
        Assert.Equal(0, done.ExitCode);
        Assert.Contains("completed", done.Text);
        Assert.Contains("Hello, Ana Maria!", done.Text);
        var waited = Parsed((await Run(h, """flows run hello --input '{"name":"Bo"}' --wait --json""")).Text)!;
        Assert.Equal("completed", waited["status"]!.GetValue<string>());
        Assert.Equal("Hello, Bo!", waited["output"]!["greeting"]!.GetValue<string>());
        var failed = await Run(h, "flows run boom --wait");
        Assert.Equal(1, failed.ExitCode);
        Assert.Contains("failed", failed.Text);
        Assert.Contains("no luck", failed.Text);

        // cancelled while waiting
        var pending = Run(h, "flows run waiter --wait");
        string? id = null;
        for (var i = 0; i < 200 && id == null; i++)
        {
            id = (await service.RunsAsync(Sys, new FlowQuery { Flow = "waiter" })).Items.FirstOrDefault()?.Id;
            if (id == null) await Task.Delay(30);
        }
        Assert.NotNull(id);
        for (var i = 0; i < 200; i++)
        {
            if ((await service.RunAsync(Sys, id!)).Status == "waiting") break;
            await Task.Delay(30);
        }
        await service.CancelAsync(Sys, id!);
        var cancelled = await pending;
        Assert.Equal(1, cancelled.ExitCode);
        Assert.Contains("cancelled", cancelled.Text);

        var bad = await Run(h, "flows run hello --input {nope");
        Assert.Equal(1, bad.ExitCode);
        Assert.Contains("--input", bad.Text);

        // a draft that is not published
        await h.MakeAsync("draft-only");
        Assert.Equal(1, (await Run(h, "flows run draft-only")).ExitCode);
        var draft = await Run(h, "flows run draft-only --draft --wait");
        Assert.Equal(0, draft.ExitCode);
        Assert.Contains("completed", draft.Text);
    }

    [Fact]
    public async Task Runs_ListWithFiltersAndPaging_ShowWithSteps_CancelRetry_PruneNeedsYesAndADuration()
    {
        await using var h = await StartAsync();
        var service = h.Service<FlowsService>();
        await h.MakeAsync("hello", publish: true);
        await h.MakeAsync("boom", Boom, publish: true);
        for (var i = 0; i < 3; i++) await service.WaitForRunAsync(Sys, await service.StartRunAsync("hello"));
        var failedId = await service.StartRunAsync("boom");
        await service.WaitForRunAsync(Sys, failedId);
        var all = Parsed((await Run(h, "flows runs --json")).Text)!;
        Assert.Equal(4, all["total"]!.GetValue<int>());
        Assert.True(JsonNode.DeepEquals((await h.Get("/runs")).Body, all));
        var page = Parsed((await Run(h, "flows runs --json --take 2 --skip 2")).Text)!;
        Assert.Equal([2, 4], [page["items"]!.AsArray().Count, page["total"]!.GetValue<int>()]);
        Assert.Equal(1, Parsed((await Run(h, "flows runs list --status failed --json")).Text)!["total"]!.GetValue<int>());
        Assert.Equal(failedId, Parsed((await Run(h, "flows runs --flow boom --json")).Text)!["items"]![0]!["id"]!.GetValue<string>());
        var shown = Parsed((await Run(h, $"flows runs show {failedId} --json")).Text)!;
        Assert.Equal(failedId, shown["id"]!.GetValue<string>());
        Assert.Equal("failed", shown["status"]!.GetValue<string>());
        Assert.True(shown["steps"]!.AsArray().Count > 0);
        Assert.Equal(0, (await Run(h, $"flows runs retry {failedId}")).ExitCode);
        Assert.Contains((await Run(h, $"flows runs cancel {failedId}")).ExitCode, new[] { 0, 1 });
        Assert.Equal(1, (await Run(h, "flows runs show nope")).ExitCode);
        Assert.Contains("--yes", (await Run(h, "flows runs prune --older 1d")).Text);
        Assert.Contains("--older", (await Run(h, "flows runs prune --older soon --yes")).Text);
        Assert.Contains("\"removed\": 0", (await Run(h, "flows runs prune --older 1d --yes --json")).Text);
    }

    [Fact]
    public async Task Permissions_RefusedThroughTheGateAndThroughTheExecutorForACallerWithoutThem()
    {
        var users = new Dictionary<string, string>
        {
            ["none"] = "commands:execute", ["reader"] = "commands:execute,flows:read", ["editor"] = "commands:execute,flows:read,flows:edit", ["publisher"] = "commands:execute,flows:publish",
            ["runner"] = "commands:execute,flows:run", ["admin"] = "commands:execute,flows:admin",
        };
        string Who(string name) => FlowsApiHost.User(name, users[name].Split(','));
        await using var h = await StartAsync();
        await h.MakeAsync("hello", publish: true);
        (string Line, string Holder, string[] Others)[] matrix =
        [
            ("flows list", "reader", ["none", "runner"]),
            ("flows show hello", "reader", ["none"]),
            ("flows validate hello", "reader", ["none"]),
            ("flows steps", "reader", ["none"]),
            ("flows duplicate hello --as other", "editor", ["reader"]),
            ("flows publish hello", "publisher", ["reader", "editor"]),
            ("flows enable hello", "publisher", ["reader"]),
            ("flows disable hello", "publisher", ["reader"]),
            ("flows run hello", "runner", ["reader", "editor"]),
            ("flows runs retry x", "runner", ["reader"]),
            ("flows runs cancel x", "runner", ["reader"]),
            ("flows runs prune --older 1d --yes", "admin", ["runner", "editor"]),
            ("flows delete other --yes", "editor", ["reader", "publisher"]),
        ];
        foreach (var (line, holder, others) in matrix)
        {
            foreach (var other in others) Assert.Equal((line, other, 403), (line, other, (await Run(h, line, Who(other))).Status));
            Assert.Equal((line, holder, 200), (line, holder, (await Run(h, line, Who(holder))).Status));
        }
        // the bare `flows runs` lists: the service refuses a caller without flows:read
        var bare = await Run(h, "flows runs", Who("none"));
        Assert.Equal((200, 1), (bare.Status, bare.ExitCode));
        Assert.Contains("flows:read", bare.Text);
        // the executor sees the same permissions, with the caller's
        var executor = h.Service<ICliPluginCommandExecutor>();
        var denied = await executor.ExecuteAsync("flows publish hello", new QdPrincipal("u", "u", ["commands:execute", "flows:read"]));
        Assert.Equal(1, denied.ExitCode);
        Assert.Contains("permission_denied: flows:publish", executor.Text(denied));
        // the service checks again for a caller that got past the gate with another permission set
        var allowed = await executor.ExecuteAsync("flows list --json", new QdPrincipal("u", "u", ["commands:execute", "flows:read"]));
        Assert.Equal(0, allowed.ExitCode);
    }

    [Fact]
    public async Task CommandsExecutor_RoundTrip_QuotesAndJsonWithSpacesSurviveTheParser()
    {
        await using var h = await StartAsync();
        var service = h.Service<FlowsService>();
        await h.MakeAsync("hello", publish: true);
        await h.MakeAsync("nightly", publish: true);
        var executor = h.Service<ICliPluginCommandExecutor>();
        var caller = new QdPrincipal("u", "u", ["*"]);
        var ran = await executor.ExecuteAsync("""flows run hello --input '{"name":"Ana Maria"}' --wait""", caller);
        Assert.Equal(0, ran.ExitCode);
        Assert.Contains("Hello, Ana Maria!", executor.Text(ran));
        var refused = await executor.ExecuteAsync("flows delete nightly", caller);
        Assert.Equal(1, refused.ExitCode);
        Assert.Equal("nightly", (await service.GetAsync(Sys, "nightly")).Name);
        var deleted = await executor.ExecuteAsync("flows delete nightly --yes", caller);
        Assert.Equal(0, deleted.ExitCode);
        var gone = await Assert.ThrowsAsync<FlowsException>(() => service.GetAsync(Sys, "nightly"));
        Assert.Equal("not_found", gone.Code);
    }

    private const string ShoutYaml = "name: shout\ntitle: Shout\ntrigger:\n  type: manual\nsteps:\n  - id: a\n    type: set\n    values: {n: 1}\n  - id: done\n    type: end\n";

    [Fact]
    public async Task Check_PrintsLineColumnCodeMessageAndExits1OnProblems_JsonIsTheApiAnswer()
    {
        await using var h = await StartAsync();
        var service = h.Service<FlowsService>();
        var ok = await Run(h, $"flows check --definition '{ShoutYaml}'");
        Assert.Equal(0, ok.ExitCode);
        Assert.Contains("shout", ok.Text);
        var bad = await Run(h, "flows check --definition 'name: x\ntrigger:\n  type: manual\n  foo: 1\nsteps:\n  - id: a\n    type: end'");
        Assert.Equal(1, bad.ExitCode);
        Assert.Matches("4:3 unknown_key ", bad.Text);
        var json = Parsed((await Run(h, $"flows check --definition '{ShoutYaml}' --json")).Text);
        Assert.True(JsonNode.DeepEquals(json, JsonSerializer.SerializeToNode(await service.YamlCheckAsync(Sys, JsonValue.Create(ShoutYaml)), FlowsJsonAttribute.Options)));
        Assert.Equal(0, (await service.ListAsync(Sys, new FlowQuery())).Total);
    }

    [Fact]
    public async Task ImportExportAndShowYaml_ARoundTrip_Overwrite_ProblemsPrintAndImportNothing()
    {
        await using var h = await StartAsync();
        var service = h.Service<FlowsService>();
        var imported = await Run(h, $"flows import --definition '{ShoutYaml}'");
        Assert.Equal(0, imported.ExitCode);
        Assert.Contains("shout created", imported.Text);
        var shout = await service.GetAsync(Sys, "shout");
        Assert.Equal(("Shout", false), (shout.Title, shout.Enabled));
        var exported = await Run(h, "flows export shout");
        Assert.Equal(0, exported.ExitCode);
        var expected = await service.ToYamlAsync(Sys, new FlowYamlExportRequest { Ids = new JsonArray("shout") });
        Assert.Equal(expected.Yaml.TrimEnd('\n'), exported.Text);
        Assert.True(JsonNode.DeepEquals(JsonSerializer.SerializeToNode(expected, FlowsJsonAttribute.Options), Parsed((await Run(h, "flows export shout --json")).Text)));
        Assert.Equal(exported.Text, (await Run(h, "flows show shout --yaml")).Text);
        Assert.Equal(1, (await Run(h, $"flows import --definition '{ShoutYaml}'")).ExitCode);
        Assert.Contains("\"created\": false", (await Run(h, $"flows import --definition '{ShoutYaml}' --overwrite --json")).Text);
        var bad = await Run(h, "flows import --definition 'name: y\ntrigger: manual'");
        Assert.Equal(1, bad.ExitCode);
        Assert.Matches("2:10 invalid_type", bad.Text);
        var gone = await Assert.ThrowsAsync<FlowsException>(() => service.GetAsync(Sys, "y"));
        Assert.Equal("not_found", gone.Code);
    }

    [Fact]
    public async Task YamlPermissions_CheckAndExportNeedFlowsRead_ImportFlowsEdit()
    {
        var users = new Dictionary<string, string>
        {
            ["reader"] = "commands:execute,flows:read", ["editor"] = "commands:execute,flows:edit", ["none"] = "commands:execute",
        };
        string Who(string name) => FlowsApiHost.User(name, users[name].Split(','));
        await using var h = await StartAsync();
        Assert.Equal(403, (await Run(h, $"flows check --definition '{ShoutYaml}'", Who("none"))).Status);
        Assert.Equal(200, (await Run(h, $"flows check --definition '{ShoutYaml}'", Who("reader"))).Status);
        Assert.Equal(403, (await Run(h, "flows export x", Who("none"))).Status);
        Assert.Equal(403, (await Run(h, $"flows import --definition '{ShoutYaml}'", Who("reader"))).Status);
        Assert.Equal(200, (await Run(h, $"flows import --definition '{ShoutYaml}'", Who("editor"))).Status);
    }
}

