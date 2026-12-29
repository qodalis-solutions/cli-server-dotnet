using System.Net;
using System.Text.Json;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Plugin.DataExplorer.Redis;
using StackExchange.Redis;

namespace Qodalis.Server.Tests.RealDatabases;

/// <summary>
/// The data explorer against a real Redis, through the routes (port of Node's <c>data-explorer-real-redis.test.ts</c>). Runs only when
/// <c>DX_IT_REDIS</c> holds a connection URL (for example <c>redis://127.0.0.1:16379</c>); uses the sample keys <c>greeting</c>, <c>counter</c>,
/// <c>session:9</c> (with a TTL), the hashes <c>user:1</c> and <c>user:2</c>, the list <c>queue:jobs</c>, the set <c>tags:popular</c>, the sorted
/// set <c>scores</c> and the stream <c>events</c>. Everything it creates is named <c>it_...</c> and is deleted at the end.
/// </summary>
[Collection("DataExplorerRealDatabases")]
public sealed class DataExplorerRealRedisTests : IAsyncLifetime
{
    private const string Var = "DX_IT_REDIS";
    private static readonly string[] Sample = ["counter", "events", "greeting", "queue:jobs", "scores", "session:9", "tags:popular", "user:1", "user:2"];
    private RealExplorer? _s;
    private ConnectionMultiplexer? _redis;
    private IDatabase Admin => _redis!.GetDatabase();

    private static string Url() => Environment.GetEnvironmentVariable(Var)!;

    private RealExplorer S => _s!;

    private async Task<List<string>> Mine()
    {
        var keys = new List<string>();
        var server = _redis!.GetServer(_redis.GetEndPoints()[0]);
        await foreach (var key in server.KeysAsync(pattern: "it_*", pageSize: 500)) keys.Add(key.ToString());
        return keys;
    }

    private async Task Wipe()
    {
        var keys = await Mine();
        if (keys.Count > 0) await Admin.KeyDeleteAsync(keys.Select(k => (RedisKey)k).ToArray());
    }

    public async Task InitializeAsync()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(Var))) return;
        var (host, port, _, _, _) = RealExplorer.ParseUrl(Url());
        _redis = await ConnectionMultiplexer.ConnectAsync(new ConfigurationOptions { EndPoints = { { host, port } }, AllowAdmin = true });
        await Wipe();
        await Admin.StringSetAsync("it_text", "plain value");
        await Admin.StringSetAsync("it_key with space", "spaced");
        await Admin.HashSetAsync("it_hash", Enumerable.Range(0, 2500).Select(i => new HashEntry($"f{i}", $"v{i}")).ToArray());
        await Admin.ListRightPushAsync("it_list", Enumerable.Range(0, 3500).Select(i => (RedisValue)$"item {i + 1}").ToArray());
        await Admin.SetAddAsync("it_set", Enumerable.Range(0, 1200).Select(i => (RedisValue)$"m{i}").ToArray());
        await Admin.SortedSetAddAsync("it_zset", Enumerable.Range(0, 1200).Select(i => new SortedSetEntry($"z{i}", i + 0.5)).ToArray());
        for (var i = 0; i < 600; i++) await Admin.StreamAddAsync("it_stream", [new NameValueEntry("n", i.ToString()), new NameValueEntry("tag", i % 2 == 1 ? "odd" : "even")]);
        await Admin.StringSetAsync("it_expiring", "soon", TimeSpan.FromSeconds(1000));
        _s = await RealExplorer.StartAsync(new RealExplorer.Setup
        {
            Language = DataExplorerLanguage.Redis,
            Make = () => new RedisDataExplorerProvider(Url()),
            Restricted = o =>
            {
                o.AllowedObjects = ["user:*", "greeting", "scores", "it_text", "it_expiring"];
                o.MaskColumns = ["score", "email"];
            },
        });
    }

    public async Task DisposeAsync()
    {
        if (_s != null) await _s.DisposeAsync();
        if (_redis != null)
        {
            try { await Wipe(); } catch (Exception) { }
            _redis.Dispose();
        }
    }

    private Task<DxResponse> Run(string source, string query, object? parameters = null, string? requestId = null, bool? confirmWrites = null, bool? confirmed = null) =>
        S.Run(source, query, parameters, requestId, confirmWrites, confirmed);

    private Task<DxResponse> Browse(string source, string obj, object? extra = null)
    {
        var body = new Dictionary<string, object?> { ["source"] = source, ["object"] = obj };
        if (extra != null) foreach (var p in JsonSerializer.SerializeToElement(extra).EnumerateObject()) body[p.Name] = p.Value;
        return S.Post("/objects/browse", body);
    }

    private static string Raw(JsonElement element, string property) => element.GetProperty(property).GetRawText();

    /// <summary>Every row of an object, following the cursor to the end.</summary>
    private async Task<(List<JsonElement> Rows, int Pages, string Columns)> BrowseAll(string source, string obj, int size)
    {
        var rows = new List<JsonElement>();
        string? cursor = null;
        var pages = 0;
        var columns = string.Empty;
        do
        {
            var res = (await Browse(source, obj, cursor == null ? new { size } : new { size, cursor })).Body;
            Assert.True(res.GetProperty("success").GetBoolean(), res.GetRawText());
            rows.AddRange(res.GetProperty("rows").EnumerateArray());
            columns = Raw(res, "columns");
            cursor = res.TryGetProperty("nextCursor", out var next) ? next.GetString() : null;
            pages++;
            Assert.True(pages < 200);
        }
        while (cursor != null);
        return (rows, pages, columns);
    }

    private static string Cell(JsonElement row, int i) => row[i].ValueKind == JsonValueKind.String ? row[i].GetString()! : row[i].GetRawText();

    private static Dictionary<string, string> Pairs(JsonElement rows) => rows.EnumerateArray().ToDictionary(r => Cell(r, 0), r => Cell(r, 1));

    // ── sources and objects ───────────────────────────────────────────

    [DxRealFact(Var)]
    public async Task DeclaresAKeyValueSourceWithItsCapabilities()
    {
        var res = await S.Get("/sources");
        var ro = res.Body.EnumerateArray().Single(x => x.GetProperty("name").GetString() == "ro");
        Assert.Equal("keyvalue", ro.GetProperty("kind").GetString());
        Assert.Equal("key", ro.GetProperty("terms").GetProperty("object").GetString());
        Assert.Equal("field", ro.GetProperty("terms").GetProperty("field").GetString());
        Assert.True(ro.GetProperty("readOnly").GetBoolean());
        var caps = ro.GetProperty("capabilities");
        Assert.Equal("cursor", caps.GetProperty("browse").GetString());
        Assert.Equal("request", caps.GetProperty("cancel").GetString());
        foreach (var name in new[] { "objects", "describe", "count" }) Assert.True(caps.GetProperty(name).GetBoolean(), name);
        foreach (var name in new[] { "browseSort", "explain", "parameters", "multipleResults" }) Assert.False(caps.GetProperty(name).GetBoolean(), name);
    }

    [DxRealFact(Var)]
    public async Task ListsKeysWithACursor_AndReachesTheEnd()
    {
        var seen = new List<string>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var res = (await S.Get($"/objects?source=ro&size=7{(cursor != null ? "&cursor=" + Uri.EscapeDataString(cursor) : string.Empty)}")).Body;
            Assert.True(res.GetProperty("items").GetArrayLength() <= 7);
            foreach (var item in res.GetProperty("items").EnumerateArray())
            {
                Assert.Equal("key", item.GetProperty("type").GetString());
                Assert.Equal(item.GetProperty("name").GetString(), item.GetProperty("label").GetString());
            }
            seen.AddRange(res.GetProperty("items").EnumerateArray().Select(o => o.GetProperty("name").GetString()!));
            cursor = res.TryGetProperty("nextCursor", out var next) ? next.GetString() : null;
            pages++;
            Assert.True(pages < 100);
        }
        while (cursor != null);
        Assert.Equal(seen.Count, seen.Distinct().Count());
        // session:9 of the sample data carries a TTL and may have expired since the database was seeded
        var present = new List<string>();
        foreach (var key in Sample) if (await Admin.KeyExistsAsync(key)) present.Add(key);
        Assert.Equal(present.Concat(await Mine()).OrderBy(k => k, StringComparer.Ordinal), seen.OrderBy(k => k, StringComparer.Ordinal));
        Assert.True(pages > 1);
    }

    [DxRealFact(Var)]
    public async Task ListsTheTypeOfEachKey_AndSearchesByQ()
    {
        var res = (await S.Get("/objects?source=ro&size=100&q=user")).Body;
        Assert.Equal("user:1=hash,user:2=hash", string.Join(",", res.GetProperty("items").EnumerateArray().Select(o => $"{o.GetProperty("name").GetString()}={o.GetProperty("subtype").GetString()}").OrderBy(x => x, StringComparer.Ordinal)));
        var types = new Dictionary<string, string>();
        string? cursor = null;
        do
        {
            var page = (await S.Get($"/objects?source=ro&size=100{(cursor != null ? "&cursor=" + Uri.EscapeDataString(cursor) : string.Empty)}")).Body;
            foreach (var o in page.GetProperty("items").EnumerateArray()) types[o.GetProperty("name").GetString()!] = o.GetProperty("subtype").GetString()!;
            cursor = page.TryGetProperty("nextCursor", out var next) ? next.GetString() : null;
        }
        while (cursor != null);
        Assert.Equal("string", types["greeting"]);
        Assert.Equal("list", types["queue:jobs"]);
        Assert.Equal("set", types["tags:popular"]);
        Assert.Equal("zset", types["scores"]);
        Assert.Equal("stream", types["events"]);
        Assert.Equal("hash", types["it_hash"]);
    }

    [DxRealFact(Var)]
    public async Task DescribesAKeyOfEachKind_WithTypeTtlEncodingMemoryAndLength()
    {
        static string? Prop(JsonElement res, string name) => res.GetProperty("properties").EnumerateArray().FirstOrDefault(p => p.GetProperty("name").GetString() == name).ValueKind == JsonValueKind.Undefined
            ? null : res.GetProperty("properties").EnumerateArray().First(p => p.GetProperty("name").GetString() == name).GetProperty("value").GetString();
        var hash = (await S.Get("/objects/describe?source=ro&object=user:1")).Body;
        Assert.Equal("user:1", hash.GetProperty("object").GetProperty("name").GetString());
        Assert.Equal("hash", hash.GetProperty("object").GetProperty("subtype").GetString());
        Assert.Equal("hash", Prop(hash, "type"));
        Assert.Equal("3", Prop(hash, "length"));
        Assert.Equal("no expiry", Prop(hash, "ttl"));
        Assert.False(string.IsNullOrEmpty(Prop(hash, "encoding")));
        Assert.Matches(@"^\d+ bytes$", Prop(hash, "memory"));
        Assert.Equal("field,value", string.Join(",", hash.GetProperty("fields").EnumerateArray().Select(f => f.GetProperty("name").GetString())));
        var session = (await S.Get("/objects/describe?source=ro&object=it_expiring")).Body;
        Assert.Matches(@"^\d+ s$", Prop(session, "ttl"));
        foreach (var (key, type, length) in new[] { ("queue:jobs", "list", "3"), ("tags:popular", "set", "3"), ("scores", "zset", "3"), ("events", "stream", "2"), ("greeting", "string", "11") })
        {
            var res = (await S.Get($"/objects/describe?source=ro&object={Uri.EscapeDataString(key)}")).Body;
            Assert.Equal(type, Prop(res, "type"));
            Assert.Equal(length, Prop(res, "length"));
        }
    }

    [DxRealFact(Var)]
    public async Task DescribesAKeyWhoseNameHasASpace()
    {
        var res = (await S.Get("/objects/describe?source=ro&object=" + Uri.EscapeDataString("it_key with space"))).Body;
        Assert.Equal("it_key with space", res.GetProperty("object").GetProperty("name").GetString());
    }

    [DxRealFact(Var)]
    public async Task Answers404UnknownObject_ForAKeyThatDoesNotExist()
    {
        foreach (var name in new[] { "nope", "user:*", "user:1 user:2" })
        {
            var res = await S.Get("/objects/describe?source=ro&object=" + Uri.EscapeDataString(name));
            Assert.Equal(HttpStatusCode.NotFound, res.Status);
            Assert.Equal("unknown_object", res.Body.GetProperty("errorCode").GetString());
        }
    }

    // ── browse and count ──────────────────────────────────────────────

    [DxRealFact(Var)]
    public async Task BrowsesAString()
    {
        var res = (await Browse("ro", "greeting")).Body;
        Assert.True(res.GetProperty("success").GetBoolean());
        Assert.Equal("[\"value\"]", Raw(res, "columns"));
        Assert.Equal("[[\"hello world\"]]", Raw(res, "rows"));
        Assert.False(res.GetProperty("truncated").GetBoolean());
        Assert.False(res.TryGetProperty("nextCursor", out _));
    }

    [DxRealFact(Var)]
    public async Task BrowsesAHashWithACursorToTheEnd()
    {
        var (rows, _, columns) = await BrowseAll("ro", "it_hash", 200);
        Assert.Equal("[\"field\",\"value\"]", columns);
        Assert.Equal(2500, rows.Count);
        var map = rows.ToDictionary(r => Cell(r, 0), r => Cell(r, 1));
        Assert.Equal(Enumerable.Range(0, 2500).ToDictionary(i => $"f{i}", i => $"v{i}"), map);
    }

    [DxRealFact(Var)]
    public async Task BrowsesAListInOrderWithACursorToTheEnd()
    {
        var (rows, pages, columns) = await BrowseAll("ro", "it_list", 200);
        Assert.Equal("[\"index\",\"value\"]", columns);
        Assert.Equal(18, pages);
        Assert.Equal(3500, rows.Count);
        Assert.Equal("[0,\"item 1\"]", rows[0].GetRawText());
        Assert.Equal("[3499,\"item 3500\"]", rows[3499].GetRawText());
    }

    [DxRealFact(Var)]
    public async Task BrowsesASetAndASortedSetToTheEnd()
    {
        var set = await BrowseAll("ro", "it_set", 100);
        Assert.Equal(Enumerable.Range(0, 1200).Select(i => $"m{i}").ToHashSet(), set.Rows.Select(r => Cell(r, 0)).ToHashSet());
        var zset = await BrowseAll("ro", "it_zset", 100);
        Assert.Equal("[\"member\",\"score\"]", zset.Columns);
        Assert.Equal(1200, zset.Rows.Count);
        Assert.Equal("[\"z7\",7.5]", zset.Rows.Single(r => Cell(r, 0) == "z7").GetRawText());
    }

    [DxRealFact(Var)]
    public async Task BrowsesAStreamInIdOrderWithACursorToTheEnd()
    {
        var (rows, _, columns) = await BrowseAll("ro", "it_stream", 100);
        Assert.Equal("[\"id\",\"field\",\"value\"]", columns);
        var ids = rows.Select(r => Cell(r, 0)).Distinct().ToList();
        Assert.Equal(600, ids.Count);
        for (var i = 1; i < ids.Count; i++) Assert.True(System.Numerics.BigInteger.Parse(ids[i].Replace("-", "")) > System.Numerics.BigInteger.Parse(ids[i - 1].Replace("-", "")));
        Assert.Equal(300, rows.Count(r => Cell(r, 1) == "tag" && Cell(r, 2) == "odd"));
        var small = (await Browse("ro", "events")).Body;
        Assert.All(small.GetProperty("rows").EnumerateArray(), r => Assert.Matches(@"^\d+-\d+$", r[0].GetString()));
    }

    [DxRealFact(Var)]
    public async Task BrowsesTheSampleKeysOfEveryType()
    {
        Assert.Equal("[[0,\"job1\"],[1,\"job2\"],[2,\"job3\"]]", Raw((await Browse("ro", "queue:jobs")).Body, "rows"));
        Assert.Equal("mongo,postgres,redis", string.Join(",", (await Browse("ro", "tags:popular")).Body.GetProperty("rows").EnumerateArray().Select(r => r[0].GetString()).OrderBy(m => m, StringComparer.Ordinal)));
        Assert.Equal(new Dictionary<string, string> { ["ana"] = "10", ["carol"] = "17", ["bob"] = "25" }, Pairs((await Browse("ro", "scores")).Body.GetProperty("rows")));
        Assert.Equal(new Dictionary<string, string> { ["name"] = "Ana", ["email"] = "ana@example.com", ["age"] = "31" }, Pairs((await Browse("ro", "user:1")).Body.GetProperty("rows")));
    }

    [DxRealFact(Var)]
    public async Task BrowsesAKeyWhoseNameHasASpace() =>
        Assert.Equal("[[\"spaced\"]]", Raw((await Browse("ro", "it_key with space")).Body, "rows"));

    [DxRealFact(Var)]
    public async Task CountsEachType_NeverAsAnEstimate()
    {
        foreach (var (key, expected) in new[] { ("it_hash", 2500), ("it_list", 3500), ("it_set", 1200), ("it_zset", 1200), ("it_stream", 600), ("greeting", 1) })
        {
            var body = (await S.Post("/objects/count", new { source = "ro", @object = key })).Body;
            Assert.Equal(key, body.GetProperty("object").GetString());
            Assert.Equal(expected, body.GetProperty("count").GetInt32());
            Assert.False(body.GetProperty("estimated").GetBoolean());
        }
    }

    [DxRealFact(Var)]
    public async Task AnswersUnknownObject_ForAKeyThatDoesNotExist_AndRefusesACursorThatIsNotOne()
    {
        var missing = await Browse("ro", "nope");
        Assert.Equal(HttpStatusCode.NotFound, missing.Status);
        Assert.Equal("unknown_object", missing.Body.GetProperty("errorCode").GetString());
        Assert.False((await Browse("ro", "it_hash", new { cursor = "0; FLUSHALL" })).Body.GetProperty("success").GetBoolean());
        Assert.True(await Admin.KeyExistsAsync("it_hash"));
    }

    // ── execute ───────────────────────────────────────────────────────

    [DxRealFact(Var)]
    public async Task RunsReadsOfEveryType()
    {
        Assert.Equal("[[\"greeting\",\"hello world\"]]", Raw((await Run("ro", "GET greeting")).FirstSet, "rows"));
        Assert.Equal(new Dictionary<string, string> { ["name"] = "Ana", ["email"] = "ana@example.com", ["age"] = "31" }, Pairs((await Run("ro", "HGETALL user:1")).FirstSet.GetProperty("rows")));
        Assert.Equal("job1,job2,job3", string.Join(",", (await Run("ro", "LRANGE queue:jobs 0 -1")).FirstSet.GetProperty("rows").EnumerateArray().Select(r => r[r.GetArrayLength() - 1].GetString())));
        Assert.Equal(3, (await Run("ro", "SMEMBERS tags:popular")).FirstSet.GetProperty("rows").GetArrayLength());
        Assert.Equal("[[\"ana\",10],[\"carol\",17],[\"bob\",25]]", Raw((await Run("ro", "ZRANGE scores 0 -1 WITHSCORES")).FirstSet, "rows"));
        Assert.True((await Run("ro", "XRANGE events - +")).FirstSet.GetProperty("rows").GetArrayLength() >= 2);
        var dbsize = (await Run("ro", "DBSIZE")).FirstSet.GetProperty("rows");
        Assert.Equal("dbsize", dbsize[0][0].GetString());
        Assert.Equal(JsonValueKind.Number, dbsize[0][1].ValueKind);
        Assert.True((await Run("ro", "TTL it_expiring")).FirstSet.GetProperty("rows")[0][1].GetInt32() > 0);
        Assert.Equal("[[\"nope\",null]]", Raw((await Run("ro", "GET nope")).FirstSet, "rows"));
    }

    [DxRealFact(Var)]
    public async Task KeepsA64BitIntegerReplyExact()
    {
        await Admin.StringSetAsync("it_n", "9007199254740992");
        var res = (await Run("rw", "INCR it_n")).FirstSet;
        Assert.Equal("[[\"it_n\",\"9007199254740993\"]]", Raw(res, "rows"));
        Assert.Equal("9007199254740993", (string?)await Admin.StringGetAsync("it_n"));
        Assert.Equal("[[\"it_n\",\"9007199254740993\"]]", Raw((await Run("ro", "GET it_n")).FirstSet, "rows"));
    }

    [DxRealFact(Var)]
    public async Task CarriesBinaryValuesAsBytes_NotAsABrokenString()
    {
        await Admin.StringSetAsync("it_bin", new byte[] { 0xde, 0xad, 0xbe, 0xef });
        Assert.Equal("[[\"it_bin\",{\"$binary\":\"3q2+7w==\",\"size\":4}]]", Raw((await Run("ro", "GET it_bin")).FirstSet, "rows"));
        Assert.Equal("[[{\"$binary\":\"3q2+7w==\",\"size\":4}]]", Raw((await Browse("ro", "it_bin")).Body, "rows"));
    }

    [DxRealFact(Var)]
    public async Task KeepsMultiByteTextAsText()
    {
        await Admin.StringSetAsync("it_utf", "zażółć 日本語 🙂");
        Assert.Equal("zażółć 日本語 🙂", (await Run("ro", "GET it_utf")).FirstSet.GetProperty("rows")[0][1].GetString());
    }

    [DxRealFact(Var)]
    public async Task RefusesSeveralCommandsInOneRequest()
    {
        var res = (await Run("ro", "GET greeting; GET counter")).Body;
        Assert.DoesNotContain("hello world", res.GetRawText());
    }

    [DxRealFact(Var)]
    public async Task RefusesTheCommandsThatActOnTheWholeServerOrRunCode_EvenOnTheWritableSource()
    {
        foreach (var query in new[] { "FLUSHALL", "FLUSHDB", "CONFIG GET *", "DEBUG SLEEP 0", "EVAL 'return 1' 0", "SHUTDOWN", "KEYS" })
            Assert.False((await Run("rw", query)).Body.GetProperty("success").GetBoolean(), query);
        Assert.True(await Admin.ExecuteAsync("DBSIZE") is { } size && (long)size > 9);
    }

    [DxRealFact(Var)]
    public async Task CutsALongReplyAtMaxRows()
    {
        var set = (await Run("ro", "LRANGE it_list 0 -1")).FirstSet;
        Assert.Equal(1000, set.GetProperty("rowCount").GetInt32());
        Assert.True(set.GetProperty("truncated").GetBoolean());
    }

    // ── writes ────────────────────────────────────────────────────────

    [DxRealFact(Var)]
    public async Task WritesStringsHashesListsAndDeletes_WithTheCommandsTheSourceAllows()
    {
        Assert.True((await Run("rw", "SET it_w1 hello")).Body.GetProperty("success").GetBoolean());
        Assert.Equal("hello", (string?)await Admin.StringGetAsync("it_w1"));
        await Run("rw", "HSET it_w2 a 1 b 2");
        Assert.Equal("a=1,b=2", string.Join(",", (await Admin.HashGetAllAsync("it_w2")).OrderBy(e => e.Name.ToString(), StringComparer.Ordinal).Select(e => $"{e.Name}={e.Value}")));
        await Run("rw", "RPUSH it_w3 x y z");
        Assert.Equal("x,y,z", string.Join(",", await Admin.ListRangeAsync("it_w3", 0, -1)));
        var del = (await Run("rw", "DEL it_w1 it_w2 it_w3")).Body;
        Assert.True(del.GetProperty("success").GetBoolean());
        Assert.Equal(0, await Admin.KeyDeleteAsync(["it_w1", "it_w2", "it_w3"]));
    }

    [DxRealFact(Var)]
    public async Task AsksForConfirmation_ThenRunsTheConfirmedRequest()
    {
        await Admin.StringSetAsync("it_conf", "x");
        var first = (await Run("rw", "DEL it_conf", confirmWrites: true)).Body;
        Assert.False(first.GetProperty("success").GetBoolean());
        Assert.Equal("confirmation_required", first.GetProperty("errorCode").GetString());
        Assert.Equal(JsonValueKind.String, first.GetProperty("confirmation").GetProperty("statements")[0].GetProperty("kind").ValueKind);
        Assert.True(await Admin.KeyExistsAsync("it_conf"));
        var second = (await Run("rw", "DEL it_conf", confirmWrites: true, confirmed: true)).Body;
        Assert.True(second.GetProperty("success").GetBoolean());
        Assert.False(await Admin.KeyExistsAsync("it_conf"));
    }

    [DxRealFact(Var)]
    public async Task RefusesAWriteOnTheReadOnlySource_AndLeavesTheDataAlone()
    {
        foreach (var query in new[] { "SET it_text changed", "DEL it_text", "HSET it_hash f0 changed", "EXPIRE it_text 1", "RPUSH it_list x" })
        {
            var res = (await Run("ro", query)).Body;
            Assert.False(res.GetProperty("success").GetBoolean(), query);
            Assert.Equal("read_only", res.GetProperty("errorCode").GetString());
        }
        Assert.Equal("plain value", (string?)await Admin.StringGetAsync("it_text"));
        Assert.Equal(3500, await Admin.ListLengthAsync("it_list"));
        Assert.Equal("v0", (string?)await Admin.HashGetAsync("it_hash", "f0"));
    }

    // ── policy ────────────────────────────────────────────────────────

    [DxRealFact(Var)]
    public async Task ListsAndDescribesOnlyTheAllowedKeys()
    {
        var seen = new List<string>();
        string? cursor = null;
        do
        {
            var res = (await S.Get($"/objects?source=restricted&size=50{(cursor != null ? "&cursor=" + Uri.EscapeDataString(cursor) : string.Empty)}")).Body;
            seen.AddRange(res.GetProperty("items").EnumerateArray().Select(o => o.GetProperty("name").GetString()!));
            cursor = res.TryGetProperty("nextCursor", out var next) ? next.GetString() : null;
        }
        while (cursor != null);
        Assert.Equal("greeting,it_expiring,it_text,scores,user:1,user:2", string.Join(",", seen.OrderBy(k => k, StringComparer.Ordinal)));
        Assert.Equal(HttpStatusCode.NotFound, (await S.Get("/objects/describe?source=restricted&object=counter")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Browse("restricted", "counter")).Status);
    }

    [DxRealFact(Var)]
    public async Task RefusesACommandOnAKeyOutsideAllowedObjects()
    {
        foreach (var query in new[] { "GET counter", "HGETALL it_hash", "MGET greeting counter", "SCAN 0 MATCH *", "KEYS *" })
            Assert.False((await Run("restricted", query)).Body.GetProperty("success").GetBoolean(), query);
        Assert.Equal("object_not_allowed", (await Run("restricted", "GET counter")).Body.GetProperty("errorCode").GetString());
        Assert.True((await Run("restricted", "GET greeting")).Body.GetProperty("success").GetBoolean());
    }

    [DxRealFact(Var)]
    public async Task MasksTheColumnInBrowseAndExecute()
    {
        var res = (await Browse("restricted", "scores")).Body;
        Assert.Equal("[\"member\",\"score\"]", Raw(res, "columns"));
        Assert.Equal("***,***,***", string.Join(",", res.GetProperty("rows").EnumerateArray().Select(r => r[1].GetString())));
        var exec = (await Run("restricted", "ZRANGE scores 0 -1 WITHSCORES")).FirstSet;
        Assert.Equal("***,***,***", string.Join(",", exec.GetProperty("rows").EnumerateArray().Select(r => r[1].GetString())));
        Assert.Equal("ana,carol,bob", string.Join(",", exec.GetProperty("rows").EnumerateArray().Select(r => r[0].GetString())));
    }

    // ── explain ───────────────────────────────────────────────────────

    [DxRealFact(Var)]
    public async Task ExplainIsNotSupportedByThisSource()
    {
        var res = (await S.Post("/explain", new { source = "ro", query = "GET greeting" })).Body;
        Assert.False(res.GetProperty("success").GetBoolean());
        Assert.Equal("not_supported", res.GetProperty("errorCode").GetString());
    }

    // ── cancel and timeout ────────────────────────────────────────────

    [DxRealFact(Var)]
    public async Task Answers404ForARequestIdThatIsNotRunning() =>
        Assert.Equal(HttpStatusCode.NotFound, (await S.Post("/cancel", new { requestId = RealExplorer.Rid("none") })).Status);

    [DxRealFact(Var)]
    public async Task ALongReplyDoesNotHoldAConnectionAfterTheAnswer()
    {
        await Run("ro", "LRANGE it_list 0 -1");
        await Task.Delay(300);
        var clients = (string?)await Admin.ExecuteAsync("CLIENT", "LIST") ?? string.Empty;
        Assert.Equal(0, clients.Split('\n').Count(l => System.Text.RegularExpressions.Regex.IsMatch(l, "cmd=(lrange|scan|type)") && !l.Contains("cmd=client")));
    }

    // ── export ────────────────────────────────────────────────────────

    [DxRealFact(Var)]
    public async Task ExportsAQueryAsCsvJsonAndNdjson_MoreRowsThanOneChunk()
    {
        await using var capped = await RealExplorer.StartAsync(new RealExplorer.Setup
        {
            Language = DataExplorerLanguage.Redis,
            Make = () => new RedisDataExplorerProvider(Url()),
            Common = o => o.MaxRows = 5000,
        });
        const string query = "LRANGE it_list 0 -1";
        var csv = await capped.Download(new { source = "ro", query, format = "csv" });
        Assert.Equal(HttpStatusCode.OK, csv.Status);
        Assert.Contains("csv", csv.Raw.Content.Headers.ContentType!.MediaType);
        var lines = csv.Text.TrimStart('﻿').Trim().Split("\r\n");
        Assert.Equal(3501, lines.Length);
        Assert.EndsWith("item 3500", lines[3500]);
        var json = JsonSerializer.Deserialize<JsonElement>((await capped.Download(new { source = "ro", query, format = "json" })).Bytes);
        Assert.Equal(3500, json.GetArrayLength());
        Assert.Equal(3500, (await capped.Download(new { source = "ro", query, format = "ndjson" })).Text.Trim().Split('\n').Length);
    }

    [DxRealFact(Var)]
    public async Task ExportsAWholeKey()
    {
        var res = await S.Download(new { source = "ro", @object = "it_hash", format = "ndjson" });
        Assert.Equal(HttpStatusCode.OK, res.Status);
        Assert.True(res.Text.Trim().Split('\n').Length > 0);
    }

    [DxRealFact(Var)]
    public async Task StopsAtTheExportRowLimit_AndSaysWhichLimitItWas()
    {
        await using var capped = await RealExplorer.StartAsync(new RealExplorer.Setup
        {
            Language = DataExplorerLanguage.Redis,
            Make = () => new RedisDataExplorerProvider(Url()),
            Common = o =>
            {
                o.ExportMaxRows = 1200;
                o.MaxRows = 5000;
            },
        });
        var res = await capped.Download(new { source = "ro", query = "LRANGE it_list 0 -1", format = "ndjson" });
        Assert.Equal(HttpStatusCode.OK, res.Status);
        Assert.Equal("1200", res.Raw.Headers.GetValues("X-Qd-Export-Max-Rows").Single());
        Assert.Equal(1200, res.Text.Trim().Split('\n').Length);
    }

    [DxRealFact(Var)]
    public async Task RefusesToExportACommandThatIsNotARead_OnTheWritableSourceToo()
    {
        var res = await S.Download(new { source = "rw", query = "DEL it_text", format = "csv" });
        Assert.Equal(HttpStatusCode.OK, res.Status);
        Assert.Contains("json", res.Raw.Content.Headers.ContentType!.MediaType);
        Assert.False(res.Body.GetProperty("success").GetBoolean());
        Assert.Equal("not_supported", res.Body.GetProperty("errorCode").GetString());
        Assert.True(await Admin.KeyExistsAsync("it_text"));
    }
}
