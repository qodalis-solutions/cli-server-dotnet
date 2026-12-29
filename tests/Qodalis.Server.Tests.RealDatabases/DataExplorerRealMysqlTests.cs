using System.Net;
using System.Text.Json;
using MySqlConnector;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Plugin.DataExplorer.Mysql;

namespace Qodalis.Server.Tests.RealDatabases;

/// <summary>
/// The data explorer against a real MySQL, through the routes (port of Node's <c>data-explorer-real-mysql.test.ts</c>). Runs only when
/// <c>DX_IT_MYSQL</c> holds a connection URL (for example <c>mysql://root:dx@127.0.0.1:13307/shop</c>); needs the sample tables
/// <c>customers</c> (a bigint <c>big</c> above 2^53, a decimal <c>balance</c>), <c>orders</c> (a JSON <c>meta</c>, a foreign key to customers,
/// an index on <c>status</c>) and <c>order items</c> (a blob <c>payload</c>). Everything it creates is named <c>it_...</c> and is dropped at the end.
/// </summary>
[Collection("DataExplorerRealDatabases")]
public sealed class DataExplorerRealMysqlTests : IAsyncLifetime
{
    private const string Var = "DX_IT_MYSQL";
    private RealExplorer? _s;
    private MySqlConnection? _admin;

    private static string Connection()
    {
        var (host, port, user, password, database) = RealExplorer.ParseUrl(Environment.GetEnvironmentVariable(Var)!);
        return new MySqlConnectionStringBuilder { Server = host, Port = (uint)port, UserID = user, Password = password, Database = database }.ConnectionString;
    }

    private RealExplorer S => _s!;

    /// <summary>Runs SQL on the database directly (setup, read-back and inspection; never through the explorer).</summary>
    private async Task<List<object?[]>> Sql(string text)
    {
        await using var command = new MySqlCommand(text, _admin);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<object?[]>();
        while (await reader.ReadAsync())
        {
            var row = new object?[reader.FieldCount];
            for (var i = 0; i < row.Length; i++) row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            rows.Add(row);
        }
        return rows;
    }

    private async Task<long> Count(string table, string where = "1=1") => Convert.ToInt64((await Sql($"SELECT COUNT(*) AS n FROM {table} WHERE {where}"))[0][0]);

    public async Task InitializeAsync()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(Var))) return;
        _admin = new MySqlConnection(Connection());
        await _admin.OpenAsync();
        await Sql("DROP TABLE IF EXISTS it_items, it_big, it_created");
        await Sql("CREATE TABLE it_items (id INT AUTO_INCREMENT PRIMARY KEY, label VARCHAR(40), qty INT) ENGINE=InnoDB");
        await Sql("INSERT INTO it_items (label, qty) VALUES ('row 1', 1), ('row 2', 2), ('row 3', 3), ('row 4', 4), ('row 5', 5)");
        await Sql("CREATE TABLE it_big (id INT PRIMARY KEY, label VARCHAR(40)) ENGINE=InnoDB");
        await Sql("INSERT INTO it_big SELECT seq, CONCAT('big ', seq) FROM (SELECT (a.n + 10*b.n + 100*c.n + 1000*d.n) + 1 AS seq FROM (SELECT 0 n UNION SELECT 1 UNION SELECT 2 UNION SELECT 3 UNION SELECT 4 UNION SELECT 5 UNION SELECT 6 UNION SELECT 7 UNION SELECT 8 UNION SELECT 9) a, (SELECT 0 n UNION SELECT 1 UNION SELECT 2 UNION SELECT 3 UNION SELECT 4 UNION SELECT 5 UNION SELECT 6 UNION SELECT 7 UNION SELECT 8 UNION SELECT 9) b, (SELECT 0 n UNION SELECT 1 UNION SELECT 2 UNION SELECT 3 UNION SELECT 4 UNION SELECT 5 UNION SELECT 6 UNION SELECT 7 UNION SELECT 8 UNION SELECT 9) c, (SELECT 0 n UNION SELECT 1 UNION SELECT 2 UNION SELECT 3) d) t WHERE seq <= 3500");
        await Sql("ANALYZE TABLE it_big");
        _s = await RealExplorer.StartAsync(new RealExplorer.Setup
        {
            Language = DataExplorerLanguage.Sql,
            Dialect = DataExplorerDialect.Mysql,
            Make = () => new MysqlDataExplorerProvider(Connection()),
            Restricted = o =>
            {
                o.AllowedObjects = ["customers", "it_items"];
                o.MaskColumns = ["email"];
                o.DropColumns = ["balance"];
            },
        });
    }

    [DxRealFact(Var)]
    public async Task ADdlStatementDoesNotEndTheReadOnlyOfASourceThatOnlyReads_TheWriteAfterItDoesNotPersist()
    {
        await Sql("DROP TABLE IF EXISTS it_netf_ddl");
        try
        {
            // The provider itself, as the executor's own checks would have refused the text: it must hold even then (MySQL commits a DDL
            // implicitly, which ends START TRANSACTION READ ONLY: the session is read-only first)
            var provider = new MysqlDataExplorerProvider(Connection());
            var context = new DataExplorerExecutionContext
            {
                Query = "CREATE TABLE it_netf_ddl (id INT)",
                Options = new DataExplorerProviderOptions { Name = "mysql", Description = "m", Language = DataExplorerLanguage.Sql, Dialect = DataExplorerDialect.Mysql, ReadOnly = true, Timeout = 10000 },
            };
            string[] statements = ["CREATE TABLE it_netf_ddl (id INT)", "INSERT INTO it_netf_ddl (id) VALUES (1)"];
            try
            {
                await provider.ExecuteBatchAsync(context, statements);
            }
            catch (Exception)
            {
                // the engine refuses the write of a read-only session: what matters is what stays
            }
            var tables = await Sql("SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'it_netf_ddl'");
            if (Convert.ToInt64(tables[0][0]) > 0) Assert.Equal(0L, await Count("it_netf_ddl"));
            // A statement that ends the transaction (COMMIT, START TRANSACTION, a DDL): the write after it must not persist either
            var refusals = new List<string>();
            foreach (var ending in new[] { "COMMIT", "START TRANSACTION", "CREATE TABLE it_netf_ddl2 (id INT)" })
            {
                try
                {
                    await provider.ExecuteBatchAsync(context, [ending, "INSERT INTO it_items (label, qty) VALUES ('it_netf_ro', 9)"]);
                }
                catch (Exception ex)
                {
                    // refused by the engine: what matters is what stays
                    refusals.Add($"{ending}: {ex.Message}");
                }
            }
            // COMMIT ends the read-only transaction; the write after it is refused by the read-only session (without it the row would stay)
            Assert.Contains(refusals, r => r.StartsWith("COMMIT: Statement 2 failed", StringComparison.Ordinal) && r.Contains("READ ONLY", StringComparison.Ordinal));
            var persisted = await Count("it_items", "label = 'it_netf_ro'");
            Assert.True(persisted == 0, $"{persisted} row(s) persisted: " + string.Join(" | ", refusals));
        }
        finally
        {
            await Sql("DROP TABLE IF EXISTS it_netf_ddl, it_netf_ddl2");
        }
    }

    public async Task DisposeAsync()
    {
        if (_s != null) await _s.DisposeAsync();
        if (_admin != null)
        {
            try { await Sql("DROP TABLE IF EXISTS it_items, it_big, it_created"); } catch (Exception) { }
            await _admin.DisposeAsync();
        }
    }

    private Task<DxResponse> Run(string source, string query, object? parameters = null, string? requestId = null, bool? confirmWrites = null, bool? confirmed = null) =>
        S.Run(source, query, parameters, requestId, confirmWrites, confirmed);

    private static string Raw(JsonElement element, string property) => element.GetProperty(property).GetRawText();

    private static List<string?> ColumnList(JsonElement set) => set.GetProperty("columns").EnumerateArray().Select(c => c.GetString()).ToList();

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
        Assert.False(ro.GetProperty("terms").TryGetProperty("namespace", out _));
        Assert.True(ro.GetProperty("readOnly").GetBoolean());
        Assert.Equal(1000, ro.GetProperty("maxRows").GetInt32());
        var caps = ro.GetProperty("capabilities");
        Assert.Equal("page", caps.GetProperty("browse").GetString());
        Assert.Equal("database", caps.GetProperty("cancel").GetString());
        foreach (var name in new[] { "objects", "describe", "browseSort", "count", "explain", "parameters", "multipleResults" }) Assert.True(caps.GetProperty(name).GetBoolean(), name);
    }

    [DxRealFact(Var)]
    public async Task ListsObjects_PagesThemAndSearchesByQ()
    {
        var all = (await S.Get("/objects?source=ro&size=100")).Body;
        var items = all.GetProperty("items").EnumerateArray().ToList();
        var names = items.Select(o => o.GetProperty("name").GetString()).ToList();
        Assert.Contains("customers", names);
        Assert.Contains("orders", names);
        Assert.Contains("order items", names);
        Assert.All(items, o => Assert.False(o.TryGetProperty("namespace", out _)));
        Assert.True(all.GetProperty("total").GetInt32() >= 5);
        var p1 = (await S.Get("/objects?source=ro&size=2&page=1")).Body;
        var p2 = (await S.Get("/objects?source=ro&size=2&page=2")).Body;
        Assert.Equal(2, p1.GetProperty("items").GetArrayLength());
        Assert.NotEqual(p1.GetProperty("items")[0].GetProperty("name").GetString(), p2.GetProperty("items")[0].GetProperty("name").GetString());
        Assert.Equal(all.GetProperty("total").GetInt32(), p1.GetProperty("total").GetInt32());
        var search = (await S.Get("/objects?source=ro&q=order")).Body;
        Assert.Equal("order items,orders", string.Join(",", search.GetProperty("items").EnumerateArray().Select(o => o.GetProperty("name").GetString()).OrderBy(n => n, StringComparer.Ordinal)));
    }

    [DxRealFact(Var)]
    public async Task DescribesATable_Columns_Keys_Indexes_ForeignKeys_Properties()
    {
        var res = (await S.Get("/objects/describe?source=ro&object=orders")).Body;
        var fields = res.GetProperty("fields").EnumerateArray().ToDictionary(f => f.GetProperty("name").GetString()!);
        Assert.False(fields["id"].GetProperty("nullable").GetBoolean());
        Assert.Equal("primary", fields["id"].GetProperty("key").GetString());
        Assert.Equal("json", fields["meta"].GetProperty("type").GetString());
        Assert.Equal("foreign", fields["customer_id"].GetProperty("key").GetString());
        var references = res.GetProperty("references").EnumerateArray().ToList();
        Assert.Single(references);
        Assert.Equal("[\"customer_id\"]", Raw(references[0], "fields"));
        Assert.Equal("customers", references[0].GetProperty("object").GetString());
        Assert.Equal("[\"id\"]", Raw(references[0], "referencedFields"));
        var indexes = res.GetProperty("indexes").EnumerateArray().ToList();
        Assert.Contains(indexes, i => i.GetProperty("primary").GetBoolean() && Raw(i, "fields") == "[\"id\"]");
        Assert.Contains(indexes, i => i.GetProperty("name").GetString() == "orders_status_idx" && Raw(i, "fields") == "[\"status\"]" && !i.GetProperty("unique").GetBoolean());
        Assert.True(res.GetProperty("properties").GetArrayLength() > 0);
        Assert.True(res.GetProperty("sample").GetProperty("rows").GetArrayLength() > 0);
    }

    [DxRealFact(Var)]
    public async Task DescribesATableWhoseNameHasASpace()
    {
        var res = (await S.Get("/objects/describe?source=ro&object=" + Uri.EscapeDataString("order items"))).Body;
        var fields = res.GetProperty("fields").EnumerateArray().ToList();
        Assert.Equal("id,order_id,sku,payload", string.Join(",", fields.Select(f => f.GetProperty("name").GetString())));
        Assert.Equal("blob", fields.Single(f => f.GetProperty("name").GetString() == "payload").GetProperty("type").GetString());
    }

    [DxRealFact(Var)]
    public async Task Answers404UnknownObject_ForAnObjectThatDoesNotExistOrIsNotAPlainName()
    {
        foreach (var name in new[] { "nope", "shop.nope", "customers`; DROP TABLE x; --" })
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
        Assert.Equal("[\"id\",\"name\",\"email\",\"balance\",\"big\",\"created_at\"]", Raw(p1, "columns"));
        Assert.True(p1.GetProperty("total").GetInt32() > 0);
        var p2 = (await S.Post("/objects/browse", new { source = "ro", @object = "customers", page = 2, size = 100 })).Body;
        Assert.Equal(100, p2.GetProperty("rowCount").GetInt32());
        var count = (await S.Post("/objects/count", new { source = "ro", @object = "customers" })).Body;
        Assert.Equal("customers", count.GetProperty("object").GetString());
        Assert.Equal(200, count.GetProperty("count").GetInt32());
        Assert.False(count.GetProperty("estimated").GetBoolean());
    }

    [DxRealFact(Var)]
    public async Task SortsAscendingAndDescending_OnADescribedFieldOnly()
    {
        var asc = (await S.Post("/objects/browse", new { source = "ro", @object = "customers", size = 3, sort = new { field = "id" } })).Body;
        var desc = (await S.Post("/objects/browse", new { source = "ro", @object = "customers", size = 3, sort = new { field = "id", descending = true } })).Body;
        Assert.Equal("1,2,3", string.Join(",", asc.GetProperty("rows").EnumerateArray().Select(r => r[0].GetRawText())));
        Assert.Equal("200,199,198", string.Join(",", desc.GetProperty("rows").EnumerateArray().Select(r => r[0].GetRawText())));
        var bad = (await S.Post("/objects/browse", new { source = "ro", @object = "customers", sort = new { field = "id`; DROP TABLE x" } })).Body;
        Assert.False(bad.GetProperty("success").GetBoolean());
    }

    [DxRealFact(Var)]
    public async Task ReturnsOnlyTheFieldsTheSourceDoesNotDrop()
    {
        var res = (await S.Post("/objects/browse", new { source = "restricted", @object = "customers", size = 2 })).Body;
        Assert.Equal("[\"id\",\"name\",\"email\",\"big\",\"created_at\"]", Raw(res, "columns"));
        Assert.Equal(5, res.GetProperty("rows")[0].GetArrayLength());
        var described = (await S.Get("/objects/describe?source=restricted&object=customers")).Body;
        Assert.DoesNotContain("balance", described.GetProperty("fields").EnumerateArray().Select(f => f.GetProperty("name").GetString()));
        var executed = (await Run("restricted", "SELECT id, balance FROM customers ORDER BY id LIMIT 1")).FirstSet;
        Assert.Equal("[\"id\"]", Raw(executed, "columns"));
        Assert.Equal("[[1]]", Raw(executed, "rows"));
    }

    [DxRealFact(Var)]
    public async Task BrowsesANameWithASpace_AndAJsonColumn()
    {
        var items = (await S.Post("/objects/browse", new { source = "ro", @object = "order items", size = 5 })).Body;
        var columns = ColumnList(items);
        Assert.Contains("payload", columns);
        Assert.Equal("{\"$binary\":\"3q2+7w==\",\"size\":4}", items.GetProperty("rows")[0][columns.IndexOf("payload")].GetRawText());
        var orders = (await S.Post("/objects/browse", new { source = "ro", @object = "orders", size = 3 })).Body;
        Assert.Equal("{\"n\":1}", orders.GetProperty("rows")[0][ColumnList(orders).IndexOf("meta")].GetRawText());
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
        var set = (await Run("ro", "SELECT id, name, balance, big, created_at FROM customers ORDER BY id LIMIT 2")).FirstSet;
        Assert.Equal("[\"id\",\"name\",\"balance\",\"big\",\"created_at\"]", Raw(set, "columns"));
        Assert.Equal("[\"int\",\"varchar\",\"decimal\",\"bigint\",\"datetime\"]", Raw(set, "columnTypes"));
        Assert.Equal(2, set.GetProperty("rowCount").GetInt32());
        var first = set.GetProperty("rows")[0];
        Assert.Equal("9007199254740994", first[3].GetString());
        Assert.Equal("13.37", first[2].GetString());
        Assert.Matches(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(\.\d{3})?Z$", first[4].GetString());
    }

    [DxRealFact(Var)]
    public async Task CarriesValuesJsonCannot_64BitIntegers_Decimals_Binary_Dates_Json_Null()
    {
        var mixed = (await Run("ro", "SELECT CAST(9007199254740993 AS SIGNED) AS a, CAST('12345678901234567890.123456789' AS DECIMAL(40,9)) AS b, X'DEADBEEF' AS c, CAST('{\"a\":[1,{\"b\":null}]}' AS JSON) AS d, NULL AS e, CAST(42 AS SIGNED) AS f, DATE '2026-01-02' AS g, 1.5e0 AS h, CAST(18446744073709551615 AS UNSIGNED) AS i, TIMESTAMP '2026-01-02 03:04:05' AS j")).FirstSet;
        Assert.Equal("[[\"9007199254740993\",\"12345678901234567890.123456789\",{\"$binary\":\"3q2+7w==\",\"size\":4},{\"a\":[1,{\"b\":null}]},null,42,\"2026-01-02\",1.5,\"18446744073709551615\",\"2026-01-02T03:04:05.000Z\"]]", Raw(mixed, "rows"));
    }

    [DxRealFact(Var)]
    public async Task KeepsTwoColumnsWithTheSameName()
    {
        var set = (await Run("ro", "SELECT c.id, o.id FROM customers c JOIN orders o ON o.customer_id = c.id ORDER BY o.id LIMIT 2")).FirstSet;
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
    public async Task BindsAStringWithQuotesAndBackslashesAndANumber_AsData()
    {
        const string text = "it's a \\ back\"slash ';--";
        var res = await Run("ro", "SELECT @s AS s, @n AS n", new { s = text, n = 5 });
        var row = res.FirstSet.GetProperty("rows")[0];
        Assert.Equal(text, row[0].GetString());
        Assert.Equal(5, row[1].GetInt32());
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
        var before = await Count("it_items");
        var res = (await Run("rw", "INSERT INTO it_items (label, qty) VALUES ('batch', 1); SELECT 1 AS ok; INSERT INTO it_items (id, label, qty) VALUES (1, 'dup', 1); INSERT INTO it_items (label, qty) VALUES ('batch2', 2)")).Body;
        Assert.False(res.GetProperty("success").GetBoolean());
        Assert.Contains("duplicate", res.GetProperty("error").GetString(), StringComparison.OrdinalIgnoreCase);
        // The sets that completed, the statement that failed with its message, and the one that did not run
        Assert.Equal(4, res.GetProperty("results").GetArrayLength());
        Assert.True(res.GetProperty("results")[2].TryGetProperty("error", out _));
        Assert.Equal("Not run: an earlier statement failed", res.GetProperty("results")[3].GetProperty("error").GetString());
        Assert.Equal("[\"ok\"]", Raw(res.GetProperty("results")[1], "columns"));
        Assert.Equal("[[1]]", Raw(res.GetProperty("results")[1], "rows"));
        Assert.Equal(before, await Count("it_items"));
    }

    [DxRealFact(Var)]
    public async Task StopsReadingAtMaxRows_AndDoesNotAskTheDatabaseForTheRest()
    {
        var started = DateTime.UtcNow;
        var set = (await Run("ro", "SELECT a.id, b.id AS b, c.id AS c FROM customers a, customers b, customers c")).FirstSet;
        Assert.Equal(1000, set.GetProperty("rowCount").GetInt32());
        Assert.True(set.GetProperty("truncated").GetBoolean());
        Assert.True((DateTime.UtcNow - started).TotalMilliseconds < 5000);
    }

    [DxRealFact(Var)]
    public async Task RefusesASleepOnAReadOnlySource() =>
        Assert.False((await Run("ro", "SELECT SLEEP(1)")).Body.GetProperty("success").GetBoolean());

    // ── writes ────────────────────────────────────────────────────────

    [DxRealFact(Var)]
    public async Task InsertsUpdatesAndDeletes_WithAffectedCounts()
    {
        var ins = (await Run("rw", "INSERT INTO it_items (label, qty) VALUES ('w1', 10), ('w2', 10), ('w3', 11)")).Body;
        Assert.True(ins.GetProperty("success").GetBoolean());
        Assert.Equal(3, ins.GetProperty("affectedRows").GetInt32());
        var upd = (await Run("rw", "UPDATE it_items SET qty = 99 WHERE qty = 10")).Body;
        Assert.Equal(2, upd.GetProperty("affectedRows").GetInt32());
        Assert.Equal(2, await Count("it_items", "qty = 99"));
        var del = (await Run("rw", "DELETE FROM it_items WHERE label LIKE 'w%'")).Body;
        Assert.Equal(3, del.GetProperty("affectedRows").GetInt32());
    }

    [DxRealFact(Var)]
    public async Task AsksForConfirmationWithAnEstimateFromTheDatabase_ThenRunsTheConfirmedRequest()
    {
        const string query = "UPDATE it_items SET qty = qty + 100 WHERE qty <= 5";
        var first = (await Run("rw", query, confirmWrites: true)).Body;
        Assert.False(first.GetProperty("success").GetBoolean());
        Assert.Equal("confirmation_required", first.GetProperty("errorCode").GetString());
        var statement = first.GetProperty("confirmation").GetProperty("statements")[0];
        Assert.Equal(JsonValueKind.String, statement.GetProperty("kind").ValueKind);
        Assert.Contains("it_items", statement.GetProperty("object").GetString());
        Assert.Equal(5, statement.GetProperty("estimatedRows").GetInt32());
        Assert.Equal(0, await Count("it_items", "qty > 100"));
        var second = (await Run("rw", query, confirmWrites: true, confirmed: true)).Body;
        Assert.True(second.GetProperty("success").GetBoolean());
        Assert.Equal(5, second.GetProperty("affectedRows").GetInt32());
        await Sql("UPDATE it_items SET qty = qty - 100 WHERE qty > 100");
    }

    [DxRealFact(Var)]
    public async Task CreatesAndDropsAnObjectThroughTheExplorer()
    {
        Assert.True((await Run("rw", "CREATE TABLE it_created (id INT)")).Body.GetProperty("success").GetBoolean());
        Assert.Single(await Sql("SHOW TABLES LIKE 'it_created'"));
        Assert.True((await Run("rw", "DROP TABLE it_created")).Body.GetProperty("success").GetBoolean());
    }

    [DxRealFact(Var)]
    public async Task RefusesAWriteOnTheReadOnlySource_AndLeavesTheDataAlone()
    {
        var before = await Sql("SELECT COUNT(*) AS n, SUM(qty) AS q FROM it_items");
        foreach (var query in new[] { "INSERT INTO it_items (label, qty) VALUES ('x', 1)", "UPDATE it_items SET qty = 0", "DELETE FROM it_items", "DROP TABLE it_items", "TRUNCATE it_items" })
        {
            var res = (await Run("ro", query)).Body;
            Assert.False(res.GetProperty("success").GetBoolean());
            Assert.Equal("read_only", res.GetProperty("errorCode").GetString());
        }
        Assert.Equal(before[0], (await Sql("SELECT COUNT(*) AS n, SUM(qty) AS q FROM it_items"))[0]);
    }

    // ── policy ────────────────────────────────────────────────────────

    [DxRealFact(Var)]
    public async Task ListsAndDescribesOnlyTheAllowedObjects()
    {
        var list = (await S.Get("/objects?source=restricted&size=100")).Body;
        Assert.Equal("customers,it_items", string.Join(",", list.GetProperty("items").EnumerateArray().Select(o => o.GetProperty("name").GetString()).OrderBy(n => n, StringComparer.Ordinal)));
        Assert.Equal(HttpStatusCode.NotFound, (await S.Get("/objects/describe?source=restricted&object=" + Uri.EscapeDataString("order items"))).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await S.Post("/objects/browse", new { source = "restricted", @object = "orders" })).Status);
    }

    [DxRealFact(Var)]
    public async Task RefusesAQueryOnATableOutsideAllowedObjects()
    {
        foreach (var query in new[] { "SELECT * FROM orders", "SELECT * FROM `order items`", "SELECT * FROM customers c JOIN orders o ON o.customer_id = c.id", "SELECT * FROM shop.orders" })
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
        var columns = ColumnList(browse);
        Assert.All(browse.GetProperty("rows").EnumerateArray(), r => Assert.Equal("***", r[columns.IndexOf("email")].GetString()));
        Assert.Equal("Customer 1", browse.GetProperty("rows")[0][columns.IndexOf("name")].GetString());
        var exec = (await Run("restricted", "SELECT id, email FROM customers ORDER BY id LIMIT 2")).FirstSet;
        Assert.Equal("[[1,\"***\"],[2,\"***\"]]", Raw(exec, "rows"));
        Assert.DoesNotContain("@example.com", (await Run("restricted", "SELECT email AS contact FROM customers LIMIT 1")).Body.GetRawText());
        var star = (await Run("restricted", "SELECT * FROM customers LIMIT 1")).FirstSet;
        Assert.Equal("***", star.GetProperty("rows")[0][ColumnList(star).IndexOf("email")].GetString());
        var described = (await S.Get("/objects/describe?source=restricted&object=customers")).Body;
        Assert.True(described.GetProperty("fields").EnumerateArray().Single(f => f.GetProperty("name").GetString() == "email").GetProperty("masked").GetBoolean());
        Assert.DoesNotContain("@example.com", described.GetProperty("sample").GetRawText());
    }

    // ── explain ───────────────────────────────────────────────────────

    [DxRealFact(Var)]
    public async Task AnswersAPlanTree_ForAnIndexedQueryAndForAFullScan()
    {
        var indexed = (await S.Post("/explain", new { source = "ro", query = "SELECT * FROM orders WHERE status = 'paid'" })).Body;
        Assert.Equal("tree", indexed.GetProperty("format").GetString());
        Assert.Contains("orders_status_idx", indexed.GetProperty("plan").GetRawText());
        var plain = (await S.Post("/explain", new { source = "ro", query = "SELECT * FROM orders WHERE total = 3.5" })).Body;
        Assert.Equal("tree", plain.GetProperty("format").GetString());
        // MySQL names a full scan by its access type
        Assert.Contains("\"label\":\"ALL on orders\"", plain.GetProperty("plan").GetRawText());
        Assert.DoesNotContain("orders_status_idx", plain.GetProperty("plan").GetRawText());
        Assert.NotEqual(JsonValueKind.Null, plain.GetProperty("raw").ValueKind);
    }

    [DxRealFact(Var)]
    public async Task ExplainDoesNotRunTheStatement()
    {
        var before = await Count("it_items");
        var res = await S.Post("/explain", new { source = "rw", query = "DELETE FROM it_items" });
        Assert.Equal(HttpStatusCode.OK, res.Status);
        Assert.Equal(before, await Count("it_items"));
    }

    // ── cancel and timeout ────────────────────────────────────────────

    private async Task<long> Sleepers() =>
        Convert.ToInt64((await Sql("SELECT COUNT(*) AS n FROM information_schema.PROCESSLIST WHERE INFO LIKE '%SLEEP(20)%' AND INFO NOT LIKE '%PROCESSLIST%'"))[0][0]);

    [DxRealFact(Var)]
    public async Task StopsASlowStatementOnPostCancel_AndTheDatabaseStopsRunningIt()
    {
        var requestId = RealExplorer.Rid("my");
        var pending = Run("rw", "SELECT SLEEP(20)", requestId: requestId);
        Assert.True(await RealExplorer.UntilAsync(async () => await Sleepers() > 0));
        Assert.Equal(1, await Sleepers());
        var started = DateTime.UtcNow;
        Assert.Equal(HttpStatusCode.NoContent, (await S.Post("/cancel", new { requestId })).Status);
        var res = (await pending).Body;
        Assert.True((DateTime.UtcNow - started).TotalMilliseconds < 3000);
        Assert.False(res.GetProperty("success").GetBoolean());
        Assert.Equal("cancelled", res.GetProperty("errorCode").GetString());
        Assert.True(await RealExplorer.UntilAsync(async () => await Sleepers() == 0, 20));
        Assert.Equal(0, await Sleepers());
    }

    [DxRealFact(Var)]
    public async Task Answers404ForARequestIdThatIsNotRunning() =>
        Assert.Equal(HttpStatusCode.NotFound, (await S.Post("/cancel", new { requestId = RealExplorer.Rid("none") })).Status);

    [DxRealFact(Var)]
    public async Task AnswersTimeoutAfterTheSourceTimeout_AndTheDatabaseStoppedToo()
    {
        var started = DateTime.UtcNow;
        var res = (await Run("short", "SELECT SLEEP(20)")).Body;
        Assert.True((DateTime.UtcNow - started).TotalMilliseconds < 4000);
        Assert.False(res.GetProperty("success").GetBoolean());
        Assert.Equal("timeout", res.GetProperty("errorCode").GetString());
        Assert.True(await RealExplorer.UntilAsync(async () => await Sleepers() == 0, 20));
        Assert.Equal(0, await Sleepers());
    }

    // ── export ────────────────────────────────────────────────────────

    [DxRealFact(Var)]
    public async Task ExportsAQueryAsCsvJsonAndNdjson_MoreRowsThanOneChunk()
    {
        const string query = "SELECT id, label FROM it_big ORDER BY id";
        var csv = await S.Download(new { source = "ro", query, format = "csv" });
        Assert.Equal(HttpStatusCode.OK, csv.Status);
        Assert.Contains("csv", csv.Raw.Content.Headers.ContentType!.MediaType);
        Assert.Equal("100000", csv.Raw.Headers.GetValues("X-Qd-Export-Max-Rows").Single());
        var lines = csv.Text.TrimStart('\uFEFF').Trim().Split("\r\n");
        Assert.Equal("id,label", lines[0]);
        Assert.Equal(3501, lines.Length);
        Assert.Equal("3500,big 3500", lines[3500]);
        var json = JsonSerializer.Deserialize<JsonElement>((await S.Download(new { source = "ro", query, format = "json" })).Bytes);
        Assert.Equal(3500, json.GetArrayLength());
        Assert.Equal("{\"id\":3500,\"label\":\"big 3500\"}", json[3499].GetRawText());
        var nd = (await S.Download(new { source = "ro", query, format = "ndjson" })).Text.Trim().Split('\n');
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
            Dialect = DataExplorerDialect.Mysql,
            Make = () => new MysqlDataExplorerProvider(Connection()),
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
        var before = await Count("it_items");
        var res = await S.Download(new { source = "rw", query = "DELETE FROM it_items", format = "csv" });
        Assert.Equal(HttpStatusCode.OK, res.Status);
        Assert.Contains("json", res.Raw.Content.Headers.ContentType!.MediaType);
        Assert.False(res.Body.GetProperty("success").GetBoolean());
        Assert.Equal("not_supported", res.Body.GetProperty("errorCode").GetString());
        Assert.Equal(before, await Count("it_items"));
    }
}
