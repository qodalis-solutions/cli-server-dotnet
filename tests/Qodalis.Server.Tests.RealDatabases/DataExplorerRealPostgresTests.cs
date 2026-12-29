using System.Net;
using System.Text.Json;
using Npgsql;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Plugin.DataExplorer.Postgres;

namespace Qodalis.Server.Tests.RealDatabases;

/// <summary>
/// The data explorer against a real PostgreSQL, through the routes (port of Node's <c>data-explorer-real-postgres.test.ts</c>). Runs only
/// when <c>DX_IT_POSTGRES</c> holds a connection URL (for example <c>postgres://user:password@localhost:5432/postgres</c>); needs the sample
/// objects <c>public.customers</c> (a bigint <c>big</c> above 2^53, a numeric <c>balance</c>), <c>sales.orders</c> (jsonb <c>meta</c>, a foreign
/// key to customers), <c>public."order items"</c> (bytea) and the view <c>paid_orders</c>. Everything it creates is named <c>it_...</c> and is
/// dropped at the end.
/// </summary>
[Collection("DataExplorerRealDatabases")]
public sealed class DataExplorerRealPostgresTests : IAsyncLifetime
{
    private const string Var = "DX_IT_POSTGRES";
    private RealExplorer? _s;
    private NpgsqlConnection? _admin;

    private static string Connection()
    {
        var (host, port, user, password, database) = RealExplorer.ParseUrl(Environment.GetEnvironmentVariable(Var)!);
        return new NpgsqlConnectionStringBuilder { Host = host, Port = port, Username = user, Password = password, Database = database }.ToString();
    }

    private RealExplorer S => _s!;

    /// <summary>Runs SQL on the database directly (setup, read-back and inspection; never through the explorer).</summary>
    private async Task<List<object?[]>> Sql(string text, params object[] values)
    {
        await using var command = new NpgsqlCommand(text, _admin);
        foreach (var value in values) command.Parameters.Add(new NpgsqlParameter { Value = value });
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<object?[]>();
        while (await reader.ReadAsync())
        {
            var row = new object?[reader.FieldCount];
            reader.GetValues(row!);
            rows.Add(row.Select(v => v is DBNull ? null : v).ToArray());
        }
        return rows;
    }

    private async Task<int> Count(string table) => Convert.ToInt32((await Sql($"SELECT count(*)::int FROM {table}"))[0][0]);

    public async Task InitializeAsync()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(Var))) return;
        _admin = new NpgsqlConnection(Connection());
        await _admin.OpenAsync();
        await Sql("DROP TABLE IF EXISTS public.it_items, public.it_big, public.it_log");
        await Sql("CREATE TABLE public.it_items (id serial PRIMARY KEY, label text, qty int)");
        await Sql("INSERT INTO public.it_items (label, qty) SELECT 'row ' || g, g FROM generate_series(1, 5) g");
        await Sql("CREATE TABLE public.it_big (id int PRIMARY KEY, label text)");
        await Sql("INSERT INTO public.it_big SELECT g, 'big ' || g FROM generate_series(1, 3500) g");
        await Sql("ANALYZE public.it_big");
        _s = await RealExplorer.StartAsync(new RealExplorer.Setup
        {
            Language = DataExplorerLanguage.Sql,
            Dialect = DataExplorerDialect.Postgres,
            Make = () => new PostgresDataExplorerProvider(Connection()),
            Restricted = o =>
            {
                o.AllowedObjects = ["customers", "public.customers", "it_items", "public.it_items"];
                o.MaskColumns = ["email"];
                o.DropColumns = ["balance"];
            },
        });
    }

    public async Task DisposeAsync()
    {
        if (_s != null) await _s.DisposeAsync();
        if (_admin != null)
        {
            try { await Sql("DROP TABLE IF EXISTS public.it_items, public.it_big, public.it_log, public.it_created"); } catch (Exception) { }
            await _admin.DisposeAsync();
        }
        NpgsqlConnection.ClearAllPools();
    }

    private Task<DxResponse> Run(string source, string query, object? parameters = null, string? requestId = null, bool? confirmWrites = null, bool? confirmed = null) =>
        S.Run(source, query, parameters, requestId, confirmWrites, confirmed);

    private static string Raw(JsonElement element, string property) => element.GetProperty(property).GetRawText();

    private static string Names(JsonElement items) => string.Join(",", items.EnumerateArray().Select(i => i.GetProperty("name").GetString()));

    // ── sources and objects ───────────────────────────────────────────

    [DxRealFact(Var)]
    public async Task DeclaresARelationalSourceWithItsCapabilities()
    {
        var res = await S.Get("/sources");
        Assert.Equal(HttpStatusCode.OK, res.Status);
        var ro = res.Body.EnumerateArray().Single(x => x.GetProperty("name").GetString() == "ro");
        Assert.Equal("relational", ro.GetProperty("kind").GetString());
        Assert.Equal("table", ro.GetProperty("terms").GetProperty("object").GetString());
        Assert.Equal("column", ro.GetProperty("terms").GetProperty("field").GetString());
        Assert.Equal("schema", ro.GetProperty("terms").GetProperty("namespace").GetString());
        Assert.True(ro.GetProperty("readOnly").GetBoolean());
        Assert.Equal(1000, ro.GetProperty("maxRows").GetInt32());
        var caps = ro.GetProperty("capabilities");
        Assert.Equal("page", caps.GetProperty("browse").GetString());
        Assert.Equal("database", caps.GetProperty("cancel").GetString());
        foreach (var name in new[] { "objects", "describe", "browseSort", "count", "explain", "parameters", "multipleResults" }) Assert.True(caps.GetProperty(name).GetBoolean(), name);
        Assert.False(res.Body.EnumerateArray().Single(x => x.GetProperty("name").GetString() == "rw").GetProperty("readOnly").GetBoolean());
    }

    [DxRealFact(Var)]
    public async Task ListsObjectsWithNamespaces_PagesThemAndSearchesByQ()
    {
        var all = (await S.Get("/objects?source=ro&size=100")).Body;
        var items = all.GetProperty("items").EnumerateArray().ToList();
        var names = items.Select(o => $"{o.GetProperty("namespace").GetString()}.{o.GetProperty("name").GetString()}").ToList();
        Assert.Contains("public.customers", names);
        Assert.Contains("public.order items", names);
        Assert.Contains("public.paid_orders", names);
        Assert.Equal("view", items.Single(o => o.GetProperty("name").GetString() == "paid_orders").GetProperty("type").GetString());
        Assert.Contains(items, o => o.GetProperty("label").GetString() == "orders" && o.GetProperty("namespace").GetString() == "sales");
        Assert.True(all.GetProperty("total").GetInt32() >= 5);
        var p1 = (await S.Get("/objects?source=ro&size=2&page=1")).Body;
        var p2 = (await S.Get("/objects?source=ro&size=2&page=2")).Body;
        Assert.Equal(2, p1.GetProperty("items").GetArrayLength());
        Assert.Equal(2, p2.GetProperty("items").GetArrayLength());
        Assert.NotEqual(p1.GetProperty("items")[0].GetProperty("name").GetString(), p2.GetProperty("items")[0].GetProperty("name").GetString());
        Assert.Equal(all.GetProperty("total").GetInt32(), p1.GetProperty("total").GetInt32());
        var search = (await S.Get("/objects?source=ro&q=order")).Body.GetProperty("items").EnumerateArray().ToList();
        Assert.All(search, o => Assert.Contains("order", o.GetProperty("name").GetString(), StringComparison.OrdinalIgnoreCase));
        Assert.True(search.Count >= 3);
        var sales = (await S.Get("/objects?source=ro&namespace=sales")).Body.GetProperty("items").EnumerateArray().ToList();
        Assert.True(sales.Count >= 1);
        Assert.All(sales, o => Assert.Equal("sales", o.GetProperty("namespace").GetString()));
    }

    [DxRealFact(Var)]
    public async Task DescribesATable_Columns_Keys_Indexes_Properties()
    {
        var res = await S.Get("/objects/describe?source=ro&object=customers");
        Assert.Equal(HttpStatusCode.OK, res.Status);
        var fields = res.Body.GetProperty("fields").EnumerateArray().ToDictionary(f => f.GetProperty("name").GetString()!);
        Assert.Equal("integer", fields["id"].GetProperty("type").GetString());
        Assert.False(fields["id"].GetProperty("nullable").GetBoolean());
        Assert.Equal("primary", fields["id"].GetProperty("key").GetString());
        Assert.Equal("bigint", fields["big"].GetProperty("type").GetString());
        Assert.Contains("numeric", fields["balance"].GetProperty("type").GetString());
        Assert.Contains(res.Body.GetProperty("indexes").EnumerateArray(), i => i.GetProperty("primary").GetBoolean() && string.Join(",", i.GetProperty("fields").EnumerateArray().Select(f => f.GetString())) == "id");
        Assert.True(res.Body.GetProperty("sample").GetProperty("rows").GetArrayLength() > 0);
        Assert.Equal("table", res.Body.GetProperty("properties").EnumerateArray().First().GetProperty("value").GetString());
    }

    [DxRealFact(Var)]
    public async Task DescribesASchemaQualifiedTable_WithItsForeignKeyAndIndex()
    {
        var res = await S.Get("/objects/describe?source=ro&object=sales.orders");
        Assert.Equal(HttpStatusCode.OK, res.Status);
        Assert.Equal("sales.orders", res.Body.GetProperty("object").GetProperty("name").GetString());
        Assert.Equal("sales", res.Body.GetProperty("object").GetProperty("namespace").GetString());
        var fields = res.Body.GetProperty("fields").EnumerateArray().ToList();
        Assert.Equal("jsonb", fields.Single(f => f.GetProperty("name").GetString() == "meta").GetProperty("type").GetString());
        Assert.Equal("foreign", fields.Single(f => f.GetProperty("name").GetString() == "customer_id").GetProperty("key").GetString());
        var references = res.Body.GetProperty("references").EnumerateArray().ToList();
        Assert.Single(references);
        Assert.Equal("[\"customer_id\"]", Raw(references[0], "fields"));
        Assert.Equal("[\"id\"]", Raw(references[0], "referencedFields"));
        Assert.Contains("customers", references[0].GetProperty("object").GetString());
        Assert.True(res.Body.GetProperty("indexes").GetArrayLength() >= 2);
    }

    [DxRealFact(Var)]
    public async Task DescribesATableWhoseNameHasASpace()
    {
        var res = await S.Get("/objects/describe?source=ro&object=" + Uri.EscapeDataString("order items"));
        Assert.Equal(HttpStatusCode.OK, res.Status);
        var fields = res.Body.GetProperty("fields").EnumerateArray().ToList();
        Assert.Equal("id,order_id,sku,qty,payload", string.Join(",", fields.Select(f => f.GetProperty("name").GetString())));
        Assert.Equal("bytea", fields.Single(f => f.GetProperty("name").GetString() == "payload").GetProperty("type").GetString());
    }

    [DxRealFact(Var)]
    public async Task DescribesAView()
    {
        var res = await S.Get("/objects/describe?source=ro&object=paid_orders");
        Assert.Equal(HttpStatusCode.OK, res.Status);
        Assert.Equal("view", res.Body.GetProperty("object").GetProperty("type").GetString());
    }

    [DxRealFact(Var)]
    public async Task Answers404UnknownObject_ForAnObjectThatDoesNotExistOrIsNotAPlainName()
    {
        foreach (var name in new[] { "nope", "public.nope", "customers\"; DROP TABLE x; --" })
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
        Assert.Equal(250, p1.GetProperty("total").GetInt32());
        Assert.Equal("[\"id\",\"name\",\"email\",\"created_at\",\"balance\",\"big\"]", Raw(p1, "columns"));
        var p3 = (await S.Post("/objects/browse", new { source = "ro", @object = "customers", page = 3, size = 100 })).Body;
        Assert.Equal(50, p3.GetProperty("rowCount").GetInt32());
        var count = (await S.Post("/objects/count", new { source = "ro", @object = "customers" })).Body;
        Assert.Equal("customers", count.GetProperty("object").GetString());
        Assert.Equal(250, count.GetProperty("count").GetInt32());
        Assert.False(count.GetProperty("estimated").GetBoolean());
    }

    [DxRealFact(Var)]
    public async Task SortsAscendingAndDescending_OnADescribedFieldOnly()
    {
        var asc = (await S.Post("/objects/browse", new { source = "ro", @object = "customers", size = 3, sort = new { field = "id" } })).Body;
        var desc = (await S.Post("/objects/browse", new { source = "ro", @object = "customers", size = 3, sort = new { field = "id", descending = true } })).Body;
        Assert.Equal("[1,2,3]", string.Concat("[", string.Join(",", asc.GetProperty("rows").EnumerateArray().Select(r => r[0].GetRawText())), "]"));
        Assert.Equal("[250,249,248]", string.Concat("[", string.Join(",", desc.GetProperty("rows").EnumerateArray().Select(r => r[0].GetRawText())), "]"));
        var bad = (await S.Post("/objects/browse", new { source = "ro", @object = "customers", sort = new { field = "id; DROP TABLE x" } })).Body;
        Assert.False(bad.GetProperty("success").GetBoolean());
    }

    [DxRealFact(Var)]
    public async Task ReturnsOnlyTheFieldsTheSourceDoesNotDrop()
    {
        var res = (await S.Post("/objects/browse", new { source = "restricted", @object = "customers", size = 2 })).Body;
        Assert.Equal("[\"id\",\"name\",\"email\",\"created_at\",\"big\"]", Raw(res, "columns"));
        Assert.Equal(5, res.GetProperty("rows")[0].GetArrayLength());
        var described = (await S.Get("/objects/describe?source=restricted&object=customers")).Body;
        Assert.DoesNotContain("balance", described.GetProperty("fields").EnumerateArray().Select(f => f.GetProperty("name").GetString()));
        // a dropped column is removed from results, not refused
        var executed = (await Run("restricted", "SELECT id, balance FROM customers ORDER BY id LIMIT 1")).FirstSet;
        Assert.Equal("[\"id\"]", Raw(executed, "columns"));
        Assert.Equal("[[1]]", Raw(executed, "rows"));
    }

    [DxRealFact(Var)]
    public async Task BrowsesANameWithASpace_AndASchemaQualifiedOne()
    {
        var items = (await S.Post("/objects/browse", new { source = "ro", @object = "order items", size = 5 })).Body;
        Assert.True(items.GetProperty("success").GetBoolean());
        var columns = items.GetProperty("columns").EnumerateArray().Select(c => c.GetString()).ToList();
        Assert.Contains("payload", columns);
        var payload = items.GetProperty("rows")[0][columns.IndexOf("payload")];
        Assert.Equal(JsonValueKind.String, payload.GetProperty("$binary").ValueKind);
        Assert.Equal(JsonValueKind.Number, payload.GetProperty("size").ValueKind);
        var orders = (await S.Post("/objects/browse", new { source = "ro", @object = "sales.orders", size = 3 })).Body;
        Assert.Equal(3, orders.GetProperty("rows").GetArrayLength());
        var metaIndex = orders.GetProperty("columns").EnumerateArray().Select(c => c.GetString()).ToList().IndexOf("meta");
        Assert.Equal(JsonValueKind.Object, orders.GetProperty("rows")[0][metaIndex].ValueKind);
    }

    [DxRealFact(Var)]
    public async Task AnswersUnknownObject_ForAnObjectThatIsNotListed()
    {
        var res = await S.Post("/objects/browse", new { source = "ro", @object = "nope", size = 3 });
        Assert.Equal(HttpStatusCode.NotFound, res.Status);
        Assert.Equal("unknown_object", res.Body.GetProperty("errorCode").GetString());
    }

    // ── execute ───────────────────────────────────────────────────────

    [DxRealFact(Var)]
    public async Task RunsARead_AndNamesTheColumnTypes()
    {
        var res = await Run("ro", "SELECT id, name, balance, big, created_at FROM customers ORDER BY id LIMIT 2");
        Assert.True(res.Body.GetProperty("success").GetBoolean());
        var set = res.FirstSet;
        Assert.Equal("[\"id\",\"name\",\"balance\",\"big\",\"created_at\"]", Raw(set, "columns"));
        Assert.Equal("[\"int4\",\"text\",\"numeric\",\"int8\",\"timestamptz\"]", Raw(set, "columnTypes"));
        Assert.Equal(2, set.GetProperty("rowCount").GetInt32());
    }

    [DxRealFact(Var)]
    public async Task CarriesValuesJsonCannot_64BitIntegers_Decimals_Binary_Dates_Jsonb_Null()
    {
        var big = (await Run("ro", "SELECT big, balance, created_at FROM customers ORDER BY id LIMIT 1")).FirstSet;
        var first = big.GetProperty("rows")[0];
        Assert.Equal("9007199254740994", first[0].GetString());
        Assert.Equal("13.37", first[1].GetString());
        Assert.Matches(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{3}Z$", first[2].GetString());
        var mixed = (await Run("ro", "SELECT 9007199254740993::bigint AS a, 12345678901234567890.123456789::numeric AS b, '\\xdeadbeef'::bytea AS c, '{\"a\":[1,{\"b\":null}]}'::jsonb AS d, NULL::text AS e, 42::bigint AS f, '2026-01-02'::date AS g, 1.5::float8 AS h")).FirstSet;
        Assert.Equal("[[\"9007199254740993\",\"12345678901234567890.123456789\",{\"$binary\":\"3q2+7w==\",\"size\":4},{\"a\":[1,{\"b\":null}]},null,42,\"2026-01-02\",1.5]]", Raw(mixed, "rows"));
        Assert.Equal("[\"int8\",\"numeric\",\"bytea\",\"jsonb\",\"text\",\"int8\",\"date\",\"float8\"]", Raw(mixed, "columnTypes"));
    }

    [DxRealFact(Var)]
    public async Task ReadsDatesAndTimesTheSameInAnyTimeZone_SmallBigintsAsNumbers()
    {
        var set = (await Run("ro", "SELECT 42::bigint AS a, '2026-01-02'::date AS d, '2026-01-02 03:04:05.123'::timestamp AS t, '2026-01-02 03:04:05+02'::timestamptz AS z, '03:04:05'::time AS h, ARRAY[1,2]::int8[] AS arr")).FirstSet;
        Assert.Equal("[[42,\"2026-01-02\",\"2026-01-02T03:04:05.123Z\",\"2026-01-02T01:04:05.000Z\",\"03:04:05\",[1,2]]]", Raw(set, "rows"));
    }

    [DxRealFact(Var)]
    public async Task KeepsTwoColumnsWithTheSameName()
    {
        var set = (await Run("ro", "SELECT c.id, o.id FROM customers c JOIN sales.orders o ON o.customer_id = c.id ORDER BY o.id LIMIT 2")).FirstSet;
        Assert.Equal("[\"id\",\"id\"]", Raw(set, "columns"));
        Assert.Equal(JsonValueKind.Array, set.GetProperty("rows")[0].ValueKind);
        Assert.Equal(2, set.GetProperty("rows")[0].GetArrayLength());
    }

    [DxRealFact(Var)]
    public async Task BindsNamedParameters()
    {
        var res = await Run("ro", "SELECT id, name FROM customers WHERE id = @id OR name = @name ORDER BY id", new { id = 2, name = "Customer 5" });
        Assert.Equal("[[2,\"Customer 2\"],[5,\"Customer 5\"]]", Raw(res.FirstSet, "rows"));
    }

    [DxRealFact(Var)]
    public async Task ReturnsEveryStatementOfABatchAsItsOwnSet()
    {
        var res = (await Run("ro", "SELECT 1 AS a; SELECT 2 AS b, 3 AS c")).Body;
        Assert.Equal(2, res.GetProperty("results").GetArrayLength());
        Assert.Equal("[\"b\",\"c\"]", Raw(res.GetProperty("results")[1], "columns"));
        Assert.Equal("[[2,3]]", Raw(res.GetProperty("results")[1], "rows"));
    }

    [DxRealFact(Var)]
    public async Task ReturnsTheSetsThatCompleted_AndRollsEverythingBack_WhenAStatementInTheMiddleFails()
    {
        var before = await Count("public.it_items");
        var res = (await Run("rw", "INSERT INTO public.it_items (label, qty) VALUES ('batch', 1); SELECT 1 AS ok; SELECT 1/0; INSERT INTO public.it_items (label, qty) VALUES ('batch2', 2)")).Body;
        Assert.False(res.GetProperty("success").GetBoolean());
        Assert.Contains("division by zero", res.GetProperty("error").GetString(), StringComparison.OrdinalIgnoreCase);
        // The sets that completed, the statement that failed with its message, and the one that did not run
        Assert.Equal(4, res.GetProperty("results").GetArrayLength());
        Assert.True(res.GetProperty("results")[2].TryGetProperty("error", out _));
        Assert.Equal("Not run: an earlier statement failed", res.GetProperty("results")[3].GetProperty("error").GetString());
        Assert.Equal("[\"ok\"]", Raw(res.GetProperty("results")[1], "columns"));
        Assert.Equal("[[1]]", Raw(res.GetProperty("results")[1], "rows"));
        Assert.Equal(before, await Count("public.it_items"));
    }

    [DxRealFact(Var)]
    public async Task StopsReadingAtMaxRows_AndDoesNotAskTheDatabaseForTheRest()
    {
        var started = DateTime.UtcNow;
        var set = (await Run("ro", "SELECT g FROM generate_series(1, 50000000) g")).FirstSet;
        Assert.Equal(1000, set.GetProperty("rowCount").GetInt32());
        Assert.True(set.GetProperty("truncated").GetBoolean());
        Assert.True((DateTime.UtcNow - started).TotalMilliseconds < 5000);
    }

    [DxRealFact(Var)]
    public async Task RefusesASleepOnAReadOnlySource()
    {
        var res = (await Run("ro", "SELECT pg_sleep(1)")).Body;
        Assert.False(res.GetProperty("success").GetBoolean());
    }

    // ── writes ────────────────────────────────────────────────────────

    [DxRealFact(Var)]
    public async Task InsertsUpdatesAndDeletes_WithAffectedCounts()
    {
        var ins = (await Run("rw", "INSERT INTO public.it_items (label, qty) VALUES ('w1', 10), ('w2', 10), ('w3', 11)")).Body;
        Assert.True(ins.GetProperty("success").GetBoolean());
        Assert.Equal(3, ins.GetProperty("affectedRows").GetInt32());
        var upd = (await Run("rw", "UPDATE public.it_items SET qty = 99 WHERE qty = 10")).Body;
        Assert.Equal(2, upd.GetProperty("affectedRows").GetInt32());
        Assert.Equal(2, Convert.ToInt32((await Sql("SELECT count(*)::int FROM public.it_items WHERE qty = 99"))[0][0]));
        var del = (await Run("rw", "DELETE FROM public.it_items WHERE label LIKE 'w%'")).Body;
        Assert.Equal(3, del.GetProperty("affectedRows").GetInt32());
    }

    [DxRealFact(Var)]
    public async Task AsksForConfirmationWithAnEstimateFromTheDatabase_ThenRunsTheConfirmedRequest()
    {
        const string query = "UPDATE public.it_items SET qty = qty + 100 WHERE qty <= 5";
        var first = (await Run("rw", query, confirmWrites: true)).Body;
        Assert.False(first.GetProperty("success").GetBoolean());
        Assert.Equal("confirmation_required", first.GetProperty("errorCode").GetString());
        var statement = first.GetProperty("confirmation").GetProperty("statements")[0];
        Assert.Equal(JsonValueKind.String, statement.GetProperty("kind").ValueKind);
        Assert.Contains("it_items", statement.GetProperty("object").GetString());
        Assert.Equal(5, statement.GetProperty("estimatedRows").GetInt32());
        Assert.Equal(0, await Count("public.it_items WHERE qty > 100"));
        var second = (await Run("rw", query, confirmWrites: true, confirmed: true)).Body;
        Assert.True(second.GetProperty("success").GetBoolean());
        Assert.Equal(5, second.GetProperty("affectedRows").GetInt32());
        await Sql("UPDATE public.it_items SET qty = qty - 100 WHERE qty > 100");
    }

    [DxRealFact(Var)]
    public async Task CreatesAndDropsAnObjectThroughTheExplorer()
    {
        Assert.True((await Run("rw", "CREATE TABLE public.it_created (id int)")).Body.GetProperty("success").GetBoolean());
        Assert.Equal("it_created", (await Sql("SELECT to_regclass('public.it_created')::text"))[0][0]);
        Assert.True((await Run("rw", "DROP TABLE public.it_created")).Body.GetProperty("success").GetBoolean());
    }

    [DxRealFact(Var)]
    public async Task RefusesAWriteOnTheReadOnlySource_AndLeavesTheDataAlone()
    {
        var before = await Sql("SELECT count(*)::int, sum(qty)::int FROM public.it_items");
        foreach (var query in new[] { "INSERT INTO public.it_items (label, qty) VALUES ('x', 1)", "UPDATE public.it_items SET qty = 0", "DELETE FROM public.it_items", "DROP TABLE public.it_items", "TRUNCATE public.it_items" })
        {
            var res = (await Run("ro", query)).Body;
            Assert.False(res.GetProperty("success").GetBoolean());
            Assert.Equal("read_only", res.GetProperty("errorCode").GetString());
        }
        var after = await Sql("SELECT count(*)::int, sum(qty)::int FROM public.it_items");
        Assert.Equal(before[0], after[0]);
    }

    [DxRealFact(Var)]
    public async Task RefusesAWriteThatHidesInAReadOnlyTransaction_ADataChangingCte()
    {
        var before = await Count("public.it_items");
        var res = (await Run("ro", "WITH d AS (DELETE FROM public.it_items RETURNING *) SELECT count(*) FROM d")).Body;
        Assert.False(res.GetProperty("success").GetBoolean());
        Assert.Equal(before, await Count("public.it_items"));
    }

    // ── policy ────────────────────────────────────────────────────────

    [DxRealFact(Var)]
    public async Task ListsAndDescribesOnlyTheAllowedObjects()
    {
        var list = (await S.Get("/objects?source=restricted&size=100")).Body;
        Assert.Equal("customers,it_items", string.Join(",", list.GetProperty("items").EnumerateArray().Select(o => o.GetProperty("name").GetString()).OrderBy(n => n, StringComparer.Ordinal)));
        Assert.Equal(HttpStatusCode.NotFound, (await S.Get("/objects/describe?source=restricted&object=" + Uri.EscapeDataString("order items"))).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await S.Post("/objects/browse", new { source = "restricted", @object = "sales.orders" })).Status);
    }

    [DxRealFact(Var)]
    public async Task RefusesAQueryOnATableOutsideAllowedObjects()
    {
        foreach (var query in new[] { "SELECT * FROM sales.orders", "SELECT * FROM \"order items\"", "SELECT * FROM customers c JOIN sales.orders o ON o.customer_id = c.id" })
        {
            var res = (await Run("restricted", query)).Body;
            Assert.False(res.GetProperty("success").GetBoolean(), query);
            Assert.Equal("object_not_allowed", res.GetProperty("errorCode").GetString());
        }
    }

    [DxRealFact(Var)]
    public async Task MasksTheColumnInBrowseExecuteAndDescribe()
    {
        var browse = (await S.Post("/objects/browse", new { source = "restricted", @object = "customers", size = 2 })).Body;
        var columns = browse.GetProperty("columns").EnumerateArray().Select(c => c.GetString()).ToList();
        Assert.All(browse.GetProperty("rows").EnumerateArray(), r => Assert.Equal("***", r[columns.IndexOf("email")].GetString()));
        Assert.Equal("Customer 1", browse.GetProperty("rows")[0][columns.IndexOf("name")].GetString());
        var exec = (await Run("restricted", "SELECT id, email FROM customers ORDER BY id LIMIT 2")).FirstSet;
        Assert.Equal("[[1,\"***\"],[2,\"***\"]]", Raw(exec, "rows"));
        var aliased = await Run("restricted", "SELECT email AS contact FROM customers LIMIT 1");
        Assert.DoesNotContain("@example.com", aliased.Body.GetRawText());
        var star = (await Run("restricted", "SELECT * FROM customers LIMIT 1")).FirstSet;
        Assert.Equal("***", star.GetProperty("rows")[0][star.GetProperty("columns").EnumerateArray().Select(c => c.GetString()).ToList().IndexOf("email")].GetString());
        var described = (await S.Get("/objects/describe?source=restricted&object=customers")).Body;
        Assert.True(described.GetProperty("fields").EnumerateArray().Single(f => f.GetProperty("name").GetString() == "email").GetProperty("masked").GetBoolean());
        Assert.DoesNotContain("@example.com", described.GetProperty("sample").GetRawText());
    }

    [DxRealFact(Var)]
    public async Task RefusesAFunctionThatRunsQueryText()
    {
        var res = (await Run("restricted", "SELECT query_to_xml('select * from sales.orders', true, true, '')")).Body;
        Assert.False(res.GetProperty("success").GetBoolean());
    }

    // ── explain ───────────────────────────────────────────────────────

    [DxRealFact(Var)]
    public async Task AnswersAPlanTree_ForAnIndexedQueryAndForAFullScan()
    {
        var indexed = (await S.Post("/explain", new { source = "ro", query = "SELECT * FROM it_big WHERE id = 5" })).Body;
        Assert.Equal("tree", indexed.GetProperty("format").GetString());
        Assert.Contains("Index Scan", indexed.GetProperty("plan").GetRawText());
        var plain = (await S.Post("/explain", new { source = "ro", query = "SELECT * FROM it_big WHERE label = 'big 5'" })).Body;
        Assert.Contains("Seq Scan", plain.GetProperty("plan").GetRawText());
        Assert.NotEqual(JsonValueKind.Null, plain.GetProperty("raw").ValueKind);
    }

    [DxRealFact(Var)]
    public async Task ExplainDoesNotRunTheStatement()
    {
        var before = await Count("public.it_items");
        var res = await S.Post("/explain", new { source = "rw", query = "DELETE FROM public.it_items" });
        Assert.Equal(HttpStatusCode.OK, res.Status);
        Assert.Equal(before, await Count("public.it_items"));
    }

    // ── cancel and timeout ────────────────────────────────────────────

    /// <summary>A capped read runs inside a cursor, so the sleeping statement is a FETCH and its text has no marker: count the sleepers.</summary>
    private async Task<int> Active() => Convert.ToInt32((await Sql("SELECT count(*)::int FROM pg_stat_activity WHERE wait_event = 'PgSleep' AND pid <> pg_backend_pid()"))[0][0]);

    [DxRealFact(Var)]
    public async Task StopsASlowStatementOnPostCancel_AndTheDatabaseStopsRunningIt()
    {
        var requestId = RealExplorer.Rid("pg");
        var pending = Run("rw", "SELECT pg_sleep(20)", requestId: requestId);
        Assert.True(await RealExplorer.UntilAsync(async () => await Active() > 0));
        Assert.Equal(1, await Active());
        var started = DateTime.UtcNow;
        Assert.Equal(HttpStatusCode.NoContent, (await S.Post("/cancel", new { requestId })).Status);
        var res = (await pending).Body;
        Assert.True((DateTime.UtcNow - started).TotalMilliseconds < 3000);
        Assert.False(res.GetProperty("success").GetBoolean());
        Assert.Equal("cancelled", res.GetProperty("errorCode").GetString());
        Assert.True(await RealExplorer.UntilAsync(async () => await Active() == 0, 20));
        Assert.Equal(0, await Active());
    }

    [DxRealFact(Var)]
    public async Task Answers404ForARequestIdThatIsNotRunning() =>
        Assert.Equal(HttpStatusCode.NotFound, (await S.Post("/cancel", new { requestId = RealExplorer.Rid("none") })).Status);

    [DxRealFact(Var)]
    public async Task AnswersTimeoutAfterTheSourceTimeout_AndTheDatabaseStoppedToo()
    {
        var started = DateTime.UtcNow;
        var res = (await Run("short", "SELECT pg_sleep(20)")).Body;
        Assert.True((DateTime.UtcNow - started).TotalMilliseconds < 4000);
        Assert.False(res.GetProperty("success").GetBoolean());
        Assert.Equal("timeout", res.GetProperty("errorCode").GetString());
        Assert.True(await RealExplorer.UntilAsync(async () => await Active() == 0, 20));
        Assert.Equal(0, await Active());
    }

    [DxRealFact(Var)]
    public async Task CancelsASlowStatementWithoutLeavingASessionBehind()
    {
        await Task.Delay(300);
        var sessions = Convert.ToInt32((await Sql("SELECT count(*)::int FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid() AND state <> 'idle'"))[0][0]);
        Assert.Equal(0, sessions);
    }

    // ── export ────────────────────────────────────────────────────────

    [DxRealFact(Var)]
    public async Task ExportsAQueryAsCsvJsonAndNdjson_MoreRowsThanOneChunk()
    {
        var body = new Dictionary<string, object?> { ["source"] = "ro", ["query"] = "SELECT id, label FROM it_big ORDER BY id" };
        var csv = await S.Download(new { source = "ro", query = "SELECT id, label FROM it_big ORDER BY id", format = "csv" });
        Assert.Equal(HttpStatusCode.OK, csv.Status);
        Assert.Contains("csv", csv.Raw.Content.Headers.ContentType!.MediaType);
        Assert.Equal("100000", csv.Raw.Headers.GetValues("X-Qd-Export-Max-Rows").Single());
        var lines = csv.Text.TrimStart('\uFEFF').Trim().Split("\r\n");
        Assert.Equal("id,label", lines[0]);
        Assert.Equal(3501, lines.Length);
        Assert.Equal("3500,big 3500", lines[3500]);
        var json = JsonSerializer.Deserialize<JsonElement>((await S.Download(new { source = "ro", query = body["query"], format = "json" })).Bytes);
        Assert.Equal(3500, json.GetArrayLength());
        Assert.Equal("{\"id\":3500,\"label\":\"big 3500\"}", json[3499].GetRawText());
        var nd = (await S.Download(new { source = "ro", query = body["query"], format = "ndjson" })).Text.Trim().Split('\n');
        Assert.Equal(3500, nd.Length);
        Assert.Equal("{\"id\":1,\"label\":\"big 1\"}", nd[0]);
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
        var res = JsonSerializer.Deserialize<JsonElement>((await S.Download(new { source = "ro", query = "SELECT big, balance FROM customers ORDER BY id LIMIT 1", format = "json" })).Bytes);
        Assert.Equal(1, res.GetArrayLength());
        Assert.Equal("{\"big\":\"9007199254740994\",\"balance\":\"13.37\"}", res[0].GetRawText());
    }

    [DxRealFact(Var)]
    public async Task StopsAtTheExportRowLimit_AndSaysWhichLimitItWas()
    {
        await using var capped = await RealExplorer.StartAsync(new RealExplorer.Setup
        {
            Dialect = DataExplorerDialect.Postgres,
            Make = () => new PostgresDataExplorerProvider(Connection()),
            Common = o => o.ExportMaxRows = 1200,
        });
        var res = await capped.Download(new { source = "ro", query = "SELECT id FROM it_big ORDER BY id", format = "ndjson" });
        Assert.Equal(HttpStatusCode.OK, res.Status);
        Assert.Equal("1200", res.Raw.Headers.GetValues("X-Qd-Export-Max-Rows").Single());
        Assert.Equal(1200, res.Text.Trim().Split('\n').Length);
    }

    [DxRealFact(Var)]
    public async Task RefusesToExportAStatementThatIsNotARead_OnTheWritableSourceToo()
    {
        var before = await Count("public.it_items");
        var res = await S.Download(new { source = "rw", query = "DELETE FROM public.it_items", format = "csv" });
        Assert.Equal(HttpStatusCode.OK, res.Status);
        Assert.Contains("json", res.Raw.Content.Headers.ContentType!.MediaType);
        Assert.False(res.Body.GetProperty("success").GetBoolean());
        Assert.Equal("not_supported", res.Body.GetProperty("errorCode").GetString());
        Assert.Equal(before, await Count("public.it_items"));
    }
}
