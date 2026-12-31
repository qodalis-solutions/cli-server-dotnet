using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Site;
using static Qodalis.Server.Tests.SiteApi;

namespace Qodalis.Server.Tests;

/// <summary>
/// Site texts (named values a block field shows through a binding) and the maintenance of one site (port of the Node <c>site-texts.test.ts</c>, <c>site-maintenance-json.test.ts</c> and the
/// maintenance cases of <c>site-flows-content.test.ts</c>, minus the flow steps), on both stores. This server does not render: a text change answers <c>render_on_client</c>.
/// </summary>
public abstract class SiteTextsTests(SiteStoreKind kind) : SiteTestBase(kind)
{
    private string _siteId = "";
    private string _home = "";

    private async Task Begin(string prefix = "/p")
    {
        await Start();
        var site = await A.Site($$"""{ "pathPrefix": "{{prefix}}" }""");
        _siteId = Id(site);
        _home = site["homePageId"]!.GetValue<string>();
    }

    private static string Bound(string id, string name) => $$"""{ "id": "{{id}}", "type": "richText", "settings": { "body": { "bind": { "text": "{{name}}" } } } }""";

    private Task<Res> Put(string name, string value, string? user = null) => A.Put($"/sites/{_siteId}/texts/{name}", new { value }, user);

    [Fact]
    public async Task A_text_is_set_listed_paged_and_deleted_and_the_same_value_again_changes_nothing()
    {
        await Begin();
        var first = await Put("announcement", "Open today");
        Assert.Equal(200, first.Status);
        Assert.Equal(("announcement", "Open today", true, false), (first["name"]!.GetValue<string>(), first["value"]!.GetValue<string>(), first["changed"]!.GetValue<bool>(), first["rebuilt"]!.GetValue<bool>()));
        // the site is not live: nothing to build again, so no reason either
        Assert.Null(first.Body!["reason"]);
        var again = await Put("announcement", "Open today");
        Assert.Equal((false, false), (again["changed"]!.GetValue<bool>(), again["rebuilt"]!.GetValue<bool>()));
        Assert.True((await Put("hours", "9 to 5")).Body!["changed"]!.GetValue<bool>());
        var list = await A.Get($"/sites/{_siteId}/texts?size=1&page=1");
        Assert.Equal(2, list["total"]!.GetValue<int>());
        Assert.Equal(("announcement", "Open today"), (list.Items[0]!["name"]!.GetValue<string>(), list.Items[0]!["value"]!.GetValue<string>()));
        Assert.Equal("hours", (await A.Get($"/sites/{_siteId}/texts?size=1&page=2")).Items[0]!["name"]!.GetValue<string>());
        Assert.Equal(204, (await A.Delete($"/sites/{_siteId}/texts/hours")).Status);
        var gone = await A.Delete($"/sites/{_siteId}/texts/hours");
        Assert.Equal((404, "not_found"), (gone.Status, gone.Code));
        Assert.Equal(1, (await A.Get($"/sites/{_siteId}/texts")).Body!["total"]!.GetValue<int>());
        Assert.Equal(404, (await A.Get("/sites/nope/texts")).Status);
        Assert.Equal(404, (await A.Put("/sites/nope/texts/a", new { value = "x" })).Status);
    }

    [Fact]
    public async Task A_change_of_a_text_of_a_live_site_is_saved_and_says_render_on_client_and_the_next_bundle_carries_the_texts()
    {
        await Begin();
        await Put("announcement", "v1");
        var page = Id(await A.Page(_siteId, $$"""{ "title": "Bar", "slug": "bar", "document": {{DocOf(Bound("note", "announcement"))}} }"""));
        await A.Publish(_siteId, [_home, page]);
        var stampBefore = (await A.BundleOf(_siteId))["stamp"]!.GetValue<string>();
        var live = await Put("announcement", "v2");
        Assert.Equal((true, false, false, "render_on_client"), (live["changed"]!.GetValue<bool>(), live["rebuilt"]!.GetValue<bool>(), live["live"]!.GetValue<bool>(), live["reason"]!.GetValue<string>()));
        // the same value: nothing changed, nothing to say
        Assert.Null((await Put("announcement", "v2")).Body!["reason"]);
        var bundle = await A.BundleOf(_siteId);
        Assert.Equal("v2", bundle["bundle"]!["site"]!["texts"]!["announcement"]!.GetValue<string>());
        Assert.NotEqual(stampBefore, bundle["stamp"]!.GetValue<string>());
        // a site without texts has no `texts` in its bundle
        await A.Delete($"/sites/{_siteId}/texts/announcement?force=1");
        Assert.Null((await A.BundleOf(_siteId))["bundle"]!["site"]!["texts"]);
    }

    [Fact]
    public async Task Names_and_values_are_checked_with_the_engines_codes_and_a_site_holds_at_most_100_texts()
    {
        await Begin();
        var badName = await Put("Bad-Name", "x");
        Assert.Equal((400, "invalid_text_name", "name"), (badName.Status, badName.Code, badName.Field));
        var notText = await A.Put($"/sites/{_siteId}/texts/ok", new { value = 5 });
        Assert.Equal((400, "value"), (notText.Status, notText.Field));
        Assert.Equal(400, (await A.Put($"/sites/{_siteId}/texts/ok", "[]")).Status);
        Assert.Equal("invalid_text_value", (await Put("long", new string('x', 2001))).Code);
        Assert.Equal(200, (await Put("exact", new string('x', 2000))).Status);
        Assert.Equal("invalid_text_value", (await Put("ctl", "a\u0001b")).Code);
        Assert.Equal(200, (await Put("lines", "a\nb\tc")).Status);
        // a lone surrogate written as an escape is a text, but not a valid one
        var lone = await A.Put($"/sites/{_siteId}/texts/lone", "{ \"value\": \"a\\ud800b\" }");
        Assert.Equal((400, "invalid_text_value"), (lone.Status, lone.Code));
        Assert.Equal(200, (await Put("pair", "a 😀 b")).Status);
        Assert.Equal(200, (await A.Put($"/sites/{_siteId}/texts/{new string('a', 40)}", new { value = "x" })).Status);
        Assert.Equal("invalid_text_name", (await A.Put($"/sites/{_siteId}/texts/{new string('a', 41)}", new { value = "x" })).Code);
        var held = (await A.Get($"/sites/{_siteId}/texts")).Body!["total"]!.GetValue<int>();
        Assert.Equal(4, held);
        for (var i = 0; i < 100 - held; i++) Assert.Equal(200, (await Put($"t{i}", "v")).Status);
        var over = await Put("one_more", "v");
        Assert.Equal((400, "too_many_texts"), (over.Status, over.Code));
        Assert.Equal(100, (await A.Get($"/sites/{_siteId}/texts")).Body!["total"]!.GetValue<int>());
    }

    [Fact]
    public async Task A_text_says_where_it_is_used_deleting_a_used_text_is_409_text_in_use_unless_force_which_keeps_its_last_value_as_plain_text()
    {
        await Begin();
        await Put("announcement", "Open today");
        await Put("unused", "x");
        var page = await A.Page(_siteId, $$"""{ "title": "Bar", "slug": "bar", "document": {{DocOf(Bound("note", "announcement"))}} }""");
        var part = await A.Post($"/sites/{_siteId}/parts", $$"""{ "kind": "shared", "name": "Note", "document": {{DocOf(Bound("n2", "announcement"))}} }""");
        Assert.Equal(201, part.Status);
        var items = (await A.Get($"/sites/{_siteId}/texts")).Items;
        var used = items.Single(t => t!["name"]!.GetValue<string>() == "announcement")!["usedBy"]!.AsArray();
        Assert.Equal(2, used.Count);
        Assert.Equal((Id(page), "Bar"), (used[0]!["pageId"]!.GetValue<string>(), used[0]!["pageTitle"]!.GetValue<string>()));
        Assert.Equal((part.Id, "Note"), (used[1]!["partId"]!.GetValue<string>(), used[1]!["partName"]!.GetValue<string>()));
        Assert.Empty(items.Single(t => t!["name"]!.GetValue<string>() == "unused")!["usedBy"]!.AsArray());

        var refused = await A.Delete($"/sites/{_siteId}/texts/announcement");
        Assert.Equal((409, "text_in_use", 2), (refused.Status, refused.Code, refused.Body!["usedBy"]!.AsArray().Count));
        Assert.Equal(204, (await A.Delete($"/sites/{_siteId}/texts/unused")).Status);
        Assert.Equal(204, (await A.Delete($"/sites/{_siteId}/texts/announcement?force=1")).Status);

        var after = await A.Get($"/pages/{Id(page)}");
        Assert.Contains("Open today", after.Text);
        Assert.DoesNotContain("\"bind\"", after.Text);
        Assert.Equal(page["revision"]!.GetValue<int>() + 1, after["revision"]!.GetValue<int>());
        var partAfter = await A.Get($"/parts/{part.Id}");
        Assert.Contains("Open today", partAfter.Text);
        Assert.DoesNotContain("\"bind\"", partAfter.Text);
        Assert.Equal(0, (await A.Get($"/sites/{_siteId}/texts")).Body!["total"]!.GetValue<int>());
        // ?force=true is the same as 1; a text no page shows needs no force
        await Put("again", "x");
        Assert.Equal(204, (await A.Delete($"/sites/{_siteId}/texts/again?force=true")).Status);
    }

    [Fact]
    public async Task Texts_need_site_read_to_list_and_site_edit_to_change_a_text_and_the_audit_and_the_site_changed_hook_see_them()
    {
        await Begin();
        const string reader = "rita;site:read", editor = "ed;site:read,site:edit";
        Assert.Equal(200, (await A.Get($"/sites/{_siteId}/texts", reader)).Status);
        Assert.Equal(403, (await Put("a", "x", reader)).Status);
        Assert.Equal(403, (await A.Delete($"/sites/{_siteId}/texts/a", reader)).Status);
        Assert.Equal(200, (await Put("a", "x", editor)).Status);
        Assert.Equal(204, (await A.Delete($"/sites/{_siteId}/texts/a", editor)).Status);
        var audit = await H.AuditEventsAsync();
        Assert.Contains("site.text.set", audit);
        Assert.Contains("site.text.delete", audit);
    }

    [Fact]
    public async Task A_change_to_a_text_is_a_new_revision_of_the_site_and_a_stale_site_is_not_overwritten()
    {
        await Begin();
        var before = (await A.Get($"/sites/{_siteId}")).Body!["revision"]!.GetValue<int>();
        await Put("a", "x");
        Assert.Equal(before + 1, (await A.Get($"/sites/{_siteId}")).Body!["revision"]!.GetValue<int>());
        // an unchanged value does not bump it
        await Put("a", "x");
        Assert.Equal(before + 1, (await A.Get($"/sites/{_siteId}")).Body!["revision"]!.GetValue<int>());
        // the texts survive an ordinary save of the site
        Assert.Equal(200, (await A.Put($"/sites/{_siteId}", new { title = "New title" })).Status);
        Assert.Equal(1, (await A.Get($"/sites/{_siteId}/texts")).Body!["total"]!.GetValue<int>());
    }

    // ---------------------------------------------------------------- maintenance

    [Fact]
    public async Task The_site_json_carries_maintenance_null_or_a_message_while_it_is_on()
    {
        await Begin();
        Assert.Null((await A.Get($"/sites/{_siteId}")).Body!["maintenance"]);
        Assert.True((await A.Get($"/sites/{_siteId}")).Body!.AsObject().ContainsKey("maintenance"));
        var on = await A.Post($"/sites/{_siteId}/maintenance", new { on = true, message = "Back at noon" });
        Assert.Equal(200, on.Status);
        Assert.Equal((_siteId, true, "Back at noon"), (on["siteId"]!.GetValue<string>(), on["maintenance"]!.GetValue<bool>(), on["message"]!.GetValue<string>()));
        Assert.Equal("Back at noon", (await A.Get($"/sites/{_siteId}")).Body!["maintenance"]!["message"]!.GetValue<string>());
        Assert.Equal("Back at noon", (await A.Get("/sites")).Items[0]!["maintenance"]!["message"]!.GetValue<string>());
        var off = await A.Post($"/sites/{_siteId}/maintenance", new { on = false, message = "ignored" });
        Assert.Equal((false, ""), (off["maintenance"]!.GetValue<bool>(), off["message"]!.GetValue<string>()));
        Assert.Null((await A.Get($"/sites/{_siteId}")).Body!["maintenance"]);
    }

    [Fact]
    public async Task A_site_in_maintenance_answers_503_with_its_message_for_every_address_and_the_other_sites_are_not_touched()
    {
        await Begin();
        var other = await A.Site("""{ "name": "Other", "pathPrefix": "/o" }""");
        await A.Publish(_siteId, [_home]);
        await A.Publish(Id(other), [other["homePageId"]!.GetValue<string>()]);
        Assert.Equal(200, (await A.Fetch("/p")).Status);
        Assert.Equal(200, (await A.Post($"/sites/{_siteId}/maintenance", new { on = true, message = "Back at noon <b>" })).Status);
        // the routing table is read again at once (the audit of the change drops it)
        foreach (var path in new[] { "/p", "/p/", "/p/anything", "/p/assets/x.css" })
        {
            var down = await A.Fetch(path);
            Assert.Equal((503, "300", "no-store"), (down.Status, down.Header("Retry-After"), down.Header("Cache-Control")));
            Assert.StartsWith("text/html", down.Header("Content-Type"));
            Assert.Contains("Back at noon &lt;b&gt;", down.Text);
        }
        Assert.Equal(200, (await A.Fetch("/o")).Status);
        // HEAD answers the same without a body
        var head = await A.Fetch("/p", method: HttpMethod.Head);
        Assert.Equal(503, head.Status);
        Assert.Empty(head.Text);
        Assert.Equal(200, (await A.Post($"/sites/{_siteId}/maintenance", new { on = false })).Status);
        Assert.Equal(200, (await A.Fetch("/p")).Status);
        Assert.Contains("site.site.maintenance", await H.AuditEventsAsync());
    }

    [Fact]
    public async Task An_empty_message_gets_the_default_sentence_and_a_message_over_300_characters_is_400()
    {
        await Begin();
        await A.Publish(_siteId, [_home]);
        await A.Post($"/sites/{_siteId}/maintenance", new { on = true });
        Assert.Contains("This site is being updated.", (await A.Fetch("/p")).Text);
        Assert.Equal((200, "x"), ((await A.Post($"/sites/{_siteId}/maintenance", new { on = true, message = new string('x', 300) })).Status, "x"));
        var tooLong = await A.Post($"/sites/{_siteId}/maintenance", new { on = true, message = new string('x', 301) });
        Assert.Equal((400, "message"), (tooLong.Status, tooLong.Field));
        var noFlag = await A.Post($"/sites/{_siteId}/maintenance", new { message = "x" });
        Assert.Equal((400, "on"), (noFlag.Status, noFlag.Field));
        Assert.Equal((400, "on"), ((await A.Post($"/sites/{_siteId}/maintenance", new { on = "yes" })).Status, "on"));
        Assert.Equal(404, (await A.Post("/sites/nope/maintenance", new { on = true })).Status);
    }

    [Fact]
    public async Task Maintenance_needs_site_admin()
    {
        await Begin();
        var weak = await A.Post($"/sites/{_siteId}/maintenance", new { on = true }, "ed;site:read,site:edit,site:publish");
        Assert.Equal(403, weak.Status);
        Assert.Null((await A.Get($"/sites/{_siteId}")).Body!["maintenance"]);
        Assert.Equal(200, (await A.Post($"/sites/{_siteId}/maintenance", new { on = true }, "ad;site:read,site:admin")).Status);
    }

    [Fact]
    public async Task A_form_post_to_a_site_in_maintenance_is_503_maintenance_with_Retry_After_and_nothing_is_stored()
    {
        await Begin();
        var form = Id(await A.Form(_siteId));
        Assert.Equal(201, (await A.PostFormJson(form, new Dictionary<string, string> { ["a"] = "ada" })).Status);
        await A.Post($"/sites/{_siteId}/maintenance", new { on = true });
        var count = (await A.Get($"/forms/{form}/submissions")).Body!["total"]!.GetValue<int>();
        foreach (var accept in new string?[] { "application/json", null })
        {
            var refused = await A.PostForm(form, new Dictionary<string, string> { ["a"] = "bob" }, accept);
            Assert.Equal((503, "300", "maintenance"), (refused.Status, refused.Header("Retry-After"), refused.Code));
        }
        Assert.Equal(count, (await A.Get($"/forms/{form}/submissions")).Body!["total"]!.GetValue<int>());
        await A.Post($"/sites/{_siteId}/maintenance", new { on = false });
        Assert.Equal(201, (await A.PostFormJson(form, new Dictionary<string, string> { ["a"] = "cy" })).Status);
    }
}

public sealed class SiteTextsMemoryTests() : SiteTextsTests(SiteStoreKind.Memory);

public sealed class SiteTextsSqliteTests() : SiteTextsTests(SiteStoreKind.Sqlite);
