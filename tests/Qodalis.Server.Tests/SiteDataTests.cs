using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Site;
using Qodalis.Server.Plugin.Site;
using static Qodalis.Server.Tests.SiteApi;

namespace Qodalis.Server.Tests;

/// <summary>
/// Dynamic data through the site plugin on both stores (rules 12a to 12k and 13f to 13h of the Node plugin): data sets (id, one statement, the source rights), the collections
/// and sample rows routes, the allow-list of a site, page kinds, public form fields, approved submissions, and the events that drop the kept rows.
/// </summary>
public abstract class SiteDataTests(SiteStoreKind kind) : SiteTestBase(kind)
{
    private SiteTestExplorer _explorer = null!;
    private FakeLookupSource _source = null!;

    private async Task StartData(bool explorer = true, Action<SiteOptions>? options = null)
    {
        _explorer = new SiteTestExplorer();
        _source = new FakeLookupSource { Rows = [FakeSiteSource.Row("a", "Alpha", 1), FakeSiteSource.Row("b", "Beta", 2)] };
        await Start(options, SiteDataHost.With(explorer ? _explorer : null, _source));
    }

    private const string AllowAll = "dev;site:read,site:admin,site:edit,site:forms,data:query,secret:read";

    private static string Dataset(string id = "sales", string name = "Sales", string source = "db", string query = "SELECT a, b FROM t;", string keyField = "\"a\"") => $$"""
        { "id": "{{id}}", "name": "{{name}}", "source": "{{source}}", "query": "{{query}}", "keyField": {{keyField}},
          "fields": [{ "name": "a", "type": "text" }, { "name": "b", "label": "Bee", "type": "number" }] }
        """;

    private async Task<Res> Allow(string path, object body, HttpMethod? method = null, string? user = null) =>
        await A.SendAsync(method ?? HttpMethod.Post, SiteTestHost.Admin + path, body, user ?? AllowAll);

    // ---------------------------------------------------------------- data sets

    [Fact]
    public async Task Creates_reads_lists_changes_and_deletes_a_data_set_with_audit_and_a_data_changed_event()
    {
        await StartData();
        var changed = new List<IReadOnlyDictionary<string, object?>>();
        using var _ = H.Host.Services.GetRequiredService<IQdEventBus>().Subscribe(SiteDataConstants.DataChangedEvent, (e, _) =>
        {
            lock (changed) changed.Add(e.Data);
            return Task.CompletedTask;
        });
        var created = await A.Post("/datasets", JsonNode.Parse(Dataset())!);
        Assert.Equal(201, created.Status);
        created.Body.AssertHolds("""{ "id": "sales", "name": "Sales", "source": "db", "query": "SELECT a, b FROM t", "keyField": "a", "collection": "datasets/sales" }""");
        Assert.Equal(["a", "Bee"], created["fields"].AsArray().Select(f => f!["label"]!.GetValue<string>()));
        Assert.Equal("number", created["fields"][1]!["type"]!.GetValue<string>());
        Assert.Equal(created["createdAt"].GetValue<string>(), created["updatedAt"].GetValue<string>());

        await A.Post("/datasets", JsonNode.Parse(Dataset("aaa", "Alpha"))!);
        await A.Post("/datasets", JsonNode.Parse(Dataset("bbb", "Alpha"))!);
        var list = await A.Get("/datasets?size=2");
        Assert.Equal(3, list["total"].GetValue<int>());
        Assert.Equal(["aaa", "bbb"], list.Items.Select(i => i!["id"]!.GetValue<string>()));
        Assert.Equal("sales", (await A.Get("/datasets?size=2&page=2")).Items[0]!["id"]!.GetValue<string>());
        Assert.Equal("Sales", (await A.Get("/datasets/sales"))["name"].GetValue<string>());

        H.Time.Advance(TimeSpan.FromSeconds(5));
        var updated = await A.Put("/datasets/sales", new { name = "Sales 2", query = "  SELECT a FROM t; ", keyField = (string?)null });
        Assert.Equal(200, updated.Status);
        updated.Body.AssertHolds("""{ "name": "Sales 2", "query": "SELECT a FROM t", "keyField": null, "source": "db" }""");
        Assert.Equal(created["createdAt"].GetValue<string>(), updated["createdAt"].GetValue<string>());
        Assert.NotEqual(created["updatedAt"].GetValue<string>(), updated["updatedAt"].GetValue<string>());
        Assert.Equal(2, updated["fields"].AsArray().Count);

        Assert.Equal(204, (await A.Delete("/datasets/sales")).Status);
        Assert.Equal(404, (await A.Get("/datasets/sales")).Status);
        Assert.Equal(404, (await A.Delete("/datasets/sales")).Status);

        var audit = await H.AuditEventsAsync();
        Assert.Contains("site.dataset.create", audit);
        Assert.Contains("site.dataset.update", audit);
        Assert.Contains("site.dataset.delete", audit);
        await Task.Delay(100);
        lock (changed) Assert.Contains(changed, d => (string?)d["source"] == "datasets" && (string?)d["collection"] == "sales");
    }

    public static IEnumerable<object[]> BadDatasets() =>
    [
        ["{ \"id\": \"Sales\" }", 400, null!, "id"],
        ["{ \"id\": \"-sales\" }", 400, null!, "id"],
        ["{ \"id\": \"has_underscore\" }", 400, null!, "id"],
        ["{ \"id\": \"aaaaaaaaaabbbbbbbbbbccccccccccdddd\" }", 400, null!, "id"],
        ["{ \"name\": \"x\" }", 400, null!, "id"],
        ["{ \"id\": \"x\", \"name\": \"x\" }", 400, null!, "source"],
        ["{ \"id\": \"x\", \"name\": \"x\", \"source\": \"nope\", \"query\": \"SELECT 1\" }", 400, "unknown_source", "source"],
        ["{ \"id\": \"x\", \"name\": \"x\", \"source\": \"db\", \"query\": \"SELECT 1; SELECT 2\", \"fields\": [{ \"name\": \"a\", \"type\": \"text\" }] }", 400, null!, "query"],
        ["{ \"id\": \"x\", \"name\": \"x\", \"source\": \"db\", \"query\": \"SELECT ';' AS a\", \"fields\": [{ \"name\": \"a\", \"type\": \"text\" }] }", 400, null!, "query"],
        ["{ \"id\": \"x\", \"name\": \"x\", \"source\": \"db\", \"query\": \" ; \", \"fields\": [{ \"name\": \"a\", \"type\": \"text\" }] }", 400, null!, "query"],
        ["{ \"id\": \"x\", \"name\": \"x\", \"source\": \"db\", \"query\": \"SELECT 1\" }", 400, null!, "fields"],
        ["{ \"id\": \"x\", \"name\": \"x\", \"source\": \"db\", \"query\": \"SELECT 1\", \"fields\": [] }", 400, null!, "fields"],
        ["{ \"id\": \"x\", \"name\": \"x\", \"source\": \"db\", \"query\": \"SELECT 1\", \"fields\": [1] }", 400, null!, "fields[0]"],
        ["{ \"id\": \"x\", \"name\": \"x\", \"source\": \"db\", \"query\": \"SELECT 1\", \"fields\": [{ \"name\": \"1a\", \"type\": \"text\" }] }", 400, null!, "fields[0].name"],
        ["{ \"id\": \"x\", \"name\": \"x\", \"source\": \"db\", \"query\": \"SELECT 1\", \"fields\": [{ \"name\": \"a\", \"type\": \"text\" }, { \"name\": \"a\", \"type\": \"text\" }] }", 400, null!, "fields[1].name"],
        ["{ \"id\": \"x\", \"name\": \"x\", \"source\": \"db\", \"query\": \"SELECT 1\", \"fields\": [{ \"name\": \"a\", \"type\": \"blob\" }] }", 400, null!, "fields[0].type"],
        ["{ \"id\": \"x\", \"name\": \"x\", \"source\": \"db\", \"query\": \"SELECT 1\", \"keyField\": \"zzz\", \"fields\": [{ \"name\": \"a\", \"type\": \"text\" }] }", 400, null!, "keyField"],
        ["{ \"id\": \"x\", \"name\": \"x\", \"source\": \"db\", \"query\": \"SELECT 1\", \"keyField\": 5, \"fields\": [{ \"name\": \"a\", \"type\": \"text\" }] }", 400, null!, "keyField"],
    ];

    [Theory]
    [MemberData(nameof(BadDatasets))]
    public async Task Refuses_a_bad_data_set(string body, int status, string? code, string field)
    {
        await StartData();
        var res = await A.Post("/datasets", JsonNode.Parse(body)!);
        Assert.Equal((status, code ?? "invalid", field), res.Error);
    }

    [Fact]
    public async Task The_id_is_one_to_32_characters_and_taken_once_a_conflict_names_the_id()
    {
        await StartData();
        Assert.Equal(201, (await A.Post("/datasets", JsonNode.Parse(Dataset("a0123456789012345678901234567890"))!)).Status);
        Assert.Equal(201, (await A.Post("/datasets", JsonNode.Parse(Dataset("0-9"))!)).Status);
        Assert.Equal((409, "conflict", "id"), (await A.Post("/datasets", JsonNode.Parse(Dataset("0-9"))!)).Error);
        Assert.Equal(404, (await A.Get("/datasets/Nope")).Status);
        Assert.Equal(404, (await A.Put("/datasets/nope", new { name = "x" })).Status);
    }

    [Fact]
    public async Task An_update_keeps_what_it_does_not_mention_and_checks_what_it_does()
    {
        await StartData();
        await A.Post("/datasets", JsonNode.Parse(Dataset())!);
        Assert.Equal((400, "invalid", "keyField"), (await A.Put("/datasets/sales", new { keyField = "zzz" })).Error);
        Assert.Equal((400, "unknown_source", "source"), (await A.Put("/datasets/sales", new { source = "gone" })).Error);
        Assert.Equal((400, "invalid", "query"), (await A.Put("/datasets/sales", new { query = "SELECT 1; DROP TABLE t" })).Error);
        Assert.Equal(400, (await A.Put("/datasets/sales", new { fields = Array.Empty<object>() })).Status);
        var res = await A.Put("/datasets/sales", new { fields = new[] { new { name = "z", type = "text" } }, keyField = "z" });
        Assert.Equal(200, res.Status);
        res.Body.AssertHolds("""{ "name": "Sales", "keyField": "z", "fields": [{ "name": "z" }] }""");
    }

    [Fact]
    public async Task Data_sets_need_the_data_explorer_409_no_data_explorer_on_every_route()
    {
        await StartData(explorer: false);
        foreach (var (method, path) in new[] { (HttpMethod.Get, "/datasets"), (HttpMethod.Post, "/datasets"), (HttpMethod.Post, "/datasets/test"), (HttpMethod.Get, "/datasets/x"), (HttpMethod.Put, "/datasets/x"), (HttpMethod.Delete, "/datasets/x") })
        {
            var res = await A.SendAsync(method, SiteTestHost.Admin + path, method == HttpMethod.Get || method == HttpMethod.Delete ? null : new { id = "x" });
            Assert.Equal((path, 409, "no_data_explorer"), (path, res.Status, res.Code));
        }
    }

    // ---------------------------------------------------------------- the source rights (12a)

    [Fact]
    public async Task Creating_changing_and_testing_a_data_set_need_the_right_to_query_its_source_403_source_forbidden()
    {
        await StartData();
        // an administrator of the sites without the right to run queries
        const string noQuery = "dev;site:read,site:admin";
        foreach (var (res, what) in new[]
        {
            (await Allow("/datasets", JsonNode.Parse(Dataset())!, user: noQuery), "create"),
            (await Allow("/datasets/test", new { source = "db", query = "SELECT 1" }, user: noQuery), "test"),
        })
            Assert.Equal((what, 403, "source_forbidden", "source"), (what, res.Status, res.Code, res.Field));
        Assert.Equal(201, (await Allow("/datasets", JsonNode.Parse(Dataset())!)).Status);
        // a source with a permission of its own
        var secret = JsonNode.Parse(Dataset("sec", source: "secret"))!;
        Assert.Equal((403, "source_forbidden"), ((await Allow("/datasets", secret, user: "dev;site:read,site:admin,data:query")).Status, (await Allow("/datasets", secret, user: "dev;site:read,site:admin,data:query")).Code));
        Assert.Equal(201, (await Allow("/datasets", secret)).Status);
        // a change of the source or a plain change by someone who may not query the source is refused too
        var update = await Allow("/datasets/sales", new { name = "x" }, HttpMethod.Put, noQuery);
        Assert.Equal((403, "source_forbidden"), (update.Status, update.Code));
        // and nothing was changed or run
        Assert.Equal("Sales", (await A.Get("/datasets/sales"))["name"].GetValue<string>());
        Assert.Empty(_explorer.Executions);
    }

    [Fact]
    public async Task A_server_without_sign_in_may_use_every_source_and_the_check_runs_before_the_save()
    {
        await StartData();
        Assert.Equal(201, (await A.Post("/datasets", JsonNode.Parse(Dataset("sec", source: "secret"))!)).Status);
        Assert.Equal(1, (await A.Get("/datasets")).Items.Count);
    }

    [Fact]
    public async Task Data_sets_are_for_site_admin()
    {
        await StartData();
        const string editor = "dev;site:read,site:edit,site:forms,data:query";
        foreach (var (method, path) in new[] { (HttpMethod.Get, "/datasets"), (HttpMethod.Post, "/datasets"), (HttpMethod.Post, "/datasets/test"), (HttpMethod.Get, "/datasets/x"), (HttpMethod.Put, "/datasets/x"), (HttpMethod.Delete, "/datasets/x") })
        {
            var res = await A.SendAsync(method, SiteTestHost.Admin + path, method == HttpMethod.Get || method == HttpMethod.Delete ? null : new { id = "x" }, editor);
            Assert.Equal((path, 403), (path, res.Status));
        }
    }

    // ---------------------------------------------------------------- the test of a query

    [Fact]
    public async Task Tests_a_query_the_columns_and_the_first_20_rows_json_safe_run_as_the_site_with_no_caller()
    {
        await StartData();
        _explorer.Respond = _ => new DataExplorerResult
        {
            Source = "db", Success = true, Columns = ["a", "d", "n", "x"],
            Rows = Enumerable.Range(0, 30).Select(i => (object)new object?[] { $"r{i}", new DateTime(2026, 12, 30, 10, 0, 0, DateTimeKind.Utc), i, DBNull.Value }).ToList(), RowCount = 30,
        };
        var res = await Allow("/datasets/test", new { source = "db", query = "SELECT a, d, n, x FROM t;" });
        Assert.Equal(200, res.Status);
        Assert.Equal(["a", "d", "n", "x"], res["columns"].AsArray().Select(c => c!.GetValue<string>()));
        Assert.Equal(20, res["rows"].AsArray().Count);
        res["rows"][0].AssertHolds("""{ "a": "r0", "d": "2026-12-30T10:00:00.000Z", "n": 0, "x": null }""");
        var run = Assert.Single(_explorer.Executions);
        Assert.Equal(("db", "SELECT a, d, n, x FROM t", 20), run);
    }

    [Fact]
    public async Task The_test_of_a_query_runs_as_the_person_so_the_explorers_rate_limit_and_audit_apply_to_them()
    {
        _explorer = new SiteTestExplorer();
        _source = new FakeLookupSource { Rows = [FakeSiteSource.Row("a", "Alpha", 1)] };
        await Start(null, SiteDataHost.With(_explorer, 1, _source));
        var first = await Allow("/datasets/test", new { source = "db", query = "SELECT 1" });
        Assert.Equal(200, first.Status);
        var second = await Allow("/datasets/test", new { source = "db", query = "SELECT 2" });
        Assert.Equal(400, second.Status);
        Assert.Single(_explorer.Executions);
    }

    [Fact]
    public async Task A_query_that_fails_is_400_query_failed_and_a_query_with_two_statements_never_runs()
    {
        await StartData();
        _explorer.Respond = _ => new DataExplorerResult { Source = "db", Success = false, Error = "no such table", ErrorCode = "failed" };
        var failed = await A.Post("/datasets/test", new { source = "db", query = "SELECT * FROM nope" });
        Assert.Equal((400, "query_failed", "query"), failed.Error);
        Assert.Contains("no such table", failed["message"]?.GetValue<string>() ?? failed["error"]?.GetValue<string>() ?? failed.Text);
        var two = await A.Post("/datasets/test", new { source = "db", query = "SELECT 1; SELECT 2" });
        Assert.Equal((400, "invalid", "query"), two.Error);
        Assert.Equal((400, "invalid", "query"), (await A.Post("/datasets/test", new { source = "db", query = "  ;  " })).Error);
        Assert.Equal((400, "invalid", "source"), (await A.Post("/datasets/test", new { query = "SELECT 1" })).Error);
        Assert.Single(_explorer.Executions);
    }

    // ---------------------------------------------------------------- collections and rows

    private async Task<(string SiteId, string Dataset)> SiteWithDataset()
    {
        var site = await A.Site();
        await A.Post("/datasets", JsonNode.Parse(Dataset())!);
        return (Id(site), "datasets/sales");
    }

    [Fact]
    public async Task Lists_what_the_server_offers_a_site_sorted_by_id_with_whether_the_site_may_use_it()
    {
        await StartData();
        var (siteId, _) = await SiteWithDataset();
        var form = await A.Form(siteId, """{ "publicFields": ["a"] }""");
        var res = await A.Get($"/sites/{siteId}/data/collections");
        Assert.Equal(200, res.Status);
        Assert.Equal(["datasets/sales", "fake/items", $"forms/{Id(form).ToLowerInvariant()}"], res.Items.Select(i => i!["id"]!.GetValue<string>()));
        var byId = res.Items.ToDictionary(i => i!["id"]!.GetValue<string>(), i => i!);
        byId["fake/items"].AssertHolds("""{ "source": "fake", "collection": "items", "label": "Items", "keyField": "slug", "allowed": false }""");
        Assert.Equal(["title", "slug", "n", "ok", "tags"], byId["fake/items"]["fields"]!.AsArray().Select(f => f!["name"]!.GetValue<string>()));
        Assert.Equal("list", byId["fake/items"]["fields"]![4]!["type"]!.GetValue<string>());
        // a form of the site is always allowed
        Assert.True(byId[$"forms/{Id(form).ToLowerInvariant()}"]["allowed"]!.GetValue<bool>());
        Assert.False(byId["datasets/sales"]["allowed"]!.GetValue<bool>());
        var put = await A.Put($"/sites/{siteId}", new { dataCollections = new[] { "fake/items", "datasets/sales" } });
        Assert.Equal(200, put.Status);
        var after = (await A.Get($"/sites/{siteId}/data/collections")).Items.ToDictionary(i => i!["id"]!.GetValue<string>(), i => i!["allowed"]!.GetValue<bool>());
        Assert.Equal(new Dictionary<string, bool> { ["datasets/sales"] = true, [$"forms/{Id(form).ToLowerInvariant()}"] = true, ["fake/items"] = true }, after);
        // paged
        var paged = await A.Get($"/sites/{siteId}/data/collections?size=1&page=2");
        Assert.Equal((3, 1), (paged["total"].GetValue<int>(), paged.Items.Count));
    }

    [Fact]
    public async Task Without_the_data_explorer_no_data_set_is_offered_or_allowed()
    {
        await StartData(explorer: false);
        var site = await A.Site();
        Assert.Equal(["fake/items"], (await A.Get($"/sites/{Id(site)}/data/collections")).Items.Select(i => i!["id"]!.GetValue<string>()));
    }

    [Fact]
    public async Task The_allow_list_is_an_admin_field_a_list_of_collections_without_repeats()
    {
        await StartData();
        var site = await A.Site();
        Assert.Equal(new JsonArray(), site["dataCollections"]!.AsArray());
        var id = Id(site);
        var ok = await A.Put($"/sites/{id}", new { dataCollections = new[] { "fake/items", "fake/items", "content/articles" } });
        Assert.Equal(200, ok.Status);
        Assert.Equal(["fake/items", "content/articles"], ok["dataCollections"].AsArray().Select(c => c!.GetValue<string>()));
        Assert.Equal(["fake/items", "content/articles"], (await A.Get($"/sites/{id}"))["dataCollections"].AsArray().Select(c => c!.GetValue<string>()));
        foreach (var bad in new object[] { "fake/items", new[] { "Fake/items" }, new[] { "fake" }, new[] { "fake/" }, new[] { "fake/-items" }, new object[] { 5 }, Enumerable.Range(0, 101).Select(i => $"s/c{i}").ToArray(), new[] { new string('a', 33) + "/x" } })
            Assert.Equal((400, "invalid", "dataCollections"), (await A.Put($"/sites/{id}", new { dataCollections = bad })).Error);
        Assert.Equal(200, (await A.Put($"/sites/{id}", new { dataCollections = Enumerable.Range(0, 100).Select(i => $"s/c{i}").ToArray() })).Status);
        Assert.Equal(100, (await A.Get($"/sites/{id}"))["dataCollections"].AsArray().Count);
    }

    [Fact]
    public async Task Sample_rows_of_an_allowed_collection_with_only_the_declared_fields_and_a_limit()
    {
        await StartData();
        _source.Rows = Enumerable.Range(0, 60).Select(i => FakeSiteSource.Row($"r{i}", n: i)).ToList();
        _source.Rows[0]["secret"] = "never";
        var site = await A.Site();
        var id = Id(site);
        await A.Put($"/sites/{id}", new { dataCollections = new[] { "fake/items" } });
        var res = await A.Post($"/sites/{id}/data/rows", new { collection = "fake/items" });
        Assert.Equal(200, res.Status);
        res.Body.AssertHolds("""{ "collection": "fake/items", "keyField": "slug" }""");
        Assert.Equal(20, res["rows"].AsArray().Count);
        res["rows"][0].AssertHolds("""{ "slug": "r0", "title": "r0", "n": 0, "ok": true, "tags": ["a"] }""");
        Assert.Equal(["n", "ok", "slug", "tags", "title"], res["rows"][0]!.SortedKeys());
        Assert.Equal(5, (await A.Post($"/sites/{id}/data/rows", new { collection = "fake/items", limit = 5 }))["rows"].AsArray().Count);
        Assert.Equal(50, (await A.Post($"/sites/{id}/data/rows", new { collection = "fake/items", limit = 50 }))["rows"].AsArray().Count);
        foreach (var limit in new object[] { 0, 51, 1.5, "5" })
            Assert.Equal((400, "invalid", "limit"), (await A.Post($"/sites/{id}/data/rows", new { collection = "fake/items", limit })).Error);
        Assert.Equal((400, "invalid", "collection"), (await A.Post($"/sites/{id}/data/rows", new { })).Error);
    }

    [Fact]
    public async Task Sample_rows_of_a_collection_the_site_may_not_use_are_400_and_of_one_that_fails_503()
    {
        await StartData();
        var site = await A.Site();
        var id = Id(site);
        Assert.Equal((400, "collection_not_allowed", "collection"), (await A.Post($"/sites/{id}/data/rows", new { collection = "fake/items" })).Error);
        Assert.Equal((400, "collection_not_allowed", "collection"), (await A.Post($"/sites/{id}/data/rows", new { collection = "nope/nothing" })).Error);
        await A.Put($"/sites/{id}", new { dataCollections = new[] { "fake/items" } });
        _source.RowsFailure = new InvalidOperationException("down");
        Assert.Equal((503, "source_unavailable", "collection"), (await A.Post($"/sites/{id}/data/rows", new { collection = "fake/items" })).Error);
        Assert.Equal(404, (await A.Post("/sites/nope/data/rows", new { collection = "fake/items" })).Status);
        Assert.Equal(404, (await A.Get("/sites/nope/data/collections")).Status);
    }

    [Fact]
    public async Task A_data_set_runs_for_the_site_with_origin_site_no_caller_and_the_data_max_rows_cap()
    {
        await StartData(options: o => o.DataMaxRows = 7);
        var (siteId, collection) = await SiteWithDataset();
        await A.Put($"/sites/{siteId}", new { dataCollections = new[] { collection } });
        _explorer.Respond = _ => new DataExplorerResult { Source = "db", Success = true, Columns = ["a", "b"], Rows = [new object?[] { "x", 1L }], RowCount = 1 };
        var res = await A.Post($"/sites/{siteId}/data/rows", new { collection });
        Assert.Equal(200, res.Status);
        res["rows"][0].AssertHolds("""{ "a": "x", "b": 1 }""");
        Assert.Equal(("db", "SELECT a, b FROM t", 7), Assert.Single(_explorer.Executions));
        Assert.Equal(7, H.Service.DataMaxRows);
    }

    [Fact]
    public async Task The_cache_settings_are_clamped()
    {
        await StartData(options: o => { o.DataMaxRows = 99999; o.DataCacheSeconds = -5; });
        Assert.Equal((5000, 0), (H.Service.DataMaxRows, H.Service.DataCacheSeconds));
    }

    [Fact]
    public async Task Collections_and_rows_need_site_read()
    {
        await StartData();
        var site = await A.Site();
        var id = Id(site);
        Assert.Equal(403, (await A.SendAsync(HttpMethod.Get, $"{SiteTestHost.Admin}/sites/{id}/data/collections", null, "dev;site:edit")).Status);
        Assert.Equal(403, (await A.SendAsync(HttpMethod.Post, $"{SiteTestHost.Admin}/sites/{id}/data/rows", new { collection = "x/y" }, "dev;site:edit")).Status);
        Assert.Equal(200, (await A.SendAsync(HttpMethod.Get, $"{SiteTestHost.Admin}/sites/{id}/data/collections", null, "dev;site:read")).Status);
    }

    // ---------------------------------------------------------------- the events that drop the rows

    [Fact]
    public async Task A_data_changed_event_drops_the_kept_rows_of_its_source_and_of_everything_when_it_names_none()
    {
        await StartData();
        var site = await A.Site();
        var id = Id(site);
        await A.Put($"/sites/{id}", new { dataCollections = new[] { "fake/items" } });
        var siteRecord = await H.Service.Store.GetSiteAsync(id);
        var bus = H.Host.Services.GetRequiredService<IQdEventBus>();
        async Task Read() => await H.Service.Data.RowsAsync(siteRecord!, "fake/items");
        await Read();
        await Read();
        Assert.Equal(1, _source.RowsCalls);
        await bus.PublishAsync(SiteDataConstants.DataChangedEvent, new Dictionary<string, object?> { ["source"] = "other", ["collection"] = "x" });
        await Task.Delay(100);
        await Read();
        Assert.Equal(1, _source.RowsCalls);
        await bus.PublishAsync(SiteDataConstants.DataChangedEvent, new Dictionary<string, object?> { ["source"] = "fake", ["collection"] = "items" });
        await Task.Delay(100);
        await Read();
        Assert.Equal(2, _source.RowsCalls);
        await bus.PublishAsync(SiteDataConstants.DataChangedEvent, new Dictionary<string, object?>());
        await Task.Delay(100);
        await Read();
        Assert.Equal(3, _source.RowsCalls);
    }

    [Fact]
    public async Task The_site_plugin_declares_the_data_changed_event_internal_and_without_triggers()
    {
        await StartData();
        var entry = H.Host.Services.GetRequiredService<IQdEventCatalog>().Find(SiteDataConstants.DataChangedEvent)!;
        Assert.Equal("\"internal\"", entry.Audience.ToJson().ToJsonString());
        Assert.False(entry.Triggers);
        Assert.True(entry.Publishable);
        Assert.Equal(["source", "collection"], entry.Schema!["properties"]!.AsObject().Select(f => f.Key));
    }

    // ---------------------------------------------------------------- site:changed (13f)

    [Theory]
    [InlineData("site.page.update", "page", "update")]
    [InlineData("site.publish", "site", "publish")]
    [InlineData("site.dataset.create", "dataset", "create")]
    [InlineData("site.submission.approve", "submission", "approve")]
    [InlineData("site.a.b.c", "a", "b.c")]
    [InlineData("site", "site", "site")]
    [InlineData("other.page.update", "site", "other.page.update")]
    [InlineData("", "site", "")]
    public void The_change_of_an_audit_name(string evt, string kind, string action) => Assert.Equal((kind, action), SiteChanges.ChangeOf(evt));

    [Fact]
    public async Task The_changed_event_carries_kind_action_and_a_site_id_that_is_always_a_string()
    {
        await StartData();
        var seen = new List<IReadOnlyDictionary<string, object?>>();
        using var _ = H.Host.Services.GetRequiredService<IQdEventBus>().Subscribe(SiteConstants.ChangedEvent, (e, _) =>
        {
            lock (seen) seen.Add(e.Data);
            return Task.CompletedTask;
        });
        var site = await A.Site();
        var siteId = Id(site);
        await A.Post("/datasets", JsonNode.Parse(Dataset())!);
        await Task.Delay(150);
        lock (seen)
        {
            Assert.Contains(seen, d => ((string?)d["kind"], (string?)d["action"], (string?)d["siteId"]) == ("site", "create", siteId));
            // a change that names no site is still a string
            Assert.Contains(seen, d => ((string?)d["kind"], (string?)d["action"], (string?)d["siteId"]) == ("dataset", "create", ""));
            Assert.All(seen, d => Assert.IsType<string>(d["siteId"]));
        }
    }
}

public sealed class SiteDataMemoryTests() : SiteDataTests(SiteStoreKind.Memory);

public sealed class SiteDataSqliteTests() : SiteDataTests(SiteStoreKind.Sqlite);
