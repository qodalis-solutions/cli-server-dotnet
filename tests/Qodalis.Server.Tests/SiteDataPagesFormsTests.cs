using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Site;
using Qodalis.Server.Plugin.Site;
using static Qodalis.Server.Tests.SiteApi;

namespace Qodalis.Server.Tests;

/// <summary>Item pages (kind, collection, one per place, no children) and the public fields and approved submissions of forms (rules 13g and 13h), on both stores.</summary>
public abstract class SiteDataPagesFormsTests(SiteStoreKind kind) : SiteTestBase(kind)
{
    private const string FormFields = """
        [
          { "name": "name", "label": "Name", "type": "text" },
          { "name": "email", "label": "Email", "type": "email" },
          { "name": "msg", "label": "Message", "type": "textarea" },
          { "name": "id", "label": "Id", "type": "text" }
        ]
        """;

    private string _siteId = "";

    private async Task StartSite(Action<SiteOptions>? options = null, FakeSiteSource? source = null)
    {
        var fake = source ?? new FakeLookupSource();
        // a second collection with a key, so a page can change its collection
        fake.Offered = [fake.Offered[0], fake.Offered[0] with { Id = "other", Label = "Other" }];
        await Start(options, SiteDataHost.With(null, fake));
        _siteId = Id(await A.Site());
        await A.Put($"/sites/{_siteId}", new { dataCollections = new[] { "fake/items", "fake/other" } });
    }

    private async Task<JsonNode> NewForm(string publicFields = "[\"name\", \"msg\"]")
    {
        var res = await A.Post($"/sites/{_siteId}/forms", new JsonObject { ["name"] = "Wall", ["fields"] = JsonNode.Parse(FormFields), ["publicFields"] = JsonNode.Parse(publicFields) });
        Assert.Equal(201, res.Status);
        return res.Body!;
    }

    // ---------------------------------------------------------------- item pages

    [Fact]
    public async Task A_page_is_a_normal_page_by_default_and_an_item_page_shows_its_address_with_the_key()
    {
        await StartSite();
        var blog = await A.Page(_siteId, """{ "title": "Blog", "slug": "blog" }""");
        blog.AssertHolds("""{ "kind": "page", "itemCollection": null, "path": "/blog" }""");
        var item = await A.Post($"/sites/{_siteId}/pages", new { title = "Post", slug = "post", parentId = Id(blog), kind = "item", itemCollection = "fake/items" });
        Assert.Equal(201, item.Status);
        item.Body.AssertHolds("""{ "kind": "item", "itemCollection": "fake/items", "path": "/blog/[key]" }""");
        var list = await A.Get($"/sites/{_siteId}/pages");
        Assert.Contains(list.Items, p => p!["id"]!.GetValue<string>() == Id(item.Body!) && p["path"]!.GetValue<string>() == "/blog/[key]" && p["kind"]!.GetValue<string>() == "item");
        // at the root it is /[key]
        var root = await A.Post($"/sites/{_siteId}/pages", new { title = "Root item", slug = "r", kind = "item", itemCollection = "fake/items" });
        Assert.Equal("/[key]", root["path"].GetValue<string>());
        // a normal page forgets a collection it was given
        var normal = await A.Post($"/sites/{_siteId}/pages", new { title = "N", slug = "n", kind = "page", itemCollection = "fake/items" });
        normal.Body.AssertHolds("""{ "kind": "page", "itemCollection": null }""");
        Assert.Equal((400, "invalid", "kind"), (await A.Post($"/sites/{_siteId}/pages", new { title = "X", kind = "tree" })).Error);
        Assert.Equal((400, "invalid", "itemCollection"), (await A.Post($"/sites/{_siteId}/pages", new { title = "X", kind = "item", itemCollection = 5 })).Error);
        Assert.Equal((400, "invalid", "itemCollection"), (await A.Post($"/sites/{_siteId}/pages", new { title = "X", kind = "item", itemCollection = new string('a', 101) })).Error);
    }

    [Fact]
    public async Task A_place_has_one_item_page_and_an_item_page_has_no_children()
    {
        await StartSite();
        var blog = Id(await A.Page(_siteId, """{ "title": "Blog", "slug": "blog" }"""));
        var first = await A.Post($"/sites/{_siteId}/pages", new { title = "One", slug = "one", parentId = blog, kind = "item", itemCollection = "fake/items" });
        Assert.Equal(201, first.Status);
        Assert.Equal((409, "item_page_exists", "kind"), (await A.Post($"/sites/{_siteId}/pages", new { title = "Two", slug = "two", parentId = blog, kind = "item", itemCollection = "fake/items" })).Error);
        // another place is another place
        Assert.Equal(201, (await A.Post($"/sites/{_siteId}/pages", new { title = "Two", slug = "two", kind = "item", itemCollection = "fake/items" })).Status);
        Assert.Equal((400, "invalid_parent", "parentId"), (await A.Post($"/sites/{_siteId}/pages", new { title = "Child", slug = "child", parentId = Id(first.Body!) })).Error);
        // a normal page can sit next to it
        Assert.Equal(201, (await A.Post($"/sites/{_siteId}/pages", new { title = "Plain", slug = "plain", parentId = blog })).Status);
    }

    [Fact]
    public async Task Changing_the_kind_of_a_page_checks_home_children_and_the_place_and_keeps_the_page_in_its_tree()
    {
        await StartSite();
        var site = await A.Get($"/sites/{_siteId}");
        var home = site["homePageId"].GetValue<string>();
        var homePage = await A.Get($"/pages/{home}");
        Assert.Equal((400, "home_page", "kind"), (await A.Put($"/pages/{home}", new { revision = homePage["revision"].GetValue<int>(), kind = "item", itemCollection = "fake/items" })).Error);
        var parent = await A.Page(_siteId, """{ "title": "Parent", "slug": "parent" }""");
        var child = await A.Page(_siteId, $$"""{ "title": "Child", "slug": "child", "parentId": "{{Id(parent)}}" }""");
        Assert.Equal((409, "has_children", "kind"), (await A.Put($"/pages/{Id(parent)}", new { revision = 1, kind = "item", itemCollection = "fake/items" })).Error);
        // the child becomes an item page
        var made = await A.Put($"/pages/{Id(child)}", new { revision = 1, kind = "item", itemCollection = "fake/items" });
        Assert.Equal(200, made.Status);
        made.Body.AssertHolds("""{ "kind": "item", "itemCollection": "fake/items", "path": "/parent/[key]" }""");
        // another page of the same place cannot follow it
        var other = await A.Page(_siteId, $$"""{ "title": "Other", "slug": "other", "parentId": "{{Id(parent)}}" }""");
        Assert.Equal((409, "item_page_exists", "kind"), (await A.Put($"/pages/{Id(other)}", new { revision = 1, kind = "item", itemCollection = "fake/items" })).Error);
        // the collection can change, and an update that does not mention the kind keeps it
        var again = await A.Put($"/pages/{Id(child)}", new { revision = 2, itemCollection = "fake/other" });
        again.Body.AssertHolds("""{ "kind": "item", "itemCollection": "fake/other" }""");
        var titled = await A.Put($"/pages/{Id(child)}", new { revision = 3, title = "Renamed" });
        titled.Body.AssertHolds("""{ "kind": "item", "itemCollection": "fake/other", "title": "Renamed" }""");
        // back to a normal page: the collection is forgotten
        var back = await A.Put($"/pages/{Id(child)}", new { revision = 4, kind = "page" });
        back.Body.AssertHolds("""{ "kind": "page", "itemCollection": null }""");
    }

    [Fact]
    public async Task Moving_a_page_under_an_item_page_is_refused_and_moving_an_item_page_where_one_is_already()
    {
        await StartSite();
        var item = Id((await A.Post($"/sites/{_siteId}/pages", new { title = "Item", slug = "item", kind = "item", itemCollection = "fake/items" })).Body!);
        var a = Id(await A.Page(_siteId, """{ "title": "A", "slug": "a" }"""));
        var b = Id(await A.Page(_siteId, """{ "title": "B", "slug": "b" }"""));
        Assert.Equal((400, "invalid_parent", "parentId"), (await A.Post($"/pages/{a}/move", new { parentId = item })).Error);
        // an item page under a (a has none) is fine, a second one under a is not
        var sub1 = Id((await A.Post($"/sites/{_siteId}/pages", new { title = "S1", slug = "s1", parentId = a, kind = "item", itemCollection = "fake/items" })).Body!);
        var sub2 = Id((await A.Post($"/sites/{_siteId}/pages", new { title = "S2", slug = "s2", parentId = b, kind = "item", itemCollection = "fake/items" })).Body!);
        Assert.Equal((409, "item_page_exists", "parentId"), (await A.Post($"/pages/{sub2}/move", new { parentId = a })).Error);
        // the root has one already (the first page of this test)
        Assert.Equal((409, "item_page_exists", "parentId"), (await A.Post($"/pages/{sub1}/move", new { parentId = (string?)null, position = 0 })).Error);
        // and an item page can move to a place with none
        var c = Id(await A.Page(_siteId, """{ "title": "C", "slug": "c" }"""));
        Assert.Equal(200, (await A.Post($"/pages/{sub1}/move", new { parentId = c })).Status);
    }

    [Fact]
    public async Task A_copy_of_an_item_page_is_refused_like_a_second_item_page_Node_does_not_check_it()
    {
        await StartSite();
        var item = Id((await A.Post($"/sites/{_siteId}/pages", new { title = "Item", slug = "item", kind = "item", itemCollection = "fake/items" })).Body!);
        Assert.Equal((409, "item_page_exists", "kind"), (await A.Post($"/pages/{item}/duplicate")).Error);
        var plain = Id(await A.Page(_siteId, """{ "title": "Plain", "slug": "plain" }"""));
        var copy = await A.Post($"/pages/{plain}/duplicate");
        Assert.Equal(201, copy.Status);
        copy.Body.AssertHolds("""{ "kind": "page" }""");
    }

    // ---------------------------------------------------------------- public fields (13g)

    [Fact]
    public async Task A_form_has_public_fields_that_are_fields_of_the_form_without_repeats_and_never_id_or_created_at()
    {
        await StartSite();
        var form = await NewForm("[\"name\", \"name\", \"msg\"]");
        Assert.Equal(["name", "msg"], form["publicFields"].AsArray().Select(f => f!.GetValue<string>()));
        var id = Id(form);
        Assert.Equal(["name", "msg"], (await A.Get($"/forms/{id}"))["publicFields"].AsArray().Select(f => f!.GetValue<string>()));
        foreach (var bad in new object[] { new[] { "nope" }, new[] { "id" }, new[] { "createdAt" }, new[] { "name", "id" }, "name", new object[] { 5 }, Enumerable.Range(0, 31).Select(i => $"f{i}").ToArray() })
            Assert.Equal((400, "invalid", "publicFields"), (await A.Put($"/forms/{id}", new { publicFields = bad })).Error);
        Assert.Equal((400, "invalid", "publicFields"), (await A.Post($"/sites/{_siteId}/forms", new JsonObject { ["name"] = "F", ["fields"] = JsonNode.Parse(FormFields), ["publicFields"] = JsonNode.Parse("[\"id\"]") })).Error);
        // an update that does not mention them keeps them, an empty list clears them
        Assert.Equal(["name", "msg"], (await A.Put($"/forms/{id}", new { name = "Wall 2" }))["publicFields"].AsArray().Select(f => f!.GetValue<string>()));
        Assert.Empty((await A.Put($"/forms/{id}", new { publicFields = Array.Empty<string>() }))["publicFields"].AsArray());
        // a form with no public field is not a collection
        var collections = await A.Get($"/sites/{_siteId}/data/collections");
        Assert.DoesNotContain(collections.Items, c => c!["source"]!.GetValue<string>() == "forms");
    }

    [Fact]
    public async Task Dropping_a_field_of_the_form_drops_it_from_the_public_fields_on_the_next_save()
    {
        await StartSite();
        var id = Id(await NewForm("[\"name\", \"msg\"]"));
        var res = await A.Put($"/forms/{id}", new { fields = new[] { new { name = "name", label = "Name", type = "text" } } });
        Assert.Equal(200, res.Status);
        Assert.Equal(["name"], res["publicFields"].AsArray().Select(f => f!.GetValue<string>()));
    }

    [Fact]
    public async Task A_stored_public_field_named_id_or_created_at_is_ignored_when_the_collection_is_built()
    {
        await StartSite();
        var store = H.Host.Services.GetRequiredService<ISiteStore>();
        await store.SaveFormAsync(new FormRecord
        {
            Id = "OLDFORM", SiteId = _siteId, Name = "Old", Fields = JsonNode.Parse(FormFields.Replace("]", ", { \"name\": \"createdAt\", \"label\": \"Created\", \"type\": \"text\" }]"))!.AsArray(), PublicFields = ["id", "name", "createdAt"], UpdatedAt = "2026-12-30T10:00:00.000Z",
        }, true);
        var collections = await A.Get($"/sites/{_siteId}/data/collections");
        var form = collections.Items.First(c => c!["source"]!.GetValue<string>() == "forms")!;
        Assert.Equal("forms/oldform", form["id"]!.GetValue<string>());
        Assert.Equal(["name", "id", "createdAt"], form["fields"]!.AsArray().Select(f => f!["name"]!.GetValue<string>()));
        Assert.Equal("id", form["keyField"]!.GetValue<string>());
        Assert.Equal("date", form["fields"]![2]!["type"]!.GetValue<string>());
    }

    // ---------------------------------------------------------------- approved submissions (13h)

    private async Task<string> Submit(string formId, string name)
    {
        var res = await A.PostFormJson(formId, new Dictionary<string, string> { ["name"] = name, ["msg"] = $"msg of {name}", ["email"] = "private@example.com" });
        Assert.Equal(201, res.Status);
        var store = H.Host.Services.GetRequiredService<ISiteStore>();
        return (await store.ListSubmissionsAsync(formId, null, 0, 100)).Items.First(s => s.Data["name"]?.GetValue<string>() == name).Id;
    }

    private async Task<(string Id, JsonNode Body)> Status(string submission, string status)
    {
        var res = await A.Patch($"/submissions/{submission}", new { status });
        Assert.Equal(200, res.Status);
        return (submission, res.Body!);
    }

    [Fact]
    public async Task Approving_a_submission_audits_it_drops_the_forms_rows_and_shows_only_public_fields_in_the_collection()
    {
        await StartSite();
        var formId = Id(await NewForm());
        await A.Put($"/sites/{_siteId}", new { dataCollections = Array.Empty<string>() });
        var s1 = await Submit(formId, "ann");
        var s2 = await Submit(formId, "bob");
        var changed = new List<IReadOnlyDictionary<string, object?>>();
        using var _ = H.Host.Services.GetRequiredService<IQdEventBus>().Subscribe(SiteDataConstants.DataChangedEvent, (e, _) =>
        {
            lock (changed) changed.Add(e.Data);
            return Task.CompletedTask;
        });
        var collection = $"forms/{formId.ToLowerInvariant()}";
        var site = (await H.Service.Store.GetSiteAsync(_siteId))!;
        Assert.Empty((await H.Service.Data.RowsAsync(site, collection)).Rows);
        var (_, approved) = await Status(s1, "approved");
        Assert.Equal("approved", approved["status"]!.GetValue<string>());
        var sample = await A.Post($"/sites/{_siteId}/data/rows", new { collection });
        Assert.Equal(200, sample.Status);
        Assert.Equal(1, sample["rows"].AsArray().Count);
        sample["rows"][0].AssertHolds($$"""{ "name": "ann", "msg": "msg of ann", "id": "{{s1}}" }""");
        Assert.Equal(["createdAt", "id", "msg", "name"], sample["rows"][0]!.SortedKeys());
        await Status(s2, "spam");
        Assert.Equal(1, (await A.Post($"/sites/{_siteId}/data/rows", new { collection }))["rows"].AsArray().Count);
        var audit = await H.AuditEventsAsync();
        Assert.Contains("site.submission.approve", audit);
        await Status(s1, "read");
        Assert.Contains("site.submission.unapprove", await H.AuditEventsAsync());
        Assert.Empty((await A.Post($"/sites/{_siteId}/data/rows", new { collection }))["rows"].AsArray());
        await Task.Delay(100);
        lock (changed) Assert.True(changed.Count(d => (string?)d["source"] == "forms") >= 2);
        // a change between two other statuses is no approval (it is audited as a status change only)
        int Count(List<string> audit, string name) => audit.Count(e => e == name);
        var before = await H.AuditEventsAsync();
        await Status(s1, "new");
        var after = await H.AuditEventsAsync();
        Assert.Equal(Count(before, "site.submission.approve"), Count(after, "site.submission.approve"));
        Assert.Equal(Count(before, "site.submission.unapprove"), Count(after, "site.submission.unapprove"));
        Assert.Equal(Count(before, "site.submission.status") + 1, Count(after, "site.submission.status"));
    }

    [Fact]
    public async Task The_submissions_list_filters_by_the_approved_status_and_deleting_an_approved_one_drops_the_rows()
    {
        await StartSite();
        var formId = Id(await NewForm());
        var s1 = await Submit(formId, "ann");
        await Status(s1, "approved");
        Assert.Equal(1, (await A.Get($"/forms/{formId}/submissions?status=approved"))["total"].GetValue<int>());
        Assert.Equal((400, "invalid", "status"), (await A.Get($"/forms/{formId}/submissions?status=maybe")).Error);
        var collection = $"forms/{formId.ToLowerInvariant()}";
        Assert.Single((await A.Post($"/sites/{_siteId}/data/rows", new { collection }))["rows"].AsArray());
        Assert.Equal(204, (await A.Delete($"/submissions/{s1}")).Status);
        Assert.Empty((await A.Post($"/sites/{_siteId}/data/rows", new { collection }))["rows"].AsArray());
    }

    [Fact]
    public async Task The_purge_of_old_submissions_keeps_the_approved_ones()
    {
        await StartSite();
        var formId = Id((await A.Post($"/sites/{_siteId}/forms", new JsonObject { ["name"] = "Wall", ["fields"] = JsonNode.Parse(FormFields), ["publicFields"] = JsonNode.Parse("[\"name\"]"), ["retentionDays"] = 30 })).Body!);
        var old = await Submit(formId, "old");
        var oldApproved = await Submit(formId, "kept");
        await Status(oldApproved, "approved");
        H.Time.Advance(TimeSpan.FromDays(40));
        Assert.Equal(1, await H.Service.PurgeSubmissionsAsync());
        var store = H.Host.Services.GetRequiredService<ISiteStore>();
        Assert.Null(await store.GetSubmissionAsync(old));
        Assert.NotNull(await store.GetSubmissionAsync(oldApproved));
    }

    [Fact]
    public async Task An_item_page_of_a_form_answers_only_the_approved_submissions_of_its_own_form()
    {
        await StartSite();
        var form = Id(await NewForm());
        var other = Id((await A.Post($"/sites/{_siteId}/forms", new JsonObject { ["name"] = "Other", ["fields"] = JsonNode.Parse(FormFields), ["publicFields"] = JsonNode.Parse("[\"name\"]") })).Body!);
        var approved = await Submit(form, "ann");
        var pending = await Submit(form, "bob");
        var foreign = await Submit(other, "eve");
        await Status(approved, "approved");
        await Status(foreign, "approved");
        var site = (await H.Service.Store.GetSiteAsync(_siteId))!;
        var collection = $"forms/{form.ToLowerInvariant()}";
        Assert.Equal("ann", (await H.Service.Data.RowAsync(site, collection, approved))!["name"]);
        foreach (var key in new[] { pending, foreign, "NOPE" }) Assert.Null(await H.Service.Data.RowAsync(site, collection, key));
        foreach (var status in new[] { "new", "read", "spam" })
        {
            await Status(approved, status);
            Assert.Null(await H.Service.Data.RowAsync(site, collection, approved));
        }
    }

    [Fact]
    public async Task Forms_changes_drop_the_rows_only_when_the_form_is_or_was_a_collection()
    {
        await StartSite();
        var events = new List<IReadOnlyDictionary<string, object?>>();
        using var _ = H.Host.Services.GetRequiredService<IQdEventBus>().Subscribe(SiteDataConstants.DataChangedEvent, (e, _) =>
        {
            lock (events) events.Add(e.Data);
            return Task.CompletedTask;
        });
        async Task<int> Count()
        {
            await Task.Delay(100);
            lock (events) return events.Count(d => (string?)d["source"] == "forms");
        }
        var plain = Id((await A.Post($"/sites/{_siteId}/forms", new JsonObject { ["name"] = "Plain", ["fields"] = JsonNode.Parse(FormFields) })).Body!);
        Assert.Equal(0, await Count());
        await A.Put($"/forms/{plain}", new { name = "Plain 2" });
        await A.Delete($"/forms/{plain}");
        Assert.Equal(0, await Count());
        var wall = Id(await NewForm());
        Assert.Equal(1, await Count());
        await A.Put($"/forms/{wall}", new { publicFields = Array.Empty<string>() });
        Assert.Equal(2, await Count());
        await A.Put($"/forms/{wall}", new { name = "x" });
        Assert.Equal(2, await Count());
        await A.Put($"/forms/{wall}", new { publicFields = new[] { "name" } });
        await A.Delete($"/forms/{wall}");
        Assert.Equal(4, await Count());
    }
}

public sealed class SiteDataPagesFormsMemoryTests() : SiteDataPagesFormsTests(SiteStoreKind.Memory);

public sealed class SiteDataPagesFormsSqliteTests() : SiteDataPagesFormsTests(SiteStoreKind.Sqlite);
