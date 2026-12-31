using System.Text.Json.Nodes;
using static Qodalis.Server.Tests.SiteApi;

namespace Qodalis.Server.Tests;

/// <summary>
/// The commands that mirror the flow steps with no command in Node: <c>site maintenance</c>, <c>site pages|parts blocks set</c>, <c>site menus item add|set|rm</c> and
/// <c>site forms submission values</c>: success, usage, validation error, permission refusal. On both stores.
/// </summary>
public abstract class SiteCommandsStepsTests(SiteStoreKind kind) : SiteCommandsTestBase(kind)
{
    private static readonly Dictionary<string, string[]> Roles = new()
    {
        ["reader"] = ["commands:execute", "site:read"],
        ["editor"] = ["commands:execute", "site:read", "site:edit", "site:forms"],
        ["admin"] = ["commands:execute", "site:read", "site:edit", "site:admin"],
    };

    [Fact]
    public async Task Maintenance_puts_one_site_in_503_and_back_from_the_terminal()
    {
        await Begin();
        await A.Publish(SiteId, [Home]);
        var other = await A.Site("""{ "name": "Other", "pathPrefix": "/other" }""");
        await A.Publish(Id(other), [Id(other, "homePageId")]);
        var on = await Run("site maintenance Demo on --message \"Back at noon\"");
        Assert.Equal(0, on.ExitCode);
        Assert.Matches("in maintenance", on.Plain);
        var down = await A.SendAsync(HttpMethod.Get, "/demo");
        Assert.Equal(503, down.Status);
        Assert.Contains("Back at noon", down.Text);
        Assert.Equal(200, (await A.SendAsync(HttpMethod.Get, "/other")).Status);
        Assert.Matches("out of maintenance", (await Run("site maintenance Demo off")).Plain);
        Assert.Equal(200, (await A.SendAsync(HttpMethod.Get, "/demo")).Status);
        Assert.Matches("usage: site maintenance", (await Run("site maintenance Demo")).Plain);
        Assert.Matches("usage: site maintenance", (await Run("site maintenance Demo maybe")).Plain);
        Assert.Matches("site not found", (await Run("site maintenance nothing on")).Plain);
    }

    [Fact]
    public async Task Blocks_set_changes_a_block_of_a_page_or_a_part_and_the_menu_item_commands_add_rename_and_remove()
    {
        await Begin();
        var set = await Run($"site pages blocks set Demo:/about b1 --json {Shell("""{ "body": "Closed on Monday" }""")}");
        Assert.Equal(0, set.ExitCode);
        Assert.Matches("Block \"b1\" changed", set.Plain);
        Assert.Contains("Closed on Monday", (await A.Get($"/pages/{About}")).Body!["document"]!.ToJsonString());
        Assert.Matches("unknown_block|no block with the id nope", (await Run($"site pages blocks set Demo:/about nope --json {Shell("""{ "body": "x" }""")}")).Plain);
        Assert.Matches("usage: site pages blocks set", (await Run("site pages blocks set Demo:/about b1")).Plain);
        var part = (await A.Post($"/sites/{SiteId}/parts", new JsonObject { ["kind"] = "shared", ["name"] = "Bar", ["document"] = JsonNode.Parse(Doc(("bar", "Open"))) })).Body!;
        Assert.Equal(0, (await Run($"site parts blocks set Demo:Bar bar --json {Shell("""{ "body": "Closed" }""")}")).ExitCode);
        Assert.Contains("Closed", (await A.Get($"/parts/{Id(part)}")).Body!["document"]!.ToJsonString());
        var menu = (await A.Post($"/sites/{SiteId}/menus", new JsonObject { ["name"] = "Main", ["items"] = new JsonArray() })).Body!;
        Assert.Matches("1 item", (await Run("site menus item add Demo:Main Home --to /")).Plain);
        Assert.Matches("2 item", (await Run("site menus item add Demo:Main Docs --to https://example.com/docs")).Plain);
        Assert.Matches("item_exists|already has an item", (await Run("site menus item add Demo:Main Home --to /")).Plain);
        Assert.Matches("usage: site menus item add", (await Run("site menus item add Demo:Main Lost")).Plain);
        Assert.Equal(0, (await Run("site menus item set Demo:Main Docs --new-label Documentation")).ExitCode);
        string[] Labels(JsonNode body) => body["items"]!.AsArray().Select(i => (string)i!["label"]!).ToArray();
        Assert.Equal(["Home", "Documentation"], Labels((await A.Get($"/menus/{Id(menu)}")).Body!));
        Assert.Equal(0, (await Run("site menus item rm Demo:Main Home")).ExitCode);
        Assert.Equal(["Documentation"], Labels((await A.Get($"/menus/{Id(menu)}")).Body!));
        Assert.Matches("unknown_item|no item", (await Run("site menus item rm Demo:Main Home")).Plain);
    }

    [Fact]
    public async Task Submission_values_writes_only_the_fields_a_flow_sets()
    {
        await Begin();
        var form = await A.Post($"/sites/{SiteId}/forms", """{ "name": "Quote", "fields": [{ "name": "who", "label": "Name", "type": "text" }, { "name": "estimate", "label": "Estimate", "type": "number", "setByFlow": true }] }""");
        Assert.Equal(201, (await A.PostFormJson(Id(form.Body!), new() { ["who"] = "Ada" })).Status);
        var submission = Id((await A.Get($"/forms/{Id(form.Body!)}/submissions")).Items[0]!);
        var ok = await Run($"site forms submission values {submission} --json {Shell("""{ "estimate": 290 }""")}");
        Assert.Matches("Values saved", ok.Plain);
        Assert.Equal("290", (await A.Get($"/forms/{Id(form.Body!)}/submissions")).Items[0]!["data"]!["estimate"]!.ToString());
        Assert.Matches("not_flow_field|lets a flow", (await Run($"site forms submission values {submission} --json {Shell("""{ "who": "Mallory" }""")}")).Plain);
        Assert.Matches("usage: site forms submission values", (await Run($"site forms submission values {submission}")).Plain);
    }

    [Fact]
    public async Task The_step_commands_need_the_permission_of_the_action()
    {
        await BeginProtected(Roles);
        Assert.Matches("site:admin", (await Run("site maintenance Demo on", "editor")).Plain);
        Assert.Matches("in maintenance", (await Run("site maintenance Demo on", "admin")).Plain);
        Assert.Matches("site:edit", (await Run($"site pages blocks set Demo:/about b1 --json {Shell("""{ "body": "x" }""")}", "reader")).Plain);
        Assert.Matches("site:edit", (await Run("site menus item add Demo:Main Home --to /", "reader")).Plain);
        Assert.Matches("site:forms", (await Run($"site forms submission values 01H --json {Shell("""{ "a": 1 }""")}", "reader")).Plain);
    }
}

public sealed class SiteCommandsStepsMemoryTests() : SiteCommandsStepsTests(SiteStoreKind.Memory);

public sealed class SiteCommandsStepsSqliteTests() : SiteCommandsStepsTests(SiteStoreKind.Sqlite);
