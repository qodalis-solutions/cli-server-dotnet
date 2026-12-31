using System.Text.Json.Nodes;
using static Qodalis.Server.Tests.SiteApi;

namespace Qodalis.Server.Tests;

/// <summary>
/// <c>site menus ...</c>, <c>site media ...</c> and <c>site forms ...</c>: success, validation error, permission refusal, not found, the round trips, <c>--yes</c>, targets (port of the Node
/// <c>site-commands-content.test.ts</c>; a terminal cannot upload, so <c>media link</c> takes a file that is in Files).
/// </summary>
public abstract class SiteCommandsContentTests(SiteStoreKind kind) : SiteCommandsTestBase(kind)
{
    [Fact]
    public async Task Menus_create_with_items_list_show_by_name_set_items_get_and_set_round_trips_rm()
    {
        await Begin();
        var items = new JsonArray
        {
            new JsonObject { ["label"] = "About", ["link"] = new JsonObject { ["type"] = "page", ["pageId"] = About } },
            new JsonObject { ["label"] = "Docs", ["link"] = new JsonObject { ["type"] = "url", ["url"] = "https://example.com/docs" }, ["children"] = new JsonArray(new JsonObject { ["label"] = "API", ["link"] = new JsonObject { ["type"] = "url", ["url"] = "/api" } }) },
        };
        Assert.Matches("Menu \"Main\" created", (await Run($"site menus create Demo Main --json {Shell(items.ToJsonString())}")).Plain);
        Assert.Equal(1, (await Run("site menus list Demo --json")).Json["total"]!.GetValue<int>());
        Assert.Matches("Main", (await Run("site menus list Demo")).Plain);
        var menu = (await Run("site menus show Demo:Main --json")).Json;
        Assert.Equal(2, menu["items"]!.AsArray().Count);
        Assert.Matches(@"3 item\(s\)", (await Run("site menus show Demo:Main")).Plain);
        // round trips: what show --json prints, set --json accepts; the same for items get/set
        Assert.Matches("No change", (await Run($"site menus set Demo:Main --json {Shell(menu.ToJsonString())}")).Plain);
        Assert.Matches("No change", (await Run($"site menus items set Demo:Main --json {Shell((await Run("site menus items get Demo:Main")).Plain)}")).Plain);
        Assert.Matches("Menu \"Main menu\" saved", (await Run("site menus set Demo:Main name=\"Main menu\"")).Plain);
        Assert.Matches("has 1 item", (await Run("site menus items set Demo:\"Main menu\" --json '[{\"label\":\"Home\",\"link\":{\"type\":\"url\",\"url\":\"/\"}}]'")).Plain);
        // errors
        Assert.Matches("URL must be http", (await Run("site menus items set Demo:\"Main menu\" --json '[{\"label\":\"x\",\"link\":{\"type\":\"url\",\"url\":\"javascript:1\"}}]'")).Plain);
        Assert.Matches("must be a JSON list", (await Run("site menus items set Demo:\"Main menu\" --json {}")).Plain);
        Assert.Matches("usage: site menus items set", (await Run("site menus items set Demo:\"Main menu\"")).Plain);
        Assert.Matches("nothing to change", (await Run("site menus set Demo:\"Main menu\"")).Plain);
        Assert.Matches("usage: site menus create", (await Run("site menus create Demo")).Plain);
        Assert.Matches("menu not found: Nothing", (await Run("site menus show Demo:Nothing")).Plain);
        var guard = await Run("site menus rm Demo:\"Main menu\"");
        Assert.Equal(1, guard.ExitCode);
        Assert.Matches("Would delete the menu \"Main menu\"", guard.Plain);
        Assert.Matches("Menu \"Main menu\" deleted", (await Run("site menus rm Demo:\"Main menu\" --yes")).Plain);
        Assert.Matches("menu not found", (await Run("site menus rm Demo:\"Main menu\" --yes")).Plain);
    }

    [Fact]
    public async Task A_menu_the_site_uses_is_refused_for_deletion_permissions_edit_for_menus_design_when_the_site_uses_the_menu()
    {
        await BeginProtected(new() { ["reader"] = ReaderRole, ["editor"] = [.. ReaderRole, "site:edit"] });
        await A.Post($"/sites/{SiteId}/menus", """{ "name": "Head", "items": [] }""", Bearer("root"));
        await Run("site sites set Demo header-menu=Head", "root");
        Assert.Matches("in use", (await Run("site menus rm Demo:Head --yes", "root")).Plain);
        foreach (var line in new[] { "site menus create Demo X", "site menus set Demo:Head name=Y" })
            Assert.Matches("site:edit", (await Run(line, "reader")).Plain);
        Assert.Matches("missing permission site:design", (await Run("site menus set Demo:Head name=Y", "editor")).Plain);
        Assert.Equal(0, (await Run("site menus show Demo:Head", "reader")).ExitCode);
    }

    [Fact]
    public async Task Media_link_list_show_by_path_set_alt_usage_rm_with_yes_validation_not_found()
    {
        await Begin();
        await H.PutFileAsync("/pics/logo.png", SiteTestHost.Png);
        var linked = await Run("site media link Demo /pics/logo.png alt=\"Shop logo\" width=1 height=1");
        Assert.Matches(@"Linked: /pics/logo\.png", linked.Plain);
        Assert.Matches("Already linked", (await Run("site media link Demo /pics/logo.png")).Plain);
        Assert.Equal(1, (await Run("site media list Demo --json")).Json["total"]!.GetValue<int>());
        Assert.Equal(1, (await Run("site media list Demo --q shop --json")).Json["total"]!.GetValue<int>());
        Assert.Contains("No files linked", (await Run("site media list Demo --q nothing")).Plain);
        (await Run("site media show Demo:/pics/logo.png --json")).Json.AssertHolds("""{ "path": "/pics/logo.png", "alt": "Shop logo", "mime": "image/png" }""");
        Assert.Matches("Shop logo", (await Run("site media show Demo:logo.png")).Plain);
        Assert.Matches(@"Alt text of /pics/logo\.png saved", (await Run("site media set Demo:logo.png alt=\"New alt\"")).Plain);
        Assert.Matches("No change", (await Run("site media set Demo:logo.png alt=\"New alt\"")).Plain);
        Assert.Matches("alt is required for images", (await Run("site media set Demo:logo.png alt=")).Plain);
        Assert.Matches("nothing to change", (await Run("site media set Demo:logo.png")).Plain);
        Assert.Matches("used by: nothing", (await Run("site media usage Demo:logo.png")).Plain);
        // errors
        Assert.Equal(0, (await Run("site media link Demo /pics/logo.png")).ExitCode);
        Assert.Matches("(?i)does not exist|not found|missing", (await Run("site media link Demo /pics/missing.png alt=x")).Plain);
        Assert.Matches("absolute path", (await Run("site media link Demo pics/logo.png alt=x")).Plain);
        Assert.Matches("usage: site media link", (await Run("site media link Demo")).Plain);
        await H.PutFileAsync("/pics/other.png", SiteTestHost.Png);
        Assert.Matches("alt is required for images", (await Run("site media link Demo /pics/other.png")).Plain);
        Assert.Matches("file not found", (await Run("site media show Demo:/pics/none.png")).Plain);
        // in use: the logo of the site
        await Run("site sites set Demo logo=/pics/logo.png");
        Assert.Matches("site logoMediaId", (await Run("site media usage Demo:logo.png")).Plain);
        Assert.Matches("in use", (await Run("site media rm Demo:logo.png --yes")).Plain);
        await Run("site sites set Demo logo=none");
        var guard = await Run("site media rm Demo:logo.png");
        Assert.Equal(1, guard.ExitCode);
        Assert.Matches(@"Would unlink 1 file\(s\)", guard.Plain);
        Assert.Matches("Unlinked 1 file", (await Run("site media rm Demo:logo.png --yes")).Plain);
        Assert.Equal(0, (await A.Get($"/sites/{SiteId}/media")).Body!["total"]!.GetValue<int>());
    }

    [Fact]
    public async Task Media_permissions_link_needs_site_edit_and_files_read_reads_need_site_read()
    {
        await BeginProtected(new() { ["reader"] = ReaderRole, ["editor"] = [.. ReaderRole, "site:edit"], ["full"] = [.. ReaderRole, "site:edit", "files:read"] });
        await H.PutFileAsync("/pics/logo.png", SiteTestHost.Png);
        Assert.Matches("site:edit", (await Run("site media link Demo /pics/logo.png alt=x", "reader")).Plain);
        Assert.Matches("missing permission files:read", (await Run("site media link Demo /pics/logo.png alt=x", "editor")).Plain);
        Assert.Matches("Linked", (await Run("site media link Demo /pics/logo.png alt=x", "full")).Plain);
        Assert.Equal(0, (await Run("site media list Demo", "reader")).ExitCode);
        Assert.Matches("site:edit", (await Run("site media rm Demo:logo.png --yes", "reader")).Plain);
    }

    private const string Fields = """[{"name":"email","label":"Email","type":"email","required":true},{"name":"message","label":"Message","type":"textarea"}]""";

    [Fact]
    public async Task Forms_create_from_json_a_list_of_fields_and_file_list_show_set_pairs_the_round_trip_rm_validation_errors()
    {
        await Begin();
        Assert.Matches(@"Form ""Contact"" created .* with 2 field", (await Run($"site forms create Demo Contact --json {Shell(Fields)}")).Plain);
        await Put("/forms/news.json", """{ "name": "Newsletter", "fields": [{ "name": "email", "label": "Email", "type": "email" }], "submitLabel": "Join" }""");
        Assert.Matches("Form \"Newsletter\" created", (await Run("site forms create Demo --file /forms/news.json")).Plain);
        Assert.Equal(2, (await Run("site forms list Demo --json")).Json["total"]!.GetValue<int>());
        // an unknown form names the forms of the site
        Assert.Matches(@"form not found: Nope; forms of Demo: Contact \([0-9A-Z]{26}\), Newsletter \([0-9A-Z]{26}\)", (await Run("site forms show Demo:Nope")).Plain);
        Assert.Matches("Contact", (await Run("site forms list Demo")).Plain);
        var form = (await Run("site forms show Demo:Contact --json")).Json;
        form.AssertHolds("""{ "name": "Contact", "submitLabel": "Send" }""");
        Assert.Matches("email", (await Run("site forms show Demo:Contact")).Plain);
        Assert.Matches("No change", (await Run($"site forms set Demo:Contact --json {Shell(form.ToJsonString())}")).Plain);
        Assert.Matches("Form \"Contact\" saved", (await Run("site forms set Demo:Contact submit-label=Go notify=true retention-days=30 public-fields=message")).Plain);
        (await Run("site forms show Demo:Contact --json")).Json.AssertHolds("""{ "submitLabel": "Go", "notify": true, "retentionDays": 30, "publicFields": ["message"] }""");
        Assert.Matches("No change", (await Run("site forms set Demo:Contact submit-label=Go")).Plain);
        Assert.Matches("nothing to change", (await Run("site forms set Demo:Contact")).Plain);
        Assert.Matches("unknown key \"colour\"; the keys are: name, submit-label", (await Run("site forms set Demo:Contact colour=red")).Plain);
        Assert.Matches("notify must be true or false", (await Run("site forms set Demo:Contact notify=maybe")).Plain);
        Assert.Matches("whole number", (await Run("site forms set Demo:Contact retention-days=x")).Plain);
        Assert.Matches(@"fields\[0\]\.name", (await Run("site forms create Demo Broken --json '[{\"name\":\"A b\",\"label\":\"x\",\"type\":\"text\"}]'")).Plain);
        Assert.Matches(@"1 to \d+ fields", (await Run("site forms create Demo NoFields")).Plain);
        Assert.Matches("form not found", (await Run("site forms show Demo:Nothing")).Plain);
        var guard = await Run("site forms rm Demo:Newsletter");
        Assert.Equal(1, guard.ExitCode);
        Assert.Matches("Would delete the form \"Newsletter\" with its 0 submission", guard.Plain);
        Assert.Matches("Form \"Newsletter\" deleted", (await Run("site forms rm Demo:Newsletter --yes")).Plain);
    }

    [Fact]
    public async Task Form_submissions_list_show_mark_rm_export_permission_site_forms_not_found_yes()
    {
        await BeginProtected(new() { ["reader"] = ReaderRole, ["forms"] = ["commands:execute", "site:forms"] });
        await Run($"site forms create Demo Contact --json {Shell(Fields)}", "root");
        var form = (await Run("site forms show Demo:Contact --json", "root")).Json;
        foreach (var email in new[] { "a@x.io", "b@x.io" }) Assert.True((await A.PostForm(Id(form), new() { ["email"] = email, ["message"] = "Hi there" })).Status < 400);
        var list = (await Run("site forms submissions Demo:Contact --json", "root")).Json;
        Assert.Equal(2, list["total"]!.GetValue<int>());
        Assert.Single((await Run("site forms submissions Demo:Contact --json --size 1 --page 2", "root")).Json["items"]!.AsArray());
        Assert.Contains("No submissions", (await Run("site forms submissions Demo:Contact --status spam", "root")).Plain);
        Assert.Matches("status must be one of", (await Run("site forms submissions Demo:Contact --status bogus", "root")).Plain);
        var first = list["items"]![0]!;
        var second = list["items"]![1]!;
        Assert.Contains(first["data"]!["email"]!.GetValue<string>(), (await Run($"site forms submission show Demo:Contact {Id(first)}", "root")).Plain);
        Assert.Equal(Id(first), (await Run($"site forms submission show Demo:Contact {Id(first)} --json", "root")).Json["id"]!.GetValue<string>());
        Assert.Matches("submission not found", (await Run("site forms submission show Demo:Contact 00000000000000000000000000", "root")).Plain);
        Assert.Matches(@"2 submission\(s\) marked read", (await Run($"site forms submission mark read {Id(first)} {Id(second)}", "root")).Plain);
        Assert.Equal(2, (await Run("site forms submissions Demo:Contact --json --status read", "root")).Json["total"]!.GetValue<int>());
        Assert.Matches("status must be one of", (await Run($"site forms submission mark bogus {Id(first)}", "root")).Plain);
        Assert.Matches("usage: site forms submission mark", (await Run("site forms submission mark read", "root")).Plain);
        // approve and reject are mark with a status; every status of the list is one
        Assert.Matches(@"1 submission\(s\) approved", (await Run($"site forms submission approve {Id(first)}", "root")).Plain);
        Assert.Matches(@"1 submission\(s\) rejected", (await Run($"site forms submission reject {Id(second)}", "root")).Plain);
        Assert.Equal(Id(first), (await Run("site forms submissions Demo:Contact --json --status approved", "root")).Json["items"]![0]!["id"]!.GetValue<string>());
        Assert.Equal(1, (await Run("site forms submissions Demo:Contact --json --status rejected", "root")).Json["total"]!.GetValue<int>());
        Assert.Matches(@"2 submission\(s\) marked done", (await Run($"site forms submission mark done {Id(first)} {Id(second)}", "root")).Plain);
        Assert.Matches("usage: site forms submission approve", (await Run("site forms submission approve", "root")).Plain);
        Assert.Matches("Form \"Contact\" saved", (await Run("site forms set Demo:Contact moderation=false", "root")).Plain);
        (await Run("site forms show Demo:Contact --json", "root")).Json.AssertHolds("""{ "moderation": false }""");
        Assert.Matches("moderation must be true or false", (await Run("site forms set Demo:Contact moderation=maybe", "root")).Plain);
        await Run($"site forms submission mark read {Id(first)} {Id(second)}", "root");
        var csv = await Run("site forms export Demo:Contact", "root");
        Assert.Matches("^id,createdAt,status,pagePath,email,message", csv.Plain);
        Assert.Contains("a@x.io", csv.Plain);
        var guard = await Run($"site forms submission rm {Id(first)}", "root");
        Assert.Equal(1, guard.ExitCode);
        Assert.Matches(@"Would delete 1 submission", guard.Plain);
        Assert.Matches("Deleted 1 submission", (await Run($"site forms submission rm {Id(first)} --yes", "root")).Plain);
        Assert.Matches("submission not found", (await Run($"site forms submission rm {Id(first)} --yes", "root")).Plain);
        foreach (var line in new[] { "site forms submissions Demo:Contact", "site forms export Demo:Contact", $"site forms submission mark read {Id(second)}", $"site forms submission rm {Id(second)} --yes" })
            Assert.Matches("site:forms", (await Run(line, "reader")).Plain);
        Assert.Equal(0, (await Run("site forms export Demo:Contact", "forms")).ExitCode);
        Assert.Matches("site:edit", (await Run("site forms rm Demo:Contact --yes", "reader")).Plain);
    }
}

public sealed class SiteCommandsContentMemoryTests() : SiteCommandsContentTests(SiteStoreKind.Memory);

public sealed class SiteCommandsContentSqliteTests() : SiteCommandsContentTests(SiteStoreKind.Sqlite);
