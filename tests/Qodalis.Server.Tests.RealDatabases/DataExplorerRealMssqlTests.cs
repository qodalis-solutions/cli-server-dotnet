using System.Net;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Plugin.DataExplorer.Mssql;

namespace Qodalis.Server.Tests.RealDatabases;

/// <summary>
/// The data explorer against a real SQL Server, through the routes (port of Node's <c>data-explorer-real-mssql.test.ts</c>). Runs only when
/// <c>DX_IT_MSSQL</c> holds a connection string for Microsoft.Data.SqlClient (for example
/// <c>Server=127.0.0.1,11433;Database=it_net_mssql;User Id=sa;Password=...;Encrypt=false;TrustServerCertificate=true</c>; SQL Server or Azure SQL Edge in a
/// container; the database is created when it is missing and dropped at the end). It creates its own tables, all named <c>it_net5_...</c> (a bigint <c>big</c> above 2^53, a decimal <c>balance</c>, a foreign key,
/// an index on <c>status</c>, a name with a space, a binary column) and drops them at the end. The first test file that meets a real SQL Server on this server.
/// </summary>
[Collection("DataExplorerRealDatabases")]
public sealed class DataExplorerRealMssqlTests : IAsyncLifetime
{
    private const string Var = "DX_IT_MSSQL";
    private RealExplorer? _s;
    private SqlConnection? _admin;
    private MssqlTestDatabase? _database;

    private static string Connection() => Environment.GetEnvironmentVariable(Var)!;

    private RealExplorer S => _s!;

    private const string Drops = "DROP TABLE IF EXISTS it_net5_big; DROP TABLE IF EXISTS it_net5_items; DROP TABLE IF EXISTS [it_net5_order items]; DROP TABLE IF EXISTS it_net5_orders; DROP TABLE IF EXISTS it_net5_customers; DROP TABLE IF EXISTS it_net5_created; DROP TABLE IF EXISTS it_net5_exact";

    /// <summary>Runs SQL on the database directly (setup, read-back and inspection; never through the explorer).</summary>
    private async Task<List<object?[]>> Sql(string text)
    {
        await using var command = new SqlCommand(text, _admin);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<object?[]>();
        do
        {
            while (await reader.ReadAsync())
            {
                var row = new object?[reader.FieldCount];
                for (var i = 0; i < row.Length; i++) row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                rows.Add(row);
            }
        } while (await reader.NextResultAsync());
        return rows;
    }

    private async Task<long> Count(string table, string where = "1=1") => Convert.ToInt64((await Sql($"SELECT COUNT(*) AS n FROM {table} WHERE {where}"))[0][0]);

    public async Task InitializeAsync()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(Var))) return;
        // The database the connection string names is created when it is missing, and dropped at the end
        _database = await MssqlTestDatabase.EnsureAsync(Connection());
        _admin = new SqlConnection(Connection());
        await _admin.OpenAsync();
        await Sql(Drops);
        await Sql("CREATE TABLE it_net5_customers (id int IDENTITY(1,1) PRIMARY KEY, name nvarchar(40), email varchar(60), balance decimal(18,2), big bigint, created_at datetime2)");
        await Sql(@"WITH n AS (SELECT 1 AS i UNION ALL SELECT i + 1 FROM n WHERE i < 200)
            INSERT INTO it_net5_customers (name, email, balance, big, created_at)
            SELECT 'Customer ' + CAST(i AS varchar(10)), 'c' + CAST(i AS varchar(10)) + '@example.com', 13.37 + i - 1, 9007199254740993 + i, '2026-01-02T03:04:05' FROM n OPTION (MAXRECURSION 0)");
        await Sql("CREATE TABLE it_net5_orders (id int IDENTITY(1,1) PRIMARY KEY, customer_id int NOT NULL REFERENCES it_net5_customers (id), status varchar(20), total decimal(10,2), meta nvarchar(200))");
        await Sql("CREATE INDEX it_net5_orders_status_idx ON it_net5_orders (status)");
        await Sql("INSERT INTO it_net5_orders (customer_id, status, total, meta) SELECT id, CASE WHEN id % 2 = 0 THEN 'paid' ELSE 'open' END, id * 1.5, '{\"n\":' + CAST(id AS varchar(10)) + '}' FROM it_net5_customers");
        await Sql("CREATE TABLE [it_net5_order items] (id int PRIMARY KEY, order_id int, sku varchar(20), payload varbinary(16))");
        await Sql("INSERT INTO [it_net5_order items] VALUES (1, 1, 'sku-1', 0xDEADBEEF), (2, 1, 'sku-2', NULL)");
        await Sql("CREATE TABLE it_net5_items (id int IDENTITY(1,1) PRIMARY KEY, label varchar(40), qty int)");
        await Sql("INSERT INTO it_net5_items (label, qty) VALUES ('row 1', 1), ('row 2', 2), ('row 3', 3), ('row 4', 4), ('row 5', 5)");
        await Sql("CREATE TABLE it_net5_big (id int PRIMARY KEY, label varchar(40))");
        await Sql("WITH n AS (SELECT 1 AS i UNION ALL SELECT i + 1 FROM n WHERE i < 3500) INSERT INTO it_net5_big SELECT i, 'big ' + CAST(i AS varchar(10)) FROM n OPTION (MAXRECURSION 0)");
        _s = await RealExplorer.StartAsync(new RealExplorer.Setup
        {
            Language = DataExplorerLanguage.Sql,
            Dialect = DataExplorerDialect.Mssql,
            Make = () => new MssqlDataExplorerProvider(Connection()),
            Restricted = o =>
            {
                o.AllowedObjects = ["it_net5_customers", "dbo.it_net5_customers", "it_net5_items", "dbo.it_net5_items"];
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
            try { await Sql(Drops); } catch (Exception) { }
            await _admin.DisposeAsync();
        }
        if (_database != null) await _database.DisposeAsync();
    }

    private Task<DxResponse> Run(string source, string query, object? parameters = null, string? requestId = null, bool? confirmWrites = null, bool? confirmed = null) =>
        S.Run(source, query, parameters, requestId, confirmWrites, confirmed);

    private static string Raw(JsonElement element, string property) => element.GetProperty(property).GetRawText();

    private static List<string?> ColumnList(JsonElement set) => set.GetProperty("columns").EnumerateArray().Select(c => c.GetString()).ToList();

    private static string Rows(JsonElement set) => Raw(set, "rows");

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
        Assert.True(ro.GetProperty("readOnly").GetBoolean());
        Assert.Equal(1000, ro.GetProperty("maxRows").GetInt32());
        var caps = ro.GetProperty("capabilities");
        Assert.Equal("page", caps.GetProperty("browse").GetString());
        Assert.Equal("database", caps.GetProperty("cancel").GetString());
        foreach (var name in new[] { "objects", "describe", "browseSort", "count", "explain", "parameters", "multipleResults" }) Assert.True(caps.GetProperty(name).GetBoolean(), name);
        Assert.False(res.Body.EnumerateArray().Single(x => x.GetProperty("name").GetString() == "rw").GetProperty("readOnly").GetBoolean());
    }

    [DxRealFact(Var)]
    public async Task ListsObjectsWithTheSchemaAsNamespace_PagesThemAndSearchesByQ()
    {
        var all = (await S.Get("/objects?source=ro&q=it_net5_&size=100")).Body;
        var items = all.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal("it_net5_big,it_net5_customers,it_net5_items,it_net5_order items,it_net5_orders", string.Join(",", items.Select(o => o.GetProperty("name").GetString()).OrderBy(n => n, StringComparer.Ordinal)));
        Assert.All(items, o =>
        {
            Assert.Equal("dbo", o.GetProperty("namespace").GetString());
            Assert.Equal("table", o.GetProperty("type").GetString());
        });
        var p1 = (await S.Get("/objects?source=ro&q=it_net5_&size=2&page=1")).Body;
        var p2 = (await S.Get("/objects?source=ro&q=it_net5_&size=2&page=2")).Body;
        Assert.Equal(2, p1.GetProperty("items").GetArrayLength());
        Assert.NotEqual(p1.GetProperty("items")[0].GetProperty("name").GetString(), p2.GetProperty("items")[0].GetProperty("name").GetString());
        Assert.Equal(5, p1.GetProperty("total").GetInt32());
        var search = (await S.Get("/objects?source=ro&q=order")).Body;
        Assert.Equal("it_net5_order items,it_net5_orders", string.Join(",", search.GetProperty("items").EnumerateArray().Select(o => o.GetProperty("name").GetString()).OrderBy(n => n, StringComparer.Ordinal)));
    }

    [DxRealFact(Var)]
    public async Task DescribesATable_Columns_Keys_Indexes_ForeignKeys_Properties_ASample()
    {
        var res = (await S.Get("/objects/describe?source=ro&object=it_net5_orders")).Body;
        var fields = res.GetProperty("fields").EnumerateArray().ToDictionary(f => f.GetProperty("name").GetString()!);
        Assert.False(fields["id"].GetProperty("nullable").GetBoolean());
        Assert.Equal("primary", fields["id"].GetProperty("key").GetString());
        Assert.Equal("foreign", fields["customer_id"].GetProperty("key").GetString());
        Assert.False(fields["customer_id"].GetProperty("nullable").GetBoolean());
        var references = res.GetProperty("references").EnumerateArray().ToList();
        Assert.Single(references);
        Assert.Equal("[\"customer_id\"]", Raw(references[0], "fields"));
        Assert.Equal("[\"id\"]", Raw(references[0], "referencedFields"));
        var indexes = res.GetProperty("indexes").EnumerateArray().ToList();
        Assert.Contains(indexes, i => i.GetProperty("primary").GetBoolean() && Raw(i, "fields") == "[\"id\"]");
        Assert.Contains(indexes, i => i.GetProperty("name").GetString() == "it_net5_orders_status_idx" && Raw(i, "fields") == "[\"status\"]" && !i.GetProperty("unique").GetBoolean());
        Assert.True(res.GetProperty("properties").GetArrayLength() > 0);
        Assert.True(res.GetProperty("sample").GetProperty("rows").GetArrayLength() > 0);
    }

    [DxRealFact(Var)]
    public async Task DescribesATableWhoseNameHasASpace()
    {
        var res = (await S.Get("/objects/describe?source=ro&object=" + Uri.EscapeDataString("it_net5_order items"))).Body;
        var fields = res.GetProperty("fields").EnumerateArray().ToList();
        Assert.Equal("id,order_id,sku,payload", string.Join(",", fields.Select(f => f.GetProperty("name").GetString())));
        Assert.Contains("varbinary", fields.Single(f => f.GetProperty("name").GetString() == "payload").GetProperty("type").GetString());
    }

    [DxRealFact(Var)]
    public async Task Answers404UnknownObject_ForAnObjectThatDoesNotExistOrIsNotAPlainName()
    {
        foreach (var name in new[] { "nope", "dbo.nope", "it_net5_items]; DROP TABLE it_net5_items; --" })
        {
            var res = await S.Get("/objects/describe?source=ro&object=" + Uri.EscapeDataString(name));
            Assert.Equal(HttpStatusCode.NotFound, res.Status);
            Assert.Equal("unknown_object", res.Body.GetProperty("errorCode").GetString());
        }
        Assert.Equal(5, await Count("it_net5_items"));
    }

    // ── browse and count ──────────────────────────────────────────────

    [DxRealFact(Var)]
    public async Task PagesAndCounts()
    {
        var p1 = (await S.Post("/objects/browse", new { source = "ro", @object = "it_net5_customers", page = 1, size = 10 })).Body;
        Assert.True(p1.GetProperty("success").GetBoolean());
        Assert.Equal(1, p1.GetProperty("page").GetInt32());
        Assert.Equal(10, p1.GetProperty("size").GetInt32());
        Assert.Equal(10, p1.GetProperty("rowCount").GetInt32());
        Assert.Equal(200, p1.GetProperty("total").GetInt32());
        Assert.Equal("[\"id\",\"name\",\"email\",\"balance\",\"big\",\"created_at\"]", Raw(p1, "columns"));
        var p2 = (await S.Post("/objects/browse", new { source = "ro", @object = "it_net5_customers", page = 2, size = 100 })).Body;
        Assert.Equal(100, p2.GetProperty("rowCount").GetInt32());
        Assert.Equal(101, p2.GetProperty("rows")[0][0].GetInt32());
        var count = (await S.Post("/objects/count", new { source = "ro", @object = "it_net5_customers" })).Body;
        Assert.Equal("it_net5_customers", count.GetProperty("object").GetString());
        Assert.Equal(200, count.GetProperty("count").GetInt32());
        Assert.False(count.GetProperty("estimated").GetBoolean());
    }

    [DxRealFact(Var)]
    public async Task BrowsesADecimalAndABigintColumnExactly()
    {
        var res = (await S.Post("/objects/browse", new { source = "ro", @object = "it_net5_customers", size = 2, sort = new { field = "id" } })).Body;
        var columns = ColumnList(res);
        var row = res.GetProperty("rows")[0];
        Assert.Equal("9007199254740994", row[columns.IndexOf("big")].GetString());
        Assert.Equal("13.37", row[columns.IndexOf("balance")].GetString());
        Assert.Matches(@"decimal\(18,\s*2\)", res.GetProperty("columnTypes")[columns.IndexOf("balance")].GetString());
    }

    [DxRealFact(Var)]
    public async Task SortsAscendingAndDescending_OnADescribedFieldOnly()
    {
        var asc = (await S.Post("/objects/browse", new { source = "ro", @object = "it_net5_customers", size = 3, sort = new { field = "id" } })).Body;
        var desc = (await S.Post("/objects/browse", new { source = "ro", @object = "it_net5_customers", size = 3, sort = new { field = "id", descending = true } })).Body;
        Assert.Equal("1,2,3", string.Join(",", asc.GetProperty("rows").EnumerateArray().Select(r => r[0].GetRawText())));
        Assert.Equal("200,199,198", string.Join(",", desc.GetProperty("rows").EnumerateArray().Select(r => r[0].GetRawText())));
        var byDecimal = (await S.Post("/objects/browse", new { source = "ro", @object = "it_net5_customers", size = 2, sort = new { field = "balance", descending = true } })).Body;
        Assert.Equal("200,199", string.Join(",", byDecimal.GetProperty("rows").EnumerateArray().Select(r => r[0].GetRawText())));
        var bad = (await S.Post("/objects/browse", new { source = "ro", @object = "it_net5_customers", sort = new { field = "id]; DROP TABLE it_net5_items" } })).Body;
        Assert.False(bad.GetProperty("success").GetBoolean());
        Assert.Equal(5, await Count("it_net5_items"));
    }

    [DxRealFact(Var)]
    public async Task ReturnsOnlyTheFieldsTheSourceDoesNotDrop()
    {
        var res = (await S.Post("/objects/browse", new { source = "restricted", @object = "it_net5_customers", size = 2 })).Body;
        Assert.Equal("[\"id\",\"name\",\"email\",\"big\",\"created_at\"]", Raw(res, "columns"));
        Assert.Equal(5, res.GetProperty("rows")[0].GetArrayLength());
        var described = (await S.Get("/objects/describe?source=restricted&object=it_net5_customers")).Body;
        Assert.DoesNotContain("balance", described.GetProperty("fields").EnumerateArray().Select(f => f.GetProperty("name").GetString()));
        var executed = (await Run("restricted", "SELECT TOP 1 id, balance FROM it_net5_customers ORDER BY id")).FirstSet;
        Assert.Equal("[\"id\"]", Raw(executed, "columns"));
        Assert.Equal("[[1]]", Rows(executed));
    }

    [DxRealFact(Var)]
    public async Task BrowsesANameWithASpaceAndABinaryColumn()
    {
        var items = (await S.Post("/objects/browse", new { source = "ro", @object = "it_net5_order items", size = 5 })).Body;
        var columns = ColumnList(items);
        Assert.Contains("payload", columns);
        Assert.Equal("{\"$binary\":\"3q2+7w==\",\"size\":4}", items.GetProperty("rows")[0][columns.IndexOf("payload")].GetRawText());
        Assert.Equal(JsonValueKind.Null, items.GetProperty("rows")[1][columns.IndexOf("payload")].ValueKind);
    }

    [DxRealFact(Var)]
    public async Task AnswersUnknownObject_ForAnObjectThatIsNotListed()
    {
        var res = await S.Post("/objects/browse", new { source = "ro", @object = "dbo.nope", size = 3 });
        Assert.Equal(HttpStatusCode.NotFound, res.Status);
        Assert.Equal("unknown_object", res.Body.GetProperty("errorCode").GetString());
    }

    // ── execute ───────────────────────────────────────────────────────

    [DxRealFact(Var)]
    public async Task RunsARead_AndNamesTheColumnTypes()
    {
        var set = (await Run("ro", "SELECT TOP 2 id, name, balance, big, created_at FROM it_net5_customers ORDER BY id")).FirstSet;
        Assert.Equal("[\"id\",\"name\",\"balance\",\"big\",\"created_at\"]", Raw(set, "columns"));
        var types = set.GetProperty("columnTypes").EnumerateArray().Select(t => t.GetString()).ToList();
        Assert.Equal("int", types[0]);
        Assert.Matches(@"nvarchar\(40\)", types[1]);
        Assert.Matches(@"decimal\(18,\s*2\)", types[2]);
        Assert.Equal("bigint", types[3]);
        Assert.Matches("datetime2", types[4]);
        Assert.Equal(2, set.GetProperty("rowCount").GetInt32());
        var first = set.GetProperty("rows")[0];
        Assert.Equal("9007199254740994", first[3].GetString());
        Assert.Equal("13.37", first[2].GetString());
        Assert.Matches(@"^2026-01-02T03:04:05(\.\d{3,7})?Z$", first[4].GetString());
    }

    [DxRealFact(Var)]
    public async Task CarriesValuesJsonCannot_64BitIntegers_Decimals_Binary_Dates_Null()
    {
        var mixed = (await Run("ro", "SELECT CAST(9007199254740993 AS bigint) AS a, CAST('1234567890123.45' AS decimal(15,2)) AS b, 0xDEADBEEF AS c, NULL AS e, CAST(42 AS int) AS f, CAST('2026-01-02' AS date) AS g, CAST(1.5 AS float) AS h, CAST('2026-01-02T03:04:05' AS datetime2) AS j, CAST(1234.5678 AS money) AS m, CAST(0 AS bit) AS bt, CAST('4F1B2D3C-0000-0000-0000-000000000001' AS uniqueidentifier) AS u")).FirstSet;
        Assert.False(mixed.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String);
        var row = mixed.GetProperty("rows")[0];
        Assert.Equal("9007199254740993", row[0].GetString());
        Assert.Equal("1234567890123.45", row[1].GetString());
        Assert.Equal("{\"$binary\":\"3q2+7w==\",\"size\":4}", row[2].GetRawText());
        Assert.Equal(JsonValueKind.Null, row[3].ValueKind);
        Assert.Equal(42, row[4].GetInt32());
        Assert.Equal("2026-01-02", row[5].GetString());
        Assert.Equal(1.5, row[6].GetDouble());
        Assert.Matches(@"^2026-01-02T03:04:05(\.\d+)?Z$", row[7].GetString());
        Assert.Equal("1234.5678", row[8].GetString());
        Assert.False(row[9].GetBoolean());
        Assert.Equal("4f1b2d3c-0000-0000-0000-000000000001", row[10].GetString()!.ToLowerInvariant());
    }

    [DxRealFact(Var)]
    public async Task ReadsADecimalAndMoneyExactly_With30DigitValues_AndTheTypesRoundTrip()
    {
        // 30 digits: more than a System.Decimal holds with this scale (it stops at 28 to 29), so the provider has to read the exact text
        await Sql("CREATE TABLE it_net5_exact (id int PRIMARY KEY, d38 decimal(38,8), d30 decimal(30,0), m money, sm smallmoney, neg decimal(38,10))");
        await Sql("INSERT INTO it_net5_exact VALUES (1, 1234567890123456789012.12345678, 123456789012345678901234567890, 922337203685477.5807, 214748.3647, -1234567890123456789012345678.1234567891), (2, 0.00000001, 1, -922337203685477.5808, -214748.3648, 0)");
        var set = (await Run("ro", "SELECT d38, d30, m, sm, neg FROM it_net5_exact ORDER BY id")).FirstSet;
        Assert.Equal("[[\"1234567890123456789012.12345678\",\"123456789012345678901234567890\",\"922337203685477.5807\",\"214748.3647\",\"-1234567890123456789012345678.1234567891\"],[\"0.00000001\",\"1\",\"-922337203685477.5808\",\"-214748.3648\",\"0.0000000000\"]]", Rows(set));
        Assert.Matches(@"decimal\(38,\s*8\)", set.GetProperty("columnTypes")[0].GetString());
        // Browse and export carry the same text
        var browse = (await S.Post("/objects/browse", new { source = "ro", @object = "it_net5_exact", size = 5, sort = new { field = "id" } })).Body;
        Assert.Equal("1234567890123456789012.12345678", browse.GetProperty("rows")[0][ColumnList(browse).IndexOf("d38")].GetString());
        Assert.Equal("123456789012345678901234567890", browse.GetProperty("rows")[0][ColumnList(browse).IndexOf("d30")].GetString());
        Assert.Equal("922337203685477.5807", browse.GetProperty("rows")[0][ColumnList(browse).IndexOf("m")].GetString());
        var exported = JsonSerializer.Deserialize<JsonElement>((await S.Download(new { source = "ro", query = "SELECT d38, d30, m FROM it_net5_exact WHERE id = 1", format = "json" })).Bytes);
        Assert.Equal("{\"d38\":\"1234567890123456789012.12345678\",\"d30\":\"123456789012345678901234567890\",\"m\":\"922337203685477.5807\"}", exported[0].GetRawText());
        // A parameter sent as exact text finds the row, and its neighbour is not found by a value one unit away
        var hit = (await S.Post("/execute", new { source = "ro", query = "SELECT id FROM it_net5_exact WHERE d30 = @v", parameters = new { v = "123456789012345678901234567890" }, parameterTypes = new { v = "decimal" } })).Body;
        Assert.Equal("[[1]]", Rows(hit.GetProperty("results")[0]));
        var near = (await S.Post("/execute", new { source = "ro", query = "SELECT id FROM it_net5_exact WHERE d30 = @v", parameters = new { v = "123456789012345678901234567891" }, parameterTypes = new { v = "decimal" } })).Body;
        Assert.Equal("[]", Rows(near.GetProperty("results")[0]));
        var money = (await S.Post("/execute", new { source = "ro", query = "SELECT id FROM it_net5_exact WHERE m = @v", parameters = new { v = "922337203685477.5807" }, parameterTypes = new { v = "decimal" } })).Body;
        Assert.Equal("[[1]]", Rows(money.GetProperty("results")[0]));
    }

    [DxRealFact(Var)]
    public async Task KeepsTwoColumnsWithTheSameName()
    {
        var set = (await Run("ro", "SELECT TOP 2 c.id, o.id FROM it_net5_customers c JOIN it_net5_orders o ON o.customer_id = c.id ORDER BY o.id")).FirstSet;
        Assert.Equal("[\"id\",\"id\"]", Raw(set, "columns"));
        Assert.Equal(JsonValueKind.Array, set.GetProperty("rows")[0].ValueKind);
        Assert.Equal(2, set.GetProperty("rows")[0].GetArrayLength());
    }

    [DxRealFact(Var)]
    public async Task BindsNamedParameters_ABigintAndADecimalExactly()
    {
        var res = await Run("ro", "SELECT id, name FROM it_net5_customers WHERE id = @id OR name = @name ORDER BY id", new { id = 2, name = "Customer 5" });
        Assert.Equal("[[2,\"Customer 2\"],[5,\"Customer 5\"]]", Rows(res.FirstSet));
        var big = (await S.Post("/execute", new { source = "ro", query = "SELECT id FROM it_net5_customers WHERE big = @big", parameters = new { big = "9007199254740994" }, parameterTypes = new { big = "integer" } })).Body;
        Assert.Equal("[[1]]", Rows(big.GetProperty("results")[0]));
        var dec = (await S.Post("/execute", new { source = "ro", query = "SELECT id FROM it_net5_customers WHERE balance = @b", parameters = new { b = "14.37" }, parameterTypes = new { b = "decimal" } })).Body;
        Assert.Equal("[[2]]", Rows(dec.GetProperty("results")[0]));
    }

    [DxRealFact(Var)]
    public async Task BindsAStringWithQuotesAndBrackets_AndANumber_AsData()
    {
        const string text = "it's a ] back\\slash '; DROP TABLE it_net5_items;--";
        var res = await Run("ro", "SELECT @s AS s, @n AS n", new { s = text, n = 5 });
        var row = res.FirstSet.GetProperty("rows")[0];
        Assert.Equal(text, row[0].GetString());
        Assert.Equal(5, row[1].GetInt32());
        Assert.Equal(5, await Count("it_net5_items"));
    }

    [DxRealFact(Var)]
    public async Task ReturnsEveryRecordsetOfABatchAsItsOwnSet()
    {
        var res = (await Run("ro", "SELECT 1 AS a; SELECT 2 AS b, 3 AS c")).Body;
        Assert.Equal(2, res.GetProperty("results").GetArrayLength());
        Assert.Equal("[\"b\",\"c\"]", Raw(res.GetProperty("results")[1], "columns"));
        Assert.Equal("[[2,3]]", Rows(res.GetProperty("results")[1]));
    }

    [DxRealFact(Var)]
    public async Task ReturnsTheSetsThatCompleted_AndRollsEverythingBack_WhenAStatementInTheMiddleFails()
    {
        var before = await Count("it_net5_items");
        var res = (await Run("rw", "INSERT INTO it_net5_items (label, qty) VALUES ('batch', 1); SELECT 1 AS ok; SELECT CAST('x' AS int); INSERT INTO it_net5_items (label, qty) VALUES ('batch2', 2)")).Body;
        Assert.False(res.GetProperty("success").GetBoolean());
        Assert.Matches("(?i)convert|conversion", res.GetProperty("error").GetString());
        Assert.Equal(4, res.GetProperty("results").GetArrayLength());
        Assert.Matches("(?i)not run", res.GetProperty("results")[3].GetProperty("error").GetString());
        Assert.Equal("[\"ok\"]", Raw(res.GetProperty("results")[1], "columns"));
        Assert.Equal("[[1]]", Rows(res.GetProperty("results")[1]));
        Assert.Equal(before, await Count("it_net5_items"));
    }

    [DxRealFact(Var)]
    public async Task StopsReadingAtMaxRows_AndTheStatementAfterACappedSelectStillRuns()
    {
        var started = DateTime.UtcNow;
        var set = (await Run("ro", "SELECT a.id, b.id AS b, c.id AS c FROM it_net5_customers a, it_net5_customers b, it_net5_customers c")).FirstSet;
        Assert.Equal(1000, set.GetProperty("rowCount").GetInt32());
        Assert.True(set.GetProperty("truncated").GetBoolean());
        Assert.True((DateTime.UtcNow - started).TotalMilliseconds < 8000);
        var batch = (await Run("ro", "SELECT a.id FROM it_net5_customers a, it_net5_customers b, it_net5_customers c; SELECT 7 AS later")).Body;
        Assert.Equal(2, batch.GetProperty("results").GetArrayLength());
        Assert.Equal(1000, batch.GetProperty("results")[0].GetProperty("rowCount").GetInt32());
        Assert.True(batch.GetProperty("results")[0].GetProperty("truncated").GetBoolean());
        Assert.Equal("[\"later\"]", Raw(batch.GetProperty("results")[1], "columns"));
        Assert.Equal("[[7]]", Rows(batch.GetProperty("results")[1]));
    }

    [DxRealFact(Var)]
    public async Task RefusesAWaitOnAReadOnlySource() =>
        Assert.False((await Run("ro", "WAITFOR DELAY '00:00:01'")).Body.GetProperty("success").GetBoolean());

    // ── read-only ─────────────────────────────────────────────────────

    [DxRealFact(Var)]
    public async Task RefusesEveryWayToWriteOrEndTheTransactionThatTheTextChecksKnow_AndLeavesTheDataAlone()
    {
        var before = await Sql("SELECT COUNT(*) AS n, SUM(qty) AS q FROM it_net5_items");
        foreach (var query in new[]
        {
            "INSERT INTO it_net5_items (label, qty) VALUES ('x', 1)",
            "UPDATE it_net5_items SET qty = 0",
            "DELETE FROM it_net5_items",
            "DROP TABLE it_net5_items",
            "TRUNCATE TABLE it_net5_items",
            "SELECT 1 x COMMIT",
            "SELECT 1 ilike DROP TABLE it_net5_items",
            "SELECT 1 DELETE ..it_net5_items",
            "SELECT 1 EXEC sp_who",
            "SELECT 1 SHUTDOWN",
            "SELECT 1eDROP TABLE it_net5_items",
            "SELECT 1 Aſ DROP TABLE it_net5_items",
            "SELECT * INTO it_net5_created FROM it_net5_items",
            "SELECT 1 FROM it_net5_items SET NOCOUNT ON",
        })
        {
            var res = (await Run("ro", query)).Body;
            Assert.False(res.GetProperty("success").GetBoolean(), query);
            Assert.Equal("read_only", res.GetProperty("errorCode").GetString());
        }
        Assert.Equal(before[0], (await Sql("SELECT COUNT(*) AS n, SUM(qty) AS q FROM it_net5_items"))[0]);
        Assert.Null((await Sql("SELECT OBJECT_ID('it_net5_created') AS id"))[0][0]);
    }

    [DxRealFact(Var)]
    public async Task RollsTheReadOnlyTransactionBack_APlainReadLeavesNothing()
    {
        var before = await Count("it_net5_items");
        var res = (await Run("ro", "SELECT COUNT(*) AS n FROM it_net5_items")).FirstSet;
        Assert.Equal($"[[{before}]]", Rows(res));
    }

    [DxRealFact(Var)]
    public async Task RunsTheReadsTheGrammarAllows_OffsetFetch_Case_MergeHints_BracketedReservedWords()
    {
        foreach (var query in new[]
        {
            "SELECT id FROM it_net5_items ORDER BY id OFFSET 1 ROWS FETCH NEXT 2 ROWS ONLY",
            "SELECT CASE WHEN qty > 2 THEN 1 ELSE 0 END AS big FROM it_net5_items",
            "SELECT a.id FROM it_net5_items a INNER MERGE JOIN it_net5_items b ON a.id = b.id",
            "SELECT 1 UNION SELECT 2 OPTION (MERGE UNION)",
            "SELECT TOP 1 id AS [open], qty AS [close] FROM it_net5_items",
            "(SELECT 1 AS a) UNION (SELECT 2)",
            "SELECT 1e AS a, 1.5e+ AS b",
        })
        {
            var res = (await Run("ro", query)).Body;
            Assert.True(res.GetProperty("success").GetBoolean(), query + " -> " + res.GetRawText());
        }
    }

    // ── writes ────────────────────────────────────────────────────────

    [DxRealFact(Var)]
    public async Task InsertsUpdatesAndDeletes_WithAffectedCounts()
    {
        var ins = (await Run("rw", "INSERT INTO it_net5_items (label, qty) VALUES ('w1', 10), ('w2', 10), ('w3', 11)")).Body;
        Assert.True(ins.GetProperty("success").GetBoolean());
        Assert.Equal(3, ins.GetProperty("affectedRows").GetInt32());
        var upd = (await Run("rw", "UPDATE it_net5_items SET qty = 99 WHERE qty = 10")).Body;
        Assert.Equal(2, upd.GetProperty("affectedRows").GetInt32());
        Assert.Equal(2, await Count("it_net5_items", "qty = 99"));
        var del = (await Run("rw", "DELETE FROM it_net5_items WHERE label LIKE 'w%'")).Body;
        Assert.Equal(3, del.GetProperty("affectedRows").GetInt32());
    }

    [DxRealFact(Var)]
    public async Task AsksForConfirmationWithAnEstimateFromTheDatabase_ThenRunsTheConfirmedRequest()
    {
        const string query = "UPDATE it_net5_items SET qty = qty + 100 WHERE qty <= 5";
        var first = (await Run("rw", query, confirmWrites: true)).Body;
        Assert.False(first.GetProperty("success").GetBoolean());
        Assert.Equal("confirmation_required", first.GetProperty("errorCode").GetString());
        var statement = first.GetProperty("confirmation").GetProperty("statements")[0];
        Assert.Equal(JsonValueKind.String, statement.GetProperty("kind").ValueKind);
        Assert.Contains("it_net5_items", statement.GetProperty("object").GetString());
        Assert.Equal(5, statement.GetProperty("estimatedRows").GetInt32());
        Assert.Equal(0, await Count("it_net5_items", "qty > 100"));
        var second = (await Run("rw", query, confirmWrites: true, confirmed: true)).Body;
        Assert.True(second.GetProperty("success").GetBoolean());
        Assert.Equal(5, second.GetProperty("affectedRows").GetInt32());
        await Sql("UPDATE it_net5_items SET qty = qty - 100 WHERE qty > 100");
    }

    [DxRealFact(Var)]
    public async Task AStatementThatRunsAfterACappedReadInTheSameScriptStillWrites()
    {
        var before = await Count("it_net5_items");
        var res = (await Run("rw", "SELECT a.id FROM it_net5_customers a, it_net5_customers b, it_net5_customers c; UPDATE it_net5_items SET qty = qty WHERE label = 'row 1'; INSERT INTO it_net5_items (label, qty) VALUES ('after', 1)")).Body;
        Assert.True(res.GetProperty("success").GetBoolean(), res.GetRawText());
        Assert.Equal(before + 1, await Count("it_net5_items"));
        await Sql("DELETE FROM it_net5_items WHERE label = 'after'");
    }

    [DxRealFact(Var)]
    public async Task RunsAScriptOfAVariableAndASelect_AndAsksForAWriteBehindIt()
    {
        var res = await Run("rw", "DECLARE @x int = 2; SELECT @x + 1 AS y", confirmWrites: true);
        Assert.True(res.Body.GetProperty("success").GetBoolean());
        var sets = res.Body.TryGetProperty("results", out var results) ? results : default;
        var last = sets.ValueKind == JsonValueKind.Array ? sets[sets.GetArrayLength() - 1] : res.Body;
        Assert.Equal(3, last.GetProperty("rows")[0][0].GetInt32());
        var first = (await Run("rw", "DECLARE @x int = 2; DELETE FROM it_net5_items WHERE qty = -1", confirmWrites: true)).Body;
        Assert.False(first.GetProperty("success").GetBoolean());
        Assert.Equal("confirmation_required", first.GetProperty("errorCode").GetString());
    }

    [DxRealFact(Var)]
    public async Task CreatesAndDropsAnObjectThroughTheExplorer()
    {
        Assert.True((await Run("rw", "CREATE TABLE it_net5_created (id int)")).Body.GetProperty("success").GetBoolean());
        Assert.NotNull((await Sql("SELECT OBJECT_ID('it_net5_created') AS id"))[0][0]);
        Assert.True((await Run("rw", "DROP TABLE it_net5_created")).Body.GetProperty("success").GetBoolean());
    }

    [DxRealFact(Var)]
    public async Task AHiddenWriteBehindAReadIsAskedAbout_NotRunAsARead()
    {
        var first = (await Run("rw", "SELECT 1 x DELETE FROM it_net5_items WHERE qty = -1", confirmWrites: true)).Body;
        Assert.Equal("confirmation_required", first.GetProperty("errorCode").GetString());
        var silent = (await Run("rw", "SELECT 1 ilike DELETE FROM it_net5_items WHERE qty = -1", confirmWrites: true)).Body;
        Assert.Equal("confirmation_required", silent.GetProperty("errorCode").GetString());
    }

    // ── policy on the restricted source ───────────────────────────────

    [DxRealFact(Var)]
    public async Task ListsAndDescribesOnlyTheAllowedObjects()
    {
        var list = (await S.Get("/objects?source=restricted&size=100&q=it_net5_")).Body;
        Assert.Equal("it_net5_customers,it_net5_items", string.Join(",", list.GetProperty("items").EnumerateArray().Select(o => o.GetProperty("name").GetString()).OrderBy(n => n, StringComparer.Ordinal)));
        Assert.Equal(HttpStatusCode.NotFound, (await S.Get("/objects/describe?source=restricted&object=" + Uri.EscapeDataString("it_net5_order items"))).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await S.Post("/objects/browse", new { source = "restricted", @object = "it_net5_orders" })).Status);
    }

    [DxRealFact(Var)]
    public async Task RefusesAQueryOnATableOutsideAllowedObjects_InTheSpellingsSqlServerReads()
    {
        foreach (var query in new[]
        {
            "SELECT * FROM it_net5_orders",
            "SELECT * FROM [it_net5_order items]",
            "SELECT * FROM it_net5_customers c JOIN it_net5_orders o ON o.customer_id = c.id",
            "SELECT * FROM dbo.it_net5_orders",
            "SELECT * FROM ..it_net5_orders",
            "SELECT * FROM it_net5_customers limit, it_net5_orders",
            "SELECT * FROM ##anything",
            "SELECT * FROM it_net5_customers JOIN #t ON 1=1",
            "SELECT * FROM @tv",
            "SELECT 1eFROM it_net5_orders",
        })
        {
            var res = (await Run("restricted", query)).Body;
            Assert.False(res.GetProperty("success").GetBoolean(), query);
            Assert.Equal("object_not_allowed", res.GetProperty("errorCode").GetString());
        }
    }

    [DxRealFact(Var)]
    public async Task MasksTheColumnInBrowseExecuteAndDescribe_AndALookAlikeSpellingToo()
    {
        var browse = (await S.Post("/objects/browse", new { source = "restricted", @object = "it_net5_customers", size = 2 })).Body;
        var columns = ColumnList(browse);
        Assert.All(browse.GetProperty("rows").EnumerateArray(), r => Assert.Equal("***", r[columns.IndexOf("email")].GetString()));
        Assert.Equal("Customer 1", browse.GetProperty("rows")[0][columns.IndexOf("name")].GetString());
        var exec = (await Run("restricted", "SELECT TOP 2 id, email FROM it_net5_customers ORDER BY id")).FirstSet;
        Assert.Equal("[[1,\"***\"],[2,\"***\"]]", Rows(exec));
        Assert.DoesNotContain("@example.com", (await Run("restricted", "SELECT TOP 1 email AS contact FROM it_net5_customers")).Body.GetRawText());
        var star = (await Run("restricted", "SELECT TOP 1 * FROM it_net5_customers")).FirstSet;
        Assert.Equal("***", star.GetProperty("rows")[0][ColumnList(star).IndexOf("email")].GetString());
        // SQL Server resolves a fullwidth spelling to the column; the text is refused
        var fullwidth = (await Run("restricted", "SELECT TOP 1 ｅｍａｉｌ FROM it_net5_customers")).Body;
        Assert.False(fullwidth.GetProperty("success").GetBoolean());
        Assert.Contains("U+FF45", fullwidth.GetProperty("error").GetString());
        var arithmetic = (await Run("restricted", "SELECT TOP 1 email + 1 FROM it_net5_customers")).Body;
        Assert.False(arithmetic.GetProperty("success").GetBoolean());
        Assert.Equal("masked_column", arithmetic.GetProperty("errorCode").GetString());
        var described = (await S.Get("/objects/describe?source=restricted&object=it_net5_customers")).Body;
        Assert.True(described.GetProperty("fields").EnumerateArray().Single(f => f.GetProperty("name").GetString() == "email").GetProperty("masked").GetBoolean());
        Assert.DoesNotContain("@example.com", described.GetProperty("sample").GetRawText());
    }

    // ── explain ───────────────────────────────────────────────────────

    [DxRealFact(Var)]
    public async Task AnswersAPlanTree_ForAnIndexedQueryAndForAScan()
    {
        var indexed = (await S.Post("/explain", new { source = "ro", query = "SELECT id, status FROM it_net5_orders WHERE status = 'paid'" })).Body;
        Assert.Equal("tree", indexed.GetProperty("format").GetString());
        Assert.Contains("it_net5_orders_status_idx", indexed.GetProperty("plan").GetRawText());
        var plain = (await S.Post("/explain", new { source = "ro", query = "SELECT * FROM it_net5_orders WHERE total = 3.5" })).Body;
        Assert.Equal("tree", plain.GetProperty("format").GetString());
        Assert.DoesNotContain("it_net5_orders_status_idx", plain.GetProperty("plan").GetRawText());
        Assert.Contains("ShowPlanXML", plain.GetProperty("raw").GetString());
    }

    [DxRealFact(Var)]
    public async Task ExplainDoesNotRunTheStatement_AndTheSessionIsBackToNormal()
    {
        var before = await Count("it_net5_items");
        var res = await S.Post("/explain", new { source = "rw", query = "DELETE FROM it_net5_items" });
        Assert.Equal(HttpStatusCode.OK, res.Status);
        Assert.Equal(before, await Count("it_net5_items"));
        Assert.True((await Run("rw", "SELECT 1 AS ok")).Body.GetProperty("success").GetBoolean());
    }

    // ── cancel and timeout ────────────────────────────────────────────

    private async Task<long> Waiting() =>
        Convert.ToInt64((await Sql("SELECT COUNT(*) AS n FROM sys.dm_exec_requests r CROSS APPLY sys.dm_exec_sql_text(r.sql_handle) t WHERE t.text LIKE '%WAITFOR DELAY ''00:00:20''%' AND t.text NOT LIKE '%dm_exec_requests%'"))[0][0]);

    [DxRealFact(Var)]
    public async Task StopsASlowStatementOnPostCancel_AndTheDatabaseStopsRunningIt()
    {
        var requestId = RealExplorer.Rid("ms");
        var pending = Run("rw", "WAITFOR DELAY '00:00:20'", requestId: requestId);
        Assert.True(await RealExplorer.UntilAsync(async () => await Waiting() > 0, 50));
        Assert.Equal(1, await Waiting());
        var started = DateTime.UtcNow;
        Assert.Equal(HttpStatusCode.NoContent, (await S.Post("/cancel", new { requestId })).Status);
        var res = (await pending).Body;
        Assert.True((DateTime.UtcNow - started).TotalMilliseconds < 5000);
        Assert.False(res.GetProperty("success").GetBoolean());
        Assert.Equal("cancelled", res.GetProperty("errorCode").GetString());
        Assert.True(await RealExplorer.UntilAsync(async () => await Waiting() == 0, 30));
        Assert.Equal(0, await Waiting());
    }

    [DxRealFact(Var)]
    public async Task Answers404ForARequestIdThatIsNotRunning() =>
        Assert.Equal(HttpStatusCode.NotFound, (await S.Post("/cancel", new { requestId = RealExplorer.Rid("none") })).Status);

    [DxRealFact(Var)]
    public async Task AnswersTimeoutAfterTheSourceTimeout_AndTheDatabaseStoppedToo()
    {
        var started = DateTime.UtcNow;
        var res = (await Run("short", "WAITFOR DELAY '00:00:20'")).Body;
        Assert.True((DateTime.UtcNow - started).TotalMilliseconds < 6000);
        Assert.False(res.GetProperty("success").GetBoolean());
        Assert.Equal("timeout", res.GetProperty("errorCode").GetString());
        Assert.True(await RealExplorer.UntilAsync(async () => await Waiting() == 0, 30));
        Assert.Equal(0, await Waiting());
    }

    // ── export ────────────────────────────────────────────────────────

    [DxRealFact(Var)]
    public async Task ExportsAQueryAsCsvJsonAndNdjson_MoreRowsThanOneChunk()
    {
        const string query = "SELECT id, label FROM it_net5_big ORDER BY id";
        var csv = await S.Download(new { source = "ro", query, format = "csv" });
        Assert.Equal(HttpStatusCode.OK, csv.Status);
        Assert.Contains("csv", csv.Raw.Content.Headers.ContentType!.MediaType);
        var lines = csv.Text.TrimStart('﻿').Trim().Split("\r\n");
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
        var res = await S.Download(new { source = "ro", @object = "it_net5_big", format = "ndjson" });
        Assert.Equal(HttpStatusCode.OK, res.Status);
        Assert.Equal(3500, res.Text.Trim().Split('\n').Length);
    }

    [DxRealFact(Var)]
    public async Task ExportsExact64BitIntegersAndDecimals()
    {
        var res = JsonSerializer.Deserialize<JsonElement>((await S.Download(new { source = "ro", query = "SELECT TOP 1 big, balance FROM it_net5_customers ORDER BY id", format = "json" })).Bytes);
        Assert.Equal(1, res.GetArrayLength());
        Assert.Equal("{\"big\":\"9007199254740994\",\"balance\":\"13.37\"}", res[0].GetRawText());
    }

    [DxRealFact(Var)]
    public async Task StopsAtTheExportRowLimit_AndSaysWhichLimitItWas()
    {
        await using var capped = await RealExplorer.StartAsync(new RealExplorer.Setup
        {
            Dialect = DataExplorerDialect.Mssql,
            Make = () => new MssqlDataExplorerProvider(Connection()),
            Common = o => o.ExportMaxRows = 1200,
        });
        var res = await capped.Download(new { source = "ro", query = "SELECT id FROM it_net5_big ORDER BY id", format = "ndjson" });
        Assert.Equal(HttpStatusCode.OK, res.Status);
        Assert.Equal("1200", res.Raw.Headers.GetValues("X-Qd-Export-Max-Rows").Single());
        Assert.Equal(1200, res.Text.Trim().Split('\n').Length);
    }

    [DxRealFact(Var)]
    public async Task RefusesToExportAStatementThatIsNotARead_OnTheWritableSourceToo()
    {
        var before = await Count("it_net5_items");
        var res = await S.Download(new { source = "rw", query = "DELETE FROM it_net5_items", format = "csv" });
        Assert.Equal(HttpStatusCode.OK, res.Status);
        Assert.Contains("json", res.Raw.Content.Headers.ContentType!.MediaType);
        Assert.False(res.Body.GetProperty("success").GetBoolean());
        Assert.Equal("not_supported", res.Body.GetProperty("errorCode").GetString());
        Assert.Equal(before, await Count("it_net5_items"));
    }
}

/// <summary>Relations and access against a real SQL Server, with a login that holds one grant (port of the second part of Node's <c>data-explorer-real-mssql.test.ts</c>).</summary>
[Collection("DataExplorerRealDatabases")]
public sealed class DataExplorerRealMssqlRelationsAccessTests : IAsyncLifetime
{
    private const string Var = "DX_IT_MSSQL";
    private const string Login = "it_net5_rel_ro";
    private const string Password = "It_net5_rel_pw1!";
    private RealExplorer? _s;
    private SqlConnection? _admin;
    private MssqlTestDatabase? _database;

    private static string Connection() => Environment.GetEnvironmentVariable(Var)!;

    private static string ConnectionAs(string user, string password) =>
        new SqlConnectionStringBuilder(Connection()) { UserID = user, Password = password }.ConnectionString;

    private RealExplorer S => _s!;

    private async Task<List<object?[]>> Sql(string text)
    {
        await using var command = new SqlCommand(text, _admin);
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

    public async Task InitializeAsync()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(Var))) return;
        _database = await MssqlTestDatabase.EnsureAsync(Connection());
        _admin = new SqlConnection(Connection());
        await _admin.OpenAsync();
        // The pooled connections of the login of an earlier test keep it logged in
        SqlConnection.ClearAllPools();
        await Sql("DROP TABLE IF EXISTS it_net5_rel_child; DROP TABLE IF EXISTS it_net5_rel_parent");
        await Sql($"IF EXISTS (SELECT 1 FROM sys.database_principals WHERE name = '{Login}') DROP USER {Login}");
        await Sql($"IF EXISTS (SELECT 1 FROM sys.server_principals WHERE name = '{Login}') DROP LOGIN {Login}");
        await Sql("CREATE TABLE it_net5_rel_parent (a int NOT NULL, b int NOT NULL, note varchar(20), PRIMARY KEY (a, b))");
        await Sql(@"CREATE TABLE it_net5_rel_child (id int PRIMARY KEY, pa int, pb int, up int NULL,
            CONSTRAINT it_net5_rel_self FOREIGN KEY (up) REFERENCES it_net5_rel_child (id),
            CONSTRAINT it_net5_rel_pair FOREIGN KEY (pa, pb) REFERENCES it_net5_rel_parent (a, b) ON DELETE CASCADE ON UPDATE SET NULL)");
        await Sql($"CREATE LOGIN {Login} WITH PASSWORD = '{Password}', CHECK_POLICY = OFF");
        await Sql($"CREATE USER {Login} FOR LOGIN {Login}");
        await Sql($"GRANT SELECT ON dbo.it_net5_rel_parent TO {Login}");
        _s = await RealExplorer.StartWithAsync(DataExplorerLanguage.Sql, DataExplorerDialect.Mssql,
            (new MssqlDataExplorerProvider(Connection()), "adm", null),
            (new MssqlDataExplorerProvider(Connection()), "allow", o => o.AllowedObjects = ["it_net5_rel_parent", "dbo.it_net5_rel_parent"]),
            (new MssqlDataExplorerProvider(Connection()), "drop", o => o.DropColumns = ["pa"]),
            (new MssqlDataExplorerProvider(ConnectionAs(Login, Password)), "ro", null));
    }

    public async Task DisposeAsync()
    {
        if (_s != null) await _s.DisposeAsync();
        SqlConnection.ClearAllPools();
        if (_admin != null)
        {
            try { await Sql("DROP TABLE IF EXISTS it_net5_rel_child; DROP TABLE IF EXISTS it_net5_rel_parent"); } catch (Exception) { }
            try { await Sql($"IF EXISTS (SELECT 1 FROM sys.database_principals WHERE name = '{Login}') DROP USER {Login}"); } catch (Exception) { }
            try { await Sql($"IF EXISTS (SELECT 1 FROM sys.server_principals WHERE name = '{Login}') DROP LOGIN {Login}"); } catch (Exception) { }
            await _admin.DisposeAsync();
        }
        if (_database != null) await _database.DisposeAsync();
    }

    private static string Raw(JsonElement element, string property) => element.GetProperty(property).GetRawText();

    private static JsonElement Object(JsonElement res, string name) => res.GetProperty("objects").EnumerateArray().Single(o => o.GetProperty("name").GetString() == name);

    [DxRealFact(Var)]
    public async Task ListsTheTablesWithTheirKeysAndTheForeignKeysAmongThem()
    {
        var res = (await S.Get("/relations?source=adm&q=it_net5_rel")).Body;
        Assert.False(res.GetProperty("truncated").GetBoolean());
        var parent = Object(res, "it_net5_rel_parent");
        Assert.Equal("a,b", string.Join(",", parent.GetProperty("fields").EnumerateArray().Where(f => f.TryGetProperty("key", out var k) && k.GetString() == "primary").Select(f => f.GetProperty("name").GetString())));
        var relations = res.GetProperty("relations").EnumerateArray().ToList();
        // a composite foreign key, in key order, with its rules
        var pair = relations.Single(r => r.GetProperty("name").GetString() == "it_net5_rel_pair");
        Assert.Equal("it_net5_rel_child", pair.GetProperty("from").GetProperty("object").GetString());
        Assert.Equal("[\"pa\",\"pb\"]", Raw(pair.GetProperty("from"), "fields"));
        Assert.Equal("it_net5_rel_parent", pair.GetProperty("to").GetProperty("object").GetString());
        Assert.Equal("[\"a\",\"b\"]", Raw(pair.GetProperty("to"), "fields"));
        Assert.Equal("cascade", pair.GetProperty("onDelete").GetString());
        Assert.Equal("set null", pair.GetProperty("onUpdate").GetString());
        // a table that references itself
        var self = relations.Single(r => r.GetProperty("name").GetString() == "it_net5_rel_self");
        Assert.Equal("it_net5_rel_child", self.GetProperty("from").GetProperty("object").GetString());
        Assert.Equal("[\"up\"]", Raw(self.GetProperty("from"), "fields"));
        Assert.Equal("it_net5_rel_child", self.GetProperty("to").GetProperty("object").GetString());
        Assert.Equal("[\"id\"]", Raw(self.GetProperty("to"), "fields"));
    }

    [DxRealFact(Var)]
    public async Task NarrowsBySearchTextAndLimit_AndAppliesAllowedObjectsAndDropColumns()
    {
        var one = (await S.Get("/relations?source=adm&q=it_net5_rel&limit=1")).Body;
        Assert.True(one.GetProperty("truncated").GetBoolean());
        Assert.Equal(1, one.GetProperty("objects").GetArrayLength());
        var allowed = (await S.Get("/relations?source=allow&q=it_net5_rel")).Body;
        Assert.Equal("it_net5_rel_parent", string.Join(",", allowed.GetProperty("objects").EnumerateArray().Select(o => o.GetProperty("name").GetString())));
        Assert.Equal(0, allowed.GetProperty("relations").GetArrayLength());
        var dropped = (await S.Get("/relations?source=drop&q=it_net5_rel")).Body;
        Assert.DoesNotContain("pa", Object(dropped, "it_net5_rel_child").GetProperty("fields").EnumerateArray().Select(f => f.GetProperty("name").GetString()));
        Assert.DoesNotContain(dropped.GetProperty("relations").EnumerateArray(), r => r.GetProperty("name").GetString() == "it_net5_rel_pair");
    }

    [DxRealFact(Var)]
    public async Task DescribesTheAdministratorAccount_Everything()
    {
        var res = (await S.Get("/access?source=adm&refresh=true")).Body;
        Assert.Equal("sa", res.GetProperty("account").GetProperty("name").GetString());
        Assert.True(res.GetProperty("account").GetProperty("superuser").GetBoolean());
        Assert.Matches("(?i)SQL", res.GetProperty("server").GetProperty("product").GetString());
        var summary = res.GetProperty("summary");
        Assert.Equal("all", summary.GetProperty("read").GetString());
        Assert.Equal("all", summary.GetProperty("write").GetString());
        Assert.Equal("yes", summary.GetProperty("admin").GetString());
        Assert.Contains("The source is read-only here although the account may write.", res.GetProperty("notes").EnumerateArray().Select(n => n.GetString()));
    }

    [DxRealFact(Var)]
    public async Task DescribesAnAccountWithATableGrant_ItSeesAndReadsThatTable_WritesNone()
    {
        var res = (await S.Get("/access?source=ro&refresh=true")).Body;
        Assert.Equal(Login, res.GetProperty("account").GetProperty("name").GetString());
        Assert.False(res.GetProperty("account").GetProperty("superuser").GetBoolean());
        // SQL Server hides what an account cannot see: the catalog lists the one table it has a grant on, so it reads "all" of what it sees
        var summary = res.GetProperty("summary");
        Assert.Equal("all", summary.GetProperty("read").GetString());
        Assert.Equal("none", summary.GetProperty("write").GetString());
        Assert.Equal("no", summary.GetProperty("ddl").GetString());
        Assert.Equal("no", summary.GetProperty("admin").GetString());
        var grants = res.GetProperty("grants").EnumerateArray().Select(g => g.GetString()!).ToList();
        Assert.Contains($"GRANT SELECT ON [dbo].[it_net5_rel_parent] TO [{Login}]", grants);
        Assert.All(grants, g => Assert.DoesNotContain("OBJECT_OR_COLUMN", g));
        var objects = res.GetProperty("objects").GetProperty("items").EnumerateArray().ToList();
        Assert.Equal("it_net5_rel_parent", string.Join(",", objects.Select(o => o.GetProperty("object").GetString())));
        Assert.Contains("select", objects[0].GetProperty("privileges").EnumerateArray().Select(p => p.GetString()));
    }

    [DxRealFact(Var)]
    public async Task ALoginThatIsOnlyReadOnlyIsTheBoundary_AHiddenWriteFailsInTheDatabase()
    {
        var res = (await S.Run("ro", "SELECT * FROM it_net5_rel_parent")).Body;
        Assert.True(res.GetProperty("success").GetBoolean(), res.GetRawText());
        var denied = (await S.Run("ro", "SELECT * FROM it_net5_rel_child")).Body;
        Assert.False(denied.GetProperty("success").GetBoolean());
        Assert.Matches("(?i)permission", denied.GetProperty("error").GetString());
    }
}
