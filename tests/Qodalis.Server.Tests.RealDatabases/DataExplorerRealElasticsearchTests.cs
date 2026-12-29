using System.Net;
using System.Text;
using System.Text.Json;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Plugin.DataExplorer.Elasticsearch;

namespace Qodalis.Server.Tests.RealDatabases;

/// <summary>
/// The data explorer against a real Elasticsearch, through the routes (port of Node's <c>data-explorer-real-elasticsearch.test.ts</c>). Runs
/// only when <c>DX_IT_ELASTICSEARCH</c> holds the node URL (for example <c>http://127.0.0.1:19200</c>, no security); uses the sample index
/// <c>products</c> (a text <c>name</c> with a <c>name.keyword</c>, a keyword <c>category</c>, a float <c>price</c>, <c>contact.email</c>, a date
/// <c>added</c>) and <c>logs-2026</c>. Everything it creates is named <c>it_...</c> and is deleted at the end.
/// </summary>
[Collection("DataExplorerRealDatabases")]
public sealed class DataExplorerRealElasticsearchTests : IAsyncLifetime
{
    private const string Var = "DX_IT_ELASTICSEARCH";
    private static readonly string[] Indices = ["it_items", "it_big", "it_slow", "it_values", "it_created"];
    private RealExplorer? _s;
    private HttpClient? _es;

    private RealExplorer S => _s!;

    private static string Node() => Environment.GetEnvironmentVariable(Var)!;

    /// <summary>One request to the cluster as the test's own client.</summary>
    private async Task<JsonElement> Es(string method, string path, string? body = null, string contentType = "application/json")
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (body != null) request.Content = new StringContent(body, Encoding.UTF8, contentType);
        using var response = await _es!.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True((int)response.StatusCode < 500, text);
        return text.Length > 0 && !text.StartsWith("<") ? JsonSerializer.Deserialize<JsonElement>(text) : default;
    }

    private async Task<bool> Exists(string index)
    {
        using var response = await _es!.SendAsync(new HttpRequestMessage(HttpMethod.Head, index));
        return response.StatusCode == HttpStatusCode.OK;
    }

    private async Task<int> Count(string index)
    {
        await Es("POST", $"{index}/_refresh");
        return (await Es("GET", $"{index}/_count")).GetProperty("count").GetInt32();
    }

    /// <summary>Search tasks the cluster is running on the slow index.</summary>
    private async Task<int> SlowTasks()
    {
        var res = await Es("GET", "_tasks?actions=*search*&detailed=true");
        if (!res.TryGetProperty("nodes", out var nodes)) return 0;
        return nodes.EnumerateObject().SelectMany(n => n.Value.GetProperty("tasks").EnumerateObject())
            .Count(t => (t.Value.TryGetProperty("description", out var d) ? d.GetString() ?? string.Empty : string.Empty).Contains("it_slow") && !t.Value.TryGetProperty("parent_task_id", out _));
    }

    private static string Bulk(string index, IEnumerable<(string? Id, string Doc)> docs) =>
        string.Concat(docs.Select(d => $"{{\"index\":{{\"_index\":\"{index}\"{(d.Id != null ? $",\"_id\":\"{d.Id}\"" : string.Empty)}}}}}\n{d.Doc}\n"));

    public async Task InitializeAsync()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(Var))) return;
        _es = new HttpClient { BaseAddress = new Uri(Node().TrimEnd('/') + "/"), Timeout = TimeSpan.FromMinutes(2) };
        foreach (var index in Indices) await Es("DELETE", $"{index}?ignore_unavailable=true");
        await Es("PUT", "it_items", "{\"mappings\":{\"properties\":{\"label\":{\"type\":\"keyword\"},\"qty\":{\"type\":\"integer\"}}}}");
        await Es("POST", "_bulk?refresh=true", Bulk("it_items", Enumerable.Range(1, 5).Select(n => ((string?)$"i{n}", $"{{\"label\":\"row {n}\",\"qty\":{n}}}"))), "application/x-ndjson");
        await Es("PUT", "it_big", "{\"mappings\":{\"properties\":{\"n\":{\"type\":\"integer\"},\"label\":{\"type\":\"keyword\"}}}}");
        for (var start = 0; start < 3500; start += 1000)
            await Es("POST", "_bulk", Bulk("it_big", Enumerable.Range(start + 1, 1000).Where(n => n <= 3500).Select(n => ((string?)n.ToString(), $"{{\"n\":{n},\"label\":\"big {n}\"}}"))), "application/x-ndjson");
        await Es("PUT", "it_slow", "{\"settings\":{\"number_of_shards\":1},\"mappings\":{\"properties\":{\"n\":{\"type\":\"integer\"}}}}");
        for (var start = 0; start < 20000; start += 5000)
            await Es("POST", "_bulk", Bulk("it_slow", Enumerable.Range(start, 5000).Select(n => ((string?)null, $"{{\"n\":{n}}}"))), "application/x-ndjson");
        await Es("POST", "it_slow/_refresh");
        await Es("PUT", "it_values", "{\"mappings\":{\"properties\":{\"big\":{\"type\":\"long\"},\"price\":{\"type\":\"scaled_float\",\"scaling_factor\":100},\"when\":{\"type\":\"date\"},\"bin\":{\"type\":\"binary\"},\"nothing\":{\"type\":\"keyword\"}}}}");
        await Es("PUT", "it_values/_doc/v1?refresh=true", "{\"big\":\"9007199254740993\",\"price\":12.34,\"when\":\"2026-01-02T03:04:05.000Z\",\"bin\":\"AQID\",\"nothing\":null,\"nested\":{\"deep\":{\"list\":[1,2,null],\"obj\":{\"x\":1}}}}");
        await Es("POST", "it_big/_refresh");
        _s = await RealExplorer.StartAsync(new RealExplorer.Setup
        {
            Language = DataExplorerLanguage.Elasticsearch,
            Make = () => new ElasticsearchDataExplorerProvider(Node()),
            Restricted = o =>
            {
                o.AllowedObjects = ["products", "it_items"];
                o.MaskColumns = ["contact.email"];
            },
        });
    }

    public async Task DisposeAsync()
    {
        if (_s != null) await _s.DisposeAsync();
        if (_es != null)
        {
            foreach (var index in Indices)
            {
                try { await Es("DELETE", $"{index}?ignore_unavailable=true"); } catch (Exception) { }
            }
            _es.Dispose();
        }
    }

    private Task<DxResponse> Run(string source, string query, object? parameters = null, string? requestId = null, bool? confirmWrites = null, bool? confirmed = null) =>
        S.Run(source, query, parameters, requestId, confirmWrites, confirmed);

    private Task<DxResponse> Browse(string source, string obj, object? extra = null)
    {
        var body = new Dictionary<string, object?> { ["source"] = source, ["object"] = obj };
        if (extra != null) foreach (var p in JsonSerializer.SerializeToElement(extra, JsonSerializerOptions.Web).EnumerateObject()) body[p.Name] = p.Value;
        return S.Post("/objects/browse", body);
    }

    private static string Raw(JsonElement element, string property) => element.GetProperty(property).GetRawText();

    private static int Col(JsonElement set, string name) => set.GetProperty("columns").EnumerateArray().Select(c => c.GetString()).ToList().IndexOf(name);

    // ── sources and objects ───────────────────────────────────────────

    [DxRealFact(Var)]
    public async Task DeclaresASearchSourceWithItsCapabilities()
    {
        var res = await S.Get("/sources");
        var ro = res.Body.EnumerateArray().Single(x => x.GetProperty("name").GetString() == "ro");
        Assert.Equal("search", ro.GetProperty("kind").GetString());
        Assert.Equal("index", ro.GetProperty("terms").GetProperty("object").GetString());
        Assert.Equal("field", ro.GetProperty("terms").GetProperty("field").GetString());
        Assert.True(ro.GetProperty("readOnly").GetBoolean());
        Assert.Equal(1000, ro.GetProperty("maxRows").GetInt32());
        var caps = ro.GetProperty("capabilities");
        Assert.Equal("page", caps.GetProperty("browse").GetString());
        Assert.Equal("request", caps.GetProperty("cancel").GetString());
        foreach (var name in new[] { "objects", "describe", "browseSort", "count", "explain" }) Assert.True(caps.GetProperty(name).GetBoolean(), name);
    }

    [DxRealFact(Var)]
    public async Task ListsIndices_PagesThemAndSearchesByQ()
    {
        var all = (await S.Get("/objects?source=ro&size=100")).Body;
        var items = all.GetProperty("items").EnumerateArray().ToList();
        var names = items.Select(o => o.GetProperty("name").GetString()!).ToList();
        foreach (var expected in new[] { "products", "logs-2026", "it_items" }) Assert.Contains(expected, names);
        Assert.All(names, n => Assert.False(n.StartsWith('.')));
        var products = items.Single(o => o.GetProperty("name").GetString() == "products");
        Assert.Equal("index", products.GetProperty("type").GetString());
        Assert.Equal(300, products.GetProperty("rows").GetInt32());
        Assert.Matches("green|yellow|red", products.GetProperty("subtype").GetString());
        var p1 = (await S.Get("/objects?source=ro&size=2&page=1")).Body;
        var p2 = (await S.Get("/objects?source=ro&size=2&page=2")).Body;
        Assert.Equal(2, p1.GetProperty("items").GetArrayLength());
        Assert.NotEqual(p1.GetProperty("items")[0].GetProperty("name").GetString(), p2.GetProperty("items")[0].GetProperty("name").GetString());
        Assert.Equal(all.GetProperty("total").GetInt32(), p1.GetProperty("total").GetInt32());
        var search = (await S.Get("/objects?source=ro&q=LOGS")).Body;
        Assert.Equal("logs-2026", string.Join(",", search.GetProperty("items").EnumerateArray().Select(o => o.GetProperty("name").GetString())));
    }

    [DxRealFact(Var)]
    public async Task DescribesAnIndex_FieldsMultiFieldsNestedFieldsProperties()
    {
        var res = (await S.Get("/objects/describe?source=ro&object=products")).Body;
        var fields = res.GetProperty("fields").EnumerateArray().ToList();
        string TypeOf(string name) => fields.Single(f => f.GetProperty("name").GetString() == name).GetProperty("type").GetString()!;
        Assert.Equal("_id", fields[0].GetProperty("name").GetString());
        Assert.Equal("primary", fields[0].GetProperty("key").GetString());
        Assert.Equal("text", TypeOf("name"));
        Assert.Equal("keyword", TypeOf("name.keyword"));
        Assert.Equal("keyword", TypeOf("category"));
        Assert.Equal("float", TypeOf("price"));
        Assert.Equal("keyword", TypeOf("contact.email"));
        Assert.Equal("date", TypeOf("added"));
        var properties = res.GetProperty("properties").EnumerateArray().ToList();
        Assert.True(properties.Count > 2);
        var documents = properties.FirstOrDefault(p => p.GetProperty("name").GetString()!.ToLowerInvariant() is "documents" or "docs");
        Assert.False(string.IsNullOrEmpty(documents.GetProperty("value").GetString()));
        Assert.True(res.GetProperty("sample").GetProperty("rows").GetArrayLength() > 0);
    }

    [DxRealFact(Var)]
    public async Task Answers404UnknownObject_ForAnIndexThatDoesNotExistOrIsNotAPlainName()
    {
        foreach (var name in new[] { "nope", "products/_search", "*", "_all", "products,logs-2026", "../_cluster/settings" })
        {
            var res = await S.Get("/objects/describe?source=ro&object=" + Uri.EscapeDataString(name));
            Assert.Equal(HttpStatusCode.NotFound, res.Status);
            Assert.Equal("unknown_object", res.Body.GetProperty("errorCode").GetString());
        }
    }

    // ── browse and count ──────────────────────────────────────────────

    [DxRealFact(Var)]
    public async Task PagesAndCounts()
    {
        var p1 = (await Browse("ro", "products", new { page = 1, size = 10 })).Body;
        Assert.True(p1.GetProperty("success").GetBoolean());
        Assert.Equal(1, p1.GetProperty("page").GetInt32());
        Assert.Equal(10, p1.GetProperty("size").GetInt32());
        Assert.Equal(10, p1.GetProperty("rowCount").GetInt32());
        Assert.Equal(300, p1.GetProperty("total").GetInt32());
        Assert.Equal("_id,name", string.Join(",", p1.GetProperty("columns").EnumerateArray().Take(2).Select(c => c.GetString())));
        var p3 = (await Browse("ro", "products", new { page = 3, size = 100 })).Body;
        Assert.Equal(100, p3.GetProperty("rowCount").GetInt32());
        Assert.NotEqual(p1.GetProperty("rows")[0][0].GetString(), p3.GetProperty("rows")[0][0].GetString());
        var count = (await S.Post("/objects/count", new { source = "ro", @object = "products" })).Body;
        Assert.Equal("products", count.GetProperty("object").GetString());
        Assert.Equal(300, count.GetProperty("count").GetInt32());
        Assert.False(count.GetProperty("estimated").GetBoolean());
    }

    [DxRealFact(Var)]
    public async Task SortsAscendingAndDescending_ATextFieldByItsKeywordSibling()
    {
        var asc = (await Browse("ro", "products", new { size = 3, sort = new { field = "price", descending = false } })).Body;
        var desc = (await Browse("ro", "products", new { size = 3, sort = new { field = "price", descending = true } })).Body;
        var col = Col(asc, "price");
        Assert.Equal("[1.25,2.5,3.75]", "[" + string.Join(",", asc.GetProperty("rows").EnumerateArray().Select(r => r[col].GetRawText())) + "]");
        Assert.Equal("[375,373.75,372.5]", "[" + string.Join(",", desc.GetProperty("rows").EnumerateArray().Select(r => r[col].GetRawText())) + "]");
        var byName = (await Browse("ro", "products", new { size = 3, sort = new { field = "name" } })).Body;
        Assert.True(byName.GetProperty("success").GetBoolean());
        var nameCol = Col(byName, "name");
        Assert.Equal("Product 1,Product 10,Product 100", string.Join(",", byName.GetProperty("rows").EnumerateArray().Select(r => r[nameCol].GetString())));
        var byNameDesc = (await Browse("ro", "products", new { size = 2, sort = new { field = "name", descending = true } })).Body;
        Assert.Equal("Product 99,Product 98", string.Join(",", byNameDesc.GetProperty("rows").EnumerateArray().Select(r => r[nameCol].GetString())));
        var bad = (await Browse("ro", "products", new { sort = new { field = "nope" } })).Body;
        Assert.False(bad.GetProperty("success").GetBoolean());
    }

    [DxRealFact(Var)]
    public async Task RefusesAPagePast10000Documents_AndSaysHowToContinue()
    {
        var res = (await Browse("ro", "products", new { page = 101, size = 100 })).Body;
        Assert.False(res.GetProperty("success").GetBoolean());
        Assert.Contains("10,000", res.GetProperty("error").GetString());
        // the last page of 3,500 documents is the 35th, the 36th is empty
        var last = (await Browse("ro", "it_big", new { page = 35, size = 100 })).Body;
        Assert.True(last.GetProperty("success").GetBoolean());
        Assert.Equal(100, last.GetProperty("rowCount").GetInt32());
        Assert.Equal(3500, last.GetProperty("total").GetInt32());
        var empty = (await Browse("ro", "it_big", new { page = 36, size = 100 })).Body;
        Assert.True(empty.GetProperty("success").GetBoolean());
        Assert.Equal(0, empty.GetProperty("rowCount").GetInt32());
        Assert.True((await Browse("ro", "it_big", new { page = 100, size = 100 })).Body.GetProperty("success").GetBoolean());
    }

    [DxRealFact(Var)]
    public async Task KeepsNestedObjectsAsObjects_AndAnswersDatesAsTheIndexHoldsThem()
    {
        var res = (await Browse("ro", "products", new { size = 1, sort = new { field = "price" } })).Body;
        Assert.Equal("{\"email\":\"p1@example.com\"}", res.GetProperty("rows")[0][Col(res, "contact")].GetRawText());
        Assert.Equal("2026-01-02", res.GetProperty("rows")[0][Col(res, "added")].GetString());
    }

    [DxRealFact(Var)]
    public async Task AnswersUnknownObject_ForAnIndexThatIsNotListed()
    {
        var res = await Browse("ro", "nope");
        Assert.Equal(HttpStatusCode.NotFound, res.Status);
        Assert.Equal("unknown_object", res.Body.GetProperty("errorCode").GetString());
    }

    // ── execute ───────────────────────────────────────────────────────

    [DxRealFact(Var)]
    public async Task RunsASearch_AndAnswersHitsAndAggregationsAsTwoSets()
    {
        var res = (await Run("ro", "GET /products/_search\n{\"query\":{\"term\":{\"category\":\"books\"}},\"size\":3,\"aggs\":{\"c\":{\"terms\":{\"field\":\"category\"}}}}")).Body;
        var results = res.GetProperty("results");
        Assert.Equal(2, results.GetArrayLength());
        Assert.Equal("hits", results[0].GetProperty("statement").GetString());
        Assert.Equal("_id,_index,_score", string.Join(",", results[0].GetProperty("columns").EnumerateArray().Take(3).Select(c => c.GetString())));
        Assert.Equal(3, results[0].GetProperty("rowCount").GetInt32());
        Assert.Equal("aggregations", results[1].GetProperty("statement").GetString());
        Assert.Equal("[\"aggregation\",\"value\"]", results[1].GetProperty("columns").GetRawText());
        Assert.Equal("{\"key\":\"books\",\"doc_count\":100}", results[1].GetProperty("rows")[0][1].GetProperty("buckets")[0].GetRawText());
    }

    [DxRealFact(Var)]
    public async Task RunsCount_Cat_AndOtherEndpoints()
    {
        Assert.NotEqual(JsonValueKind.Null, (await Run("ro", "GET /products/_count")).FirstSet.GetProperty("rows")[0].ValueKind);
        var cat = (await Run("ro", "GET _cat/indices")).FirstSet;
        Assert.Contains("index", cat.GetProperty("columns").EnumerateArray().Select(c => c.GetString()));
        Assert.True(cat.GetProperty("rows").GetArrayLength() > 1);
        var bare = (await Run("ro", "_cat/indices")).FirstSet;
        Assert.Contains("index", bare.GetProperty("columns").EnumerateArray().Select(c => c.GetString()));
    }

    [DxRealFact(Var)]
    public async Task CarriesValuesJsonCannot_ALongAbove2Pow53_ScaledFloats_Dates_Binary_Null_NestedArrays()
    {
        var set = (await Run("ro", "GET /it_values/_search\n{\"query\":{\"match_all\":{}}}")).FirstSet;
        JsonElement Cell(string name) => set.GetProperty("rows")[0][Col(set, name)];
        Assert.Equal("9007199254740993", Cell("big").GetString());
        Assert.Equal("12.34", Cell("price").GetRawText());
        Assert.Equal("2026-01-02T03:04:05.000Z", Cell("when").GetString());
        Assert.Equal("AQID", Cell("bin").GetString());
        Assert.Equal(JsonValueKind.Null, Cell("nothing").ValueKind);
        Assert.Equal("{\"deep\":{\"list\":[1,2,null],\"obj\":{\"x\":1}}}", Cell("nested").GetRawText());
    }

    [DxRealFact(Var)]
    public async Task AnswersTheEngineErrorForABadRequest_AsAnError()
    {
        var res = (await Run("ro", "GET /products/_search\n{\"query\":{\"nope\":{}}}")).Body;
        Assert.False(res.GetProperty("success").GetBoolean());
        Assert.Matches("(?i)nope|parsing", res.GetProperty("error").GetString());
        var missing = (await Run("ro", "GET /does-not-exist/_search")).Body;
        Assert.False(missing.GetProperty("success").GetBoolean());
        Assert.Matches("(?i)no such index|index_not_found", missing.GetProperty("error").GetString());
    }

    [DxRealFact(Var)]
    public async Task StopsAtMaxRows_AndPushesTheCapIntoTheSearch()
    {
        var set = (await Run("ro", "GET /it_big/_search\n{\"query\":{\"match_all\":{}}}")).FirstSet;
        Assert.Equal(1000, set.GetProperty("rowCount").GetInt32());
        Assert.True(set.GetProperty("truncated").GetBoolean());
    }

    [DxRealFact(Var)]
    public async Task RefusesAMethodThatWritesOnTheReadOnlySource()
    {
        foreach (var query in new[] { "PUT /it_items/_doc/x\n{\"label\":\"x\"}", "POST /it_items/_doc\n{\"label\":\"x\"}", "DELETE /it_items", "POST /it_items/_delete_by_query\n{\"query\":{\"match_all\":{}}}", "POST /it_items/_update_by_query\n{\"query\":{\"match_all\":{}}}" })
        {
            var res = (await Run("ro", query)).Body;
            Assert.False(res.GetProperty("success").GetBoolean(), query);
            Assert.Equal("read_only", res.GetProperty("errorCode").GetString());
        }
        Assert.Equal(5, await Count("it_items"));
    }

    // ── writes ────────────────────────────────────────────────────────

    [DxRealFact(Var)]
    public async Task IndexesUpdatesAndDeletesDocuments()
    {
        Assert.True((await Run("rw", "POST /it_items/_doc?refresh=true\n{\"label\":\"w1\",\"qty\":10}")).Body.GetProperty("success").GetBoolean());
        await Run("rw", "PUT /it_items/_doc/w2?refresh=true\n{\"label\":\"w2\",\"qty\":10}");
        Assert.Equal(7, await Count("it_items"));
        var upd = (await Run("rw", "POST /it_items/_update_by_query?refresh=true\n{\"query\":{\"term\":{\"qty\":10}},\"script\":{\"source\":\"ctx._source.qty = 99\",\"lang\":\"painless\"}}")).Body;
        Assert.True(upd.GetProperty("success").GetBoolean());
        Assert.Equal(2, (await Es("GET", "it_items/_count", "{\"query\":{\"term\":{\"qty\":99}}}")).GetProperty("count").GetInt32());
        var del = (await Run("rw", "POST /it_items/_delete_by_query?refresh=true\n{\"query\":{\"term\":{\"qty\":99}}}")).Body;
        Assert.True(del.GetProperty("success").GetBoolean());
        Assert.Equal(5, await Count("it_items"));
    }

    [DxRealFact(Var)]
    public async Task AsksForConfirmation_ThenRunsTheConfirmedRequest()
    {
        const string query = "POST /it_items/_delete_by_query?refresh=true\n{\"query\":{\"range\":{\"qty\":{\"lte\":2}}}}";
        var first = (await Run("rw", query, confirmWrites: true)).Body;
        Assert.False(first.GetProperty("success").GetBoolean());
        Assert.Equal("confirmation_required", first.GetProperty("errorCode").GetString());
        Assert.Equal(JsonValueKind.String, first.GetProperty("confirmation").GetProperty("statements")[0].GetProperty("kind").ValueKind);
        Assert.Equal(5, await Count("it_items"));
        var second = (await Run("rw", query, confirmWrites: true, confirmed: true)).Body;
        Assert.True(second.GetProperty("success").GetBoolean());
        Assert.Equal(3, await Count("it_items"));
        await Es("POST", "_bulk?refresh=true", Bulk("it_items", Enumerable.Range(1, 2).Select(n => ((string?)$"i{n}", $"{{\"label\":\"row {n}\",\"qty\":{n}}}"))), "application/x-ndjson");
    }

    [DxRealFact(Var)]
    public async Task CreatesAndDeletesAnIndexThroughTheExplorer()
    {
        Assert.True((await Run("rw", "PUT /it_created\n{\"mappings\":{\"properties\":{\"a\":{\"type\":\"keyword\"}}}}")).Body.GetProperty("success").GetBoolean());
        Assert.True(await Exists("it_created"));
        Assert.True((await Run("rw", "DELETE /it_created")).Body.GetProperty("success").GetBoolean());
        Assert.False(await Exists("it_created"));
    }

    // ── policy ────────────────────────────────────────────────────────

    [DxRealFact(Var)]
    public async Task ListsAndDescribesOnlyTheAllowedIndices()
    {
        var list = (await S.Get("/objects?source=restricted&size=100")).Body;
        Assert.Equal("it_items,products", string.Join(",", list.GetProperty("items").EnumerateArray().Select(o => o.GetProperty("name").GetString()).OrderBy(n => n, StringComparer.Ordinal)));
        Assert.Equal(HttpStatusCode.NotFound, (await S.Get("/objects/describe?source=restricted&object=logs-2026")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Browse("restricted", "logs-2026")).Status);
    }

    [DxRealFact(Var)]
    public async Task RefusesARequestOnAnIndexOutsideAllowedObjects()
    {
        foreach (var query in new[] { "GET /logs-2026/_search", "GET /_search", "GET /*/_search", "GET /products,logs-2026/_search", "GET _cat/indices", "GET /logs-*/_search" })
            Assert.False((await Run("restricted", query)).Body.GetProperty("success").GetBoolean(), query);
        Assert.Equal("object_not_allowed", (await Run("restricted", "GET /logs-2026/_search")).Body.GetProperty("errorCode").GetString());
        Assert.True((await Run("restricted", "GET /products/_search")).Body.GetProperty("success").GetBoolean());
    }

    [DxRealFact(Var)]
    public async Task MasksTheFieldInBrowseExecuteAggregationFreeSearchesAndDescribe()
    {
        var res = (await Browse("restricted", "products", new { size = 2 })).Body;
        Assert.DoesNotContain("@example.com", res.GetProperty("rows").GetRawText());
        Assert.Equal("{\"email\":\"***\"}", res.GetProperty("rows")[0][Col(res, "contact")].GetRawText());
        var set = (await Run("restricted", "GET /products/_search\n{\"size\":2}")).FirstSet;
        Assert.DoesNotContain("@example.com", set.GetProperty("rows").GetRawText());
        var fields = (await Run("restricted", "GET /products/_search\n{\"size\":1,\"_source\":false,\"fields\":[\"contact.email\"]}")).FirstSet;
        Assert.DoesNotContain("@example.com", fields.GetRawText());
        var described = (await S.Get("/objects/describe?source=restricted&object=products")).Body;
        Assert.True(described.GetProperty("fields").EnumerateArray().Single(f => f.GetProperty("name").GetString() == "contact.email").GetProperty("masked").GetBoolean());
        Assert.DoesNotContain("@example.com", described.GetProperty("sample").GetRawText());
    }

    // ── explain ───────────────────────────────────────────────────────

    [DxRealFact(Var)]
    public async Task AnswersTheRewrittenQueryAsText_ForATermAndATextQuery()
    {
        var term = (await S.Post("/explain", new { source = "ro", query = "GET /products/_search\n{\"query\":{\"term\":{\"category\":\"books\"}}}" })).Body;
        Assert.Equal("text", term.GetProperty("format").GetString());
        Assert.Contains("products", term.GetProperty("text").GetString());
        Assert.Contains("category:books", term.GetProperty("text").GetString());
        Assert.True(term.GetProperty("raw").GetProperty("valid").GetBoolean());
        var match = (await S.Post("/explain", new { source = "ro", query = "GET /products/_search\n{\"query\":{\"match\":{\"name\":\"product 5\"}}}" })).Body;
        Assert.Contains("name:product", match.GetProperty("text").GetString());
    }

    [DxRealFact(Var)]
    public async Task ExplainRefusesARequestThatIsNotASearch_AndDoesNotRunAnything()
    {
        var before = await Count("it_items");
        var res = await S.Post("/explain", new { source = "rw", query = "POST /it_items/_delete_by_query\n{\"query\":{\"match_all\":{}}}" });
        Assert.Equal(HttpStatusCode.OK, res.Status);
        Assert.False(res.Body.GetProperty("success").GetBoolean());
        Assert.Equal(before, await Count("it_items"));
    }

    // ── cancel and timeout ────────────────────────────────────────────

    // A script that burns CPU for every one of 20,000 documents: over 30 seconds on any machine, and a legitimate read.
    private const string Script = "double s = 0; for (int i = 0; i < 300000; i++) { s += Math.sqrt(i + doc['n'].value); } return s;";
    private static readonly string Slow = "POST /it_slow/_search\n" + JsonSerializer.Serialize(new { size = 1, query = new { script_score = new { query = new { match_all = new { } }, script = new { source = Script } } } });

    [DxRealFact(Var)]
    public async Task StopsASlowSearchOnPostCancel_AndTheClusterStopsRunningIt()
    {
        var requestId = RealExplorer.Rid("es");
        var pending = Run("rw", Slow, requestId: requestId);
        Assert.True(await RealExplorer.UntilAsync(async () => await SlowTasks() > 0));
        Assert.True(await SlowTasks() > 0);
        var started = DateTime.UtcNow;
        Assert.Equal(HttpStatusCode.NoContent, (await S.Post("/cancel", new { requestId })).Status);
        var res = (await pending).Body;
        Assert.True((DateTime.UtcNow - started).TotalMilliseconds < 3000);
        Assert.False(res.GetProperty("success").GetBoolean());
        Assert.Equal("cancelled", res.GetProperty("errorCode").GetString());
        Assert.True(await RealExplorer.UntilAsync(async () => await SlowTasks() == 0, 150));
        Assert.Equal(0, await SlowTasks());
    }

    [DxRealFact(Var)]
    public async Task Answers404ForARequestIdThatIsNotRunning() =>
        Assert.Equal(HttpStatusCode.NotFound, (await S.Post("/cancel", new { requestId = RealExplorer.Rid("none") })).Status);

    [DxRealFact(Var)]
    public async Task AnswersTimeoutAfterTheSourceTimeout_AndTheClusterStoppedToo()
    {
        var started = DateTime.UtcNow;
        var res = (await Run("short", Slow)).Body;
        Assert.True((DateTime.UtcNow - started).TotalMilliseconds < 4000);
        Assert.False(res.GetProperty("success").GetBoolean());
        Assert.Equal("timeout", res.GetProperty("errorCode").GetString());
        Assert.True(await RealExplorer.UntilAsync(async () => await SlowTasks() == 0, 150));
        Assert.Equal(0, await SlowTasks());
    }

    // ── export ────────────────────────────────────────────────────────

    [DxRealFact(Var)]
    public async Task ExportsASearchAsCsvJsonAndNdjson_MoreHitsThanOneChunk()
    {
        var body = new { source = "ro", query = "GET /it_big/_search\n{\"query\":{\"match_all\":{}},\"sort\":[{\"n\":\"asc\"}],\"_source\":[\"n\",\"label\"]}" };
        var csv = await S.Download(new { body.source, body.query, format = "csv" });
        Assert.Equal(HttpStatusCode.OK, csv.Status);
        Assert.Contains("csv", csv.Raw.Content.Headers.ContentType!.MediaType);
        Assert.Equal("100000", csv.Raw.Headers.GetValues("X-Qd-Export-Max-Rows").Single());
        var lines = csv.Text.TrimStart('﻿').Trim().Split("\r\n");
        // a search with a sort answers the sort values of each hit as a column
        Assert.Equal("_id,_index,_score,n,label,sort", lines[0]);
        Assert.Equal(3501, lines.Length);
        var json = JsonSerializer.Deserialize<JsonElement>((await S.Download(new { body.source, body.query, format = "json" })).Bytes);
        Assert.Equal(3500, json.GetArrayLength());
        Assert.Equal(1, json[0].GetProperty("n").GetInt32());
        Assert.Equal("big 1", json[0].GetProperty("label").GetString());
        Assert.Equal(3500, json[3499].GetProperty("n").GetInt32());
        Assert.Equal("big 3500", json[3499].GetProperty("label").GetString());
        var nd = (await S.Download(new { body.source, body.query, format = "ndjson" })).Text.Trim().Split('\n');
        Assert.Equal(3500, nd.Length);
        Assert.Equal(3500, nd.Select(l => JsonSerializer.Deserialize<JsonElement>(l).GetProperty("_id").GetString()).Distinct().Count());
    }

    [DxRealFact(Var)]
    public async Task ExportsAWholeIndex()
    {
        var res = await S.Download(new { source = "ro", @object = "it_big", format = "ndjson" });
        Assert.Equal(3500, res.Text.Trim().Split('\n').Length);
    }

    [DxRealFact(Var)]
    public async Task ExportsALongAbove2Pow53Exactly()
    {
        var res = JsonSerializer.Deserialize<JsonElement>((await S.Download(new { source = "ro", query = "GET /it_values/_search\n{\"_source\":[\"big\"]}", format = "json" })).Bytes);
        Assert.Equal("9007199254740993", res[0].GetProperty("big").GetString());
    }

    [DxRealFact(Var)]
    public async Task StopsAtTheExportRowLimit_AndSaysWhichLimitItWas()
    {
        await using var capped = await RealExplorer.StartAsync(new RealExplorer.Setup
        {
            Language = DataExplorerLanguage.Elasticsearch,
            Make = () => new ElasticsearchDataExplorerProvider(Node()),
            Common = o => o.ExportMaxRows = 1200,
        });
        var res = await capped.Download(new { source = "ro", query = "GET /it_big/_search\n{\"query\":{\"match_all\":{}}}", format = "ndjson" });
        Assert.Equal(HttpStatusCode.OK, res.Status);
        Assert.Equal("1200", res.Raw.Headers.GetValues("X-Qd-Export-Max-Rows").Single());
        Assert.Equal(1200, res.Text.Trim().Split('\n').Length);
    }

    [DxRealFact(Var)]
    public async Task RefusesToExportARequestThatIsNotARead_OnTheWritableSourceToo()
    {
        var before = await Count("it_items");
        var res = await S.Download(new { source = "rw", query = "POST /it_items/_delete_by_query\n{\"query\":{\"match_all\":{}}}", format = "csv" });
        Assert.Equal(HttpStatusCode.OK, res.Status);
        Assert.Contains("json", res.Raw.Content.Headers.ContentType!.MediaType);
        Assert.False(res.Body.GetProperty("success").GetBoolean());
        Assert.Equal("not_supported", res.Body.GetProperty("errorCode").GetString());
        Assert.Equal(before, await Count("it_items"));
    }
}
