using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Config;
using Qodalis.Server.Events;
using Qodalis.Server.Extensions;
using Qodalis.Server.Parameters;
using ParameterList = Qodalis.Server.Parameters.Parameters;
using Qodalis.Server.Plugin.Messaging;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Tests.Config;
using Xunit;

namespace Qodalis.Server.Tests.Settings;

/// <summary>
/// Choices for flow step inputs, parameters and page filters (spec 3c): the providers of every plugin, the step catalog's <c>choices</c> and <c>secrets</c>, the jobs kinds and
/// the <c>select</c> parameter with a provider (the counterpart of server-node <c>choices-in-flows.test.ts</c>).
/// </summary>
public sealed class ChoicesInFlowsTests
{
    private static QdConfigChoiceRequest As(string? q, Dictionary<string, string>? parameters, string? userId, params string[] permissions) =>
        new() { Q = q, Params = parameters ?? [], Caller = QdConfigContext.For(new QdConfigCaller(userId, userId ?? "tester", permissions), "api") };

    private static Task<QdConfigChoicePage> List(IServiceProvider services, string id, string[] permissions, string? q = null, Dictionary<string, string>? p = null, string? userId = null) =>
        services.GetRequiredService<QdConfigChoices>().ListAsync(id, As(q, p, userId, permissions));

    private static string[] Values(QdConfigChoicePage page) => [.. page.Items.Select(i => i.Value)];

    // ── core: event-types ─────────────────────────────────────────────────

    [Fact]
    public async Task EventTypes_ListsTheCatalogAndTheCustomTypes_NeverTheInternalOnes_QSearches_ATypeOfAPermissionOnlyForItsHolders()
    {
        QdBuilder? builder = null;
        await using var host = await ConfigTestHost.StartAsync(qd =>
        {
            builder = qd;
            qd.EventCatalog.ReplaceSource("test", [new QdEventDeclaration("test:secret.thing", "For admins", "Test", Audience: QdEventAudienceSpec.WithPermission("test:admin"))]);
        });
        // the custom types of the store are read when the host starts: declared now, as an administrator does at runtime
        builder!.EventCatalog.ReplaceSource(QdEventCatalog.CustomSource, [new QdEventDeclaration("app:order.placed", "An order", "Custom", Audience: QdEventAudienceSpec.Authenticated)]);
        var all = await List(host.Host.Services, "event-types", ["events:read"]);
        Assert.NotEmpty(all.Items);
        var internals = builder!.EventCatalog.All().Where(e => e.Audience.Kind == QdEventAudienceKind.Internal).Select(e => e.Type).ToList();
        Assert.NotEmpty(internals);
        foreach (var type in internals) Assert.DoesNotContain(type, Values(all));
        var found = await List(host.Host.Services, "event-types", [], "order.placed");
        Assert.Equal(["app:order.placed"], Values(found));
        Assert.Equal("custom", found.Items[0].Badge);
        Assert.Empty((await List(host.Host.Services, "event-types", [], "secret.thing")).Items);
        Assert.Equal(["test:secret.thing"], Values(await List(host.Host.Services, "event-types", ["test:admin"], "secret.thing")));
    }

    // ── the step catalog and the jobs kinds ───────────────────────────────

    private static async Task<JobsHost> StartJobsAsync() => await JobsHost.StartAsync(new JobsHostOptions
    {
        Flows = true,
        Configure = qd => qd.AddMessaging(o => o.AddTemplate(new TemplateDefault("welcome", "email", "Hello", "en", "Hi"))),
    });

    [Fact]
    public async Task TheStepCatalog_CarriesSecretsTrueOnTheStepsThatDeclareIt_AndChoicesInTheSchemas()
    {
        await using var h = await StartJobsAsync();
        var res = await h.Get("/steps", JobsHost.User("ann", "flows:read"), prefix: "/api/v1/qd/flows");
        Assert.Equal(200, res.Code);
        var steps = res.Body!.AsArray();
        JsonNode By(string type) => steps.Single(s => (string?)s!["type"] == type)!;
        foreach (var type in new[] { "action.http", "action.command", "messaging.send" }) Assert.True((bool?)By(type)["secrets"], type);
        foreach (var type in new[] { "control.if", "trigger.event", "jobs.trigger" }) Assert.Null(By(type)["secrets"]);
        JsonNode P(string type, string key) => By(type)["configSchema"]!["properties"]![key]!;
        Assert.Equal("""{"provider":"event-types","allowCustom":true}""", P("trigger.event", "event")["choices"]!.ToJsonString());
        Assert.Equal("event-type", (string?)P("trigger.event", "event")["format"]);
        Assert.Equal("time-zones", (string?)P("trigger.schedule", "timeZone")["choices"]!["provider"]);
        Assert.Equal("""{"provider":"flows"}""", P("control.subflow", "flow")["choices"]!.ToJsonString());
        Assert.Equal("event-types", (string?)P("control.waitForEvent", "event")["choices"]!["provider"]);
        Assert.Equal("event-types", (string?)P("action.publishEvent", "event")["choices"]!["provider"]);
        Assert.Equal("""{"provider":"permissions","allowCustom":true}""", P("action.notify", "requiredPermission")["choices"]!.ToJsonString());
        Assert.Equal("""{"provider":"jobs"}""", P("jobs.trigger", "job")["choices"]!.ToJsonString());
        Assert.Equal("messaging.templates", (string?)P("messaging.send", "template")["choices"]!["provider"]);
        Assert.Equal("""{"provider":"flows.cache-namespaces"}""", P("cache.invalidate", "namespace")["choices"]!.ToJsonString());
    }

    [Fact]
    public async Task TheJobsKinds_CarrySecretsForCommandHttpAndTheSecretReadingSteps_FormatKeywordsStay()
    {
        await using var h = await StartJobsAsync();
        var res = await h.Get("/schema", JobsHost.User("ann", "jobs:read"), prefix: "/api/v1/qd/jobs/definitions");
        Assert.Equal(200, res.Code);
        var kinds = res.Body!["kinds"]!.AsArray();
        JsonNode Kind(string type) => kinds.Single(k => (string?)k!["type"] == type)!;
        foreach (var type in new[] { "command", "http", "messaging.send" }) Assert.True((bool?)Kind(type)["secrets"], type);
        Assert.Null(Kind("jobs.trigger")["secrets"]);
        var job = Kind("jobs.trigger")["configSchema"]!["properties"]!["job"]!;
        Assert.Equal("job", (string?)job["format"]);
        Assert.Equal("""{"provider":"jobs"}""", job["choices"]!.ToJsonString());
    }

    // ── select parameters with choices ────────────────────────────────────

    [Fact]
    public void ASelectParameter_MayNameAProvider_NotBothOptionsAndAProvider_TheSchemaCarriesItAndAnyTextPasses()
    {
        var list = JsonNode.Parse("""[{"name":"host","type":"select","choices":{"provider":"docker.hosts"}}]""")!;
        Assert.Empty(ParameterList.Validate(list));
        var schema = ParameterList.ToSchema(list)["properties"]!["host"]!;
        Assert.Equal("string", (string?)schema["type"]);
        Assert.Equal("""{"provider":"docker.hosts"}""", schema["choices"]!.ToJsonString());
        Assert.Null(schema["enum"]);
        Assert.NotEmpty(ParameterList.Validate(JsonNode.Parse("""[{"name":"x","type":"select","options":["a"],"choices":{"provider":"jobs"}}]""")));
        Assert.NotEmpty(ParameterList.Validate(JsonNode.Parse("""[{"name":"x","type":"string","choices":{"provider":"jobs"}}]""")));
        Assert.NotEmpty(ParameterList.Validate(JsonNode.Parse("""[{"name":"x","type":"select","choices":{"provider":""}}]""")));
        Assert.Equal("anything", (string?)ParameterList.Check(list, JsonNode.Parse("""{"host":"anything"}"""))["host"]);
        Assert.Throws<ParameterValuesException>(() => ParameterList.Check(list, JsonNode.Parse("""{"host":5}""")));
        // the canonical form keeps it, after the options
        Assert.Equal("""[{"name":"host","type":"select","choices":{"provider":"docker.hosts"}}]""", ParameterList.Canonicalize((JsonArray)list).ToJsonString());
    }

    // ── flows, jobs ───────────────────────────────────────────────────────

    [Fact]
    public async Task Flows_ByName_FlowsCacheNamespacesHasFlowsStepsAndTheOption()
    {
        await using var h = await JobsHost.StartAsync(new JobsHostOptions { Flows = true, FlowsConfigure = f => f.SetSettings(() => new FlowsRuntimeSettings { CacheNamespaces = ["billing.rates"] }) });
        var def = """{"schema":1,"nodes":[{"id":"trigger","type":"trigger.manual","config":{}},{"id":"done","type":"control.end","config":{}}],"edges":[{"id":"e","from":"trigger","to":"done","port":"out"}]}""";
        var who = JobsHost.User("ann", "flows:read", "flows:edit", "flows:admin");
        Assert.Equal(201, (await h.Post("", $$"""{"name":"welcome-mail","title":"Welcome mail","definition":{{def}}}""", who, "/api/v1/qd/flows")).Code);
        Assert.Equal(201, (await h.Post("", $$"""{"name":"cleanup","definition":{{def}}}""", who, "/api/v1/qd/flows")).Code);
        var sp = h.Host.Services;
        var res = await List(sp, "flows", ["flows:read"], userId: "ann");
        Assert.Equal(["cleanup", "welcome-mail"], Values(res));
        Assert.Equal("Welcome mail", res.Items.Single(i => i.Value == "welcome-mail").Label);
        Assert.Equal(["welcome-mail"], Values(await List(sp, "flows", ["flows:read"], "wel", userId: "ann")));
        Assert.Equal(0, (await List(sp, "flows", ["commands:execute"], userId: "ann")).Total);
        Assert.Equal(["flows.steps", "billing.rates"], Values(await List(sp, "flows.cache-namespaces", ["flows:edit"])));
        Assert.Equal(0, (await List(sp, "flows.cache-namespaces", ["commands:execute"])).Total);
    }

    [Fact]
    public async Task Jobs_ById_WithTheNameAsLabel_ForJobsRead()
    {
        await using var h = await JobsHost.StartAsync(new JobsHostOptions { Flows = false });
        var created = await h.Post("", """{"definition":{"name":"nightly-sync","permissions":["commands:execute"],"run":{"type":"command","commands":["echo hi"]}}}""", JobsHost.User("ann", JobsHost.Editor));
        Assert.True(created.Code is 200 or 201, created.Body?.ToJsonString());
        var res = await List(h.Host.Services, "jobs", ["jobs:read"]);
        Assert.Contains("nightly-sync", res.Items.Select(i => i.Label));
        Assert.Equal(0, (await List(h.Host.Services, "jobs", ["commands:execute"])).Total);
    }

    // ── reports, messaging ────────────────────────────────────────────────

    [Fact]
    public async Task Reports_ByIdWithTheTitle_ReportsFormatsListsCsv_NothingWithoutReportsRead()
    {
        await using var h = await ReportsTestHost.StartAsync();
        var sp = h.Inner.Host.Services;
        var res = await List(sp, "reports", ["reports:read"], userId: "ann");
        Assert.Contains("sales", Values(res));
        Assert.Equal("Sales", res.Items.Single(i => i.Value == "sales").Label);
        Assert.Contains("csv", Values(await List(sp, "reports.formats", ["reports:read"])));
        Assert.Equal(0, (await List(sp, "reports", ["commands:execute"], userId: "ann")).Total);
        Assert.Equal(0, (await List(sp, "reports.formats", ["commands:execute"])).Total);
    }

    [Fact]
    public async Task Messaging_TemplatesAndChannels_ForWhoMaySendOrManage()
    {
        await using var h = await MessagingTestHost.StartAsync(options: o =>
        {
            o.AddTemplate(new TemplateDefault("welcome", "email", "Hello", "en", "Hi"));
            o.AddTemplate(new TemplateDefault("alert", "push", "Alert", "en", "Alert"));
        });
        var sp = h.Host.Services;
        Assert.Equal(["alert", "welcome"], Values(await List(sp, "messaging.templates", ["messaging:send"])));
        var channels = await List(sp, "messaging.channels", ["messaging:send"]);
        Assert.Equal(["email", "sms", "push", "chat"], Values(channels));
        Assert.Equal("no provider", channels.Items.Single(i => i.Value == "sms").Badge);
        Assert.Equal(0, (await List(sp, "messaging.templates", ["commands:execute"])).Total);
    }

    // ── tasks: limited to what the caller may see ─────────────────────────

    [Fact]
    public async Task Tasks_Projects_ListsTheKeysTheCallerSees_APrivateProjectOnlyToItsMembers()
    {
        await using var h = await TasksApiHost.StartAsync(d => d.Add("ann", [], ["tasks:use"]).Add("bob", [], ["tasks:use"]));
        await h.ProjectAsync("RB", "ann", isPrivate: true);
        await h.ProjectAsync("WEB", "bob");
        await h.TaskAsync("RB", "Fix the bell", "ann");
        var sp = h.Host.Services;
        string[] Keys(QdConfigChoicePage p) => [.. Values(p).Order()];
        Assert.Equal(["RB", "WEB"], Keys(await List(sp, "tasks.projects", ["tasks:use"], userId: TestTasksDirectory.IdOf("ann"))));
        Assert.Equal(["WEB"], Keys(await List(sp, "tasks.projects", ["tasks:use"], userId: TestTasksDirectory.IdOf("bob"))));
        Assert.Equal(0, (await List(sp, "tasks.projects", ["commands:execute"], userId: TestTasksDirectory.IdOf("ann"))).Total);
        Assert.Equal(["RB"], Keys(await List(sp, "tasks.projects", ["tasks:use"], "rb", userId: TestTasksDirectory.IdOf("ann"))));

        var ann = TestTasksDirectory.IdOf("ann");
        var bob = TestTasksDirectory.IdOf("bob");
        Assert.Contains("To do", Values(await List(sp, "tasks.statuses", ["tasks:use"], p: new() { ["project"] = "RB" }, userId: ann)));
        Assert.Empty((await List(sp, "tasks.statuses", ["tasks:use"], p: new() { ["project"] = "RB" }, userId: bob)).Items);
        Assert.Empty((await List(sp, "tasks.statuses", ["tasks:use"], userId: ann)).Items);
        Assert.Empty((await List(sp, "tasks.labels", ["tasks:use"], p: new() { ["project"] = "RB" }, userId: ann)).Items);
        Assert.Contains(ann, Values(await List(sp, "tasks.people", ["tasks:use"], p: new() { ["project"] = "RB" }, userId: ann)));
        Assert.Equal(["RB-1"], Values(await List(sp, "tasks.tasks", ["tasks:use"], p: new() { ["project"] = "RB" }, userId: ann)));
        Assert.Empty((await List(sp, "tasks.tasks", ["tasks:use"], p: new() { ["project"] = "RB" }, userId: bob)).Items);
    }
}
