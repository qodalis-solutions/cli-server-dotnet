using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Flows;

namespace Qodalis.Server.Tests;

/// <summary>The rules of contract section 22.1 (permissions and identity) that need no shared vector.</summary>
public sealed class FlowsRules221Tests
{
    private static string Who(string name, params string[] permissions) => FlowsApiHost.User(name, permissions);

    private static readonly string Ann = Who("ann", "flows:read", "flows:run");
    private static readonly string Bob = Who("bob", "flows:read", "flows:run");
    private static readonly string Editor = Who("ed", "flows:read", "flows:run", "flows:edit", "flows:publish");

    private static string Def(string extra = "") => """
        {"schema":1,"nodes":[{"id":"trigger","type":"trigger.manual","config":{}},{"id":"done","type":"control.end","config":{"output":{"ok":true}}}],
         "edges":[{"id":"e1","from":"trigger","to":"done","port":"out"}]@@}
        """.Replace("@@", extra);

    private static async Task<FlowsApiHost> StartAsync()
    {
        var h = await FlowsApiHost.StartAsync();
        h.Service<FlowsService>().ActorMatcher = (c, actors, _) => Task.FromResult(actors.Users?.Contains(c.UserId ?? "") == true);
        return h;
    }

    private static string Error(FlowsReply r) => r["error"]!.GetValue<string>();

    [Fact]
    public async Task RunningTheDraft_NeedsThePermissionsTheDraftDeclares_AsPublishingDoes()
    {
        await using var h = await StartAsync();
        var id = await h.MakeAsync("drafty", Def(""","permissions":["flows:admin"]"""));
        var refused = await h.Post($"/{id}/run", """{"version":"draft"}""", Editor);
        Assert.Equal((403, "permission_escalation"), (refused.Code, Error(refused)));
        // a caller who holds them all may run it
        Assert.Equal(202, (await h.Post($"/{id}/run", """{"version":"draft"}""")).Code);
    }

    [Fact]
    public async Task RunnersAreThoseOfTheLatestPublishedVersion_WhateverVersionIsRun()
    {
        await using var h = await StartAsync();
        var id = await h.MakeAsync("moving", Def(""","runners":{"users":["bob"]}"""), publish: true);
        Assert.Equal(200, (await h.Put($"/{id}", $$"""{"definition":{{Def(""","runners":{"users":["ann"]}""")}},"expectedRevision":1}""", Editor)).Code);
        Assert.Equal(200, (await h.Post($"/{id}/publish", null, Editor)).Code);
        // version 1 names bob, the latest (2) names ann: ann may run version 1, bob may not
        Assert.Equal(202, (await h.Post($"/{id}/run", """{"version":1}""", Ann)).Code);
        var refused = await h.Post($"/{id}/run", """{"version":1}""", Bob);
        Assert.Equal((403, "not_runner"), (refused.Code, Error(refused)));
    }

    [Fact]
    public async Task RetryChecksTheRunnersAsAManualStartDoes()
    {
        await using var h = await StartAsync();
        var failing = """
            {"schema":1,"nodes":[{"id":"trigger","type":"trigger.manual","config":{}},{"id":"boom","type":"control.fail","config":{"message":"no"}}],
             "edges":[{"id":"e1","from":"trigger","to":"boom","port":"out"}],"runners":{"users":["bob"]}}
            """;
        var id = await h.MakeAsync("failing", failing, publish: true);
        var run = await h.Post($"/{id}/run", "{}", Bob);
        Assert.Equal(202, run.Code);
        var runId = run["runId"]?.GetValue<string>() ?? run["id"]!.GetValue<string>();
        await h.FinishedAsync(runId);
        var refused = await h.Post($"/runs/{runId}/retry", null, Ann);
        Assert.Equal((403, "not_runner"), (refused.Code, Error(refused)));
        Assert.Equal(200, (await h.Post($"/runs/{runId}/retry", null, Bob)).Code);
    }

    [Fact]
    public async Task TestingAnActionOfKindFlow_ChecksTheTesterAgainstTheTargetsRunners_AsAManualStartWould()
    {
        await using var rig = await ActionsRig.StartAsync();
        await rig.PublishAsync("gated", (JsonObject)JsonNode.Parse("""
            {"schema":1,"nodes":[{"id":"trigger","type":"trigger.manual","config":{}},{"id":"done","type":"control.end","config":{}}],"edges":[{"id":"e1","from":"trigger","to":"done","port":"out"}],"runners":{"permission":"gated:run"}}
            """)!);
        await rig.MakeAsync(JsonNode.Parse("""{"name":"call_gated","run":{"type":"flow","flow":"gated"}}""")!);
        var runner = FlowsApiHost.User("runner", ["commands:execute", "flows:read", "flows:run"]);
        var refused = await rig.Host.SendAsync(HttpMethod.Post, "/actions/call_gated/test", runner, "{}");
        Assert.Equal((403, "not_runner"), (refused.Code, refused["error"]?.GetValue<string>()));
        var allowed = FlowsApiHost.User("runner2", ["commands:execute", "flows:read", "flows:run", "gated:run"]);
        Assert.Equal(200, (await rig.Host.SendAsync(HttpMethod.Post, "/actions/call_gated/test", allowed, "{}")).Code);
    }

    [Theory]
    [InlineData("PUT", "/api/v1/qd/jobs/definitions/nightly", "jobs:edit")]
    [InlineData("DELETE", "/api/v1/qd/jobs/definitions/nightly", "jobs:edit")]
    [InlineData("PUT", "/api/v1/qd/jobs/definitions/test", "jobs:edit")]
    [InlineData("DELETE", "/api/v1/qd/jobs/definitions/test", "jobs:edit")]
    [InlineData("GET", "/api/v1/qd/jobs/definitions/test", "jobs:read")]
    public void TheRouteGateReadsJobsEditForPutAndDeleteOfAJob_WhateverItsName(string method, string path, string permission)
    {
        var routes = new[] { new Qodalis.Server.Security.QdRoutePermission("/api/v1/qd/jobs/definitions", "jobs:read", "jobs:read") };
        Assert.Equal(permission, Qodalis.Server.Security.QdRoutePolicy.Resolve(method, path, routes).Permission);
    }

    [Fact]
    public async Task EventsPublish_RefusesATypeAPluginDeclares_SoNobodyForgesItsEvents_ButPublishesOneTheCatalogDoesNotKnow()
    {
        await using var host = await Qodalis.Server.Tests.Config.ConfigTestHost.StartAsync();
        using var recorder = new EventRecorder(host.Service<Qodalis.Server.Abstractions.Events.IQdEventBus>());
        async Task<(int Exit, string Text)> Publish(string type)
        {
            var response = await host.Client.PostAsJsonAsync("/api/v1/qd/execute", new { command = "events", chainCommands = new[] { "publish" }, rawCommand = $"events publish {type}", positionals = new[] { type }, value = type });
            var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
            return ((int)body["exitCode"]!, body.ToJsonString());
        }
        // `config:changed` is declared by the core: a person with events:publish could otherwise make the Console and the audit believe a setting changed
        var forged = await Publish("config:changed");
        Assert.Equal(1, forged.Exit);
        Assert.Contains("reserved", forged.Text);
        Assert.Empty(recorder.OfType("config:changed"));
        var forgedServer = await Publish("server:restart-required");
        Assert.Equal(1, forgedServer.Exit);
        Assert.Empty(recorder.OfType("server:restart-required"));
        Assert.Equal(0, (await Publish("mine:thing")).Exit);
        Assert.Single(recorder.OfType("mine:thing"));
    }

    // ------------------------------------------------------------------ 22.1: a custom action's own permissions

    [Fact]
    public async Task SavingAnAction_NeedsEveryPermissionItListsInTheSaversHand_403PermissionEscalation()
    {
        await using var rig = await ActionsRig.StartAsync();
        var weak = new Qodalis.Server.Security.QdPrincipal("u1", "weak", ["flows:edit", "flows:read"]);
        var definition = JsonNode.Parse("""{"name":"hook","permissions":["http:request","commands:execute"],"run":{"type":"http","url":"https://x.test"}}""")!;
        var refused = await Assert.ThrowsAsync<FlowsException>(() => rig.Actions.CreateAsync(weak, new FlowActionRequest { Definition = definition }));
        Assert.Equal((403, "permission_escalation"), (refused.Status, refused.Code));
        var strong = new Qodalis.Server.Security.QdPrincipal("u2", "strong", ["flows:edit", "flows:read", "http:request", "commands:execute"]);
        var made = await rig.Actions.CreateAsync(strong, new FlowActionRequest { Definition = definition });
        // editing is held to the same rule
        var changed = JsonNode.Parse("""{"name":"hook","permissions":["http:request","commands:execute","users:*"],"run":{"type":"http","url":"https://x.test"}}""")!;
        var again = await Assert.ThrowsAsync<FlowsException>(() => rig.Actions.UpdateAsync(strong, "hook", new FlowActionRequest { Definition = changed, ExpectedRevision = JsonValue.Create(made.Revision) }));
        Assert.Equal("permission_escalation", again.Code);
    }

    [Fact]
    public void TheAnActionRunsWithWhatTheFlowAndItsOwnListBothHold()
    {
        Assert.Empty(FlowActionModel.EffectivePermissions(["commands:execute"], []));
        Assert.Empty(FlowActionModel.EffectivePermissions([], ["commands:execute"]));
        Assert.Equal(["commands:execute"], FlowActionModel.EffectivePermissions(["commands:execute"], ["commands:execute"]));
        // a wildcard on one side grants the narrower entry of the other, and the narrower entry is what is held
        Assert.Equal(["http:request"], FlowActionModel.EffectivePermissions(["*"], ["http:request"]));
        Assert.Equal(["http:request"], FlowActionModel.EffectivePermissions(["http:request"], ["http:*"]));
    }

    [Fact]
    public async Task AnHttpAction_WhoseFlowDoesNotGrantHttpRequest_IsPermissionDenied_WithTheNamedReason()
    {
        await using var rig = await ActionsRig.StartAsync();
        await rig.MakeAsync(JsonNode.Parse("""{"name":"web","permissions":["http:request"],"run":{"type":"http","url":"http://stub.test/x"}}""")!);
        var step = rig.Registry.Get("custom.web")!;
        var ctx = new Qodalis.Server.Abstractions.Flows.FlowStepContext
        {
            Config = new JsonObject(), Context = new Qodalis.Server.Abstractions.Flows.FlowContext { Run = new Qodalis.Server.Abstractions.Flows.FlowRunRef("r", "c", 0, "2026-01-01T00:00:00Z"), Flow = new Qodalis.Server.Abstractions.Flows.FlowRef("f", "f", 1) }, IdempotencyKey = "k", Flow = new Qodalis.Server.Abstractions.Flows.FlowRef("f", "f", 1), RunId = "r", NodeId = "n",
            Caller = new Qodalis.Server.Security.QdPrincipal("u", "u", ["flows:run"]),
        };
        var failure = await Assert.ThrowsAsync<Qodalis.Server.Abstractions.Flows.FlowStepException>(() => step.Execute!(ctx, default));
        Assert.Equal("permission_denied", failure.Code);
        Assert.Contains("http:request", failure.Message);
    }

    [Fact]
    public async Task TheCatalogShowsAnActionsOwnList_AndOtherTypesHaveNone()
    {
        await using var rig = await ActionsRig.StartAsync();
        await rig.MakeAsync(JsonNode.Parse("""{"name":"web","permissions":["http:request"],"run":{"type":"http","url":"http://stub.test/x"}}""")!);
        var catalog = rig.Registry.Catalog();
        Assert.Equal(["http:request"], catalog.Single(e => e.Type == "custom.web").ActionPermissions);
        Assert.All(catalog.Where(e => !e.Type.StartsWith("custom.")), e => Assert.Null(e.ActionPermissions));
    }
}
