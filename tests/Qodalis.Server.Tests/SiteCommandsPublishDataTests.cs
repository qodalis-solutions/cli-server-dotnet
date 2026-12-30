using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Flows;
using static Qodalis.Server.Tests.SiteApi;

namespace Qodalis.Server.Tests;

/// <summary>
/// <c>site publish</c>, <c>site versions ...</c>, <c>site redirects ...</c>, <c>site export</c>, <c>site flows ...</c> and <c>site data ...</c>: success, validation error, permission refusal, not found, <c>--yes</c> (port of the Node
/// <c>site-commands-publish-data.test.ts</c>; this server never renders, so the versions are made by the client upload and <c>publish</c> says where to publish).
/// </summary>
public abstract class SiteCommandsPublishDataTests(SiteStoreKind kind) : SiteCommandsTestBase(kind)
{
    [Fact]
    public async Task Publish_says_where_to_publish_versions_show_activate_rm_export_by_site_and_number()
    {
        await Begin();
        // publish: the site and the usage are checked, then this server says where to publish
        var publish = await Run("site publish Demo --pages Demo:/about --note First");
        Assert.Equal(1, publish.ExitCode);
        Assert.Matches("publish from the Console or with `site-engine publish`", publish.Plain);
        Assert.Matches("usage: site publish <site>", (await Run("site publish")).Plain);
        Assert.Matches("site not found", (await Run("site publish nothing")).Plain);
        // versions are made by the client (the build is uploaded): three of them, the last one is live
        await A.Publish(SiteId, [Home, About], note: "First");
        await A.Publish(SiteId, note: "Second");
        await A.Publish(SiteId, unpublish: [About], note: "Third");
        var versions = (await Run("site versions list Demo --json --size 2")).Json;
        Assert.Equal((2, 3), (versions["items"]!.AsArray().Count, versions["total"]!.GetValue<int>()));
        Assert.Matches("Number: 1", (await Run("site versions show Demo:1")).Plain);
        (await Run("site versions show Demo:2 --json")).Json.AssertHolds("""{ "number": 2, "note": "Second" }""");
        Assert.Matches("version not found: 9 of Demo", (await Run("site versions show Demo:9")).Plain);
        Assert.Matches("version not found", (await Run("site versions show nope")).Plain);
        var guardActivate = await Run("site versions activate Demo:1");
        Assert.Equal(1, guardActivate.ExitCode);
        Assert.Matches("Would make version 1 the live one", guardActivate.Plain);
        Assert.Matches("Version 1 is live", (await Run("site versions activate Demo:1 --yes")).Plain);
        Assert.Matches("active version cannot be deleted", (await Run("site versions rm Demo:1 --yes")).Plain);
        Assert.Matches("Would delete version 2", (await Run("site versions rm Demo:2")).Plain);
        Assert.Matches("Version 2 deleted", (await Run("site versions rm Demo:2 --yes")).Plain);
        var v1 = (await Run("site versions show Demo:1 --json")).Json;
        Assert.Equal($"{SiteTestHost.Admin}/versions/{Id(v1)}/export", (await Run("site versions export Demo:1")).Plain.Trim());
        Assert.Equal($"{SiteTestHost.Admin}/versions/{Id(v1)}/export", (await Run("site export Demo")).Plain.Trim());
        // the bare group is the list
        Assert.Matches("live", (await Run("site versions Demo")).Plain);
    }

    [Fact]
    public async Task Publish_and_export_permissions_name_site_publish_and_site_admin()
    {
        await BeginProtected(new() { ["reader"] = ReaderRole, ["publisher"] = [.. ReaderRole, "site:publish"] });
        await A.Publish(SiteId, [Home], user: Bearer("root"));
        foreach (var (line, permission) in new[] { ("site publish Demo", "site:publish"), ("site versions activate Demo:1 --yes", "site:publish"), ("site versions rm Demo:1 --yes", "site:admin"), ("site export Demo", "site:admin"), ("site versions export Demo:1", "site:admin"), ("site redirects add Demo /a /b", "site:publish") })
            Assert.Matches(permission, (await Run(line, "reader")).Plain);
        Assert.Equal(0, (await Run("site versions list Demo", "reader")).ExitCode);
        Assert.Matches("publish from the Console", (await Run("site publish Demo", "publisher")).Plain);
        Assert.Equal(0, (await Run("site redirects add Demo /a /b", "publisher")).ExitCode);
    }

    [Fact]
    public async Task Redirects_add_list_paged_rm_needs_yes_validation_errors()
    {
        await Begin();
        Assert.Contains("No redirects", (await Run("site redirects list Demo")).Plain);
        Assert.Matches("Redirect /old -> /about added", (await Run("site redirects add Demo /old /about")).Plain);
        Assert.Equal(0, (await Run("site redirects add Demo /older https://example.com/x")).ExitCode);
        var list = (await Run("site redirects list Demo --json --size 1")).Json;
        Assert.Equal((1, 2), (list["items"]!.AsArray().Count, list["total"]!.GetValue<int>()));
        Assert.Matches("(?i)redirect from this path already|exists", (await Run("site redirects add Demo /old /again")).Plain);
        Assert.Matches("fromPath must be a path", (await Run("site redirects add Demo old /x")).Plain);
        Assert.Matches("usage: site redirects add", (await Run("site redirects add Demo /x")).Plain);
        var id = Id(list["items"]![0]!);
        var guard = await Run($"site redirects rm {id}");
        Assert.Equal(1, guard.ExitCode);
        Assert.Matches("Would delete the redirect", guard.Plain);
        Assert.Matches("Redirect deleted", (await Run($"site redirects rm {id} --yes")).Plain);
        Assert.Matches("redirect not found", (await Run($"site redirects rm {id} --yes")).Plain);
        Assert.Matches("has no live version", (await Run("site export Demo")).Plain);
    }

    [Fact]
    public async Task Flows_list_the_flows_scoped_to_a_site_and_say_so_when_the_flows_plugin_is_not_loaded()
    {
        await Begin();
        var none = await Run("site flows list Demo");
        Assert.Equal(1, none.ExitCode);
        Assert.Matches("flows plugin is not loaded", none.Plain);
    }

    [Fact]
    public async Task Flows_list_with_the_flows_plugin_scoped_flows_json_site_not_found_permission_flows_read()
    {
        await BeginProtected(new() { ["nobody"] = ReaderRole }, c => c.AddFlows(f => f.WorkerIntervalMs = 20));
        Assert.Contains("No flows for this site", (await Run("site flows list Demo", "root")).Plain);
        var flows = H.Host.Services.GetRequiredService<FlowsService>();
        var definition = new JsonObject
        {
            ["schema"] = 1, ["permissions"] = new JsonArray(), ["scope"] = new JsonObject { ["plugin"] = "site", ["id"] = SiteId },
            ["nodes"] = new JsonArray(new JsonObject { ["id"] = "trigger", ["type"] = "trigger.manual", ["config"] = new JsonObject() }, new JsonObject { ["id"] = "done", ["type"] = "control.end", ["config"] = new JsonObject() }),
            ["edges"] = new JsonArray(new JsonObject { ["id"] = "e0", ["from"] = "trigger", ["to"] = "done", ["port"] = "out" }),
        };
        await flows.CreateAsync(FlowsService.SystemCaller, new FlowCreateRequest { Name = "site-flow", Definition = definition });
        (await Run("site flows list Demo --json", "root")).Json.AssertHolds("""{ "total": 1, "items": [{ "name": "site-flow" }] }""");
        Assert.Matches("site-flow", (await Run("site flows list Demo", "root")).Plain);
        Assert.Matches("site not found", (await Run("site flows list nothing", "root")).Plain);
        var refused = await Run("site flows list Demo", "nobody");
        Assert.Equal(1, refused.ExitCode);
        Assert.Matches("flows:read", refused.Plain);
    }

    private const string Fields = """[{"name":"a","type":"text"},{"name":"b","label":"B","type":"number"}]""";

    [Fact]
    public async Task Data_collections_and_rows_of_a_site()
    {
        var source = new FakeSiteSource { Rows = [FakeSiteSource.Row("one"), FakeSiteSource.Row("two")] };
        await Begin(SiteDataHost.With(new SiteTestExplorer(), source));
        Assert.Matches("fake/items", (await Run("site data collections Demo")).Plain);
        Assert.True((await Run("site data collections Demo --json --size 1")).Json["total"]!.GetValue<int>() >= 1);
        await A.Put($"/sites/{SiteId}", new { dataCollections = new[] { "fake/items" } });
        Assert.Matches("one", (await Run("site data rows Demo fake/items")).Plain);
        Assert.Single((await Run("site data rows Demo fake/items --limit 1 --json")).Json["rows"]!.AsArray());
        Assert.Equal(1, (await Run("site data rows Demo content/none")).ExitCode);
        Assert.Matches("usage: site data rows", (await Run("site data rows Demo")).Plain);
        Assert.Matches("usage: site data collections", (await Run("site data collections")).Plain);
        // the bare group lists the collections
        Assert.Matches("fake/items", (await Run("site data Demo")).Plain);
    }

    [Fact]
    public async Task Data_sets_create_list_show_set_the_round_trip_test_rm_errors()
    {
        await Begin(SiteDataHost.With(new SiteTestExplorer(), new FakeSiteSource()));
        Assert.Contains("No data sets", (await Run("site data sets")).Plain);
        var made = await Run($"site data sets create people name=People source=db query=\"select a, b from people\" key=a --json {Shell(Fields)}");
        Assert.Matches("Data set \"People\" created: collection datasets/people", made.Plain);
        Assert.Equal(1, (await Run("site data sets list --json")).Json["total"]!.GetValue<int>());
        Assert.Matches("people", (await Run("site data sets list")).Plain);
        var shown = (await Run("site data sets show people --json")).Plain;
        JsonNode.Parse(shown)!.AssertHolds("""{ "id": "people", "source": "db", "keyField": "a" }""");
        Assert.Matches("select a, b from people", (await Run("site data sets show people")).Plain);
        Assert.Matches("No change", (await Run($"site data sets set people --json {Shell(shown)}")).Plain);
        Assert.Matches("Data set \"Humans\" saved", (await Run("site data sets set people name=Humans")).Plain);
        Assert.Matches("No change", (await Run("site data sets set people name=Humans")).Plain);
        Assert.Matches("nothing to change", (await Run("site data sets set people")).Plain);
        Assert.Matches("unknown key \"colour\"; the keys are: name, source, query, key", (await Run("site data sets set people colour=red")).Plain);
        Assert.Matches("no source nope", (await Run("site data sets set people source=nope")).Plain);
        Assert.Matches("one statement", (await Run("site data sets set people query=\"a; b\"")).Plain);
        Assert.Matches("id must be", (await Run("site data sets create Bad_Id name=x source=db query=\"select 1\"")).Plain);
        Assert.Matches("fields must be a list", (await Run("site data sets create people name=x source=db query=\"select 1\"")).Plain);
        Assert.Matches("data set not found", (await Run("site data sets show nope")).Plain);
        Assert.Matches("x", (await Run("site data sets test source=db query=\"select a from people\"")).Plain);
        Assert.Matches("query is required", (await Run("site data sets test source=db")).Plain);
        var guard = await Run("site data sets rm people");
        Assert.Equal(1, guard.ExitCode);
        Assert.Matches("Would delete the data set \"Humans\"", guard.Plain);
        Assert.Matches("Data set \"Humans\" deleted", (await Run("site data sets rm people --yes")).Plain);
        Assert.Matches("data set not found", (await Run("site data sets rm people --yes")).Plain);
    }

    [Fact]
    public async Task Data_sets_need_the_data_explorer_409_and_site_admin()
    {
        await BeginProtected(new() { ["reader"] = ReaderRole }, SiteDataHost.With(null, new FakeSiteSource()));
        var res = await Run("site data sets list", "root");
        Assert.Equal(1, res.ExitCode);
        Assert.Matches("data explorer is not loaded", res.Plain);
        Assert.Matches("site:admin", (await Run("site data sets list", "reader")).Plain);
    }
}

public sealed class SiteCommandsPublishDataMemoryTests() : SiteCommandsPublishDataTests(SiteStoreKind.Memory);

public sealed class SiteCommandsPublishDataSqliteTests() : SiteCommandsPublishDataTests(SiteStoreKind.Sqlite);
