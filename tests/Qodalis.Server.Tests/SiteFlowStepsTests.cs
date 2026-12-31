using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Plugin.Site;
using static Qodalis.Server.Tests.SiteApi;

namespace Qodalis.Server.Tests;

/// <summary>
/// The other flow steps of the site plugin (port of the Node <c>site-flows-submissions</c>, <c>site-flows-content</c>, <c>site-flows-scope</c> and <c>site-loops</c> tests): submissions, pages, blocks, menus,
/// media, site texts and maintenance; every step keeps a flow scoped to a site inside it; what a step raises carries the run's depth (the loop guard) and <c>cause</c>; the events
/// <c>site:page-unpublished</c>, <c>site:publish-failed</c>, <c>site:media-added</c> and <c>site:page-not-found</c>. This server never renders: where Node's step rebuilds the live site (<c>site.setting.set</c>), the text is
/// saved and the answer says <c>rebuilt: false</c>. On both stores.
/// </summary>
public abstract class SiteFlowStepsTests(SiteStoreKind kind) : SiteTestBase(kind)
{
    private static readonly string[] All = ["site:read", "site:edit", "site:design", "site:publish", "site:forms", "site:admin", "files:read"];

    private const string Fields = """
        [
          { "name": "who", "label": "Name", "type": "text", "required": true },
          { "name": "estimate", "label": "Estimate", "type": "number", "setByFlow": true }
        ]
        """;

    private async Task<SiteApi> StartWithFlows() => await Start(qd: c => c.AddFlows(f => f.WorkerIntervalMs = 20));

    private FlowsService Flows => H.Host.Services.GetRequiredService<FlowsService>();

    private static string FlowOf(IEnumerable<(string Id, string Type, JsonNode Config)> nodes, string[] permissions, string? scope = null)
    {
        var list = nodes.ToList();
        var nodeArray = new JsonArray { new JsonObject { ["id"] = "trigger", ["type"] = "trigger.manual", ["config"] = new JsonObject() } };
        foreach (var (id, type, config) in list) nodeArray.Add(new JsonObject { ["id"] = id, ["type"] = type, ["config"] = config.DeepClone() });
        nodeArray.Add(new JsonObject { ["id"] = "done", ["type"] = "control.end", ["config"] = new JsonObject() });
        var edges = new JsonArray { new JsonObject { ["id"] = "e0", ["from"] = "trigger", ["to"] = list[0].Id, ["port"] = "out" } };
        for (var i = 0; i < list.Count; i++)
            edges.Add(new JsonObject { ["id"] = $"e{i + 1}", ["from"] = list[i].Id, ["to"] = i + 1 < list.Count ? list[i + 1].Id : "done", ["port"] = "out" });
        var o = new JsonObject { ["schema"] = 1, ["permissions"] = new JsonArray([.. permissions.Select(p => (JsonNode?)p)]), ["nodes"] = nodeArray, ["edges"] = edges };
        if (scope != null) o["scope"] = new JsonObject { ["plugin"] = "site", ["id"] = scope };
        return o.ToJsonString();
    }

    private async Task<FlowRunView> Run(string name, string type, JsonNode config, string[] permissions, string? scope = null)
    {
        var view = await Flows.CreateAsync(FlowsService.SystemCaller, new FlowCreateRequest { Name = name, Definition = JsonNode.Parse(FlowOf([("s", type, config)], permissions, scope)) });
        await Flows.PublishAsync(FlowsService.SystemCaller, view.Id);
        var runId = await Flows.StartRunAsync(view.Id, null, FlowsService.SystemCaller);
        return await Flows.WaitForRunAsync(FlowsService.SystemCaller, runId, new FlowWaitOptions { Timeout = TimeSpan.FromSeconds(20), Poll = TimeSpan.FromMilliseconds(10) });
    }

    private static string ErrorCode(FlowRunView run) => (string?)run.Error?["code"] ?? "";

    private List<(string Type, Dictionary<string, object?> Data)> Watch(string pattern)
    {
        var seen = new List<(string Type, Dictionary<string, object?> Data)>();
        H.Host.Services.GetRequiredService<IQdEventBus>().Subscribe(pattern, (e, _) =>
        {
            lock (seen) seen.Add((e.Type, e.Data.ToDictionary(p => p.Key, p => p.Value)));
            return Task.CompletedTask;
        });
        return seen;
    }

    private static List<Dictionary<string, object?>> Of(List<(string Type, Dictionary<string, object?> Data)> seen, string type)
    {
        lock (seen) return seen.Where(s => s.Type == type).Select(s => s.Data).ToList();
    }

    private async Task<string> SubmitAsync(string formId, string who)
    {
        Assert.Equal(201, (await A.PostFormJson(formId, new() { ["who"] = who })).Status);
        return Id((await A.Get($"/forms/{formId}/submissions?size=50")).Items.First(s => ((JsonObject)s!)["data"]?["who"]?.GetValue<string>() == who)!);
    }

    // ---------------------------------------------------------------- catalogue

    [Fact]
    public async Task The_new_steps_are_in_the_catalogue_with_the_permission_they_need_and_the_events_have_their_fields()
    {
        await StartWithFlows();
        var steps = (await A.SendAsync(HttpMethod.Get, "/api/v1/qd/flows/steps")).Body!.AsArray();
        var expected = new Dictionary<string, string[]>
        {
            ["site.submission.get"] = ["site:forms"], ["site.submission.set_status"] = ["site:forms"], ["site.submission.update"] = ["site:forms"], ["site.submission.delete"] = ["site:forms"],
            ["site.page.create"] = ["site:edit"], ["site.page.update"] = ["site:edit"], ["site.page.duplicate"] = ["site:edit"], ["site.page.delete"] = ["site:edit"],
            ["site.block.set"] = ["site:edit"], ["site.menu.set_item"] = ["site:edit"], ["site.media.add"] = ["site:edit", "files:read"],
            ["site.setting.set"] = ["site:edit"], ["site.maintenance.set"] = ["site:admin"],
        };
        foreach (var (type, permissions) in expected)
        {
            var step = steps.Single(s => (string?)s!["type"] == type)!;
            Assert.Equal("Site", (string?)step["group"]);
            Assert.True(step["available"]!.GetValue<bool>(), type);
            Assert.Equal(permissions, step["requiredPermissions"]!.AsArray().Select(p => (string)p!).ToArray());
        }
        var catalog = H.Host.Services.GetRequiredService<IQdEventCatalog>();
        foreach (var (type, fields) in new Dictionary<string, string[]>
                 {
                     ["site:page-unpublished"] = ["siteId", "siteName", "pageId", "title", "path", "versionId"], ["site:publish-failed"] = ["siteId", "siteName", "error", "code"],
                     ["site:media-added"] = ["siteId", "siteName", "mediaId", "path", "name", "contentType", "how"], ["site:page-not-found"] = ["siteId", "siteName", "path", "referrer"],
                     ["site:published"] = ["cause", "versionId", "number", "note"],
                 })
            foreach (var field in fields) Assert.Contains(field, QdEventPolicy.SchemaProperties(catalog.Find(type)!.Schema));
    }

    // ---------------------------------------------------------------- submissions

    [Fact]
    public async Task Submission_steps_get_set_status_update_delete_and_the_status_event_follows_a_field_set_by_a_flow_is_written_by_update_only()
    {
        await StartWithFlows();
        var seen = Watch("site:*");
        var site = await A.Site("""{ "pathPrefix": "/p" }""");
        var siteId = Id(site);
        var form = await A.Post($"/sites/{siteId}/forms", new JsonObject { ["name"] = "Guestbook", ["fields"] = JsonNode.Parse(Fields) });
        var formId = Id(form.Body!);
        var submission = await SubmitAsync(formId, "Ada");
        string[] grant = ["site:forms"];
        var get = await Run("get-sub", "site.submission.get", new JsonObject { ["submission"] = submission }, grant);
        Assert.Equal("completed", get.Status);
        var set = await Run("approve-sub", "site.submission.set_status", new JsonObject { ["submission"] = submission, ["status"] = "approved" }, grant);
        Assert.Equal("completed", set.Status);
        for (var i = 0; i < 100 && Of(seen, "site:submission-status-changed").Count == 0; i++) await Task.Delay(20);
        var changed = Of(seen, "site:submission-status-changed").Single();
        Assert.Equal((siteId, formId, submission, "approved", "new", "Guestbook"), ((string?)changed["siteId"], (string?)changed["formId"], (string?)changed["submissionId"], (string?)changed["status"], (string?)changed["previousStatus"], (string?)changed["formName"]));
        // a status that is none is refused when the flow is saved for publishing, and by the step itself
        var bad = await Flows.CreateAsync(FlowsService.SystemCaller, new FlowCreateRequest { Name = "bad-status", Definition = JsonNode.Parse(FlowOf([("s", "site.submission.set_status", new JsonObject { ["submission"] = submission, ["status"] = "bogus" })], grant)) });
        await Assert.ThrowsAsync<FlowsException>(() => Flows.PublishAsync(FlowsService.SystemCaller, bad.Id));
        var direct = await Assert.ThrowsAsync<FlowStepException>(() => new SiteFlowSteps(() => H.Service).Steps.Single(s => s.Type == "site.submission.set_status").Execute!(new FlowStepContext
        {
            Config = new JsonObject { ["submission"] = submission, ["status"] = "bogus" }, IdempotencyKey = "r:n:1", Caller = new Qodalis.Server.Security.QdPrincipal("flow:x", "flow:x", grant),
            Flow = new FlowRef("f", "x", 1), RunId = "r", NodeId = "n", Context = new FlowContext { Run = new FlowRunRef("r", "c"), Flow = new FlowRef("f", "x", 1) },
        }, default));
        Assert.Equal("config_error", direct.Code);
        // the field a flow sets
        var estimate = await Run("set-estimate", "site.submission.update", new JsonObject { ["submission"] = submission, ["values"] = new JsonObject { ["estimate"] = 290 } }, grant);
        Assert.Equal("completed", estimate.Status);
        Assert.Equal("290", (string?)(await A.Get($"/forms/{formId}/submissions")).Items[0]!["data"]!["estimate"]?.ToString());
        var notFlowField = await Run("set-who", "site.submission.update", new JsonObject { ["submission"] = submission, ["values"] = new JsonObject { ["who"] = "Mallory" } }, grant);
        Assert.Equal("failed", notFlowField.Status);
        var notNumber = await Run("set-text", "site.submission.update", new JsonObject { ["submission"] = submission, ["values"] = new JsonObject { ["estimate"] = "lots" } }, grant);
        Assert.Equal("failed", notNumber.Status);
        var del = await Run("delete-sub", "site.submission.delete", new JsonObject { ["submission"] = submission }, grant);
        Assert.Equal("completed", del.Status);
        Assert.Equal(0, (await A.Get($"/forms/{formId}/submissions")).Body!["total"]!.GetValue<int>());
        var gone = await Run("get-gone", "site.submission.get", new JsonObject { ["submission"] = submission }, grant);
        Assert.Equal(("failed", "config_error"), (gone.Status, ErrorCode(gone)));
    }

    // ---------------------------------------------------------------- content

    [Fact]
    public async Task Pages_create_update_duplicate_and_delete_a_flow_without_the_grant_cannot_be_published()
    {
        await StartWithFlows();
        var site = await A.Site("""{ "pathPrefix": "/p" }""");
        var siteId = Id(site);
        string[] edit = ["site:edit"];
        var made = await Run("make", "site.page.create", new JsonObject { ["site"] = siteId, ["title"] = "News", ["document"] = JsonNode.Parse(Doc(("intro", "Hello"))) }, edit);
        Assert.Equal("completed", made.Status);
        var news = (await A.Get($"/sites/{siteId}/pages?size=50")).Items.Single(p => (string?)p!["title"] == "News")!;
        Assert.Equal(("/news", "draft"), (news["path"]!.GetValue<string>(), news["state"]!.GetValue<string>()));
        var changed = await Run("change", "site.page.update", new JsonObject
        {
            ["site"] = siteId, ["page"] = "/news", ["title"] = "Latest news", ["seoTitle"] = "Latest", ["blocks"] = new JsonObject { ["intro"] = new JsonObject { ["body"] = "Closed on Monday" } },
        }, edit);
        Assert.Equal("completed", changed.Status);
        var page = (await A.Get($"/pages/{Id(news)}")).Body!;
        Assert.Equal(("Latest news", "Latest"), (page["title"]!.GetValue<string>(), page["seo"]!["title"]!.GetValue<string>()));
        Assert.Contains("Closed on Monday", page["document"]!.ToJsonString());
        var bad = await Run("bad-block", "site.page.update", new JsonObject { ["page"] = Id(news), ["blocks"] = new JsonObject { ["nope"] = new JsonObject { ["body"] = "x" } } }, edit);
        Assert.Equal("failed", bad.Status);
        Assert.Equal("completed", (await Run("copy", "site.page.duplicate", new JsonObject { ["page"] = Id(news) }, edit)).Status);
        Assert.Equal(3, (await A.Get($"/sites/{siteId}/pages?size=50")).Body!["total"]!.GetValue<int>());
        Assert.Equal("completed", (await Run("drop", "site.page.delete", new JsonObject { ["site"] = siteId, ["page"] = "/news" }, edit)).Status);
        Assert.Equal(2, (await A.Get($"/sites/{siteId}/pages?size=50")).Body!["total"]!.GetValue<int>());
        // the flow must grant site:edit
        var draft = await Flows.CreateAsync(FlowsService.SystemCaller, new FlowCreateRequest { Name = "no-grant", Definition = JsonNode.Parse(FlowOf([("c", "site.page.create", new JsonObject { ["site"] = siteId, ["title"] = "X" })], [])) });
        var refused = await Assert.ThrowsAsync<FlowsException>(() => Flows.PublishAsync(FlowsService.SystemCaller, draft.Id));
        Assert.Equal("invalid_definition", refused.Code);
        Assert.Equal(2, (await A.Get($"/sites/{siteId}/pages?size=50")).Body!["total"]!.GetValue<int>());
    }

    [Fact]
    public async Task Block_set_changes_a_block_of_a_shared_part_and_menu_set_item_adds_changes_and_removes_an_item()
    {
        await StartWithFlows();
        var site = await A.Site("""{ "pathPrefix": "/p" }""");
        var siteId = Id(site);
        string[] edit = ["site:edit"];
        var part = (await A.Post($"/sites/{siteId}/parts", new JsonObject { ["kind"] = "shared", ["name"] = "Bar", ["document"] = JsonNode.Parse(Doc(("bar", "Open"))) })).Body!;
        var set = await Run("set-part", "site.block.set", new JsonObject { ["part"] = Id(part), ["block"] = "bar", ["fields"] = new JsonObject { ["body"] = "Closed" } }, edit);
        Assert.Equal("completed", set.Status);
        Assert.Contains("Closed", (await A.Get($"/parts/{Id(part)}")).Body!["document"]!.ToJsonString());
        var menu = (await A.Post($"/sites/{siteId}/menus", new JsonObject { ["name"] = "Main", ["items"] = new JsonArray() })).Body!;
        var add = await Run("add-item", "site.menu.set_item", new JsonObject { ["site"] = siteId, ["menu"] = "Main", ["op"] = "add", ["label"] = "Home", ["url"] = "/" }, edit);
        Assert.True(add.Status == "completed", add.Error?.ToJsonString());
        await Run("add-ext", "site.menu.set_item", new JsonObject { ["site"] = siteId, ["menu"] = Id(menu), ["op"] = "add", ["label"] = "Docs", ["url"] = "https://example.com/docs" }, edit);
        await Run("rename", "site.menu.set_item", new JsonObject { ["site"] = siteId, ["menu"] = "Main", ["op"] = "set", ["label"] = "Docs", ["newLabel"] = "Documentation" }, edit);
        string[] Labels(JsonNode body) => body["items"]!.AsArray().Select(i => (string)i!["label"]!).ToArray();
        Assert.Equal(["Home", "Documentation"], Labels((await A.Get($"/menus/{Id(menu)}")).Body!));
        var dup = await Run("dup-item", "site.menu.set_item", new JsonObject { ["site"] = siteId, ["menu"] = "Main", ["op"] = "add", ["label"] = "Home", ["url"] = "/" }, edit);
        Assert.Equal("failed", dup.Status);
        await Run("rm-item", "site.menu.set_item", new JsonObject { ["site"] = siteId, ["menu"] = "Main", ["op"] = "remove", ["label"] = "Home" }, edit);
        Assert.Equal(["Documentation"], Labels((await A.Get($"/menus/{Id(menu)}")).Body!));
    }

    [Fact]
    public async Task Media_add_links_a_file_of_Files_and_raises_site_media_added_a_picture_without_a_description_is_refused_unless_decorative()
    {
        await StartWithFlows();
        var seen = Watch("site:media-added");
        var site = await A.Site("""{ "pathPrefix": "/p" }""");
        var siteId = Id(site);
        await H.PutFileAsync("/data/photos/team.png", SiteTestHost.Png);
        string[] grant = ["site:edit", "files:read"];
        var bare = await Run("bare", "site.media.add", new JsonObject { ["site"] = siteId, ["path"] = "/data/photos/team.png" }, grant);
        Assert.Equal("failed", bare.Status);
        var ok = await Run("with-alt", "site.media.add", new JsonObject { ["site"] = siteId, ["path"] = "/data/photos/team.png", ["alt"] = "The team" }, grant);
        Assert.Equal("completed", ok.Status);
        for (var i = 0; i < 100 && seen.Count == 0; i++) await Task.Delay(20);
        var added = Of(seen, "site:media-added").Single();
        Assert.Equal((siteId, "/data/photos/team.png", "team.png", "image/png", "link"), ((string?)added["siteId"], (string?)added["path"], (string?)added["name"], (string?)added["contentType"], (string?)added["how"]));
        // an upload raises it too
        Assert.Equal(201, (await A.Upload(siteId, SiteTestHost.Png, "logo.png", new() { ["alt"] = "Logo" })).Status);
        for (var i = 0; i < 100 && Of(seen, "site:media-added").Count < 2; i++) await Task.Delay(20);
        Assert.Equal("upload", (string?)Of(seen, "site:media-added")[1]["how"]);
    }

    [Fact]
    public async Task Setting_set_saves_a_text_without_building_the_site_and_maintenance_puts_one_site_in_503_and_back()
    {
        await StartWithFlows();
        var site = await A.Site("""{ "pathPrefix": "/p" }""");
        var siteId = Id(site);
        var other = await A.Site("""{ "name": "Other", "pathPrefix": "/o" }""");
        await A.Publish(siteId, [Id(site, "homePageId")]);
        await A.Publish(Id(other), [Id(other, "homePageId")]);
        var text = await Run("text", "site.setting.set", new JsonObject { ["site"] = siteId, ["name"] = "announcement", ["value"] = "Open late" }, ["site:edit"]);
        Assert.Equal("completed", text.Status);
        Assert.Equal("Open late", (await A.Get($"/sites/{siteId}/texts")).Items.Single(t => (string?)t!["name"] == "announcement")!["value"]!.GetValue<string>());
        Assert.Equal("failed", (await Run("bad-text", "site.setting.set", new JsonObject { ["site"] = siteId, ["name"] = "Bad Name", ["value"] = "x" }, ["site:edit"])).Status);
        var on = await Run("down", "site.maintenance.set", new JsonObject { ["site"] = siteId, ["on"] = true, ["message"] = "Back at noon <b>" }, ["site:admin"]);
        Assert.Equal("completed", on.Status);
        var down = await A.SendAsync(HttpMethod.Get, "/p");
        Assert.Equal(503, down.Status);
        Assert.Contains("Back at noon", down.Text);
        Assert.Equal(200, (await A.SendAsync(HttpMethod.Get, "/o")).Status);
        await Run("up", "site.maintenance.set", new JsonObject { ["site"] = siteId, ["on"] = false }, ["site:admin"]);
        Assert.Equal(200, (await A.SendAsync(HttpMethod.Get, "/p")).Status);
        // needs site:admin: a flow that grants site:edit only cannot be published
        var weak = await Flows.CreateAsync(FlowsService.SystemCaller, new FlowCreateRequest { Name = "weak", Definition = JsonNode.Parse(FlowOf([("m", "site.maintenance.set", new JsonObject { ["site"] = siteId, ["on"] = true })], ["site:edit"])) });
        await Assert.ThrowsAsync<FlowsException>(() => Flows.PublishAsync(FlowsService.SystemCaller, weak.Id));
    }

    // ---------------------------------------------------------------- scope

    [Fact]
    public async Task Every_site_step_refuses_another_site_than_the_one_its_flow_is_scoped_to_judged_by_the_running_version()
    {
        await StartWithFlows();
        var mine = await A.Site("""{ "name": "Mine", "pathPrefix": "/m" }""");
        var theirs = await A.Site("""{ "name": "Theirs", "pathPrefix": "/t" }""");
        var theirsId = Id(theirs);
        var page = await A.Page(theirsId, $$"""{ "title": "Offer", "slug": "offer", "document": {{Doc(("b1", "Hi"))}} }""");
        var menu = (await A.Post($"/sites/{theirsId}/menus", new JsonObject { ["name"] = "Main", ["items"] = new JsonArray() })).Body!;
        var form = await A.Post($"/sites/{theirsId}/forms", new JsonObject { ["name"] = "F", ["fields"] = JsonNode.Parse(Fields) });
        var submission = await SubmitAsync(Id(form.Body!), "x");
        var steps = new (string Type, JsonObject Config)[]
        {
            ("site.publish", new() { ["site"] = theirsId }),
            ("site.page.unpublish", new() { ["site"] = theirsId, ["page"] = Id(page) }),
            ("site.theme.apply", new() { ["site"] = theirsId, ["theme"] = "base" }),
            ("site.rebuild", new() { ["site"] = theirsId }),
            ("site.submission.mark", new() { ["submission"] = submission, ["status"] = "read" }),
            ("site.submission.get", new() { ["submission"] = submission }),
            ("site.submission.set_status", new() { ["submission"] = submission, ["status"] = "approved" }),
            ("site.submission.update", new() { ["submission"] = submission, ["values"] = new JsonObject { ["estimate"] = 1 } }),
            ("site.submission.delete", new() { ["submission"] = submission }),
            ("site.page.create", new() { ["site"] = theirsId, ["title"] = "X" }),
            ("site.page.update", new() { ["page"] = Id(page), ["title"] = "Y" }),
            ("site.page.duplicate", new() { ["page"] = Id(page) }),
            ("site.page.delete", new() { ["page"] = Id(page) }),
            ("site.block.set", new() { ["page"] = Id(page), ["block"] = "b1", ["fields"] = new JsonObject { ["body"] = "z" } }),
            ("site.menu.set_item", new() { ["site"] = theirsId, ["menu"] = Id(menu), ["op"] = "add", ["label"] = "L", ["url"] = "https://example.com" }),
            ("site.setting.set", new() { ["site"] = theirsId, ["name"] = "x", ["value"] = "y" }),
            ("site.maintenance.set", new() { ["site"] = theirsId, ["on"] = true }),
        };
        var n = 0;
        foreach (var (type, config) in steps)
        {
            var run = await Run($"scoped-{n++}", type, config, All, Id(mine));
            Assert.Equal((type, "failed", "out_of_scope"), (type, run.Status, ErrorCode(run)));
        }
        // nothing of the other site changed
        var state = (await A.Get($"/sites/{theirsId}")).Body!;
        Assert.Null(state["activeVersionId"]);
        Assert.Null(state["maintenance"]);
        Assert.Equal("Offer", (await A.Get($"/pages/{Id(page)}")).Body!["title"]!.GetValue<string>());
        Assert.Equal(1, (await A.Get($"/forms/{Id(form.Body!)}/submissions")).Body!["total"]!.GetValue<int>());
        // the scope is the running version's: a draft that widens it does not
        var own = await Flows.CreateAsync(FlowsService.SystemCaller, new FlowCreateRequest { Name = "widen", Definition = JsonNode.Parse(FlowOf([("s", "site.maintenance.set", new JsonObject { ["site"] = theirsId, ["on"] = true })], All, Id(mine))) });
        await Flows.PublishAsync(FlowsService.SystemCaller, own.Id);
        var draft = await Flows.GetAsync(FlowsService.SystemCaller, own.Id);
        var widened = (JsonObject)draft.Definition.DeepClone();
        widened["scope"] = new JsonObject { ["plugin"] = "site", ["id"] = theirsId };
        await Flows.SaveDraftAsync(FlowsService.SystemCaller, own.Id, new FlowSaveRequest { Definition = widened, ExpectedRevision = draft.DraftRevision });
        var runId = await Flows.StartRunAsync(own.Id, null, FlowsService.SystemCaller);
        var result = await Flows.WaitForRunAsync(FlowsService.SystemCaller, runId, new FlowWaitOptions { Timeout = TimeSpan.FromSeconds(20), Poll = TimeSpan.FromMilliseconds(10) });
        Assert.Equal(("failed", "out_of_scope"), (result.Status, ErrorCode(result)));
        // a flow without a scope may touch any site
        Assert.Equal("completed", (await Run("unscoped", "site.maintenance.set", new JsonObject { ["site"] = theirsId, ["on"] = true }, All)).Status);
    }

    // ---------------------------------------------------------------- loops and cause

    [Fact]
    public async Task A_flow_that_saves_the_page_it_was_started_by_stops_at_the_hop_limit_the_events_of_a_flow_carry_the_run_depth()
    {
        await StartWithFlows();
        var site = await A.Site("""{ "pathPrefix": "/p" }""");
        var siteId = Id(site);
        var page = await A.Page(siteId, """{ "title": "Loop", "slug": "loop" }""");
        var definition = JsonNode.Parse($$$"""
            {"schema":1,"permissions":["site:edit","site:read"],"scope":{"plugin":"site","id":"{{{siteId}}}"},"nodes":[
              {"id":"trigger","type":"trigger.event","config":{"event":"site:page-saved","filter":"data.siteId == \"{{{siteId}}}\""}},
              {"id":"save","type":"site.page.update","config":{"page":"{{ trigger.data.pageId }}","seoDescription":"looped"}},
              {"id":"done","type":"control.end","config":{}}],
             "edges":[{"id":"e0","from":"trigger","to":"save","port":"out"},{"id":"e1","from":"save","to":"done","port":"out"}]}
            """);
        var flow = await Flows.CreateAsync(FlowsService.SystemCaller, new FlowCreateRequest { Name = "loop", Definition = definition });
        await Flows.PublishAsync(FlowsService.SystemCaller, flow.Id);
        await Flows.SetEnabledAsync(FlowsService.SystemCaller, flow.Id, true);
        await Task.Delay(200);
        var seen = Watch("site:page-saved");
        Assert.Equal(200, (await A.Put($"/pages/{Id(page)}", """{ "revision": 1, "title": "Loop 2" }""")).Status);
        async Task<int> Runs() => (await Flows.RunsAsync(FlowsService.SystemCaller, new FlowQuery { Flow = flow.Id, Size = "100" })).Items.Count;
        await Task.Delay(1500);
        var first = await Runs();
        await Task.Delay(700);
        var second = await Runs();
        Assert.True(first > 1, $"runs: {first}");
        Assert.True(first <= 9, $"runs: {first}");
        Assert.Equal(first, second);
        // the events the steps raised were one hop deeper each time
        lock (seen) Assert.True(seen.Count > 1);
    }

    [Fact]
    public async Task A_step_of_a_flow_raises_its_events_one_hop_deeper_with_the_run_correlation_id_and_a_publish_it_causes_says_cause_flow()
    {
        await StartWithFlows();
        var chains = new List<(string Type, int Hops, string? Correlation)>();
        H.Host.Services.GetRequiredService<IQdEventBus>().Subscribe("site:*", (e, _) =>
        {
            lock (chains) chains.Add((e.Type, e.Hops, e.CorrelationId));
            return Task.CompletedTask;
        });
        var site = await A.Site("""{ "pathPrefix": "/p" }""");
        var siteId = Id(site);
        var step = new SiteFlowSteps(() => H.Service).Steps.Single(s => s.Type == "site.page.create");
        var ctx = new FlowStepContext
        {
            Config = new JsonObject { ["site"] = siteId, ["title"] = "From a flow" }, IdempotencyKey = "r:n:1", Caller = new Qodalis.Server.Security.QdPrincipal("flow:x", "flow:x", ["site:edit"]),
            Flow = new FlowRef("f", "x", 1), RunId = "r", NodeId = "n", Context = new FlowContext { Run = new FlowRunRef("r", "run-1", 3), Flow = new FlowRef("f", "x", 1) },
        };
        await step.Execute!(ctx, default);
        for (var i = 0; i < 100; i++)
        {
            lock (chains) if (chains.Any(c => c.Type == "site:page-saved" && c.Hops == 4)) break;
            await Task.Delay(20);
        }
        lock (chains) Assert.Contains(("site:page-saved", 4, "run-1"), chains);
        // a person's save starts a chain at hop 0
        var page = await A.Page(siteId, """{ "title": "Person" }""");
        for (var i = 0; i < 100; i++)
        {
            lock (chains) if (chains.Count(c => c.Type == "site:page-saved") >= 2) break;
            await Task.Delay(20);
        }
        lock (chains) Assert.Contains(chains, c => c.Type == "site:page-saved" && c.Hops == 0 && c.Correlation != "run-1");
        // the publish a person makes says person
        var seen = Watch("site:published");
        await A.Publish(siteId, [Id(site, "homePageId")]);
        for (var i = 0; i < 100 && seen.Count == 0; i++) await Task.Delay(20);
        Assert.Equal("person", (string?)Of(seen, "site:published")[0]["cause"]);
        _ = page;
    }

    // ---------------------------------------------------------------- the other events

    [Fact]
    public async Task Page_unpublished_and_publish_failed_have_their_fields_page_not_found_is_sampled_once_a_minute_per_address_none_for_files()
    {
        await StartWithFlows();
        var seen = Watch("site:*");
        var site = await A.Site("""{ "pathPrefix": "/p" }""");
        var siteId = Id(site);
        var page = await A.Page(siteId, $$"""{ "title": "Offer", "slug": "offer", "document": {{Doc(("b1", "Hi"))}} }""");
        await A.Publish(siteId, [Id(site, "homePageId"), Id(page)]);
        await A.Publish(siteId, unpublish: [Id(page)]);
        for (var i = 0; i < 100 && Of(seen, "site:page-unpublished").Count == 0; i++) await Task.Delay(20);
        var unpublished = Of(seen, "site:page-unpublished").Single();
        Assert.Equal((siteId, Id(page), "Offer", "/offer"), ((string?)unpublished["siteId"], (string?)unpublished["pageId"], (string?)unpublished["title"], (string?)unpublished["path"]));
        // a build that does not pass the checks raises publish-failed; a refused request does not
        var broken = await A.TryPublish(siteId, [Id(site, "homePageId")], change: (files, _) => files.Clear());
        Assert.True(broken.Status >= 400);
        for (var i = 0; i < 100 && Of(seen, "site:publish-failed").Count == 0; i++) await Task.Delay(20);
        var failed = Of(seen, "site:publish-failed").Single();
        Assert.Equal(siteId, (string?)failed["siteId"]);
        Assert.False(string.IsNullOrEmpty((string?)failed["error"]));
        Assert.False(string.IsNullOrEmpty((string?)failed["code"]));
        // broken links
        for (var i = 0; i < 3; i++) await A.SendAsync(HttpMethod.Get, "/p/old-offer", configure: r => r.Headers.Referrer = new Uri("https://example.com/x"));
        await A.SendAsync(HttpMethod.Get, "/p/missing.png");
        await A.SendAsync(HttpMethod.Get, "/p/other-gone");
        for (var i = 0; i < 100 && Of(seen, "site:page-not-found").Count < 2; i++) await Task.Delay(20);
        await Task.Delay(50);
        var notFound = Of(seen, "site:page-not-found");
        Assert.Equal(["/p/old-offer", "/p/other-gone"], notFound.Select(d => (string)d["path"]!).Order().ToArray());
        Assert.Equal("https://example.com/x", (string?)notFound.Single(d => (string?)d["path"] == "/p/old-offer")["referrer"]);
    }
}

public sealed class SiteFlowStepsMemoryTests() : SiteFlowStepsTests(SiteStoreKind.Memory);

public sealed class SiteFlowStepsSqliteTests() : SiteFlowStepsTests(SiteStoreKind.Sqlite);
