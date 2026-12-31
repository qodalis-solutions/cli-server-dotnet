using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Qodalis.Server.Plugin.Site;
using Qodalis.Server.Abstractions.Audit;
using static Qodalis.Server.Tests.SiteApi;
using static Qodalis.Server.Tests.SiteThemeFixtures;

namespace Qodalis.Server.Tests;

/// <summary>
/// The owner's own scripts of a site (port of the Node <c>site-scripts.test.ts</c>): saving and reading, the audit without the code, the check of a build a client uploads (the files, the exact tags of each page and the hosts), the policy
/// of a page decided when it is served, presets, activating an old version, and the theme's own script next to them. This server never renders: the builds are hand-made from the bundle with the files and tags the plan of
/// <see cref="SiteScripts"/> says (the plan itself is checked against the engine's vectors in <c>SiteScriptsVectorTests</c>).
/// </summary>
public abstract class SiteScriptsTests(SiteStoreKind kind) : SiteTestBase(kind)
{
    protected static string Code(object? over = null, string id = "hello", string body = "window.__hello = 1;") =>
        Merge(new JsonObject { ["id"] = id, ["name"] = "Hello", ["enabled"] = true, ["kind"] = "code", ["code"] = body, ["placement"] = "bodyEnd", ["pages"] = "all", ["consent"] = "none" }, over).ToJsonString();

    protected static string External(string id, string src, object? over = null) =>
        Merge(new JsonObject { ["id"] = id, ["name"] = id, ["enabled"] = true, ["kind"] = "external", ["src"] = src, ["placement"] = "bodyEnd", ["pages"] = "all", ["consent"] = "none" }, over).ToJsonString();

    protected static string Preset(string id, string preset, string values, string placement = "head", string consent = "analytics") =>
        $$"""{ "id": "{{id}}", "name": "{{id}}", "enabled": true, "kind": "preset", "preset": "{{preset}}", "values": {{values}}, "placement": "{{placement}}", "pages": "all", "consent": "{{consent}}" }""";

    private static JsonObject Merge(JsonObject target, object? over)
    {
        if (over == null) return target;
        foreach (var (k, v) in JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(over))!.AsObject()) target[k] = v?.DeepClone();
        return target;
    }

    protected static string Scripts(params string[] entries) => "[" + string.Join(",", entries) + "]";

    protected string SiteId = "";
    protected string Home = "";

    protected async Task Begin(Action<SiteOptions>? options = null)
    {
        await Start(options);
        var site = await A.Site("""{ "pathPrefix": "/p" }""");
        SiteId = Id(site);
        Home = Id(site, "homePageId");
    }

    protected async Task<Res> PutScripts(string scripts, string? consent = null, string? user = null) =>
        await A.Put($"/sites/{SiteId}", JsonNode.Parse(consent == null ? $$"""{ "scripts": {{scripts}} }""" : $$"""{ "scripts": {{scripts}}, "consent": {{consent}} }""")!, user);

    /// <summary>A build as a client makes it for the bundle: the hand-made pages with the tags and files of the site's scripts, and the hosts of the plan.</summary>
    protected async Task<Res> SendBuild(Action<JsonArray, JsonArray, JsonObject>? change = null, string[]? publish = null, string? user = null)
    {
        var made = await A.BundleOf(SiteId, publish ?? [Home], null, user);
        var bundle = made["bundle"]!;
        var (files, routes) = Build(bundle);
        var plan = SiteScripts.PlanOf(bundle["site"]);
        foreach (var f in files.OfType<JsonObject>().Where(f => f["contentType"]!.GetValue<string>() == "text/html" && f["path"]!.GetValue<string>() != "/404"))
        {
            var path = f["path"]!.GetValue<string>();
            var pageId = routes.OfType<JsonObject>().First(r => r["path"]!.GetValue<string>() == path)["pageId"]!.GetValue<string>();
            var html = f["content"]!.GetValue<string>();
            html = html.Replace("</head>", string.Concat(plan.Tags(pageId, "head")) + "</head>").Replace("</body>", string.Concat(plan.Tags(pageId, "bodyEnd")) + "</body>");
            f["content"] = html;
        }
        foreach (var (path, body) in plan.Files) files.Add(new JsonObject { ["path"] = path, ["contentType"] = "text/javascript", ["content"] = body });
        var request = new JsonObject
        {
            ["stamp"] = made["stamp"]!.GetValue<string>(), ["publish"] = new JsonArray((publish ?? [Home]).Select(p => (JsonNode)JsonValue.Create(p)!).ToArray()), ["unpublish"] = new JsonArray(),
            ["files"] = files, ["routes"] = routes, ["scriptHosts"] = new JsonArray(plan.Hosts.Select(h => (JsonNode)JsonValue.Create(h)!).ToArray()),
        };
        change?.Invoke(files, routes, request);
        return await A.Post($"/sites/{SiteId}/versions", request, user);
    }

    protected async Task<JsonNode> Publish(string? user = null)
    {
        var res = await SendBuild(user: user);
        Assert.True(res.Status == 201, res.Text);
        return res.Body!;
    }

    protected static string Csp(Res res) => res.Header("Content-Security-Policy") ?? "";

    private static List<string> Srcs(string html) => Regex.Matches(html, "<script\\b[^>]*?\\b(?:data-)?src=\"([^\"]+)\"").Select(m => m.Groups[1].Value).ToList();

    [Fact]
    public async Task A_script_is_saved_listed_audited_without_its_code_and_sent_with_an_exact_script_src_and_no_sandbox()
    {
        await Begin();
        var put = await PutScripts(Scripts(Code()), """{ "text": "We use cookies" }""");
        Assert.Equal(200, put.Status);
        Assert.Single(put["scripts"]!.AsArray());
        var site = (await A.Get($"/sites/{SiteId}")).Body!;
        Assert.Equal("hello", site["scripts"]![0]!["id"]!.GetValue<string>());
        Assert.Equal("We use cookies", site["consent"]!["text"]!.GetValue<string>());
        Assert.Equal("none", site["themeScripts"]!["reason"]!.GetValue<string>());
        Assert.Contains("__hello", (await A.Get($"/sites/{SiteId}/scripts")).Body!["scripts"]![0]!["code"]!.GetValue<string>());
        var entry = (await H.Audit.GetEntriesAsync(new AuditQueryOptions { Limit = 1000 })).Single(e => e.Event == "site.scripts.change");
        var text = System.Text.Json.JsonSerializer.Serialize(entry);
        Assert.DoesNotContain("__hello", text);
        Assert.Matches("\"hash\":\\s*\"[0-9a-f]{16}\"", text.Replace("\\u0022", "\""));

        await Publish();
        var page = await A.Fetch("/p");
        var engine = SiteScripts.EngineScripts().Select(e => e.Address).ToList();
        var own = Srcs(page.Text).Single(s => Regex.IsMatch(s, @"/assets/site\.[0-9a-f]{20}\.js$") && !engine.Any(e => s.EndsWith(e, StringComparison.Ordinal)));
        var policy = Csp(page);
        Assert.DoesNotContain("sandbox", policy);
        Assert.Contains(own, policy);
        var file = await A.Fetch(own);
        Assert.Equal(200, file.Status);
        Assert.Contains("javascript", file.Header("Content-Type"));
        Assert.Contains("__hello", file.Text);
        // the file of a script is served with the sandbox policy of theme files
        Assert.Contains("sandbox", Csp(file));
        // saving the same list again changes nothing and is not audited again
        var before = (await H.AuditEventsAsync()).Count(e => e == "site.scripts.change");
        Assert.Equal(200, (await PutScripts(Scripts(Code()), """{ "text": "We use cookies" }""")).Status);
        Assert.Equal(before, (await H.AuditEventsAsync()).Count(e => e == "site.scripts.change"));
    }

    [Fact]
    public async Task Invalid_scripts_are_refused_with_the_problems_and_consent_texts_have_rules()
    {
        await Begin();
        var res = await PutScripts(Scripts(External("x", "http://insecure.example/x.js")));
        Assert.Equal((400, "invalid_scripts"), (res.Status, res.Code));
        Assert.Equal("invalid_src", res.Body!["errors"]![0]!["code"]!.GetValue<string>());
        Assert.Equal(400, (await PutScripts(Scripts(External("x", "https://a.example.com:99999/x.js")))).Status);
        Assert.Equal(400, (await PutScripts("\"x\"")).Status);
        Assert.Equal(400, (await A.Put($"/sites/{SiteId}", new { consent = new { text = new string('x', 301) } })).Status);
        Assert.Equal(400, (await A.Put($"/sites/{SiteId}", new { consent = new { text = "del \u007f" } })).Status);
        Assert.Equal(400, (await A.Put($"/sites/{SiteId}", new { consent = new { text = "nul \u0000" } })).Status);
        Assert.Equal(400, (await A.Put($"/sites/{SiteId}", new { consent = new { other = "x" } })).Status);
        Assert.Equal(400, (await A.Put($"/sites/{SiteId}", new { consent = "x" })).Status);
        Assert.Equal(200, (await A.Put($"/sites/{SiteId}", new { consent = new { text = "We use cookies \U0001F36A" } })).Status);
        // a page filter names pages of the site
        Assert.Equal(400, (await PutScripts(Scripts(Code(new { pages = new { only = new[] { "NOPE" } } })))).Status);
        Assert.Equal(200, (await PutScripts(Scripts(Code(new { pages = new { only = new[] { Home } } })))).Status);
    }

    [Fact]
    public async Task An_external_script_and_a_preset_bring_their_hosts_to_the_policy_and_the_presets_are_served()
    {
        await Begin();
        var presets = (await A.Get("/script-presets")).Body!["items"]!.AsArray();
        Assert.Contains(presets, p => p!["id"]!.GetValue<string>() == "ga4");
        Assert.Equal(10, presets.Count);
        Assert.Equal(200, (await PutScripts(Scripts(Preset("ga", "ga4", """{ "measurementId": "G-ABC123DEF4" }"""), External("chat", "https://chat.example.com/widget.js")))).Status);
        await Publish();
        var policy = Csp(await A.Fetch("/p"));
        Assert.Contains("https://chat.example.com", policy);
        Assert.Contains("https://www.googletagmanager.com", policy);
        Assert.Matches(@"connect-src[^;]*https://www\.google-analytics\.com", policy);
        Assert.DoesNotContain("sandbox", policy);
    }

    [Fact]
    public async Task A_disabled_script_is_not_sent_and_a_page_without_scripts_keeps_the_plain_policy()
    {
        await Begin();
        await PutScripts(Scripts(Code(new { enabled = false })));
        await Publish();
        var page = await A.Fetch("/p");
        Assert.DoesNotMatch(@"site\.[0-9a-f]{20}", string.Join(" ", Srcs(page.Text).Where(s => !s.Contains("forms"))));
        Assert.Contains("default-src 'none'", Csp(page));
        Assert.DoesNotContain("script-src", Csp(page));
    }

    [Fact]
    public async Task A_build_a_client_uploads_may_hold_only_the_site_script_files_the_server_knows_the_planned_tags_and_the_hosts_the_scripts_name()
    {
        await Begin();
        await PutScripts(Scripts(Code(), Preset("ga", "ga4", """{ "measurementId": "G-ABC123DEF4" }""")));
        var ok = await SendBuild();
        Assert.Equal(201, ok.Status);
        Assert.Contains("https://www.googletagmanager.com", Csp(await A.Fetch("/p")));
        // a changed script body under the same hashed name
        var changed = await SendBuild((files, _, _) => { var f = files.OfType<JsonObject>().First(f => f["content"]!.GetValue<string>().Contains("__hello")); f["content"] = f["content"]!.GetValue<string>() + ";evil()"; });
        Assert.Equal((400, "script_unknown"), (changed.Status, changed.Code));
        // a file under the hash of a body the site does not have
        var other = await SendBuild((files, _, _) => files.Add(new JsonObject { ["path"] = "/assets/site.0123456789abcdef0123.js", ["contentType"] = "text/javascript", ["content"] = "evil()" }));
        Assert.Equal((400, "script_unknown"), (other.Status, other.Code));
        // hosts the site's scripts do not name
        Assert.Equal(400, (await SendBuild((_, _, body) => body["scriptHosts"] = new JsonArray("evil.example.com"))).Status);
        Assert.Equal(400, (await SendBuild((_, _, body) => body["scriptHosts"] = "x")).Status);
        // a tag the plan does not have: a stray script, a missing file is fine (each planned tag is optional), a changed tag is not
        var stray = await SendBuild((files, _, _) => { var f = files.OfType<JsonObject>().First(f => f["path"]!.GetValue<string>() == "/"); f["content"] = f["content"]!.GetValue<string>().Replace("</body>", "<script src=\"https://evil.example.net/x.js\"></script></body>"); });
        Assert.Equal((400, "invalid_build"), (stray.Status, stray.Code));
        var inline = await SendBuild((files, _, _) => { var f = files.OfType<JsonObject>().First(f => f["path"]!.GetValue<string>() == "/"); f["content"] = f["content"]!.GetValue<string>().Replace("</body>", "<script>alert(1)</script></body>"); });
        Assert.Equal(400, inline.Status);
        var changedTag = await SendBuild((files, _, _) => { var f = files.OfType<JsonObject>().First(f => f["path"]!.GetValue<string>() == "/"); f["content"] = Regex.Replace(f["content"]!.GetValue<string>(), "data-src=\"https://www.googletagmanager.com[^\"]*\"", "data-src=\"https://www.googletagmanager.com/gtag/js?id=G-ZZZZZZZZZ\""); });
        Assert.Equal(400, changedTag.Status);
    }

    [Fact]
    public async Task A_preset_without_the_value_that_names_its_host_uses_the_default_host_and_a_given_one_replaces_it()
    {
        await Begin();
        var id = "123e4567-e89b-12d3-a456-426614174000";
        await PutScripts(Scripts(Preset("um", "umami", $$"""{ "websiteId": "{{id}}" }""")));
        Assert.Equal(201, (await SendBuild()).Status);
        Assert.Contains("https://cloud.umami.is", Csp(await A.Fetch("/p")));
        await PutScripts(Scripts(Preset("um", "umami", $$"""{ "websiteId": "{{id}}", "scriptUrl": "https://stats.example.org/script.js" }""")));
        Assert.Equal(201, (await SendBuild()).Status);
        var policy = Csp(await A.Fetch("/p"));
        Assert.Contains("https://stats.example.org", policy);
        Assert.DoesNotContain("cloud.umami.is", policy);
        // the default host is not a host of this version's scripts any more
        Assert.Equal(400, (await SendBuild((_, _, body) => body["scriptHosts"] = new JsonArray("cloud.umami.is"))).Status);
    }

    [Fact]
    public async Task A_site_with_only_external_scripts_publishes_and_a_script_that_is_for_other_pages_is_not_on_them()
    {
        await Begin();
        var about = Id(await A.Page(SiteId, $$"""{ "title": "About", "document": {{Doc(("b1", "About"))}} }"""));
        await PutScripts(Scripts(External("chat", "https://chat.example.com/w.js", new { pages = new { only = new[] { about } } })));
        Assert.Equal(201, (await SendBuild(publish: [Home, about])).Status);
        Assert.DoesNotContain("chat.example.com", (await A.Fetch("/p")).Text);
        Assert.Contains("chat.example.com", (await A.Fetch("/p/about")).Text);
    }

    [Fact]
    public async Task Activating_a_version_with_scripts_the_site_no_longer_has_needs_site_scripts_and_one_with_fewer_scripts_does_not()
    {
        await Begin();
        await PutScripts(Scripts(Code(), External("chat", "https://chat.example.com/w.js")));
        var v1 = await Publish();
        await PutScripts("[]");
        var v2 = await Publish();
        // the permission check is the service's: a caller without site:scripts
        var service = H.Service;
        var without = new SiteCaller { Can = p => p != SitePermissions.Scripts };
        var error = await Assert.ThrowsAsync<SiteException>(() => service.ActivateVersionAsync(Id(v1), without));
        Assert.Equal((403, "scripts_differ"), (error.Status, error.Code));
        Assert.Contains("chat", error.Extra!["scripts"]!.AsArray().Select(s => s!["name"]!.GetValue<string>()));
        Assert.Equal(Id(v2), (await A.Get($"/sites/{SiteId}")).Body!["activeVersionId"]!.GetValue<string>());
        Assert.Equal(Id(v1), Id(await service.ActivateVersionAsync(Id(v1), new SiteCaller { Can = _ => true })));
        // back to the version with no scripts is always allowed
        Assert.Equal(Id(v2), Id(await service.ActivateVersionAsync(Id(v2), without)));
        // a site that still has the script may go back to a version that has it
        await PutScripts(Scripts(Code()));
        var v3 = await Publish();
        Assert.Equal(Id(v3), Id(await service.ActivateVersionAsync(Id(v3), without)));
    }

    [Fact]
    public async Task The_identity_of_a_script_is_everything_that_makes_it_run_differently_not_its_label_or_switch()
    {
        await Begin();
        var attrs = new { integrity = $"sha384-{new string('A', 64)}", crossorigin = "anonymous" };
        var baseScript = External("s", "https://cdn.example.com/s.js", new { attributes = attrs });
        await PutScripts(Scripts(baseScript));
        var v1 = await Publish();
        var service = H.Service;
        var without = new SiteCaller { Can = p => p != SitePermissions.Scripts };
        async Task Still(string script, bool allowed)
        {
            await PutScripts(Scripts(script));
            await Publish();
            if (allowed) Assert.Equal(Id(v1), Id(await service.ActivateVersionAsync(Id(v1), without)));
            else Assert.Equal("scripts_differ", (await Assert.ThrowsAsync<SiteException>(() => service.ActivateVersionAsync(Id(v1), without))).Code);
        }
        await Still(External("s", "https://cdn.example.com/s.js", new { name = "Renamed", attributes = attrs }), true);
        await Still(External("s", "https://cdn.example.com/s.js", new { attributes = new { integrity = $"sha384-{new string('B', 64)}", crossorigin = "anonymous" } }), false);
        var changed = await Assert.ThrowsAsync<SiteException>(() => service.ActivateVersionAsync(Id(v1), without));
        var entry = changed.Extra!["scripts"]![0]!;
        Assert.Equal(("s", "external", "changed"), (entry["id"]!.GetValue<string>(), entry["kind"]!.GetValue<string>(), entry["change"]!.GetValue<string>()));
        await Still(External("s", "https://cdn.example.com/s.js", new { attributes = attrs, placement = "head" }), false);
        await Still(External("s", "https://cdn.example.com/s.js", new { attributes = attrs, consent = "analytics" }), false);
        await Still(External("s", "https://cdn.example.com/s.js", new { attributes = attrs, pages = new { only = new[] { Home } } }), false);
        // two scripts on the same host: removing one is a difference
        await PutScripts(Scripts(External("a", "https://cdn.example.com/a.js"), External("b", "https://cdn.example.com/b@1/x.js")));
        var v5 = await Publish();
        await PutScripts(Scripts(External("a", "https://cdn.example.com/a.js")));
        await Publish();
        Assert.Equal("scripts_differ", (await Assert.ThrowsAsync<SiteException>(() => service.ActivateVersionAsync(Id(v5), without))).Code);
        Assert.Equal(Id(v5), Id(await service.ActivateVersionAsync(Id(v5), new SiteCaller { Can = _ => true })));
    }

    [Fact]
    public async Task The_scripts_of_a_version_are_kept_with_it_and_read_back_from_the_store()
    {
        await Begin();
        await PutScripts(Scripts(Code(), Preset("ga", "ga4", """{ "measurementId": "G-ABC123DEF4" }""")));
        var v = await Publish();
        var stored = (await H.Service.Store.GetVersionAsync(Id(v)))!;
        Assert.Equal(2, stored.ScriptIds.Count);
        Assert.Contains("www.googletagmanager.com", stored.ScriptHosts);
        Assert.Equal(["Hello", "ga"], stored.ScriptLabels.Values.Select(l => l.Name).Order(StringComparer.Ordinal).ToList());
    }

    [Fact]
    public async Task A_theme_export_and_applying_a_theme_leave_the_scripts_alone_and_an_untrusted_themes_script_is_left_out_next_to_the_owners()
    {
        await Begin();
        var up = await UploadAsync(A, "/themes/upload", Pack("harbor"));
        Assert.Equal(201, up.Status);
        Assert.Equal(200, (await A.Post($"/sites/{SiteId}/theme", new { themeId = "harbor", chrome = "keep" })).Status);
        await PutScripts(Scripts(Code()), """{ "text": "Hi" }""");
        Assert.Equal(200, (await A.Post($"/sites/{SiteId}/theme", new { themeId = "harbor" })).Status);
        var site = (await A.Get($"/sites/{SiteId}")).Body!;
        Assert.Equal(("hello", "Hi"), (site["scripts"]![0]!["id"]!.GetValue<string>(), site["consent"]!["text"]!.GetValue<string>()));
        Assert.Equal(("site_scripts", false), (site["themeScripts"]!["reason"]!.GetValue<string>(), site["themeScripts"]!["runs"]!.GetValue<bool>()));
        var export = await A.Post($"/sites/{SiteId}/theme/export", new { id = "mine", name = "Mine" });
        if (export.Status is 200 or 201) Assert.DoesNotContain("__hello", export.Text);
        // the build with the theme's script and the owner's: the theme's script is not in the policy
        var res = await SendBuild((files, routes, _) =>
        {
            var themeJs = A.BundleOf(SiteId, [Home]).GetAwaiter().GetResult()["bundle"]!["theme"]!["js"]![0]!["content"]!.GetValue<string>();
            var path = $"/assets/theme.{Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(themeJs)))[..20]}.js";
            files.Add(new JsonObject { ["path"] = path, ["contentType"] = "text/javascript", ["content"] = themeJs });
            var root = files.OfType<JsonObject>().First(f => f["path"]!.GetValue<string>() == "/");
            root["content"] = root["content"]!.GetValue<string>().Replace("</head>", $"<script src=\"/p{path}\" defer></script></head>");
        });
        Assert.True(res.Status == 201, res.Text);
        var policy = Csp(await A.Fetch("/p"));
        Assert.DoesNotContain("sandbox", policy);
        Assert.Matches(@"script-src [^;]*/assets/site\.", policy);
        Assert.DoesNotMatch(@"script-src [^;]*/assets/theme\.", policy);
        // switched off, the theme's script runs sandboxed again
        await PutScripts(Scripts(Code(new { enabled = false })));
        Assert.Equal((true, (string?)null), ((await A.Get($"/sites/{SiteId}")).Body!["themeScripts"]!["runs"]!.GetValue<bool>(), (await A.Get($"/sites/{SiteId}")).Body!["themeScripts"]!["reason"]?.GetValue<string>()));
    }

    [Fact]
    public async Task A_page_that_links_an_address_that_cannot_be_read_never_makes_the_policy_throw()
    {
        await Begin();
        await PutScripts(Scripts(External("chat", "https://a.example.com:8443/x.js")));
        await Publish();
        var entry = (await H.Service.Store.RoutingTableAsync()).Single();
        var html = "<html><body><script src=\"https://a.example.com:99999/x.js\"></script></body></html>";
        var policy = await H.Service.PagePolicyAsync(entry, entry.ActiveVersionId, html, "http://localhost");
        // the address names no host the version recorded: the page keeps the plain policy, which loads no script
        Assert.DoesNotContain("99999", policy ?? "");
    }
}

public sealed class SiteScriptsMemoryTests() : SiteScriptsTests(SiteStoreKind.Memory);

public sealed class SiteScriptsSqliteTests() : SiteScriptsTests(SiteStoreKind.Sqlite);
