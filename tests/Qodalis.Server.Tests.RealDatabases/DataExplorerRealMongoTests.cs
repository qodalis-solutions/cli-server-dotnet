using System.Net;
using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Driver;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Plugin.DataExplorer.Mongo;

namespace Qodalis.Server.Tests.RealDatabases;

/// <summary>
/// The data explorer against a real MongoDB, through the routes (port of Node's <c>data-explorer-real-mongo.test.ts</c>). Runs only when
/// <c>DX_IT_MONGO</c> holds a connection URL (for example <c>mongodb://127.0.0.1:27117</c>); uses the database <c>demo</c> with the sample
/// collections <c>customers</c> (a NumberLong <c>big</c> above 2^53, a Decimal128 <c>price</c>, dates, a nested <c>address</c>, arrays),
/// <c>orders</c> (an index on <c>status</c>) and <c>order items</c>. Everything it creates is named <c>it_...</c> and is dropped at the end.
/// </summary>
[Collection("DataExplorerRealDatabases")]
public sealed class DataExplorerRealMongoTests : IAsyncLifetime
{
    private const string Var = "DX_IT_MONGO";
    private const string Database = "demo";
    private static readonly string[] Created = ["it_items", "it_big", "it_slow", "it_values", "it_created"];
    private RealExplorer? _s;
    private MongoClient? _client;

    private static string Url() => Environment.GetEnvironmentVariable(Var)!;

    private RealExplorer S => _s!;

    private IMongoDatabase Db => _client!.GetDatabase(Database);

    private Task<long> Count(string collection, BsonDocument? filter = null) => Db.GetCollection<BsonDocument>(collection).CountDocumentsAsync(filter ?? new BsonDocument());

    /// <summary>The aggregations of the slow collection that the server is still running.</summary>
    private async Task<int> SlowOps()
    {
        var answer = await _client!.GetDatabase("admin").RunCommandAsync<BsonDocument>(BsonDocument.Parse(
            "{aggregate: 1, pipeline: [{$currentOp: {allUsers: true}}, {$match: {ns: 'demo.it_slow', op: {$in: ['command', 'getmore']}}}], cursor: {}}"));
        return answer["cursor"]["firstBatch"].AsBsonArray.Count(o => o.AsBsonDocument.TryGetValue("command", out var command) && command.ToJson().Contains("$lookup"));
    }

    /// <summary>The updates of the slow collection that the server is still running.</summary>
    private async Task<int> SlowWrites()
    {
        var answer = await _client!.GetDatabase("admin").RunCommandAsync<BsonDocument>(BsonDocument.Parse(
            "{aggregate: 1, pipeline: [{$currentOp: {allUsers: true}}, {$match: {ns: 'demo.it_slow', op: 'update'}}], cursor: {}}"));
        return answer["cursor"]["firstBatch"].AsBsonArray.Count;
    }

    public async Task InitializeAsync()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(Var))) return;
        _client = new MongoClient(Url());
        foreach (var name in Created) await Db.DropCollectionAsync(name);
        await Db.GetCollection<BsonDocument>("it_items").InsertManyAsync(Enumerable.Range(1, 5).Select(n => new BsonDocument { { "label", $"row {n}" }, { "qty", n } }));
        await Db.GetCollection<BsonDocument>("it_big").InsertManyAsync(Enumerable.Range(1, 3500).Select(n => new BsonDocument { { "n", n }, { "label", $"big {n}" } }));
        await Db.GetCollection<BsonDocument>("it_slow").InsertManyAsync(Enumerable.Range(0, 30000).Select(n => new BsonDocument { { "n", n }, { "m", -n } }));
        var big = BsonInt64.Create(9007199254740993L);
        await Db.GetCollection<BsonDocument>("it_values").InsertOneAsync(new BsonDocument
        {
            { "_id", new ObjectId("64b7f0c2a1b2c3d4e5f60718") },
            { "int", new BsonInt32(7) },
            { "double", new BsonDouble(1.5) },
            { "small", new BsonInt64(42) },
            { "big", big },
            { "negative", new BsonInt64(long.MinValue) },
            { "dec", Decimal128.Parse("12345678901234567890.123") },
            { "when", new BsonDateTime(DateTime.Parse("2026-01-02T03:04:05.000Z").ToUniversalTime()) },
            { "ts", new BsonTimestamp(7, 9) },
            { "lo", BsonMinKey.Value },
            { "hi", BsonMaxKey.Value },
            { "uuid", new BsonBinaryData(Convert.FromHexString("11111111222243338444555555555555"), BsonBinarySubType.UuidStandard) },
            { "bin", new BsonBinaryData(new byte[] { 1, 2, 3 }) },
            { "re", new BsonRegularExpression("ab+", "i") },
            { "nothing", BsonNull.Value },
            {
                "nested", new BsonDocument("deep", new BsonDocument
                {
                    { "big", big },
                    { "list", new BsonArray { big, Decimal128.Parse("1.5"), new BsonDocument("d", new BsonDateTime(DateTime.Parse("2026-01-02T00:00:00Z").ToUniversalTime())) } },
                })
            },
        });
        _s = await RealExplorer.StartAsync(new RealExplorer.Setup
        {
            Language = DataExplorerLanguage.Json,
            Make = () => new MongoDataExplorerProvider(Url(), Database),
            Restricted = o =>
            {
                o.AllowedObjects = ["customers", "it_items"];
                o.MaskColumns = ["email", "address.zip"];
            },
        });
    }

    public async Task DisposeAsync()
    {
        if (_s != null) await _s.DisposeAsync();
        if (_client != null)
        {
            foreach (var name in Created)
            {
                try { await Db.DropCollectionAsync(name); } catch (Exception) { }
            }
            _client.Dispose();
        }
    }

    private Task<DxResponse> Run(string source, string query, object? parameters = null, string? requestId = null, bool? confirmWrites = null, bool? confirmed = null) =>
        S.Run(source, query, parameters, requestId, confirmWrites, confirmed);

    private static string Raw(JsonElement element, string property) => element.GetProperty(property).GetRawText();

    private static List<string?> Names(JsonElement items) => items.EnumerateArray().Select(o => o.GetProperty("name").GetString()).ToList();

    // ── sources and objects ───────────────────────────────────────────

    [DxRealFact(Var)]
    public async Task DeclaresADocumentSourceWithItsCapabilities()
    {
        var res = await S.Get("/sources");
        var ro = res.Body.EnumerateArray().Single(x => x.GetProperty("name").GetString() == "ro");
        Assert.Equal("document", ro.GetProperty("kind").GetString());
        Assert.Equal("collection", ro.GetProperty("terms").GetProperty("object").GetString());
        Assert.Equal("field", ro.GetProperty("terms").GetProperty("field").GetString());
        Assert.True(ro.GetProperty("readOnly").GetBoolean());
        Assert.Equal(1000, ro.GetProperty("maxRows").GetInt32());
        var caps = ro.GetProperty("capabilities");
        Assert.Equal("page", caps.GetProperty("browse").GetString());
        Assert.Equal("database", caps.GetProperty("cancel").GetString());
        foreach (var name in new[] { "objects", "describe", "browseSort", "count", "explain" }) Assert.True(caps.GetProperty(name).GetBoolean(), name);
        Assert.False(caps.GetProperty("multipleResults").GetBoolean());
        Assert.False(caps.GetProperty("parameters").GetBoolean());
    }

    [DxRealFact(Var)]
    public async Task ListsCollections_PagesThemAndSearchesByQ()
    {
        var all = (await S.Get("/objects?source=ro&size=100")).Body;
        var names = Names(all.GetProperty("items"));
        foreach (var name in new[] { "customers", "orders", "order items", "it_items" }) Assert.Contains(name, names);
        var customers = all.GetProperty("items").EnumerateArray().Single(o => o.GetProperty("name").GetString() == "customers");
        Assert.Equal("collection", customers.GetProperty("type").GetString());
        Assert.Equal(120, customers.GetProperty("rows").GetInt32());
        var p1 = (await S.Get("/objects?source=ro&size=2&page=1")).Body;
        var p2 = (await S.Get("/objects?source=ro&size=2&page=2")).Body;
        Assert.Equal(2, p1.GetProperty("items").GetArrayLength());
        Assert.NotEqual(p1.GetProperty("items")[0].GetProperty("name").GetString(), p2.GetProperty("items")[0].GetProperty("name").GetString());
        Assert.Equal(all.GetProperty("total").GetInt32(), p1.GetProperty("total").GetInt32());
        var search = (await S.Get("/objects?source=ro&q=order")).Body;
        Assert.Equal("order items,orders", string.Join(",", Names(search.GetProperty("items")).OrderBy(n => n, StringComparer.Ordinal)));
    }

    [DxRealFact(Var)]
    public async Task DescribesACollection_FieldsInferredFromASample_Indexes_Properties()
    {
        var res = (await S.Get("/objects/describe?source=ro&object=customers")).Body;
        var fields = res.GetProperty("fields").EnumerateArray().ToDictionary(f => f.GetProperty("name").GetString()!);
        Assert.Equal("objectId", fields["_id"].GetProperty("type").GetString());
        Assert.Equal("primary", fields["_id"].GetProperty("key").GetString());
        Assert.Equal("long", fields["big"].GetProperty("type").GetString());
        Assert.Equal("decimal", fields["price"].GetProperty("type").GetString());
        Assert.Equal("date", fields["joined"].GetProperty("type").GetString());
        Assert.True(fields.ContainsKey("address.city"));
        Assert.Equal("array", fields["tags"].GetProperty("type").GetString());
        Assert.Contains(res.GetProperty("indexes").EnumerateArray(), i => i.GetProperty("primary").GetBoolean() && Raw(i, "fields") == "[\"_id\"]");
        Assert.True(res.GetProperty("properties").GetArrayLength() > 0);
        Assert.True(res.GetProperty("sample").GetProperty("rows").GetArrayLength() > 0);
        var orders = (await S.Get("/objects/describe?source=ro&object=orders")).Body;
        Assert.Contains(orders.GetProperty("indexes").EnumerateArray(), i => i.GetProperty("name").GetString() == "status_1" && Raw(i, "fields") == "[\"status\"]");
    }

    [DxRealFact(Var)]
    public async Task DescribesACollectionWhoseNameHasASpace()
    {
        var res = (await S.Get("/objects/describe?source=ro&object=" + Uri.EscapeDataString("order items"))).Body;
        Assert.Equal("_id,note", string.Join(",", res.GetProperty("fields").EnumerateArray().Select(f => f.GetProperty("name").GetString())));
    }

    [DxRealFact(Var)]
    public async Task Answers404UnknownObject_ForACollectionThatDoesNotExistOrIsNotAPlainName()
    {
        foreach (var name in new[] { "nope", "customers\"; db.dropDatabase(); \"", "system.indexes" })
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
        var p1 = (await S.Post("/objects/browse", new { source = "ro", @object = "customers", page = 1, size = 10 })).Body;
        Assert.True(p1.GetProperty("success").GetBoolean());
        Assert.Equal(1, p1.GetProperty("page").GetInt32());
        Assert.Equal(10, p1.GetProperty("size").GetInt32());
        Assert.Equal(10, p1.GetProperty("rowCount").GetInt32());
        Assert.Equal(120, p1.GetProperty("total").GetInt32());
        Assert.Equal(JsonValueKind.Null, p1.GetProperty("columns").ValueKind);
        Assert.Equal("Customer 1", p1.GetProperty("rows")[0].GetProperty("name").GetString());
        var p3 = (await S.Post("/objects/browse", new { source = "ro", @object = "customers", page = 3, size = 50 })).Body;
        Assert.Equal(20, p3.GetProperty("rowCount").GetInt32());
        var count = (await S.Post("/objects/count", new { source = "ro", @object = "customers" })).Body;
        Assert.Equal("customers", count.GetProperty("object").GetString());
        Assert.Equal(120, count.GetProperty("count").GetInt32());
        Assert.True(count.GetProperty("estimated").GetBoolean());
    }

    [DxRealFact(Var)]
    public async Task SortsAscendingAndDescending()
    {
        var asc = (await S.Post("/objects/browse", new { source = "ro", @object = "it_big", size = 3, sort = new { field = "n" } })).Body;
        var desc = (await S.Post("/objects/browse", new { source = "ro", @object = "it_big", size = 3, sort = new { field = "n", descending = true } })).Body;
        Assert.Equal("1,2,3", string.Join(",", asc.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("n").GetRawText())));
        Assert.Equal("3500,3499,3498", string.Join(",", desc.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("n").GetRawText())));
        var bad = (await S.Post("/objects/browse", new { source = "ro", @object = "it_big", sort = new { field = "$where" } })).Body;
        Assert.False(bad.GetProperty("success").GetBoolean());
    }

    [DxRealFact(Var)]
    public async Task BrowsesANameWithASpace()
    {
        var res = (await S.Post("/objects/browse", new { source = "ro", @object = "order items", size = 5 })).Body;
        Assert.Equal("name with a space", res.GetProperty("rows")[0].GetProperty("note").GetString());
    }

    [DxRealFact(Var)]
    public async Task CarriesEveryBsonTypeAsJsonCan_64BitIntegersExact_Decimals_Dates_Binary_Ids()
    {
        var res = (await S.Post("/objects/browse", new { source = "ro", @object = "it_values" })).Body;
        Assert.Equal(
            "{\"_id\":\"64b7f0c2a1b2c3d4e5f60718\",\"int\":7,\"double\":1.5,\"small\":42,\"big\":\"9007199254740993\",\"negative\":\"-9223372036854775808\"," +
            "\"dec\":\"12345678901234567890.123\",\"when\":\"2026-01-02T03:04:05.000Z\",\"ts\":{\"$timestamp\":{\"t\":7,\"i\":9}},\"lo\":{\"$minKey\":1},\"hi\":{\"$maxKey\":1}," +
            "\"uuid\":\"11111111-2222-4333-8444-555555555555\",\"bin\":{\"$binary\":\"AQID\",\"size\":3},\"re\":{\"$regex\":\"ab+\",\"$options\":\"i\"},\"nothing\":null," +
            "\"nested\":{\"deep\":{\"big\":\"9007199254740993\",\"list\":[\"9007199254740993\",\"1.5\",{\"d\":\"2026-01-02T00:00:00.000Z\"}]}}}",
            res.GetProperty("rows")[0].GetRawText());
    }

    [DxRealFact(Var)]
    public async Task AnswersUnknownObject_ForACollectionThatIsNotListed()
    {
        var res = await S.Post("/objects/browse", new { source = "ro", @object = "nope", size = 3 });
        Assert.Equal(HttpStatusCode.NotFound, res.Status);
        Assert.Equal("unknown_object", res.Body.GetProperty("errorCode").GetString());
    }

    // ── execute ───────────────────────────────────────────────────────

    [DxRealFact(Var)]
    public async Task RunsARead()
    {
        var set = (await Run("ro", "db.customers.find({'address.city': 'Oslo'}).sort({name: 1}).limit(2)")).FirstSet;
        Assert.Equal(JsonValueKind.Null, set.GetProperty("columns").ValueKind);
        Assert.Equal(2, set.GetProperty("rowCount").GetInt32());
        Assert.Equal("Oslo", set.GetProperty("rows")[0].GetProperty("address").GetProperty("city").GetString());
    }

    [DxRealFact(Var)]
    public async Task CarriesANumberLongADecimal128ADateAndAnObjectIdExact()
    {
        var set = (await Run("ro", "db.customers.find({}, {name: 1, big: 1, price: 1, joined: 1}).sort({name: 1}).limit(1)")).FirstSet;
        var row = set.GetProperty("rows")[0];
        Assert.Matches("^[0-9a-f]{24}$", row.GetProperty("_id").GetString());
        Assert.Equal("Customer 1", row.GetProperty("name").GetString());
        Assert.Equal("9007199254740993", row.GetProperty("big").GetString());
        Assert.Equal("19.99", row.GetProperty("price").GetString());
        Assert.Equal("2025-01-01T00:00:00.000Z", row.GetProperty("joined").GetString());
        var values = (await Run("ro", "db.it_values.findOne({})")).FirstSet;
        Assert.Equal("9007199254740993", values.GetProperty("rows")[0].GetProperty("big").GetString());
        Assert.Equal("9007199254740993", values.GetProperty("rows")[0].GetProperty("nested").GetProperty("deep").GetProperty("list")[0].GetString());
        var agg = (await Run("ro", "db.it_values.aggregate([{$project: {big: 1, nested: 1}}])")).FirstSet;
        Assert.Equal("9007199254740993", agg.GetProperty("rows")[0].GetProperty("nested").GetProperty("deep").GetProperty("big").GetString());
        var distinct = (await Run("ro", "db.it_values.distinct('big')")).FirstSet;
        Assert.Equal("[{\"value\":\"9007199254740993\"}]", Raw(distinct, "rows"));
    }

    [DxRealFact(Var)]
    public async Task RunsCountsAndAggregations()
    {
        Assert.Equal("[[120]]", Raw((await Run("ro", "db.customers.countDocuments({})")).FirstSet, "rows"));
        var agg = (await Run("ro", "db.orders.aggregate([{$group: {_id: \"$status\", n: {$sum: 1}}}, {$sort: {_id: 1}}])")).FirstSet;
        Assert.Equal(600, agg.GetProperty("rows").EnumerateArray().Sum(r => r.GetProperty("n").GetInt32()));
    }

    [DxRealFact(Var)]
    public async Task RefusesAScriptOfSeveralStatementsAndASourceOfParameters() =>
        Assert.False((await Run("ro", "db.customers.find({}); db.orders.find({})")).Body.GetProperty("success").GetBoolean());

    [DxRealFact(Var)]
    public async Task DoesNotRunJavaScriptInAnArgument()
    {
        foreach (var query in new[]
        {
            "db.customers.find({$where: \"sleep(1000)\"})",
            "db.customers.find({a: (() => 1)()})",
            "db.customers.aggregate([{$project: {x: {$function: {body: \"function(){return 1}\", args: [], lang: \"js\"}}}}])",
        })
        {
            Assert.False((await Run("ro", query)).Body.GetProperty("success").GetBoolean(), query);
        }
    }

    [DxRealFact(Var)]
    public async Task StopsReadingAtMaxRows_AndDoesNotAskTheDatabaseForTheRest()
    {
        var started = DateTime.UtcNow;
        var set = (await Run("ro", "db.it_big.find({})")).FirstSet;
        Assert.Equal(1000, set.GetProperty("rowCount").GetInt32());
        Assert.True(set.GetProperty("truncated").GetBoolean());
        Assert.True((DateTime.UtcNow - started).TotalMilliseconds < 5000);
        var agg = (await Run("ro", "db.it_big.aggregate([{$match: {}}])")).FirstSet;
        Assert.Equal(1000, agg.GetProperty("rowCount").GetInt32());
        Assert.True(agg.GetProperty("truncated").GetBoolean());
    }

    // ── writes ────────────────────────────────────────────────────────

    [DxRealFact(Var)]
    public async Task InsertsUpdatesAndDeletes_WithAffectedCounts()
    {
        var ins = (await Run("rw", "db.it_items.insertMany([{label: 'w1', qty: 10}, {label: 'w2', qty: 10}, {label: 'w3', qty: 11}])")).Body;
        Assert.True(ins.GetProperty("success").GetBoolean());
        Assert.Equal(3, ins.GetProperty("affectedRows").GetInt32());
        var one = (await Run("rw", "db.it_items.insertOne({label: 'w4', qty: 12})")).Body;
        Assert.True(one.GetProperty("success").GetBoolean());
        Assert.Equal(1, one.GetProperty("affectedRows").GetInt32());
        var upd = (await Run("rw", "db.it_items.updateMany({qty: 10}, {$set: {qty: 99}})")).Body;
        Assert.Equal(2, upd.GetProperty("affectedRows").GetInt32());
        Assert.Equal(2, await Count("it_items", new BsonDocument("qty", 99)));
        var del = (await Run("rw", "db.it_items.deleteMany({label: {$regex: '^w'}})")).Body;
        Assert.Equal(4, del.GetProperty("affectedRows").GetInt32());
        Assert.Equal(5, await Count("it_items"));
    }

    [DxRealFact(Var)]
    public async Task AsksForConfirmation_ThenRunsTheConfirmedRequest()
    {
        const string query = "db.it_items.updateMany({qty: {$lte: 5}}, {$inc: {qty: 100}})";
        var first = (await Run("rw", query, confirmWrites: true)).Body;
        Assert.False(first.GetProperty("success").GetBoolean());
        Assert.Equal("confirmation_required", first.GetProperty("errorCode").GetString());
        var statement = first.GetProperty("confirmation").GetProperty("statements")[0];
        Assert.Equal(JsonValueKind.String, statement.GetProperty("kind").ValueKind);
        Assert.Equal("it_items", statement.GetProperty("object").GetString());
        Assert.Equal(0, await Count("it_items", BsonDocument.Parse("{qty: {$gt: 100}}")));
        var second = (await Run("rw", query, confirmWrites: true, confirmed: true)).Body;
        Assert.True(second.GetProperty("success").GetBoolean());
        Assert.Equal(5, second.GetProperty("affectedRows").GetInt32());
        await Db.GetCollection<BsonDocument>("it_items").UpdateManyAsync(BsonDocument.Parse("{qty: {$gt: 100}}"), BsonDocument.Parse("{$inc: {qty: -100}}"));
    }

    [DxRealFact(Var)]
    public async Task RefusesAWriteOnTheReadOnlySource_AndLeavesTheDataAlone()
    {
        async Task<string> Snapshot() => string.Join("|", (await Db.GetCollection<BsonDocument>("it_items").Find(new BsonDocument()).Project(BsonDocument.Parse("{_id: 0}")).Sort(BsonDocument.Parse("{qty: 1}")).ToListAsync()).Select(d => d.ToJson()));
        var before = await Snapshot();
        foreach (var query in new[] { "db.it_items.insertOne({label: 'x'})", "db.it_items.updateMany({}, {$set: {qty: 0}})", "db.it_items.deleteMany({})", "db.it_items.drop()", "db.it_items.aggregate([{$match: {}}, {$out: 'it_created'}])" })
        {
            var res = (await Run("ro", query)).Body;
            Assert.False(res.GetProperty("success").GetBoolean(), query);
        }
        Assert.Equal(before, await Snapshot());
        using var cursor = await Db.ListCollectionsAsync(new ListCollectionsOptions { Filter = new BsonDocument("name", "it_created") });
        Assert.Empty(await cursor.ToListAsync());
    }

    // ── policy ────────────────────────────────────────────────────────

    [DxRealFact(Var)]
    public async Task ListsAndDescribesOnlyTheAllowedCollections()
    {
        var list = (await S.Get("/objects?source=restricted&size=100")).Body;
        Assert.Equal("customers,it_items", string.Join(",", Names(list.GetProperty("items")).OrderBy(n => n, StringComparer.Ordinal)));
        Assert.Equal(HttpStatusCode.NotFound, (await S.Get("/objects/describe?source=restricted&object=orders")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await S.Post("/objects/browse", new { source = "restricted", @object = "orders" })).Status);
    }

    [DxRealFact(Var)]
    public async Task RefusesAQueryOnACollectionOutsideAllowedObjects()
    {
        foreach (var query in new[] { "db.orders.find({})", "db.getCollection('orders').find({})", "db.customers.aggregate([{$lookup: {from: \"orders\", localField: \"x\", foreignField: \"y\", as: \"o\"}}])" })
            Assert.False((await Run("restricted", query)).Body.GetProperty("success").GetBoolean(), query);
        Assert.Equal("object_not_allowed", (await Run("restricted", "db.orders.find({})")).Body.GetProperty("errorCode").GetString());
    }

    [DxRealFact(Var)]
    public async Task MasksTheFieldsInBrowseExecuteAndDescribe()
    {
        var browse = (await S.Post("/objects/browse", new { source = "restricted", @object = "customers", size = 2 })).Body;
        Assert.All(browse.GetProperty("rows").EnumerateArray(), r => Assert.Equal("***", r.GetProperty("email").GetString()));
        Assert.Equal("{\"city\":\"Oslo\",\"zip\":\"***\"}", browse.GetProperty("rows")[0].GetProperty("address").GetRawText());
        Assert.Equal("Customer 1", browse.GetProperty("rows")[0].GetProperty("name").GetString());
        var exec = (await Run("restricted", "db.customers.find({}).sort({name: 1}).limit(2)")).FirstSet;
        Assert.All(exec.GetProperty("rows").EnumerateArray(), r => Assert.Equal("***", r.GetProperty("email").GetString()));
        Assert.DoesNotContain("@example.com", Raw(exec, "rows"));
        var projected = (await Run("restricted", "db.customers.find({}, {email: 1}).limit(1)")).Body;
        Assert.DoesNotContain("@example.com", projected.GetRawText());
        var described = (await S.Get("/objects/describe?source=restricted&object=customers")).Body;
        Assert.True(described.GetProperty("fields").EnumerateArray().Single(f => f.GetProperty("name").GetString() == "email").GetProperty("masked").GetBoolean());
        Assert.DoesNotContain("@example.com", described.GetProperty("sample").GetRawText());
    }

    [DxRealFact(Var)]
    public async Task AllowsAFilterOnAMaskedField_AndStillMasksTheAnswer()
    {
        var res = (await Run("restricted", "db.customers.find({email: 'c1@example.com'})")).Body;
        Assert.True(res.GetProperty("success").GetBoolean());
        var rows = (res.TryGetProperty("results", out var results) ? results[0] : res).GetProperty("rows");
        Assert.Equal("***", Assert.Single(rows.EnumerateArray()).GetProperty("email").GetString());
    }

    // ── explain ───────────────────────────────────────────────────────

    [DxRealFact(Var)]
    public async Task AnswersAPlanTree_ForAnIndexedQueryAndForACollectionScan()
    {
        var indexed = (await S.Post("/explain", new { source = "ro", query = "db.orders.find({status: 'paid'})" })).Body;
        Assert.Equal("tree", indexed.GetProperty("format").GetString());
        Assert.Contains("IXSCAN", indexed.GetProperty("plan").GetRawText());
        Assert.Contains("status_1", indexed.GetProperty("plan").GetRawText());
        var plain = (await S.Post("/explain", new { source = "ro", query = "db.orders.find({total: 5})" })).Body;
        Assert.Contains("COLLSCAN", plain.GetProperty("plan").GetRawText());
        Assert.DoesNotContain("IXSCAN", plain.GetProperty("plan").GetRawText());
        Assert.True(plain.GetProperty("raw").TryGetProperty("queryPlanner", out _));
    }

    [DxRealFact(Var)]
    public async Task ExplainDoesNotRunTheStatement()
    {
        var before = await Count("it_items");
        var res = await S.Post("/explain", new { source = "rw", query = "db.it_items.deleteMany({})" });
        Assert.Equal(HttpStatusCode.OK, res.Status);
        Assert.Equal(before, await Count("it_items"));
    }

    // ── cancel and timeout ────────────────────────────────────────────

    private const string Slow = "db.it_slow.aggregate([{$lookup: {from: \"it_slow\", localField: \"n\", foreignField: \"m\", as: \"x\"}}, {$count: \"n\"}])";

    [DxRealFact(Var)]
    public async Task StopsASlowAggregationOnPostCancel_AndTheDatabaseStopsRunningIt()
    {
        var requestId = RealExplorer.Rid("mongo");
        var pending = Run("rw", Slow, requestId: requestId);
        Assert.True(await RealExplorer.UntilAsync(async () => await SlowOps() > 0));
        Assert.True(await SlowOps() > 0);
        var started = DateTime.UtcNow;
        Assert.Equal(HttpStatusCode.NoContent, (await S.Post("/cancel", new { requestId })).Status);
        var res = (await pending).Body;
        Assert.True((DateTime.UtcNow - started).TotalMilliseconds < 5000);
        Assert.False(res.GetProperty("success").GetBoolean());
        Assert.Equal("cancelled", res.GetProperty("errorCode").GetString());
        Assert.True(await RealExplorer.UntilAsync(async () => await SlowOps() == 0, 40));
        Assert.Equal(0, await SlowOps());
    }

    [DxRealFact(Var)]
    public async Task Answers404ForARequestIdThatIsNotRunning() =>
        Assert.Equal(HttpStatusCode.NotFound, (await S.Post("/cancel", new { requestId = RealExplorer.Rid("none") })).Status);

    [DxRealFact(Var)]
    public async Task AnswersTimeoutAfterTheSourceTimeout_AndTheDatabaseStoppedToo()
    {
        var started = DateTime.UtcNow;
        var res = (await Run("short", Slow)).Body;
        Assert.True((DateTime.UtcNow - started).TotalMilliseconds < 5000);
        Assert.False(res.GetProperty("success").GetBoolean());
        Assert.Equal("timeout", res.GetProperty("errorCode").GetString());
        Assert.True(await RealExplorer.UntilAsync(async () => await SlowOps() == 0, 40));
        Assert.Equal(0, await SlowOps());
    }

    [DxRealFact(Var)]
    public async Task StopsASlowWriteAtTheSourceTimeout_AndTheDatabaseStoppedItToo_TheWriteCarriesTheTimeLimit()
    {
        var started = DateTime.UtcNow;
        var res = (await Run("short", "db.it_slow.updateMany({$where: \"sleep(1) || true\"}, {$set: {w: 1}})")).Body;
        Assert.True((DateTime.UtcNow - started).TotalMilliseconds < 5000);
        Assert.False(res.GetProperty("success").GetBoolean());
        Assert.Equal("timeout", res.GetProperty("errorCode").GetString());
        Assert.True(await RealExplorer.UntilAsync(async () => await SlowWrites() == 0, 40));
        Assert.Equal(0, await SlowWrites());
    }

    // ── export ────────────────────────────────────────────────────────

    [DxRealFact(Var)]
    public async Task ExportsAQueryAsCsvJsonAndNdjson_MoreRowsThanOneChunk()
    {
        const string query = "db.it_big.find({}, {_id: 0, n: 1, label: 1}).sort({n: 1})";
        var csv = await S.Download(new { source = "ro", query, format = "csv" });
        Assert.Equal(HttpStatusCode.OK, csv.Status);
        Assert.Contains("csv", csv.Raw.Content.Headers.ContentType!.MediaType);
        Assert.Equal("100000", csv.Raw.Headers.GetValues("X-Qd-Export-Max-Rows").Single());
        var lines = csv.Text.TrimStart('﻿').Trim().Split("\r\n");
        Assert.Equal("n,label", lines[0]);
        Assert.Equal(3501, lines.Length);
        Assert.Equal("3500,big 3500", lines[3500]);
        var json = JsonSerializer.Deserialize<JsonElement>((await S.Download(new { source = "ro", query, format = "json" })).Bytes);
        Assert.Equal(3500, json.GetArrayLength());
        Assert.Equal("{\"n\":3500,\"label\":\"big 3500\"}", json[3499].GetRawText());
        var nd = (await S.Download(new { source = "ro", query, format = "ndjson" })).Text.Trim().Split('\n');
        Assert.Equal(3500, nd.Length);
        Assert.Equal("{\"n\":1,\"label\":\"big 1\"}", nd[0]);
    }

    [DxRealFact(Var)]
    public async Task ExportsAWholeObject()
    {
        var res = await S.Download(new { source = "ro", @object = "it_big", format = "ndjson" });
        Assert.Equal(HttpStatusCode.OK, res.Status);
        Assert.Equal(3500, res.Text.Trim().Split('\n').Length);
    }

    [DxRealFact(Var)]
    public async Task ExportsExact64BitIntegersAndDecimals()
    {
        var res = JsonSerializer.Deserialize<JsonElement>((await S.Download(new { source = "ro", query = "db.it_values.find({}, {_id: 0, big: 1, dec: 1})", format = "json" })).Bytes);
        Assert.Equal(1, res.GetArrayLength());
        Assert.Equal("{\"big\":\"9007199254740993\",\"dec\":\"12345678901234567890.123\"}", res[0].GetRawText());
    }

    [DxRealFact(Var)]
    public async Task StopsAtTheExportRowLimit_AndSaysWhichLimitItWas()
    {
        await using var capped = await RealExplorer.StartAsync(new RealExplorer.Setup
        {
            Language = DataExplorerLanguage.Json,
            Make = () => new MongoDataExplorerProvider(Url(), Database),
            Common = o => o.ExportMaxRows = 1200,
        });
        var res = await capped.Download(new { source = "ro", query = "db.it_big.find({}).sort({n: 1})", format = "ndjson" });
        Assert.Equal(HttpStatusCode.OK, res.Status);
        Assert.Equal("1200", res.Raw.Headers.GetValues("X-Qd-Export-Max-Rows").Single());
        Assert.Equal(1200, res.Text.Trim().Split('\n').Length);
    }

    [DxRealFact(Var)]
    public async Task RefusesToExportAStatementThatIsNotARead_OnTheWritableSourceToo()
    {
        var before = await Count("it_items");
        var res = await S.Download(new { source = "rw", query = "db.it_items.deleteMany({})", format = "csv" });
        Assert.Equal(HttpStatusCode.OK, res.Status);
        Assert.Contains("json", res.Raw.Content.Headers.ContentType!.MediaType);
        Assert.False(res.Body.GetProperty("success").GetBoolean());
        Assert.Equal("not_supported", res.Body.GetProperty("errorCode").GetString());
        Assert.Equal(before, await Count("it_items"));
    }
}
