using Qodalis.Server.Expressions;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Security;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

/// <summary>The flows service (port of Node's flows-service.test.ts, without YAML and definition sources), on the in-memory store.</summary>
public class FlowsServiceTests
{
    private static readonly FlowPageRequest All = new(1, 100);

    private sealed class Harness
    {
        public readonly InMemoryFlowsStore Store = new();
        public readonly FlowStepRegistry Registry = new();
        public readonly FakeTimeProvider Time = new() { AutoAdvance = TimeSpan.FromSeconds(1) };
        public readonly QdEventBus Bus = EventTestBuses.With((Qodalis.Server.Plugin.Flows.FlowsEvents.Source, Qodalis.Server.Plugin.Flows.FlowsEvents.Declare));
        public readonly EventRecorder Events;
        public readonly List<AuditEntry> Audits = [];
        public int Queued;
        public readonly FlowsService Service;

        public Harness()
        {
            FlowBuiltInSteps.Register(Registry);
            Events = new EventRecorder(Bus);
            Service = new FlowsService(new FlowsServiceOptions
            {
                Store = Store, Registry = Registry, EventBus = Bus, TimeProvider = Time,
                Audit = (entry, _) =>
                {
                    Audits.Add(entry);
                    return Task.CompletedTask;
                },
                HasPermission = n => n is "commands:execute" or "http:request" or "events:publish" or "users:read",
                OnRunQueued = () => Queued++,
            });
        }
    }

    private static QdPrincipal User(params string[] permissions) => new("u1", "alice", permissions);

    private static readonly string[] AllPermissions = ["flows:read", "flows:edit", "flows:publish", "flows:run", "flows:admin"];
    private static readonly QdPrincipal Admin = User(AllPermissions);

    private static JsonObject J(string json) => (JsonObject)JsonNode.Parse(json)!;

    private static JsonObject Simple(JsonObject? variables = null, JsonObject? limits = null)
    {
        var definition = J("""
            {"schema":1,"nodes":[{"id":"trigger","type":"trigger.manual","config":{}},{"id":"set","type":"control.set","config":{"values":{"a":1}}},{"id":"done","type":"control.end","config":{}}],
             "edges":[{"id":"e1","from":"trigger","to":"set","port":"out"},{"id":"e2","from":"set","to":"done","port":"out"}]}
            """);
        if (variables != null) definition["variables"] = variables;
        if (limits != null) definition["limits"] = limits;
        return definition;
    }

    private static JsonObject Command() => J("""
        {"schema":1,"nodes":[{"id":"trigger","type":"trigger.manual","config":{}},{"id":"say","type":"action.command","config":{"command":"echo hi"}}],
         "edges":[{"id":"e1","from":"trigger","to":"say","port":"out"}],"permissions":["commands:execute"]}
        """);

    private static JsonObject Broken() => J("""{"schema":1,"nodes":[{"id":"trigger","type":"trigger.manual","config":{}},{"id":"x","type":"nope.nothing","config":{}}],"edges":[]}""");

    private static async Task<(Harness T, FlowView Flow)> Made(Harness? t = null, string name = "orders", JsonObject? definition = null)
    {
        t ??= new Harness();
        var flow = await t.Service.CreateAsync(Admin, new FlowCreateRequest { Name = name, Definition = definition ?? Simple() });
        return (t, flow);
    }

    private static async Task<(Harness T, FlowView Flow)> Published(Harness? t = null, string name = "orders", JsonObject? definition = null)
    {
        var m = await Made(t, name, definition);
        await m.T.Service.PublishAsync(Admin, name);
        return m;
    }

    private static async Task<FlowsException> Fails(Task task, int status, string code, string? field = null)
    {
        var ex = await Assert.ThrowsAsync<FlowsException>(async () => await task);
        Assert.Equal((status, code), (ex.Status, ex.Code));
        if (field != null) Assert.Equal(field, ex.Field);
        return ex;
    }

    private static void SameJson(string expected, JsonNode? actual) =>
        Assert.True(FlowExpression.DeepEqual(JsonNode.Parse(expected), actual), $"expected {expected} but got {FlowExpression.CompactJson(actual)}");

    // ------------------------------------------------------------------ definitions

    [Fact]
    public async Task Create_RefusesATakenName_WithNameTaken()
    {
        var (t, _) = await Made();
        await Fails(t.Service.CreateAsync(Admin, new FlowCreateRequest { Name = "orders" }), 409, "name_taken", "name");
    }

    [Fact]
    public async Task Create_ChecksTheNameTitleAndDefinition()
    {
        var t = new Harness();
        await Fails(t.Service.CreateAsync(Admin, new FlowCreateRequest { Name = "Bad Name" }), 400, "invalid_field", "name");
        await Fails(t.Service.CreateAsync(Admin, new FlowCreateRequest()), 400, "invalid_field", "name");
        await Fails(t.Service.CreateAsync(Admin, new FlowCreateRequest { Name = "ok", Title = 5 }), 400, "invalid_field", "title");
        await Fails(t.Service.CreateAsync(Admin, new FlowCreateRequest { Name = "ok", Definition = J("""{"nodes":[]}""") }), 400, "invalid_field", "definition");
        await Fails(t.Service.CreateAsync(Admin, new FlowCreateRequest { Name = "steps" }), 400, "invalid_field", "name");
    }

    [Fact]
    public async Task Create_WithoutADefinition_MakesAManualTriggerAlone_UnpublishedAndDisabled()
    {
        var flow = await new Harness().Service.CreateAsync(Admin, new FlowCreateRequest { Name = "plain" });
        Assert.Equal(("plain", "plain", false, null, true, "ui", 1, "trigger.manual"),
            (flow.Name, flow.Title, flow.Enabled, flow.PublishedVersion, flow.HasDraftChanges, flow.Origin, flow.DraftRevision, flow.Trigger.Type));
        Assert.Equal(["trigger"], ((JsonArray)flow.Definition["nodes"]!).Select(n => (string)n!["id"]!));
        SameJson("[]", flow.Definition["edges"]);
    }

    [Fact]
    public async Task Get_FindsAFlowByIdAndByName_AndCarriesTheDraft_ItsRevisionAndItsIssues()
    {
        var t = new Harness();
        var flow = await t.Service.CreateAsync(Admin, new FlowCreateRequest { Name = "broken", Definition = Broken() });
        var byId = await t.Service.GetAsync(Admin, flow.Id);
        var byName = await t.Service.GetAsync(Admin, "broken");
        Assert.Equal(byId.Id, byName.Id);
        Assert.Equal(1, byName.DraftRevision);
        Assert.Contains(byName.Issues, i => i.Severity == "error");
        await Fails(t.Service.GetAsync(Admin, "missing"), 404, "not_found");
    }

    [Fact]
    public async Task List_Pages_Filters_AndChecksItsParameters()
    {
        var t = new Harness();
        await Made(t, "alpha");
        await Made(t, "beta");
        await t.Service.CreateAsync(Admin, new FlowCreateRequest { Name = "gamma", Title = "Alpha report" });
        Assert.Equal(["alpha", "gamma"], (await t.Service.ListAsync(Admin, new FlowQuery { Q = "alpha" })).Items.Select(f => f.Name));
        Assert.Equal(["gamma"], (await t.Service.ListAsync(Admin, new FlowQuery { Page = "2", Size = "2" })).Items.Select(f => f.Name));
        Assert.Equal(0, (await t.Service.ListAsync(Admin, new FlowQuery { Enabled = "true" })).Total);
        await Fails(t.Service.ListAsync(Admin, new FlowQuery { Size = "500" }), 400, "invalid_field", "size");
        await Fails(t.Service.ListAsync(Admin, new FlowQuery { Page = "0" }), 400, "invalid_field", "page");
        await Fails(t.Service.ListAsync(Admin, new FlowQuery { Enabled = "maybe" }), 400, "invalid_field", "enabled");
    }

    [Fact]
    public async Task SaveDraft_WithAStaleExpectedRevision_AnswersConflictWithTheCurrentRevision_AndKeepsTheNewerDraft()
    {
        var (t, flow) = await Made();
        var saved = await t.Service.SaveDraftAsync(Admin, flow.Id, new FlowSaveRequest { Title = "Newer", ExpectedRevision = 1 });
        Assert.Equal(2, saved.DraftRevision);
        var err = await Fails(t.Service.SaveDraftAsync(Admin, flow.Id, new FlowSaveRequest { Title = "Older", Definition = Simple(J("""{"x":1}""")), ExpectedRevision = 1 }), 409, "conflict");
        SameJson("""{"draftRevision":2}""", err.Details);
        SameJson("""{"error":"conflict","message":"the draft was changed by someone else","draftRevision":2}""", err.ToBody());
        var read = await t.Service.GetAsync(Admin, flow.Id);
        Assert.Equal(("Newer", 2), (read.Title, read.DraftRevision));
        Assert.Null(read.Definition["variables"]);
        await Fails(t.Service.SaveDraftAsync(Admin, flow.Id, new FlowSaveRequest { Title = "x" }), 400, "invalid_field", "expectedRevision");
    }

    [Fact]
    public async Task SaveDraft_CanonicalizesTheDefinition_AndMaySaveOneWithIssues()
    {
        var (t, flow) = await Made();
        var messy = J("""
            {"schema":1,"nodes":[{"id":"set","type":"control.set","config":{"values":{}},"policy":{"retries":0}},{"id":"trigger","type":"trigger.manual","config":{}}],
             "edges":[{"id":"zz","from":"trigger","to":"set","port":"out"}]}
            """);
        var saved = await t.Service.SaveDraftAsync(Admin, flow.Id, new FlowSaveRequest { Definition = messy, ExpectedRevision = 1 });
        var nodes = (JsonArray)saved.Definition["nodes"]!;
        Assert.Equal(["trigger", "set"], nodes.Select(n => (string)n!["id"]!));
        Assert.Equal("e1", (string)saved.Definition["edges"]![0]!["id"]!);
        Assert.Null(nodes[1]!["policy"]);
        var broken = await t.Service.SaveDraftAsync(Admin, flow.Id, new FlowSaveRequest { Definition = J("""{"schema":1,"nodes":[{"id":"trigger","type":"trigger.event","config":{}}],"edges":[]}"""), ExpectedRevision = 2 });
        Assert.Contains(broken.Issues, i => i.Severity == "error");
        Assert.Equal(new FlowTrigger("trigger.event"), broken.Trigger);
    }

    [Fact]
    public async Task HasDraftChanges_FollowsSavePublishAndSave()
    {
        var (t, flow) = await Made();
        Assert.True(flow.HasDraftChanges);
        await t.Service.PublishAsync(Admin, flow.Id);
        Assert.False((await t.Service.GetAsync(Admin, flow.Id)).HasDraftChanges);
        var changed = await t.Service.SaveDraftAsync(Admin, flow.Id, new FlowSaveRequest { Definition = Simple(J("""{"v":1}""")), ExpectedRevision = 1 });
        Assert.True(changed.HasDraftChanges);
        var back = await t.Service.SaveDraftAsync(Admin, flow.Id, new FlowSaveRequest { Definition = Simple(), ExpectedRevision = 2 });
        Assert.False(back.HasDraftChanges);
        // A title change alone is not a change of the definition
        Assert.False((await t.Service.SaveDraftAsync(Admin, flow.Id, new FlowSaveRequest { Title = "T", ExpectedRevision = 3 })).HasDraftChanges);
    }

    [Fact]
    public async Task TheTriggerColumns_FollowThePublishedVersion_ElseTheDraft()
    {
        var (t, flow) = await Made();
        static JsonObject EventFlow(string ev) => J("""
            {"schema":1,"nodes":[{"id":"trigger","type":"trigger.event","config":{"event":"EV"}},{"id":"done","type":"control.end","config":{}}],"edges":[{"id":"e1","from":"trigger","to":"done","port":"out"}]}
            """.Replace("EV", ev));
        var a = await t.Service.SaveDraftAsync(Admin, flow.Id, new FlowSaveRequest { Definition = EventFlow("a:b"), ExpectedRevision = 1 });
        Assert.Equal(new FlowTrigger("trigger.event", Event: "a:b"), a.Trigger);
        await t.Service.PublishAsync(Admin, flow.Id);
        var b = await t.Service.SaveDraftAsync(Admin, flow.Id, new FlowSaveRequest { Definition = EventFlow("c:d"), ExpectedRevision = 2 });
        Assert.Equal(new FlowTrigger("trigger.event", Event: "a:b"), b.Trigger);
        await t.Service.PublishAsync(Admin, flow.Id);
        Assert.Equal(new FlowTrigger("trigger.event", Event: "c:d"), (await t.Service.GetAsync(Admin, flow.Id)).Trigger);
        var schedule = await t.Service.CreateAsync(Admin, new FlowCreateRequest
        {
            Name = "nightly", Definition = J("""{"schema":1,"nodes":[{"id":"trigger","type":"trigger.schedule","config":{"cron":"0 3 * * *","timeZone":"Europe/Berlin"}}],"edges":[]}"""),
        });
        Assert.Equal(new FlowTrigger("trigger.schedule", Cron: "0 3 * * *", TimeZone: "Europe/Berlin"), schedule.Trigger);
    }

    [Fact]
    public async Task Duplicate_MakesAnUnpublishedDisabledUiFlowWithTheSameDraft_AlsoOfACodeFlow()
    {
        var (t, flow) = await Published();
        await t.Store.SetFlowStateAsync(flow.Id, new FlowStatePatch { Origin = "code", OriginSource = new FlowSet<string?>("files"), OriginDetail = new FlowSet<string?>("a.flow.yaml"), Enabled = true }, new FlowStamp("2026-12-24T11:00:00.000Z"));
        var copy = await t.Service.DuplicateAsync(Admin, "orders", new FlowDuplicateRequest { Name = "orders-copy", Title = "Copy" });
        Assert.Equal(("orders-copy", "Copy", "ui", null, false, null, true, 1), (copy.Name, copy.Title, copy.Origin, copy.OriginSource, copy.Enabled, copy.PublishedVersion, copy.HasDraftChanges, copy.DraftRevision));
        Assert.True(FlowExpression.DeepEqual(flow.Definition, copy.Definition));
        Assert.NotEqual(flow.Id, copy.Id);
        await Fails(t.Service.DuplicateAsync(Admin, "orders", new FlowDuplicateRequest { Name = "orders-copy" }), 409, "name_taken", "name");
        await Fails(t.Service.DuplicateAsync(Admin, "orders", new FlowDuplicateRequest { Name = "BAD" }), 400, "invalid_field", "name");
        await Fails(t.Service.DuplicateAsync(Admin, "nope", new FlowDuplicateRequest { Name = "x" }), 404, "not_found");
    }

    [Fact]
    public async Task Validate_ChecksTheDraftOrAGivenDefinition_AndWritesNothing()
    {
        var (t, flow) = await Made();
        var ok = await t.Service.ValidateAsync(Admin, flow.Id);
        Assert.True(ok.Valid);
        Assert.Empty(ok.Issues);
        var result = await t.Service.ValidateAsync(Admin, "orders", Broken());
        Assert.False(result.Valid);
        Assert.NotEmpty(result.Issues);
        Assert.Equal(1, (await t.Store.GetFlowAsync(flow.Id))?.DraftRevision);
        await Fails(t.Service.ValidateAsync(Admin, "orders", 5), 400, "invalid_field", "definition");
    }

    // ------------------------------------------------------------------ publishing

    [Fact]
    public async Task Publish_RefusesAnInvalidDefinition_WithItsIssues()
    {
        var t = new Harness();
        await t.Service.CreateAsync(Admin, new FlowCreateRequest { Name = "bad", Definition = Broken() });
        var err = await Fails(t.Service.PublishAsync(Admin, "bad"), 400, "invalid_definition");
        Assert.NotEmpty((JsonArray)err.Details!["issues"]!);
        Assert.NotNull(err.ToBody()["issues"]);
    }

    [Fact]
    public async Task Publish_AnswersPermissionEscalation_WhenThePublisherLacksAGrantedPermission()
    {
        var (t, flow) = await Made(new Harness(), "cmd", Command());
        var publisher = User("flows:publish");
        var err = await Fails(t.Service.PublishAsync(publisher, "cmd"), 403, "permission_escalation");
        SameJson("""{"permissions":["commands:execute"]}""", err.Details);
        Assert.Contains("commands:execute", err.Message);
        Assert.Null((await t.Store.GetFlowAsync(flow.Id))?.PublishedVersion);
        Assert.Equal(1, await t.Service.PublishAsync(User("flows:publish", "commands:execute"), "cmd"));
        // The system (sources, jobs) may do everything
        var changed = Command();
        changed["variables"] = J("""{"v":1}""");
        await t.Service.SaveDraftAsync(Admin, "cmd", new FlowSaveRequest { Definition = changed, ExpectedRevision = 1 });
        Assert.Equal(2, await t.Service.PublishAsync(FlowsService.SystemCaller, "cmd"));
    }

    [Fact]
    public async Task Publish_IncrementsTheVersion_AndKeepsOlderVersionsReadable()
    {
        var (t, _) = await Made();
        Assert.Equal(1, await t.Service.PublishAsync(Admin, "orders", "first"));
        await t.Service.SaveDraftAsync(Admin, "orders", new FlowSaveRequest { Definition = Simple(J("""{"v":2}""")), ExpectedRevision = 1 });
        Assert.Equal(2, await t.Service.PublishAsync(Admin, "orders"));
        var list = await t.Service.VersionsAsync(Admin, "orders");
        Assert.Equal([(2, null, "alice"), (1, "first", "alice")], list.Items.Select(v => (v.Version, v.Note, v.PublishedBy)));
        Assert.Null((await t.Service.VersionAsync(Admin, "orders", 1)).Definition["variables"]);
        SameJson("""{"v":2}""", (await t.Service.VersionAsync(Admin, "orders", 2)).Definition["variables"]);
        var flow = await t.Service.GetAsync(Admin, "orders");
        Assert.Equal((2, false), (flow.PublishedVersion, flow.HasDraftChanges));
        await Fails(t.Service.VersionAsync(Admin, "orders", 9), 404, "not_found");
    }

    [Fact]
    public async Task PublishingAnUnchangedDraft_AnswersNothingToPublish()
    {
        var (t, _) = await Published();
        await Fails(t.Service.PublishAsync(Admin, "orders"), 400, "nothing_to_publish");
        await t.Service.SaveDraftAsync(Admin, "orders", new FlowSaveRequest { Title = "only a title", ExpectedRevision = 1 });
        await Fails(t.Service.PublishAsync(Admin, "orders"), 400, "nothing_to_publish");
    }

    [Fact]
    public async Task Restore_CopiesAVersionIntoTheDraftAsANewRevision_KeepingThePublishedVersion()
    {
        var (t, _) = await Made();
        await t.Service.PublishAsync(Admin, "orders");
        await t.Service.SaveDraftAsync(Admin, "orders", new FlowSaveRequest { Definition = Simple(J("""{"v":2}""")), ExpectedRevision = 1 });
        await t.Service.PublishAsync(Admin, "orders");
        var restored = await t.Service.RestoreAsync(Admin, "orders", 1);
        Assert.Null(restored.Definition["variables"]);
        Assert.Equal((3, true, 2), (restored.DraftRevision, restored.HasDraftChanges, restored.PublishedVersion));
        await Fails(t.Service.RestoreAsync(Admin, "orders", 7), 404, "not_found");
    }

    [Fact]
    public async Task Enable_NeedsAPublishedVersion_DisableAlwaysWorks()
    {
        var (t, flow) = await Made();
        await Fails(t.Service.SetEnabledAsync(Admin, "orders", true), 400, "not_published");
        await t.Service.PublishAsync(Admin, "orders");
        Assert.True((await t.Service.SetEnabledAsync(Admin, "orders", true)).Enabled);
        Assert.True((await t.Store.GetFlowAsync(flow.Id))?.Enabled);
        Assert.False((await t.Service.SetEnabledAsync(Admin, "orders", false)).Enabled);
        Assert.False((await t.Store.GetFlowAsync(flow.Id))?.Enabled);
    }

    [Fact]
    public async Task Delete_AnswersHasActiveRuns_AndWithForceCancelsThemAndDeletes()
    {
        var (t, flow) = await Published();
        var runId = await t.Service.StartRunAsync("orders", null, Admin);
        var err = await Fails(t.Service.RemoveAsync(Admin, "orders"), 409, "has_active_runs");
        SameJson("""{"runs":1}""", err.Details);
        Assert.NotNull(await t.Store.GetFlowAsync(flow.Id));
        await t.Service.RemoveAsync(Admin, "orders", force: true);
        Assert.Null(await t.Store.GetFlowAsync(flow.Id));
        Assert.Null(await t.Store.GetRunAsync(runId));
        await Fails(t.Service.GetAsync(Admin, "orders"), 404, "not_found");
        // Without runs, a plain delete works
        var other = await Made(t, "other");
        await t.Service.RemoveAsync(Admin, other.Flow.Id);
        Assert.Null(await t.Store.GetFlowAsync(other.Flow.Id));
    }

    // ------------------------------------------------------------------ code flows

    private static async Task<Harness> CodeFlow(bool enabledBySource)
    {
        var (t, flow) = await Published();
        await t.Store.SetFlowStateAsync(flow.Id,
            new FlowStatePatch { Origin = "code", OriginSource = new FlowSet<string?>("files"), OriginDetail = new FlowSet<string?>("orders.flow.yaml"), EnabledBySource = enabledBySource },
            new FlowStamp("2026-12-24T11:00:00.000Z"));
        return t;
    }

    [Fact]
    public async Task CodeFlows_RefuseEditPublishRestoreAndDelete_WithCodeFlow()
    {
        var t = await CodeFlow(false);
        await Fails(t.Service.SaveDraftAsync(Admin, "orders", new FlowSaveRequest { Title = "x", ExpectedRevision = 1 }), 409, "code_flow");
        await Fails(t.Service.PublishAsync(Admin, "orders"), 409, "code_flow");
        await Fails(t.Service.RestoreAsync(Admin, "orders", 1), 409, "code_flow");
        await Fails(t.Service.RemoveAsync(Admin, "orders"), 409, "code_flow");
        await Fails(t.Service.RemoveAsync(Admin, "orders", force: true), 409, "code_flow");
        Assert.Equal(1, (await t.Store.GetFlowAsync("orders"))?.DraftRevision);
    }

    [Fact]
    public async Task CodeFlows_AllowEnableAndDisable_UnlessAFileSetsEnabled()
    {
        var free = await CodeFlow(false);
        Assert.True((await free.Service.SetEnabledAsync(Admin, "orders", true)).Enabled);
        Assert.False((await free.Service.SetEnabledAsync(Admin, "orders", false)).Enabled);
        var fixedByFile = await CodeFlow(true);
        await Fails(fixedByFile.Service.SetEnabledAsync(Admin, "orders", true), 409, "code_flow");
        await Fails(fixedByFile.Service.SetEnabledAsync(Admin, "orders", false), 409, "code_flow");
    }

    [Fact]
    public async Task CodeFlows_CanStillBeReadValidatedAndRun()
    {
        var t = await CodeFlow(false);
        Assert.Equal("code", (await t.Service.GetAsync(Admin, "orders")).Origin);
        Assert.True((await t.Service.ValidateAsync(Admin, "orders")).Valid);
        await t.Service.StartRunAsync("orders", null, Admin);
    }

    // ------------------------------------------------------------------ runs

    [Fact]
    public async Task StartRun_QueuesARunOfThePublishedVersionWithTheTriggerPayload_AndWakesTheWorker()
    {
        var (t, flow) = await Published(new Harness(), "orders", Simple(J("""{"region":"eu"}""")));
        var runId = await t.Service.StartRunAsync("orders", new FlowRunRequest { Input = J("""{"id":7}""") }, User("flows:run"));
        var run = (await t.Store.GetRunAsync(runId))!;
        Assert.Equal((flow.Id, "orders", 1, "queued", 0, null, null, false), (run.FlowId, run.FlowName, run.FlowVersion, run.Status, run.Hops, run.DedupKey, run.DraftDefinition, run.CancelRequested));
        SameJson("""{"id":7}""", run.Input);
        SameJson("""{"kind":"manual","input":{"id":7},"data":{"id":7},"by":{"userId":"u1","userName":"alice"}}""", run.Trigger);
        Assert.Equal(new FlowStartedBy("u1", "alice"), run.StartedBy);
        Assert.Matches("^[0-9a-f-]{36}$", run.CorrelationId);
        SameJson("""{"region":"eu"}""", run.State["vars"]);
        SameJson("{}", run.State["steps"]);
        SameJson("{}", run.State["visits"]);
        Assert.Equal(0, (int)run.State["stepCount"]!);
        Assert.Single((JsonArray)run.State["tokens"]!);
        Assert.Equal(1, t.Queued);
        var second = await t.Service.StartRunAsync("orders", null, Admin);
        Assert.NotEqual(run.CorrelationId, (await t.Store.GetRunAsync(second))?.CorrelationId);
        SameJson("{}", (await t.Store.GetRunAsync(second))?.Input);
    }

    [Fact]
    public async Task StartRun_NeedsAPublishedVersion_ExceptForADraftRun()
    {
        var (t, _) = await Made();
        await Fails(t.Service.StartRunAsync("orders", null, Admin), 400, "not_published");
        var runId = await t.Service.StartRunAsync("orders", new FlowRunRequest { Draft = true }, Admin);
        var run = await t.Store.GetRunAsync(runId);
        Assert.Equal((0, "queued"), (run!.FlowVersion, run.Status));
    }

    [Fact]
    public async Task ADraftRun_KeepsACopyOfTheDraft_AndNeedsFlowsEdit()
    {
        var (t, _) = await Published();
        await t.Service.SaveDraftAsync(Admin, "orders", new FlowSaveRequest { Definition = Simple(J("""{"draft":true}""")), ExpectedRevision = 1 });
        await Fails(t.Service.StartRunAsync("orders", new FlowRunRequest { Draft = true }, User("flows:run")), 403, "forbidden");
        var runId = await t.Service.StartRunAsync("orders", new FlowRunRequest { Draft = true }, User("flows:run", "flows:edit"));
        await t.Service.SaveDraftAsync(Admin, "orders", new FlowSaveRequest { Definition = Simple(J("""{"draft":"changed"}""")), ExpectedRevision = 2 });
        var run = (await t.Store.GetRunAsync(runId))!;
        SameJson("""{"draft":true}""", run.DraftDefinition!["variables"]);
        SameJson("""{"draft":true}""", run.State["vars"]);
        SameJson("""{"draft":true}""", (await t.Service.RunAsync(Admin, runId)).Definition!["variables"]);
    }

    [Fact]
    public async Task StartRun_CanPinAnOlderVersion_AndAnswersNotFoundForOneThatDoesNotExist()
    {
        var (t, _) = await Published();
        await t.Service.SaveDraftAsync(Admin, "orders", new FlowSaveRequest { Definition = Simple(J("""{"v":2}""")), ExpectedRevision = 1 });
        await t.Service.PublishAsync(Admin, "orders");
        var runId = await t.Service.StartRunAsync("orders", new FlowRunRequest { Version = 1 }, Admin);
        Assert.Equal(1, (await t.Store.GetRunAsync(runId))?.FlowVersion);
        Assert.Null((await t.Service.RunAsync(Admin, runId)).Definition!["variables"]);
        await Fails(t.Service.StartRunAsync("orders", new FlowRunRequest { Version = 9 }, Admin), 404, "not_found");
        // The run of version 1 is not changed by publishing version 3
        await t.Service.SaveDraftAsync(Admin, "orders", new FlowSaveRequest { Definition = Simple(J("""{"v":3}""")), ExpectedRevision = 2 });
        await t.Service.PublishAsync(Admin, "orders");
        Assert.Null((await t.Service.RunAsync(Admin, runId)).Definition!["variables"]);
    }

    [Fact]
    public async Task StartRun_ChecksTheInputAgainstTheManualTriggerInputSchema_NamingTheField()
    {
        var schema = J("""{"type":"object","required":["id"],"properties":{"id":{"type":"integer","minimum":1},"mode":{"type":"string","enum":["a","b"]}}}""");
        var definition = Simple();
        ((JsonObject)definition["nodes"]![0]!)["config"] = new JsonObject { ["inputSchema"] = schema };
        var (t, _) = await Published(new Harness(), "orders", definition);
        await Fails(t.Service.StartRunAsync("orders", null, Admin), 400, "invalid_input", "id");
        await Fails(t.Service.StartRunAsync("orders", new FlowRunRequest { Input = J("""{"id":"x"}""") }, Admin), 400, "invalid_input", "id");
        await Fails(t.Service.StartRunAsync("orders", new FlowRunRequest { Input = J("""{"id":0}""") }, Admin), 400, "invalid_input", "id");
        await Fails(t.Service.StartRunAsync("orders", new FlowRunRequest { Input = J("""{"id":1,"mode":"z"}""") }, Admin), 400, "invalid_input", "mode");
        await t.Service.StartRunAsync("orders", new FlowRunRequest { Input = J("""{"id":1,"mode":"a","extra":true}""") }, Admin);
    }

    [Fact]
    public async Task OverlapSkip_AnswersFlowBusy_WhileMaxConcurrentRunsRunsAreUnfinished()
    {
        var (t, flow) = await Published(new Harness(), "orders", Simple(limits: J("""{"maxConcurrentRuns":2,"overlap":"skip"}""")));
        await t.Service.StartRunAsync("orders", null, Admin);
        await t.Service.StartRunAsync("orders", null, Admin);
        await Fails(t.Service.StartRunAsync("orders", null, Admin), 409, "flow_busy");
        Assert.Equal(2, await t.Store.UnfinishedRunCountAsync(flow.Id));
    }

    [Fact]
    public async Task OverlapQueue_QueuesRunsUpToMaxQueued_ThenAnswersFlowBusy()
    {
        var (t, flow) = await Published(new Harness(), "orders", Simple(limits: J("""{"maxConcurrentRuns":1,"maxQueued":3}""")));
        for (var i = 0; i < 3; i++) await t.Service.StartRunAsync("orders", null, Admin);
        Assert.Equal(3, await t.Store.QueuedRunCountAsync(flow.Id));
        await Fails(t.Service.StartRunAsync("orders", null, Admin), 409, "flow_busy");
    }

    [Fact]
    public async Task Runs_ListsNewestFirst_FilteredByFlowStatusAndDates_AndChecksItsParameters()
    {
        var (t, flow) = await Published();
        await Published(t, "other");
        var a = await t.Service.StartRunAsync("orders", null, Admin);
        var b = await t.Service.StartRunAsync("other", null, Admin);
        var c = await t.Service.StartRunAsync("orders", null, Admin);
        Assert.Equal([c, b, a], (await t.Service.RunsAsync(Admin)).Items.Select(r => r.Id));
        Assert.Equal([c, a], (await t.Service.RunsAsync(Admin, new FlowQuery { Flow = "orders" })).Items.Select(r => r.Id));
        Assert.Equal(2, (await t.Service.RunsAsync(Admin, new FlowQuery { Flow = flow.Id })).Total);
        Assert.Equal(0, (await t.Service.RunsAsync(Admin, new FlowQuery { Status = "completed" })).Total);
        Assert.Equal(3, (await t.Service.RunsAsync(Admin, new FlowQuery { Status = "queued,running" })).Total);
        Assert.Equal(0, (await t.Service.RunsAsync(Admin, new FlowQuery { From = "2999-01-01T00:00:00Z" })).Total);
        await Fails(t.Service.RunsAsync(Admin, new FlowQuery { Status = "bogus" }), 400, "invalid_field", "status");
        await Fails(t.Service.RunsAsync(Admin, new FlowQuery { From = "yesterday" }), 400, "invalid_field", "from");
        // a value that names no flow is used as a flow id (contract 25, review of 2026-12-26): an empty page, not 404
        Assert.Equal(0, (await t.Service.RunsAsync(Admin, new FlowQuery { Flow = "nope" })).Total);
    }

    [Fact]
    public async Task Run_AnswersTheRunWithoutItsClaim_AndTheDefinitionItRuns_StepsArePagedBySeq()
    {
        var (t, _) = await Published();
        var runId = await t.Service.StartRunAsync("orders", null, Admin);
        var view = await t.Service.RunAsync(Admin, runId);
        Assert.True(FlowExpression.DeepEqual((await t.Service.VersionAsync(Admin, "orders", 1)).Definition, view.Definition));
        Assert.DoesNotContain(typeof(FlowRunView).GetProperties(), p => p.Name is "ClaimToken" or "LeaseUntil" or "DraftDefinition");
        var steps = await t.Service.StepsAsync(Admin, runId);
        Assert.Equal((0, 0), (steps.Items.Count, steps.Total));
        await Fails(t.Service.RunAsync(Admin, "nope"), 404, "not_found");
        await Fails(t.Service.StepsAsync(Admin, "nope"), 404, "not_found");
    }

    [Fact]
    public async Task Cancel_SetsCancelRequested_AndAnswersNotCancellableForAFinishedRun()
    {
        var (t, _) = await Published();
        var runId = await t.Service.StartRunAsync("orders", null, Admin);
        await t.Service.CancelAsync(Admin, runId);
        Assert.True((await t.Store.GetRunAsync(runId))?.CancelRequested);
        var done = await FinishedRun(t, "completed");
        await Fails(t.Service.CancelAsync(Admin, done.Id), 400, "not_cancellable");
        await Fails(t.Service.CancelAsync(Admin, "nope"), 404, "not_found");
    }

    private static async Task<FlowRunRecord> FinishedRun(Harness t, string status, Func<FlowRunRecord, FlowRunRecord>? over = null)
    {
        var runId = await t.Service.StartRunAsync("orders", null, Admin);
        var claimed = (await t.Store.ClaimRunsAsync("2999-01-01T00:00:00.000Z", 10, new FlowClaim("tk", "2999-01-01T00:01:00.000Z"), _ => 100)).First(r => r.Id == runId);
        var run = claimed with { Status = status, CompletedAt = "2026-12-24T12:00:00.000Z", ClaimToken = null, LeaseUntil = null };
        if (over != null) run = over(run);
        await t.Store.SaveRunAsync(run, "tk");
        return run;
    }

    [Fact]
    public async Task Retry_PutsAFailedRunBackToQueued_WithItsTokenOnTheFailedNode_Attempt1AndANewVisit()
    {
        var (t, _) = await Published();
        var failed = await FinishedRun(t, "failed", r => r with
        {
            Error = J("""{"code":"step_error","message":"boom","nodeId":"set"}"""),
            State = J("""{"tokens":[],"vars":{"x":1},"steps":{"set":{"error":{"code":"step_error","message":"boom"}},"other":{"output":5}},"visits":{"set":2,"other":1},"stepCount":3}"""),
        });
        var before = t.Queued;
        await t.Service.RetryAsync(Admin, failed.Id);
        var run = (await t.Store.GetRunAsync(failed.Id))!;
        Assert.Equal(("queued", null, null, null), (run.Status, run.Error, run.CompletedAt, run.ClaimToken));
        var tokens = (JsonArray)run.State["tokens"]!;
        Assert.Single(tokens);
        Assert.Equal(("set", 3, 1), ((string)tokens[0]!["nodeId"]!, (int)tokens[0]!["visit"]!, (int)tokens[0]!["attempt"]!));
        SameJson("""{"other":{"output":5}}""", run.State["steps"]);
        SameJson("""{"x":1}""", run.State["vars"]);
        Assert.Equal(3, (int)run.State["stepCount"]!);
        Assert.Equal(before + 1, t.Queued);
    }

    [Fact]
    public async Task Retry_AlsoTakesATimedOutRun_AndAnswersNotRetryableForCompletedCancelledAndRunningOnes()
    {
        var (t, _) = await Published();
        var timedOut = await FinishedRun(t, "timed_out", r => r with
        {
            Error = J("""{"code":"run_timeout","message":"too long"}"""),
            State = J("""{"tokens":[{"id":"t","nodeId":"set","visit":1,"attempt":1}],"vars":{},"steps":{},"visits":{"set":1},"stepCount":1}"""),
        });
        await t.Service.RetryAsync(Admin, timedOut.Id);
        var token = (await t.Store.GetRunAsync(timedOut.Id))!.State["tokens"]![0]!;
        Assert.Equal(("set", 2, 1), ((string)token["nodeId"]!, (int)token["visit"]!, (int)token["attempt"]!));
        foreach (var status in new[] { "completed", "cancelled" }) await Fails(t.Service.RetryAsync(Admin, (await FinishedRun(t, status)).Id), 400, "not_retryable");
        var runId = await t.Service.StartRunAsync("orders", null, Admin);
        await Fails(t.Service.RetryAsync(Admin, runId), 400, "not_retryable");
        await Fails(t.Service.RetryAsync(Admin, "nope"), 404, "not_found");
    }

    // ------------------------------------------------------------------ permissions

    [Fact]
    public async Task EveryMethod_NamesThePermissionItNeeds_With403Forbidden()
    {
        var (t, _) = await Published();
        var runId = await t.Service.StartRunAsync("orders", null, Admin);
        var nobody = User();
        var calls = new List<(string Permission, Func<Task> Call)>
        {
            ("flows:read", () => t.Service.ListAsync(nobody)),
            ("flows:read", () => t.Service.GetAsync(nobody, "orders")),
            ("flows:read", () => t.Service.ValidateAsync(nobody, "orders")),
            ("flows:read", () => t.Service.VersionsAsync(nobody, "orders")),
            ("flows:read", () => t.Service.VersionAsync(nobody, "orders", 1)),
            ("flows:read", () => t.Service.RunsAsync(nobody)),
            ("flows:read", () => t.Service.RunAsync(nobody, runId)),
            ("flows:read", () => t.Service.StepsAsync(nobody, runId)),
            ("flows:read", () => Task.Run(() => t.Service.StepCatalog(nobody))),
            ("flows:edit", () => t.Service.CreateAsync(nobody, new FlowCreateRequest { Name = "x" })),
            ("flows:edit", () => t.Service.SaveDraftAsync(nobody, "orders", new FlowSaveRequest { ExpectedRevision = 1 })),
            ("flows:edit", () => t.Service.RemoveAsync(nobody, "orders")),
            ("flows:edit", () => t.Service.DuplicateAsync(nobody, "orders", new FlowDuplicateRequest { Name = "x" })),
            ("flows:edit", () => t.Service.RestoreAsync(nobody, "orders", 1)),
            ("flows:publish", () => t.Service.PublishAsync(nobody, "orders")),
            ("flows:publish", () => t.Service.SetEnabledAsync(nobody, "orders", true)),
            ("flows:run", () => t.Service.StartRunAsync("orders", null, nobody)),
            ("flows:run", () => t.Service.CancelAsync(nobody, runId)),
            ("flows:run", () => t.Service.RetryAsync(nobody, runId)),
            ("flows:admin", () => t.Service.PruneRunsAsync(nobody, TimeSpan.FromDays(1))),
        };
        foreach (var (permission, call) in calls)
        {
            var err = await Assert.ThrowsAsync<FlowsException>(call);
            Assert.Equal((403, "forbidden", $"requires {permission}"), (err.Status, err.Code, err.Message));
            SameJson($$"""{"permission":"{{permission}}"}""", err.Details);
        }
        Assert.Empty(t.Audits.Where(a => a.Event is not ("flows.create" or "flows.publish" or "flows.run")));
    }

    [Fact]
    public async Task ACallerWithOnlyTheOnePermission_CanDoExactlyThat()
    {
        var (t, _) = await Published();
        Assert.Equal(1, (await t.Service.ListAsync(User("flows:read"))).Total);
        await t.Service.StartRunAsync("orders", null, User("flows:run"));
        await t.Service.CreateAsync(User("flows:edit"), new FlowCreateRequest { Name = "mine" });
        await t.Service.SetEnabledAsync(User("flows:publish"), "orders", true);
    }

    // ------------------------------------------------------------------ events and audit

    [Fact]
    public async Task EveryChange_PublishesItsFlowEvent_SourceFlowsAudienceFlowsRead_AndWritesItsAuditEntry()
    {
        var t = new Harness();
        var created = await t.Service.CreateAsync(Admin, new FlowCreateRequest { Name = "orders", Definition = Simple() });
        await t.Service.SaveDraftAsync(Admin, "orders", new FlowSaveRequest { Title = "T", ExpectedRevision = 1 });
        await t.Service.PublishAsync(Admin, "orders", "n");
        await t.Service.SetEnabledAsync(Admin, "orders", true);
        await t.Service.SetEnabledAsync(Admin, "orders", false);
        await t.Service.RestoreAsync(Admin, "orders", 1);
        await t.Service.DuplicateAsync(Admin, "orders", new FlowDuplicateRequest { Name = "copy" });
        var runId = await t.Service.StartRunAsync("orders", null, Admin);
        await t.Service.CancelAsync(Admin, runId);
        await t.Service.RemoveAsync(Admin, "orders", force: true);
        var events = t.Events.Events.ToList();
        Assert.Equal(["flow:created", "flow:updated", "flow:published", "flow:enabled", "flow:disabled", "flow:updated", "flow:created", "flow:deleted"], events.Select(e => e.Type));
        Assert.All(events, e => Assert.Equal(("flows", "flows:read"), (e.Source, e.Audience.Permission)));
        Assert.Equal([created.Id, "orders"], [events[0].Data["flowId"], events[0].Data["name"]]);
        Assert.Equal(2, events[0].Data.Count);
        Assert.Equal(1, Convert.ToInt32(events[2].Data["version"]));
        Assert.Equal(3, events[2].Data.Count);
        Assert.Equal(2, events[7].Data.Count);
        Assert.Equal(["flows.create", "flows.update", "flows.publish", "flows.enable", "flows.disable", "flows.restore", "flows.create", "flows.run", "flows.run.cancel", "flows.delete"], t.Audits.Select(a => a.Event));
        Assert.All(t.Audits, a => Assert.Equal(("alice", "alice"), (a.Username, a.Actor)));
        Assert.Equal("flow:orders", t.Audits[0].Target);
        Assert.Equal(1, Convert.ToInt32(t.Audits[2].Properties!["version"]));
    }

    [Fact]
    public async Task TheSourceOfTheEvents_IsFlows()
    {
        var t = new Harness();
        await t.Service.CreateAsync(Admin, new FlowCreateRequest { Name = "x" });
        var seen = Assert.Single(t.Events.Events);
        Assert.Equal(("flow:created", "flows", "flows:read"), (seen.Type, seen.Source, seen.Audience.Permission));
    }

    [Fact]
    public async Task ReadsRefusedChangesAndFailedValidations_PublishAndAuditNothing()
    {
        var (t, _) = await Made();
        t.Events.Events.Clear();
        t.Audits.Clear();
        await t.Service.GetAsync(Admin, "orders");
        await t.Service.ListAsync(Admin);
        await t.Service.ValidateAsync(Admin, "orders");
        await Fails(t.Service.SaveDraftAsync(Admin, "orders", new FlowSaveRequest { ExpectedRevision = 9 }), 409, "conflict");
        await Fails(t.Service.CreateAsync(Admin, new FlowCreateRequest { Name = "orders" }), 409, "name_taken");
        await Fails(t.Service.SetEnabledAsync(Admin, "orders", true), 400, "not_published");
        Assert.Empty(t.Events.Events);
        Assert.Empty(t.Audits);
    }

    [Fact]
    public async Task AFailingAudit_DoesNotFailTheChange()
    {
        var t = new Harness();
        var service = new FlowsService(new FlowsServiceOptions
        {
            Store = t.Store, Registry = t.Registry, EventBus = t.Bus, HasPermission = _ => true, Audit = (_, _) => Task.FromException(new InvalidOperationException("down")),
        });
        Assert.Equal("ok", (await service.CreateAsync(Admin, new FlowCreateRequest { Name = "ok" })).Name);
    }

    [Fact]
    public async Task AFailingEventBus_FailsTheChangeAfterItWasSaved_AsNodeDoesNotCatchIt()
    {
        var t = new Harness();
        var service = new FlowsService(new FlowsServiceOptions { Store = t.Store, Registry = t.Registry, EventBus = new ThrowingBus(), HasPermission = _ => true });
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateAsync(Admin, new FlowCreateRequest { Name = "ok" }));
        Assert.Equal("down", error.Message);
        Assert.NotNull(await t.Store.GetFlowAsync("ok"));
    }

    private sealed class ThrowingBus : IQdEventBus
    {
        public Task PublishAsync(string type, object? data = null, QdEventAudience? audience = null, CancellationToken cancellationToken = default) =>
            Task.FromException(new InvalidOperationException("down"));

        public IDisposable Subscribe(string pattern, Func<QdEvent, CancellationToken, Task> handler) => new Nothing();

        private sealed class Nothing : IDisposable
        {
            public void Dispose()
            {
            }
        }
    }

    // ------------------------------------------------------------------ step catalog

    [Fact]
    public void StepCatalog_ListsTheTypes_AndRegisterStepAddsAPluginStep()
    {
        var t = new Harness();
        Assert.Contains(t.Service.StepCatalog(Admin), s => s.Type == "control.set" && s.Plugin == "flows");
        t.Service.RegisterStep(new FlowStepType { Type = "demo.hello", Title = "Hello", Group = "demo", Ports = ["out"], ConfigSchema = J("""{"type":"object"}""") }, "demo");
        var hello = t.Service.StepCatalog(Admin).First(s => s.Type == "demo.hello");
        Assert.Equal(("demo", "Hello"), (hello.Plugin, hello.Title));
    }

    // ------------------------------------------------------------------ errors

    [Fact]
    public void FlowsErrors_ToBodyIsErrorMessageAndFieldPlusTheDetailsOfTheCode()
    {
        SameJson("""{"error":"invalid_field","message":"bad","field":"name"}""", FlowsException.InvalidField("name", "bad").ToBody());
        Assert.Equal(3, (int)FlowsException.HasActiveRuns(3).ToBody()["runs"]!);
        Assert.Equal(4, (int)FlowsException.Conflict(4).ToBody()["draftRevision"]!);
        var notFound = FlowsException.NotFound("flow");
        Assert.Equal((404, "not_found", "flow not found"), (notFound.Status, notFound.Code, notFound.Message));
        Assert.Equal((409, "code_flow"), (FlowsException.CodeFlow().Status, FlowsException.CodeFlow().Code));
        Assert.Equal((400, "not_cancellable"), (FlowsException.NotCancellable().Status, FlowsException.NotCancellable().Code));
        Assert.Equal((400, "not_retryable"), (FlowsException.NotRetryable().Status, FlowsException.NotRetryable().Code));
        var input = FlowsException.InvalidInput("id", "x");
        Assert.Equal((400, "invalid_input", "id"), (input.Status, input.Code, input.Field));
        Assert.Equal((409, "flow_busy"), (FlowsException.FlowBusy("x").Status, FlowsException.FlowBusy("x").Code));
        Assert.Equal((400, "nothing_to_publish"), (FlowsException.NothingToPublish().Status, FlowsException.NothingToPublish().Code));
        Assert.Equal((400, "not_published"), (FlowsException.NotPublished().Status, FlowsException.NotPublished().Code));
        SameJson("""["a","b"]""", FlowsException.PermissionEscalation(["a", "b"]).ToBody()["permissions"]);
        SameJson("[]", FlowsException.InvalidDefinition([]).ToBody()["issues"]);
        var taken = FlowsException.NameTaken("x");
        Assert.Equal((409, "name_taken", "name"), (taken.Status, taken.Code, taken.Field));
    }

    // ------------------------------------------------------------------ beyond Node's file: the .NET service surface

    [Fact]
    public async Task PruneRuns_RemovesFinishedRunsOlderThanTheGivenTime_AndNeedsAtLeastOneMinute()
    {
        var (t, _) = await Published();
        await FinishedRun(t, "completed");
        await Fails(t.Service.PruneRunsAsync(Admin, TimeSpan.FromSeconds(30)), 400, "invalid_field", "older");
        Assert.Equal(0, await t.Service.PruneRunsAsync(Admin, TimeSpan.FromMinutes(5)));
        t.Time.Advance(TimeSpan.FromDays(400));
        Assert.Equal(1, await t.Service.PruneRunsAsync(Admin, TimeSpan.FromDays(30)));
        Assert.Contains(t.Audits, a => a.Event == "flows.runs.prune" && a.Target == "flows");
    }

    [Fact]
    public async Task WaitForRun_ReturnsAtOnceForAFinishedRun_AndGivesUpWithTheRunAfterTheTimeout()
    {
        var (t, _) = await Published();
        t.Time.AutoAdvance = TimeSpan.Zero;
        var done = await FinishedRun(t, "completed");
        Assert.Equal("completed", (await t.Service.WaitForRunAsync(Admin, done.Id)).Status);
        var runId = await t.Service.StartRunAsync("orders", null, Admin);
        var waiting = t.Service.WaitForRunAsync(Admin, runId, new FlowWaitOptions { Timeout = TimeSpan.FromSeconds(10), Poll = TimeSpan.FromSeconds(1) });
        for (var i = 0; i < 20 && !waiting.IsCompleted; i++)
        {
            await Task.Delay(10);
            t.Time.Advance(TimeSpan.FromSeconds(1));
        }
        Assert.Equal("queued", (await waiting.WaitAsync(TimeSpan.FromSeconds(5))).Status);
    }

    [Fact]
    public async Task WaitForRun_SeesTheRunFinish_AndStopsWhenCancelled()
    {
        var (t, _) = await Published();
        t.Time.AutoAdvance = TimeSpan.Zero;
        var runId = await t.Service.StartRunAsync("orders", null, Admin);
        using var cancel = new CancellationTokenSource();
        var waiting = t.Service.WaitForRunAsync(Admin, runId, new FlowWaitOptions { Poll = TimeSpan.FromSeconds(1) }, cancel.Token);
        await Task.Delay(50);
        Assert.False(waiting.IsCompleted);
        await cancel.CancelAsync();
        Assert.Equal("queued", (await waiting.WaitAsync(TimeSpan.FromSeconds(5))).Status);
    }

    [Fact]
    public async Task Stable_ComparesStructurally_WithSortedKeys()
    {
        await Task.CompletedTask;
        Assert.Equal(FlowsService.Stable(J("""{"b":1,"a":[1,{"d":2,"c":3}]}""")), FlowsService.Stable(J("""{"a":[1,{"c":3,"d":2}],"b":1.0}""")));
        Assert.NotEqual(FlowsService.Stable(J("""{"a":[1,2]}""")), FlowsService.Stable(J("""{"a":[2,1]}""")));
    }

    [Fact]
    public void TriggerOfAndLimitsOf_ReadTheColumnsOfADefinition()
    {
        Assert.Equal(new FlowTrigger("trigger.event", "a:b", "data.x > 1"), FlowsService.TriggerOf(J("""{"nodes":[{"id":"trigger","type":"trigger.event","config":{"event":"a:b","filter":"data.x > 1","cron":""}}]}""")));
        Assert.Equal(new FlowTrigger(), FlowsService.TriggerOf(J("""{"nodes":[]}""")));
        Assert.Equal(new FlowLimitColumns(), FlowsService.LimitsOf(Simple()));
        Assert.Equal(new FlowLimitColumns(2, "skip", 7), FlowsService.LimitsOf(Simple(limits: J("""{"maxConcurrentRuns":2,"overlap":"skip","maxQueued":7}"""))));
    }

    [Fact]
    public void EvaluateMatchesAndCheckExpression_UseTheFlowsLanguage()
    {
        var t = new Harness();
        var context = J("""{"data":{"total":120}}""");
        SameJson("120", t.Service.Evaluate("data.total", context));
        Assert.True(t.Service.Matches("data.total > 100", context));
        Assert.False(t.Service.Matches("data.total > 200", context));
        Assert.Null(t.Service.CheckExpression("data.total > 1"));
        Assert.NotNull(t.Service.CheckExpression("data.total >"));
    }

    [Fact]
    public void StepKindAndCheckStepConfig_DescribeAStepTypeForAJob()
    {
        var t = new Harness();
        var kind = t.Service.StepKind("action.command")!;
        Assert.Equal((true, "Run a command"), (kind.Available, kind.Title));
        Assert.Equal(["out"], kind.Ports);
        Assert.Equal(["commands:execute"], kind.RequiredPermissions);
        Assert.Null(t.Service.StepKind("nope.nothing"));
        Assert.Empty(t.Service.CheckStepConfig("action.command", J("""{"command":"echo hi"}""")));
        Assert.Contains(t.Service.CheckStepConfig("action.command", new JsonObject()), p => p.Field == "command");
        Assert.Empty(t.Service.CheckStepConfig("nope.nothing", new JsonObject()));
    }

    [Fact]
    public async Task RunStep_RunsOneStepOutsideAFlow_AsTheCaller()
    {
        var t = new Harness();
        FlowStepContext? seen = null;
        t.Service.RegisterStep(new FlowStepType
        {
            Type = "demo.echo", Title = "Echo", Group = "demo", ConfigSchema = J("""{"type":"object","properties":{"text":{"type":"string"}}}"""), RequiredPermissions = ["demo:use"],
            Execute = (ctx, _) =>
            {
                seen = ctx;
                return Task.FromResult(FlowStepResult.Next("out", ctx.Config["text"]!.DeepClone()));
            },
        }, "demo");
        t.Service.RegisterStep(new FlowStepType
        {
            Type = "demo.boom", Title = "Boom", Group = "demo", ConfigSchema = J("""{"type":"object"}"""),
            Execute = (_, _) => throw new FlowStepException("boom", "it broke"),
        }, "demo");
        t.Service.RegisterStep(new FlowStepType { Type = "demo.wait", Title = "Wait", Group = "demo", ConfigSchema = J("""{"type":"object"}"""), Execute = (_, _) => Task.FromResult(FlowStepResult.Wait("2999-01-01T00:00:00.000Z")) }, "demo");

        var job = new QdPrincipal("job1", "job:nightly", ["demo:use"]);
        var output = await t.Service.RunStepAsync("demo.echo", J("""{"text":"hi"}"""), job, new FlowStepRunOptions { Label = "run-1" });
        Assert.Equal("hi", (string)output!);
        Assert.Equal(("job:nightly", "run-1", "demo.echo", 0), (seen!.Caller.UserName, seen.RunId, seen.NodeId, seen.Flow.Version));
        Assert.Equal("job", (string)seen.Context.Trigger!["kind"]!);
        Assert.StartsWith("job:nightly:", seen.IdempotencyKey);

        async Task<FlowStepException> Refused(string type, JsonObject config, QdPrincipal who) => await Assert.ThrowsAsync<FlowStepException>(() => t.Service.RunStepAsync(type, config, who));
        Assert.Equal("step_unavailable", (await Refused("nope.nothing", new JsonObject(), job)).Code);
        Assert.Equal("config_error", (await Refused("control.if", J("""{"condition":"true"}"""), job)).Code);
        Assert.Equal("permission_denied", (await Refused("demo.echo", J("""{"text":"x"}"""), new QdPrincipal("u", "u", []))).Code);
        Assert.Equal("config_error", (await Refused("demo.echo", J("""{"text":5}"""), job)).Code);
        Assert.Equal("boom", (await Refused("demo.boom", new JsonObject(), job)).Code);
        Assert.Equal("config_error", (await Refused("demo.wait", new JsonObject(), job)).Code);
    }
}
