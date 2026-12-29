using System.Data;
using System.Data.Common;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Abstractions.Notifications;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Databases;
using Qodalis.Server.Plugin.Docker;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Plugin.FileSystem;
using Qodalis.Server.Security;
using Qodalis.Server.Tests.Config;
using Qodalis.Server.Tests.Docker;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

/// <summary>
/// The flow steps the plugins share (spec 7d): <c>reports.generate</c>, <c>databases.query</c>, <c>filesystem.read</c>/<c>write</c>, <c>docker.container</c> and
/// <c>users.notify</c>, each an <see cref="Qodalis.Server.Abstractions.Flows.IFlowStepProvider"/> of its own plugin (port of Node's flows-plugin-steps tests, and the notification tests).
/// </summary>
public sealed class FlowsPluginSteps3dTests
{
    private static readonly QdPrincipal Root = FlowsService.SystemCaller;

    private static JsonObject J(string json) => (JsonObject)JsonNode.Parse(json)!;

    private static string Quote(IEnumerable<string> items) => string.Join(",", items.Select(i => $"\"{i}\""));

    /// <summary>A flow of one step: its output is the flow's, a failure is caught by the error port and answered as <c>{ error, message }</c>.</summary>
    private static JsonObject Single(string type, string config, params string[] permissions) => J("""
        {"schema":1,"permissions":[@PERMS@],"nodes":[
          {"id":"trigger","type":"trigger.manual","config":{}},
          {"id":"step","type":"@TYPE@","config":@CONFIG@},
          {"id":"done","type":"control.end","config":{"output":"{{ steps.step.output }}"}},
          {"id":"failed","type":"control.end","config":{"output":{"error":"{{ steps.step.error.code }}","message":"{{ steps.step.error.message }}"}}}],
         "edges":[{"id":"e1","from":"trigger","to":"step","port":"out"},{"id":"e2","from":"step","to":"done","port":"out"},{"id":"e3","from":"step","to":"failed","port":"error"}]}
        """.Replace("@PERMS@", Quote(permissions)).Replace("@TYPE@", type).Replace("@CONFIG@", config));

    private static async Task<FlowRunView> RunFlowAsync(IServiceProvider sp, string name, JsonObject definition, QdPrincipal? caller = null)
    {
        var flows = sp.GetRequiredService<FlowsService>();
        var made = await flows.CreateAsync(Root, new FlowCreateRequest { Name = JsonValue.Create(name), Definition = definition });
        await flows.PublishAsync(Root, made.Id);
        var id = await flows.StartRunAsync(name, null, caller ?? Root);
        return await flows.WaitForRunAsync(Root, id, new FlowWaitOptions { Timeout = TimeSpan.FromSeconds(20), Poll = TimeSpan.FromMilliseconds(10) });
    }

    private static FlowStepCatalogEntry Entry(IServiceProvider sp, string type) => sp.GetRequiredService<FlowStepRegistry>().Catalog().Single(e => e.Type == type);

    private static string? ErrorOf(FlowRunView run) => (string?)run.Output?["error"] ?? (string?)run.Error?["code"];

    private static double Num(JsonNode? node) => Qodalis.Server.Expressions.FlowExpression.IsNumber(node, out var d) ? d : double.NaN;

    private static async Task<List<string>> IssueCodesAsync(IServiceProvider sp, string name, JsonObject definition, bool fields = false)
    {
        var made = await sp.GetRequiredService<FlowsService>().CreateAsync(Root, new FlowCreateRequest { Name = JsonValue.Create(name), Definition = definition });
        return [.. made.Issues.Select(i => fields ? i.Field ?? "" : i.Code)];
    }

    // ---------------------------------------------------------------------------------------------------- reports.generate

    [Fact]
    public async Task ReportsGenerate_IsListedWithItsGroupAndPermission_RunsAReportAsTheFlow_AndWithAFormatAnswersADownloadLink()
    {
        await using var host = await ReportsTestHost.StartAsync(qd: c => c.AddFlows(f => f.WorkerIntervalMs = 20));
        var sp = host.Inner.Host.Services;
        var entry = Entry(sp, "reports.generate");
        Assert.Equal(("Reports", true, "reports"), (entry.Group, entry.Available, entry.Plugin));
        Assert.Equal(["reports:run"], entry.RequiredPermissions);
        Assert.Equal("report", (string?)entry.ConfigSchema["properties"]!["report"]!["format"]);

        var plain = await RunFlowAsync(sp, "report-run", Single("reports.generate", """{"report":"sales"}""", "reports:run"));
        Assert.Equal("completed", plain.Status);
        Assert.Equal("completed", (string?)plain.Output!["status"]);
        Assert.Matches(@"\S+", (string?)plain.Output["runId"] ?? "");

        var filed = await RunFlowAsync(sp, "report-file", Single("reports.generate", """{"report":"sales","format":"csv","parameters":{}}""", "reports:run"));
        Assert.Matches("/api/qd/reports/files/", (string?)filed.Output!["url"] ?? "");
        Assert.False(string.IsNullOrEmpty((string?)filed.Output["runId"]));
        Assert.EndsWith(".csv", (string?)filed.Output["fileId"] ?? "");
    }

    [Fact]
    public async Task ReportsGenerate_AMissingReportOrAnUnavailableFormatFailsTheStepWithACodeTheErrorPortCanRead_TheFlowMustGrantReportsRun()
    {
        await using var host = await ReportsTestHost.StartAsync(qd: c => c.AddFlows(f => f.WorkerIntervalMs = 20));
        var sp = host.Inner.Host.Services;
        Assert.Equal("config_error", (string?)(await RunFlowAsync(sp, "report-missing", Single("reports.generate", """{"report":"nope"}""", "reports:run"))).Output!["error"]);
        var noFormat = await RunFlowAsync(sp, "report-format", Single("reports.generate", """{"report":"sales","format":"docx"}""", "reports:run"));
        Assert.Equal("format_unavailable", (string?)noFormat.Output!["error"]);
        Assert.Matches(@"formats that work: .*csv", noFormat.Output.ToJsonString());
        Assert.Contains("missing_permission", await IssueCodesAsync(sp, "report-noperm", Single("reports.generate", """{"report":"sales"}""")));
    }

    // ---------------------------------------------------------------------------------------------------- databases.query

    private sealed class DatabasesRig : IAsyncDisposable
    {
        public readonly string File = Path.Combine(Path.GetTempPath(), $"qd-flows-db-{Guid.NewGuid():N}.db");
        public UsersTestHost Host = null!;
        public IServiceProvider Services => Host.Host.Services;

        public static async Task<DatabasesRig> StartAsync()
        {
            var rig = new DatabasesRig();
            await using (var seed = new SqliteConnection($"Data Source={rig.File}"))
            {
                await seed.OpenAsync();
                await using var command = seed.CreateCommand();
                command.CommandText = "CREATE TABLE orders (id INTEGER PRIMARY KEY, customer TEXT, total REAL); INSERT INTO orders (customer, total) VALUES ('ann', 10), ('bob', 25), ('ann', 40);";
                await command.ExecuteNonQueryAsync();
            }
            rig.Host = await UsersTestHost.StartAsync(configureQd: qd => qd
                .AddDatabases(d => d.AddDatabase("main", db => db.UseConnection(_ => new SqliteConnection($"Data Source={rig.File}"))))
                .AddFlows(f => f.WorkerIntervalMs = 20));
            return rig;
        }

        public async Task<long> CountAsync()
        {
            await using var connection = new SqliteConnection($"Data Source={File}");
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM orders";
            return (long)(await command.ExecuteScalarAsync())!;
        }

        public async ValueTask DisposeAsync()
        {
            await Host.DisposeAsync();
            SqliteConnection.ClearAllPools();
            System.IO.File.Delete(File);
        }
    }

    [Fact]
    public async Task DatabasesQuery_IsListedWithItsGroupAndPermission_ReadsRowsWithBoundNamedParameters_CapsThemAndSaysWhenItDid()
    {
        await using var rig = await DatabasesRig.StartAsync();
        var sp = rig.Services;
        var entry = Entry(sp, "databases.query");
        Assert.Equal(("Databases", true, "databases"), (entry.Group, entry.Available, entry.Plugin));
        Assert.Equal(["databases:query"], entry.RequiredPermissions);
        Assert.Equal("database-connection", (string?)entry.ConfigSchema["properties"]!["connection"]!["format"]);
        var rows = await RunFlowAsync(sp, "q-rows", Single("databases.query", """{"connection":"main","sql":"SELECT customer, total FROM orders WHERE customer = @who ORDER BY total","parameters":{"who":"ann"}}""", "databases:query"));
        Assert.True(Qodalis.Server.Expressions.FlowExpression.DeepEqual(J("""{"rows":[{"customer":"ann","total":10},{"customer":"ann","total":40}],"rowCount":2,"truncated":false}"""), rows.Output));
        var capped = await RunFlowAsync(sp, "q-cap", Single("databases.query", """{"connection":"main","sql":"SELECT id FROM orders ORDER BY id","maxRows":2}""", "databases:query"));
        Assert.True(Qodalis.Server.Expressions.FlowExpression.DeepEqual(J("""{"rows":[{"id":1},{"id":2}],"rowCount":3,"truncated":true}"""), capped.Output));
        // a value that looks like SQL is data, never part of the statement
        var hostile = await RunFlowAsync(sp, "q-hostile", Single("databases.query", """{"connection":"main","sql":"SELECT id FROM orders WHERE customer = @who","parameters":{"who":"x' OR '1'='1"}}""", "databases:query"));
        Assert.Empty(hostile.Output!["rows"]!.AsArray());
    }

    [Fact]
    public async Task DatabasesQuery_AnEmptyConnectionRunsOnTheDefaultSqlConnection_TheInputPicksFromConnections()
    {
        await using var rig = await DatabasesRig.StartAsync();
        var sp = rig.Services;
        var entry = Entry(sp, "databases.query");
        Assert.True(entry.Secrets);
        var connection = entry.ConfigSchema["properties"]!["connection"]!;
        Assert.Equal("""{"provider":"connections","params":{"kind":"sql"}}""", connection["choices"]!.ToJsonString());
        Assert.Equal("""["sql"]""", entry.ConfigSchema["required"]!.ToJsonString());
        var empty = await RunFlowAsync(sp, "q-default", Single("databases.query", """{"connection":"","sql":"SELECT id FROM orders ORDER BY id"}""", "databases:query"));
        Assert.Equal(3, (int)empty.Output!["rowCount"]!);
        var missing = await RunFlowAsync(sp, "q-default2", Single("databases.query", """{"sql":"SELECT id FROM orders ORDER BY id"}""", "databases:query"));
        Assert.Equal(3, (int)missing.Output!["rowCount"]!);
        var unknown = await RunFlowAsync(sp, "q-nope", Single("databases.query", """{"connection":"nope","sql":"SELECT 1"}""", "databases:query"));
        Assert.Equal("config_error", (string?)unknown.Output?["error"]);
        Assert.Contains("unknown database: nope", unknown.Output!.ToJsonString());
    }

    [Fact]
    public async Task DatabasesQuery_RefusesWritesAndSecondStatementsUnlessWriteIsOn_UnknownDatabasesMissingParametersAndABadMaxRows()
    {
        await using var rig = await DatabasesRig.StartAsync();
        var sp = rig.Services;
        string[] read = ["databases:query"];
        var n = 0;
        async Task<string?> Code(string config, params string[] perms)
        {
            var merged = config.Contains("\"connection\"") ? config : "{\"connection\":\"main\"," + config[1..];
            return (string?)(await RunFlowAsync(sp, $"q{++n}", Single("databases.query", merged, perms.Length > 0 ? perms : read))).Output?["error"];
        }
        Assert.Equal("config_error", await Code("""{"sql":"DELETE FROM orders"}"""));
        Assert.Equal("config_error", await Code("""{"sql":"SELECT 1; DELETE FROM orders"}"""));
        Assert.Equal("config_error", await Code("""{"sql":"SELECT * INTO copy FROM orders"}"""));
        Assert.Equal("config_error", await Code("""{"sql":"WITH x AS (DELETE FROM orders RETURNING id) SELECT * FROM x"}"""));
        Assert.Equal("config_error", await Code("""{"sql":"SELECT @a","parameters":{"b":1}}"""));
        Assert.Equal("config_error", await Code("""{"sql":"SELECT 1","maxRows":5000}"""));
        Assert.Equal("config_error", await Code("""{"connection":"nope","sql":"SELECT 1"}"""));
        Assert.Equal(3, await rig.CountAsync());
        // a keyword inside a string or a comment is fine
        Assert.Null(await Code("""{"sql":"SELECT 'delete; drop' AS s -- delete from orders"}"""));
        // write: true needs databases:migrate (and then runs)
        Assert.Null(await Code("""{"sql":"DELETE FROM orders WHERE customer = 'bob'","write":true}""", "databases:query", "databases:migrate"));
        Assert.Equal(2, await rig.CountAsync());
        var denied = await RunFlowAsync(sp, "q-w2", Single("databases.query", """{"connection":"main","sql":"DELETE FROM orders","write":true}""", "databases:query"), new QdPrincipal("flow", "flow", ["databases:query", "flows:run"]));
        Assert.Equal("permission_denied", (string?)denied.Output?["error"] ?? (string?)denied.Error?["code"]);
        Assert.Equal(2, await rig.CountAsync());
        // write: true is one statement too
        Assert.Equal("config_error", await Code("""{"sql":"DELETE FROM orders; DELETE FROM orders","write":true}""", "databases:query", "databases:migrate"));
        Assert.Equal(2, await rig.CountAsync());
    }

    [Fact]
    public async Task DatabasesQuery_AReadRunsWhereTheDatabaseItselfRefusesToWrite_SqliteQueryOnly_WhateverTheKeywordCheckLetThrough_TheSettingIsRestored()
    {
        await using var rig = await DatabasesRig.StartAsync();
        var main = rig.Services.GetRequiredService<QdDatabases>().Database("main")!;
        string[] attempts = ["WITH x AS (SELECT 1) DELETE FROM orders", "/* SELECT */ INSERT INTO orders (customer, total) VALUES ('z', 1)", "DELETE FROM orders -- SELECT", "UPDATE orders SET total = total + 1", "DROP TABLE orders"];
        foreach (var sql in attempts)
        {
            var failure = await Assert.ThrowsAnyAsync<Exception>(() => main.WithSessionAsync(s => DatabasesFlowSteps.RunReadOnlyAsync(s, sql, []), default));
            Assert.Matches("(?i)readonly|read-only|query_only", failure.Message);
        }
        Assert.Equal(3, await rig.CountAsync());
        var ids = await main.WithSessionAsync(s => DatabasesFlowSteps.RunReadOnlyAsync(s, "SELECT id FROM orders ORDER BY id", []), default);
        Assert.Equal([1L, 2L, 3L], ids.Select(r => Convert.ToInt64(r["id"])));
        // restored: an ordinary session writes again
        await main.WithSessionAsync(async s => await s.ExecuteAsync("INSERT INTO orders (customer, total) VALUES ('x', 1)"), default);
        Assert.Equal(4, await rig.CountAsync());
    }

    [Theory]
    [InlineData("WITH x AS (SELECT id FROM orders) DELETE FROM orders WHERE id IN (SELECT id FROM x)", "a data-modifying CTE")]
    [InlineData("WITH x AS (SELECT 1) INSERT INTO orders (customer, total) SELECT 'z', 1 FROM x", "a CTE that inserts")]
    [InlineData("DELETE FROM orders RETURNING id", "DELETE ... RETURNING")]
    [InlineData("INSERT INTO orders (customer, total) VALUES ('z', 1) RETURNING id", "INSERT ... RETURNING")]
    [InlineData("UPDATE orders SET total = 0 RETURNING id", "UPDATE ... RETURNING")]
    [InlineData("REPLACE INTO orders (id, customer, total) VALUES (1, 'z', 1)", "REPLACE")]
    [InlineData("/* harmless */ DELETE FROM orders", "a write behind a block comment")]
    [InlineData("-- harmless\nDELETE FROM orders", "a write behind a line comment")]
    [InlineData("SELECT 1; DELETE FROM orders", "a second statement")]
    [InlineData("SELECT 1 /* ; */ ; DELETE FROM orders", "a second statement after a comment")]
    [InlineData("PRAGMA writable_schema = 1", "PRAGMA writable_schema")]
    [InlineData("PRAGMA query_only = 0", "PRAGMA query_only (the database guard itself)")]
    [InlineData("ATTACH DATABASE ':memory:' AS evil", "ATTACH")]
    [InlineData("DROP TABLE orders", "DROP")]
    public async Task DatabasesQuery_OnARealSqlite_EveryHiddenWriteIsRefusedByTheKeywordAndStatementCheck_WithTheRowsLeftIntact(string sql, string what)
    {
        await using var rig = await DatabasesRig.StartAsync();
        var run = await RunFlowAsync(rig.Services, "q-hostile", Single("databases.query", new JsonObject { ["connection"] = "main", ["sql"] = sql }.ToJsonString(), "databases:query"));
        Assert.True("config_error" == (string?)run.Output?["error"], $"{what}: expected config_error, got {run.Output}");
        Assert.Equal(3, await rig.CountAsync());
    }

    [Theory]
    [InlineData("WITH x AS (SELECT 1) DELETE FROM orders")]
    [InlineData("DELETE FROM orders RETURNING id")]
    [InlineData("INSERT INTO orders (customer, total) VALUES ('z', 1) RETURNING id")]
    [InlineData("/* x */ DELETE FROM orders")]
    [InlineData("-- x\nUPDATE orders SET total = 0")]
    [InlineData("REPLACE INTO orders (id, customer, total) VALUES (1, 'z', 1)")]
    [InlineData("DROP TABLE orders")]
    public async Task DatabasesQuery_OnARealSqlite_ThePragmaQueryOnlyLayerAloneRefusesEveryWrite_EvenWhenTheKeywordCheckIsBypassed(string sql)
    {
        await using var rig = await DatabasesRig.StartAsync();
        var main = rig.Services.GetRequiredService<QdDatabases>().Database("main")!;
        var failure = await Assert.ThrowsAnyAsync<Exception>(() => main.WithSessionAsync(s => DatabasesFlowSteps.RunReadOnlyAsync(s, sql, []), default));
        Assert.Matches("(?i)readonly|read-only|query_only", failure.Message);
        Assert.Equal(3, await rig.CountAsync());
    }

    [Fact]
    public async Task DatabasesQuery_OnARealSqlite_WhatTheDatabaseDoesNotStop_OnlyTheKeywordCheckDoes_AndPlainReadsAndReadOnlyCtesSucceed()
    {
        await using var rig = await DatabasesRig.StartAsync();
        var main = rig.Services.GetRequiredService<QdDatabases>().Database("main")!;
        // PRAGMA writable_schema and ATTACH are not writes to a query_only connection: the database layer lets them run, so only the start-of-statement check (a read starts
        // with SELECT, WITH, SHOW, DESCRIBE, EXPLAIN or VALUES) keeps them out of databases.query
        await main.WithSessionAsync(s => DatabasesFlowSteps.RunReadOnlyAsync(s, "PRAGMA writable_schema = 1", []), default);
        Assert.NotNull(DatabasesFlowSteps.NotReadOnly("PRAGMA writable_schema = 1"));
        Assert.NotNull(DatabasesFlowSteps.NotReadOnly("ATTACH DATABASE ':memory:' AS evil"));
        // a plain SELECT and a read-only CTE run, through the step
        var plain = await RunFlowAsync(rig.Services, "q-plain", Single("databases.query", """{"connection":"main","sql":"SELECT COUNT(*) AS n FROM orders"}""", "databases:query"));
        Assert.True(Qodalis.Server.Expressions.FlowExpression.DeepEqual(J("""{"rows":[{"n":3}],"rowCount":1,"truncated":false}"""), plain.Output));
        var cte = await RunFlowAsync(rig.Services, "q-cte", Single("databases.query", """{"connection":"main","sql":"WITH ann AS (SELECT total FROM orders WHERE customer = 'ann') SELECT SUM(total) AS sum FROM ann"}""", "databases:query"));
        Assert.True(Qodalis.Server.Expressions.FlowExpression.DeepEqual(J("""{"rows":[{"sum":50}],"rowCount":1,"truncated":false}"""), cte.Output));
        Assert.Equal(3, await rig.CountAsync());
    }

    [Fact(Skip = "needs a real PostgreSQL (the Node twin runs it with FLOWS_TEST_PG): not covered here, the begin/rollback statements are covered by the fake-session test")]
    public Task DatabasesQuery_OnARealPostgreSql_AWriteInsideTheReadOnlyTransactionIsRefusedByTheServerItself_AndTheConnectionIsCleanAfterwards() => Task.CompletedTask;

    /// <summary>A connection that records the text of every command (no database behind it).</summary>
    private sealed class RecordingConnection : DbConnection
    {
        public readonly List<string> Log = [];
        private ConnectionState _state = ConnectionState.Open;
        [System.Diagnostics.CodeAnalysis.AllowNull] public override string ConnectionString { get; set; } = "";
        public override string Database => "fake";
        public override string DataSource => "fake";
        public override string ServerVersion => "0";
        public override ConnectionState State => _state;
        public override void ChangeDatabase(string databaseName) { }
        public override void Close() => _state = ConnectionState.Closed;
        public override void Open() => _state = ConnectionState.Open;
        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new NotSupportedException();
        protected override DbCommand CreateDbCommand() => new RecordingCommand(this);

        private sealed class RecordingCommand(RecordingConnection owner) : DbCommand
        {
            [System.Diagnostics.CodeAnalysis.AllowNull] public override string CommandText { get; set; } = "";
            public override int CommandTimeout { get; set; }
            public override CommandType CommandType { get; set; }
            public override bool DesignTimeVisible { get; set; }
            public override UpdateRowSource UpdatedRowSource { get; set; }
            protected override DbConnection? DbConnection { get; set; } = owner;
            protected override DbParameterCollection DbParameterCollection { get; } = new SqliteCommand().Parameters;
            protected override DbTransaction? DbTransaction { get; set; }
            public override void Cancel() { }
            public override int ExecuteNonQuery()
            {
                owner.Log.Add($"exec {CommandText}");
                return 0;
            }
            public override object? ExecuteScalar() => null;
            public override void Prepare() { }
            protected override DbParameter CreateDbParameter() => new SqliteCommand().CreateParameter();
            protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
            {
                owner.Log.Add($"query {CommandText}");
                return new DataTable().CreateDataReader();
            }
        }
    }

    [Theory]
    [InlineData(QdSqlDialects.Postgres, new[] { "exec BEGIN READ ONLY", "query SELECT 1", "exec ROLLBACK" })]
    [InlineData(QdSqlDialects.MySql, new[] { "exec START TRANSACTION READ ONLY", "query SELECT 1", "exec ROLLBACK" })]
    [InlineData(QdSqlDialects.SqlServer, new[] { "query SELECT 1" })]
    public async Task DatabasesQuery_PostgresAndMysqlReadsAreWrappedInAReadOnlyTransactionThatIsRolledBack_SqlServerHasNoSuchMode(string dialect, string[] expected)
    {
        var connection = new RecordingConnection();
        var session = new QdSqlSession(connection, dialect, new ServiceCollection().BuildServiceProvider(), default);
        await DatabasesFlowSteps.RunReadOnlyAsync(session, "SELECT 1", []);
        Assert.Equal(expected, connection.Log);
    }

    [Theory]
    [InlineData("SELECT 1", null)]
    [InlineData("  select a from t where x = 1;  ", null)]
    [InlineData("WITH x AS (SELECT 1) SELECT * FROM x", null)]
    [InlineData("SELECT 'a; b' AS s -- c; d", null)]
    [InlineData("SELECT /* ; */ 1", null)]
    [InlineData("", "the statement is empty")]
    [InlineData("SELECT 1; SELECT 2", "only one statement is allowed")]
    [InlineData("DELETE FROM t", "a read-only query starts with SELECT")]
    [InlineData("SELECT * INTO c FROM t", "INTO is not allowed in a read-only query (set write: true)")]
    [InlineData("SELECT 1 FOR UPDATE", "UPDATE is not allowed in a read-only query (set write: true)")]
    public void DatabasesQuery_TheKeywordCheck_AcceptsOneSelectLikeStatement_AndRefusesAnythingElse(string sql, string? problem)
    {
        var found = DatabasesFlowSteps.NotReadOnly(sql);
        if (problem == null) Assert.Null(found);
        else Assert.StartsWith(problem, found);
    }

    // ---------------------------------------------------------------------------------------------------- filesystem

    private sealed class FilesRig : IAsyncDisposable
    {
        public string Root = "", Outside = "";
        public ConfigTestHost Host = null!;
        public IServiceProvider Services => Host.Host.Services;

        public static async Task<FilesRig> StartAsync(bool readOnly = false)
        {
            var rig = new FilesRig
            {
                Root = DockerCompose.RealPath(Directory.CreateTempSubdirectory("qd-flows-fs-").FullName)!,
                Outside = DockerCompose.RealPath(Directory.CreateTempSubdirectory("qd-flows-out-").FullName)!,
            };
            File.WriteAllText(Path.Combine(rig.Root, "hello.txt"), "hello é world");
            File.WriteAllText(Path.Combine(rig.Outside, "secret.txt"), "top secret");
            rig.Host = await ConfigTestHost.StartAsync(qd =>
            {
                qd.AddFileSystem(o =>
                {
                    var os = new OsFileStorageProvider(new OsProviderOptions { AllowedPaths = [rig.Root] });
                    o.Provider = readOnly ? new ReadOnlyFileStorageProvider(os) : os;
                    o.AllowedPaths.Add(rig.Root);
                });
                qd.AddFlows(f => f.WorkerIntervalMs = 20);
            });
            return rig;
        }

        public async ValueTask DisposeAsync()
        {
            await Host.DisposeAsync();
            Directory.Delete(Root, true);
            Directory.Delete(Outside, true);
        }
    }

    private static string Esc(string path) => path.Replace("\\", "\\\\");

    [Fact]
    public async Task FilesystemRead_ReadsAFileAsUtf8OrBase64AndReportsItsSize_ADirectoryAMissingFileAndAPathOutsideTheFoldersFailTheStep()
    {
        await using var rig = await FilesRig.StartAsync();
        var sp = rig.Services;
        var entry = Entry(sp, "filesystem.read");
        Assert.Equal(("Files", true, "filesystem"), (entry.Group, entry.Available, entry.Plugin));
        Assert.Equal(["files:read"], entry.RequiredPermissions);
        var hello = Esc(Path.Combine(rig.Root, "hello.txt"));
        var bytes = System.Text.Encoding.UTF8.GetBytes("hello é world");
        var utf8 = await RunFlowAsync(sp, "f-read", Single("filesystem.read", $$"""{"path":"{{hello}}"}""", "files:read"));
        Assert.Equal(("hello é world", (double)bytes.Length), ((string?)utf8.Output!["content"], Num(utf8.Output["size"])));
        var b64 = await RunFlowAsync(sp, "f-b64", Single("filesystem.read", $$"""{"path":"{{hello}}","encoding":"base64"}""", "files:read"));
        Assert.Equal((Convert.ToBase64String(bytes), (double)bytes.Length), ((string?)b64.Output!["content"], Num(b64.Output["size"])));
        Assert.Equal("config_error", ErrorOf(await RunFlowAsync(sp, "f-dir", Single("filesystem.read", $$"""{"path":"{{Esc(rig.Root)}}"}""", "files:read"))));
        Assert.Equal("step_error", ErrorOf(await RunFlowAsync(sp, "f-missing", Single("filesystem.read", $$"""{"path":"{{Esc(Path.Combine(rig.Root, "nope.txt"))}}"}""", "files:read"))));
        Assert.Equal("permission_denied", ErrorOf(await RunFlowAsync(sp, "f-out", Single("filesystem.read", $$"""{"path":"{{Esc(Path.Combine(rig.Outside, "secret.txt"))}}"}""", "files:read"))));
        Assert.Contains("encoding", await IssueCodesAsync(sp, "f-enc", Single("filesystem.read", $$"""{"path":"{{hello}}","encoding":"rot13"}""", "files:read"), fields: true));
    }

    [Fact]
    public async Task FilesystemWrite_WritesAFile_KeepsAnExistingOneUnlessOverwriteIsOn_DecodesBase64_IsRefusedOutsideTheFolders()
    {
        await using var rig = await FilesRig.StartAsync();
        var sp = rig.Services;
        string[] perms = ["files:write"];
        var outPath = Path.Combine(rig.Root, "out.txt");
        var written = await RunFlowAsync(sp, "f-write", Single("filesystem.write", $$"""{"path":"{{Esc(outPath)}}","content":"new text"}""", perms));
        Assert.Equal(8, Num(written.Output!["size"]));
        Assert.Equal("new text", File.ReadAllText(outPath));
        Assert.Equal("step_error", ErrorOf(await RunFlowAsync(sp, "f-exists", Single("filesystem.write", $$"""{"path":"{{Esc(outPath)}}","content":"again"}""", perms))));
        Assert.Equal("new text", File.ReadAllText(outPath));
        await RunFlowAsync(sp, "f-over", Single("filesystem.write", $$"""{"path":"{{Esc(outPath)}}","content":"again","overwrite":true}""", perms));
        Assert.Equal("again", File.ReadAllText(outPath));
        var bin = Path.Combine(rig.Root, "bin.dat");
        await RunFlowAsync(sp, "f-b64w", Single("filesystem.write", $$"""{"path":"{{Esc(bin)}}","content":"{{Convert.ToBase64String([1, 2, 3])}}","encoding":"base64"}""", perms));
        Assert.Equal([1, 2, 3], File.ReadAllBytes(bin));
        var elsewhere = Path.Combine(rig.Outside, "x.txt");
        Assert.Equal("permission_denied", ErrorOf(await RunFlowAsync(sp, "f-wout", Single("filesystem.write", $$"""{"path":"{{Esc(elsewhere)}}","content":"x"}""", perms))));
        Assert.False(File.Exists(elsewhere));
    }

    [Fact]
    public async Task FilesystemSteps_AReadOnlyStorageRefusesWrites_TheStepNeedsFilesReadOrWriteInTheFlowPermissions()
    {
        await using var rig = await FilesRig.StartAsync(readOnly: true);
        var sp = rig.Services;
        var target = Esc(Path.Combine(rig.Root, "x.txt"));
        Assert.Equal("permission_denied", ErrorOf(await RunFlowAsync(sp, "f-ro", Single("filesystem.write", $$"""{"path":"{{target}}","content":"x"}""", "files:write"))));
        Assert.Contains("missing_permission", await IssueCodesAsync(sp, "f-noperm", Single("filesystem.read", $$"""{"path":"{{Esc(Path.Combine(rig.Root, "hello.txt"))}}"}""")));
    }

    [Fact]
    public async Task FilesystemSteps_AreNotListedWithoutAFileStorage()
    {
        await using var host = await ConfigTestHost.StartAsync(qd => qd.AddFlows(f => f.WorkerIntervalMs = 20));
        var registry = host.Service<FlowStepRegistry>();
        Assert.False(registry.Has("filesystem.read"));
        Assert.False(registry.Has("filesystem.write"));
    }

    // ---------------------------------------------------------------------------------------------------- docker.container

    [Fact]
    public async Task DockerContainer_IsListedWithItsGroupAndPermission_StopsStartsAndRestartsAContainerAsTheFlowAndAnswersItsState()
    {
        await using var h = await DockerHarness.StartAsync(new DockerHarnessOptions { Flows = true });
        var sp = h.Services;
        var entry = Entry(sp, "docker.container");
        Assert.Equal(("Docker", true, "docker"), (entry.Group, entry.Available, entry.Plugin));
        Assert.Equal(["docker:manage"], entry.RequiredPermissions);
        Assert.Equal("docker-container", (string?)entry.ConfigSchema["properties"]!["container"]!["format"]);
        // the fake engine keeps its fixtures' states: the state is what the engine lists after the call, the calls are what happened
        foreach (var action in new[] { "stop", "start", "restart" })
        {
            var run = await RunFlowAsync(sp, $"d-{action}", Single("docker.container", $$"""{"container":"web","action":"{{action}}"}""", "docker:manage"));
            Assert.Equal("running", (string?)run.Output!["state"]);
        }
        var posts = h.Engine.Requests.Where(r => r.Method == "POST").Select(r => Regex.Replace(r.Path, "[0-9a-f]{64}", "<id>")).Where(p => p.Contains("/containers/<id>/")).ToList();
        Assert.Equal(["/containers/<id>/stop", "/containers/<id>/start", "/containers/<id>/restart"], posts.Select(p => p[p.IndexOf("/containers/", StringComparison.Ordinal)..]));
    }

    [Fact]
    public async Task DockerContainer_AnUnknownContainerAProtectedOrHiddenOneAndABadActionFailTheStep_TheAuditLogSaysWho()
    {
        await using var h = await DockerHarness.StartAsync(new DockerHarnessOptions { Flows = true, Settings = s => s with { Protect = ["db"], Hide = ["worker"] } });
        var sp = h.Services;
        async Task<string?> Code(string name, string config) => (string?)(await RunFlowAsync(sp, name, Single("docker.container", config, "docker:manage"))).Output!["error"];
        Assert.Equal("config_error", await Code("d-nope", """{"container":"nope","action":"stop"}"""));
        Assert.False(string.IsNullOrEmpty(await Code("d-protected", """{"container":"db","action":"stop"}""")));
        Assert.False(string.IsNullOrEmpty(await Code("d-hidden", """{"container":"worker","action":"start"}""")));
        Assert.Contains("action", await IssueCodesAsync(sp, "d-bad", Single("docker.container", """{"container":"web","action":"explode"}""", "docker:manage"), fields: true));
        await RunFlowAsync(sp, "d-audited", Single("docker.container", """{"container":"web","action":"restart"}""", "docker:manage"));
        Assert.Contains(await h.AuditAsync(), a => a.Event == "docker.container.restart");
        Assert.Contains("missing_permission", await IssueCodesAsync(sp, "d-noperm", Single("docker.container", """{"container":"web","action":"stop"}""")));
    }

    // ---------------------------------------------------------------------------------------------------- users.notify

    [Fact]
    public async Task UsersNotify_NotifiesTheNamedUsersTheMembersOfGroupsAndTheHoldersOfAPermission_AndOnlyTheySeeIt()
    {
        await using var h = await UsersTestHost.StartAsync(o => o.ProtectServer = true, configureQd: qd => qd.AddFlows(f => f.WorkerIntervalMs = 20));
        var sp = h.Host.Services;
        var root = await h.RootTokenAsync();
        await h.CreateGroupAsync(root, "bobs", "flows:read");
        await h.CreateGroupAsync(root, "caras", "flows:read", "jobs:read");
        var ann = (await h.CreateUserAsync(root, "ann")).GetProperty("id").GetString()!;
        var bob = (await h.CreateUserAsync(root, "bob", groups: ["bobs"])).GetProperty("id").GetString()!;
        var cara = (await h.CreateUserAsync(root, "cara", groups: ["caras"])).GetProperty("id").GetString()!;
        var dave = (await h.CreateUserAsync(root, "dave")).GetProperty("id").GetString()!;
        var entry = Entry(sp, "users.notify");
        Assert.Equal(("Users", true, "users"), (entry.Group, entry.Available, entry.Plugin));
        Assert.Equal(["users:read"], entry.RequiredPermissions);
        var notifications = sp.GetRequiredService<IQdNotifications>();
        string[] perms = ["users:read"];
        async Task<FlowRunView> Notify(string name, string config) => await RunFlowAsync(sp, name, Single("users.notify", config, perms));
        List<string> Audience(string name)
        {
            var flow = sp.GetRequiredService<FlowsService>().GetAsync(Root, name).Result;
            return [.. notifications.Get($"flows:{flow.Id}:step")?.AudienceUsers ?? []];
        }

        var names = await Notify("n-users", """{"actors":{"users":["ann","nobody-here"]},"title":"Hello ann","message":"Just you","link":"/flows"}""");
        Assert.Equal(1, Num(names.Output!["count"]));
        Assert.Equal([ann], Audience("n-users"));
        var group = await Notify("n-group", """{"actors":{"groups":["bobs","caras"]},"title":"To groups","message":"m"}""");
        Assert.Equal(2, Num(group.Output!["count"]));
        Assert.Equal(new[] { bob, cara }.Order(StringComparer.Ordinal), Audience("n-group").Order(StringComparer.Ordinal));
        var holders = await Notify("n-perm", """{"actors":{"permission":"jobs:read"},"title":"To holders","message":"m"}""");
        // cara's group and root's (the administrators hold every permission)
        Assert.Equal(2, Num(holders.Output!["count"]));
        Assert.Contains(cara, Audience("n-perm"));
        Assert.DoesNotContain(dave, Audience("n-perm"));
        // nobody matched: nothing is sent, the step still completes
        Assert.Equal(0, Num((await Notify("n-none", """{"actors":{"users":["ghost"]},"title":"x","message":"m"}""")).Output!["count"]));
        Assert.Equal("config_error", ErrorOf(await Notify("n-empty", """{"actors":{},"title":"x"}""")));
    }
}
