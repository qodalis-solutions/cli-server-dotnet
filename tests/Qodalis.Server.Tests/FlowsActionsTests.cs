using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Actions;
using Qodalis.Server.Expressions;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Flows;
using Microsoft.EntityFrameworkCore;
using Qodalis.Server.Plugin.Flows.EfCore;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

/// <summary>What the "desk" of the custom action tests got: one request.</summary>
internal sealed record DeskRequest(string Method, string Path, Dictionary<string, string> Headers, string Body);

/// <summary>The HTTP server of the custom action tests, as a handler: records what it gets, answers the configured status and body.</summary>
internal sealed class DeskHandler : HttpMessageHandler
{
    public List<DeskRequest> Requests { get; } = [];
    public int Status { get; set; } = 200;
    public JsonNode? Body { get; set; } = JsonNode.Parse("""{"id":"T-1"}""");

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, values) in request.Headers) headers[name] = string.Join(", ", values);
        var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (Requests) Requests.Add(new DeskRequest(request.Method.Method, request.RequestUri!.PathAndQuery, headers, body));
        return new HttpResponseMessage((HttpStatusCode)Status) { Content = new StringContent(Body?.ToJsonString() ?? "null", Encoding.UTF8, "application/json") };
    }
}

/// <summary>A server with the flows plugin, a command executor and an HTTP desk, for the custom action tests (port of Node's <c>flows-actions-helpers</c>).</summary>
internal sealed class ActionsRig : IAsyncDisposable
{
    public const string Secret = "desk-token-4711";

    public required FlowsApiHost Host { get; init; }
    public required DeskHandler Desk { get; init; }
    public required List<string> Ran { get; init; }

    public FlowsService Service => Host.Service<FlowsService>();
    public FlowActionsService Actions => Host.Service<FlowActionsService>();
    public FlowStepRegistry Registry => Host.Service<FlowStepRegistry>();
    public IFlowsStore Store => Host.Service<IFlowsStore>();

    public static async Task<ActionsRig> StartAsync(Action<QdFlowsBuilder>? configure = null, Action<QdBuilder>? qdConfigure = null)
    {
        var ran = new List<string>();
        var desk = new DeskHandler();
        var host = await FlowsApiHost.StartAsync(f =>
        {
            f.SetHttpAction(new HttpActionDeps { Handler = desk });
            f.SetSecrets(new Dictionary<string, string> { ["desk"] = Secret });
            f.SetActionRefresh(TimeSpan.Zero);
            configure?.Invoke(f);
        }, qd =>
        {
            qd.AddProcessor(new PluginTestProcessor("echo", (c, _) => { lock (ran) ran.Add($"echo {c.Value}"); return Task.FromResult(c.Value ?? ""); }) { AcceptsRawInput = true });
            qd.AddProcessor(new PluginTestProcessor("boom", (_, _) => throw new InvalidOperationException("it broke")));
            qdConfigure?.Invoke(qd);
        });
        return new ActionsRig { Host = host, Desk = desk, Ran = ran };
    }

    public ValueTask DisposeAsync() => Host.DisposeAsync();

    public Task<FlowActionView> MakeAsync(JsonNode definition) => Actions.CreateAsync(FlowsService.SystemCaller, new FlowActionRequest { Definition = definition.DeepClone() });

    public async Task<FlowView> PublishAsync(string name, JsonObject definition)
    {
        var flow = await Service.CreateAsync(FlowsService.SystemCaller, new FlowCreateRequest { Name = JsonValue.Create(name), Definition = definition });
        await Service.PublishAsync(FlowsService.SystemCaller, flow.Id);
        return flow;
    }

    public async Task<FlowRunView> RunAsync(string name, JsonNode? input = null)
    {
        var runId = await Service.StartRunAsync(name, new FlowRunRequest { Input = input ?? new JsonObject() });
        return await Service.WaitForRunAsync(FlowsService.SystemCaller, runId, new FlowWaitOptions { Timeout = TimeSpan.FromSeconds(15), Poll = TimeSpan.FromMilliseconds(20) });
    }

    /// <summary>trigger, a step (type, config, policy), then end, with an optional error branch.</summary>
    public static JsonObject FlowWith(string type, string config, string[]? permissions = null, bool onError = false)
    {
        var nodes = new JsonArray(
            new JsonObject { ["id"] = "trigger", ["type"] = "trigger.manual", ["config"] = new JsonObject() },
            new JsonObject { ["id"] = "act", ["type"] = type, ["config"] = JsonNode.Parse(config), ["policy"] = onError ? new JsonObject { ["onError"] = "branch" } : null },
            new JsonObject { ["id"] = "done", ["type"] = "control.end", ["config"] = new JsonObject { ["output"] = new JsonObject { ["out"] = "{{ steps.act.output }}" } } });
        if (!onError) ((JsonObject)nodes[1]!).Remove("policy");
        var edges = new JsonArray(
            new JsonObject { ["id"] = "e1", ["from"] = "trigger", ["to"] = "act", ["port"] = "out" },
            new JsonObject { ["id"] = "e2", ["from"] = "act", ["to"] = "done", ["port"] = "out" });
        if (onError)
        {
            nodes.Add(new JsonObject { ["id"] = "failed", ["type"] = "control.end", ["config"] = new JsonObject { ["output"] = new JsonObject { ["error"] = "{{ steps.act.error.code }}", ["body"] = "{{ steps.act.output.body }}" } } });
            edges.Add(new JsonObject { ["id"] = "e3", ["from"] = "act", ["to"] = "failed", ["port"] = "error" });
        }
        var definition = new JsonObject { ["schema"] = 1, ["nodes"] = nodes, ["edges"] = edges };
        if (permissions != null) definition["permissions"] = new JsonArray([.. permissions.Select(p => (JsonNode?)JsonValue.Create(p))]);
        return definition;
    }

    public static JsonNode J(string json) => JsonNode.Parse(json)!;

    public static JsonObject Greet() => (JsonObject)J("""
        {"name":"greet","title":"Greet","permissions":["commands:execute"],"inputs":[{"name":"name","type":"string","required":true,"default":"world"}],"run":{"type":"command","commands":["echo Hello, {{ input.name }}"]}}
        """);

    public static JsonObject Ticket(string title = "Create a ticket") => (JsonObject)J($$$"""
        {"name":"create_ticket","title":"{{{title}}}","group":"Help desk","permissions":["http:request"],
         "inputs":[{"name":"subject","title":"Subject","type":"string","required":true},{"name":"priority","type":"select","options":["low","normal","high"],"default":"normal"}],
         "run":{"type":"http","method":"POST","url":"https://desk.example.com/api/tickets","headers":{"Authorization":"Bearer {{ secrets.desk }}"},"body":{"subject":"{{ input.subject }}","priority":"{{ input.priority }}"}},
         "output":"result.body.id"}
        """);
}

/// <summary>Custom actions (contract section 7a), port of Node's <c>flows-actions.test.ts</c>: a stored definition becomes the step <c>custom.&lt;name&gt;</c>, end to end through the engine.</summary>
public sealed class FlowsActionsTests
{
    private static readonly string[] Commands = ["commands:execute"];
    private static readonly string[] HttpRequest = ["http:request"];
    private static readonly string[] FlowsRun = ["flows:run"];

    private static JsonNode J(string json) => ActionsRig.J(json);

    private static JsonObject Greet() => ActionsRig.Greet();

    private static JsonObject Flow(string type, string config, string[]? permissions = null, bool onError = false) => ActionsRig.FlowWith(type, config, permissions, onError);

    private static bool Same(string expected, JsonNode? actual) => FlowExpression.DeepEqual(JsonNode.Parse(expected), actual);

    // ------------------------------------------------------------------ the catalog

    [Fact]
    public async Task CreatingOneAddsItToStepsAndSchemaWithItsSettingsAndANewETag_DeletingRemovesItAgain()
    {
        await using var rig = await ActionsRig.StartAsync();
        var steps0 = await rig.Host.Get("/steps");
        var schema0 = await rig.Host.Get("/schema");
        await rig.MakeAsync(ActionsRig.Ticket());
        var steps = await rig.Host.Get("/steps");
        Assert.NotEqual(steps0.Headers.ETag, steps.Headers.ETag);
        var entry = steps.Body!.AsArray().Single(s => s!["type"]!.GetValue<string>() == "custom.create_ticket")!;
        Assert.Equal(("Create a ticket", "Help desk", true, "custom"), (entry["title"]!.GetValue<string>(), entry["group"]!.GetValue<string>(), entry["available"]!.GetValue<bool>(), entry["plugin"]!.GetValue<string>()));
        Assert.True(Same("""["out"]""", entry["ports"]));
        Assert.True(Same("""["http:request"]""", entry["requiredPermissions"]));
        Assert.True(Same("""
            {"type":"object","required":["subject"],"properties":{"subject":{"type":"string","title":"Subject"},"priority":{"type":"string","enum":["low","normal","high"],"default":"normal","title":"priority"}}}
            """, entry["configSchema"]));
        var schema = await rig.Host.Get("/schema");
        Assert.NotEqual(schema0.Headers.ETag, schema.Headers.ETag);
        Assert.Contains("custom.create_ticket", schema.Body!.ToJsonString());
        await rig.Actions.RemoveAsync(FlowsService.SystemCaller, "create_ticket");
        Assert.DoesNotContain((await rig.Host.Get("/steps")).Body!.AsArray(), s => s!["type"]!.GetValue<string>() == "custom.create_ticket");
    }

    [Fact]
    public async Task DefaultsToTheGroupCustomAnIconAndTheNameAsTitle()
    {
        await using var rig = await ActionsRig.StartAsync();
        await rig.MakeAsync(J("""{"name":"plain","run":{"type":"command","commands":["echo x"]}}"""));
        var entry = rig.Registry.Catalog().Single(s => s.Type == "custom.plain");
        Assert.Equal(("plain", "Custom", true), (entry.Title, entry.Group, entry.Available));
        Assert.False(string.IsNullOrEmpty(entry.Icon));
    }

    // ------------------------------------------------------------------ running

    [Fact]
    public async Task ACommandActionRunsThroughTheRealExecutorAsTheFlowAndAnswersExitCodeOutputsText()
    {
        await using var rig = await ActionsRig.StartAsync();
        await rig.MakeAsync(Greet());
        await rig.PublishAsync("say-hi", Flow("custom.greet", """{"name":"Ana"}""", Commands));
        var done = await rig.RunAsync("say-hi");
        Assert.Equal("completed", done.Status);
        Assert.Equal(["echo Hello, Ana"], rig.Ran);
        var output = done.Output!["out"]!;
        Assert.Equal((0, "Hello, Ana"), (output["exitCode"]!.GetValue<int>(), output["text"]!.GetValue<string>()));
        Assert.IsType<JsonArray>(output["outputs"]);
    }

    [Fact]
    public async Task ACommandThatFailsIsCommandFailedWithTheOutputKept_ACommandTheFlowMayNotRunIsPermissionDenied()
    {
        await using var rig = await ActionsRig.StartAsync();
        await rig.MakeAsync(J("""{"name":"broken","permissions":["commands:execute"],"run":{"type":"command","commands":["boom"]}}"""));
        await rig.PublishAsync("fails", Flow("custom.broken", "{}", Commands));
        var failed = await rig.RunAsync("fails");
        Assert.Equal("failed", failed.Status);
        Assert.Equal(("command_failed", "act"), (failed.Error!["code"]!.GetValue<string>(), failed.Error["nodeId"]!.GetValue<string>()));
        await rig.MakeAsync(Greet());
        await rig.PublishAsync("no-perm2", Flow("custom.greet", """{"name":"x"}"""));
        var denied = await rig.RunAsync("no-perm2");
        Assert.Equal("failed", denied.Status);
        Assert.Equal("permission_denied", denied.Error!["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task AnHttpActionRendersItsTemplatesSendsTheSecretAnswersByTheOutputExpression_AndTheSecretNeverReachesTheStoredRun()
    {
        await using var rig = await ActionsRig.StartAsync();
        await rig.MakeAsync(ActionsRig.Ticket());
        await rig.PublishAsync("open-ticket", Flow("custom.create_ticket", """{"subject":"Printer on fire"}""", HttpRequest));
        var done = await rig.RunAsync("open-ticket");
        Assert.Equal("completed", done.Status);
        Assert.True(Same("""{"out":"T-1"}""", done.Output));
        var request = Assert.Single(rig.Desk.Requests);
        Assert.Equal(("POST", "/api/tickets"), (request.Method, request.Path));
        Assert.Equal($"Bearer {ActionsRig.Secret}", request.Headers["Authorization"]);
        Assert.True(Same("""{"subject":"Printer on fire","priority":"normal"}""", JsonNode.Parse(request.Body)));
        var steps = await rig.Store.ListStepsAsync(done.Id, new FlowPageRequest(1, 50));
        var stored = System.Text.Json.JsonSerializer.Serialize(await rig.Store.GetRunAsync(done.Id)) + System.Text.Json.JsonSerializer.Serialize(steps.Items);
        Assert.DoesNotContain(ActionsRig.Secret, stored);
    }

    [Fact]
    public async Task TheOutputCanBeATemplateObject_AndTheDefaultOutputIsTheWholeResult()
    {
        await using var rig = await ActionsRig.StartAsync();
        var obj = ActionsRig.Ticket();
        obj["name"] = "ticket_obj";
        obj["output"] = J("""{"ticket":"{{ result.body.id }}","status":"{{ result.status }}","subject":"{{ input.subject }}"}""");
        var all = ActionsRig.Ticket();
        all["name"] = "ticket_all";
        all.Remove("output");
        await rig.MakeAsync(obj);
        await rig.MakeAsync(all);
        await rig.PublishAsync("obj", Flow("custom.ticket_obj", """{"subject":"S"}""", HttpRequest));
        await rig.PublishAsync("all", Flow("custom.ticket_all", """{"subject":"S"}""", HttpRequest));
        Assert.True(Same("""{"out":{"ticket":"T-1","status":200,"subject":"S"}}""", (await rig.RunAsync("obj")).Output));
        var whole = (await rig.RunAsync("all")).Output!["out"]!;
        Assert.Equal(200, whole["status"]!.GetValue<int>());
        Assert.Equal("T-1", whole["body"]!["id"]!.GetValue<string>());
    }

    [Fact]
    public async Task AnHttpActionFailsWithPermissionDeniedWhenTheFlowLacksHttpRequest_AlsoAtPublishTheFlowMustListIt()
    {
        await using var rig = await ActionsRig.StartAsync();
        await rig.MakeAsync(ActionsRig.Ticket());
        var flow = await rig.Service.CreateAsync(FlowsService.SystemCaller, new FlowCreateRequest { Name = JsonValue.Create("no-http"), Definition = Flow("custom.create_ticket", """{"subject":"S"}""") });
        var refused = await Assert.ThrowsAsync<FlowsException>(() => rig.Service.PublishAsync(FlowsService.SystemCaller, flow.Id));
        Assert.Equal("invalid_definition", refused.Code);
        Assert.Contains(refused.Details!["issues"]!.AsArray(), i => i!["code"]!.GetValue<string>().Contains("permission"));
    }

    [Fact]
    public async Task AnHttpStatusFailureTakesTheErrorBranchAndItsAnswerIsReadableThere()
    {
        await using var rig = await ActionsRig.StartAsync();
        rig.Desk.Status = 503;
        rig.Desk.Body = J("""{"message":"desk is down"}""");
        await rig.MakeAsync(ActionsRig.Ticket());
        await rig.PublishAsync("branch", Flow("custom.create_ticket", """{"subject":"S"}""", HttpRequest, onError: true));
        var done = await rig.RunAsync("branch");
        Assert.Equal("completed", done.Status);
        Assert.True(Same("""{"error":"http_status","body":{"message":"desk is down"}}""", done.Output));
    }

    [Fact]
    public async Task AFlowActionStartsTheNamedFlowWithItsInput_WaitTrueEndsWithItsResult_WaitFalseAnswersAtOnce()
    {
        await using var rig = await ActionsRig.StartAsync();
        await rig.PublishAsync("inner", (JsonObject)J("""
            {"schema":1,"nodes":[{"id":"trigger","type":"trigger.manual","config":{}},{"id":"done","type":"control.end","config":{"output":{"echo":"{{ trigger.input.word }}"}}}],"edges":[{"id":"e1","from":"trigger","to":"done","port":"out"}]}
            """));
        await rig.MakeAsync(J("""{"name":"call_inner","permissions":["flows:run"],"inputs":[{"name":"word","type":"string"}],"run":{"type":"flow","flow":"inner","input":{"word":"{{ input.word }}"}}}"""));
        await rig.MakeAsync(J("""{"name":"fire_inner","permissions":["flows:run"],"inputs":[{"name":"word","type":"string"}],"run":{"type":"flow","flow":"inner","input":{"word":"{{ input.word }}"},"wait":false}}"""));
        await rig.PublishAsync("outer-wait", Flow("custom.call_inner", """{"word":"hi"}""", FlowsRun));
        await rig.PublishAsync("outer-fire", Flow("custom.fire_inner", """{"word":"hi"}""", FlowsRun));
        var waited = await rig.RunAsync("outer-wait");
        Assert.Equal("completed", waited.Status);
        Assert.Equal("completed", waited.Output!["out"]!["status"]!.GetValue<string>());
        Assert.Equal("hi", waited.Output["out"]!["output"]!["echo"]!.GetValue<string>());
        var fired = await rig.RunAsync("outer-fire");
        Assert.Equal("started", fired.Output!["out"]!["status"]!.GetValue<string>());
        // A failing inner flow fails the step with its status
        await rig.PublishAsync("inner-bad", (JsonObject)J("""
            {"schema":1,"nodes":[{"id":"trigger","type":"trigger.manual","config":{}},{"id":"x","type":"control.fail","config":{"message":"nope"}}],"edges":[{"id":"e1","from":"trigger","to":"x","port":"out"}]}
            """));
        await rig.MakeAsync(J("""{"name":"call_bad","permissions":["flows:run"],"run":{"type":"flow","flow":"inner-bad"}}"""));
        await rig.PublishAsync("outer-bad", Flow("custom.call_bad", "{}", FlowsRun));
        var failed = await rig.RunAsync("outer-bad");
        Assert.Equal("failed", failed.Status);
        Assert.Equal("step_error", failed.Error!["code"]!.GetValue<string>());
        Assert.Contains("the flow inner-bad failed: nope", failed.Error["message"]!.GetValue<string>());
    }

    // ------------------------------------------------------------------ inputs

    [Fact]
    public async Task RequiredInputsAreEnforcedAtPublishAndAtRun_DefaultsFillTheRest()
    {
        await using var rig = await ActionsRig.StartAsync();
        await rig.MakeAsync(ActionsRig.Ticket());
        var flow = await rig.Service.CreateAsync(FlowsService.SystemCaller, new FlowCreateRequest { Name = JsonValue.Create("missing"), Definition = Flow("custom.create_ticket", "{}", HttpRequest) });
        var missing = await Assert.ThrowsAsync<FlowsException>(() => rig.Service.PublishAsync(FlowsService.SystemCaller, flow.Id));
        Assert.Contains(missing.Details!["issues"]!.AsArray(), i => i!["code"]!.GetValue<string>() == "missing_field" && i["nodeId"]!.GetValue<string>() == "act" && i["field"]!.GetValue<string>() == "subject");
        var bad = await rig.Service.CreateAsync(FlowsService.SystemCaller, new FlowCreateRequest { Name = JsonValue.Create("bad-select"), Definition = Flow("custom.create_ticket", """{"subject":"S","priority":"urgent"}""", HttpRequest) });
        Assert.Equal("invalid_definition", (await Assert.ThrowsAsync<FlowsException>(() => rig.Service.PublishAsync(FlowsService.SystemCaller, bad.Id))).Code);
        // at run: a template that renders to nothing is a missing required input
        await rig.PublishAsync("templated", Flow("custom.create_ticket", """{"subject":"{{ trigger.input.subject }}"}""", HttpRequest));
        var empty = await rig.RunAsync("templated");
        Assert.Equal("failed", empty.Status);
        Assert.Equal("config_error", empty.Error!["code"]!.GetValue<string>());
        var filled = await rig.RunAsync("templated", J("""{"subject":"From input"}"""));
        Assert.Equal("completed", filled.Status);
        Assert.True(Same("""{"subject":"From input","priority":"normal"}""", JsonNode.Parse(rig.Desk.Requests[^1].Body)));
    }

    [Fact]
    public async Task NumberBooleanJsonAndTextInputsKeepTheirTypesInTheTemplates()
    {
        await using var rig = await ActionsRig.StartAsync();
        await rig.MakeAsync(J("""
            {"name":"typed","permissions":["http:request"],"inputs":[{"name":"count","type":"number","default":3},{"name":"flag","type":"boolean","default":false},{"name":"data","type":"json"},{"name":"note","type":"text"}],
             "run":{"type":"http","method":"POST","url":"https://desk.example.com/typed","body":{"count":"{{ input.count }}","flag":"{{ input.flag }}","data":"{{ input.data }}","note":"{{ input.note }}"}}}
            """));
        await rig.PublishAsync("typed-flow", Flow("custom.typed", """{"flag":true,"data":{"a":[1,2]},"note":"line1\nline2"}""", HttpRequest));
        Assert.Equal("completed", (await rig.RunAsync("typed-flow")).Status);
        Assert.True(Same("""{"count":3,"flag":true,"data":{"a":[1,2]},"note":"line1\nline2"}""", JsonNode.Parse(rig.Desk.Requests[0].Body)));
    }

    // ------------------------------------------------------------------ changing and deleting

    [Fact]
    public async Task AnUpdateChangesTheBehaviourOfTheNextRunWithoutRepublishingTheFlow()
    {
        await using var rig = await ActionsRig.StartAsync();
        var created = await rig.MakeAsync(Greet());
        await rig.PublishAsync("greeter", Flow("custom.greet", """{"name":"Ana"}""", Commands));
        Assert.Equal("Hello, Ana", (await rig.RunAsync("greeter")).Output!["out"]!["text"]!.GetValue<string>());
        var changed = Greet();
        changed["run"] = J("""{"type":"command","commands":["echo Goodbye, {{ input.name }}"]}""");
        var updated = await rig.Actions.UpdateAsync(FlowsService.SystemCaller, "greet", new FlowActionRequest { Definition = changed, ExpectedRevision = JsonValue.Create(created.Revision) });
        Assert.Equal(2, updated.Revision);
        Assert.Equal("Goodbye, Ana", (await rig.RunAsync("greeter")).Output!["out"]!["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task AStaleRevisionAnswersConflictWithTheCurrentOneAndChangesNothing()
    {
        await using var rig = await ActionsRig.StartAsync();
        await rig.MakeAsync(Greet());
        JsonNode Titled(string title) { var d = Greet(); d["title"] = title; return d; }
        await rig.Actions.UpdateAsync(FlowsService.SystemCaller, "greet", new FlowActionRequest { Definition = Titled("Two"), ExpectedRevision = JsonValue.Create(1) });
        var stale = await Assert.ThrowsAsync<FlowsException>(() => rig.Actions.UpdateAsync(FlowsService.SystemCaller, "greet", new FlowActionRequest { Definition = Titled("Three"), ExpectedRevision = JsonValue.Create(1) }));
        Assert.Equal((409, "conflict", 2), (stale.Status, stale.Code, stale.Details!["revision"]!.GetValue<int>()));
        Assert.Equal("Two", (await rig.Actions.GetAsync(FlowsService.SystemCaller, "greet")).Title);
        var renamed = Greet();
        renamed["name"] = "renamed";
        var rename = await Assert.ThrowsAsync<FlowsException>(() => rig.Actions.UpdateAsync(FlowsService.SystemCaller, "greet", new FlowActionRequest { Definition = renamed, ExpectedRevision = JsonValue.Create(2) }));
        Assert.Equal(("invalid_field", "name"), (rename.Code, rename.Field));
    }

    [Fact]
    public async Task DeletingAnActionAFlowUsesAnswers409InUseWithTheFlows_ForceDeletesIt_PublishingAnswersUnknownTypeAndARunFailsWithStepUnavailable()
    {
        await using var rig = await ActionsRig.StartAsync();
        await rig.MakeAsync(Greet());
        await rig.PublishAsync("uses-greet", Flow("custom.greet", """{"name":"x"}""", Commands));
        var draftOnly = await rig.Service.CreateAsync(FlowsService.SystemCaller, new FlowCreateRequest { Name = JsonValue.Create("draft-uses"), Definition = Flow("custom.greet", """{"name":"y"}""", Commands) });
        var inUse = await Assert.ThrowsAsync<FlowsException>(() => rig.Actions.RemoveAsync(FlowsService.SystemCaller, "greet"));
        Assert.Equal((409, "in_use"), (inUse.Status, inUse.Code));
        Assert.True(Same("""["draft-uses","uses-greet"]""", inUse.Details!["flows"]));
        await rig.Actions.RemoveAsync(FlowsService.SystemCaller, "greet", force: true);
        var refused = await Assert.ThrowsAsync<FlowsException>(() => rig.Service.PublishAsync(FlowsService.SystemCaller, draftOnly.Id));
        Assert.Contains(refused.Details!["issues"]!.AsArray(), i => i!["code"]!.GetValue<string>() == "unknown_type");
        var failed = await rig.RunAsync("uses-greet");
        Assert.Equal("failed", failed.Status);
        Assert.Equal(("step_unavailable", "act"), (failed.Error!["code"]!.GetValue<string>(), failed.Error["nodeId"]!.GetValue<string>()));
        // an action nobody uses is simply deleted
        await rig.MakeAsync(J("""{"name":"unused","run":{"type":"command","commands":["echo x"]}}"""));
        await rig.Actions.RemoveAsync(FlowsService.SystemCaller, "unused");
        Assert.Equal(404, (await Assert.ThrowsAsync<FlowsException>(() => rig.Actions.GetAsync(FlowsService.SystemCaller, "unused"))).Status);
    }

    // ------------------------------------------------------------------ code actions

    [Fact]
    public async Task AddAction_OriginCodeListedAndUsable_ReadOnly409CodeAction_ANameStoredActionsCannotTake()
    {
        await using var rig = await ActionsRig.StartAsync(b => b.AddAction(Greet()));
        var view = await rig.Actions.GetAsync(FlowsService.SystemCaller, "greet");
        Assert.Equal(("code:greet", "code", "custom.greet", 1), (view.Id, view.Origin, view.Type, view.Revision));
        Assert.Equal([("greet", "code")], (await rig.Actions.ListAsync(FlowsService.SystemCaller)).Items.Select(a => (a.Name, a.Origin)));
        var request = new FlowActionRequest { Definition = Greet(), ExpectedRevision = JsonValue.Create(1) };
        Assert.Equal((409, "code_action"), Pair(await Assert.ThrowsAsync<FlowsException>(() => rig.Actions.UpdateAsync(FlowsService.SystemCaller, "greet", request))));
        Assert.Equal((409, "code_action"), Pair(await Assert.ThrowsAsync<FlowsException>(() => rig.Actions.RemoveAsync(FlowsService.SystemCaller, "greet"))));
        Assert.Equal((409, "name_taken"), Pair(await Assert.ThrowsAsync<FlowsException>(() => rig.Actions.CreateAsync(FlowsService.SystemCaller, new FlowActionRequest { Definition = Greet() }))));
        await rig.PublishAsync("code-greet", Flow("custom.greet", """{"name":"Code"}""", Commands));
        Assert.Equal("Hello, Code", (await rig.RunAsync("code-greet")).Output!["out"]!["text"]!.GetValue<string>());
    }

    private static (int, string) Pair(FlowsException ex) => (ex.Status, ex.Code);

    [Fact]
    public void AWrongCodeActionFailsTheBuildWithItsFirstProblem()
    {
        var ex = Assert.Throws<ArgumentException>(() => new QdFlowsBuilder().UseMemory().AddAction(J("""{"name":"Bad Name","run":{"type":"command","commands":["echo"]}}""")));
        Assert.Matches("the action Bad Name is not valid: name:", ex.Message);
    }

    // ------------------------------------------------------------------ validation

    private static List<FlowIssue> Issues(string definition) => FlowActionModel.Validate(JsonNode.Parse(definition));

    private static string[] Fields(string definition) => [.. Issues(definition).Select(i => i.Field ?? "")];

    private const string Ok = "\"name\":\"a\",\"run\":{\"type\":\"command\",\"commands\":[\"echo\"]}";

    [Fact]
    public void Validation_NamesInputsUniqueNamesTypesSelectOptionsDefaultsAtMost30AndTheKindFields()
    {
        Assert.Empty(Issues("{" + Ok + "}"));
        Assert.Equal(["name"], Fields("""{"name":"Has-Dash","run":{"type":"command","commands":["echo"]}}"""));
        Assert.Equal(["inputs.1.name"], Fields("""{"name":"a","inputs":[{"name":"a","type":"string"},{"name":"a","type":"number"}],"run":{"type":"command","commands":["echo"]}}"""));
        Assert.Equal("inputs.0.name", Fields("""{"name":"a","inputs":[{"name":"Bad","type":"string"}],"run":{"type":"command","commands":["echo"]}}""")[0]);
        Assert.Equal("inputs.0.type", Fields("""{"name":"a","inputs":[{"name":"x","type":"colour"}],"run":{"type":"command","commands":["echo"]}}""")[0]);
        var select = Issues("""{"name":"a","inputs":[{"name":"x","type":"select"}],"run":{"type":"command","commands":["echo"]}}""")[0];
        Assert.Equal(("missing_field", "inputs.0.options"), (select.Code, select.Field));
        Assert.Equal("inputs.0.default", Fields("""{"name":"a","inputs":[{"name":"x","type":"select","options":["a"],"default":"b"}],"run":{"type":"command","commands":["echo"]}}""")[0]);
        Assert.Equal("inputs.0.default", Fields("""{"name":"a","inputs":[{"name":"x","type":"number","default":"one"}],"run":{"type":"command","commands":["echo"]}}""")[0]);
        var many = string.Join(",", Enumerable.Range(0, 31).Select(i => $$$"""{"name":"i{{{i}}}","type":"string"}"""));
        Assert.Equal("inputs", Fields($$$"""{"name":"a","inputs":[{{{many}}}],"run":{"type":"command","commands":["echo"]}}""")[0]);
        var noRun = Issues("""{"name":"a"}""")[0];
        Assert.Equal(("missing_field", "run"), (noRun.Code, noRun.Field));
        Assert.Equal("run.commands", Fields("""{"name":"a","run":{"type":"command","commands":[]}}""")[0]);
        Assert.Equal("run.url", Fields("""{"name":"a","run":{"type":"http"}}""")[0]);
        Assert.Equal("run.method", Fields("""{"name":"a","run":{"type":"http","url":"https://x.test","method":"FETCH"}}""")[0]);
        Assert.Equal("run.flow", Fields("""{"name":"a","run":{"type":"flow"}}""")[0]);
        Assert.Equal("run.type", Fields("""{"name":"a","run":{"type":"ssh"}}""")[0]);
    }

    [Fact]
    public void Validation_EveryTemplateAndTheOutputAreParsed_UnknownRootsAreIssues()
    {
        Assert.Empty(Issues("""{"name":"a","run":{"type":"command","commands":["echo {{ input.name }} {{ secrets.k }} {{ run.id }} {{ flow.name }}"]}}"""));
        var unclosed = Issues("""{"name":"a","run":{"type":"command","commands":["echo {{ "]}}""")[0];
        Assert.Equal(("invalid_expression", "run.commands.0"), (unclosed.Code, unclosed.Field));
        var vars = Issues("""{"name":"a","run":{"type":"command","commands":["echo {{ vars.x }}"]}}""")[0];
        Assert.Equal(("invalid_expression", "run.commands.0"), (vars.Code, vars.Field));
        Assert.Contains("vars is not available", vars.Message);
        Assert.Equal("invalid_expression", Issues("""{"name":"a","run":{"type":"command","commands":["echo {{ trigger.input }}"]}}""")[0].Code);
        Assert.Empty(Issues("""{"name":"a","run":{"type":"command","commands":["echo"]},"output":"result.text"}"""));
        var bad = Issues("""{"name":"a","run":{"type":"command","commands":["echo"]},"output":"result.x +"}""")[0];
        Assert.Equal(("invalid_expression", "output"), (bad.Code, bad.Field));
        var secrets = Issues("""{"name":"a","run":{"type":"command","commands":["echo"]},"output":"secrets.k"}""")[0];
        Assert.Equal(("invalid_expression", "output"), (secrets.Code, secrets.Field));
        Assert.Contains("secrets is not available", secrets.Message);
        Assert.Empty(Issues("""{"name":"a","run":{"type":"command","commands":["echo"]},"output":{"a":"{{ input.x }} {{ result.y }}"}}"""));
        Assert.Equal("output.a", Fields("""{"name":"a","run":{"type":"command","commands":["echo"]},"output":{"a":"{{ run.id }}"}}""")[0]);
    }

    // ------------------------------------------------------------------ YAML

    [Fact]
    public async Task AFlowReadsAndWritesACustomActionLikeAPluginStep_TypeCustomNameWithItsSettingsUnderWith()
    {
        await using var rig = await ActionsRig.StartAsync();
        await rig.MakeAsync(Greet());
        const string yaml = "name: yaml-greet\npermissions: [commands:execute]\ntrigger:\n  type: manual\nsteps:\n  - id: hi\n    type: custom.greet\n    with:\n      name: Ana\n";
        var checkedYaml = await rig.Service.YamlCheckAsync(FlowsService.SystemCaller, JsonValue.Create(yaml));
        Assert.Empty(checkedYaml.Errors);
        var node = ((JsonArray)checkedYaml.Flows[0].Definition["nodes"]!).OfType<JsonObject>().Single(n => (string?)n["id"] == "hi");
        Assert.Equal("custom.greet", (string?)node["type"]);
        Assert.Equal("Ana", (string?)node["config"]!["name"]);
        var imported = await rig.Service.ImportYamlAsync(FlowsService.SystemCaller, JsonValue.Create(yaml));
        Assert.Equal("yaml-greet", imported.Flows[0].Name);
        var exported = await rig.Service.ToYamlAsync(FlowsService.SystemCaller, new FlowYamlExportRequest { Ids = new JsonArray("yaml-greet") });
        Assert.Contains("type: custom.greet", exported.Yaml);
        Assert.Matches(@"with:\n\s+name: Ana", exported.Yaml);
        Assert.Empty((await rig.Service.YamlCheckAsync(FlowsService.SystemCaller, JsonValue.Create(exported.Yaml))).Errors);
        // an unknown setting is an error at its position, like any step
        var wrong = await rig.Service.YamlCheckAsync(FlowsService.SystemCaller, JsonValue.Create(yaml.Replace("name: Ana", "nam: Ana")));
        var error = Assert.Single(wrong.Errors);
        Assert.Equal(("invalid_field", 9, 7), (error.Code, error.Line, error.Column));
    }

    // ------------------------------------------------------------------ several instances on one database

    [Fact]
    public async Task TheRefreshFindsAnActionAnotherInstanceWroteAndItsDeletion_AndCostsOneStatementWhenNothingChanged()
    {
        var file = Path.Combine(Path.GetTempPath(), $"qd-flows-actions-{Guid.NewGuid():N}.db");
        var recorder = new SqlRecorder();
        var providers = new List<ServiceProvider>();
        IFlowsStore Open(SqlRecorder? rec = null)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddControllers().AddQd(qd => qd.AddFlowsEfCore(o => { o.UseSqlite($"Data Source={file}"); if (rec != null) o.AddInterceptors(rec); }));
            var provider = services.BuildServiceProvider();
            providers.Add(provider);
            return provider.GetRequiredService<IFlowsStore>();
        }
        FlowActionsService Service(IFlowsStore store, FlowStepRegistry registry) => new(new FlowActionsServiceOptions
        {
            Store = store, Registry = registry, EventBus = new QdEventBus(), Steps = new FlowActionStepDeps(),
        });
        try
        {
            var a = Service(Open(), new FlowStepRegistry());
            await a.StartAsync(TimeSpan.Zero);
            // The second instance starts once the schema exists
            var registryB = new FlowStepRegistry();
            var b = Service(Open(recorder), registryB);
            await b.StartAsync(TimeSpan.Zero);
            Assert.False(registryB.Has("custom.greet"));
            await a.CreateAsync(FlowsService.SystemCaller, new FlowActionRequest { Definition = Greet() });
            recorder.Reset();
            Assert.True(await b.RefreshAsync());
            Assert.True(registryB.IsAvailable("custom.greet"));
            Assert.Equal("Greet", registryB.Get("custom.greet")!.Title);
            // Unchanged: exactly one statement (the stamp)
            recorder.Reset();
            Assert.False(await b.RefreshAsync());
            var statement = Assert.Single(recorder.Statements);
            Assert.Matches(@"(?is)COUNT\(\*\).*MAX\(.*UpdatedAt.*\).*QdFlowActions", statement);
            // A change on A: updated on B's next refresh
            var changed = Greet();
            changed["title"] = "Greeter";
            await a.UpdateAsync(FlowsService.SystemCaller, "greet", new FlowActionRequest { Definition = changed, ExpectedRevision = JsonValue.Create(1) });
            Assert.True(await b.RefreshAsync());
            Assert.Equal("Greeter", registryB.Get("custom.greet")!.Title);
            // A deletion on A: gone from B's registry
            await a.RemoveAsync(FlowsService.SystemCaller, "greet");
            Assert.True(await b.RefreshAsync());
            Assert.False(registryB.Has("custom.greet"));
        }
        finally
        {
            foreach (var p in providers) await p.DisposeAsync();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            File.Delete(file);
        }
    }

    // ------------------------------------------------------------------ an event starts exactly one run

    [Fact]
    public async Task AfterTwoPluginsChangedEventsAndASourceReload_OneEventStartsOneRun()
    {
        await using var rig = await ActionsRig.StartAsync();
        var flow = await rig.PublishAsync("on-ping", (JsonObject)J("""
            {"schema":1,"nodes":[{"id":"trigger","type":"trigger.event","config":{"event":"once:ping"}},{"id":"done","type":"control.end","config":{}}],"edges":[{"id":"e1","from":"trigger","to":"done","port":"out"}]}
            """));
        await rig.Service.SetEnabledAsync(FlowsService.SystemCaller, flow.Id, true);
        var bus = rig.Host.Service<Qodalis.Server.Abstractions.Events.IQdEventBus>();
        var triggers = rig.Host.Service<FlowTriggers>();
        await WaitUntil(() => Task.FromResult(triggers.Index.Get(flow.Id) != null));
        await bus.PublishAsync("server:plugins-changed", new Dictionary<string, object?>());
        await bus.PublishAsync("server:plugins-changed", new Dictionary<string, object?>());
        foreach (var source in rig.Service.ListSources(FlowsService.SystemCaller))
            if (source.Reloadable) await rig.Service.ReloadSourceAsync(FlowsService.SystemCaller, source.Id);
        await Task.Delay(50);
        await bus.PublishAsync("once:ping", new Dictionary<string, object?> { ["n"] = 1 });
        await WaitUntil(async () => (await rig.Store.ListRunsAsync(new FlowRunQuery { Paging = new FlowPageRequest(1, 10) })).Total >= 1);
        await Task.Delay(150);
        Assert.Equal(1, (await rig.Store.ListRunsAsync(new FlowRunQuery { Paging = new FlowPageRequest(1, 10) })).Total);
    }

    private static async Task WaitUntil(Func<Task<bool>> condition, int timeoutMs = 10_000)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!await condition())
        {
            if (watch.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("the condition did not become true");
            await Task.Delay(10);
        }
    }
}
