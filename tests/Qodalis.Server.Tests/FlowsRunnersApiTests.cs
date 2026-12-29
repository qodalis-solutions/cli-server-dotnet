using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Security;

namespace Qodalis.Server.Tests;

/// <summary>Runners and permission_escalation through the API (spec 7c): who may start a flow, and what a save or a publish asks of the person doing it.</summary>
public sealed class FlowsRunnersApiTests
{
    private static string Who(string name, params string[] permissions) => FlowsApiHost.User(name, permissions);

    private static readonly string Ann = Who("ann", "flows:read", "flows:run");
    private static readonly string Bob = Who("bob", "flows:read", "flows:run");
    private static readonly string Admin = Who("cara", "flows:read", "flows:run", "flows:edit", "flows:publish", "flows:admin");
    private static readonly string Editor = Who("ed", "flows:read", "flows:run", "flows:edit", "flows:publish");

    private static string Def(string extra = "") => """
        {"schema":1,"nodes":[{"id":"trigger","type":"trigger.manual","config":{}},{"id":"done","type":"control.end","config":{"output":{"ok":true}}}],
         "edges":[{"id":"e1","from":"trigger","to":"done","port":"out"}]@@}
        """.Replace("@@", extra);

    private static string Parent(string flow) => """
        {"schema":1,"nodes":[{"id":"trigger","type":"trigger.manual","config":{}},{"id":"call","type":"control.subflow","config":{"flow":"@@"}}],
         "permissions":["flows:run"],"edges":[{"id":"e1","from":"trigger","to":"call","port":"out"}]}
        """.Replace("@@", flow);

    /// <summary>A host where only bob matches the runners of a flow.</summary>
    private static async Task<FlowsApiHost> StartAsync()
    {
        var h = await FlowsApiHost.StartAsync();
        h.Service<FlowsService>().ActorMatcher = (c, actors, _) => Task.FromResult(actors.Users?.Contains(c.UserId ?? "") == true);
        return h;
    }

    private static string Error(FlowsReply r) => r["error"]!.GetValue<string>();

    [Fact]
    public async Task RunnersGateTheRunRoute_ARunnerAndAnAdminStartIt_AnotherCallerWithFlowsRunIsRefusedWithNotRunner_TheListAndViewSayCanRun()
    {
        await using var h = await StartAsync();
        var id = await h.MakeAsync("gated", Def(""","runners":{"users":["bob"]}"""), publish: true);
        var open = await h.MakeAsync("open", publish: true);
        var refused = await h.Post($"/{id}/run", "{}", Ann);
        Assert.Equal((403, "not_runner"), (refused.Code, Error(refused)));
        Assert.Equal(202, (await h.Post($"/{id}/run", "{}", Bob)).Code);
        Assert.Equal(202, (await h.Post($"/{id}/run", "{}", Admin)).Code);
        Assert.Equal(202, (await h.Post($"/{open}/run", "{}", Ann)).Code);
        // the draft is gated by the same runners
        Assert.Equal(403, (await h.Post($"/{id}/run", """{"version":"draft"}""", Editor)).Code);
        bool? CanRun(FlowsReply list, string name) => list.Body!["items"]!.AsArray().Single(x => x!["name"]!.GetValue<string>() == name)!["canRun"]?.GetValue<bool>();
        var forAnn = await h.Get("", Ann);
        Assert.Equal((false, true), (CanRun(forAnn, "gated"), CanRun(forAnn, "open")));
        Assert.Equal(true, CanRun(await h.Get("", Bob), "gated"));
        Assert.Equal(true, (await h.Get($"/{id}", Admin))["canRun"]!.GetValue<bool>());
        Assert.Equal(false, (await h.Get($"/{id}", Ann))["canRun"]!.GetValue<bool>());
        // without flows:run nobody starts anything, runner or not
        var nobody = await h.Post($"/{open}/run", "{}", Who("zed", "flows:read"));
        Assert.Equal(403, nobody.Code);
    }

    [Fact]
    public async Task TheRunnersOfAFlow_ChangeWhenTheNewVersionIsPublished_NotWhenTheDraftIsSaved()
    {
        await using var h = await StartAsync();
        var id = await h.MakeAsync("moving", Def(""","runners":{"users":["bob"]}"""), publish: true);
        Assert.Equal(200, (await h.Put($"/{id}", $$"""{"definition":{{Def(""","runners":{"users":["ann"]}""")}},"expectedRevision":1}""", Editor)).Code);
        Assert.Equal(("not_runner", "ok"), (Error(await h.Post($"/{id}/run", "{}", Ann)), Error(await Ok(h, id, Bob))));
        Assert.Equal(200, (await h.Post($"/{id}/publish", null, Editor)).Code);
        Assert.Equal(("not_runner", "ok"), (Error(await h.Post($"/{id}/run", "{}", Bob)), Error(await Ok(h, id, Ann))));
    }

    private static async Task<FlowsReply> Ok(FlowsApiHost h, string id, string who)
    {
        var reply = await h.Post($"/{id}/run", "{}", who);
        return reply.Code == 202 ? new FlowsReply(reply.Status, new JsonObject { ["error"] = "ok" }, reply.Headers) : reply;
    }

    [Fact]
    public async Task ARunOnlyCaller_RunsButCannotEditPublishOrDelete()
    {
        await using var h = await StartAsync();
        var id = await h.MakeAsync("f", publish: true);
        Assert.Equal(202, (await h.Post($"/{id}/run", "{}", Ann)).Code);
        Assert.Equal(403, (await h.Put($"/{id}", """{"title":"x","expectedRevision":1}""", Ann)).Code);
        Assert.Equal(403, (await h.Post($"/{id}/publish", null, Ann)).Code);
        Assert.Equal(403, (await h.Post($"/{id}/enable", null, Ann)).Code);
        Assert.Equal(403, (await h.Delete($"/{id}", Ann)).Code);
        Assert.Equal(403, (await h.Post("", $$"""{"name":"mine","definition":{{Def()}}}""", Ann)).Code);
    }

    [Fact]
    public async Task APublishThatStartsAGatedFlow_ByAnEditorWhoIsNotARunner_Is403PermissionEscalationNamingTheFlow_AnAdminOrARunnerMayPublish()
    {
        await using var h = await StartAsync();
        await h.MakeAsync("gated", Def(""","runners":{"users":["bob"]}"""), publish: true);
        var byEd = await h.MakeAsync("by-ed", Parent("gated"));
        var refused = await h.Post($"/{byEd}/publish", null, Editor);
        Assert.Equal((403, "permission_escalation", "gated", "flow"), (refused.Code, Error(refused), refused["details"]?["flow"]?.GetValue<string>() ?? refused["flow"]!.GetValue<string>(), refused["field"]!.GetValue<string>()));
        Assert.Contains("gated", refused["message"]!.GetValue<string>());
        Assert.Equal(200, (await h.Post($"/{byEd}/publish", null, Admin)).Code);
        var byBob = await h.MakeAsync("by-bob", Parent("gated"));
        Assert.Equal(200, (await h.Post($"/{byBob}/publish", null, Who("bob", "flows:read", "flows:edit", "flows:publish", "flows:run"))).Code);
    }

    [Fact]
    public async Task OnlyAPublishIsChecked_ASavedDraftATemplatedNameAndAnUnknownFlowAreNot()
    {
        await using var h = await StartAsync();
        await h.MakeAsync("gated", Def(""","runners":{"users":["bob"]}"""), publish: true);
        // a draft that points at the gated flow saves fine; the check is at the publish
        var draft = await h.MakeAsync("draft-only", Parent("gated"));
        Assert.Equal(200, (await h.Put($"/{draft}", $$"""{"definition":{{Parent("gated")}},"expectedRevision":1}""", Editor)).Code);
        // a name that is only known at run time cannot be checked; neither can a flow that does not exist (yet)
        var templated = await h.MakeAsync("templated", Parent("{{ trigger.input.target }}"));
        Assert.Equal(200, (await h.Post($"/{templated}/publish", null, Editor)).Code);
        var unknown = await h.MakeAsync("to-unknown", Parent("not-there-yet"));
        Assert.Equal(200, (await h.Post($"/{unknown}/publish", null, Editor)).Code);
    }

    [Fact]
    public async Task PublishingAFlowThatGrantsAPermissionThePublisherLacks_Is403PermissionEscalationListingThem_NothingIsPublished()
    {
        await using var h = await StartAsync();
        const string commandFlow = """
            {"schema":1,"permissions":["commands:execute","events:publish"],"nodes":[{"id":"trigger","type":"trigger.manual","config":{}},{"id":"run","type":"action.command","config":{"command":"echo hi"}}],
             "edges":[{"id":"e1","from":"trigger","to":"run","port":"out"}]}
            """;
        var id = await h.MakeAsync("grants", commandFlow);
        var refused = await h.Post($"/{id}/publish", null, Who("pub", "flows:read", "flows:edit", "flows:publish", "commands:execute"));
        Assert.Equal((403, "permission_escalation"), (refused.Code, Error(refused)));
        Assert.Contains("events:publish", refused["message"]!.GetValue<string>());
        Assert.DoesNotContain("commands:execute", refused["message"]!.GetValue<string>());
        Assert.Null((await h.Get($"/{id}", Admin))["publishedVersion"]);
        Assert.Equal(200, (await h.Post($"/{id}/publish", null, Who("pub", "flows:read", "flows:edit", "flows:publish", "commands:execute", "events:publish"))).Code);
    }

    [Fact]
    public async Task AStepThatNeedsAPermissionTheFlowDoesNotGrant_IsAnIssueMissingPermission_AndBlocksThePublish()
    {
        await using var h = await StartAsync();
        const string noGrant = """
            {"schema":1,"nodes":[{"id":"trigger","type":"trigger.manual","config":{}},{"id":"run","type":"action.command","config":{"command":"echo hi"}}],
             "edges":[{"id":"e1","from":"trigger","to":"run","port":"out"}]}
            """;
        var id = await h.MakeAsync("no-grant", noGrant);
        var check = await h.Post($"/{id}/validate", null, Admin);
        Assert.Contains(check["issues"]!.AsArray(), i => i!["code"]!.GetValue<string>() == "missing_permission" && i["nodeId"]!.GetValue<string>() == "run");
        Assert.False(check["valid"]!.GetValue<bool>());
        var refused = await h.Post($"/{id}/publish", null, Admin);
        Assert.Equal((400, "invalid_definition"), (refused.Code, Error(refused)));
    }

    [Fact]
    public async Task ImportingYaml_ThatOnlyDraftsAGatedSubflowIsNotChecked_ThatEnablesItIsRefusedWholeForANonRunner()
    {
        await using var h = await StartAsync();
        await h.MakeAsync("gated", Def(""","runners":{"users":["bob"]}"""), publish: true);
        string Yaml(string enabled) => $"name: from-yaml\nenabled: {enabled}\npermissions: [flows:run]\ntrigger:\n  type: manual\nsteps:\n  - id: call\n    type: run_flow\n    flow: gated\n";
        FlowsReply Import(string yaml) => h.SendAsync(HttpMethod.Post, "/import", Editor, new JsonObject { ["yaml"] = yaml }.ToJsonString()).GetAwaiter().GetResult();
        var refused = Import(Yaml("true"));
        Assert.Equal((403, "permission_escalation"), (refused.Code, Error(refused)));
        Assert.Equal(404, (await h.Get("/from-yaml", Admin)).Code);
        Assert.Equal(200, Import(Yaml("false")).Code);
        Assert.Equal(200, (await h.Get("/from-yaml", Admin)).Code);
    }
}
