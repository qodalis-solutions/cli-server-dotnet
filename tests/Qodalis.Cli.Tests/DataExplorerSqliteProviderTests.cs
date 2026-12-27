using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Qodalis.Cli.Abstractions.DataExplorer;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Plugin.DataExplorer.Sql;
using Qodalis.Cli.Services;
using Xunit;

namespace Qodalis.Cli.Tests;

/// <summary>The database file every test of <see cref="DataExplorerSqliteProviderTests"/> reads (seeded once, the same rows as Node's test).</summary>
public sealed class SqliteProviderSeed : IDisposable
{
    public const string Awkward = "we\"ird";
    public const long Big = 9007199254740993L;

    public string Dir { get; } = Path.Combine(Path.GetTempPath(), $"qcli-sqlite-provider-{Guid.NewGuid():N}");
    public string File { get; }

    public SqliteProviderSeed()
    {
        Directory.CreateDirectory(Dir);
        File = Path.Combine(Dir, "data.db");
        using var connection = new SqliteConnection($"Data Source={File};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        var awkward = SqlDataExplorerProvider.QuoteIdent(Awkward);
        command.CommandText = $@"
            CREATE TABLE customers (id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL, email TEXT UNIQUE);
            CREATE TABLE orders (id INTEGER PRIMARY KEY, customer_id INTEGER NOT NULL REFERENCES customers(id), total REAL DEFAULT 0, status TEXT);
            CREATE INDEX orders_status ON orders (status) WHERE status IS NOT NULL;
            CREATE TABLE ""order items"" (id INTEGER PRIMARY KEY, order_id INTEGER, sku TEXT);
            CREATE TABLE {awkward} (k TEXT, v TEXT);
            CREATE TABLE kv (k TEXT NOT NULL, v TEXT, PRIMARY KEY (k)) WITHOUT ROWID;
            CREATE TABLE files (id INTEGER PRIMARY KEY, data BLOB);
            CREATE TABLE nums (n INTEGER);
            CREATE TABLE plain (a TEXT, b INTEGER);
            CREATE TABLE big (id INTEGER PRIMARY KEY, label TEXT);
            CREATE VIEW big_orders AS SELECT id, total FROM orders WHERE total > 10;
            INSERT INTO customers (name, email) VALUES ('ann', 'ann@x.io'), ('bob', 'bob@x.io'), ('cyd', NULL);
            INSERT INTO orders (customer_id, total, status) VALUES (1, 5, 'open'), (1, 20, 'paid'), (2, 30, NULL);
            INSERT INTO ""order items"" (order_id, sku) VALUES (1, 'a-1'), (1, 'b-2');
            INSERT INTO {awkward} VALUES ('x', 'y');
            INSERT INTO kv VALUES ('b', '2'), ('a', '1');
            INSERT INTO files VALUES (1, x'00ff10');
            INSERT INTO plain VALUES ('z', 1), ('y', 2);
            WITH RECURSIVE c(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM c WHERE n < 5000) INSERT INTO big SELECT n, 'row ' || n FROM c;
            INSERT INTO nums VALUES ({Big});";
        command.ExecuteNonQuery();
    }

    /// <summary>A copy of the seeded file that a test may write to.</summary>
    public string Copy(string name)
    {
        var copy = Path.Combine(Dir, name);
        System.IO.File.Copy(File, copy, overwrite: true);
        return copy;
    }

    /// <summary>One number read straight from a file, apart from the provider.</summary>
    public static long Scalar(string file, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={file};Mode=ReadOnly;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar());
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(Dir, true); } catch (IOException) { }
    }
}

/// <summary>
/// The SQLite data explorer provider against a real database file: the workbench operations (objects, describe, browse,
/// count, explain, batches, export), awkward names, values JSON cannot carry, the row cap pushed down, a read-only file,
/// and cancellation that stops the statement on the database. Then through the executor and the routes. Port of Node's
/// <c>data-explorer-sqlite-provider.test.ts</c>. Cancellation and timeouts depend on timing: the class runs apart from
/// the parallel ones.
/// </summary>
[Collection(DataExplorerTimingCollection.Name)]
public sealed class DataExplorerSqliteProviderTests(SqliteProviderSeed seed) : IClassFixture<SqliteProviderSeed>
{
    private const string De = "/api/qcli/data-explorer";
    private const string Awkward = SqliteProviderSeed.Awkward;
    private const string Forever = "WITH RECURSIVE c(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM c WHERE n < 100000000000) SELECT MAX(n) FROM c";

    private static DataExplorerProviderOptions Options(bool readOnly = true, int maxRows = 1000) =>
        new() { Name = "lite", Description = "SQLite", Dialect = DataExplorerDialect.Sqlite, ReadOnly = readOnly, MaxRows = maxRows };

    private SqlDataExplorerProvider Provider(string? file = null) => new($"Data Source={file ?? seed.File}");

    private static DataExplorerExecutionContext Ctx(string query, bool readOnly = true, int maxRows = 1000, Dictionary<string, object>? parameters = null) =>
        new() { Query = query, Parameters = parameters ?? [], Options = Options(readOnly, maxRows), MaxRows = maxRows };

    private static DataExplorerOperationContext Op(bool readOnly = true, int maxRows = 1000) => new() { Options = Options(readOnly, maxRows), MaxRows = maxRows };

    private static DataExplorerObject Obj(string name, string type = "table") => new() { Name = name, Label = name, Type = type };

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    private static string Js(object? value) => JsonSerializer.Serialize(value, Web);

    private static List<object?> Cells(object row) => ((System.Collections.IEnumerable)row).Cast<object?>().ToList();

    private DataExplorerExecutorService Executor(bool readOnly = true, string? file = null, Action<DataExplorerProviderOptions>? configure = null)
    {
        var options = Options(readOnly);
        configure?.Invoke(options);
        var registry = new DataExplorerRegistry();
        registry.Register(Provider(file), options);
        return new DataExplorerExecutorService(registry, NullLogger<DataExplorerExecutorService>.Instance, new ServiceCollection().BuildServiceProvider());
    }

    private static DataExplorerExecuteRequest Q(string query) => new() { Source = "lite", Query = query };

    // ── capabilities and schema ───────────────────────────────────────────

    [Fact]
    public void Capabilities_DeclareBrowseByPageWithSort_Parameters_AndCancelOnTheDatabase()
    {
        // Node declares cancel "request" (its worker thread is ended); here sqlite3_interrupt stops the statement itself
        Assert.Equal("{\"browse\":\"page\",\"browseSort\":true,\"cancel\":\"database\",\"parameters\":true}", Js(Provider().Capabilities));
    }

    [Fact]
    public async Task Schema_ListsTablesAndViews_WithoutSqliteInternals_WithColumnsAndPrimaryKeys()
    {
        var schema = (await Provider().GetSchemaAsync(Options()))!;
        var names = schema.Tables.Select(t => t.Name).ToList();
        foreach (var expected in new[] { "customers", "orders", "order items", Awkward, "kv", "big_orders" }) Assert.Contains(expected, names);
        Assert.DoesNotContain(names, n => n.StartsWith("sqlite_", StringComparison.Ordinal));
        Assert.Equal("view", schema.Tables.Single(t => t.Name == "big_orders").Type);
        Assert.Equal("table", schema.Tables.Single(t => t.Name == "customers").Type);
        var orders = schema.Tables.Single(t => t.Name == "orders");
        Assert.Equal(
            [("id", "INTEGER", true, true), ("customer_id", "INTEGER", false, false), ("total", "REAL", true, false), ("status", "TEXT", true, false)],
            orders.Columns.Select(c => (c.Name, c.Type, c.Nullable, c.PrimaryKey)));
    }

    // ── describe ──────────────────────────────────────────────────────────

    [Fact]
    public async Task Describe_ReadsFieldsKeysReferencesIndexesAndProperties()
    {
        var details = (await Provider().DescribeObjectAsync(Obj("orders"), Op()))!;
        Assert.Equal(
            "[{\"name\":\"id\",\"type\":\"INTEGER\",\"nullable\":false,\"key\":\"primary\"},"
            + "{\"name\":\"customer_id\",\"type\":\"INTEGER\",\"nullable\":false,\"key\":\"foreign\",\"references\":{\"object\":\"customers\",\"field\":\"id\"}},"
            + "{\"name\":\"total\",\"type\":\"REAL\",\"nullable\":true,\"default\":\"0\"},"
            + "{\"name\":\"status\",\"type\":\"TEXT\",\"nullable\":true}]",
            Js(details.Fields));
        Assert.Equal("[{\"fields\":[\"customer_id\"],\"object\":\"customers\",\"referencedFields\":[\"id\"]}]", Js(details.References));
        var indexes = details.Indexes.Select(i => Js(i)).ToList();
        Assert.Contains("{\"name\":\"orders_status\",\"fields\":[\"status\"],\"unique\":false,\"primary\":false,\"type\":\"partial\"}", indexes);
        // An INTEGER PRIMARY KEY has no index of its own: listed as the table's key
        Assert.Contains("{\"name\":\"PRIMARY KEY\",\"fields\":[\"id\"],\"unique\":true,\"primary\":true}", indexes);
        Assert.Contains("{\"name\":\"rows\",\"value\":\"3\"}", details.Properties.Select(p => Js(p)));
        Assert.StartsWith("CREATE TABLE orders", details.Properties.Single(p => p.Name == "sql").Value);
    }

    [Fact]
    public async Task Describe_ListsAUniqueIndexAndAPrimaryKeyIndex()
    {
        var customers = (await Provider().DescribeObjectAsync(Obj("customers"), Op()))!;
        var email = customers.Fields.Single(f => f.Name == "email");
        Assert.Equal((DataExplorerFieldKey.Unique, true), (email.Key, email.Nullable));
        Assert.Contains(customers.Indexes, i => i.Unique && !i.Primary && i.Fields[0] == "email");
        var kv = (await Provider().DescribeObjectAsync(Obj("kv"), Op()))!;
        Assert.Contains(kv.Indexes, i => i.Fields.SequenceEqual(["k"]) && i.Primary && i.Unique);
        Assert.Equal(("k", DataExplorerFieldKey.Primary, false), (kv.Fields[0].Name, kv.Fields[0].Key, kv.Fields[0].Nullable));
    }

    [Fact]
    public async Task Describe_NamesThatAreNotPlainIdentifiers_AView_AndRefusesAnUnknownObject()
    {
        var p = Provider();
        Assert.Equal(["id", "order_id", "sku"], (await p.DescribeObjectAsync(Obj("order items"), Op()))!.Fields.Select(f => f.Name));
        Assert.Equal(["k", "v"], (await p.DescribeObjectAsync(Obj(Awkward), Op()))!.Fields.Select(f => f.Name));
        var view = (await p.DescribeObjectAsync(Obj("big_orders", "view"), Op()))!;
        Assert.Equal(["id", "total"], view.Fields.Select(f => f.Name));
        Assert.StartsWith("CREATE VIEW big_orders", view.Properties.Single(x => x.Name == "definition").Value);
        Assert.DoesNotContain(view.Properties, x => x.Name == "rows");
        foreach (var name in new[] { "nope", "x\"; DROP TABLE customers; --", "customers' OR '1'='1", "sqlite_master;" })
        {
            var error = await Assert.ThrowsAnyAsync<Exception>(() => p.DescribeObjectAsync(Obj(name), Op()));
            Assert.Contains("Unknown object", error.Message);
        }
        Assert.Equal("[[3]]", Js((await p.ExecuteAsync(Ctx("SELECT COUNT(*) AS n FROM customers"))).Rows));
    }

    // ── browse and count ──────────────────────────────────────────────────

    [Fact]
    public async Task Browse_PagesWithATotal_ColumnTypesAndArrays()
    {
        var p = Provider();
        var first = (await p.BrowseObjectAsync(Obj("big"), new DataExplorerBrowseRequest { Object = "big", Page = 1, Size = 10 }, null, Op()))!;
        Assert.Equal(["id", "label"], first.Columns);
        Assert.Equal(["integer", "text"], first.ColumnTypes);
        Assert.Equal((10, 1, 10, 5000L), (first.RowCount, first.Page, first.Size, first.Total));
        Assert.Equal("[1,\"row 1\"]", Js(first.Rows[0]));
        var third = (await p.BrowseObjectAsync(Obj("big"), new DataExplorerBrowseRequest { Object = "big", Page = 3, Size = 10 }, null, Op()))!;
        Assert.Equal(21L, Cells(third.Rows[0])[0]);
    }

    [Fact]
    public async Task Browse_SortsByAField_AscendingOrDescending_WithAStableOrder()
    {
        var p = Provider();
        var desc = (await p.BrowseObjectAsync(Obj("orders"), new DataExplorerBrowseRequest { Object = "orders", Size = 10, Sort = new() { Field = "total", Descending = true } }, null, Op()))!;
        Assert.Equal([30d, 20d, 5d], desc.Rows.Select(r => Convert.ToDouble(Cells(r)[2])));
        var asc = (await p.BrowseObjectAsync(Obj("customers"), new DataExplorerBrowseRequest { Object = "customers", Sort = new() { Field = "name" } }, ["name", "id"], Op()))!;
        Assert.Equal(["name", "id"], asc.Columns);
        Assert.Equal(["ann", "bob", "cyd"], asc.Rows.Select(r => Cells(r)[0]));
    }

    [Fact]
    public async Task Browse_RefusesASortFieldOrAFieldThatIsNotAColumn_HoweverItIsSpelled()
    {
        var p = Provider();
        foreach (var field in new[] { "nope", "name; DROP TABLE customers", "name\"", "rowid", "1" })
        {
            var error = await Assert.ThrowsAnyAsync<Exception>(() => p.BrowseObjectAsync(Obj("customers"), new DataExplorerBrowseRequest { Object = "customers", Sort = new() { Field = field } }, null, Op()));
            Assert.Contains("not a column", error.Message);
        }
        var unknown = await Assert.ThrowsAnyAsync<Exception>(() => p.BrowseObjectAsync(Obj("customers"), new DataExplorerBrowseRequest { Object = "customers" }, ["name, (SELECT 1)"], Op()));
        Assert.Contains("Unknown column", unknown.Message);
        Assert.Equal("[[3]]", Js((await p.ExecuteAsync(Ctx("SELECT COUNT(*) AS n FROM customers"))).Rows));
    }

    [Fact]
    public async Task BrowseAndCount_QuoteAwkwardNames_AndReadAWithoutRowidTableAndAView()
    {
        var p = Provider();
        DataExplorerBrowseRequest R(string name, DataExplorerBrowseSort? sort = null) => new() { Object = name, Sort = sort };
        Assert.Equal("[[1,1,\"a-1\"],[2,1,\"b-2\"]]", Js((await p.BrowseObjectAsync(Obj("order items"), R("order items"), null, Op()))!.Rows));
        Assert.Equal("[[\"x\",\"y\"]]", Js((await p.BrowseObjectAsync(Obj(Awkward), R(Awkward), null, Op()))!.Rows));
        Assert.Equal(["a", "b"], (await p.BrowseObjectAsync(Obj("kv"), R("kv"), null, Op()))!.Rows.Select(r => Cells(r)[0]));
        var plain = (await p.BrowseObjectAsync(Obj("plain"), R("plain", new() { Field = "b", Descending = true }), null, Op()))!;
        Assert.Equal([2L, 1L], plain.Rows.Select(r => Cells(r)[1]));
        Assert.Equal(2L, (await p.BrowseObjectAsync(Obj("big_orders", "view"), R("big_orders"), null, Op()))!.Total);
        Assert.Equal(new DataExplorerObjectCount(2, false), await p.CountObjectAsync(Obj("order items"), Op()));
        Assert.Equal(new DataExplorerObjectCount(1, false), await p.CountObjectAsync(Obj(Awkward), Op()));
        Assert.Equal(new DataExplorerObjectCount(5000, false), await p.CountObjectAsync(Obj("big"), Op()));
        Assert.Contains("Unknown object", (await Assert.ThrowsAnyAsync<Exception>(() => p.CountObjectAsync(Obj("x\"; DROP TABLE customers; --"), Op()))).Message);
        Assert.Contains("Unknown object", (await Assert.ThrowsAnyAsync<Exception>(() => p.BrowseObjectAsync(Obj("nope"), R("nope"), null, Op()))).Message);
    }

    // ── execute ───────────────────────────────────────────────────────────

    [Fact]
    public async Task Execute_KeepsBothColumnsOfOneNameAndBothValues()
    {
        var res = await Provider().ExecuteAsync(Ctx("SELECT c.id, o.id FROM customers c JOIN orders o ON o.customer_id = c.id ORDER BY o.id"));
        Assert.True(res.Success);
        Assert.Equal(["id", "id"], res.Columns);
        Assert.Equal("[[1,1],[1,2],[2,3]]", Js(res.Rows));
    }

    [Fact]
    public async Task Execute_AnswersTheColumnsOfAnEmptyResultAndTheDeclaredTypes()
    {
        var res = await Provider().ExecuteAsync(Ctx("SELECT id, name, 1 + 1 AS two FROM customers WHERE 0"));
        Assert.Equal(["id", "name", "two"], res.Columns);
        Assert.Equal(["integer", "text", null], res.ColumnTypes);
        Assert.Empty(res.Rows!);
    }

    [Fact]
    public async Task Execute_ReturnsAnIntegerBeyond2To53Exactly_AndAsAStringThroughTheExecutor()
    {
        var res = await Provider().ExecuteAsync(Ctx("SELECT n FROM nums"));
        Assert.Equal(SqliteProviderSeed.Big, Cells(res.Rows![0])[0]);
        var viaExecutor = await Executor().ExecuteAsync(Q("SELECT n, 5 AS five FROM nums"));
        Assert.Equal("[[\"9007199254740993\",5]]", Js(viaExecutor.Rows));
        Assert.Equal(["integer", "number"], viaExecutor.ColumnTypes);
    }

    [Fact]
    public async Task Execute_ReturnsABlobAsBytes_AndAsBinaryWithItsSizeThroughTheExecutor()
    {
        var res = await Provider().ExecuteAsync(Ctx("SELECT data FROM files"));
        Assert.Equal(new byte[] { 0, 255, 16 }, Assert.IsType<byte[]>(Cells(res.Rows![0])[0]));
        var viaExecutor = await Executor().ExecuteAsync(Q("SELECT data FROM files"));
        Assert.Equal("[[{\"$binary\":\"AP8Q\",\"size\":3}]]", Js(viaExecutor.Rows));
    }

    [Fact]
    public async Task Execute_StopsReadingAtMaxRowsPlusOne_TheRestIsNeverRead()
    {
        var p = Provider();
        Assert.Equal(11, (await p.ExecuteAsync(Ctx("SELECT id FROM big", maxRows: 10))).Rows!.Count);
        // A query that never ends if it were read whole: only a reader that stops can answer
        var endless = await p.ExecuteAsync(Ctx("WITH RECURSIVE c(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM c WHERE n < 1000000000000) SELECT n FROM c", maxRows: 10));
        Assert.Equal(11, endless.Rows!.Count);
        // Without a limit the whole table comes back
        Assert.Equal(5000, (await p.ExecuteAsync(Ctx("SELECT id FROM big", maxRows: 0))).Rows!.Count);
    }

    [Fact]
    public async Task Execute_AnswersAWriteWithAffectedRowsAndNoRows_AReadOnlySourceRefusesItAtTheDatabase()
    {
        var writable = seed.Copy("writable.db");
        var p = Provider(writable);
        var update = await p.ExecuteAsync(Ctx("UPDATE orders SET status = 'x' WHERE total > 10", readOnly: false));
        Assert.True(update.Success);
        Assert.Equal(("[]", "[]", 0, 2L), (Js(update.Columns), Js(update.Rows), update.RowCount, update.AffectedRows));
        var ddl = await p.ExecuteAsync(Ctx("CREATE TABLE made (a)", readOnly: false));
        Assert.Equal((true, 0L, "[]"), (ddl.Success, ddl.AffectedRows, Js(ddl.Rows)));
        // The provider called directly, with no executor in front: SQLite itself refuses the write
        var refused = await Assert.ThrowsAsync<SqliteException>(() => p.ExecuteAsync(Ctx("UPDATE orders SET status = 'y'", readOnly: true)));
        Assert.Matches(new Regex("readonly|read-only|query_only", RegexOptions.IgnoreCase), refused.Message);
        Assert.Equal(2, SqliteProviderSeed.Scalar(writable, "SELECT COUNT(*) FROM orders WHERE status = 'x'"));
        Assert.Equal(0, SqliteProviderSeed.Scalar(writable, "SELECT COUNT(*) FROM orders WHERE status = 'y'"));
    }

    [Fact]
    public async Task AReadOnlySource_OpensTheFileReadOnly_SoAWriteFailsEvenWithQueryOnlySwitchedOff()
    {
        var file = seed.Copy("read-only-mode.db");
        var p = Provider(file);
        // PRAGMA query_only is one guard; the file opened with Mode=ReadOnly is the other. Switching the first off on the
        // provider's own connection leaves the second: the database still refuses the write.
        var error = await Assert.ThrowsAsync<DataExplorerBatchException>(() => p.ExecuteBatchAsync(Ctx("script", readOnly: true), ["PRAGMA query_only = OFF", "DELETE FROM customers"]));
        Assert.StartsWith("Statement 2 failed", error.Message);
        Assert.Matches(new Regex("readonly|read-only", RegexOptions.IgnoreCase), error.Message);
        Assert.Equal(3, SqliteProviderSeed.Scalar(file, "SELECT COUNT(*) FROM customers"));
        // query_only alone also refuses (the usual path)
        var plain = await Assert.ThrowsAsync<DataExplorerBatchException>(() => p.ExecuteBatchAsync(Ctx("script", readOnly: true), ["DELETE FROM customers"]));
        Assert.StartsWith("Statement 1 failed", plain.Message);
        // A read-only source whose file does not exist is not created by opening it
        var missing = Path.Combine(seed.Dir, "never-made.db");
        await Assert.ThrowsAnyAsync<Exception>(() => Provider(missing).ExecuteAsync(Ctx("SELECT 1")));
        Assert.False(File.Exists(missing));
        // An in-memory database has no file to open read-only and keeps working
        Assert.True((await new SqlDataExplorerProvider("Data Source=:memory:").ExecuteAsync(Ctx("SELECT 1 AS one"))).Success);
    }

    [Fact]
    public async Task Execute_BindsNamedParameters_ExpandsArrays_AndReportsAMissingOne()
    {
        var p = Provider();
        var res = await p.ExecuteAsync(Ctx("SELECT name FROM customers WHERE id IN (@ids) AND name != :skip ORDER BY id", parameters: new() { ["ids"] = new object[] { 1, 2, 3 }, ["skip"] = "bob" }));
        Assert.Equal("[[\"ann\"],[\"cyd\"]]", Js(res.Rows));
        var attack = await p.ExecuteAsync(Ctx("SELECT COUNT(*) AS n FROM customers WHERE name = @n", parameters: new() { ["n"] = "'; DROP TABLE customers; --" }));
        Assert.Equal("[[0]]", Js(attack.Rows));
        // The provider throws the coded error; the executor answers it in the result as Node's provider does
        var missing = await Assert.ThrowsAnyAsync<DataExplorerException>(() => p.ExecuteAsync(Ctx("SELECT @a, @b", parameters: new() { ["a"] = 1 })));
        Assert.Equal(DataExplorerErrorCodes.MissingParameter, missing.Code);
        var viaExecutor = await Executor().ExecuteAsync(new DataExplorerExecuteRequest { Source = "lite", Query = "SELECT @a, @b", Parameters = new() { ["a"] = 1 } });
        Assert.Equal((false, DataExplorerErrorCodes.MissingParameter), (viaExecutor.Success, viaExecutor.ErrorCode));
    }

    [Fact]
    public async Task Execute_AnswersASqlErrorInTheResult()
    {
        // The provider throws the database's error; the result the caller gets has Node's shape
        Assert.Contains("no such table", (await Assert.ThrowsAsync<SqliteException>(() => Provider().ExecuteAsync(Ctx("SELECT * FROM nope")))).Message);
        var res = await Executor().ExecuteAsync(Q("SELECT * FROM nope"));
        Assert.Equal((false, null, "[]"), (res.Success, res.Columns, Js(res.Rows)));
        Assert.Contains("no such table", res.Error);
    }

    // ── batches ───────────────────────────────────────────────────────────

    [Fact]
    public async Task Batch_RunsThreeStatementsOnAReadOnlySourceInOneTransaction_AndReturnsThreeSets()
    {
        string[] statements = ["SELECT COUNT(*) AS n FROM customers", "SELECT name FROM customers ORDER BY id", "SELECT 1 + 1 AS two"];
        var sets = (await Provider().ExecuteBatchAsync(Ctx("script"), statements))!;
        Assert.Equal(3, sets.Count);
        Assert.Equal(statements, sets.Select(s => s.Statement));
        Assert.Equal("[[3]]", Js(sets[0].Rows));
        Assert.Equal(("[\"name\"]", 3), (Js(sets[1].Columns), sets[1].RowCount));
        Assert.Equal("[[2]]", Js(sets[2].Rows));
        Assert.True(sets[0].ExecutionTime >= 0);
        // One transaction: a statement that begins another one fails and says which
        var error = await Assert.ThrowsAsync<DataExplorerBatchException>(() => Provider().ExecuteBatchAsync(Ctx("script"), ["SELECT 1", "BEGIN", "SELECT 3"]));
        Assert.Matches("Statement 2 failed.*within a transaction", error.Message);
    }

    [Fact]
    public async Task Batch_AppliesTheRowCapToEverySet_AndBindsAParameterOnlyToTheStatementsThatUseIt()
    {
        var sets = (await Provider().ExecuteBatchAsync(Ctx("script", maxRows: 2, parameters: new() { ["lo"] = 4990 }), ["SELECT id FROM big WHERE id > @lo", "SELECT id FROM big"]))!;
        Assert.Equal([3, 3], sets.Select(s => s.Rows.Count));
    }

    [Fact]
    public async Task Batch_ReturnsTheSetsThatCompletedWithTheErrorOfAFailingStatement_AndRollsAWritableSourceBack()
    {
        var writable = seed.Copy("batch-fail.db");
        var error = await Assert.ThrowsAsync<DataExplorerBatchException>(() => Provider(writable).ExecuteBatchAsync(
            Ctx("script", readOnly: false), ["INSERT INTO customers (name) VALUES ('new')", "SELECT * FROM nope", "INSERT INTO customers (name) VALUES ('never')"]));
        Assert.Matches("^Statement 2 failed: .*no such table", error.Message);
        var only = Assert.Single(error.Results);
        Assert.Equal((1L, "[]"), (only.AffectedRows, Js(only.Rows)));
        Assert.Equal(3, SqliteProviderSeed.Scalar(writable, "SELECT COUNT(*) FROM customers"));
    }

    [Fact]
    public async Task Batch_CommitsTheWritesOfAWritableSource_AndRollsBackAReadOnlyOneThatIsSomehowWritten()
    {
        var writable = seed.Copy("batch-ok.db");
        var p = Provider(writable);
        var sets = (await p.ExecuteBatchAsync(Ctx("script", readOnly: false), ["INSERT INTO customers (name) VALUES ('d')", "INSERT INTO customers (name) VALUES ('e')", "SELECT COUNT(*) FROM customers"]))!;
        Assert.Equal([1L, 1L, null], sets.Select(s => s.AffectedRows));
        Assert.Equal("[[5]]", Js(sets[2].Rows));
        Assert.Equal(5, SqliteProviderSeed.Scalar(writable, "SELECT COUNT(*) FROM customers"));
        var error = await Assert.ThrowsAsync<DataExplorerBatchException>(() => p.ExecuteBatchAsync(Ctx("script", readOnly: true), ["INSERT INTO customers (name) VALUES ('f')"]));
        Assert.StartsWith("Statement 1 failed", error.Message);
        Assert.Equal(5, SqliteProviderSeed.Scalar(writable, "SELECT COUNT(*) FROM customers"));
    }

    // ── explain ───────────────────────────────────────────────────────────

    private static IEnumerable<DataExplorerPlanNode> Walk(DataExplorerPlanNode node) => new[] { node }.Concat(node.Children.SelectMany(Walk));

    [Fact]
    public async Task Explain_AnswersATreeFromExplainQueryPlan_UnderARootLabelledQueryPlan()
    {
        var plan = (await Provider().ExplainAsync(Ctx("SELECT * FROM orders o JOIN customers c ON c.id = o.customer_id WHERE o.total > 1 ORDER BY c.name")))!;
        Assert.Equal(DataExplorerPlanFormat.Tree, plan.Format);
        Assert.Equal("Query plan", plan.Plan!.Label);
        var labels = Walk(plan.Plan).Select(n => n.Label).ToList();
        Assert.Contains("SCAN", labels);
        Assert.Contains("SEARCH", labels);
        Assert.Contains("USE TEMP B-TREE", labels);
        Assert.Matches(@"^(o|orders|c|customers)\b", plan.Plan.Children.First(c => c.Label == "SCAN").Detail);
        var raw = JsonSerializer.SerializeToElement(plan.Raw, Web);
        Assert.Equal(JsonValueKind.Array, raw.ValueKind);
        Assert.Equal((JsonValueKind.Number, JsonValueKind.Number, JsonValueKind.String),
            (raw[0].GetProperty("id").ValueKind, raw[0].GetProperty("parent").ValueKind, raw[0].GetProperty("detail").ValueKind));
    }

    [Fact]
    public async Task Explain_NestsASubqueryUnderItsParent_AndBindsTheParameters()
    {
        var plan = (await Provider().ExplainAsync(Ctx("SELECT * FROM customers WHERE id IN (SELECT customer_id FROM orders WHERE total > @t)", parameters: new() { ["t"] = 3 })))!;
        var list = plan.Plan!.Children.FirstOrDefault(c => c.Label == "LIST SUBQUERY");
        Assert.NotNull(list);
        Assert.NotEmpty(list!.Children);
        Assert.NotNull(plan.Plan.Children[0].Children);
    }

    [Fact]
    public async Task Explain_NeverRunsTheStatement_AWriteOnAWritableSourceLeavesTheDataAsItWas()
    {
        var writable = seed.Copy("explain.db");
        var p = Provider(writable);
        var plan = (await p.ExplainAsync(Ctx("DELETE FROM customers", readOnly: false)))!;
        Assert.NotEmpty(plan.Plan!.Children);
        await p.ExplainAsync(Ctx("INSERT INTO customers (name) VALUES ('ghost')", readOnly: false));
        await p.ExplainAsync(Ctx("DROP TABLE orders", readOnly: false));
        Assert.Equal(3, SqliteProviderSeed.Scalar(writable, "SELECT COUNT(*) FROM customers"));
        Assert.Equal(3, SqliteProviderSeed.Scalar(writable, "SELECT COUNT(*) FROM orders"));
    }

    // ── export ────────────────────────────────────────────────────────────

    [Fact]
    public async Task Export_HandsOverChunksOf500RowsWithTheColumns_OneAtATime()
    {
        var chunks = new List<(List<string>? Columns, int Rows, object? First)>();
        var busy = false;
        var overlapped = false;
        await Provider().ExportRowsAsync(Ctx("SELECT id, label FROM big ORDER BY id", maxRows: 10_000), async (columns, rows) =>
        {
            if (busy) overlapped = true;
            busy = true;
            chunks.Add((columns, rows.Count, Cells(rows[0])[0]));
            await Task.Delay(5);
            busy = false;
        });
        Assert.Equal(Enumerable.Repeat(500, 10), chunks.Select(c => c.Rows));
        Assert.Equal(["id", "label"], chunks[0].Columns);
        Assert.Equal([1L, 501L, 1001L, 1501L, 2001L, 2501L, 3001L, 3501L, 4001L, 4501L], chunks.Select(c => c.First));
        Assert.False(overlapped);
    }

    [Fact]
    public async Task Export_ReadsOneRowPastTheLimit_AndKeepsDuplicateColumnNames()
    {
        var total = 0;
        List<string>? columns = null;
        await Provider().ExportRowsAsync(Ctx("SELECT a.id, b.id FROM big a JOIN big b ON a.id = b.id", maxRows: 1200), (cols, rows) =>
        {
            columns = cols;
            total += rows.Count;
            return Task.CompletedTask;
        });
        Assert.Equal(1201, total);
        Assert.Equal(["id", "id"], columns);
    }

    [Fact]
    public async Task Export_StopsWhenTheTokenIsCancelled_AndLeavesTheProviderUsable()
    {
        var p = Provider();
        using var cts = new CancellationTokenSource();
        var calls = 0;
        await Assert.ThrowsAnyAsync<Exception>(() => p.ExportRowsAsync(Ctx("SELECT id FROM big", maxRows: 10_000), (_, _) =>
        {
            calls++;
            cts.Cancel();
            return Task.CompletedTask;
        }, cts.Token));
        await Task.Delay(50);
        Assert.Equal(1, calls);
        Assert.Equal("[[1]]", Js((await p.ExecuteAsync(Ctx("SELECT 1 AS one"))).Rows));
    }

    [Fact]
    public async Task Export_FailsWhenTheReceiverFails()
    {
        var p = Provider();
        var error = await Assert.ThrowsAsync<IOException>(() => p.ExportRowsAsync(Ctx("SELECT id FROM big"), (_, _) => throw new IOException("disk full")));
        Assert.Equal("disk full", error.Message);
        Assert.True((await p.ExecuteAsync(Ctx("SELECT 1 AS one"))).Success);
    }

    // ── cancellation (Node: the worker thread) ────────────────────────────

    [Fact]
    public async Task ACancelledLongStatement_StopsOnTheDatabasePromptly_TheCallerIsNeverBlocked_AndTheNextRequestIsServed()
    {
        var p = Provider();
        Assert.True((await p.ExecuteAsync(Ctx("SELECT 1"))).Success);

        using var cts = new CancellationTokenSource();
        var ticks = 0;
        using var timer = new Timer(_ => Interlocked.Increment(ref ticks), null, 10, 10);
        var watch = Stopwatch.StartNew();
        // The provider is called directly: nothing but its own interrupt can end this statement (it never finishes by itself)
        var running = p.ExecuteAsync(Ctx(Forever), cts.Token);
        await Task.Delay(300);
        Assert.False(running.IsCompleted);
        var tickedWhileRunning = Volatile.Read(ref ticks);
        var cancelledAt = watch.ElapsedMilliseconds;
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        var rejectedAfter = watch.ElapsedMilliseconds - cancelledAt;

        // The task really ended (the statement stopped), not merely abandoned by a waiter
        Assert.True(running.IsCompleted);
        Assert.True(rejectedAfter < 500, $"stopped after {rejectedAfter}ms");
        // The caller's thread stayed free while the statement ran
        Assert.True(tickedWhileRunning > 10, $"{tickedWhileRunning} ticks");
        Assert.Equal("[[2]]", Js((await p.ExecuteAsync(Ctx("SELECT 2 AS two"))).Rows));
    }

    [Fact]
    public async Task ACancelledBatchAndExport_StopOnTheDatabaseToo()
    {
        var p = Provider();
        async Task Stops(Func<CancellationToken, Task> start)
        {
            using var cts = new CancellationTokenSource();
            var running = start(cts.Token);
            await Task.Delay(150);
            Assert.False(running.IsCompleted);
            var watch = Stopwatch.StartNew();
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
            Assert.True(watch.ElapsedMilliseconds < 1000, $"stopped after {watch.ElapsedMilliseconds}ms");
        }
        await Stops(ct => p.ExecuteBatchAsync(Ctx("script"), ["SELECT 1", Forever], ct));
        await Stops(ct => p.ExportRowsAsync(Ctx(Forever), (_, _) => Task.CompletedTask, ct));
        Assert.True((await p.ExecuteAsync(Ctx("SELECT 1"))).Success);
    }

    [Fact]
    public async Task ARunawayQuery_IsStoppedByTheTimeout_WithinTheBudget()
    {
        var e = Executor(configure: o => o.Timeout = 200);
        var watch = Stopwatch.StartNew();
        var result = await e.ExecuteAsync(Q("WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM c) SELECT count(*) FROM c"));
        watch.Stop();
        Assert.Equal((DataExplorerErrorCodes.Timeout, "Query timed out after 200ms"), (result.ErrorCode, result.Error));
        Assert.True(watch.ElapsedMilliseconds < 5000, $"took {watch.ElapsedMilliseconds}ms");
    }

    [Fact]
    public async Task ARunawayQuery_IsStoppedByCancel_AndTheServerStaysUsable()
    {
        var caller = new DataExplorerCaller { UserId = "ann", UserName = "Ann", HasPermission = _ => true };
        var e = Executor(configure: o => o.Timeout = 60000);
        var pending = e.ExecuteAsync(new DataExplorerExecuteRequest { Source = "lite", Query = "WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM c) SELECT count(*) FROM c", RequestId = "long" }, caller);
        await Task.Delay(150);
        Assert.True(e.Running.Cancel("long", caller));
        var watch = Stopwatch.StartNew();
        var result = await pending;
        Assert.Equal(DataExplorerErrorCodes.Cancelled, result.ErrorCode);
        Assert.True(watch.ElapsedMilliseconds < 5000);
        Assert.True((await e.ExecuteAsync(Q("SELECT 1"))).Success);
    }

    [Fact]
    public async Task ARequestCancelledBeforeItStarts_IsRejectedWithoutTouchingTheRunningOne()
    {
        var p = Provider();
        var first = p.ExecuteAsync(Ctx("SELECT COUNT(*) FROM big a JOIN big b"));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => p.ExecuteAsync(Ctx("SELECT 2"), cts.Token));
        Assert.True((await first).Success);
    }

    [Fact]
    public async Task RequestsSentTogether_EachGetTheirOwnAnswer()
    {
        var p = Provider();
        var answers = await Task.WhenAll(new[] { 1, 2, 3, 4, 5 }.Select(n => p.ExecuteAsync(Ctx($"SELECT {n} AS n"))));
        Assert.Equal([1L, 2L, 3L, 4L, 5L], answers.Select(a => Cells(a.Rows![0])[0]));
    }

    [Fact]
    public async Task AStatementThatFinishedBeforeTheCancel_IsNotAborted()
    {
        var p = Provider();
        using var cts = new CancellationTokenSource();
        var res = await p.ExecuteAsync(Ctx("SELECT 1 AS one"), cts.Token);
        cts.Cancel();
        Assert.True(res.Success);
        Assert.True((await p.ExecuteAsync(Ctx("SELECT 2 AS two"))).Success);
    }

    // ── through the executor ──────────────────────────────────────────────

    [Fact]
    public async Task ThroughTheExecutor_ListsDescribesBrowsesCountsAndExplains_WithTheObjectOnlyEverOneTheSourceLists()
    {
        var ex = Executor();
        var objects = await ex.ListObjectsAsync("lite", new DataExplorerObjectsRequest { Q = "order" });
        Assert.True(objects.Success);
        Assert.Equal(["big_orders", "order items", "orders"], objects.Value!.Items.Select(o => o.Name).Order(StringComparer.Ordinal));
        var described = await ex.DescribeObjectAsync("lite", "order items");
        Assert.True(described.Success);
        Assert.NotEmpty(described.Value!.Fields);
        Assert.Equal(2, described.Value.Sample!.RowCount);
        var browsed = await ex.BrowseObjectAsync("lite", new DataExplorerBrowseCall { Object = "big", Page = 2, Size = 5, Sort = new() { Field = "id", Descending = true } });
        Assert.True(browsed.Success);
        Assert.Equal((2, 5, 5000L, "[\"id\",\"label\"]"), (browsed.Value!.Page, browsed.Value.Size, browsed.Value.Total, Js(browsed.Value.Columns)));
        Assert.Equal("[4995,\"row 4995\"]", Js(browsed.Value.Rows[0]));
        var counted = await ex.CountObjectAsync("lite", Awkward);
        Assert.Equal((true, 1L, false), (counted.Success, counted.Value!.Count, counted.Value.Estimated));
        var plan = await ex.ExplainAsync(new DataExplorerExplainRequest { Source = "lite", Query = "SELECT * FROM big WHERE id = 3" });
        Assert.Equal((true, DataExplorerPlanFormat.Tree), (plan.Success, plan.Value!.Format));
        var hostile = await ex.BrowseObjectAsync("lite", new DataExplorerBrowseCall { Object = "x\"; DROP TABLE customers; --" });
        Assert.Equal((false, DataExplorerErrorCodes.UnknownObject), (hostile.Success, hostile.ErrorCode));
        Assert.False((await ex.BrowseObjectAsync("lite", new DataExplorerBrowseCall { Object = "big", Sort = new() { Field = "label\"; --" } })).Success);
    }

    [Fact]
    public async Task ThroughTheExecutor_RunsTwoStatementsAsTwoSets_AndAFailingSecondOneAnswersTheFirst()
    {
        var ex = Executor();
        var res = await ex.ExecuteAsync(Q("SELECT COUNT(*) AS n FROM customers; SELECT name FROM customers ORDER BY id"));
        Assert.True(res.Success, res.Error);
        Assert.Equal(2, res.Results!.Count);
        Assert.Equal("[[3]]", Js(res.Results[0].Rows));
        Assert.Equal("[[\"ann\"],[\"bob\"],[\"cyd\"]]", Js(res.Results[1].Rows));
        var failing = await ex.ExecuteAsync(Q("SELECT 1 AS a; SELECT * FROM nope"));
        Assert.False(failing.Success);
        Assert.Contains("Statement 2 failed", failing.Error);
        // The first set, and the statement that failed listed as a set with its error
        Assert.Equal(2, failing.Results!.Count);
        Assert.Null(failing.Results[0].Error);
        Assert.Contains("Statement 2 failed", failing.Results[1].Error);
    }

    [Fact]
    public async Task ThroughTheExecutor_AnswersAWriteWithAffectedRowsAndNoChangesRow()
    {
        var executor = Executor(readOnly: false, file: seed.Copy("executor-write.db"));
        const string update = "UPDATE customers SET name = upper(name) WHERE id < 3";
        var preview = await executor.ExecuteAsync(Q(update));
        var confirmed = Q(update);
        confirmed.ConfirmationToken = preview.Confirmation!.Token;
        var res = await executor.ExecuteAsync(confirmed);
        Assert.Equal((true, "[]", 0, 2L), (res.Success, Js(res.Rows), res.RowCount, res.AffectedRows));
    }

    [Fact]
    public async Task ThroughTheExecutor_AReadOnlySourceRefusesAWrite_AndTheFileIsUntouched()
    {
        var file = seed.Copy("executor-read-only.db");
        var refused = await Executor(file: file).ExecuteAsync(Q("DELETE FROM customers"));
        Assert.Equal(DataExplorerErrorCodes.ReadOnly, refused.ErrorCode);
        Assert.Equal(3, SqliteProviderSeed.Scalar(file, "SELECT COUNT(*) FROM customers"));
    }

    // ── through the routes ────────────────────────────────────────────────

    private async Task<IHost> StartAsync(Action<CliBuilder> configure, string? dataDir = null)
    {
        return await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(s => s.AddControllers().AddCli(cli =>
            {
                cli.ConfigureServerPlugins(o => o.DataDir = dataDir ?? Path.Combine(seed.Dir, $"data-{Guid.NewGuid():N}"));
                configure(cli);
            }));
            web.Configure(app =>
            {
                app.UseRouting();
                app.UseEndpoints(e => e.MapControllers());
                app.UseCli();
            });
        }).StartAsync();
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body, byte[] Bytes)> Send(HttpClient client, HttpMethod method, string url, object? body = null)
    {
        var request = new HttpRequestMessage(method, De + url);
        if (body != null) request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        var response = await client.SendAsync(request);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        JsonElement json = default;
        if (bytes.Length > 0) { try { json = JsonSerializer.Deserialize<JsonElement>(bytes); } catch (JsonException) { } }
        return (response.StatusCode, json, bytes);
    }

    [Fact]
    public async Task ThroughTheRoutes_SourcesObjectsDescribeBrowseCountExplainExecuteAndExport()
    {
        using var host = await StartAsync(cli => cli.AddDataExplorerSql($"Data Source={seed.File}", o => { o.Name = "lite"; o.Description = "SQLite"; }));
        var client = host.GetTestClient();
        try
        {
            // lists the sources with their capabilities
            var source = (await Send(client, HttpMethod.Get, "/sources")).Body[0];
            Assert.Equal(("lite", "relational"), (source.GetProperty("name").GetString(), source.GetProperty("kind").GetString()));
            Assert.Equal("{\"object\":\"table\",\"field\":\"column\"}", source.GetProperty("terms").GetRawText());
            var caps = source.GetProperty("capabilities");
            Assert.Equal("page", caps.GetProperty("browse").GetString());
            // Node answers "request" here (see the capabilities test)
            Assert.Equal("database", caps.GetProperty("cancel").GetString());
            foreach (var name in new[] { "browseSort", "count", "explain", "multipleResults", "parameters" }) Assert.True(caps.GetProperty(name).GetBoolean(), name);

            // serves objects, describe, browse with paging and sort, count and explain
            var objects = (await Send(client, HttpMethod.Get, "/objects?source=lite&q=order")).Body;
            Assert.Equal(["big_orders", "order items", "orders"], objects.GetProperty("items").EnumerateArray().Select(o => o.GetProperty("name").GetString()).Order(StringComparer.Ordinal));
            var spaced = (await Send(client, HttpMethod.Get, $"/objects/describe?source=lite&object={Uri.EscapeDataString("order items")}")).Body;
            Assert.Equal(["id", "order_id", "sku"], spaced.GetProperty("fields").EnumerateArray().Select(f => f.GetProperty("name").GetString()));
            Assert.Equal(2, spaced.GetProperty("sample").GetProperty("rows").GetArrayLength());
            var page = await Send(client, HttpMethod.Post, "/objects/browse", new { source = "lite", @object = "big", page = 2, size = 3, sort = new { field = "id", descending = true } });
            Assert.Equal(HttpStatusCode.OK, page.Status);
            Assert.True(page.Body.GetProperty("success").GetBoolean());
            Assert.Equal(("[\"id\",\"label\"]", 2, 3, 5000), (page.Body.GetProperty("columns").GetRawText(), page.Body.GetProperty("page").GetInt32(), page.Body.GetProperty("size").GetInt32(), page.Body.GetProperty("total").GetInt32()));
            Assert.Equal("[[4997,\"row 4997\"],[4996,\"row 4996\"],[4995,\"row 4995\"]]", page.Body.GetProperty("rows").GetRawText());
            var awkward = await Send(client, HttpMethod.Post, "/objects/browse", new { source = "lite", @object = Awkward });
            Assert.Equal("[[\"x\",\"y\"]]", awkward.Body.GetProperty("rows").GetRawText());
            var count = await Send(client, HttpMethod.Post, "/objects/count", new { source = "lite", @object = "order items" });
            Assert.Equal("{\"source\":\"lite\",\"object\":\"order items\",\"count\":2,\"estimated\":false}", count.Body.GetRawText());
            Assert.Equal(HttpStatusCode.NotFound, (await Send(client, HttpMethod.Post, "/objects/browse", new { source = "lite", @object = "x\"; DROP TABLE customers; --" })).Status);
            var explained = (await Send(client, HttpMethod.Post, "/explain", new { source = "lite", query = "SELECT * FROM big WHERE id = 3" })).Body;
            Assert.Equal(("lite", "tree", "Query plan"), (explained.GetProperty("source").GetString(), explained.GetProperty("format").GetString(), explained.GetProperty("plan").GetProperty("label").GetString()));
            Assert.Equal("SEARCH", explained.GetProperty("plan").GetProperty("children")[0].GetProperty("label").GetString());

            // executes two statements
            var res = (await Send(client, HttpMethod.Post, "/execute", new { source = "lite", query = "SELECT 1 AS a; SELECT 2 AS b, 3 AS c" })).Body;
            Assert.True(res.GetProperty("success").GetBoolean());
            Assert.Equal(2, res.GetProperty("results").GetArrayLength());
            var second = res.GetProperty("results")[1];
            Assert.Equal(("[\"b\",\"c\"]", "[[2,3]]", 1), (second.GetProperty("columns").GetRawText(), second.GetProperty("rows").GetRawText(), second.GetProperty("rowCount").GetInt32()));
            Assert.Equal("[\"1 rows\",\"1 rows\"]", res.GetProperty("messages").GetRawText());

            // exports a join with two columns of one name as CSV
            var export = await Send(client, HttpMethod.Post, "/export", new { source = "lite", query = "SELECT c.id, o.id FROM customers c JOIN orders o ON o.customer_id = c.id ORDER BY o.id", format = "csv" });
            Assert.Equal(HttpStatusCode.OK, export.Status);
            var lines = Encoding.UTF8.GetString(export.Bytes).TrimStart('﻿').Split("\r\n");
            Assert.Equal(["id,id", "1,1", "1,2", "2,3"], lines.Take(4));
        }
        finally
        {
            client.Dispose();
            await host.StopAsync();
        }
    }

    // ── the plugin entry ──────────────────────────────────────────────────

    [Fact]
    public async Task ThePluginEntry_AddsASqliteSource()
    {
        var dir = Path.Combine(seed.Dir, "entry");
        Directory.CreateDirectory(dir);
        using var host = await StartAsync(cli => cli.AddPlugin<SqlPluginEntry>(new { name = "mine", filename = seed.File, readOnly = true }), dir);
        try
        {
            await host.Services.GetRequiredService<Qodalis.Cli.Config.CliConfigRegistry>().ReadyAsync();
            var registry = host.Services.GetRequiredService<DataExplorerRegistry>();
            _ = registry.GetSources();
            var entry = registry.Get("mine");
            Assert.NotNull(entry);
            Assert.Equal((DataExplorerDialect.Sqlite, true), (entry!.Value.Options.Dialect, entry.Value.Options.ReadOnly));
            Assert.IsType<SqlDataExplorerProvider>(entry.Value.Provider);
            Assert.True((await entry.Value.Provider.ExecuteAsync(Ctx("SELECT 1"))).Success);
            // The entry offers SQLite only: its connection setting is a file, there is no engine to choose
            Assert.Contains(SqlPluginEntry.Settings, s => s.Key == "filename");
            Assert.DoesNotContain(SqlPluginEntry.Settings, s => s.Key == "type");
        }
        finally
        {
            await host.StopAsync();
        }
    }
}

internal static class RowExtensions
{
    /// <summary>The cells of an array row.</summary>
    public static IList<object?> ToObjectList(this object row) => ((System.Collections.IEnumerable)row).Cast<object?>().ToList();
}
