using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Abstractions.Site;
using Qodalis.Server.Plugin.Site;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

/// <summary>
/// <see cref="SiteData"/> on its own: the cache with one fetch at a time (rule 12c), what a site may use worked out once (12d), a drop during a fetch (12e), item lookups kept like
/// rows (12g), the failure log once a minute (12j), coercion, the caps, and the data sets' query (origin, no caller, row cap) with the types SQL drivers hand back.
/// </summary>
public sealed class SiteDataCacheTests
{
    private sealed class Explorer : IQdDataExplorerService
    {
        public List<QdDataExplorerRequest> Requests { get; } = [];
        public DataExplorerResult Result { get; set; } = new() { Source = "db", Success = true, Columns = ["a"], Rows = [], RowCount = 0 };

        public IReadOnlyList<QdDataExplorerSource> Sources() => [new() { Name = "db", Language = DataExplorerLanguage.Sql }];

        public Task<DataExplorerSchemaResult> SchemaAsync(string name, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<DataExplorerResult> ExecuteAsync(QdDataExplorerRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(Result);
        }

        public bool CanQuery(DataExplorerCaller caller, string source) => true;
    }

    private readonly ManualTimeProvider _time = new();
    private readonly InMemorySiteStore _store = new();
    private readonly WarningLog _log = new();
    private readonly List<ISiteDataSource> _sources = [];
    private readonly Explorer _explorer = new();
    private int _maxRows = 1000;
    private int _cacheSeconds = 30;
    private bool _withExplorer;

    private static SiteRecord Site(params string[] collections) => new() { Id = "S1", Name = "S", DataCollections = collections };

    private SiteData Data() => new(new SiteDataOptions
    {
        Store = _store, Sources = () => _sources, Explorer = () => _withExplorer ? _explorer : null, MaxRows = () => _maxRows, CacheSeconds = () => _cacheSeconds, Time = _time, Logger = _log,
    });

    private static SiteRow Raw(params (string, object?)[] values)
    {
        var row = new SiteRow();
        foreach (var (k, v) in values) row[k] = v;
        return row;
    }

    // ---------------------------------------------------------------- rows and the cache

    [Fact]
    public async Task Fetches_once_for_concurrent_requests_and_keeps_the_rows_for_the_cache_seconds()
    {
        var gate = new TaskCompletionSource();
        var source = new FakeSiteSource { Rows = [FakeSiteSource.Row("a")], Gate = gate.Task };
        _sources.Add(source);
        var data = Data();
        var site = Site("fake/items");
        var requests = Enumerable.Range(0, 8).Select(_ => data.RowsAsync(site, "fake/items")).ToList();
        await Task.Delay(50);
        gate.SetResult();
        var results = await Task.WhenAll(requests);
        Assert.Equal(1, source.RowsCalls);
        Assert.All(results, r => Assert.Single(r.Rows));
        // inside the window the rows are the kept ones, after it they are fetched again
        await data.RowsAsync(site, "fake/items");
        Assert.Equal(1, source.RowsCalls);
        _time.Advance(TimeSpan.FromSeconds(29));
        await data.RowsAsync(site, "fake/items");
        Assert.Equal(1, source.RowsCalls);
        _time.Advance(TimeSpan.FromSeconds(2));
        await data.RowsAsync(site, "fake/items");
        Assert.Equal(2, source.RowsCalls);
    }

    [Fact]
    public async Task Keeps_nothing_with_zero_cache_seconds()
    {
        _cacheSeconds = 0;
        var source = new FakeSiteSource { Rows = [FakeSiteSource.Row("a")] };
        _sources.Add(source);
        var data = Data();
        await data.RowsAsync(Site("fake/items"), "fake/items");
        await data.RowsAsync(Site("fake/items"), "fake/items");
        Assert.Equal(2, source.RowsCalls);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(30);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < until, "the fetch did not start");
            await Task.Delay(5);
        }
    }

    [Fact]
    public async Task A_drop_while_rows_are_fetched_is_not_lost_the_old_fetch_stores_nothing_and_later_requests_do_not_join_it()
    {
        var gate = new TaskCompletionSource();
        var source = new FakeSiteSource { Rows = [FakeSiteSource.Row("old")], Gate = gate.Task };
        _sources.Add(source);
        var data = Data();
        var site = Site("fake/items");
        var first = data.RowsAsync(site, "fake/items");
        // the fetch runs on the thread pool and the source reads its rows when it starts: wait for that, not for a time (a loaded machine starts it late)
        await WaitUntil(() => source.RowsCalls == 1);
        // the rows change, the source says so, and a new request comes before the first fetch ends
        source.Rows = [FakeSiteSource.Row("new")];
        data.Invalidate("fake", "items");
        var second = data.RowsAsync(site, "fake/items");
        await WaitUntil(() => source.RowsCalls == 2);
        gate.SetResult();
        Assert.Equal("old", (string)(await first).Rows[0]["slug"]!);
        Assert.Equal("new", (string)(await second).Rows[0]["slug"]!);
        Assert.Equal(2, source.RowsCalls);
        // what the first fetch brought was not stored over the newer rows
        Assert.Equal("new", (string)(await data.RowsAsync(site, "fake/items")).Rows[0]["slug"]!);
        Assert.Equal(2, source.RowsCalls);
    }

    [Fact]
    public async Task Invalidates_one_collection_one_source_or_everything()
    {
        var a = new FakeSiteSource("aaa") { Rows = [FakeSiteSource.Row("a")] };
        var b = new FakeSiteSource("bbb") { Rows = [FakeSiteSource.Row("b")] };
        _sources.AddRange([a, b]);
        var data = Data();
        var site = Site("aaa/items", "bbb/items");
        async Task Read()
        {
            await data.RowsAsync(site, "aaa/items");
            await data.RowsAsync(site, "bbb/items");
        }
        await Read();
        data.Invalidate("aaa", "other");
        await Read();
        Assert.Equal((1, 1), (a.RowsCalls, b.RowsCalls));
        data.Invalidate("aaa", "items");
        await Read();
        Assert.Equal((2, 1), (a.RowsCalls, b.RowsCalls));
        data.Invalidate("bbb");
        await Read();
        Assert.Equal((2, 2), (a.RowsCalls, b.RowsCalls));
        data.Invalidate();
        await Read();
        Assert.Equal((3, 3), (a.RowsCalls, b.RowsCalls));
    }

    [Fact]
    public async Task Asks_the_source_for_at_most_the_row_cap_and_hands_out_no_more()
    {
        _maxRows = 3;
        var source = new FakeSiteSource { Rows = Enumerable.Range(0, 10).Select(i => FakeSiteSource.Row($"r{i}")).ToList() };
        _sources.Add(source);
        var data = Data();
        var (rows, _) = await data.RowsAsync(Site("fake/items"), "fake/items");
        Assert.Equal(3, rows.Count);
        Assert.Equal(3, source.LastLimit);
        Assert.Equal(2, (await data.RowsAsync(Site("fake/items"), "fake/items", 2)).Rows.Count);
    }

    [Fact]
    public async Task A_failing_source_is_unavailable_and_logged_once_a_minute_per_collection()
    {
        var source = new FakeSiteSource { RowsFailure = new InvalidOperationException("down"), Rows = [] };
        _sources.Add(source);
        var data = Data();
        var site = Site("fake/items");
        for (var i = 0; i < 4; i++)
        {
            await Assert.ThrowsAsync<SiteSourceUnavailableException>(() => data.RowsAsync(site, "fake/items"));
            data.Invalidate();
        }
        Assert.Equal(1, _log.Warnings.Count(w => w.Contains("fake/items")));
        Assert.Contains(_log.Warnings, w => w.StartsWith("site: the collection fake/items is unavailable: "));
        _time.Advance(TimeSpan.FromSeconds(61));
        await Assert.ThrowsAsync<SiteSourceUnavailableException>(() => data.RowsAsync(site, "fake/items"));
        Assert.Equal(2, _log.Warnings.Count(w => w.Contains("fake/items")));
    }

    [Fact]
    public async Task A_source_that_cannot_list_its_collections_offers_none_and_the_rest_still_work()
    {
        var broken = new FakeSiteSource("broken") { Failure = new InvalidOperationException("no") };
        var fine = new FakeSiteSource("fine") { Rows = [FakeSiteSource.Row("a")] };
        _sources.AddRange([broken, fine]);
        var data = Data();
        var site = Site("broken/items", "fine/items");
        Assert.Equal(["fine/items"], (await data.AllowedAsync(site)).Keys);
        await Assert.ThrowsAsync<SiteSourceUnavailableException>(() => data.RowsAsync(site, "broken/items"));
        Assert.Single((await data.RowsAsync(site, "fine/items")).Rows);
        Assert.Contains(_log.Warnings, w => w.Contains("broken"));
    }

    [Fact]
    public async Task A_collection_the_site_does_not_allow_or_that_does_not_exist_is_unavailable()
    {
        _sources.Add(new FakeSiteSource { Rows = [FakeSiteSource.Row("a")] });
        var data = Data();
        await Assert.ThrowsAsync<SiteSourceUnavailableException>(() => data.RowsAsync(Site(), "fake/items"));
        await Assert.ThrowsAsync<SiteSourceUnavailableException>(() => data.RowsAsync(Site("fake/nothing"), "fake/nothing"));
    }

    // ---------------------------------------------------------------- what a site may use (12d)

    [Fact]
    public async Task What_a_site_may_use_is_worked_out_once_and_again_after_a_drop_a_new_list_or_expiry()
    {
        var source = new FakeSiteSource { Rows = [FakeSiteSource.Row("a")] };
        _sources.Add(source);
        var data = Data();
        var site = Site("fake/items");
        var first = await data.AllowedAsync(site);
        Assert.Equal(["fake/items"], first.Keys);
        await data.AllowedAsync(site);
        await data.RowsAsync(site, "fake/items");
        await data.RowAsync(site, "fake/items", "a");
        Assert.Equal(1, source.CollectionCalls);
        // another list is another answer, without waiting
        Assert.Empty(await data.AllowedAsync(Site()));
        // a drop and the end of the window ask the source again
        data.Invalidate();
        await data.AllowedAsync(site);
        Assert.Equal(2, source.CollectionCalls);
        _time.Advance(TimeSpan.FromSeconds(31));
        await data.AllowedAsync(site);
        Assert.Equal(3, source.CollectionCalls);
    }

    [Fact]
    public async Task The_list_of_a_site_is_part_of_the_kept_answer_and_data_sets_need_the_explorer()
    {
        await _store.SaveDatasetAsync(new DatasetRecord { Id = "ds", Name = "Sales", Source = "db", Query = "SELECT a FROM t", KeyField = "a", Fields = [new("a", "A", SiteFieldType.Text)], CreatedAt = "t", UpdatedAt = "t" }, true);
        var data = Data();
        Assert.Empty(await data.AllowedAsync(Site("datasets/ds")));
        _withExplorer = true;
        Assert.Equal(["datasets/ds"], (await data.AllowedAsync(Site("datasets/ds"))).Keys);
        _withExplorer = false;
        Assert.Empty(await data.AllowedAsync(Site("datasets/ds")));
    }

    [Fact]
    public async Task External_sources_cannot_use_the_built_in_ids_or_bad_ids_and_their_collections_are_cleaned()
    {
        var many = Enumerable.Range(0, 70).Select(i => new SiteCollectionField($"f{i}", $"F{i}", SiteFieldType.Text)).Append(new SiteCollectionField("1bad", "x", SiteFieldType.Text)).ToList();
        var good = new FakeSiteSource("good") { Offered = [new("items", "Items", "missing", many), new("Bad_Id", "x", null, []), new("two", "Two", "f1", [new("f1", "F1", SiteFieldType.Number)])] };
        _sources.AddRange([new FakeSiteSource("datasets"), new FakeSiteSource("forms"), new FakeSiteSource("Bad Id"), good]);
        var data = Data();
        var offered = await data.OfferedAsync("S1");
        Assert.Equal(["good/items", "good/two"], offered.Select(c => c.Id).Order());
        var items = offered.First(c => c.Id == "good/items");
        Assert.Equal(64, items.Fields.Count);
        Assert.DoesNotContain(items.Fields, f => f.Name == "1bad");
        Assert.Null(items.KeyField);
        Assert.Equal("f1", offered.First(c => c.Id == "good/two").KeyField);
        Assert.Equal(["good/items", "good/two"], (await data.BundleCollectionsAsync(Site("good/two", "good/items"))).Select(p => p.Key));
    }

    // ---------------------------------------------------------------- one row (12g)

    [Fact]
    public async Task A_row_comes_from_the_get_of_the_source_and_is_kept_like_rows_a_miss_too()
    {
        var source = new FakeLookupSource { Rows = [FakeSiteSource.Row("a", "Alpha")] };
        _sources.Add(source);
        var data = Data();
        var site = Site("fake/items");
        Assert.Equal("Alpha", (await data.RowAsync(site, "fake/items", "a"))!["title"]);
        Assert.Equal("Alpha", (await data.RowAsync(site, "fake/items", "a"))!["title"]);
        Assert.Null(await data.RowAsync(site, "fake/items", "zzz"));
        Assert.Null(await data.RowAsync(site, "fake/items", "zzz"));
        Assert.Equal(2, source.GetCalls);
        Assert.Equal(0, source.RowsCalls);
        // a drop of the collection ends the kept row; of another collection it does not
        data.Invalidate("fake", "other");
        await data.RowAsync(site, "fake/items", "a");
        Assert.Equal(2, source.GetCalls);
        data.Invalidate("fake", "items");
        await data.RowAsync(site, "fake/items", "a");
        Assert.Equal(3, source.GetCalls);
        _time.Advance(TimeSpan.FromSeconds(31));
        await data.RowAsync(site, "fake/items", "a");
        Assert.Equal(4, source.GetCalls);
    }

    [Fact]
    public async Task Without_a_get_the_row_is_found_by_the_key_field_in_the_rows()
    {
        var source = new FakeSiteSource { Rows = [FakeSiteSource.Row("a", "Alpha"), FakeSiteSource.Row("b", "Beta")] };
        _sources.Add(source);
        var data = Data();
        Assert.Equal("Beta", (await data.RowAsync(Site("fake/items"), "fake/items", "b"))!["title"]);
        Assert.Null(await data.RowAsync(Site("fake/items"), "fake/items", "c"));
        Assert.Equal(1, source.RowsCalls);
    }

    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("has space")]
    [InlineData("a/b")]
    [InlineData("")]
    public async Task A_key_that_is_not_a_site_key_is_no_row_and_reaches_no_source(string key)
    {
        var source = new FakeLookupSource { Rows = [FakeSiteSource.Row("a")] };
        _sources.Add(source);
        Assert.Null(await Data().RowAsync(Site("fake/items"), "fake/items", key));
        Assert.Equal(0, source.GetCalls);
    }

    [Fact]
    public async Task Keeps_at_most_2000_looked_up_rows_the_oldest_out_first()
    {
        var source = new FakeLookupSource { Rows = [FakeSiteSource.Row("first")] };
        _sources.Add(source);
        var data = Data();
        var site = Site("fake/items");
        await data.RowAsync(site, "fake/items", "first");
        for (var i = 0; i < SiteData.MaxItems; i++) await data.RowAsync(site, "fake/items", $"k{i}");
        Assert.Equal(SiteData.MaxItems + 1, source.GetCalls);
        // the newest are kept, the oldest was dropped
        await data.RowAsync(site, "fake/items", $"k{SiteData.MaxItems - 1}");
        Assert.Equal(SiteData.MaxItems + 1, source.GetCalls);
        await data.RowAsync(site, "fake/items", "first");
        Assert.Equal(SiteData.MaxItems + 2, source.GetCalls);
    }

    // ---------------------------------------------------------------- coercion

    [Fact]
    public void Coerces_a_value_to_its_field_type_or_to_null()
    {
        Assert.Equal("a", SiteData.CoerceValue("a\0", SiteFieldType.Text));
        Assert.Null(SiteData.CoerceValue(5, SiteFieldType.Text));
        Assert.Null(SiteData.CoerceValue(true, SiteFieldType.LongText));
        Assert.Equal(5d, SiteData.CoerceValue(5, SiteFieldType.Number));
        Assert.Equal(1.5d, SiteData.CoerceValue(1.5m, SiteFieldType.Number));
        Assert.Null(SiteData.CoerceValue("5", SiteFieldType.Number));
        Assert.Null(SiteData.CoerceValue(double.NaN, SiteFieldType.Number));
        Assert.Null(SiteData.CoerceValue(double.PositiveInfinity, SiteFieldType.Number));
        Assert.Equal(true, SiteData.CoerceValue(true, SiteFieldType.Boolean));
        Assert.Null(SiteData.CoerceValue(1, SiteFieldType.Boolean));
        Assert.Equal(["a", "b"], (IEnumerable<string>)SiteData.CoerceValue(new List<string> { "a", "b\0" }, SiteFieldType.List)!);
        Assert.Null(SiteData.CoerceValue(new List<object?> { "a", 1 }, SiteFieldType.List));
        Assert.Null(SiteData.CoerceValue("a,b", SiteFieldType.List));
        Assert.Null(SiteData.CoerceValue(null, SiteFieldType.Text));
        Assert.Equal("https://x", SiteData.CoerceValue("https://x", SiteFieldType.Url));
    }

    [Fact]
    public async Task Hands_out_only_the_declared_fields_each_coerced()
    {
        var source = new FakeSiteSource
        {
            Rows = [Raw(("slug", "a"), ("title", 5), ("n", "6"), ("ok", "yes"), ("tags", new List<string> { "x" }), ("secret", "no"))],
        };
        _sources.Add(source);
        var (rows, _) = await Data().RowsAsync(Site("fake/items"), "fake/items");
        Assert.Equal(new[] { "n", "ok", "slug", "tags", "title" }, rows[0].Keys.Order(StringComparer.Ordinal));
        Assert.Equal((null, null, null), (rows[0]["title"], rows[0]["n"], rows[0]["ok"]));
        Assert.Equal("a", rows[0]["slug"]);
    }

    // ---------------------------------------------------------------- data sets (12h, 13h)

    private async Task<SiteData> WithDataset(params (string Name, SiteFieldType Type)[] fields)
    {
        _withExplorer = true;
        await _store.SaveDatasetAsync(new DatasetRecord
        {
            Id = "ds", Name = "Sales", Source = "db", Query = "SELECT * FROM t", KeyField = fields[0].Name, Fields = fields.Select(f => new DatasetField(f.Name, f.Name, f.Type)).ToList(),
            CreatedAt = "t", UpdatedAt = "t",
        }, true);
        return Data();
    }

    [Fact]
    public async Task A_data_set_runs_its_query_as_the_site_with_no_caller_and_the_row_cap()
    {
        _maxRows = 7;
        var data = await WithDataset(("a", SiteFieldType.Text));
        _explorer.Result = new DataExplorerResult { Source = "db", Success = true, Columns = ["a"], Rows = [new object?[] { "x" }], RowCount = 1 };
        var (rows, _) = await data.RowsAsync(Site("datasets/ds"), "datasets/ds");
        Assert.Equal("x", rows[0]["a"]);
        var request = Assert.Single(_explorer.Requests);
        Assert.Equal(("db", "SELECT * FROM t", "site", 7), (request.Source, request.Query, request.Origin, request.MaxRows));
        Assert.Null(request.Caller);
    }

    [Fact]
    public async Task A_data_set_reads_the_types_a_driver_hands_back()
    {
        var data = await WithDataset(("id", SiteFieldType.Text), ("amount", SiteFieldType.Number), ("flag", SiteFieldType.Boolean), ("text", SiteFieldType.Text), ("when", SiteFieldType.Date),
            ("tags", SiteFieldType.List), ("note", SiteFieldType.Text), ("big", SiteFieldType.Number));
        var moment = new DateTime(2026, 12, 30, 10, 0, 0, DateTimeKind.Utc);
        _explorer.Result = new DataExplorerResult {
            Source = "db", Success = true, Columns = ["id", "amount", "flag", "text", "when", "tags", "note", "big", "extra"],
            Rows = [new object?[] { 42L, "12.50", 1L, 7, moment, "a, b ,c", DBNull.Value, long.MaxValue / 1_000_000, "dropped" }],
            RowCount = 1,
        };
        var (rows, _) = await data.RowsAsync(Site("datasets/ds"), "datasets/ds");
        var row = rows[0];
        Assert.Equal("42", row["id"]);
        Assert.Equal(12.5, row["amount"]);
        Assert.Equal(true, row["flag"]);
        Assert.Equal("7", row["text"]);
        Assert.Equal("2026-12-30T10:00:00.000Z", row["when"]);
        Assert.Equal(["a", "b", "c"], (IEnumerable<string>)row["tags"]!);
        Assert.Null(row["note"]);
        Assert.IsType<double>(row["big"]);
        Assert.False(row.ContainsKey("extra"));
    }

    [Fact]
    public async Task A_data_set_reads_rows_given_as_objects_and_boolean_words_and_a_refused_query_is_unavailable()
    {
        var data = await WithDataset(("a", SiteFieldType.Text), ("flag", SiteFieldType.Boolean));
        _explorer.Result = new DataExplorerResult {
            Source = "db", Success = true, Columns = ["a", "flag"], Rows = [new Dictionary<string, object?> { ["a"] = "x", ["flag"] = "false" }, new Dictionary<string, object?> { ["a"] = "y", ["flag"] = "TRUE" }], RowCount = 2,
        };
        var (rows, _) = await data.RowsAsync(Site("datasets/ds"), "datasets/ds");
        Assert.Equal([false, true], rows.Select(r => r["flag"]));
        _explorer.Result = new DataExplorerResult { Source = "db", Success = false, Error = "denied", ErrorCode = "forbidden" };
        data.Invalidate();
        await Assert.ThrowsAsync<SiteSourceUnavailableException>(() => data.RowsAsync(Site("datasets/ds"), "datasets/ds"));
    }

    [Fact]
    public async Task The_row_of_a_data_set_is_found_by_its_key_field()
    {
        var data = await WithDataset(("a", SiteFieldType.Text), ("b", SiteFieldType.Number));
        _explorer.Result = new DataExplorerResult { Source = "db", Success = true, Columns = ["a", "b"], Rows = [new object?[] { "x", 1L }, new object?[] { "y", 2L }], RowCount = 2 };
        Assert.Equal(2d, (await data.RowAsync(Site("datasets/ds"), "datasets/ds", "y"))!["b"]);
        Assert.Null(await data.RowAsync(Site("datasets/ds"), "datasets/ds", "nope"));
    }

    [Fact]
    public async Task Tests_a_query_for_the_first_rows_as_json_safe_values()
    {
        _withExplorer = true;
        var moment = new DateTime(2026, 12, 30, 10, 0, 0, DateTimeKind.Utc);
        _explorer.Result = new DataExplorerResult { Source = "db", Success = true, Columns = ["a", "d", "n"], Rows = Enumerable.Range(0, 30).Select(i => (object)new object?[] { $"r{i}", moment, DBNull.Value }).ToList(), RowCount = 30 };
        var (columns, rows) = await Data().TestQueryAsync("db", "SELECT 1", 20);
        Assert.Equal(["a", "d", "n"], columns);
        Assert.Equal(20, rows.Count);
        Assert.Equal("2026-12-30T10:00:00.000Z", rows[0]["d"]);
        Assert.Null(rows[0]["n"]);
        var request = Assert.Single(_explorer.Requests);
        Assert.Equal(("site", 20), (request.Origin, request.MaxRows));
        Assert.Null(request.Caller);
    }

    // ---------------------------------------------------------------- forms (13g, 13h)

    private static FormRecord Form(string id, IReadOnlyList<string> publicFields) => new()
    {
        Id = id, SiteId = "S1", Name = "Contact", PublicFields = publicFields,
        Fields = JsonNode.Parse("""
            [
              { "name": "name", "label": "Name", "type": "text" }, { "name": "email", "label": "Email", "type": "email" }, { "name": "msg", "label": "Message", "type": "textarea" },
              { "name": "site", "label": "Site", "type": "url" }, { "name": "qty", "label": "Qty", "type": "number" }, { "name": "day", "label": "Day", "type": "date" },
              { "name": "ok", "label": "Ok", "type": "checkbox" }, { "name": "id", "label": "Id", "type": "text" }, { "name": "createdAt", "label": "At", "type": "text" }
            ]
            """)!.AsArray(),
    };

    [Fact]
    public void A_form_collection_is_its_public_fields_then_id_the_key_and_created_at_a_stored_reserved_name_is_ignored()
    {
        var c = SiteData.FormCollection(Form("01ABC", ["name", "id", "msg", "createdAt", "gone", "email", "site", "qty", "day", "ok"]))!;
        Assert.Equal(("forms/01abc", "forms", "01abc", "id"), (c.Id, c.Source, c.Collection, c.KeyField));
        Assert.Equal(
            [("name", SiteFieldType.Text), ("msg", SiteFieldType.LongText), ("email", SiteFieldType.Text), ("site", SiteFieldType.Url), ("qty", SiteFieldType.Number), ("day", SiteFieldType.Date),
             ("ok", SiteFieldType.Boolean), ("id", SiteFieldType.Text), ("createdAt", SiteFieldType.Date)],
            c.Fields.Select(f => (f.Name, f.Type)));
        Assert.Null(SiteData.FormCollection(Form("F", [])));
        Assert.Null(SiteData.FormCollection(Form("F", ["id", "createdAt"])));
    }

    [Fact]
    public async Task A_form_collection_serves_approved_submissions_only_and_an_item_page_only_those_of_its_own_form()
    {
        await _store.SaveFormAsync(Form("F1", ["name"]), true);
        await _store.SaveFormAsync(Form("F2", ["name"]), true);
        async Task Submission(string id, string form, string status) => await _store.SaveSubmissionAsync(new SubmissionRecord
        {
            Id = id, FormId = form, SiteId = "S1", CreatedAt = $"2026-12-30T10:00:0{id[^1]}.000Z", Status = status, Data = new JsonObject { ["name"] = $"name-{id}", ["email"] = "private@example.com" },
        });
        await Submission("S-a1", "F1", "approved");
        await Submission("S-n1", "F1", "new");
        await Submission("S-r1", "F1", "read");
        await Submission("S-s1", "F1", "spam");
        await Submission("S-b1", "F2", "approved");
        var data = Data();
        var site = Site();
        var (rows, collection) = await data.RowsAsync(site, "forms/f1");
        Assert.Equal(["id", "name", "createdAt"], collection.Fields.Select(f => f.Name).OrderBy(n => Array.IndexOf(["id", "name", "createdAt"], n)));
        Assert.Equal(["S-a1"], rows.Select(r => (string)r["id"]!));
        Assert.DoesNotContain("email", rows[0].Keys);
        Assert.Equal("name-S-a1", (await data.RowAsync(site, "forms/f1", "S-a1"))!["name"]);
        foreach (var id in new[] { "S-n1", "S-r1", "S-s1", "S-b1", "S-unknown" }) Assert.Null(await data.RowAsync(site, "forms/f1", id));
    }

    [Fact]
    public async Task A_forms_collection_is_always_allowed_for_its_site_and_not_for_another()
    {
        await _store.SaveFormAsync(Form("F1", ["name"]), true);
        var data = Data();
        Assert.Contains("forms/f1", (await data.AllowedAsync(Site())).Keys);
        Assert.DoesNotContain("forms/f1", (await data.AllowedAsync(new SiteRecord { Id = "OTHER" })).Keys);
    }
}
