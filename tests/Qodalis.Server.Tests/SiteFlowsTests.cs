using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Extensions;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Plugin.Site;
using Qodalis.Server.Security;
using static Qodalis.Server.Tests.SiteApi;

namespace Qodalis.Server.Tests;

/// <summary>
/// Site flows, server side (port of the Node <c>site-flows.test.ts</c>): the events with siteId and siteName, the steps with the flows plugin (without it the site plugin is
/// unchanged), flows scoped to a site and deleting a site disables them. This server never renders, so the three steps that build a version fail with <c>render_on_client</c>
/// (Node's succeed); the cases that need a built version run the same flow on Node only.
/// </summary>
public sealed class SiteFlowsTests : SiteTestBase
{
    private const string F = "/api/v1/qd/flows";
    private static readonly string[] Events = ["site:form-submitted", "site:published", "site:page-saved", "site:page-published", "site:theme-applied", "site:address-changed"];

    public SiteFlowsTests() : base(SiteStoreKind.Memory)
    {
    }

    private async Task<SiteApi> StartWith(bool flows = true) => await Start(qd: flows ? new Action<Qodalis.Server.Extensions.QdBuilder>(c => c.AddFlows(f => f.WorkerIntervalMs = 20)) : null);

    private FlowsService Flows => H.Host.Services.GetRequiredService<FlowsService>();

    private Task<Res> Raw(HttpMethod method, string path, object? body = null) => A.SendAsync(method, path, body);

    private static string FlowOf(IEnumerable<(string Id, string Type, JsonNode Config)> nodes, string[] permissions, JsonObject? extra = null)
    {
        var list = nodes.ToList();
        var nodeArray = new JsonArray { new JsonObject { ["id"] = "trigger", ["type"] = "trigger.manual", ["config"] = new JsonObject() } };
        foreach (var (id, type, config) in list) nodeArray.Add(new JsonObject { ["id"] = id, ["type"] = type, ["config"] = config.DeepClone() });
        nodeArray.Add(new JsonObject { ["id"] = "done", ["type"] = "control.end", ["config"] = new JsonObject() });
        var edges = new JsonArray { new JsonObject { ["id"] = "e0", ["from"] = "trigger", ["to"] = list[0].Id, ["port"] = "out" } };
        for (var i = 0; i < list.Count; i++)
            edges.Add(new JsonObject { ["id"] = $"e{i + 1}", ["from"] = list[i].Id, ["to"] = i + 1 < list.Count ? list[i + 1].Id : "done", ["port"] = "out" });
        var o = new JsonObject { ["schema"] = 1, ["permissions"] = new JsonArray([.. permissions.Select(p => (JsonNode?)p)]), ["nodes"] = nodeArray, ["edges"] = edges };
        if (extra != null) foreach (var (k, v) in extra) o[k] = v?.DeepClone();
        return o.ToJsonString();
    }

    private async Task<FlowRunView> Run(string name, string definition)
    {
        var view = await Flows.CreateAsync(FlowsService.SystemCaller, new FlowCreateRequest { Name = name, Definition = JsonNode.Parse(definition) });
        await Flows.PublishAsync(FlowsService.SystemCaller, view.Id);
        var runId = await Flows.StartRunAsync(view.Id, null, FlowsService.SystemCaller);
        return await Flows.WaitForRunAsync(FlowsService.SystemCaller, runId, new FlowWaitOptions { Timeout = TimeSpan.FromSeconds(20), Poll = TimeSpan.FromMilliseconds(10) });
    }

    private static string ErrorCode(FlowRunView run) => (string?)run.Error?["code"] ?? "";

    // ---------------------------------------------------------------- events

    [Fact]
    public async Task The_events_are_in_the_catalogue_with_siteId_and_siteName()
    {
        await StartWith(flows: false);
        var catalog = H.Host.Services.GetRequiredService<IQdEventCatalog>();
        foreach (var type in Events)
        {
            var entry = catalog.Find(type);
            Assert.NotNull(entry);
            var properties = QdEventPolicy.SchemaProperties(entry!.Schema);
            Assert.Contains("siteId", properties);
            Assert.Contains("siteName", properties);
        }
        var members = QdEventPolicy.SchemaProperties(catalog.Find("site:form-submitted")!.Schema);
        foreach (var member in new[] { "formId", "formName", "submissionId", "data", "pagePath" }) Assert.Contains(member, members);
        Assert.Contains("note", QdEventPolicy.SchemaProperties(catalog.Find("site:published")!.Schema));
        var changed = QdEventPolicy.SchemaProperties(catalog.Find("site:submission-status-changed")!.Schema);
        foreach (var member in new[] { "siteId", "siteName", "formId", "formName", "submissionId", "status", "previousStatus" }) Assert.Contains(member, changed);
    }

    [Fact]
    public async Task The_events_are_raised_after_the_change_each_with_siteId_and_siteName()
    {
        await StartWith(flows: false);
        var seen = new List<(string Type, Dictionary<string, object?> Data)>();
        H.Host.Services.GetRequiredService<IQdEventBus>().Subscribe("site:*", (e, _) =>
        {
            lock (seen) seen.Add((e.Type, e.Data.ToDictionary(p => p.Key, p => p.Value)));
            return Task.CompletedTask;
        });
        var site = await A.Site("""{ "name": "Shop", "pathPrefix": "/shop" }""");
        var siteId = Id(site);
        var form = await A.Form(siteId, name: "Contact");
        var page = await A.Page(siteId, $$"""{ "title": "About", "slug": "about", "document": {{DocOf(FormBlock("b1", Id(form)))}} }""");
        Assert.Equal(200, (await A.Put($"/pages/{Id(page)}", """{ "revision": 1, "title": "About us" }""")).Status);
        var version = await A.Publish(siteId, [Id(site, "homePageId"), Id(page)]);
        Assert.Equal(201, (await A.PostFormJson(Id(form), new() { ["a"] = "ana@example.com", ["_page"] = "/about" })).Status);
        var theme = (await A.Get($"/sites/{siteId}")).Body!["theme"]!.DeepClone().AsObject();
        theme["radius"] = 4;
        Assert.Equal(200, (await A.Put($"/sites/{siteId}", new JsonObject { ["theme"] = theme })).Status);
        Assert.Equal(200, (await A.Put($"/sites/{siteId}", """{ "pathPrefix": "/store" }""")).Status);
        for (var i = 0; i < 100 && Events.Any(t => !seen.Any(s => s.Type == t)); i++) await Task.Delay(20);
        List<Dictionary<string, object?>> By(string type) { lock (seen) return seen.Where(s => s.Type == type).Select(s => s.Data).ToList(); }
        foreach (var type in Events) Assert.NotEmpty(By(type));
        foreach (var (_, payload) in seen.Where(s => Events.Contains(s.Type))) Assert.Equal(siteId, payload["siteId"]);
        Assert.Equal(("Shop", 1), ((string?)By("site:published")[0]["siteName"], Convert.ToInt32(By("site:published")[0]["number"])));
        Assert.Equal(Id(version), By("site:published")[0]["versionId"]);
        Assert.Contains("create", By("site:page-saved").Select(d => d["action"]));
        Assert.Contains("update", By("site:page-saved").Select(d => d["action"]));
        // the pages that went live, with the paths of the version
        var routes = version["routes"]!.AsArray().Select(r => (string)r!["path"]!).Order().ToList();
        Assert.Equal(routes, By("site:page-published").Select(d => (string)d["path"]!).Order().ToList());
        Assert.All(By("site:page-published"), d => Assert.Equal(Id(version), d["versionId"]));
        var submitted = By("site:form-submitted")[0];
        Assert.Equal(("Shop", "Contact", "/about"), ((string?)submitted["siteName"], (string?)submitted["formName"], (string?)submitted["pagePath"]));
        // the values the visitor sent arrive as an object, not as text
        var data = Assert.IsAssignableFrom<IDictionary<string, object?>>(submitted["data"]);
        Assert.Equal("ana@example.com", data["a"]);
        var address = By("site:address-changed")[0];
        Assert.Equal(("/store", "/shop"), ((string?)address["pathPrefix"], (string?)address["previousPathPrefix"]));
        // this server does not render: the live site is not rebuilt for the new address
        Assert.Equal(false, address["rebuilt"]);
        Assert.IsAssignableFrom<IEnumerable<object?>>(address["hosts"]);
        Assert.Equal("Shop", (string?)By("site:theme-applied")[0]["siteName"]);
        // spam raises no form event
        var before = By("site:form-submitted").Count;
        await A.PostFormJson(Id(form), new() { ["a"] = "x", ["website"] = "spam" });
        await Task.Delay(100);
        Assert.Equal(before, By("site:form-submitted").Count);
    }

    // ---------------------------------------------------------------- without the flows plugin

    [Fact]
    public async Task Without_the_flows_plugin_the_site_plugin_loads_and_works_and_nothing_breaks()
    {
        await StartWith(flows: false);
        var site = await A.Site();
        var version = await A.Publish(Id(site), [Id(site, "homePageId")]);
        Assert.Equal(1, version["number"]!.GetValue<int>());
        Assert.Equal(404, (await A.SendAsync(HttpMethod.Get, $"{F}/steps")).Status);
        Assert.Equal(204, (await A.Delete($"/sites/{Id(site)}")).Status);
    }

    // ---------------------------------------------------------------- steps

    [Fact]
    public async Task The_steps_are_listed_with_their_group_permission_and_settings()
    {
        await StartWith();
        var steps = (await A.SendAsync(HttpMethod.Get, $"{F}/steps")).Body!.AsArray();
        foreach (var type in new[] { "site.publish", "site.page.unpublish", "site.theme.apply", "site.rebuild", "site.submission.mark" })
        {
            var step = steps.Single(s => (string?)s!["type"] == type)!;
            Assert.Equal("Site", (string?)step["group"]);
            Assert.True(step["available"]!.GetValue<bool>(), type);
        }
        string[] Required(string type) => steps.Single(s => (string?)s!["type"] == type)!["requiredPermissions"]!.AsArray().Select(p => (string)p!).ToArray();
        Assert.Equal(["site:publish"], Required("site.publish"));
        Assert.Equal(["site:publish"], Required("site.page.unpublish"));
        Assert.Equal(["site:publish"], Required("site.rebuild"));
        Assert.Equal(["site:design"], Required("site.theme.apply"));
        Assert.Equal(["site", "theme"], steps.Single(s => (string?)s!["type"] == "site.theme.apply")!["configSchema"]!["required"]!.AsArray().Select(p => (string)p!));
        Assert.Equal(["site:forms"], Required("site.submission.mark"));
        Assert.Equal(["site"], steps.Single(s => (string?)s!["type"] == "site.publish")!["configSchema"]!["required"]!.AsArray().Select(p => (string)p!));
    }

    [Fact]
    public async Task The_steps_that_build_a_version_fail_with_render_on_client_after_the_site_the_pages_and_the_permission_were_checked_and_publish_nothing()
    {
        await StartWith();
        var site = await A.Site("""{ "name": "Shop", "pathPrefix": "/shop" }""");
        var siteId = Id(site);
        var about = await A.Page(siteId, $$"""{ "title": "About", "slug": "about", "document": {{Doc(("b1", "About us"))}} }""");
        await A.Publish(siteId, [Id(site, "homePageId")]);
        string[] grant = ["site:publish"];
        // every draft and changed page (by the site's name), the pages chosen (by path), a page taken offline, a rebuild
        var all = await Run("publish-all", FlowOf([("p", "site.publish", new JsonObject { ["site"] = "Shop" })], grant));
        Assert.Equal(("failed", "render_on_client"), (all.Status, ErrorCode(all)));
        var chosen = await Run("publish-chosen", FlowOf([("p", "site.publish", new JsonObject { ["site"] = siteId, ["pages"] = new JsonArray("/", "/about"), ["note"] = "chosen" })], grant));
        Assert.Equal(("failed", "render_on_client"), (chosen.Status, ErrorCode(chosen)));
        var off = await Run("unpublish", FlowOf([("u", "site.page.unpublish", new JsonObject { ["site"] = siteId, ["page"] = "/about" })], grant));
        Assert.Equal(("failed", "render_on_client"), (off.Status, ErrorCode(off)));
        var rebuilt = await Run("rebuild", FlowOf([("r", "site.rebuild", new JsonObject { ["site"] = siteId })], grant));
        Assert.Equal(("failed", "render_on_client"), (rebuilt.Status, ErrorCode(rebuilt)));
        Assert.Contains("render", (string?)rebuilt.Error?["message"]);
        // nothing was published, nothing changed
        Assert.Equal(1, (await A.Get($"/sites/{siteId}/versions")).Body!["total"]!.GetValue<int>());
        Assert.Equal("draft", (await A.Get($"/pages/{Id(about)}")).Body!["state"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_step_runs_as_the_flow_without_the_permission_it_cannot_be_published_a_wrong_site_or_page_is_a_config_error()
    {
        await StartWith();
        var site = await A.Site("""{ "pathPrefix": "/p" }""");
        var siteId = Id(site);
        // a flow that does not grant site:publish cannot be published (the step lists it as required)
        var draft = await Flows.CreateAsync(FlowsService.SystemCaller, new FlowCreateRequest { Name = "no-permission", Definition = JsonNode.Parse(FlowOf([("p", "site.publish", new JsonObject { ["site"] = siteId })], [])) });
        var refused = await Assert.ThrowsAsync<FlowsException>(() => Flows.PublishAsync(FlowsService.SystemCaller, draft.Id));
        Assert.Equal("invalid_definition", refused.Code);
        string[] grant = ["site:publish"];
        var ghost = await Run("ghost-site", FlowOf([("p", "site.publish", new JsonObject { ["site"] = "nope" })], grant));
        Assert.Equal(("failed", "config_error"), (ghost.Status, ErrorCode(ghost)));
        var page = await Run("ghost-page", FlowOf([("u", "site.page.unpublish", new JsonObject { ["site"] = siteId, ["page"] = "/missing" })], grant));
        Assert.Equal(("failed", "config_error"), (page.Status, ErrorCode(page)));
        var chosen = await Run("ghost-chosen", FlowOf([("p", "site.publish", new JsonObject { ["site"] = siteId, ["pages"] = new JsonArray("/missing") })], grant));
        Assert.Equal(("failed", "config_error"), (chosen.Status, ErrorCode(chosen)));
        // an empty site is refused when the flow is saved for publishing
        var nameless = await Flows.CreateAsync(FlowsService.SystemCaller, new FlowCreateRequest { Name = "no-site", Definition = JsonNode.Parse(FlowOf([("p", "site.rebuild", new JsonObject { ["site"] = "" })], grant)) });
        Assert.Contains(nameless.Issues, i => i.Severity == "error");
    }

    [Fact]
    public async Task The_service_checks_the_permission_again_for_the_identity_of_the_run()
    {
        await StartWith();
        var site = await A.Site();
        var steps = new SiteFlowSteps(() => H.Service).Steps.ToDictionary(s => s.Type);
        FlowStepContext Context(JsonObject config, params string[] permissions) => new()
        {
            Config = config, IdempotencyKey = "r:n:1", Caller = new QdPrincipal("flow:x", "flow:x", permissions), Flow = new FlowRef("f", "x", 1), RunId = "r", NodeId = "n",
            Context = new FlowContext { Run = new FlowRunRef("r", "c"), Flow = new FlowRef("f", "x", 1) },
        };
        var denied = await Assert.ThrowsAsync<FlowStepException>(() => steps["site.rebuild"].Execute!(Context(new JsonObject { ["site"] = Id(site) }), default));
        Assert.Equal("step_error", denied.Code);
        Assert.Contains("site:publish", denied.Message);
        var render = await Assert.ThrowsAsync<FlowStepException>(() => steps["site.rebuild"].Execute!(Context(new JsonObject { ["site"] = Id(site) }, "site:publish"), default));
        Assert.Equal("render_on_client", render.Code);
        var forms = await Assert.ThrowsAsync<FlowStepException>(() => steps["site.submission.mark"].Execute!(Context(new JsonObject { ["submission"] = "x", ["status"] = "read" }), default));
        Assert.Equal("step_error", forms.Code);
        var status = await Assert.ThrowsAsync<FlowStepException>(() => steps["site.submission.mark"].Execute!(Context(new JsonObject { ["submission"] = "x", ["status"] = "new" }, "site:forms"), default));
        Assert.Equal("config_error", status.Code);
        var missing = await Assert.ThrowsAsync<FlowStepException>(() => steps["site.submission.mark"].Execute!(Context(new JsonObject { ["submission"] = "nope", ["status"] = "spam" }, "site:forms"), default));
        Assert.Equal("config_error", missing.Code);
    }

    [Fact]
    public async Task Submission_mark_marks_a_submission_read_or_spam_from_a_flow_started_by_site_form_submitted()
    {
        await StartWith();
        var site = await A.Site("""{ "pathPrefix": "/p" }""");
        var siteId = Id(site);
        var form = await A.Form(siteId, name: "Contact");
        var triggered = JsonNode.Parse($$$"""
            {"schema":1,"permissions":["site:forms"],"nodes":[
              {"id":"trigger","type":"trigger.event","config":{"event":"site:form-submitted","filter":"data.siteId == \"{{{siteId}}}\""}},
              {"id":"mark","type":"site.submission.mark","config":{"submission":"{{ trigger.data.submissionId }}","status":"spam"}},
              {"id":"done","type":"control.end","config":{}}],
             "edges":[{"id":"e1","from":"trigger","to":"mark","port":"out"},{"id":"e2","from":"mark","to":"done","port":"out"}]}
            """);
        var flow = await Flows.CreateAsync(FlowsService.SystemCaller, new FlowCreateRequest { Name = "mark-spam", Definition = triggered });
        await Flows.PublishAsync(FlowsService.SystemCaller, flow.Id);
        await Flows.SetEnabledAsync(FlowsService.SystemCaller, flow.Id, true);
        await Task.Delay(200);
        Assert.Equal(201, (await A.PostFormJson(Id(form), new() { ["a"] = "ana@example.com" })).Status);
        var status = "new";
        for (var i = 0; i < 200 && status == "new"; i++)
        {
            await Task.Delay(25);
            status = (string?)(await A.Get($"/forms/{Id(form)}/submissions")).Items.FirstOrDefault()?["status"] ?? "new";
        }
        Assert.Equal("spam", status);
        var submission = (await A.Get($"/forms/{Id(form)}/submissions")).Items[0]!;
        var read = await Run("mark-read", FlowOf([("m", "site.submission.mark", new JsonObject { ["submission"] = Id(submission), ["status"] = "read" })], ["site:forms"]));
        Assert.Equal("completed", read.Status);
        Assert.Equal("read", (string?)(await A.Get($"/forms/{Id(form)}/submissions")).Items[0]!["status"]);
        // approved (what a moderation flow does: the entry then shows in a public list) works; another status is refused when the flow is saved for publishing
        var approved = await Run("mark-approved", FlowOf([("m", "site.submission.mark", new JsonObject { ["submission"] = Id(submission), ["status"] = "approved" })], ["site:forms"]));
        Assert.Equal("completed", approved.Status);
        Assert.Equal("approved", (string?)(await A.Get($"/forms/{Id(form)}/submissions")).Items[0]!["status"]);
        var bad = await Flows.CreateAsync(FlowsService.SystemCaller, new FlowCreateRequest { Name = "mark-bad", Definition = JsonNode.Parse(FlowOf([("m", "site.submission.mark", new JsonObject { ["submission"] = Id(submission), ["status"] = "new" })], ["site:forms"])) });
        Assert.Contains(bad.Issues, i => i.Code == "invalid_field" && i.Field == "status");
    }

    // ---------------------------------------------------------------- scope

    [Fact]
    public async Task Deleting_a_site_disables_its_flows_and_the_answer_says_how_many_flows_of_other_sites_and_unscoped_flows_stay()
    {
        await StartWith();
        var s1 = await A.Site("""{ "name": "One", "pathPrefix": "/one" }""");
        var s2 = await A.Site("""{ "name": "Two", "pathPrefix": "/two" }""");
        string Scoped(string site) => FlowOf([("s", "control.set", new JsonObject { ["values"] = new JsonObject { ["a"] = 1 } })], [], new JsonObject { ["scope"] = new JsonObject { ["plugin"] = "site", ["id"] = site } });
        var unscoped = FlowOf([("s", "control.set", new JsonObject { ["values"] = new JsonObject { ["a"] = 1 } })], []);
        async Task<FlowView> Enable(string name, string definition)
        {
            var f = await Flows.CreateAsync(FlowsService.SystemCaller, new FlowCreateRequest { Name = name, Definition = JsonNode.Parse(definition) });
            await Flows.PublishAsync(FlowsService.SystemCaller, f.Id);
            await Flows.SetEnabledAsync(FlowsService.SystemCaller, f.Id, true);
            return f;
        }
        var a1 = await Enable("one-a", Scoped(Id(s1)));
        await Enable("one-b", Scoped(Id(s1)));
        var off = await Enable("one-off", Scoped(Id(s1)));
        await Flows.SetEnabledAsync(FlowsService.SystemCaller, off.Id, false);
        var other = await Enable("two-a", Scoped(Id(s2)));
        var loose = await Enable("loose", unscoped);

        var res = await A.Delete($"/sites/{Id(s1)}");
        Assert.Equal(200, res.Status);
        Assert.Equal("""{"disabledFlows":2}""", res.Body!.ToJsonString());
        async Task<bool> State(string id) => (await A.SendAsync(HttpMethod.Get, $"{F}/{id}")).Body!["enabled"]!.GetValue<bool>();
        Assert.False(await State(a1.Id));
        Assert.True(await State(other.Id));
        Assert.True(await State(loose.Id));
        // still there, still scoped (they can be read and moved)
        Assert.Equal(3, (await A.SendAsync(HttpMethod.Get, $"{F}?scope=site:{Id(s1)}")).Body!["total"]!.GetValue<int>());
        Assert.Contains("site.site.delete", await H.AuditEventsAsync());
        // a site that has enabled flows answers with the count, a site without any is a 204
        Assert.Equal(200, (await A.Delete($"/sites/{Id(s2)}")).Status);
        var s3 = await A.Site("""{ "name": "Three", "pathPrefix": "/three" }""");
        Assert.Equal(204, (await A.Delete($"/sites/{Id(s3)}")).Status);
    }
}
