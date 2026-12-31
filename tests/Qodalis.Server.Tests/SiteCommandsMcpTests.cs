using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Users.Extensions;
using Qodalis.Server.Plugin.Site;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Config;
using static Qodalis.Server.Tests.SiteApi;

namespace Qodalis.Server.Tests;

/// <summary>
/// The site plugin's terminal commands and MCP tools: output, paging, errors, read-only, the client-render server, permissions (port of the Node
/// <c>site-commands-mcp.test.ts</c>). This server never renders, so the commands that publish always answer where to publish; the fourteen tools include the two of dynamic data and the two of themes.
/// </summary>
public abstract class SiteCommandsTests(SiteStoreKind kind) : SiteTestBase(kind)
{
    private string _siteId = "";
    private string _home = "";
    private string _about = "";

    private async Task StartSite(Action<QdBuilder>? qd = null, Action<SiteOptions>? options = null, bool users = false)
    {
        await Start(options, qd == null && !users ? null : c =>
        {
            qd?.Invoke(c);
        });
        var site = await A.Site("""{ "name": "Demo" }""");
        _siteId = Id(site);
        _home = Id(site, "homePageId");
        _about = Id(await A.Page(_siteId, $$"""{ "title": "About", "document": {{Doc(("b1", "About us"))}} }"""));
    }

    private ICliCommandRegistry Registry => H.Host.Services.GetRequiredService<ICliCommandRegistry>();

    private async Task<(int ExitCode, string Plain)> Run(string line)
    {
        var (exit, text) = await ConfigCommands.PlainAsync(H.Client, Registry, line);
        return (exit, text);
    }

    private static JsonNode JsonOf(string text) => JsonNode.Parse(text[text.IndexOfAny(['{', '['])..])!;

    [Fact]
    public async Task Parts_list_paged_kind_q_json_show_with_the_usage_and_rm_a_part_in_use_is_refused()
    {
        await StartSite();
        var header = (await A.Post($"/sites/{_siteId}/parts", """{ "kind": "header", "name": "Top bar" }""")).Body!;
        var shared = (await A.Post($"/sites/{_siteId}/parts", """{ "kind": "shared", "name": "Signup" }""")).Body!;
        Assert.Matches("Top bar", (await Run($"site parts list {_siteId}")).Plain);
        Assert.Equal(["Signup"], JsonOf((await ConfigCommands.RunAsync(H.Client, Registry, $"site parts list {_siteId} --kind shared --json")).Text)["items"]!.AsArray().Select(p => p!["name"]!.GetValue<string>()));
        Assert.Equal(1, JsonOf((await ConfigCommands.RunAsync(H.Client, Registry, $"site parts list {_siteId} --q top --json")).Text)["total"]!.GetValue<int>());
        Assert.Matches("usage: site parts list <site>", (await Run("site parts list")).Plain);
        await A.Put($"/sites/{_siteId}", new JsonObject { ["header"] = Id(header) });
        var shown = (await Run($"site parts show {Id(header)}")).Plain;
        Assert.Matches(@"Top bar \(header\)", shown);
        Assert.Matches("site header", shown);
        Assert.Matches("in use", (await Run($"site parts rm {Id(header)} --yes")).Plain);
        Assert.Matches("Would delete 1 part", (await Run($"site parts rm {Id(shared)}")).Plain);
        Assert.Matches("Deleted 1", (await Run($"site parts rm {Id(shared)} --yes")).Plain);
    }

    [Fact]
    public async Task Sites_list_a_table_with_the_address_and_state_paging_json_empty_state()
    {
        await Start();
        Assert.Contains("No sites", (await Run("site sites list")).Plain);
        var s1 = await A.Site("""{ "name": "One", "pathPrefix": "/one" }""");
        await A.Site("""{ "name": "Two", "pathPrefix": "/two" }""");
        await A.Publish(Id(s1), [Id(s1, "homePageId")]);
        var list = await ConfigCommands.RunAsync(H.Client, Registry, "site sites list");
        var table = list.Body.GetProperty("outputs").EnumerateArray().First(o => o.GetProperty("type").GetString() == "table");
        Assert.Equal(2, table.GetProperty("rows").GetArrayLength());
        var plain = (await Run("site sites list")).Plain;
        Assert.Matches("One", plain);
        Assert.Matches("live", plain);
        var paged = JsonOf((await ConfigCommands.RunAsync(H.Client, Registry, "site sites list --json --take 1 --skip 1")).Text);
        Assert.Equal((1, 2), (paged["items"]!.AsArray().Count, paged["total"]!.GetValue<int>()));
        // the bare command is the list
        Assert.Matches("One", (await Run("site sites")).Plain);
    }

    [Fact]
    public async Task Pages_list_with_state_json_errors_for_a_missing_argument_or_site()
    {
        await StartSite();
        Assert.Matches("/about", (await Run($"site pages list {_siteId}")).Plain);
        Assert.Contains("No pages", (await Run($"site pages list {_siteId} --state published")).Plain);
        Assert.Single(JsonOf((await ConfigCommands.RunAsync(H.Client, Registry, $"site pages list {_siteId} --json --take 1")).Text)["items"]!.AsArray());
        Assert.Matches("usage: site pages list <site>", (await Run("site pages list")).Plain);
        Assert.Matches("Error: site not found", (await Run("site pages list nope")).Plain);
        Assert.Equal(1, (await Run($"site pages list {_siteId} --state bogus")).ExitCode);
    }

    [Fact]
    public async Task Pages_publish_and_unpublish_end_with_1_here_and_say_where_to_publish_rm_deletes_drafts()
    {
        await StartSite();
        foreach (var line in new[] { $"site pages publish {_about}", $"site pages unpublish {_about}", $"site publish {_siteId}" })
        {
            var res = await Run(line);
            Assert.Equal((line, 1), (line, res.ExitCode));
            Assert.Matches("publish from the Console or with `site-engine publish`", res.Plain);
        }
        Assert.Matches("usage: site pages publish", (await Run("site pages publish")).Plain);
        Assert.Matches("Would delete 1 page", (await Run($"site pages rm {_about}")).Plain);
        Assert.Matches("Deleted 1 page", (await Run($"site pages rm {_about} --yes")).Plain);
        Assert.Matches("Error: page not found", (await Run("site pages rm nope --yes")).Plain);
    }

    [Fact]
    public async Task Versions_list_and_activate()
    {
        await StartSite();
        await A.Publish(_siteId, [_home, _about]);
        await A.Publish(_siteId);
        Assert.Matches("live", (await Run($"site versions list {_siteId}")).Plain);
        var first = (await A.Get($"/sites/{_siteId}/versions")).Items.First(v => v!["number"]!.GetValue<int>() == 1)!;
        Assert.Matches("Would make version 1 the live one", (await Run($"site versions activate {Id(first)}")).Plain);
        Assert.Matches("Version 1 is live", (await Run($"site versions activate {Id(first)} --yes")).Plain);
        Assert.Equal(Id(first), (await A.Get($"/sites/{_siteId}")).Body!["activeVersionId"]!.GetValue<string>());
        Assert.Matches("Error: version not found", (await Run("site versions activate nope --yes")).Plain);
        Assert.Equal(2, JsonOf((await ConfigCommands.RunAsync(H.Client, Registry, $"site versions list {_siteId} --json")).Text)["total"]!.GetValue<int>());
    }

    [Fact]
    public async Task Redirects_list_add_and_rm_forms_list_and_submissions_media_list_and_rm_export()
    {
        await StartSite();
        Assert.Contains("No redirects", (await Run($"site redirects list {_siteId}")).Plain);
        Assert.Matches("Redirect /old -> /about added", (await Run($"site redirects add {_siteId} /old /about")).Plain);
        var red = (await A.Get($"/sites/{_siteId}/redirects")).Items[0]!;
        Assert.Matches("/old", (await Run($"site redirects list {_siteId}")).Plain);
        Assert.Matches("usage: site redirects add", (await Run($"site redirects add {_siteId} /x")).Plain);
        Assert.Equal(1, (await Run($"site redirects add {_siteId} /old /again")).ExitCode);
        Assert.Matches("Would delete the redirect", (await Run($"site redirects rm {Id(red)}")).Plain);
        Assert.Matches("Redirect deleted", (await Run($"site redirects rm {Id(red)} --yes")).Plain);

        var form = await A.Form(_siteId, null, "Contact");
        Assert.Matches("Contact", (await Run($"site forms list {_siteId}")).Plain);
        Assert.Contains("No submissions", (await Run($"site forms submissions {Id(form)}")).Plain);
        await A.PostForm(Id(form), new() { ["a"] = "hello there" });
        Assert.Matches("hello there", (await Run($"site forms submissions {Id(form)}")).Plain);
        Assert.Contains("No submissions", (await Run($"site forms submissions {Id(form)} --status spam")).Plain);

        var media = (await A.Upload(_siteId, SiteTestHost.Png, "pic.png")).Body!;
        Assert.Matches(@"pic\.png", (await Run($"site media list {_siteId}")).Plain);
        Assert.Contains("No files linked", (await Run($"site media list {_siteId} --q nothing")).Plain);
        Assert.Matches("Would unlink 1 file", (await Run($"site media rm {Id(media)}")).Plain);
        Assert.Matches("Unlinked 1 file", (await Run($"site media rm {Id(media)} --yes")).Plain);

        Assert.Matches("has no live version", (await Run($"site export {_siteId}")).Plain);
        await A.Publish(_siteId, [_home, _about]);
        var active = (await A.Get($"/sites/{_siteId}")).Body!["activeVersionId"]!.GetValue<string>();
        Assert.Equal($"{SiteTestHost.Admin}/versions/{active}/export", (await Run($"site export {_siteId}")).Plain.Trim());
    }

    [Fact]
    public async Task Data_collections_and_data_sets_list_what_is_offered_json_paging_and_the_empty_state()
    {
        await StartSite(SiteDataHost.With(new SiteTestExplorer(), new FakeSiteSource()));
        var collections = (await Run($"site data collections {_siteId}")).Plain;
        Assert.Matches(@"fake/items \| Items \| slug", collections);
        Assert.Matches("title, slug, n, ok, tags", collections);
        Assert.Matches("no", collections);
        await A.Put($"/sites/{_siteId}", new { dataCollections = new[] { "fake/items" } });
        Assert.Matches(@"fake/items.*\| yes", (await Run($"site data collections {_siteId}")).Plain);
        var json = JsonOf((await Run($"site data collections {_siteId} --json --take 1")).Plain);
        Assert.Single(json["items"]!.AsArray());
        Assert.True(json["total"]!.GetValue<int>() >= 1);
        Assert.NotEqual(0, (await Run("site data collections")).ExitCode);
        Assert.NotEqual(0, (await Run("site data collections nope")).ExitCode);

        Assert.Contains("No data sets", (await Run("site data sets")).Plain);
        await A.Post("/datasets", new { id = "sales", name = "Sales", source = "db", query = "SELECT a FROM t", keyField = "a", fields = new[] { new { name = "a", type = "text" } } });
        var sets = (await Run("site data sets")).Plain;
        Assert.Matches(@"sales \| Sales \| db \| a \| 1", sets);
        Assert.Equal("sales", JsonOf((await Run("site data sets --json")).Plain)["items"]![0]!["id"]!.GetValue<string>());
    }

    [Fact]
    public async Task Data_sets_without_a_data_explorer_say_so()
    {
        await StartSite(SiteDataHost.With(null, new FakeSiteSource()));
        var run = await Run("site data sets");
        Assert.NotEqual(0, run.ExitCode);
        Assert.Matches("(?i)data explorer", run.Plain);
    }
}

public sealed class SiteCommandsMemoryTests() : SiteCommandsTests(SiteStoreKind.Memory);

public sealed class SiteCommandsSqliteTests() : SiteCommandsTests(SiteStoreKind.Sqlite);

public abstract class SiteMcpTests(SiteStoreKind kind) : SiteTestBase(kind)
{
    private static readonly string[] Own =
        ["site_block_set", "site_blocks_catalog", "site_data_collections", "site_datasets_list", "site_form_submissions_list", "site_maintenance_set", "site_menu_item_set", "site_page_create", "site_page_get", "site_page_update", "site_pages_list", "site_part_get", "site_parts_list", "site_publish", "site_script_presets_list", "site_script_set", "site_scripts_list", "site_sites_list", "site_submission_values_set", "site_theme_apply", "site_themes_list", "site_themes_store_list"];

    private string _siteId = "";
    private string _home = "";
    private string _about = "";

    private async Task StartMcp(Action<QdBuilder>? qd = null, bool mcp = true, Action<Microsoft.AspNetCore.Builder.IApplicationBuilder>? afterRouting = null, bool data = true)
    {
        await Start(qd: c =>
        {
            qd?.Invoke(c);
            if (mcp) c.AddMcp();
        }, afterRouting: afterRouting);
        if (!data) return;
        var site = await A.Site("""{ "name": "Demo" }""");
        _siteId = Id(site);
        _home = Id(site, "homePageId");
        _about = Id(await A.Page(_siteId, $$"""{ "title": "About", "document": {{Doc(("b1", "About us"))}} }"""));
    }

    private async Task<List<JsonElement>> Tools(string? token = null) =>
        (await Mcp.ToolsAsync(H.Client, token)).Where(t => Own.Contains(t.GetProperty("name").GetString()!)).ToList();

    private async Task<string[]> ToolNames(string? token = null) => (await Tools(token)).Select(t => t.GetProperty("name").GetString()!).Order(StringComparer.Ordinal).ToArray();

    /// <summary>The result of a call; a protocol error (an unknown or hidden tool, arguments that do not match the schema) is an error result too.</summary>
    private async Task<(bool IsError, string Text, JsonNode? Structured)> Call(string name, object? args = null, string? token = null)
    {
        var json = await Mcp.RpcAsync(H.Client, "tools/call", new { name, arguments = args ?? new { } }, token);
        if (!json.TryGetProperty("result", out var result)) return (true, json.GetProperty("error").GetProperty("message").GetString() ?? "", null);
        var text = result.TryGetProperty("content", out var content) && content.GetArrayLength() > 0 ? content[0].GetProperty("text").GetString() ?? "" : "";
        var structured = result.TryGetProperty("structuredContent", out var s) ? JsonNode.Parse(s.GetRawText()) : null;
        return (result.TryGetProperty("isError", out var e) && e.GetBoolean(), text, structured);
    }

    [Fact]
    public async Task Lists_the_fourteen_tools_the_reading_ones_are_read_only_the_writing_ones_are_not()
    {
        await StartMcp();
        var list = await Tools();
        Assert.Equal(Own, list.Select(t => t.GetProperty("name").GetString()!).Order(StringComparer.Ordinal));
        bool? ReadOnly(string name) => list.First(t => t.GetProperty("name").GetString() == name).TryGetProperty("annotations", out var a) && a.TryGetProperty("readOnlyHint", out var r) ? r.GetBoolean() : null;
        foreach (var name in new[] { "site_sites_list", "site_pages_list", "site_page_get", "site_parts_list", "site_part_get", "site_blocks_catalog", "site_data_collections", "site_datasets_list", "site_form_submissions_list", "site_themes_list" }) Assert.True(ReadOnly(name), name);
        foreach (var name in new[] { "site_page_create", "site_page_update", "site_publish", "site_theme_apply" }) Assert.NotEqual(true, ReadOnly(name));
    }

    [Fact]
    public async Task Parts_list_filters_and_pages_part_get_answers_the_document_revision_and_usage()
    {
        await StartMcp();
        var header = (await A.Post($"/sites/{_siteId}/parts", """{ "kind": "header", "name": "Top" }""")).Body!;
        await A.Post($"/sites/{_siteId}/parts", """{ "kind": "footer", "name": "Bottom" }""");
        await A.Put($"/sites/{_siteId}", new JsonObject { ["header"] = Id(header) });
        var list = await Call("site_parts_list", new { siteId = _siteId, kind = "footer" });
        Assert.Equal(["Bottom"], list.Structured!["items"]!.AsArray().Select(p => p!["name"]!.GetValue<string>()));
        var one = await Call("site_part_get", new { id = Id(header) });
        one.Structured.AssertHolds($$"""{ "id": "{{Id(header)}}", "revision": 1, "usage": { "siteFields": ["header"] } }""");
        Assert.True((await Call("site_part_get", new { id = "NOPE" })).IsError);
    }

    [Fact]
    public async Task Lists_sites_and_pages_reads_a_page_and_the_catalogue()
    {
        await StartMcp();
        var sites = await Call("site_sites_list", new { size = 5 });
        sites.Structured.AssertHolds($$"""{ "total": 1, "items": [{ "id": "{{_siteId}}" }] }""");
        var pages = await Call("site_pages_list", new { siteId = _siteId, q = "about" });
        Assert.Equal([_about], pages.Structured!["items"]!.AsArray().Select(p => Id(p!)));
        Assert.Matches("/about", pages.Text);
        (await Call("site_page_get", new { id = _about })).Structured.AssertHolds($$"""{ "id": "{{_about}}", "revision": 1, "document": { "version": 1 } }""");
        var catalog = await Call("site_blocks_catalog");
        Assert.Contains("hero", catalog.Structured!["blocks"]!.AsArray().Select(b => b!["type"]!.GetValue<string>()));
        Assert.True((await Call("site_page_get", new { id = "nope" })).IsError);
        Assert.True((await Call("site_pages_list", new { })).IsError);
    }

    [Fact]
    public async Task Creates_and_updates_a_page_site_publish_says_this_server_does_not_render()
    {
        await StartMcp();
        var created = await Call("site_page_create", new { siteId = _siteId, title = "From MCP", template = "landing" });
        Assert.False(created.IsError);
        var page = created.Structured!;
        page.AssertHolds("""{ "title": "From MCP", "state": "draft", "revision": 1 }""");
        var updated = await Call("site_page_update", new { id = Id(page), revision = 1, title = "Renamed", inSitemap = false });
        updated.Structured.AssertHolds("""{ "title": "Renamed", "revision": 2, "inSitemap": false }""");
        var stale = await Call("site_page_update", new { id = Id(page), revision = 1, title = "Late" });
        Assert.True(stale.IsError);
        Assert.Matches("changed by someone else", stale.Text);
        Assert.Contains("site.page.create", await H.AuditEventsAsync());
        var publish = await Call("site_publish", new { siteId = _siteId, publish = new[] { _home, Id(page) }, note = "by mcp" });
        Assert.True(publish.IsError);
        Assert.Matches("does not render sites", publish.Text);
    }

    [Fact]
    public async Task Sets_a_block_a_menu_item_maintenance_and_the_values_of_a_submission()
    {
        await StartMcp();
        var set = await Call("site_block_set", new { pageId = _about, block = "b1", fields = new { body = "Closed" } });
        Assert.False(set.IsError, set.Text);
        Assert.Contains("Closed", (await A.Get($"/pages/{_about}")).Body!["document"]!.ToJsonString());
        Assert.True((await Call("site_block_set", new { pageId = _about, block = "nope", fields = new { body = "x" } })).IsError);
        Assert.True((await Call("site_block_set", new { block = "b1", fields = new { body = "x" } })).IsError);
        var menu = (await A.Post($"/sites/{_siteId}/menus", """{ "name": "Main", "items": [] }""")).Body!;
        Assert.False((await Call("site_menu_item_set", new { menuId = Id(menu), op = "add", label = "Home", to = "/" })).IsError);
        Assert.False((await Call("site_menu_item_set", new { menuId = Id(menu), op = "set", label = "Home", newLabel = "Start" })).IsError);
        Assert.Equal("Start", (await A.Get($"/menus/{Id(menu)}")).Body!["items"]![0]!["label"]!.GetValue<string>());
        Assert.True((await Call("site_menu_item_set", new { menuId = Id(menu), op = "add", label = "Lost" })).IsError);
        Assert.False((await Call("site_menu_item_set", new { menuId = Id(menu), op = "remove", label = "Start" })).IsError);
        var on = await Call("site_maintenance_set", new { siteId = _siteId, on = true, message = "Back soon" });
        on.Structured.AssertHolds("""{ "maintenance": true, "message": "Back soon" }""");
        Assert.False((await Call("site_maintenance_set", new { siteId = _siteId, on = false })).IsError);
        var form = await A.Post($"/sites/{_siteId}/forms", """{ "name": "Quote", "fields": [{ "name": "who", "label": "Name", "type": "text" }, { "name": "estimate", "label": "Estimate", "type": "number", "setByFlow": true }] }""");
        await A.PostFormJson(Id(form.Body!), new() { ["who"] = "Ada" });
        var submission = Id((await A.Get($"/forms/{Id(form.Body!)}/submissions")).Items[0]!);
        Assert.False((await Call("site_submission_values_set", new { submissionId = submission, values = new { estimate = 5 } })).IsError);
        Assert.True((await Call("site_submission_values_set", new { submissionId = submission, values = new { who = "x" } })).IsError);
    }

    [Fact]
    public async Task Lists_form_submissions_with_a_status_filter()
    {
        await StartMcp();
        var form = await A.Form(_siteId);
        await A.PostForm(Id(form), new() { ["a"] = "via form" });
        var res = await Call("site_form_submissions_list", new { formId = Id(form), status = "new" });
        res.Structured.AssertHolds("""{ "total": 1, "items": [{ "data": { "a": "via form" } }] }""");
        Assert.Equal(0, (await Call("site_form_submissions_list", new { formId = Id(form), status = "spam" })).Structured!["total"]!.GetValue<int>());
        Assert.True((await Call("site_form_submissions_list", new { formId = Id(form), status = "bogus" })).IsError);
    }

    [Fact]
    public async Task Need_the_permissions_on_a_protected_server_hidden_from_the_list_and_refused()
    {
        await StartMcp(qd: c => c.AddUsers(o => o.DefaultAdminPassword = "root"), afterRouting: app => app.UseQodalisUsers(), data: false);
        var login = await A.SendAsync(HttpMethod.Post, "/api/v1/qd/sessions", new { username = "root", password = "root" });
        var root = $"Bearer {login["token"].GetValue<string>()}";
        var roles = new Dictionary<string, string[]>
        {
            ["reader"] = ["commands:execute", "site:read"],
            ["editor"] = ["commands:execute", "site:read", "site:edit"],
            ["publisher"] = ["commands:execute", "site:read", "site:publish"],
            ["forms"] = ["commands:execute", "site:forms"],
            ["writer"] = ["commands:execute", "site:edit"],
        };
        var site = (await A.SendAsync(HttpMethod.Post, $"{SiteTestHost.Admin}/sites", new { name = "Demo", pathPrefix = "/demo" }, root)).Body!;
        _siteId = Id(site);
        _home = Id(site, "homePageId");
        _about = Id((await A.SendAsync(HttpMethod.Post, $"{SiteTestHost.Admin}/sites/{_siteId}/pages", new { title = "About" }, root)).Body!);
        var tokens = new Dictionary<string, string>();
        foreach (var (role, permissions) in roles)
        {
            await A.SendAsync(HttpMethod.Post, "/api/v1/qd/groups", new { name = $"{role}-group", permissions }, root);
            await A.SendAsync(HttpMethod.Post, "/api/v1/qd/users", new { name = role, email = $"{role}@test.com", password = "pass1234", groups = new[] { $"{role}-group" } }, root);
            tokens[role] = (await A.SendAsync(HttpMethod.Post, "/api/v1/qd/sessions", new { username = role, password = "pass1234" }))["token"].GetValue<string>();
        }
        Assert.Equal(["site_blocks_catalog", "site_data_collections", "site_page_get", "site_pages_list", "site_part_get", "site_parts_list", "site_script_presets_list", "site_scripts_list", "site_sites_list", "site_themes_list"], await ToolNames(tokens["reader"]));
        Assert.Equal(["site_block_set", "site_blocks_catalog", "site_data_collections", "site_menu_item_set", "site_page_create", "site_page_get", "site_page_update", "site_pages_list", "site_part_get", "site_parts_list", "site_script_presets_list", "site_scripts_list", "site_sites_list", "site_themes_list"], await ToolNames(tokens["editor"]));
        Assert.Contains("site_publish", await ToolNames(tokens["publisher"]));
        Assert.Equal(["site_form_submissions_list", "site_submission_values_set"], await ToolNames(tokens["forms"]));
        // a caller without site:read learns no site name
        Assert.Equal("site not found: nope; there are no sites", (await Call("site_page_create", new { siteId = "nope", title = "x" }, tokens["writer"])).Text);
        Assert.Matches(@"^site not found: nope; sites: Demo \(", (await Call("site_pages_list", new { siteId = "nope" }, tokens["reader"])).Text);
        var refused = await Call("site_page_update", new { id = _about, revision = 1, title = "x" }, tokens["reader"]);
        Assert.True(refused.IsError);
        Assert.Matches("(?i)site:edit|unknown tool|not found|permission", refused.Text);
        Assert.False((await Call("site_page_update", new { id = _about, revision = 1, title = "x" }, tokens["editor"])).IsError);
        // site_publish: the editor lacks site:publish, the publisher has it (and then hears that this server does not render)
        var editorPublish = await Call("site_publish", new { siteId = _siteId, publish = new[] { _home } }, tokens["editor"]);
        Assert.True(editorPublish.IsError);
        var publisherPublish = await Call("site_publish", new { siteId = _siteId, publish = new[] { _home } }, tokens["publisher"]);
        Assert.Matches("does not render sites", publisherPublish.Text);
    }

    [Fact]
    public async Task An_unknown_site_names_the_sites_the_caller_may_read_ordered_by_name_and_capped_at_ten()
    {
        await StartMcp();
        await A.Site("""{ "name": "Alpha", "pathPrefix": "/alpha" }""");
        var missing = await Call("site_pages_list", new { siteId = "my-site" });
        Assert.True(missing.IsError);
        Assert.Matches(@"^site not found: my-site; sites: Alpha \([0-9A-Z]{26}\), Demo \(" + _siteId + @"\)$", missing.Text);
        for (var i = 0; i < 9; i++) await A.Site($$"""{ "name": "S{{i:00}}", "pathPrefix": "/s{{i}}" }""");
        var capped = (await Call("site_pages_list", new { siteId = "x" })).Text;
        Assert.EndsWith(", …", capped);
        Assert.Equal(10, System.Text.RegularExpressions.Regex.Matches(capped, @"\([0-9A-Z]{26}\)").Count);
    }

    [Fact]
    public async Task A_read_only_server_leaves_out_the_four_writing_tools()
    {
        await StartMcp(mcp: false, qd: c => c.AddMcp(o => o.ReadOnly = true));
        Assert.Equal(["site_blocks_catalog", "site_data_collections", "site_datasets_list", "site_form_submissions_list", "site_page_get", "site_pages_list", "site_part_get", "site_parts_list", "site_script_presets_list", "site_scripts_list", "site_sites_list", "site_themes_list", "site_themes_store_list"], await ToolNames());
    }

    [Fact]
    public async Task The_data_tools_list_collections_with_the_allowed_flag_and_the_data_sets()
    {
        await StartMcp(SiteDataHost.With(new SiteTestExplorer(), new FakeSiteSource()));
        var collections = await Call("site_data_collections", new { siteId = _siteId });
        Assert.False(collections.IsError);
        collections.Structured.AssertHolds("""{ "items": [{ "id": "fake/items", "allowed": false, "keyField": "slug" }] }""");
        Assert.Matches("fake/items not allowed key=slug fields=title:text,slug:text,n:number,ok:boolean,tags:list", collections.Text);
        Assert.True((await Call("site_data_collections", new { siteId = "nope" })).IsError);
        Assert.True((await Call("site_data_collections", new { })).IsError);

        Assert.Matches("No data sets", (await Call("site_datasets_list")).Text);
        await A.Post("/datasets", new { id = "sales", name = "Sales", source = "db", query = "SELECT a FROM t", keyField = "a", fields = new[] { new { name = "a", type = "text" } } });
        var sets = await Call("site_datasets_list", new { size = 5 });
        sets.Structured.AssertHolds("""{ "total": 1, "items": [{ "id": "sales", "source": "db" }] }""");
        Assert.Matches("sales Sales source=db fields=a", sets.Text);
    }
}

public sealed class SiteMcpMemoryTests() : SiteMcpTests(SiteStoreKind.Memory);

public sealed class SiteMcpSqliteTests() : SiteMcpTests(SiteStoreKind.Sqlite);
