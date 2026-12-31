using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Admin.Extensions;
using Qodalis.Server.Plugin.Site;
using static Qodalis.Server.Tests.SiteApi;

namespace Qodalis.Server.Tests;

/// <summary>
/// Administration rules (port of the Node <c>site-address-check.test.ts</c> and <c>site-address-move.test.ts</c>): <c>POST /sites/address-check</c> answers the rules of the save path
/// without saving, a live site at the root wins over the admin plugin's redirect of <c>/</c> to the Console, and moving a live site answers <c>rebuildNeeded</c> because this server
/// never renders (a client builds again). Not ported, because they need the engine's renderer or the Node-only service patch: "builds the site again for the new address" (the
/// rendered links and CSS), "a failing build does not save the address" (<c>buildOrThrow</c>). The mounting order of the admin and site plugins is not a variable here:
/// the site serving is first in the pipeline whatever order the host calls its middleware in.
/// </summary>
public abstract class SiteAddressTests(SiteStoreKind kind) : SiteTestBase(kind)
{
    [Fact]
    public async Task Accepts_a_free_path_and_answers_the_address_on_this_server()
    {
        await Start();
        var res = await A.Post("/sites/address-check", """{ "pathPrefix": "/blog", "hosts": [] }""");
        Assert.Equal(200, res.Status);
        Assert.True(res.Body!["ok"]!.GetValue<bool>());
        Assert.Empty(res.Body["errors"]!.AsArray());
        var addresses = res.Body["addresses"]!.AsArray();
        Assert.Single(addresses);
        Assert.Equal("served", addresses[0]!["state"]!.GetValue<string>());
        Assert.Matches(@"^http://[^/]+/blog$", addresses[0]!["url"]!.GetValue<string>());
        Assert.Matches(@"^http://[^/]+/$", (await A.Post("/sites/address-check", """{ "pathPrefix": "" }""")).Body!["addresses"]![0]!["url"]!.GetValue<string>());
    }

    [Fact]
    public async Task Reports_the_same_invalid_values_as_the_save_path_with_the_field_and_the_code()
    {
        await Start();
        var reserved = await A.Post("/sites/address-check", """{ "pathPrefix": "/qd" }""");
        Assert.False(reserved.Body!["ok"]!.GetValue<bool>());
        Assert.Equal(("pathPrefix", "reserved_prefix"), (reserved.Body["errors"]![0]!["field"]!.GetValue<string>(), reserved.Body["errors"]![0]!["code"]!.GetValue<string>()));
        var bad = (await A.Post("/sites/address-check", """{ "pathPrefix": "/Bad Path" }""")).Body!["errors"]![0]!;
        Assert.Equal(("pathPrefix", "invalid"), (bad["field"]!.GetValue<string>(), bad["code"]!.GetValue<string>()));
        var host = (await A.Post("/sites/address-check", """{ "pathPrefix": "/a", "hosts": ["not a host"] }""")).Body!["errors"]![0]!;
        Assert.Equal(("hosts", "invalid"), (host["field"]!.GetValue<string>(), host["code"]!.GetValue<string>()));
        var both = await A.Post("/sites/address-check", """{ "pathPrefix": "/api", "hosts": ["x y"] }""");
        Assert.Equal(["hosts", "pathPrefix"], both.Body!["errors"]!.AsArray().Select(e => e!["field"]!.GetValue<string>()).Order(StringComparer.Ordinal));
        Assert.Empty(both.Body["addresses"]!.AsArray());
        // the save path says the same for the same values
        Assert.Equal("reserved_prefix", (await A.Post("/sites", """{ "name": "X", "pathPrefix": "/qd" }""")).Code);
    }

    [Fact]
    public async Task Names_the_site_that_has_the_address_and_leaves_the_site_being_edited_out()
    {
        await Start();
        var first = await A.Site("""{ "name": "First", "pathPrefix": "/a", "hosts": ["a.example.com"] }""");
        var taken = await A.Post("/sites/address-check", """{ "pathPrefix": "/a", "hosts": ["a.example.com", "b.example.com"] }""");
        Assert.False(taken.Body!["ok"]!.GetValue<bool>());
        var error = taken.Body["errors"]![0]!;
        Assert.Equal(("pathPrefix", "address_taken"), (error["field"]!.GetValue<string>(), error["code"]!.GetValue<string>()));
        Assert.Contains("First", error["message"]!.GetValue<string>());
        var byHost = taken.Body["addresses"]!.AsArray().ToDictionary(x => x!["host"]!.GetValue<string>());
        Assert.Equal("taken", byHost["a.example.com"]!["state"]!.GetValue<string>());
        byHost["a.example.com"]!["takenBy"].AssertHolds($$"""{ "id": "{{Id(first)}}", "name": "First" }""");
        Assert.NotEqual("taken", byHost["b.example.com"]!["state"]!.GetValue<string>());
        // editing the first site itself: no clash
        Assert.True((await A.Post("/sites/address-check", $$"""{ "siteId": "{{Id(first)}}", "pathPrefix": "/a", "hosts": ["a.example.com"] }""")).Body!["ok"]!.GetValue<bool>());
        // another prefix on the same host is free
        Assert.True((await A.Post("/sites/address-check", """{ "pathPrefix": "/other", "hosts": ["a.example.com"] }""")).Body!["ok"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Says_when_the_server_does_not_accept_a_host_name_yet_a_server_without_sign_in()
    {
        await Start();
        var res = await A.Post("/sites/address-check", """{ "pathPrefix": "", "hosts": ["site.example.org", "localhost"] }""");
        Assert.True(res.Body!["ok"]!.GetValue<bool>());
        var byHost = res.Body["addresses"]!.AsArray().ToDictionary(x => x!["host"]!.GetValue<string>());
        Assert.Equal(("host_not_allowed", "https://site.example.org/"), (byHost["site.example.org"]!["state"]!.GetValue<string>(), byHost["site.example.org"]!["url"]!.GetValue<string>()));
        Assert.Equal("served", byHost["localhost"]!["state"]!.GetValue<string>());
    }

    [Fact]
    public async Task Is_404_for_an_unknown_site_and_400_for_a_body_that_is_not_an_object_and_saves_nothing()
    {
        await Start();
        Assert.Equal(404, (await A.Post("/sites/address-check", """{ "siteId": "nope", "pathPrefix": "/a" }""")).Status);
        Assert.Equal(400, (await A.Post("/sites/address-check", "[1]")).Status);
        Assert.Equal(0, (await A.Get("/sites")).Body!["total"]!.GetValue<int>());
    }

    [Fact]
    public async Task The_list_can_be_searched_by_name_path_or_host_and_the_total_is_of_the_matches()
    {
        await Start();
        await A.Site("""{ "name": "Docs", "pathPrefix": "/docs" }""");
        await A.Site("""{ "name": "Shop", "pathPrefix": "/shop", "hosts": ["store.example.com"] }""");
        await A.Site("""{ "name": "Blog", "pathPrefix": "/news" }""");
        async Task<string[]> Names(string q) => (await A.Get($"/sites?q={Uri.EscapeDataString(q)}")).Body!["items"]!.AsArray().Select(s => s!["name"]!.GetValue<string>()).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(["Docs"], await Names("DOC"));
        Assert.Equal(["Blog"], await Names("news"));
        Assert.Equal(["Shop"], await Names("store.example"));
        Assert.Equal(["Blog", "Docs", "Shop"], await Names(""));
        Assert.Empty(await Names("zzz"));
        var paged = (await A.Get("/sites?q=o&size=1")).Body!;
        Assert.Equal((3, 1), (paged["total"]!.GetValue<int>(), paged["items"]!.AsArray().Count));
    }

    // ---------------------------------------------------------------- moving a live site

    private async Task<(JsonNode Site, JsonNode Landing)> StartLive(bool published = true)
    {
        await Start();
        var site = await A.Site("""{ "name": "Move", "pathPrefix": "/site" }""");
        var landing = await A.Page(Id(site), $$"""{ "title": "Landing", "document": {{Doc(("b1", "Landing text"))}} }""");
        if (published) await A.Publish(Id(site), [Id(site, "homePageId"), Id(landing)]);
        return (site, landing);
    }

    [Fact]
    public async Task A_server_that_does_not_render_answers_rebuildNeeded_and_keeps_the_old_version_when_the_address_of_a_live_site_changes()
    {
        var (site, _) = await StartLive();
        var res = await A.Put($"/sites/{Id(site)}", """{ "pathPrefix": "/moved" }""");
        Assert.Equal(200, res.Status);
        res.Body.AssertHolds("""{ "pathPrefix": "/moved", "rebuilt": false, "rebuildNeeded": true }""");
        Assert.Equal(1, (await A.Get($"/sites/{Id(site)}/versions")).Body!["total"]!.GetValue<int>());
        // the base URL is baked into the files too
        var again = await A.Put($"/sites/{Id(site)}", """{ "baseUrl": "https://example.com/moved" }""");
        again.Body.AssertHolds("""{ "rebuilt": false, "rebuildNeeded": true }""");
    }

    [Fact]
    public async Task A_site_that_was_never_published_has_nothing_to_rebuild()
    {
        var (site, _) = await StartLive(published: false);
        var res = await A.Put($"/sites/{Id(site)}", """{ "pathPrefix": "/other" }""");
        Assert.Equal(200, res.Status);
        res.Body.AssertHolds("""{ "pathPrefix": "/other", "rebuilt": false, "rebuildNeeded": false }""");
        Assert.Equal(0, (await A.Get($"/sites/{Id(site)}/versions")).Body!["total"]!.GetValue<int>());
    }

    [Fact]
    public async Task A_change_that_is_not_baked_into_the_files_needs_no_rebuild()
    {
        var (site, _) = await StartLive();
        // the hosts are routing only: no file names them (a rename is a feed of the pages, see SiteRebuildNeededTests)
        var res = await A.Put($"/sites/{Id(site)}", """{ "hosts": ["site.example.com"] }""");
        Assert.Equal(200, res.Status);
        Assert.False(res.Body!["rebuilt"]!.GetValue<bool>());
        Assert.False(res.Body["rebuildNeeded"]!.GetValue<bool>());
        Assert.Equal(1, (await A.Get($"/sites/{Id(site)}/versions")).Body!["total"]!.GetValue<int>());
    }

    // ---------------------------------------------------------------- a live site at the root and the Console redirect of /

    private async Task StartWithRedirect(bool rootSite, bool redirect = true)
    {
        await Start(qd: c => c.AddAdmin(a => a.RedirectRoot(redirect)), afterRouting: app => app.UseQodalisAdmin());
        var site = await A.Site($$"""{ "name": "Root", "pathPrefix": "{{(rootSite ? "" : "/blog")}}" }""");
        await A.Publish(Id(site), [Id(site, "homePageId")]);
    }

    [Fact]
    public async Task A_live_root_site_wins_over_the_redirect_of_the_root_to_the_Console()
    {
        await StartWithRedirect(rootSite: true);
        var res = await A.Fetch("/");
        Assert.Equal(200, res.Status);
        Assert.Contains("<!doctype html>", res.Text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Without_a_live_root_site_the_redirect_works_as_before()
    {
        await StartWithRedirect(rootSite: false);
        var res = await A.Fetch("/");
        Assert.Equal(302, res.Status);
        Assert.Equal("/qd/admin/", res.Location);
    }

    [Fact]
    public async Task The_address_check_notes_the_redirect_for_the_root_address_only()
    {
        await StartWithRedirect(rootSite: false);
        Assert.Equal(["console_root_redirect"], (await A.Post("/sites/address-check", """{ "pathPrefix": "" }""")).Body!["notes"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Empty((await A.Post("/sites/address-check", """{ "pathPrefix": "/blog2" }""")).Body!["notes"]!.AsArray());
    }

    [Fact]
    public async Task The_address_check_has_no_notes_while_the_redirect_is_off()
    {
        await Start();
        Assert.Empty((await A.Post("/sites/address-check", """{ "pathPrefix": "" }""")).Body!["notes"]!.AsArray());
    }

    [Fact]
    public async Task The_address_check_has_no_notes_with_the_admin_plugin_while_its_redirect_is_off()
    {
        await StartWithRedirect(rootSite: false, redirect: false);
        Assert.Empty((await A.Post("/sites/address-check", """{ "pathPrefix": "" }""")).Body!["notes"]!.AsArray());
    }
}

public sealed class SiteAddressMemoryTests() : SiteAddressTests(SiteStoreKind.Memory);

public sealed class SiteAddressSqliteTests() : SiteAddressTests(SiteStoreKind.Sqlite);
