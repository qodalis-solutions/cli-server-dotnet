using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Site;
using Qodalis.Server.Plugin.Users.Extensions;
using Qodalis.Server.Security;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Helpers;
using Qodalis.Server.Tests.Config;
using static Qodalis.Server.Tests.SiteApi;

namespace Qodalis.Server.Tests;

/// <summary>
/// The site plugin on a protected server (the users plugin): the permission catalog; every admin route against every role (the route gate is site:read, the service
/// checks the permission of each action); per-field checks of <c>PUT /sites/{id}</c>; public routes and served pages need no sign-in (port of the Node
/// <c>site-permissions.test.ts</c>; real sessions and tokens of the users plugin).
/// </summary>
public abstract class SitePermissionsTests(SiteStoreKind kind) : SiteTestBase(kind)
{
    private static readonly Dictionary<string, string[]> Roles = new()
    {
        ["none"] = ["commands:execute"],
        ["reader"] = ["commands:execute", "site:read"],
        ["editor"] = ["commands:execute", "site:read", "site:edit"],
        ["publisher"] = ["commands:execute", "site:read", "site:publish"],
        ["designer"] = ["commands:execute", "site:read", "site:design"],
        ["forms"] = ["commands:execute", "site:read", "site:forms"],
        ["admin"] = ["commands:execute", "site:read", "site:admin"],
        // a role with the permission of the action but not site:read is refused by the route gate
        ["writeOnly"] = ["commands:execute", "site:edit", "site:publish", "site:forms", "site:admin"],
        ["everything"] = ["commands:execute", "site:read", "site:edit", "site:publish", "site:design", "site:forms", "site:admin", "site:themes"],
    };

    private const string UsersApi = "/api/v1/qd";

    private Dictionary<string, string> _tokens = [];
    private string _everything = "";
    private int _counter;

    private sealed record World(JsonNode Site, JsonNode Page, JsonNode Menu, JsonNode Form, JsonNode Media, JsonNode Submission, JsonNode Redirect, JsonNode Version);

    private static string Block(string id, string type, string settings) => $$"""{ "id": "{{id}}", "type": "{{type}}", "settings": {{settings}} }""";

    private string T(string role) => $"Bearer {_tokens[role]}";

    private Task<Res> Call(HttpMethod method, string path, string? user, object? body = null) => A.SendAsync(method, SiteTestHost.Admin + path, body, user);

    private async Task StartProtected(bool mcp = false)
    {
        await Start(qd: c =>
        {
            c.AddUsers(o => o.DefaultAdminPassword = "root");
            if (mcp) c.AddMcp();
        }, afterRouting: app => app.UseQodalisUsers());
        var login = await A.SendAsync(HttpMethod.Post, $"{UsersApi}/sessions", new { username = "root", password = "root" });
        Assert.Equal(201, login.Status);
        var root = $"Bearer {login["token"].GetValue<string>()}";
        foreach (var (role, permissions) in Roles)
        {
            Assert.Equal(201, (await A.SendAsync(HttpMethod.Post, $"{UsersApi}/groups", new { name = $"{role}-group", permissions }, root)).Status);
            Assert.Equal(201, (await A.SendAsync(HttpMethod.Post, $"{UsersApi}/users", new { name = role, email = $"{role}@test.com", password = "pass1234", groups = new[] { $"{role}-group" } }, root)).Status);
            var session = await A.SendAsync(HttpMethod.Post, $"{UsersApi}/sessions", new { username = role, password = "pass1234" });
            Assert.Equal(201, session.Status);
            _tokens[role] = session["token"].GetValue<string>();
        }
        _everything = T("everything");
    }

    private async Task<World> Populate()
    {
        var site = (await Call(HttpMethod.Post, "/sites", _everything, """{ "name": "Demo", "pathPrefix": "/demo" }""")).Body!;
        var id = Id(site);
        var page = (await Call(HttpMethod.Post, $"/sites/{id}/pages", _everything, $$"""{ "title": "About", "document": {{Doc(("b1", "Hi"))}} }""")).Body!;
        var menu = (await Call(HttpMethod.Post, $"/sites/{id}/menus", _everything, """{ "name": "Main", "items": [] }""")).Body!;
        var form = (await Call(HttpMethod.Post, $"/sites/{id}/forms", _everything, """{ "name": "F", "fields": [{ "name": "a", "label": "A", "type": "text" }] }""")).Body!;
        var media = (await A.Upload(id, SiteTestHost.Png, "a.png", new() { ["alt"] = "x" }, _everything)).Body!;
        Assert.Equal(303, (await A.PostForm(Id(form), new() { ["a"] = "hello" })).Status);
        var submission = (await Call(HttpMethod.Get, $"/forms/{Id(form)}/submissions", _everything)).Items[0]!;
        var redirect = (await Call(HttpMethod.Post, $"/sites/{id}/redirects", _everything, """{ "fromPath": "/old", "toPath": "/about" }""")).Body!;
        var version = await A.Publish(id, [Id(site, "homePageId")], user: _everything);
        return new World(site, page, menu, form, media, submission, redirect, version);
    }

    private object? Different(JsonNode current, string key, string menuId, string mediaId)
    {
        _counter++;
        return key switch
        {
            "indexable" => !current[key]!.GetValue<bool>(),
            "hosts" => new[] { $"h{_counter}.example.com" },
            "baseUrl" => $"https://x{_counter}.example.com/demo",
            "pathPrefix" => $"/p{_counter}",
            "theme" => ThemeWith(current["theme"]!),
            "logoMediaId" => current[key] != null ? null : mediaId,
            "faviconMediaId" => current[key] != null ? null : mediaId,
            "headerMenuId" => current[key] != null ? null : menuId,
            "footerMenuId" => current[key] != null ? null : menuId,
            _ => $"{key}-{_counter}",
        };
    }

    /// <summary>The theme with another radius (a change that leaves the value as it is needs no permission).</summary>
    private static JsonNode ThemeWith(JsonNode theme)
    {
        var copy = (JsonObject)theme.DeepClone();
        copy["radius"] = (theme["radius"]?.GetValue<int>() ?? 4) % 20 + 1;
        return copy;
    }

    [Fact]
    public async Task The_eight_permissions_are_in_the_catalog_group_Site_with_their_texts()
    {
        await Start();
        var entries = H.Host.Services.GetRequiredService<IQdPermissionCatalog>().All.Where(p => p.Group == "Site").ToList();
        Assert.Equal(["site:read cli", "site:edit cli", "site:publish cli", "site:design cli", "site:forms cli", "site:admin cli", "site:scripts cli", "site:themes cli"], entries.Select(p => $"{p.Name} {p.Surface.ToString().ToLowerInvariant()}"));
        Assert.All(entries, p => Assert.True(p.Description.Length > 10));
    }

    [Fact]
    public async Task Every_admin_route_refuses_a_missing_session_401_a_role_without_site_read_403_and_a_role_without_its_permission_403()
    {
        await StartProtected();
        var w = await Populate();
        var site = Id(w.Site);
        string[] read = ["reader", "editor", "publisher", "designer", "forms", "admin"];
        string[] edit = ["editor"], publish = ["publisher"], forms = ["forms"], admin = ["admin"];
        var get = HttpMethod.Get; var post = HttpMethod.Post; var put = HttpMethod.Put; var patch = HttpMethod.Patch; var delete = HttpMethod.Delete;
        // The routes that change data come last in the list, so a delete does not hide a later route
        var routes = new List<(HttpMethod Method, string Path, Func<object?> Body, string[] Allowed)>
        {
            (get, "/info", () => null, read),
            (get, "/catalog", () => null, read),
            (get, "/stats", () => null, read),
            (get, "/sites", () => null, read),
            (get, $"/sites/{site}", () => null, read),
            (get, $"/sites/{site}/pages", () => null, read),
            (get, $"/pages/{Id(w.Page)}", () => null, read),
            (get, $"/pages/{Id(w.Page)}/revisions", () => null, read),
            (get, $"/pages/{Id(w.Page)}/revisions/1", () => null, read),
            (post, $"/sites/{site}/bundle", () => """{ "draft": true }""", read),
            (post, $"/sites/{site}/bundle", () => $$"""{ "publish": ["{{Id(w.Site, "homePageId")}}"] }""", publish),
            (get, $"/sites/{site}/versions", () => null, read),
            (get, $"/versions/{Id(w.Version)}", () => null, read),
            (get, $"/sites/{site}/menus", () => null, read),
            (get, $"/menus/{Id(w.Menu)}", () => null, read),
            (get, $"/sites/{site}/forms", () => null, read),
            (get, $"/forms/{Id(w.Form)}", () => null, read),
            (get, $"/sites/{site}/media", () => null, read),
            (get, $"/media/{Id(w.Media)}", () => null, read),
            (get, $"/media/{Id(w.Media)}/usage", () => null, read),
            (get, $"/sites/{site}/redirects", () => null, read),
            (get, $"/forms/{Id(w.Form)}/submissions", () => null, forms),
            (get, $"/forms/{Id(w.Form)}/submissions/export", () => null, forms),
            (get, $"/versions/{Id(w.Version)}/export", () => null, admin),
            (post, "/sites", () => """{ "name": "More", "pathPrefix": "/more" }""", admin),
            (post, $"/sites/{site}/pages", () => """{ "title": "New" }""", edit),
            (put, $"/pages/{Id(w.Page)}", () => """{ "revision": 99, "title": "x" }""", edit),
            (post, $"/pages/{Id(w.Page)}/move", () => """{ "parentId": null }""", edit),
            (post, $"/pages/{Id(w.Page)}/duplicate", () => null, edit),
            (post, $"/pages/{Id(w.Page)}/revisions/1/restore", () => null, edit),
            (post, $"/sites/{site}/publish", () => """{ "publish": [], "unpublish": [] }""", publish),
            (post, $"/sites/{site}/versions", () => """{ "stamp": "x", "files": [], "routes": [] }""", publish),
            (post, $"/versions/{Id(w.Version)}/activate", () => null, publish),
            (post, $"/sites/{site}/menus", () => """{ "name": "M2", "items": [] }""", edit),
            (put, $"/menus/{Id(w.Menu)}", () => """{ "name": "M3" }""", edit),
            (post, $"/sites/{site}/forms", () => """{ "name": "F2", "fields": [{ "name": "a", "label": "A", "type": "text" }] }""", edit),
            (put, $"/forms/{Id(w.Form)}", () => """{ "name": "F3" }""", edit),
            (patch, $"/submissions/{Id(w.Submission)}", () => """{ "status": "read" }""", forms),
            (put, $"/media/{Id(w.Media)}", () => """{ "alt": "new alt" }""", edit),
            (post, $"/sites/{site}/redirects", () => """{ "fromPath": "/r", "toPath": "/about" }""", publish),
            (put, $"/sites/{site}", () => new { footerText = $"f{++_counter}" }, ["designer"]),
            (put, $"/sites/{site}", () => new { hosts = new[] { $"h{++_counter}.example.com" } }, admin),
            (put, $"/sites/{site}", () => new { pathPrefix = $"/q{++_counter}" }, admin),
            // deletes
            (delete, $"/redirects/{Id(w.Redirect)}", () => null, publish),
            (delete, $"/submissions/{Id(w.Submission)}", () => null, forms),
            (delete, $"/media/{Id(w.Media)}", () => null, edit),
            (delete, $"/forms/{Id(w.Form)}", () => null, edit),
            (delete, $"/menus/{Id(w.Menu)}", () => null, edit),
            (delete, $"/pages/{Id(w.Page)}", () => null, edit),
            (delete, $"/versions/{Id(w.Version)}", () => null, admin),
            (delete, $"/sites/{site}", () => null, admin),
        };
        foreach (var (method, path, body, allowed) in routes)
        {
            var label = $"{method} {path} {body()?.ToString() ?? ""}";
            Assert.Equal((label, 401), (label, (await Call(method, path, null, body())).Status));
            foreach (var role in Roles.Keys)
            {
                var status = (await Call(method, path, T(role), body())).Status;
                var mayDo = role == "everything" || allowed.Contains(role);
                if (mayDo) Assert.Equal((label, role, false), (label, role, status is 403 or 401));
                else Assert.Equal((label, role, 403), (label, role, status));
            }
        }
    }

    [Fact]
    public async Task PUT_sites_id_checks_the_permission_per_changed_field_addresses_need_site_admin_the_rest_site_design()
    {
        await StartProtected();
        var w = await Populate();
        var site = Id(w.Site);
        async Task<Res> Put(string role, string key)
        {
            var current = (await Call(HttpMethod.Get, $"/sites/{site}", _everything)).Body!;
            return await Call(HttpMethod.Put, $"/sites/{site}", T(role), new Dictionary<string, object?> { [key] = Different(current, key, Id(w.Menu), Id(w.Media)) });
        }
        foreach (var key in new[] { "name", "title", "description", "footerText", "theme", "logoMediaId", "faviconMediaId", "headerMenuId", "footerMenuId" })
        {
            var refused = new[] { await Put("admin", key), await Put("editor", key), await Put("forms", key), await Put("publisher", key), await Put("reader", key) };
            Assert.Equal((key, "403,403,403,403,403"), (key, string.Join(",", refused.Select(r => r.Status))));
            Assert.Equal((key, key), (key, refused[0].Field));
            Assert.Equal((key, 200), (key, (await Put("designer", key)).Status));
        }
        Assert.Equal(200, (await Call(HttpMethod.Put, $"/sites/{site}", T("designer"), """{ "language": "ro" }""")).Status);
        Assert.Equal(403, (await Call(HttpMethod.Put, $"/sites/{site}", T("admin"), """{ "language": "de" }""")).Status);
        foreach (var key in new[] { "pathPrefix", "hosts", "baseUrl", "indexable" })
        {
            var designer = await Put("designer", key);
            Assert.Equal((key, 403, key), (key, designer.Status, designer.Field));
            Assert.Equal((key, 403), (key, (await Put("editor", key)).Status));
            Assert.Equal((key, 200), (key, (await Put("admin", key)).Status));
        }
        // a mixed change needs both
        async Task<object> Mixed() => new { title = $"t{++_counter}", indexable = !(await Call(HttpMethod.Get, $"/sites/{site}", _everything)).Body!["indexable"]!.GetValue<bool>() };
        Assert.Equal(403, (await Call(HttpMethod.Put, $"/sites/{site}", T("designer"), await Mixed())).Status);
        Assert.Equal(403, (await Call(HttpMethod.Put, $"/sites/{site}", T("admin"), await Mixed())).Status);
        Assert.Equal(200, (await Call(HttpMethod.Put, $"/sites/{site}", _everything, await Mixed())).Status);
    }

    [Fact]
    public async Task A_change_that_leaves_a_value_as_it_is_needs_no_permission_for_that_field()
    {
        await StartProtected();
        var w = await Populate();
        var current = (await Call(HttpMethod.Get, $"/sites/{Id(w.Site)}", _everything)).Body!;
        var res = await Call(HttpMethod.Put, $"/sites/{Id(w.Site)}", T("reader"), new { title = current["title"]!.GetValue<string>(), indexable = current["indexable"]!.GetValue<bool>() });
        Assert.Equal(200, res.Status);
        Assert.Equal(current["revision"]!.GetValue<int>(), res["revision"].GetValue<int>());
    }

    [Fact]
    public async Task A_menu_in_use_also_needs_site_design_to_be_edited_a_menu_not_in_use_needs_only_site_edit()
    {
        await StartProtected();
        var w = await Populate();
        var menu = Id(w.Menu);
        Assert.Equal(200, (await Call(HttpMethod.Put, $"/menus/{menu}", T("editor"), """{ "name": "Free" }""")).Status);
        await Call(HttpMethod.Put, $"/sites/{Id(w.Site)}", T("designer"), new { headerMenuId = menu });
        Assert.Equal(403, (await Call(HttpMethod.Put, $"/menus/{menu}", T("editor"), """{ "name": "In use" }""")).Status);
        Assert.Equal(200, (await Call(HttpMethod.Put, $"/menus/{menu}", _everything, """{ "name": "In use" }""")).Status);
    }

    [Fact]
    public async Task P4_parts_reading_needs_site_read_writing_site_edit_and_403_comes_before_the_part_is_looked_up_header_and_footer_parts_the_sites_header_and_footer_and_their_menus_need_site_design()
    {
        await StartProtected();
        var w = await Populate();
        var siteId = Id(w.Site);
        var menu = Id(w.Menu);
        var header = (await Call(HttpMethod.Post, $"/sites/{siteId}/parts", _everything, $$"""{ "kind": "header", "name": "H", "document": {{DocOf(Block("m1", "menu", $$"""{ "menu": "{{menu}}" }"""))}} }""")).Body!;
        var shared = (await Call(HttpMethod.Post, $"/sites/{siteId}/parts", T("editor"), """{ "kind": "shared", "name": "S" }""")).Body!;
        Assert.NotNull(header["id"]);
        Assert.NotNull(shared["id"]);
        const string missing = "01ARZ3NDEKTSV4RRFFQ69G5FAV";
        foreach (var id in new[] { Id(header), Id(shared), missing })
        {
            foreach (var (method, path, body) in new (HttpMethod, string, object?)[]
            {
                (HttpMethod.Put, $"/parts/{id}", new { revision = 1, name = "x" }),
                (HttpMethod.Post, $"/parts/{id}/duplicate", null),
                (HttpMethod.Delete, $"/parts/{id}", null),
            })
            {
                foreach (var role in new[] { "reader", "publisher", "designer", "forms", "admin" })
                    Assert.Equal((method.Method, path, 403), (method.Method, path, (await Call(method, path, T(role), body)).Status));
            }
        }
        Assert.Equal(403, (await Call(HttpMethod.Post, $"/sites/{siteId}/parts", T("reader"), """{ "kind": "shared", "name": "R" }""")).Status);
        foreach (var path in new[] { $"/sites/{siteId}/parts", $"/parts/{Id(header)}", $"/parts/{Id(header)}/usage" })
            Assert.Equal((path, 200), (path, (await Call(HttpMethod.Get, path, T("reader"))).Status));
        Assert.Equal(404, (await Call(HttpMethod.Put, $"/parts/{missing}", T("editor"), new { revision = 1 })).Status);
        // header and footer parts are design
        Assert.Equal(403, (await Call(HttpMethod.Post, $"/sites/{siteId}/parts", T("editor"), """{ "kind": "footer", "name": "F" }""")).Status);
        Assert.Equal(403, (await Call(HttpMethod.Put, $"/parts/{Id(header)}", T("editor"), new { revision = 1, name = "Z" })).Status);
        Assert.Equal(403, (await Call(HttpMethod.Post, $"/parts/{Id(header)}/duplicate", T("editor"))).Status);
        Assert.Equal(403, (await Call(HttpMethod.Delete, $"/parts/{Id(header)}", T("editor"))).Status);
        // the other kinds are content
        Assert.Equal(200, (await Call(HttpMethod.Put, $"/parts/{Id(shared)}", T("editor"), new { revision = 1, name = "S2" })).Status);
        var copy = await Call(HttpMethod.Post, $"/parts/{Id(shared)}/duplicate", T("editor"));
        Assert.Equal(201, copy.Status);
        Assert.Equal(204, (await Call(HttpMethod.Delete, $"/parts/{copy.Id}", T("editor"))).Status);
        // the site's own choice
        Assert.Equal(403, (await Call(HttpMethod.Put, $"/sites/{siteId}", T("editor"), new { header = Id(header) })).Status);
        Assert.Equal(200, (await Call(HttpMethod.Put, $"/sites/{siteId}", T("designer"), new { header = Id(header) })).Status);
        // a menu shown by a header part
        Assert.Equal(403, (await Call(HttpMethod.Put, $"/menus/{menu}", T("editor"), new { name = "Renamed" })).Status);
        Assert.Equal(403, (await Call(HttpMethod.Delete, $"/menus/{menu}", T("editor"))).Status);
        Assert.Equal(200, (await Call(HttpMethod.Put, $"/menus/{menu}", _everything, new { name = "Renamed" })).Status);
        // order of checks of the site update: permission before validation, then the validation
        Assert.Equal(403, (await Call(HttpMethod.Put, $"/sites/{siteId}", T("editor"), new { theme = "no" })).Status);
        Assert.Equal(403, (await Call(HttpMethod.Put, $"/sites/{siteId}", T("editor"), new { header = 5 })).Status);
        Assert.Equal(400, (await Call(HttpMethod.Put, $"/sites/{siteId}", T("designer"), new { theme = "no" })).Status);
    }

    [Fact]
    public async Task A_draft_bundle_needs_site_read_a_publishing_bundle_site_publish()
    {
        await StartProtected();
        var w = await Populate();
        var path = $"/sites/{Id(w.Site)}/bundle";
        Assert.Equal(200, (await Call(HttpMethod.Post, path, T("reader"), """{ "draft": true }""")).Status);
        Assert.Equal(403, (await Call(HttpMethod.Post, path, T("reader"), """{ "publish": [] }""")).Status);
        Assert.Equal(200, (await Call(HttpMethod.Post, path, T("publisher"), """{ "publish": [] }""")).Status);
    }

    [Fact]
    public async Task Submissions_are_the_only_data_a_reader_cannot_see_the_forms_list_and_counts_are_readable_the_submissions_are_not()
    {
        await StartProtected();
        var w = await Populate();
        var form = Id(w.Form);
        Assert.Equal(1, (await Call(HttpMethod.Get, $"/forms/{form}", T("reader"))).Body!["submissionCount"]!.GetValue<int>());
        Assert.Equal(403, (await Call(HttpMethod.Get, $"/forms/{form}/submissions", T("reader"))).Status);
        Assert.Equal(200, (await Call(HttpMethod.Get, $"/forms/{form}/submissions", T("forms"))).Status);
    }

    [Fact]
    public async Task Public_routes_need_no_session_uploads_and_the_form_post_the_admin_API_and_other_paths_do()
    {
        await StartProtected();
        var w = await Populate();
        Assert.Equal(200, (await A.Fetch(w.Media["url"]!.GetValue<string>())).Status);
        var post = await A.PostForm(Id(w.Form), new() { ["a"] = "again" }, "application/json");
        Assert.Equal((201, true), (post.Status, post["ok"].GetValue<bool>()));
        // not public: anything else under the site API
        Assert.Equal(401, (await A.Get("/sites")).Status);
        Assert.Equal(401, (await A.Fetch("/api/v1/qd/commands")).Status);
        Assert.Equal(404, (await A.Fetch($"{SiteTestHost.Public}/nothing")).Status);
        // a visitor with the wrong token is still a visitor on the public routes
        Assert.True((await A.Fetch(w.Media["url"]!.GetValue<string>(), configure: r => r.Headers.TryAddWithoutValidation("Authorization", "Bearer nope"))).Status < 500);
    }

    [Fact]
    public async Task Published_pages_are_served_without_a_session_the_unpublished_and_the_unknown_are_not()
    {
        await StartProtected();
        await Populate();
        var home = await A.Fetch("/demo");
        Assert.Equal(200, home.Status);
        Assert.Contains("<!doctype html>", home.Text);
        Assert.Equal(404, (await A.Fetch("/demo/nothing")).Status);
    }

    [Fact]
    public async Task Terminal_commands_carry_the_permissions_of_their_actions()
    {
        await StartProtected();
        var registry = H.Host.Services.GetRequiredService<ICliCommandRegistry>();
        var site = registry.FindProcessor("site")!;
        Dictionary<string, string> Perms(string name) => site.Processors!.First(p => p.Command == name).Processors!.ToDictionary(p => p.Command, p => string.Join(",", p.RequiredPermissions ?? []));
        // the groups also hold other commands (create, show, set, rm, ...), each with the permission of its action; only the named ones are pinned, as in Node (toMatchObject)
        void Has(string group, params string[] expected)
        {
            var perms = Perms(group);
            foreach (var e in expected)
            {
                var i = e.IndexOf('=');
                Assert.True(perms.TryGetValue(e[..i], out var got), $"{group} has no command {e[..i]}");
                Assert.Equal(e[(i + 1)..], got);
            }
        }
        Has("sites", "list=site:read");
        Has("pages", "list=site:read", "publish=site:publish", "unpublish=site:publish", "rm=site:edit");
        Has("versions", "list=site:read", "activate=site:publish");
        Has("redirects", "list=site:read", "add=site:publish", "rm=site:publish");
        Has("forms", "list=site:read", "submissions=site:forms");
        Has("media", "list=site:read", "rm=site:edit");
        var direct = site.Processors!.ToDictionary(p => p.Command, p => string.Join(",", p.RequiredPermissions ?? []));
        Assert.Equal("site:publish", direct["publish"]);
        Assert.Equal("site:admin", direct["export"]);
        Task<(int Status, string Text, System.Text.Json.JsonElement Body)> Run(string line, string role) => ConfigCommands.RunAsync(H.Client, registry, line, _tokens[role]);
        Assert.Equal(403, (await Run("site sites list", "none")).Status);
        Assert.Equal(200, (await Run("site sites list", "reader")).Status);
        Assert.Equal(403, (await Run("site forms submissions x", "reader")).Status);
    }

    [Fact]
    public async Task A_form_post_on_a_protected_server_and_a_block_id_in_the_page_still_work()
    {
        await StartProtected();
        var w = await Populate();
        var site = Id(w.Site);
        var page = (await Call(HttpMethod.Post, $"/sites/{site}/pages", _everything, $$"""{ "title": "Contact", "slug": "contact", "document": {{DocOf(FormBlock("cf", Id(w.Form)))}} }""")).Body!;
        await A.Publish(site, [Id(w.Site, "homePageId"), Id(page)], user: _everything);
        var res = await A.PostForm(Id(w.Form), new() { ["a"] = "x", ["_page"] = "/contact", ["_block"] = "cf" });
        Assert.Equal((303, "/demo/contact#cf-sent"), (res.Status, res.Location));
    }

    [Fact]
    public async Task A_build_upload_checks_site_publish_before_its_body_is_read_a_reader_gets_403_for_a_body_far_over_the_limit_a_publisher_would_get_413()
    {
        await StartProtected();
        var w = await Populate();
        var big = System.Text.Json.JsonSerializer.Serialize(new { stamp = "x", files = Array.Empty<object>(), routes = Array.Empty<object>(), pad = new string('a', 28 * 1024 * 1024) });
        var path = $"/sites/{Id(w.Site)}/versions";
        var reader = await Call(HttpMethod.Post, path, T("reader"), big);
        Assert.Equal((403, "forbidden"), (reader.Status, reader.Code));
        Assert.Equal(413, (await Call(HttpMethod.Post, path, T("publisher"), big)).Status);
    }

    [Fact]
    public async Task A_media_upload_checks_site_edit_before_its_body_is_read_a_reader_gets_403_for_a_file_far_over_the_limit_an_editor_gets_413()
    {
        await StartProtected();
        var w = await Populate();
        var png = new byte[11 * 1024 * 1024];
        SiteTestHost.Png.CopyTo(png, 0);
        Task<Res> Upload(string role) => A.Upload(Id(w.Site), png, "a.png", null, T(role), "image/png");
        var reader = await Upload("reader");
        Assert.Equal((403, "forbidden"), (reader.Status, reader.Code));
        var editor = await Upload("editor");
        Assert.Equal((413, "too_large"), (editor.Status, editor.Code));
    }
}

public sealed class SitePermissionsMemoryTests() : SitePermissionsTests(SiteStoreKind.Memory);

public sealed class SitePermissionsSqliteTests() : SitePermissionsTests(SiteStoreKind.Sqlite);
