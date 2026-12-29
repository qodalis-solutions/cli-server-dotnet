using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Plugin.Flows;

namespace Qodalis.Server.Tests;

/// <summary>The YAML routes of the flows API: schema, check, export, import (all or none, overwrite, code flows, enabled, escalation, size).</summary>
public sealed class FlowsYamlApiTests
{
    private static readonly Qodalis.Server.Security.QdPrincipal Sys = FlowsService.SystemCaller;

    private const string Hello = """
        name: hello
        title: Say hello
        trigger:
          type: manual
        steps:
          - id: greeting
            type: set
            values:
              text: "Hello, {{ coalesce(trigger.input.name, 'world') }}!"
          - id: done
            type: end
            output:
              greeting: "{{ vars.text }}"

        """;

    private static string Second(string name, string extra = "") => $"name: {name}\ntrigger:\n  type: manual\n{extra}steps:\n  - id: done\n    type: end\n";

    private static string Body(string yaml, bool? overwrite = null)
    {
        var body = new JsonObject { ["yaml"] = yaml };
        if (overwrite != null) body["overwrite"] = overwrite;
        return body.ToJsonString();
    }

    private static async Task<string[]> Names(FlowsApiHost h) =>
        [.. (await h.Service<FlowsService>().ListAsync(Sys, new FlowQuery { Size = "100" })).Items.Select(f => f.Name).Order(StringComparer.Ordinal)];

    private static readonly Dictionary<string, string[]> Users = new()
    {
        ["publisher"] = ["flows:read", "flows:edit", "flows:publish"],
        ["editor"] = ["flows:read", "flows:edit"],
        ["full"] = ["flows:read", "flows:edit", "flows:publish", "events:publish"],
        ["reader"] = ["flows:read"],
        ["nobody"] = [],
    };

    private static string Who(string name) => FlowsApiHost.User(name, Users[name]);

    [Fact]
    public async Task PostYamlCheck_ReadsAndNeverWrites_FlowsOnSuccess_ErrorsWithLineAndColumnOtherwise()
    {
        await using var h = await FlowsApiHost.StartAsync();
        var ok = (await h.Post("/yaml/check", Body(Hello))).Body!;
        Assert.Empty(ok["errors"]!.AsArray());
        Assert.Equal(("hello", "Say hello", 1), (ok["flows"]![0]!["name"]!.GetValue<string>(), ok["flows"]![0]!["title"]!.GetValue<string>(), ok["flows"]![0]!["line"]!.GetValue<int>()));
        Assert.Equal(["trigger", "greeting", "done"], ok["flows"]![0]!["definition"]!["nodes"]!.AsArray().Select(n => n!["id"]!.GetValue<string>()));
        var bad = (await h.Post("/yaml/check", Body("name: x\ntrigger:\n  type: manual\n  foo: 1\nsteps:\n  - id: a\n    type: end\n"))).Body!;
        Assert.Empty(bad["flows"]!.AsArray());
        var error = Assert.Single(bad["errors"]!.AsArray())!;
        Assert.Equal((4, 3, "unknown_key"), (error["line"]!.GetValue<int>(), error["column"]!.GetValue<int>(), error["code"]!.GetValue<string>()));
        var withDefaults = new JsonObject
        {
            ["yaml"] = "trigger:\n  type: manual\nsteps:\n  - id: a\n    type: end\n",
            ["defaults"] = new JsonObject { ["name"] = "kept", ["title"] = "Kept title" },
        };
        var defaults = (await h.Post("/yaml/check", withDefaults.ToJsonString())).Body!;
        Assert.Equal(("kept", "Kept title"), (defaults["flows"]![0]!["name"]!.GetValue<string>(), defaults["flows"]![0]!["title"]!.GetValue<string>()));
        Assert.Equal(400, (await h.Post("/yaml/check", "{}")).Code);
        Assert.Empty(await Names(h));
    }

    [Fact]
    public async Task PostYaml_WritesADefinitionOrStoredFlowsAsYaml()
    {
        await using var h = await FlowsApiHost.StartAsync();
        var service = h.Service<FlowsService>();
        await h.Post("/import", Body(Hello));
        var stored = (await h.Post("/yaml", """{"ids":["hello"]}""")).Body!["yaml"]!.GetValue<string>();
        Assert.Contains("name: hello\ntitle: Say hello\nenabled: false\ntrigger:", stored);
        var view = await service.GetAsync(Sys, "hello");
        var request = new JsonObject { ["name"] = "copy", ["title"] = "Copy", ["definition"] = view.Definition.DeepClone() };
        var given = (await h.Post("/yaml", request.ToJsonString())).Body!["yaml"]!.GetValue<string>();
        Assert.Equal(stored.Replace("name: hello\ntitle: Say hello\nenabled: false\n", "name: copy\ntitle: Copy\n"), given);
        Assert.Equal(404, (await h.Post("/yaml", """{"ids":["nope"]}""")).Code);
        Assert.Equal(400, (await h.Post("/yaml", "{}")).Code);
        // what /yaml writes, /import reads back as the same flow
        var again = await h.Post("/import", Body(given));
        Assert.Equal(200, again.Code);
        Assert.True(JsonNode.DeepEquals(view.Definition, (await service.GetAsync(Sys, "copy")).Definition));
    }

    [Fact]
    public async Task PostImport_DraftsDisabledUnpublished_TheAuditEntryAndTheEvents()
    {
        var audits = new List<AuditEntry>();
        await using var h = await FlowsApiHost.StartAsync(f => f.SetAudit((e, _) =>
        {
            lock (audits) audits.Add(e);
            return Task.CompletedTask;
        }));
        using var seen = new EventRecorder(h.Service<IQdEventBus>(), "flow:*");
        var res = await h.Post("/import", Body($"{Hello}---\n{Second("other")}"));
        Assert.Equal(200, res.Code);
        var flows = res["flows"]!.AsArray();
        Assert.Equal([("hello", true), ("other", true)], flows.Select(f => (f!["name"]!.GetValue<string>(), f["created"]!.GetValue<bool>())));
        var hello = await h.Service<FlowsService>().GetAsync(Sys, "hello");
        Assert.Equal((false, null, 1, "Say hello"), (hello.Enabled, hello.PublishedVersion, hello.DraftRevision, hello.Title));
        Assert.Equal(["flow:hello", "flow:other"], audits.Where(a => a.Event == "flows.import").Select(a => a.Target));
        Assert.Equal(2, seen.OfType("flow:created").Count);
    }

    [Fact]
    public async Task ImportIsAllOrNone_AProblemInTheSecondFlow_ATakenName_ADuplicateInTheText()
    {
        await using var h = await FlowsApiHost.StartAsync();
        var broken = await h.Post("/import", Body($"{Hello}---\nname: bad\ntrigger:\n  type: manual\nsteps:\n  - id: a\n    type: end\n    foo: 1\n"));
        Assert.Equal(400, broken.Code);
        Assert.Equal("invalid_yaml", broken["error"]!.GetValue<string>());
        var error = Assert.Single(broken["errors"]!.AsArray())!;
        Assert.Equal((21, 5, "unknown_key"), (error["line"]!.GetValue<int>(), error["column"]!.GetValue<int>(), error["code"]!.GetValue<string>()));
        Assert.Empty(await Names(h));
        await h.Post("/import", Body(Second("taken")));
        var clash = await h.Post("/import", Body($"{Second("fresh")}---\n{Second("taken")}"));
        Assert.Equal(409, clash.Code);
        Assert.Equal("name_taken", clash["error"]!.GetValue<string>());
        Assert.Contains("taken", clash["message"]!.GetValue<string>());
        Assert.Equal(["taken"], await Names(h));
        Assert.Equal(409, (await h.Post("/import", Body($"{Second("twice")}---\n{Second("twice")}"))).Code);
        Assert.Equal(400, (await h.Post("/import", Body("# nothing\n"))).Code);
        Assert.Equal(["taken"], await Names(h));
    }

    [Fact]
    public async Task Overwrite_ReplacesTheDraftOfAFlowOfTheConsoleWithANewRevision_ACodeFlowIsNeverOverwritten()
    {
        await using var h = await FlowsApiHost.StartAsync();
        var service = h.Service<FlowsService>();
        await h.Post("/import", Body(Second("mine")));
        var before = await service.GetAsync(Sys, "mine");
        const string changed = "name: mine\ntitle: Changed\ntrigger:\n  type: event\n  event: app:thing\nsteps:\n  - id: a\n    type: set\n    values: {n: 1}\n  - id: done\n    type: end\n";
        Assert.Equal(409, (await h.Post("/import", Body(changed))).Code);
        var res = await h.Post("/import", Body(changed, overwrite: true));
        Assert.Equal(200, res.Code);
        var item = res["flows"]![0]!;
        Assert.Equal((before.Id, "mine", false), (item["id"]!.GetValue<string>(), item["name"]!.GetValue<string>(), item["created"]!.GetValue<bool>()));
        var after = await service.GetAsync(Sys, "mine");
        Assert.Equal((before.Id, "Changed", before.DraftRevision + 1), (after.Id, after.Title, after.DraftRevision));
        Assert.Equal(["trigger", "a", "done"], ((JsonArray)after.Definition["nodes"]!).Select(n => n!["id"]!.GetValue<string>()));
        // a flow of a file or of code
        var store = h.Service<IFlowsStore>();
        var record = (await store.GetFlowAsync("mine"))!;
        await store.DeleteFlowAsync(record.Id);
        await store.InsertFlowAsync(record with { Origin = "code", OriginSource = "files" });
        var refused = await h.Post("/import", Body($"{Second("fresh")}---\n{changed}", overwrite: true));
        Assert.Equal(409, refused.Code);
        Assert.Equal("code_flow", refused["error"]!.GetValue<string>());
        Assert.Equal(["mine"], await Names(h));
        Assert.Equal("Changed", (await service.GetAsync(Sys, "mine")).Title);
    }

    [Fact]
    public async Task EnabledTrue_PublishesAndEnablesTheFlow_ThePublisherMustHoldItsPermissions_NothingImportedOtherwise()
    {
        await using var h = await FlowsApiHost.StartAsync();
        var service = h.Service<FlowsService>();
        const string live = "name: live\ntitle: Live\nenabled: true\npermissions: [events:publish]\ntrigger:\n  type: manual\nsteps:\n  - id: tell\n    type: publish_event\n    event: app:thing\n";
        var escalation = await h.SendAsync(HttpMethod.Post, "/import", Who("publisher"), Body($"{Second("first")}---\n{live}"));
        Assert.Equal(403, escalation.Code);
        Assert.Equal("permission_escalation", escalation["error"]!.GetValue<string>());
        Assert.Contains("events:publish", escalation["message"]!.GetValue<string>());
        Assert.Empty(await Names(h));
        Assert.Equal(403, (await h.SendAsync(HttpMethod.Post, "/import", Who("editor"), Body(live))).Code);
        Assert.Empty(await Names(h));
        var ok = await h.SendAsync(HttpMethod.Post, "/import", Who("full"), Body(live));
        Assert.Equal(200, ok.Code);
        var published = await service.GetAsync(Sys, "live");
        Assert.Equal((true, 1, false), (published.Enabled, published.PublishedVersion, published.HasDraftChanges));
        // without enabled: true the flow stays a draft even for a publisher
        await h.SendAsync(HttpMethod.Post, "/import", Who("full"), Body(Second("quiet")));
        var quiet = await service.GetAsync(Sys, "quiet");
        Assert.Equal((false, null), (quiet.Enabled, quiet.PublishedVersion));
    }

    [Fact]
    public async Task Permissions_SchemaCheckAndExportNeedFlowsRead_ImportFlowsEdit()
    {
        await using var h = await FlowsApiHost.StartAsync();
        var definition = """{"schema":1,"nodes":[{"id":"trigger","type":"trigger.manual","config":{}}],"edges":[]}""";
        (HttpMethod Method, string Path, string? Body, string Ok, string Denied)[] routes =
        [
            (HttpMethod.Get, "/schema", null, "reader", "nobody"),
            (HttpMethod.Post, "/yaml/check", Body(Hello), "reader", "nobody"),
            (HttpMethod.Post, "/yaml", $$"""{"definition":{{definition}}}""", "reader", "nobody"),
            (HttpMethod.Post, "/import", Body(Hello), "editor", "reader"),
        ];
        foreach (var (method, path, body, ok, denied) in routes)
        {
            Assert.Equal((path, 403), (path, (await h.SendAsync(method, path, Who(denied), body)).Code));
            Assert.Equal((path, 200), (path, (await h.SendAsync(method, path, Who(ok), body)).Code));
        }
    }

    [Fact]
    public async Task ABodyOver256KB_Is413TooLargeOnTheYamlRoutes_GetSchemaHasAnETagThatChangesWithTheSteps()
    {
        await using var h = await FlowsApiHost.StartAsync();
        var big = await h.Post("/yaml/check", Body($"name: big\n# {new string('x', 300 * 1024)}\n"));
        Assert.Equal(413, big.Code);
        Assert.Equal("too_large", big["error"]!.GetValue<string>());
        var first = await h.Get("/schema");
        Assert.Equal(200, first.Code);
        Assert.Equal("https://json-schema.org/draft/2020-12/schema", first["$schema"]!.GetValue<string>());
        var etag = first.Headers.ETag!.Tag;
        Assert.Equal(304, (await h.SendAsync(HttpMethod.Get, "/schema", ifNoneMatch: etag)).Code);
        h.Service<FlowStepRegistry>().Register(new FlowStepType
        {
            Type = "demo.shout", Title = "Shout", Group = "demo",
            ConfigSchema = JsonNode.Parse("""{"type":"object","properties":{"text":{"type":"string"}}}""")!.AsObject(),
        }, "demo");
        var changed = await h.SendAsync(HttpMethod.Get, "/schema", ifNoneMatch: etag);
        Assert.Equal(200, changed.Code);
        Assert.NotEqual(etag, changed.Headers.ETag!.Tag);
        Assert.Contains("demo.shout", changed.Body!.ToJsonString());
    }
}
