using System.Text.Json.Nodes;
using static Qodalis.Server.Tests.SiteApi;

namespace Qodalis.Server.Tests;

/// <summary>
/// <c>site info|stats</c>, <c>site sites ...</c> and <c>site theme ...</c>: every command's success, validation error, permission refusal and not-found; targets, paging, <c>--yes</c> (port of the Node
/// <c>site-commands-sites.test.ts</c>; this server answers <c>render</c> <c>client</c> and never rebuilds a live site, so the move of a live site says the client builds again).
/// </summary>
public abstract class SiteCommandsSitesTests(SiteStoreKind kind) : SiteCommandsTestBase(kind)
{
    [Fact]
    public async Task Info_and_stats_print_the_engine_and_the_counts_as_json_too()
    {
        await Begin();
        Assert.Matches("Engine", (await Run("site info")).Plain);
        Assert.Equal("client", (await Run("site info --json")).Json["render"]!.GetValue<string>());
        (await Run("site stats --json")).Json.AssertHolds("""{ "sites": 1, "pages": 2 }""");
        Assert.Matches("Sites", (await Run("site stats")).Plain);
    }

    [Fact]
    public async Task The_bare_site_command_lists_the_groups()
    {
        await Begin();
        var res = await Run("site");
        foreach (var group in new[] { "sites", "pages", "parts", "menus", "media", "forms", "data", "theme", "themes", "publish", "versions", "redirects", "export", "flows" }) Assert.Contains(group, res.Plain);
    }

    [Fact]
    public async Task Sites_show_by_id_name_and_address_json_is_what_set_accepts_not_found()
    {
        await Begin();
        foreach (var reference in new[] { SiteId, "Demo", "/demo", "demo" }) Assert.Matches("Demo", (await Run($"site sites show {reference}")).Plain);
        var shown = (await Run("site sites show Demo --json")).Json;
        shown.AssertHolds($$"""{ "id": "{{SiteId}}", "name": "Demo", "pathPrefix": "/demo" }""");
        var missing = await Run("site sites show nothing");
        Assert.Equal(1, missing.ExitCode);
        Assert.Matches(@"site not found: nothing; sites: Demo \([0-9A-Z]{26}\)", missing.Plain);
        Assert.Matches("usage: site sites show <site>", (await Run("site sites show")).Plain);
        // what show prints, set accepts: nothing changes
        Assert.Matches("No change", (await Run($"site sites set Demo --json {Shell(shown.ToJsonString())}")).Plain);
    }

    [Fact]
    public async Task An_ambiguous_name_is_an_error_that_lists_the_candidates()
    {
        await Begin();
        var other = await A.Site("""{ "name": "Demo", "pathPrefix": "/other" }""");
        var res = await Run("site sites show Demo");
        Assert.Equal(1, res.ExitCode);
        Assert.Matches("names more than one site", res.Plain);
        Assert.Contains(SiteId, res.Plain);
        Assert.Contains(Id(other), res.Plain);
        Assert.Equal(0, (await Run($"site sites show {Id(other)}")).ExitCode);
        Assert.Contains(Id(other), (await Run("site sites show /other")).Plain);
    }

    [Fact]
    public async Task Sites_list_pages_by_page_size_and_skip_take_q_json_the_total()
    {
        await Begin();
        await A.Site("""{ "name": "Two", "pathPrefix": "/two" }""");
        await A.Site("""{ "name": "Three", "pathPrefix": "/three" }""");
        var p1 = (await Run("site sites list --json --size 2")).Json;
        Assert.Equal((2, 3), (p1["items"]!.AsArray().Count, p1["total"]!.GetValue<int>()));
        Assert.Single((await Run("site sites list --json --size 2 --page 2")).Json["items"]!.AsArray());
        Assert.Single((await Run("site sites list --json --take 1 --skip 2")).Json["items"]!.AsArray());
        Assert.Equal(1, (await Run("site sites list --json --q thr")).Json["total"]!.GetValue<int>());
        var bad = await Run("site sites list --size 500");
        Assert.Equal(1, bad.ExitCode);
        Assert.Matches("size must be", bad.Plain);
        Assert.Equal(1, (await Run("site sites list --page 0 --size 5")).ExitCode);
        // the bare group is the list
        Assert.Matches("Three", (await Run("site sites")).Plain);
    }

    [Fact]
    public async Task Sites_create_from_key_value_words_and_json_a_validation_error_a_refusal_without_site_admin()
    {
        await BeginProtected(new() { ["reader"] = ReaderRole });
        var made = await Run("site sites create Shop path=/shop language=de hosts=shop.example.com indexable=false", "root");
        Assert.Equal(0, made.ExitCode);
        Assert.Matches("Site \"Shop\" created", made.Plain);
        (await Run("site sites show Shop --json", "root")).Json.AssertHolds("""{ "pathPrefix": "/shop", "language": "de", "hosts": ["shop.example.com"], "indexable": false }""");
        Assert.Matches("Site \"Blog\" created", (await Run("site sites create Blog --json '{\"pathPrefix\":\"/blog\",\"title\":\"The blog\"}'", "root")).Plain);
        Assert.Equal("The blog", (await Run("site sites show Blog --json", "root")).Json["title"]!.GetValue<string>());
        var clash = await Run("site sites create Again path=/shop hosts=shop.example.com", "root");
        Assert.Equal(1, clash.ExitCode);
        Assert.Matches("already has this address", clash.Plain);
        Assert.Matches("unknown key \"colour\"; the keys are: name, title", (await Run("site sites create X colour=red", "root")).Plain);
        Assert.Matches("name is required", (await Run("site sites create", "root")).Plain);
        Assert.Matches("--json is not valid JSON", (await Run("site sites create X --json {bad", "root")).Plain);
        var refused = await Run("site sites create Nope", "reader");
        Assert.True(refused.Status == 403 || refused.ExitCode == 1);
        Assert.Matches("site:admin", refused.Plain);
    }

    [Fact]
    public async Task Sites_set_isolate_host_keeps_the_Console_off_the_hosts_of_a_site_needs_a_host_and_show_says_where_the_site_stands()
    {
        await BeginProtected(new() { ["reader"] = ReaderRole });
        // no host: refused with the field named
        var bare = await Run("site sites set Demo isolate-host=on", "root");
        Assert.Equal(1, bare.ExitCode);
        Assert.Matches("isolateHost needs at least one host", bare.Plain);
        Assert.Equal(1, (await Run("site sites set Demo isolate-host=maybe", "root")).ExitCode);
        Assert.Equal(1, (await Run("site sites set Demo isolate-host=on", "reader")).ExitCode);
        var shows = (await Run("site sites show Demo --json", "root")).Json;
        shows.AssertHolds("""{ "isolateHost": false, "sharesConsoleAddress": true, "scriptsShareConsole": false }""");
        // a server command has no request to lock itself out of
        var on = await Run("site sites set Demo hosts=demo.example.com isolate-host=on", "root");
        Assert.Equal(0, on.ExitCode);
        Assert.Matches("no longer answered on demo.example.com", on.Plain);
        (await Run("site sites show Demo --json", "root")).Json.AssertHolds("""{ "isolateHost": true, "sharesConsoleAddress": false, "scriptsShareConsole": false }""");
        Assert.Matches("Console off the hosts: yes", (await Run("site sites show Demo", "root")).Plain);
        Assert.Equal(1, (await Run("site sites set Demo hosts=", "root")).ExitCode);
        var off = await Run("site sites set Demo isolate-host=off", "root");
        Assert.Equal(0, off.ExitCode);
        Assert.Matches("answered on the hosts of the site again", off.Plain);
        (await Run("site sites show Demo --json", "root")).Json.AssertHolds("""{ "isolateHost": false, "sharesConsoleAddress": true }""");
        var entries = await H.Audit.GetEntriesAsync(new Qodalis.Server.Abstractions.Audit.AuditQueryOptions { Limit = 1000 });
        Assert.Equal(2, entries.Count(e => e.Event == "site.site.update" && System.Text.Json.JsonSerializer.Serialize(e).Contains("isolateHost")));
        Assert.Equal(2, entries.Count(e => e.Event == "site.isolate-host"));
    }

    [Fact]
    public async Task Sites_set_pairs_a_no_op_the_revision_a_refusal_naming_the_permission_a_move_of_a_live_site_needs_yes()
    {
        await BeginProtected(new() { ["designer"] = [.. ReaderRole, "site:design"] });
        var ok = await Run("site sites set Demo name=\"Demo shop\" language=de footer-text=\"Bye\"", "root");
        Assert.Matches(@"Site ""Demo shop"" changed \(revision 2\)", ok.Plain);
        (await Run($"site sites show {SiteId} --json", "root")).Json.AssertHolds("""{ "name": "Demo shop", "language": "de", "footerText": "Bye", "revision": 2 }""");
        Assert.Matches("No change", (await Run($"site sites set {SiteId} name=\"Demo shop\"", "root")).Plain);
        var stale = await Run($"site sites set {SiteId} name=Other --revision 1", "root");
        Assert.Equal(1, stale.ExitCode);
        Assert.Matches("changed by someone else", stale.Plain);
        Assert.Matches("nothing to change", (await Run($"site sites set {SiteId}", "root")).Plain);
        Assert.Matches("language", (await Run($"site sites set {SiteId} language=!!", "root")).Plain);
        Assert.Matches("indexable must be true or false", (await Run($"site sites set {SiteId} indexable=maybe", "root")).Plain);
        Assert.Matches("site not found", (await Run("site sites set nothing name=x", "root")).Plain);
        // a live site: moving it needs --yes; this server does not build it again, it says the client does
        await A.Publish(SiteId, [Home], user: Bearer("root"));
        var guard = await Run($"site sites set {SiteId} path=/moved", "root");
        Assert.Equal(1, guard.ExitCode);
        Assert.Matches("Would move the live site", guard.Plain);
        Assert.Equal("/demo", (await A.Get($"/sites/{SiteId}", Bearer("root"))).Body!["pathPrefix"]!.GetValue<string>());
        var moved = await Run($"site sites set {SiteId} path=/moved --yes", "root");
        Assert.Matches("built by the Console or `site-engine publish`", moved.Plain);
        Assert.Equal("/moved", (await A.Get($"/sites/{SiteId}", Bearer("root"))).Body!["pathPrefix"]!.GetValue<string>());
        // the permission of the field
        var refused = await Run($"site sites set {SiteId} hosts=a.example.com --yes", "designer");
        Assert.Equal(1, refused.ExitCode);
        Assert.Matches("needs permission site:admin", refused.Plain);
        Assert.Equal(0, (await Run($"site sites set {SiteId} title=Designed", "designer")).ExitCode);
        Assert.Equal(0, (await Run($"site sites set {SiteId} hosts=a.example.com --yes", "root")).ExitCode);
    }

    [Fact]
    public async Task Logo_favicon_header_and_menus_are_named_by_file_part_and_menu_names()
    {
        await Begin();
        var header = (await A.Post($"/sites/{SiteId}/parts", """{ "kind": "header", "name": "Top bar" }""")).Body!;
        var menu = (await A.Post($"/sites/{SiteId}/menus", """{ "name": "Main", "items": [] }""")).Body!;
        Assert.Equal(0, (await Run("site sites set Demo header=\"Top bar\" header-menu=Main")).ExitCode);
        (await Run("site sites show Demo --json")).Json.AssertHolds($$"""{ "header": "{{Id(header)}}", "headerMenuId": "{{Id(menu)}}" }""");
        Assert.Equal(0, (await Run("site sites set Demo header=none header-menu=")).ExitCode);
        (await Run("site sites show Demo --json")).Json.AssertHolds("""{ "header": null, "headerMenuId": null }""");
        Assert.Matches("part not found", (await Run("site sites set Demo header=\"Nope\"")).Plain);
        // a file of Files by its path
        await H.PutFileAsync("/pics/logo.png", SiteTestHost.Png);
        await A.Post($"/sites/{SiteId}/media", """{ "path": "/pics/logo.png", "alt": "Logo" }""");
        Assert.Equal(0, (await Run("site sites set Demo logo=/pics/logo.png")).ExitCode);
        Assert.NotNull((await Run("site sites show Demo --json")).Json["logoMediaId"]);
        Assert.Equal(0, (await Run("site sites set Demo logo=none")).ExitCode);
    }

    [Fact]
    public async Task Sites_rm_needs_yes_says_what_it_would_do_and_deletes_not_found_refused_without_site_admin()
    {
        await BeginProtected(new() { ["reader"] = ReaderRole });
        var guard = await Run("site sites rm Demo", "root");
        Assert.Equal(1, guard.ExitCode);
        Assert.Matches(@"Would delete the site ""Demo"" with its 2 page\(s\)", guard.Plain);
        Assert.Equal(1, (await Run("site sites list --json", "root")).Json["total"]!.GetValue<int>());
        var refused = await Run("site sites rm Demo --yes", "reader");
        Assert.Matches("site:admin", refused.Plain);
        Assert.Matches("Site \"Demo\" deleted", (await Run("site sites rm Demo --yes", "root")).Plain);
        Assert.Equal(0, (await Run("site sites list --json", "root")).Json["total"]!.GetValue<int>());
        Assert.Matches("site not found", (await Run("site sites rm Demo --yes", "root")).Plain);
    }

    [Fact]
    public async Task Check_address_free_taken_invalid()
    {
        await Begin();
        Assert.Matches("served", (await Run("site sites check-address path=/free")).Plain);
        var taken = await Run("site sites check-address path=/demo");
        Assert.Equal(1, taken.ExitCode);
        Assert.Matches("already has this address", taken.Plain);
        Assert.Equal(0, (await Run($"site sites check-address path=/demo site={SiteId}")).ExitCode);
        Assert.True((await Run("site sites check-address path=/x --json")).Json["ok"]!.GetValue<bool>());
        Assert.Equal(1, (await Run("site sites check-address path=Bad")).ExitCode);
    }

    [Fact]
    public async Task Theme_show_presets_apply_preset_set_a_round_trip_changes_nothing_validation_permission()
    {
        await BeginProtected(new() { ["reader"] = ReaderRole });
        var theme = (await Run("site theme show Demo", "root")).Json;
        var list = (await Run("site theme presets --json", "root")).Json.AsArray();
        Assert.True(list.Count > 1);
        Assert.Contains(list[1]!["id"]!.GetValue<string>(), (await Run("site theme presets", "root")).Plain);
        // the round trip: show prints what set accepts
        Assert.Matches("No change", (await Run($"site theme set Demo --json {Shell(theme.ToJsonString())}", "root")).Plain);
        var applied = await Run($"site theme apply-preset Demo {list[1]!["id"]!.GetValue<string>()}", "root");
        Assert.Matches("applied to \"Demo\"", applied.Plain);
        Assert.False(JsonNode.DeepEquals((await Run("site theme show Demo", "root")).Json, theme));
        Assert.Matches("preset not found: nope; the presets are", (await Run("site theme apply-preset Demo nope", "root")).Plain);
        var bad = await Run("site theme set Demo --json '{\"colors\":1}'", "root");
        Assert.Equal(1, bad.ExitCode);
        Assert.Matches("(?i)theme", bad.Plain);
        Assert.Matches("usage: site theme set", (await Run("site theme set Demo", "root")).Plain);
        Assert.Matches("site not found", (await Run("site theme show nothing", "root")).Plain);
        var refused = await Run($"site theme apply-preset Demo {list[0]!["id"]!.GetValue<string>()}", "reader");
        Assert.Matches("site:design", refused.Plain);
    }
}

public sealed class SiteCommandsSitesMemoryTests() : SiteCommandsSitesTests(SiteStoreKind.Memory);

public sealed class SiteCommandsSitesSqliteTests() : SiteCommandsSitesTests(SiteStoreKind.Sqlite);
