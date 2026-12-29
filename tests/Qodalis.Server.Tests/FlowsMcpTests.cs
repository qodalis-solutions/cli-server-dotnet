using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Mcp;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Security;

namespace Qodalis.Server.Tests;

/// <summary>The flows MCP tools: schemas and permissions, the service behind them, refusals, flows_run with wait, the server's tool list.</summary>
public sealed class FlowsMcpTests
{
    private static readonly string[] Tools =
        ["flows_list", "flows_get", "flows_steps", "flows_sources", "flows_schema", "flows_check_yaml", "flows_import", "flows_export", "flows_validate", "flows_save_draft", "flows_publish", "flows_set_enabled", "flows_run", "flows_runs", "flows_stats", "flows_run_explain", "flows_run_get", "flows_run_retry", "flows_run_cancel", "flows_actions_list", "flows_action_get", "flows_action_save", "flows_action_delete", "flows_action_test", "flows_tasks", "flows_task_get", "flows_task_complete"];

    private static readonly QdPrincipal Sys = FlowsService.SystemCaller;

    private static readonly Dictionary<string, string> Users = new()
    {
        ["none"] = "commands:execute", ["reader"] = "commands:execute,flows:read", ["editor"] = "commands:execute,flows:read,flows:edit",
        ["publisher"] = "commands:execute,flows:read,flows:publish", ["runner"] = "commands:execute,flows:read,flows:run", ["dev"] = "commands:execute,flows:read,flows:run,flows:edit",
        ["root"] = "commands:execute,flows:read,flows:edit,flows:publish,flows:run,flows:tasks,flows:admin",
    };

    private static Task<FlowsApiHost> StartAsync() => FlowsApiHost.StartAsync(qd: c => c.AddMcp());

    private static FlowsMcpToolProvider Provider(FlowsApiHost h) => h.Host.Services.GetServices<IMcpToolProvider>().OfType<FlowsMcpToolProvider>().Single();

    private static McpToolContext Context(FlowsApiHost h, params string[] permissions) => new(new QdPrincipal("u", "mcp-user", permissions), h.Host.Services);

    private static async Task<IReadOnlyList<McpToolDefinition>> OwnTools(FlowsApiHost h) => await Provider(h).GetToolsAsync(Context(h, "*"), CancellationToken.None);

    private static async Task<JsonElement> Rpc(FlowsApiHost h, string method, object? @params, string user)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, Mcp.Path) { Content = new StringContent(Mcp.Request(method, @params), Encoding.UTF8, "application/json") };
        request.Headers.Add("X-Test-User", $"{user};{Users[user]}");
        var response = await h.Client.SendAsync(request);
        Assert.Equal(200, (int)response.StatusCode);
        return JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync());
    }

    /// <summary>The result of a tool call (an error answer of the server counts as a refusal: isError true).</summary>
    private static async Task<JsonNode> Call(FlowsApiHost h, string name, object args, string user)
    {
        var root = JsonNode.Parse((await Rpc(h, "tools/call", new { name, arguments = args }, user)).GetRawText())!;
        return root["result"] ?? new JsonObject { ["isError"] = true, ["structuredContent"] = new JsonObject { ["error"] = root["error"]?["message"]?.DeepClone() } };
    }

    private static JsonNode? Structured(JsonNode result) => result["structuredContent"];

    private static JsonNode Def(string json) => JsonNode.Parse(json)!;

    private static async Task<string[]> Names(FlowsApiHost h, string user, ISet<string> own) =>
        [.. (await Rpc(h, "tools/list", null, user)).GetProperty("result").GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()!).Where(own.Contains).Order()];

    [Fact]
    public async Task EveryToolHasASchemaItsPermissionsAndTheRightHints_ThereIsNoDeleteTool()
    {
        await using var h = await StartAsync();
        var tools = await OwnTools(h);
        Assert.Equal(Tools, tools.Select(t => t.Name));
        foreach (var t in tools)
        {
            Assert.Equal("object", t.InputSchema["type"]!.GetValue<string>());
            Assert.False(t.InputSchema["additionalProperties"]!.GetValue<bool>());
            Assert.True(t.Description.Length > 20);
            Assert.Single(t.RequiredPermissions);
            // The one destructive tool deletes a custom action (a flow has no delete tool)
            if (t.Name == "flows_action_delete") Assert.True(t.Annotations?.DestructiveHint);
            else Assert.Null(t.Annotations?.DestructiveHint);
        }
        var perm = tools.ToDictionary(t => t.Name, t => t.RequiredPermissions[0]);
        foreach (var (name, expected) in new Dictionary<string, string>
        {
            ["flows_list"] = "flows:read", ["flows_steps"] = "flows:read", ["flows_save_draft"] = "flows:edit", ["flows_publish"] = "flows:publish", ["flows_set_enabled"] = "flows:publish",
            ["flows_run"] = "flows:run", ["flows_run_retry"] = "flows:run", ["flows_run_cancel"] = "flows:run", ["flows_run_get"] = "flows:read", ["flows_stats"] = "flows:read", ["flows_run_explain"] = "flows:read", ["flows_sources"] = "flows:admin",
            ["flows_actions_list"] = "flows:read", ["flows_action_get"] = "flows:read", ["flows_action_save"] = "flows:edit", ["flows_action_delete"] = "flows:edit", ["flows_action_test"] = "flows:run",
        }) Assert.Equal(expected, perm[name]);
        foreach (var name in new[] { "flows_list", "flows_get", "flows_steps", "flows_sources", "flows_schema", "flows_check_yaml", "flows_export", "flows_validate", "flows_runs", "flows_stats", "flows_run_get", "flows_run_explain", "flows_actions_list", "flows_action_get" })
        {
            var annotations = tools.Single(t => t.Name == name).Annotations;
            Assert.True(annotations?.ReadOnlyHint);
            Assert.Null(annotations!.DestructiveHint);
            Assert.Null(annotations.IdempotentHint);
        }
        Assert.Matches(@"(?is)validate.*save the draft.*publish.*run", tools.Single(t => t.Name == "flows_save_draft").Description);
        Assert.Equal("boolean", tools.Single(t => t.Name == "flows_run").InputSchema["properties"]!["wait"]!["type"]!.GetValue<string>());
    }

    [Fact]
    public async Task TheServerListsThemPerPermissionWhenMcpIsOn()
    {
        await using var h = await StartAsync();
        var own = (await OwnTools(h)).Select(t => t.Name).ToHashSet();
        Assert.Equal(Tools.Order(), await Names(h, "root", own));
        Assert.Empty(await Names(h, "none", own));
        Assert.Equal(["flows_action_get", "flows_actions_list", "flows_check_yaml", "flows_export", "flows_get", "flows_list", "flows_run_explain", "flows_run_get", "flows_runs", "flows_schema", "flows_stats", "flows_steps", "flows_validate"], await Names(h, "reader", own));
        Assert.Equal(["flows_action_get", "flows_action_test", "flows_actions_list", "flows_check_yaml", "flows_export", "flows_get", "flows_list", "flows_run", "flows_run_cancel", "flows_run_explain", "flows_run_get", "flows_run_retry", "flows_runs", "flows_schema", "flows_stats", "flows_steps", "flows_validate"], await Names(h, "runner", own));
    }

    [Fact]
    public async Task SaveValidatePublishRun_QueuedAndWithWait_RunsRunGetRetryCancelEnable_TheyCallTheService()
    {
        await using var h = await StartAsync();
        var service = h.Service<FlowsService>();
        var hello = Def(FlowsApiHost.Hello);
        var saved = await Call(h, "flows_save_draft", new { name = "hello", title = "Hello", definition = hello }, "editor");
        Assert.False(saved["isError"]!.GetValue<bool>());
        Assert.Equal("hello", Structured(saved)!["name"]!.GetValue<string>());
        Assert.Equal(1, Structured(saved)!["draftRevision"]!.GetValue<int>());
        var again = await Call(h, "flows_save_draft", new { name = "hello", title = "Hello 2", definition = hello, expectedRevision = 1 }, "editor");
        Assert.Equal("Hello 2", Structured(again)!["title"]!.GetValue<string>());
        Assert.Equal(2, Structured(again)!["draftRevision"]!.GetValue<int>());
        var stale = await Call(h, "flows_save_draft", new { name = "hello", definition = hello, expectedRevision = 1 }, "editor");
        Assert.True(stale["isError"]!.GetValue<bool>());
        Assert.Equal("conflict", Structured(stale)!["error"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(Def("""{"valid":true,"issues":[]}"""), Structured(await Call(h, "flows_validate", new { name = "hello" }, "reader"))));
        var bad = await Call(h, "flows_validate", new { name = "hello", definition = new { schema = 1, nodes = new[] { new { id = "x", type = "nope.type", config = new { } } }, edges = Array.Empty<object>() } }, "reader");
        Assert.False(Structured(bad)!["valid"]!.GetValue<bool>());
        Assert.True(JsonNode.DeepEquals(Def("""{"version":1,"issues":[]}"""), Structured(await Call(h, "flows_publish", new { name = "hello", note = "n" }, "publisher"))));
        Assert.True(Structured(await Call(h, "flows_set_enabled", new { name = "hello", enabled = true }, "publisher"))!["enabled"]!.GetValue<bool>());
        Assert.False(Structured(await Call(h, "flows_set_enabled", new { name = "hello", enabled = false }, "publisher"))!["enabled"]!.GetValue<bool>());

        var queued = await Call(h, "flows_run", new { name = "hello", input = new { name = "Ana" } }, "runner");
        Assert.False(string.IsNullOrEmpty(Structured(queued)!["runId"]?.GetValue<string>()));
        var waited = await Call(h, "flows_run", new { name = "hello", input = new { name = "Ana" }, wait = true }, "runner");
        Assert.False(waited["isError"]!.GetValue<bool>());
        var run = Structured(waited)!;
        Assert.Equal("completed", run["status"]!.GetValue<string>());
        Assert.True(run["finished"]!.GetValue<bool>());
        Assert.Equal("Hello, Ana!", run["output"]!["greeting"]!.GetValue<string>());
        Assert.Equal(["set", "done"], run["steps"]!.AsArray().Select(s => s!["nodeId"]!.GetValue<string>()));
        Assert.Null(run["state"]);

        var listed = await Call(h, "flows_list", new { q = "hel" }, "reader");
        Assert.True(JsonNode.DeepEquals((await h.Get("?q=hel", $"reader;{Users["reader"]}")).Body, Structured(listed)));
        Assert.Equal(3, Structured(await Call(h, "flows_get", new { name = "hello" }, "reader"))!["definition"]!["nodes"]!.AsArray().Count);
        Assert.Contains("control.if", Structured(await Call(h, "flows_steps", new { }, "reader"))!["items"]!.AsArray().Select(s => s!["type"]!.GetValue<string>()));
        var runs = await Call(h, "flows_runs", new { flow = "hello", status = "completed" }, "reader");
        Assert.Equal(2, Structured(runs)!["total"]!.GetValue<int>());
        var stats = await Call(h, "flows_stats", new { range = "1h" }, "reader");
        Assert.Equal("1h", Structured(stats)!["range"]!.GetValue<string>());
        Assert.Equal(60, Structured(stats)!["bucketSeconds"]!.GetValue<int>());
        Assert.Equal(2, Structured(stats)!["runs"]!["completed"]!.GetValue<int>());
        // `range: null` is the default range (contract 25, review of 2026-12-26)
        Assert.Equal("24h", Structured(await Call(h, "flows_stats", new { range = (string?)null }, "reader"))!["range"]!.GetValue<string>());
        var badRange = await Call(h, "flows_stats", new { range = "2h" }, "reader");
        Assert.True(badRange["isError"]!.GetValue<bool>());
        Assert.Equal("invalid_field", Structured(badRange)!["error"]!.GetValue<string>());
        // a range that is not text is refused by the tool's schema before the service sees it
        Assert.True((await Call(h, "flows_stats", new { range = 5 }, "reader"))["isError"]!.GetValue<bool>());
        var runId = run["id"]!.GetValue<string>();
        var got = Structured(await Call(h, "flows_run_get", new { id = runId }, "reader"))!;
        Assert.Equal("completed", got["status"]!.GetValue<string>());
        Assert.Equal(2, got["stepsTotal"]!.GetValue<int>());
        Assert.Equal(2, got["steps"]!.AsArray().Count);

        await h.MakeAsync("boom", FlowsApiHost.Failing, publish: true);
        var failed = Structured(await Call(h, "flows_run", new { name = "boom", wait = true }, "runner"))!;
        var explained = Structured(await Call(h, "flows_run_explain", new { id = failed["id"]!.GetValue<string>() }, "reader"))!;
        Assert.Equal("failed", explained["status"]!.GetValue<string>());
        Assert.False(explained["debug"]!.GetValue<bool>());
        Assert.NotNull(explained["failingStep"]!["nodeId"]);
        Assert.NotNull(explained["error"]);
        Assert.Equal("failed", failed["status"]!.GetValue<string>());
        Assert.True(failed["finished"]!.GetValue<bool>());
        Assert.False((await Call(h, "flows_run_retry", new { id = failed["id"]!.GetValue<string>() }, "runner"))["isError"]!.GetValue<bool>());
        Assert.Equal("not_cancellable", Structured(await Call(h, "flows_run_cancel", new { id = runId }, "runner"))!["error"]!.GetValue<string>());
        // a draft run needs flows:edit as well
        await h.MakeAsync("only-draft");
        Assert.True((await Call(h, "flows_run", new { name = "only-draft", draft = true }, "runner"))["isError"]!.GetValue<bool>());
        var draft = await Call(h, "flows_run", new { name = "only-draft", draft = true, wait = true }, "dev");
        Assert.Equal("completed", Structured(draft)!["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task ACallWithoutThePermission_IsRefused()
    {
        await using var h = await StartAsync();
        await h.MakeAsync("hello", publish: true);
        var hello = Def(FlowsApiHost.Hello);
        (string Name, object Args, string Who)[] denied =
        [
            ("flows_list", new { }, "none"),
            ("flows_save_draft", new { name = "x", definition = hello }, "reader"),
            ("flows_publish", new { name = "hello" }, "editor"),
            ("flows_set_enabled", new { name = "hello", enabled = true }, "reader"),
            ("flows_run", new { name = "hello" }, "reader"),
            ("flows_run_cancel", new { id = "x" }, "publisher"),
        ];
        foreach (var (name, args, who) in denied)
        {
            // listed tools are filtered by permission, and a call to one the caller may not use is an error
            var result = await Call(h, name, args, who);
            Assert.Equal((name, true), (name, result["isError"]!.GetValue<bool>()));
        }
        // the service checks again with the same caller when a tool is called directly
        var publish = (await OwnTools(h)).Single(t => t.Name == "flows_publish");
        var direct = await publish.CallAsync(new JsonObject { ["name"] = "hello" }, Context(h, "flows:read"), CancellationToken.None);
        Assert.True(direct.IsError);
        Assert.Equal("forbidden", direct.Structured!["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task YamlTools_SchemaCheckImportExport_AndFlowsSaveDraftWithYaml()
    {
        await using var h = await StartAsync();
        var service = h.Service<FlowsService>();
        const string yaml = "name: shout\ntitle: Shout\ntrigger:\n  type: manual\nsteps:\n  - id: a\n    type: set\n    values: {n: 1}\n  - id: done\n    type: end\n";
        var schema = await Call(h, "flows_schema", new { }, "reader");
        Assert.Equal("https://json-schema.org/draft/2020-12/schema", Structured(schema)!["$schema"]!.GetValue<string>());
        var checkedYaml = Structured(await Call(h, "flows_check_yaml", new { yaml }, "reader"))!;
        Assert.Empty(checkedYaml["errors"]!.AsArray());
        Assert.Equal("shout", checkedYaml["flows"]![0]!["name"]!.GetValue<string>());
        var bad = Structured(await Call(h, "flows_check_yaml", new { yaml = "name: x\nfoo: 1\n" }, "reader"))!;
        Assert.Equal((2, 1, "unknown_key"), (bad["errors"]![0]!["line"]!.GetValue<int>(), bad["errors"]![0]!["column"]!.GetValue<int>(), bad["errors"]![0]!["code"]!.GetValue<string>()));
        Assert.True((await Call(h, "flows_import", new { yaml }, "reader"))["isError"]!.GetValue<bool>());
        var imported = Structured(await Call(h, "flows_import", new { yaml }, "editor"))!;
        Assert.Equal(("shout", true), (imported["flows"]![0]!["name"]!.GetValue<string>(), imported["flows"]![0]!["created"]!.GetValue<bool>()));
        var failed = await Call(h, "flows_import", new { yaml = "name: z\ntrigger: manual\n" }, "editor");
        Assert.True(failed["isError"]!.GetValue<bool>());
        Assert.Equal("invalid_yaml", Structured(failed)!["error"]!.GetValue<string>());
        Assert.Equal("invalid_type", Structured(failed)!["errors"]![0]!["code"]!.GetValue<string>());
        var exported = Structured(await Call(h, "flows_export", new { name = "shout" }, "reader"))!;
        Assert.Equal((await service.ToYamlAsync(Sys, new FlowYamlExportRequest { Ids = new JsonArray("shout") })).Yaml, exported["yaml"]!.GetValue<string>());
        var saved = Structured(await Call(h, "flows_save_draft", new { name = "viayaml", yaml = yaml.Replace("name: shout", "name: viayaml") }, "editor"))!;
        Assert.Equal(("viayaml", "Shout"), (saved["name"]!.GetValue<string>(), saved["title"]!.GetValue<string>()));
        Assert.True((await Call(h, "flows_save_draft", new { name = "other", yaml }, "editor"))["isError"]!.GetValue<bool>());
        Assert.True((await Call(h, "flows_save_draft", new { name = "viayaml", yaml, definition = Def(FlowsApiHost.Hello), expectedRevision = 1 }, "editor"))["isError"]!.GetValue<bool>());
    }
}
