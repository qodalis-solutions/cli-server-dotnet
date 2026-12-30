using System.Text.Json.Nodes;
using static Qodalis.Server.Tests.SiteApi;

namespace Qodalis.Server.Tests;

/// <summary>
/// <c>site pages ...</c> and <c>site parts ...</c>: success, validation error, permission refusal, not found, the round trips, <c>--file</c>, <c>--yes</c>, targets (port of the Node <c>site-commands-pages.test.ts</c>;
/// this server never renders, so <c>pages publish|unpublish</c> answer where to publish).
/// </summary>
public abstract class SiteCommandsPagesTests(SiteStoreKind kind) : SiteCommandsTestBase(kind)
{
    [Fact]
    public async Task Pages_list_state_q_paging_json_show_by_id_and_site_path_not_found()
    {
        await Begin();
        Assert.Matches("/about", (await Run("site pages list Demo")).Plain);
        Assert.Equal(2, (await Run("site pages list Demo --json --size 1 --page 2")).Json["total"]!.GetValue<int>());
        Assert.Equal(1, (await Run("site pages list Demo --json --q abo")).Json["total"]!.GetValue<int>());
        Assert.Contains("No pages", (await Run("site pages list Demo --state published")).Plain);
        Assert.Matches("state must be one of", (await Run("site pages list Demo --state bogus")).Plain);
        foreach (var reference in new[] { About, "Demo:/about", $"{SiteId}:/about", "/demo:about" }) Assert.Matches("About", (await Run($"site pages show {reference}")).Plain);
        (await Run("site pages show Demo:/about --json")).Json.AssertHolds($$"""{ "id": "{{About}}", "path": "/about", "state": "draft" }""");
        Assert.Matches(@"page not found: /nothing", (await Run("site pages show Demo:/nothing")).Plain);
        Assert.Matches("page not found", (await Run("site pages show nothing")).Plain);
        Assert.Matches("usage: site pages show <page>", (await Run("site pages show")).Plain);
        // the bare group is the list
        Assert.Matches("/about", (await Run("site pages Demo")).Plain);
    }

    [Fact]
    public async Task Pages_create_pairs_template_parent_seo_set_mv_cp_validation_errors()
    {
        await Begin();
        Assert.Matches("Page \"Company\" created: /company", (await Run("site pages create Demo \"Company\" slug=company seo-title=\"About the company\" in-sitemap=false")).Plain);
        (await Run("site pages show Demo:/company --json")).Json.AssertHolds("""{ "slug": "company", "inSitemap": false, "seo": { "title": "About the company" } }""");
        Assert.Matches("/company/team", (await Run("site pages create Demo Team parent=Demo:/company")).Plain);
        Assert.Matches("another page in this place has this slug", (await Run("site pages create Demo X slug=company")).Plain);
        Assert.Matches("unknown key \"colour\"", (await Run("site pages create Demo X colour=red")).Plain);
        Assert.Equal(1, (await Run("site pages create Demo X layout=wide-ish")).ExitCode);
        Assert.Matches("title is required", (await Run("site pages create Demo")).Plain);
        Assert.Matches("page not found", (await Run("site pages create Demo X parent=Demo:/missing")).Plain);
        Assert.Matches("/from-json", (await Run("site pages create Demo FromJson --json '{\"slug\":\"from-json\",\"layout\":\"default\"}'")).Plain);
        Assert.Matches(@"Page ""The company"" saved \(revision 2\)", (await Run("site pages set Demo:/company title=\"The company\" seo-description=\"Who we are\"")).Plain);
        (await Run("site pages show Demo:/company --json")).Json["seo"].AssertHolds("""{ "title": "About the company", "description": "Who we are" }""");
        Assert.Matches("No change", (await Run("site pages set Demo:/company title=\"The company\"")).Plain);
        Assert.Matches("nothing to change", (await Run("site pages set Demo:/company")).Plain);
        var stale = await Run("site pages set Demo:/company title=Other --revision 1");
        Assert.Equal(1, stale.ExitCode);
        Assert.Matches("changed by someone else", stale.Plain);
        Assert.Matches("is now at /team", (await Run("site pages mv Demo:/company/team parent=none position=0")).Plain);
        Assert.Matches("cannot be moved into itself", (await Run("site pages mv Demo:/team parent=Demo:/team")).Plain);
        Assert.Matches("site not found", (await Run("site pages mv Demo:/team parent=nope:/x")).Plain);
        Assert.Matches(@"Page copied: ""Team \(copy\)""", (await Run("site pages cp Demo:/team")).Plain);
        Assert.Matches("home page cannot be duplicated", (await Run($"site pages cp {Home}")).Plain);
    }

    [Fact]
    public async Task Pages_rm_needs_yes_and_lists_the_pages_it_would_delete_publishing_says_where_to_publish()
    {
        await Begin();
        var guard = await Run("site pages rm Demo:/about");
        Assert.Equal(1, guard.ExitCode);
        Assert.Matches(@"Would delete 1 page\(s\): /about", guard.Plain);
        Assert.Equal(200, (await A.Get($"/pages/{About}")).Status);
        // this server does not render: publish and unpublish answer where to publish, with --yes or without
        foreach (var line in new[] { "site pages publish Demo:/about", "site pages unpublish Demo:/about", "site pages unpublish Demo:/about --yes --note Gone" })
        {
            var res = await Run(line);
            Assert.Equal((line, 1), (line, res.ExitCode));
            Assert.Matches("publish from the Console or with `site-engine publish`", res.Plain);
        }
        Assert.Matches("usage: site pages publish", (await Run("site pages publish")).Plain);
        // a published page is refused until it is unpublished (the client publishes and unpublishes)
        await A.Publish(SiteId, [Home, About]);
        Assert.Matches("published; unpublish it first", (await Run("site pages rm Demo:/about --yes")).Plain);
        await A.Publish(SiteId, unpublish: [About]);
        Assert.Matches("Deleted 1 page", (await Run("site pages rm Demo:/about --yes")).Plain);
        Assert.Matches("page not found", (await Run("site pages rm Demo:/about --yes")).Plain);
        Assert.Matches("usage: site pages rm", (await Run("site pages rm")).Plain);
    }

    [Fact]
    public async Task Pages_revisions_list_show_one_restore()
    {
        await Begin();
        await Run("site pages set Demo:/about title=\"Second\"");
        await Run("site pages set Demo:/about title=\"Third\"");
        Assert.Equal(3, (await Run("site pages revisions Demo:/about --json")).Json["total"]!.GetValue<int>());
        Assert.Matches("Revision", (await Run("site pages revisions Demo:/about")).Plain);
        Assert.Equal("About", (await Run("site pages revisions Demo:/about 1")).Json["snapshot"]!["title"]!.GetValue<string>());
        Assert.Matches("revision not found", (await Run("site pages revisions Demo:/about 99")).Plain);
        Assert.Matches("revision must be a whole number", (await Run("site pages revisions Demo:/about x")).Plain);
        Assert.Matches(@"restored to revision 1 \(saved as revision 4\)", (await Run("site pages restore Demo:/about 1")).Plain);
        Assert.Equal("About", (await Run("site pages show Demo:/about --json")).Json["title"]!.GetValue<string>());
        Assert.Matches("usage: site pages restore", (await Run("site pages restore Demo:/about")).Plain);
    }

    [Fact]
    public async Task Page_document_get_and_set_round_trip_file_from_Files_invalid_documents_missing_file_no_files_read()
    {
        await BeginProtected(new() { ["editor"] = [.. ReaderRole, "site:edit"], ["files"] = [.. ReaderRole, "site:edit", "files:read"] });
        var document = (await Run("site pages doc get Demo:/about", "root")).Json;
        Assert.Equal("About us", document["blocks"]![0]!["settings"]!["body"]!.GetValue<string>());
        // the round trip: what get prints, set accepts, and nothing changes
        await Put("/docs/about.json", document.ToJsonString());
        Assert.Matches("No change", (await Run("site pages doc set Demo:/about --file /docs/about.json", "root")).Plain);
        var edited = document.DeepClone();
        edited["blocks"]![0]!["settings"]!["body"] = "New text";
        await Put("/docs/edited.json", edited.ToJsonString());
        Assert.Matches(@"Document of ""About"" saved \(revision 2\)", (await Run("site pages doc set Demo:/about --file /docs/edited.json", "root")).Plain);
        Assert.Equal("New text", (await Run("site pages doc get Demo:/about", "root")).Json["blocks"]![0]!["settings"]!["body"]!.GetValue<string>());
        Assert.Matches("revision 3", (await Run($"site pages doc set Demo:/about --json {Shell(Doc(("b9", "Inline")))}", "root")).Plain);
        var bad = await Run("site pages doc set Demo:/about --json '{\"version\":1,\"blocks\":[{\"id\":\"x\",\"type\":\"nope\"}]}'", "root");
        Assert.Equal(1, bad.ExitCode);
        Assert.Matches("document is not valid", bad.Plain);
        Assert.Matches(@"file not found: /docs/missing\.json", (await Run("site pages doc set Demo:/about --file /docs/missing.json", "root")).Plain);
        await Put("/docs/broken.json", "{nope");
        Assert.Matches("is not valid JSON", (await Run("site pages doc set Demo:/about --file /docs/broken.json", "root")).Plain);
        Assert.Matches("give --json or --file, not both", (await Run("site pages doc set Demo:/about --file /docs/about.json --json {}", "root")).Plain);
        Assert.Matches("usage: site pages doc set", (await Run("site pages doc set Demo:/about", "root")).Plain);
        Assert.Matches("must be a JSON object", (await Run("site pages doc set Demo:/about --json [1]", "root")).Plain);
        Assert.Matches("missing permission files:read", (await Run("site pages doc set Demo:/about --file /docs/about.json", "editor")).Plain);
        Assert.Equal(0, (await Run("site pages doc set Demo:/about --file /docs/about.json", "files")).ExitCode);
    }

    [Fact]
    public async Task The_whole_page_round_trip_show_json_then_set_json_changes_nothing()
    {
        await Begin();
        var shown = (await Run("site pages show Demo:/about --json")).Plain;
        Assert.Matches("No change", (await Run($"site pages set Demo:/about --json {Shell(shown)}")).Plain);
        Assert.Equal(1, (await Run("site pages show Demo:/about --json")).Json["revision"]!.GetValue<int>());
    }

    [Fact]
    public async Task A_file_value_says_so_when_the_filesystem_plugin_is_absent()
    {
        await Begin(files: false);
        var run = await Run("site pages doc set Demo:/about --file /x.json");
        Assert.Equal(1, run.ExitCode);
        Assert.Matches("filesystem plugin is not loaded", run.Plain);
    }

    [Fact]
    public async Task Pages_permission_refusals_name_the_permission()
    {
        await BeginProtected(new() { ["reader"] = ReaderRole, ["publisher"] = [.. ReaderRole, "site:publish"] });
        foreach (var line in new[] { "site pages create Demo X", "site pages set Demo:/about title=x", "site pages mv Demo:/about position=0", "site pages cp Demo:/about", "site pages rm Demo:/about --yes", "site pages doc set Demo:/about --json {}" })
            Assert.Matches("site:edit", (await Run(line, "reader")).Plain);
        Assert.Matches("site:publish", (await Run("site pages publish Demo:/about", "reader")).Plain);
        Assert.Equal(0, (await Run("site pages list Demo", "reader")).ExitCode);
        Assert.Matches("publish from the Console", (await Run("site pages publish Demo:/about", "publisher")).Plain);
    }

    [Fact]
    public async Task Parts_create_each_kind_list_show_by_name_set_name_cp_usage_rm_with_yes_errors()
    {
        await BeginProtected(new() { ["editor"] = [.. ReaderRole, "site:edit"] });
        Assert.Matches(@"Part ""Top bar"" \(header\) created", (await Run("site parts create Demo header \"Top bar\"", "root")).Plain);
        Assert.Equal(0, (await Run("site parts create Demo shared Signup --json '{\"version\":1,\"blocks\":[]}'", "root")).ExitCode);
        Assert.Matches("usage: site parts create", (await Run("site parts create Demo footer", "root")).Plain);
        Assert.Matches("kind is required", (await Run("site parts create Demo gadget X", "root")).Plain);
        Assert.Matches("exists already", (await Run("site parts create Demo shared Signup", "root")).Plain);
        Assert.Equal(["Signup"], (await Run("site parts list Demo --json --kind shared", "root")).Json["items"]!.AsArray().Select(p => p!["name"]!.GetValue<string>()));
        Assert.Matches(@"Top bar \(header\)", (await Run("site parts show Demo:\"Top bar\"", "root")).Plain);
        Assert.Matches("part not found: Nothing", (await Run("site parts show Demo:Nothing", "root")).Plain);
        Assert.Matches(@"Part ""Signup box"" saved \(revision 2\)", (await Run("site parts set Demo:Signup name=\"Signup box\"", "root")).Plain);
        Assert.Matches("No change", (await Run("site parts set Demo:\"Signup box\" name=\"Signup box\"", "root")).Plain);
        Assert.Matches("nothing to change", (await Run("site parts set Demo:\"Signup box\"", "root")).Plain);
        Assert.Matches("changed by someone else", (await Run("site parts set Demo:\"Signup box\" name=x --revision 1", "root")).Plain);
        Assert.Matches(@"Part copied: ""Signup box \(copy\)""", (await Run("site parts cp Demo:\"Signup box\"", "root")).Plain);
        Assert.Matches("used by: nothing", (await Run("site parts usage Demo:\"Signup box\"", "root")).Plain);
        var guard = await Run("site parts rm Demo:\"Signup box (copy)\"", "root");
        Assert.Equal(1, guard.ExitCode);
        Assert.Matches(@"Would delete 1 part", guard.Plain);
        Assert.Matches("Deleted 1 part", (await Run("site parts rm Demo:\"Signup box (copy)\" --yes", "root")).Plain);
        Assert.Matches("part not found", (await Run("site parts rm Demo:\"Signup box (copy)\" --yes", "root")).Plain);
        Assert.Matches("site:design", (await Run("site parts create Demo footer Foot", "editor")).Plain);
        Assert.Equal(0, (await Run("site parts create Demo snippet Snip", "editor")).ExitCode);
        Assert.Equal(0, (await Run("site parts rm Demo:Snip --yes", "editor")).ExitCode);
    }

    [Fact]
    public async Task An_ambiguous_part_name_lists_the_candidates_usage_of_a_part_that_is_used()
    {
        await Begin();
        await A.Post($"/sites/{SiteId}/parts", """{ "kind": "snippet", "name": "Box" }""");
        await A.Post($"/sites/{SiteId}/parts", """{ "kind": "shared", "name": "Box" }""");
        var res = await Run("site parts show Demo:Box");
        Assert.Equal(1, res.ExitCode);
        Assert.Matches(@"names more than one part of Demo: Box \((snippet|shared)", res.Plain);
        var header = (await A.Post($"/sites/{SiteId}/parts", """{ "kind": "header", "name": "Top" }""")).Body!;
        await A.Put($"/sites/{SiteId}", new JsonObject { ["header"] = Id(header) });
        Assert.Matches("site header", (await Run("site parts usage Demo:Top")).Plain);
        Assert.Matches("in use", (await Run("site parts rm Demo:Top --yes")).Plain);
        // the bare group is the list
        Assert.Matches("Top", (await Run("site parts Demo")).Plain);
    }

    [Fact]
    public async Task Part_document_and_the_whole_part_round_trip_file_invalid_document()
    {
        await Begin();
        await A.Post($"/sites/{SiteId}/parts", $$"""{ "kind": "shared", "name": "Signup", "document": {{Doc(("s1", "Sign up now"))}} }""");
        var document = (await Run("site parts doc get Demo:Signup")).Json;
        await Put("/docs/part.json", document.ToJsonString());
        Assert.Matches("No change", (await Run("site parts doc set Demo:Signup --file /docs/part.json")).Plain);
        var edited = document.DeepClone();
        edited["blocks"]![0]!["settings"]!["body"] = "Join us";
        Assert.Matches(@"saved \(revision 2\)", (await Run($"site parts doc set Demo:Signup --json {Shell(edited.ToJsonString())}")).Plain);
        Assert.Matches("document is not valid", (await Run("site parts doc set Demo:Signup --json '{\"version\":1,\"blocks\":[{\"id\":\"x\",\"type\":\"nope\"}]}'")).Plain);
        var shown = (await Run("site parts show Demo:Signup --json")).Plain;
        Assert.Matches("No change", (await Run($"site parts set Demo:Signup --json {Shell(shown)}")).Plain);
        Assert.Matches("part not found", (await Run("site parts doc get Demo:Nothing")).Plain);
        Assert.Matches("usage: site parts doc set", (await Run("site parts doc set Demo:Signup")).Plain);
    }
}

public sealed class SiteCommandsPagesMemoryTests() : SiteCommandsPagesTests(SiteStoreKind.Memory);

public sealed class SiteCommandsPagesSqliteTests() : SiteCommandsPagesTests(SiteStoreKind.Sqlite);
