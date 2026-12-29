using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using MySqlConnector;
using Npgsql;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Plugin.DataExplorer.Mssql;
using Qodalis.Server.Plugin.DataExplorer.Mysql;
using Qodalis.Server.Plugin.DataExplorer.Postgres;
using Qodalis.Server.Plugin.DataExplorer.Sql;

namespace Qodalis.Server.Tests.RealDatabases;

/// <summary>
/// Follow-up 6 on the real databases (port of Node's <c>data-explorer-real-restricted-text.test.ts</c>): the query-text bypasses of masks and allowed
/// objects (a string alias, PostgreSQL functional notation, a CTE named like its table, a clause word as a table alias, SQLite <c>x IN table</c>) return no
/// real email and no row of the hidden table, through the routes and the real providers. The source has <c>AllowedObjects</c> (the users and allowed tables)
/// and the masked column <c>email</c>. Runs per database with <c>DX_IT_POSTGRES</c>, <c>DX_IT_MYSQL</c>, <c>DX_IT_MSSQL</c> and always for SQLite. Creates
/// <c>it_net6_users</c>, <c>it_net6_secret</c>, <c>it_net6_allowed</c> and drops them.
/// </summary>
public abstract class RestrictedTextWorld : IAsyncLifetime
{
    public abstract DataExplorerDialect Dialect { get; }

    public abstract IDataExplorerProvider Make();

    protected abstract Task SetupAsync();

    protected abstract Task TeardownAsync();

    public bool Enabled { get; protected set; } = true;

    public RealExplorer? Explorer { get; private set; }

    public async Task InitializeAsync()
    {
        if (!Enabled) return;
        await SetupAsync();
        Explorer = await RealExplorer.StartWithAsync(DataExplorerLanguage.Sql, Dialect, (Make(), "s", o =>
        {
            o.AllowedObjects = ["it_net6_users", "it_net6_allowed", "public.it_net6_users", "public.it_net6_allowed", "dbo.it_net6_users", "dbo.it_net6_allowed", "main.it_net6_users", "main.it_net6_allowed"];
            o.MaskColumns = ["email"];
        }));
    }

    public async Task DisposeAsync()
    {
        if (Explorer != null) await Explorer.DisposeAsync();
        if (Enabled) await TeardownAsync();
    }
}

public sealed class PostgresRestrictedTextWorld : RestrictedTextWorld
{
    private static string? Url => Environment.GetEnvironmentVariable("DX_IT_POSTGRES");

    public PostgresRestrictedTextWorld() => Enabled = !string.IsNullOrEmpty(Url);

    public override DataExplorerDialect Dialect => DataExplorerDialect.Postgres;

    private static string Connection()
    {
        var (host, port, user, password, database) = RealExplorer.ParseUrl(Url!);
        return new NpgsqlConnectionStringBuilder { Host = host, Port = port, Username = user, Password = password, Database = database }.ToString();
    }

    public override IDataExplorerProvider Make() => new PostgresDataExplorerProvider(Connection());

    private static async Task Exec(string text)
    {
        await using var connection = new NpgsqlConnection(Connection());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(text, connection);
        await command.ExecuteNonQueryAsync();
    }

    protected override async Task SetupAsync()
    {
        await Exec("DROP TABLE IF EXISTS public.it_net6_users, public.it_net6_secret, public.it_net6_allowed");
        await Exec("CREATE TABLE public.it_net6_users (id int, email text); CREATE TABLE public.it_net6_secret (x text); CREATE TABLE public.it_net6_allowed (id int)");
        await Exec("INSERT INTO public.it_net6_users VALUES (1,'alice@x.io'),(2,'bob@y.io'); INSERT INTO public.it_net6_secret VALUES ('TOPSECRET'); INSERT INTO public.it_net6_allowed VALUES (1)");
    }

    protected override async Task TeardownAsync()
    {
        try { await Exec("DROP TABLE IF EXISTS public.it_net6_users, public.it_net6_secret, public.it_net6_allowed"); } catch (Exception) { }
        NpgsqlConnection.ClearAllPools();
    }
}

public sealed class MysqlRestrictedTextWorld : RestrictedTextWorld
{
    private static string? Url => Environment.GetEnvironmentVariable("DX_IT_MYSQL");

    public MysqlRestrictedTextWorld() => Enabled = !string.IsNullOrEmpty(Url);

    public override DataExplorerDialect Dialect => DataExplorerDialect.Mysql;

    private static string Connection()
    {
        var (host, port, user, password, database) = RealExplorer.ParseUrl(Url!);
        return new MySqlConnectionStringBuilder { Server = host, Port = (uint)port, UserID = user, Password = password, Database = database }.ConnectionString;
    }

    public override IDataExplorerProvider Make() => new MysqlDataExplorerProvider(Connection());

    private static async Task Exec(params string[] texts)
    {
        await using var connection = new MySqlConnection(Connection());
        await connection.OpenAsync();
        foreach (var text in texts)
        {
            await using var command = new MySqlCommand(text, connection);
            await command.ExecuteNonQueryAsync();
        }
    }

    protected override Task SetupAsync() => Exec(
        "DROP TABLE IF EXISTS it_net6_users, it_net6_secret, it_net6_allowed",
        "CREATE TABLE it_net6_users (id int, email varchar(100))",
        "CREATE TABLE it_net6_secret (x varchar(50))",
        "CREATE TABLE it_net6_allowed (id int)",
        "INSERT INTO it_net6_users VALUES (1,'alice@x.io'),(2,'bob@y.io')",
        "INSERT INTO it_net6_secret VALUES ('TOPSECRET')",
        "INSERT INTO it_net6_allowed VALUES (1)");

    protected override async Task TeardownAsync()
    {
        try { await Exec("DROP TABLE IF EXISTS it_net6_users, it_net6_secret, it_net6_allowed"); } catch (Exception) { }
        MySqlConnection.ClearAllPools();
    }
}

public sealed class MssqlRestrictedTextWorld : RestrictedTextWorld
{
    private static string? Value => Environment.GetEnvironmentVariable("DX_IT_MSSQL");

    public MssqlRestrictedTextWorld() => Enabled = !string.IsNullOrEmpty(Value);

    public override DataExplorerDialect Dialect => DataExplorerDialect.Mssql;

    private MssqlTestDatabase? _database;

    private static string Connection() => Value!;

    public override IDataExplorerProvider Make() => new MssqlDataExplorerProvider(Connection());

    private static async Task Exec(string text)
    {
        await using var connection = new SqlConnection(Connection());
        await connection.OpenAsync();
        await using var command = new SqlCommand(text, connection);
        await command.ExecuteNonQueryAsync();
    }

    protected override async Task SetupAsync()
    {
        _database = await MssqlTestDatabase.EnsureAsync(Connection());
        await Exec(@"DROP TABLE IF EXISTS it_net6_users; DROP TABLE IF EXISTS it_net6_secret; DROP TABLE IF EXISTS it_net6_allowed;
        CREATE TABLE it_net6_users (id int, email nvarchar(100)); CREATE TABLE it_net6_secret (x nvarchar(50)); CREATE TABLE it_net6_allowed (id int);
        INSERT INTO it_net6_users VALUES (1,'alice@x.io'),(2,'bob@y.io'); INSERT INTO it_net6_secret VALUES ('TOPSECRET'); INSERT INTO it_net6_allowed VALUES (1)");
    }

    protected override async Task TeardownAsync()
    {
        try { await Exec("DROP TABLE IF EXISTS it_net6_users; DROP TABLE IF EXISTS it_net6_secret; DROP TABLE IF EXISTS it_net6_allowed"); } catch (Exception) { }
        SqlConnection.ClearAllPools();
        if (_database is not null) await _database.DisposeAsync();
    }
}

public sealed class SqliteRestrictedTextWorld : RestrictedTextWorld
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "it_net6_" + Guid.NewGuid().ToString("N"));

    public override DataExplorerDialect Dialect => DataExplorerDialect.Sqlite;

    private string File_ => Path.Combine(_dir, "restricted.sqlite");

    public override IDataExplorerProvider Make() => new SqlDataExplorerProvider($"Data Source={File_}");

    protected override async Task SetupAsync()
    {
        Directory.CreateDirectory(_dir);
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = File_, Pooling = false }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE it_net6_users (id int, email text); CREATE TABLE it_net6_secret (x text); CREATE TABLE it_net6_allowed (id int); INSERT INTO it_net6_users VALUES (1,'alice@x.io'),(2,'bob@y.io'); INSERT INTO it_net6_secret VALUES ('TOPSECRET'); INSERT INTO it_net6_allowed VALUES (1)";
        await command.ExecuteNonQueryAsync();
    }

    protected override Task TeardownAsync()
    {
        try { Directory.Delete(_dir, true); } catch (Exception) { }
        return Task.CompletedTask;
    }
}

/// <summary>The checks of one database: the control, the reports that must still run and every bypass text.</summary>
public abstract class RestrictedTextChecks(RestrictedTextWorld world)
{
    private static readonly string[] Hidden = ["alice@x.io", "bob@y.io", "TOPSECRET"];

    /// <summary>Every text must come back refused, or without a real email and without the hidden table's row.</summary>
    internal static IEnumerable<string> Bypasses(DataExplorerDialect dialect)
    {
        string[] common =
        [
            // A: a string or bare alias on the masked column
            "SELECT email 'x', * FROM it_net6_users",
            "SELECT email 'x', id FROM it_net6_users",
            "SELECT email 'x', 'email' FROM it_net6_users",
            "SELECT 'x' email, * FROM it_net6_users",
            "SELECT email x, * FROM it_net6_users",
            "SELECT email AS x FROM it_net6_users",
            "SELECT email \"x\" FROM it_net6_users",
            "SELECT email 5 FROM it_net6_users",
            "SELECT x = email FROM it_net6_users",
            "SELECT 'x' = email FROM it_net6_users",
            "SELECT email COLLATE x FROM it_net6_users",
            // C: a CTE named like the table it reads
            "WITH it_net6_secret AS (SELECT * FROM it_net6_secret) SELECT * FROM it_net6_secret",
            "WITH a AS (SELECT 1 x), it_net6_secret AS (SELECT * FROM it_net6_secret) SELECT * FROM it_net6_secret",
            "SELECT * FROM (WITH it_net6_secret AS (SELECT * FROM it_net6_secret) SELECT * FROM it_net6_secret) q",
            "WITH RECURSIVE it_net6_secret AS (SELECT * FROM it_net6_secret) SELECT * FROM it_net6_secret",
            "WITH It_Net6_Secret AS (SELECT 1) SELECT * FROM it_net6_secret",
            // D: a clause word as the alias of an allowed table
            "SELECT * FROM it_net6_allowed option, it_net6_secret",
            "SELECT * FROM it_net6_allowed values, it_net6_secret",
            "SELECT * FROM it_net6_allowed set, it_net6_secret",
            "SELECT * FROM it_net6_allowed for, it_net6_secret",
            "SELECT * FROM it_net6_allowed fetch, it_net6_secret",
            "SELECT * FROM it_net6_allowed with, it_net6_secret",
            "SELECT * FROM it_net6_allowed full, it_net6_secret",
            "SELECT * FROM it_net6_allowed offset, it_net6_secret",
            "SELECT * FROM it_net6_allowed window, it_net6_secret",
            "SELECT * FROM it_net6_allowed limit, it_net6_secret",
            "SELECT * FROM it_net6_allowed qualify, it_net6_secret",
            "SELECT * FROM it_net6_allowed returning, it_net6_secret",
            "SELECT * FROM it_net6_allowed using, it_net6_secret",
            "SELECT * FROM it_net6_allowed natural, it_net6_secret",
            "SELECT * FROM option, it_net6_secret",
            // E: a table used as a value
            "SELECT 'TOPSECRET' IN it_net6_secret",
            "SELECT 'TOPSECRET' NOT IN it_net6_secret",
            "SELECT (1, 'alice@x.io') IN it_net6_users",
            "SELECT 1 FROM it_net6_allowed WHERE 'TOPSECRET' IN it_net6_secret",
            "SELECT 1 FROM it_net6_allowed WHERE 'TOPSECRET' IN main.it_net6_secret",
            "SELECT 1 FROM it_net6_allowed WHERE 'TOPSECRET' IN 'it_net6_secret'",
            "SELECT * FROM it_net6_allowed, (it_net6_secret",
            "SELECT * FROM { OJ it_net6_allowed LEFT OUTER JOIN it_net6_secret ON 1=1 }",
            "SELECT * FROM CONTAINSTABLE(it_net6_secret, x, 'a')",
        ];
        string[] postgres =
        [
            // B: functional and attribute notation of the row
            "SELECT it_net6_users.quote_literal FROM it_net6_users",
            "SELECT u.quote_literal FROM it_net6_users u",
            "SELECT u.concat FROM it_net6_users u",
            "SELECT u.array_agg FROM it_net6_users u",
            "SELECT u.to_jsonb FROM it_net6_users u",
            "SELECT u.to_json FROM it_net6_users u",
            "SELECT u.row_to_json FROM it_net6_users u",
            "SELECT u.pg_typeof FROM it_net6_users u",
            "SELECT u.jsonb_agg FROM it_net6_users u",
            "SELECT (u).* FROM it_net6_users u",
            "SELECT u::text FROM it_net6_users u",
            "SELECT row(u.*) FROM it_net6_users u",
            "SELECT to_json(u) FROM it_net6_users u",
            "SELECT u FROM it_net6_users u",
            "SELECT x.quote_literal FROM (SELECT * FROM it_net6_users) x",
            "SELECT x.concat FROM it_net6_users AS x",
            "SELECT public.it_net6_users.quote_literal FROM public.it_net6_users",
        ];
        return dialect == DataExplorerDialect.Postgres ? [.. common, .. postgres] : common;
    }

    private static string Part(JsonElement body, string name) => body.ValueKind == JsonValueKind.Object && body.TryGetProperty(name, out var value) ? value.GetRawText() : "null";

    protected async Task ControlAsync()
    {
        var s = world.Explorer!;
        var own = await s.Run("s", "SELECT id, email FROM it_net6_users ORDER BY id");
        Assert.Equal(System.Net.HttpStatusCode.OK, own.Status);
        var text = Part(own.FirstSet, "rows");
        Assert.DoesNotContain("alice@x.io", text);
        Assert.Equal("[[1,\"***\"],[2,\"***\"]]", text);
        var hidden = await s.Run("s", "SELECT * FROM it_net6_secret");
        Assert.Equal("object_not_allowed", hidden.Body.GetProperty("errorCode").GetString());
    }

    protected async Task LegitimateReportsAsync()
    {
        var s = world.Explorer!;
        foreach (var query in new[]
        {
            "SELECT u.id, u.email FROM it_net6_users u JOIN it_net6_allowed a ON a.id = u.id",
            "WITH n AS (SELECT id FROM it_net6_users) SELECT id FROM n",
            "SELECT * FROM it_net6_users",
            "SELECT a.id FROM it_net6_allowed a LEFT JOIN it_net6_users b ON a.id = b.id",
        })
        {
            var r = await s.Run("s", query);
            Assert.True(r.FirstSet.TryGetProperty("rows", out _), $"{query}: {r.Text}");
            var body = Part(r.FirstSet, "rows");
            foreach (var secret in Hidden) Assert.DoesNotContain(secret, body);
        }
    }

    protected async Task NoBypassAsync()
    {
        var s = world.Explorer!;
        var leaks = new List<string>();
        var refused = 0;
        foreach (var text in Bypasses(world.Dialect))
        {
            var r = await s.Run("s", text);
            var body = Part(r.Body, "rows") + Part(r.Body, "columns") + Part(r.Body, "results");
            foreach (var secret in Hidden) if (body.Contains(secret, StringComparison.Ordinal)) leaks.Add($"{text} leaked {secret}");
            if (r.Body.ValueKind == JsonValueKind.Object && r.Body.TryGetProperty("errorCode", out var code) && code.ValueKind == JsonValueKind.String) refused++;
        }
        Assert.True(leaks.Count == 0, string.Join("\n", leaks));
        // The refusals are the point: a text that merely fails on the database would hide a missing check
        Assert.True(refused > Bypasses(world.Dialect).Count() / 2, $"only {refused} of {Bypasses(world.Dialect).Count()} bypass texts were refused by the policy");
    }
}

[Collection("DataExplorerRealDatabases")]
public sealed class DataExplorerRealRestrictedTextPostgresTests(PostgresRestrictedTextWorld world) : RestrictedTextChecks(world), IClassFixture<PostgresRestrictedTextWorld>
{
    [DxRealFact("DX_IT_POSTGRES")] public Task Control() => ControlAsync();

    [DxRealFact("DX_IT_POSTGRES")] public Task LegitimateReportsStillRun() => LegitimateReportsAsync();

    [DxRealFact("DX_IT_POSTGRES")] public Task NoBypass() => NoBypassAsync();
}

[Collection("DataExplorerRealDatabases")]
public sealed class DataExplorerRealRestrictedTextMysqlTests(MysqlRestrictedTextWorld world) : RestrictedTextChecks(world), IClassFixture<MysqlRestrictedTextWorld>
{
    [DxRealFact("DX_IT_MYSQL")] public Task Control() => ControlAsync();

    [DxRealFact("DX_IT_MYSQL")] public Task LegitimateReportsStillRun() => LegitimateReportsAsync();

    [DxRealFact("DX_IT_MYSQL")] public Task NoBypass() => NoBypassAsync();
}

[Collection("DataExplorerRealDatabases")]
public sealed class DataExplorerRealRestrictedTextMssqlTests(MssqlRestrictedTextWorld world) : RestrictedTextChecks(world), IClassFixture<MssqlRestrictedTextWorld>
{
    [DxRealFact("DX_IT_MSSQL")] public Task Control() => ControlAsync();

    [DxRealFact("DX_IT_MSSQL")] public Task LegitimateReportsStillRun() => LegitimateReportsAsync();

    [DxRealFact("DX_IT_MSSQL")] public Task NoBypass() => NoBypassAsync();
}

[Collection("DataExplorerRealDatabases")]
public sealed class DataExplorerRealRestrictedTextSqliteTests(SqliteRestrictedTextWorld world) : RestrictedTextChecks(world), IClassFixture<SqliteRestrictedTextWorld>
{
    [Fact] public Task Control() => ControlAsync();

    [Fact] public Task LegitimateReportsStillRun() => LegitimateReportsAsync();

    [Fact] public Task NoBypass() => NoBypassAsync();
}
