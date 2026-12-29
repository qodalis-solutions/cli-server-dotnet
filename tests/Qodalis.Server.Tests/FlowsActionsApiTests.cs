using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Commands;
using Qodalis.Server.Services;
using Qodalis.Server.Security;
using Qodalis.Server.Extensions;
using Qodalis.Server.Mcp;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Tests.Config;

namespace Qodalis.Server.Tests;

/// <summary>The custom action routes, terminal commands and MCP tools: every route once for success and once for its permission (port of Node's <c>flows-actions-api.test.ts</c>).</summary>
public sealed class FlowsActionsApiTests
{
    private static readonly Dictionary<string, string> Users = new()
    {
        ["none"] = "commands:execute", ["reader"] = "commands:execute,flows:read", ["editor"] = "commands:execute,flows:read,flows:edit",
        ["runner"] = "commands:execute,flows:read,flows:run", ["root"] = "*",
    };

    private static string Who(string who) => FlowsApiHost.User(who, Users[who].Split(','));

    private static JsonObject Greet() => ActionsRig.Greet();

    private static string GreetJson => Greet().ToJsonString();

    private static Task<ActionsRig> StartAsync(Action<QdFlowsBuilder>? configure = null) => ActionsRig.StartAsync(configure);

    private static async Task<FlowsReply> Api(ActionsRig rig, HttpMethod method, string path, string who, string? body = null) =>
        await rig.Host.SendAsync(method, $"/actions{path}", Who(who), body);

    private static string Def(JsonNode definition, JsonNode? more = null)
    {
        var body = new JsonObject { ["definition"] = definition.DeepClone() };
        if (more is JsonObject extra) foreach (var (k, v) in extra) body[k] = v?.DeepClone();
        return body.ToJsonString();
    }

    private static string DefOf(JsonObject definition) => Def(definition);

    [Fact]
    public async Task Routes_CreateListWithQAndPagingGetByNameAndIdValidateUpdateWithExpectedRevisionTestDelete_Success()
    {
        await using var rig = await StartAsync();
        var created = await Api(rig, HttpMethod.Post, "", "root", DefOf(Greet()));
        Assert.Equal(201, created.Code);
        Assert.Equal(("greet", "custom.greet", "ui", 1, "Greet"), (created["name"]!.GetValue<string>(), created["type"]!.GetValue<string>(), created["origin"]!.GetValue<string>(), created["revision"]!.GetValue<int>(), created["title"]!.GetValue<string>()));
        await Api(rig, HttpMethod.Post, "", "root", DefOf((JsonObject)JsonNode.Parse("""{"name":"other","run":{"type":"command","commands":["echo x"]}}""")!));
        var list = await Api(rig, HttpMethod.Get, "?size=1", "root");
        Assert.Equal((2, "greet"), (list["total"]!.GetValue<int>(), list["items"]![0]!["name"]!.GetValue<string>()));
        Assert.Equal(["other"], (await Api(rig, HttpMethod.Get, "?q=OTH", "root"))["items"]!.AsArray().Select(a => a!["name"]!.GetValue<string>()));
        Assert.Equal("greet", (await Api(rig, HttpMethod.Get, "/greet", "root"))["definition"]!["name"]!.GetValue<string>());
        Assert.Equal("greet", (await Api(rig, HttpMethod.Get, $"/{created["id"]!.GetValue<string>()}", "root"))["name"]!.GetValue<string>());
        Assert.Equal(404, (await Api(rig, HttpMethod.Get, "/nope", "root")).Code);
        Assert.NotEmpty((await Api(rig, HttpMethod.Post, "/validate", "root", """{"definition":{"name":"Bad"}}"""))["issues"]!.AsArray());
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"issues":[]}"""), (await Api(rig, HttpMethod.Post, "/validate", "root", DefOf(Greet()))).Body));
        var dup = await Api(rig, HttpMethod.Post, "", "root", DefOf(Greet()));
        Assert.Equal((409, "name_taken"), (dup.Code, dup["error"]!.GetValue<string>()));
        var bad = await Api(rig, HttpMethod.Post, "", "root", """{"definition":{"name":"Bad Name"}}""");
        Assert.Equal((400, "invalid_definition"), (bad.Code, bad["error"]!.GetValue<string>()));
        var titled = Greet();
        titled["title"] = "Hi";
        var updated = await Api(rig, HttpMethod.Put, "/greet", "root", Def(titled, new JsonObject { ["expectedRevision"] = 1 }));
        Assert.Equal((2, "Hi"), (updated["revision"]!.GetValue<int>(), updated["title"]!.GetValue<string>()));
        var stale = await Api(rig, HttpMethod.Put, "/greet", "root", Def(Greet(), new JsonObject { ["expectedRevision"] = 1 }));
        Assert.Equal((409, "conflict", 2), (stale.Code, stale["error"]!.GetValue<string>(), stale["revision"]!.GetValue<int>()));
        var tested = await Api(rig, HttpMethod.Post, "/greet/test", "root", """{"input":{"name":"Ana"}}""");
        Assert.Equal(("completed", "Hello, Ana"), (tested["status"]!.GetValue<string>(), tested["output"]!["text"]!.GetValue<string>()));
        Assert.True(tested["durationMs"]!.GetValue<double>() >= 0);
        var missing = await Api(rig, HttpMethod.Post, "/greet/test", "root", """{"input":{"name":5}}""");
        Assert.Equal("failed", missing["status"]!.GetValue<string>());
        Assert.Equal(204, (await Api(rig, HttpMethod.Delete, "/other", "root")).Code);
        Assert.Equal(404, (await Api(rig, HttpMethod.Get, "/other", "root")).Code);
    }

    [Fact]
    public async Task EveryRouteAnswers403WithoutItsPermission_AndTestNeedsThePermissionsOfTheKind()
    {
        await using var rig = await StartAsync();
        await rig.Actions.CreateAsync(Qodalis.Server.Plugin.Flows.FlowsService.SystemCaller, new FlowActionRequest { Definition = Greet() });
        await rig.Actions.CreateAsync(Qodalis.Server.Plugin.Flows.FlowsService.SystemCaller, new FlowActionRequest { Definition = JsonNode.Parse("""{"name":"call","permissions":["http:request"],"run":{"type":"http","url":"https://example.test/x"}}""") });
        var other = Greet();
        other["name"] = "n2";
        (HttpMethod Method, string Path, string Who, string? Body)[] refused =
        [
            (HttpMethod.Get, "", "none", null), (HttpMethod.Get, "/greet", "none", null), (HttpMethod.Post, "/validate", "none", DefOf(Greet())),
            (HttpMethod.Post, "", "reader", DefOf(other)), (HttpMethod.Put, "/greet", "reader", Def(Greet(), new JsonObject { ["expectedRevision"] = 1 })), (HttpMethod.Delete, "/greet", "reader", null),
            (HttpMethod.Post, "/greet/test", "reader", """{"input":{}}"""),
        ];
        foreach (var (method, path, who, body) in refused)
            Assert.Equal((method.Method, path, 403), (method.Method, path, (await Api(rig, method, path, who, body)).Code));
        // allowed with just the permission
        Assert.Equal(200, (await Api(rig, HttpMethod.Get, "", "reader")).Code);
        var n3 = Greet();
        n3["name"] = "n3";
        Assert.Equal(201, (await Api(rig, HttpMethod.Post, "", "editor", DefOf(n3))).Code);
        Assert.Equal(200, (await Api(rig, HttpMethod.Post, "/greet/test", "runner", """{"input":{"name":"x"}}""")).Code);
        // an http action needs http:request on the caller as well: no permission_escalation through test
        var denied = await Api(rig, HttpMethod.Post, "/call/test", "runner", "{}");
        Assert.Equal((403, "http:request"), (denied.Code, denied["permission"]!.GetValue<string>()));
    }

    [Fact]
    public async Task ACodeActionIsReadOnlyOverTheApi_409CodeAction()
    {
        await using var rig = await StartAsync(b => b.AddAction(Greet()));
        Assert.Equal("code", (await Api(rig, HttpMethod.Get, "/greet", "root"))["origin"]!.GetValue<string>());
        var put = await Api(rig, HttpMethod.Put, "/greet", "root", Def(Greet(), new JsonObject { ["expectedRevision"] = 1 }));
        Assert.Equal((409, "code_action"), (put.Code, put["error"]!.GetValue<string>()));
        var del = await Api(rig, HttpMethod.Delete, "/greet", "root");
        Assert.Equal((409, "code_action"), (del.Code, del["error"]!.GetValue<string>()));
    }

    [Fact]
    public async Task ActionsIsAReservedFlowName_EventsAndAuditAreWrittenForCreateUpdateDeleteAndTest()
    {
        var audits = new List<string>();
        await using var rig = await StartAsync(f => f.SetAudit((entry, _) => { lock (audits) audits.Add(entry.Event); return Task.CompletedTask; }));
        var reserved = await rig.Host.SendAsync(HttpMethod.Post, "", Who("root"), """{"name":"actions","definition":{"schema":1,"nodes":[{"id":"trigger","type":"trigger.manual","config":{}}],"edges":[]}}""");
        Assert.Equal(400, reserved.Code);
        var seen = new List<string>();
        rig.Host.Service<Qodalis.Server.Abstractions.Events.IQdEventBus>().Subscribe("flow:*", (e, _) => { lock (seen) seen.Add(e.Type); return Task.CompletedTask; });
        await Api(rig, HttpMethod.Post, "", "root", DefOf(Greet()));
        await Api(rig, HttpMethod.Put, "/greet", "root", Def(Greet(), new JsonObject { ["expectedRevision"] = 1 }));
        await Api(rig, HttpMethod.Post, "/greet/test", "root", """{"input":{}}""");
        await Api(rig, HttpMethod.Delete, "/greet", "root");
        await Task.Delay(100);
        lock (seen) Assert.Equal(["flow:action-created", "flow:action-updated", "flow:action-deleted"], seen.Where(t => t.StartsWith("flow:action", StringComparison.Ordinal)));
        lock (audits) Assert.Equal(["flows.action.create", "flows.action.update", "flows.action.test", "flows.action.delete"], audits.Where(a => a.StartsWith("flows.action", StringComparison.Ordinal)));
    }

    // ------------------------------------------------------------------ the terminal

    private static async Task<(int ExitCode, string Text, int Status)> Run(ActionsRig rig, string line, string who)
    {
        var h = rig.Host;
        h.Client.DefaultRequestHeaders.Remove("X-Test-User");
        h.Client.DefaultRequestHeaders.Add("X-Test-User", Who(who));
        var (status, text, body) = await ConfigCommands.RunAsync(h.Client, h.Service<ICliCommandRegistry>(), line);
        var exit = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("exitCode", out var e) ? e.GetInt32() : -1;
        return (exit, text, status);
    }

    [Fact]
    public async Task Commands_ListShowCreateUpdateTestDeleteWithJson_PermissionsFollowTheApi()
    {
        await using var rig = await StartAsync();
        var created = await Run(rig, $"flows actions create --definition '{GreetJson}' --json", "editor");
        Assert.Equal(0, created.ExitCode);
        var createdJson = JsonNode.Parse(created.Text)!;
        Assert.Equal(("greet", "custom.greet"), (createdJson["name"]!.GetValue<string>(), createdJson["type"]!.GetValue<string>()));
        Assert.Contains("greet", (await Run(rig, "flows actions list --json", "reader")).Text);
        Assert.Equal(1, JsonNode.Parse((await Run(rig, "flows actions show greet --json", "reader")).Text)!["revision"]!.GetValue<int>());
        Assert.Contains("greet", (await Run(rig, "flows actions list", "reader")).Text);
        const string yaml = "name: greet\ntitle: Greeter\npermissions: [commands:execute]\ninputs:\n  - name: name\n    type: string\nrun:\n  type: command\n  commands: [\"echo Hi {{ input.name }}\"]\n";
        var updated = JsonNode.Parse((await Run(rig, $"flows actions update greet --definition '{yaml}' --json", "editor")).Text)!;
        Assert.Equal(("Greeter", 2), (updated["title"]!.GetValue<string>(), updated["revision"]!.GetValue<int>()));
        var tested = JsonNode.Parse((await Run(rig, """flows actions test greet --input '{"name":"Ana"}' --json""", "runner")).Text)!;
        Assert.Equal(("completed", "Hi Ana"), (tested["status"]!.GetValue<string>(), tested["output"]!["text"]!.GetValue<string>()));
        Assert.Equal(1, (await Run(rig, "flows actions delete greet", "editor")).ExitCode);
        Assert.Contains("is deleted", (await Run(rig, "flows actions delete greet --yes", "editor")).Text);
        var refused = await Run(rig, $"flows actions create --definition '{GreetJson}'", "reader");
        Assert.True(refused.Status == 403 || refused.ExitCode != 0, refused.Text);
        var bad = await Run(rig, """flows actions create --definition '{"name":"Bad Name"}'""", "editor");
        Assert.Equal(1, bad.ExitCode);
        Assert.Contains("nothing was saved", bad.Text);
    }

    // ------------------------------------------------------------------ the MCP tools

    private static async Task<JsonNode> Call(ActionsRig rig, string name, object args, string who)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, Mcp.Path) { Content = new StringContent(Mcp.Request("tools/call", new { name, arguments = args }), Encoding.UTF8, "application/json") };
        request.Headers.Add("X-Test-User", Who(who));
        var response = await rig.Host.Client.SendAsync(request);
        var root = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        return root["result"] ?? new JsonObject { ["isError"] = true, ["structuredContent"] = new JsonObject { ["error"] = root["error"]?["message"]?.DeepClone() } };
    }

    [Fact]
    public async Task McpTools_ListGetSaveCreateThenReplaceTestAndDelete_CallTheServiceWithTheCallerPermissions()
    {
        await using var rig = await ActionsRig.StartAsync(qdConfigure: c => c.AddMcp());
        var first = await Call(rig, "flows_action_save", new { definition = Greet() }, "root");
        Assert.Equal(("greet", 1), (first["structuredContent"]!["name"]!.GetValue<string>(), first["structuredContent"]!["revision"]!.GetValue<int>()));
        var second = await Call(rig, "flows_action_save", new { yaml = "name: greet\ntitle: Two\npermissions: [commands:execute]\nrun:\n  type: command\n  commands: [\"echo two\"]\n" }, "root");
        Assert.Equal(("Two", 2), (second["structuredContent"]!["title"]!.GetValue<string>(), second["structuredContent"]!["revision"]!.GetValue<int>()));
        Assert.Equal(1, (await Call(rig, "flows_actions_list", new { }, "reader"))["structuredContent"]!["total"]!.GetValue<int>());
        Assert.Equal("ui", (await Call(rig, "flows_action_get", new { name = "greet" }, "reader"))["structuredContent"]!["origin"]!.GetValue<string>());
        Assert.Equal("completed", (await Call(rig, "flows_action_test", new { name = "greet" }, "runner"))["structuredContent"]!["status"]!.GetValue<string>());
        Assert.True((await Call(rig, "flows_action_save", new { definition = Greet() }, "reader"))["isError"]!.GetValue<bool>());
        Assert.True((await Call(rig, "flows_action_save", new { definition = new { name = "Bad Name" } }, "root"))["isError"]!.GetValue<bool>());
        Assert.Equal("greet", (await Call(rig, "flows_action_delete", new { name = "greet" }, "root"))["structuredContent"]!["deleted"]!.GetValue<string>());
        Assert.True((await Call(rig, "flows_action_get", new { name = "greet" }, "reader"))["isError"]!.GetValue<bool>());
    }
}
