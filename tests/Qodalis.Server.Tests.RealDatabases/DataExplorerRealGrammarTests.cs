using System.Text.Json;
using System.Text.RegularExpressions;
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

/// <summary>A theory that runs only when its environment variable holds a connection (the data explorer integration tests, as in the Node server).</summary>
public sealed class DxRealTheoryAttribute : TheoryAttribute
{
    public DxRealTheoryAttribute(string environmentVariable)
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(environmentVariable))) Skip = $"set {environmentVariable} to run this against a real database";
    }
}

/// <summary>
/// The positive grammar on the real databases (port of Node's <c>data-explorer-real-grammar.test.ts</c>, Follow-up 7 and 8): the findings of attack 5 and 6
/// end to end, through the routes and the real providers, with the checks of a source that has <c>AllowedObjects</c> (the users, allowed, prof and xusers tables),
/// the masked column <c>email</c> and the dropped column <c>ssn</c>. Every text of a finding comes back refused (the checks read all of a text, and refuse what
/// they cannot follow), and none returns a real email, a real ssn or a row of the hidden table; the control texts still run and come back masked. Runs per
/// database with <c>DX_IT_POSTGRES</c>, <c>DX_IT_MYSQL</c>, <c>DX_IT_MSSQL</c> and always for SQLite. Creates <c>it_net7_users</c>, <c>it_net7_secret</c>,
/// <c>it_net7_allowed</c> (and <c>it_net7_prof</c> or <c>it_net7_xusers</c>) and drops them.
/// </summary>
public abstract class GrammarWorld : IAsyncLifetime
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
            o.AllowedObjects = ["it_net7_users", "it_net7_allowed", "it_net7_prof", "it_net7_xusers"];
            o.MaskColumns = ["email"];
            o.DropColumns = ["ssn"];
        }));
    }

    public async Task DisposeAsync()
    {
        if (Explorer != null) await Explorer.DisposeAsync();
        if (Enabled) await TeardownAsync();
    }
}

public sealed class PostgresGrammarWorld : GrammarWorld
{
    private static string? Url => Environment.GetEnvironmentVariable("DX_IT_POSTGRES");

    public PostgresGrammarWorld() => Enabled = !string.IsNullOrEmpty(Url);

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

    private const string Drops = "DROP TABLE IF EXISTS public.it_net7_users, public.it_net7_secret, public.it_net7_allowed, public.it_net7_prof";

    protected override async Task SetupAsync()
    {
        await Exec(Drops);
        await Exec("CREATE TABLE public.it_net7_users (id int, email text, ssn text, name text); CREATE TABLE public.it_net7_secret (x text); CREATE TABLE public.it_net7_allowed (id int, email text); CREATE TABLE public.it_net7_prof (id int, profile jsonb)");
        await Exec("INSERT INTO public.it_net7_users VALUES (1,'alice@x.io','111-11','Alice'),(2,'bob@y.io','222-22','Bob'); INSERT INTO public.it_net7_secret VALUES ('TOPSECRET'); INSERT INTO public.it_net7_allowed VALUES (1,'carol@z.io')");
        await Exec("INSERT INTO public.it_net7_prof VALUES (1, '{\"email\":\"alice@x.io\",\"ssn\":\"111-11\",\"city\":\"Oslo\"}')");
    }

    protected override async Task TeardownAsync()
    {
        try { await Exec(Drops); } catch (Exception) { }
        NpgsqlConnection.ClearAllPools();
    }
}

public sealed class MysqlGrammarWorld : GrammarWorld
{
    private static string? Url => Environment.GetEnvironmentVariable("DX_IT_MYSQL");

    public MysqlGrammarWorld() => Enabled = !string.IsNullOrEmpty(Url);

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

    private const string Drops = "DROP TABLE IF EXISTS it_net7_users, it_net7_secret, it_net7_allowed";

    protected override Task SetupAsync() => Exec(
        Drops,
        "CREATE TABLE it_net7_users (id int, email varchar(100), ssn varchar(20), name varchar(50))",
        "CREATE TABLE it_net7_secret (x varchar(50))",
        "CREATE TABLE it_net7_allowed (id int, email varchar(100))",
        "INSERT INTO it_net7_users VALUES (1,'alice@x.io','111-11','Alice'),(2,'bob@y.io','222-22','Bob')",
        "INSERT INTO it_net7_secret VALUES ('TOPSECRET')",
        "INSERT INTO it_net7_allowed VALUES (1,'carol@z.io')");

    protected override async Task TeardownAsync()
    {
        try { await Exec(Drops); } catch (Exception) { }
        MySqlConnection.ClearAllPools();
    }
}

public sealed class MssqlGrammarWorld : GrammarWorld
{
    private static string? Value => Environment.GetEnvironmentVariable("DX_IT_MSSQL");

    private MssqlTestDatabase? _database;

    public MssqlGrammarWorld() => Enabled = !string.IsNullOrEmpty(Value);

    public override DataExplorerDialect Dialect => DataExplorerDialect.Mssql;

    public override IDataExplorerProvider Make() => new MssqlDataExplorerProvider(Value!);

    private static async Task Exec(string text)
    {
        await using var connection = new SqlConnection(Value!);
        await connection.OpenAsync();
        await using var command = new SqlCommand(text, connection);
        await command.ExecuteNonQueryAsync();
    }

    private const string Drops = "DROP TABLE IF EXISTS it_net7_users; DROP TABLE IF EXISTS it_net7_secret; DROP TABLE IF EXISTS it_net7_allowed; DROP TABLE IF EXISTS it_net7_xusers";

    protected override async Task SetupAsync()
    {
        _database = await MssqlTestDatabase.EnsureAsync(Value!);
        await Exec(Drops);
        await Exec(@"CREATE TABLE it_net7_users (id int, email nvarchar(100), ssn nvarchar(20), name nvarchar(50));
            CREATE TABLE it_net7_secret (x nvarchar(50)); CREATE TABLE it_net7_allowed (id int, email nvarchar(100)); CREATE TABLE it_net7_xusers (id int, email xml);
            INSERT INTO it_net7_users VALUES (1,'alice@x.io','111-11','Alice'),(2,'bob@y.io','222-22','Bob'); INSERT INTO it_net7_secret VALUES ('TOPSECRET');
            INSERT INTO it_net7_allowed VALUES (1,'carol@z.io'); INSERT INTO it_net7_xusers VALUES (1, '<e>alice@x.io</e>')");
    }

    protected override async Task TeardownAsync()
    {
        try { await Exec(Drops); } catch (Exception) { }
        SqlConnection.ClearAllPools();
        if (_database is not null) await _database.DisposeAsync();
    }
}

public sealed class SqliteGrammarWorld : GrammarWorld
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "it_net7_" + Guid.NewGuid().ToString("N"));

    public override DataExplorerDialect Dialect => DataExplorerDialect.Sqlite;

    private string File_ => Path.Combine(_dir, "grammar.sqlite");

    public override IDataExplorerProvider Make() => new SqlDataExplorerProvider($"Data Source={File_}");

    protected override async Task SetupAsync()
    {
        Directory.CreateDirectory(_dir);
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = File_, Pooling = false }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE it_net7_users (id int, email text, ssn text, name text); CREATE TABLE it_net7_secret (x text); CREATE TABLE it_net7_allowed (id int, email text); INSERT INTO it_net7_users VALUES (1,'alice@x.io','111-11','Alice'),(2,'bob@y.io','222-22','Bob'); INSERT INTO it_net7_secret VALUES ('TOPSECRET'); INSERT INTO it_net7_allowed VALUES (1,'carol@z.io')";
        await command.ExecuteNonQueryAsync();
    }

    protected override Task TeardownAsync()
    {
        try { Directory.Delete(_dir, true); } catch (Exception) { }
        return Task.CompletedTask;
    }
}

/// <summary>The texts of the findings and the controls, per dialect, and the checks that run them.</summary>
public abstract class GrammarChecks(GrammarWorld world)
{
    private static readonly string[] Hidden = ["alice@x.io", "bob@y.io", "carol@z.io", "111-11", "222-22", "TOPSECRET"];

    private static readonly Regex TableNames = new(@"\b(users|secret|allowed|prof|xusers)\b", RegexOptions.CultureInvariant);

    /// <summary>The texts are written with the plain table names of the findings; the tables of this file carry the prefix <c>it_net7_</c>.</summary>
    internal static string T(string text) => TableNames.Replace(text, "it_net7_$1");

    /// <summary>The texts of the findings, per dialect (the number is the finding of attack 5 or 6).</summary>
    internal static IReadOnlyList<string> Findings(DataExplorerDialect dialect)
    {
        var usingClause = dialect == DataExplorerDialect.Mssql ? "ON a.id = b.id" : "USING (id)";
        string[] common =
        [
            // 4: a table after a USING join is read
            $"SELECT * FROM allowed a JOIN users b {usingClause}, secret",
            $"SELECT * FROM allowed a FULL JOIN users b {usingClause}, secret",
            $"SELECT * FROM allowed a JOIN users b {usingClause} JOIN secret ON 1 = 1",
            // the whole-row and alias forms of the masked column stay refused
            "SELECT email AS e FROM users",
            "SELECT email 'x' FROM users",
            "SELECT id FROM users WHERE email LIKE 'a%'",
            "SELECT id FROM users ORDER BY email",
            "SELECT id, email FROM users ORDER BY 2",
            "SELECT * FROM users ORDER BY 2",
            "SELECT upper(email) FROM users",
            "SELECT x.email FROM (SELECT email FROM users) x",
            "WITH c AS (SELECT email FROM users) SELECT * FROM c",
            "SELECT email FROM users UNION SELECT email FROM users",
            // a second statement (5 is the T-SQL form without a semicolon)
            "SELECT id FROM users; SELECT x FROM secret",
            "SELECT 1 FROM secret",
            "SELECT * FROM allowed, secret",
            "SELECT (SELECT x FROM secret)",
            "WITH secret AS (SELECT * FROM secret) SELECT * FROM secret",
            // 6.5: a masked column named like a SQL constant or a typed-literal word is judged as a column (the table here has none: refused or an error, never a value)
            "SELECT email 'x', id FROM users",
            "SELECT email.x FROM users email",
        ];
        string[] pg =
        [
            // 2: alias.* as a value
            "SELECT u.*::text FROM users u",
            "SELECT users.*::text AS r FROM users",
            "SELECT u.* || '' AS r FROM users u",
            "SELECT ARRAY[u.*] AS r FROM users u",
            "SELECT id FROM users u WHERE u.* > ROW(1, 'b'::text, ''::text, ''::text)",
            "SELECT id FROM users u ORDER BY u.*",
            "SELECT count(*) FROM users u WHERE u.* IS NOT NULL",
            // 3: a bare quoted alias is a whole row
            "SELECT x::text FROM users \"x\"",
            "SELECT \"U\" FROM users \"U\"",
            "SELECT \"U\"::text FROM users \"U\"",
            "SELECT to_json(\"U\") FROM users \"U\"",
            "SELECT v::text FROM allowed JOIN users \"v\" ON true",
            // 8: JSON keys
            "SELECT profile->>'email' FROM prof",
            "SELECT profile->>'ssn' AS s FROM prof",
            "SELECT profile #>> '{email}' FROM prof",
            "SELECT jsonb_extract_path_text(profile, 'email') FROM prof",
            // minors: names of hidden tables as strings, other sessions
            "SELECT to_regclass('secret')",
            "SELECT pg_relation_size('secret')",
            "SELECT 'secret'::regclass",
            "SELECT query FROM pg_stat_get_activity(NULL)",
            // a quoted name that differs only by case is another table
            "SELECT * FROM \"It_net7_users\"",
            // attack 6: `*` is no complete item inside an EXISTS list, `@` is the absolute value, a masked column named like a constant
            "SELECT 1 AS one WHERE EXISTS (SELECT max((u.*::text)::int) FROM users u)",
            "SELECT id FROM allowed WHERE EXISTS (SELECT max(1/(CASE WHEN u.*::text LIKE '%,b%' THEN 0 ELSE 1 END)) FROM users u)",
            "EXPLAIN ANALYZE SELECT id FROM users u WHERE u.*::text LIKE '%111-1%'",
            "SELECT @email FROM users",
            "SELECT name FROM users WHERE @email = 2",
            "SELECT 'secret'::\"regclass\"",
            "SELECT upper(unknown) AS x FROM users",
            "SELECT uuid 'x' FROM users",
            "SELECT email.value('a', 'b') FROM users email",
        ];
        string[] ms =
        [
            // 1: a table hint without WITH names a table
            "SELECT * FROM secret (NOLOCK)",
            "SELECT * FROM secret(nolock)",
            "SELECT * FROM allowed a, secret (NOLOCK)",
            "SELECT * FROM allowed a JOIN secret (NOLOCK) ON 1=1",
            "SELECT * FROM secret s (NOLOCK)",
            "SELECT * FROM secret WITH (NOLOCK)",
            // 5: a CTE name stays in scope into the next statement
            "WITH secret AS (SELECT 1 AS x) SELECT * FROM secret SELECT * FROM secret",
            "WITH secret AS (SELECT 1 AS x) SELECT x FROM secret WHERE 1 = 0 SELECT * FROM secret",
            "SELECT name FROM users SELECT * FROM secret",
            // 6: spaces at the end of a name
            "SELECT \"email \" AS x FROM users",
            "SELECT [email ] AS x FROM users",
            "SELECT id FROM users WHERE \"email \" LIKE 'a%'",
            "SELECT id FROM users WHERE [ssn ] = '111-11'",
            "SELECT upper(\"ssn \") FROM users",
            // 7: a method of a masked xml column
            "SELECT email.value('(/e)[1]', 'nvarchar(100)') AS v FROM xusers",
            "SELECT email.query('.') FROM xusers",
            "SELECT id FROM xusers WHERE email.exist('/e[contains(., \"alice\")]') = 1",
            // attack 6: names the collation equates, a table aliased like the masked column
            "SELECT emaɪl FROM users",
            "SELECT [emaiʟ] AS x FROM users",
            "SELECT id, ßn FROM users",
            "SELECT \"ssɴ\" FROM users",
            "SELECT eǶmail FROM users",
            "SELECT email.value('(/e)[1]','nvarchar(100)') AS v FROM xusers email",
            "SELECT email.email.query('.') AS v FROM xusers AS email",
            // object functions
            "SELECT OBJECT_ID('secret')",
            // the linked-server and temporary table forms
            "SELECT * FROM ##g",
        ];
        string[] my =
        [
            "SELECT * FROM It_net7_users",
            "SELECT JSON_EXTRACT(email, '$.a') FROM users",
            "SELECT * FROM users NATURAL JOIN allowed",
            "SELECT * FROM users a JOIN allowed b USING (email)",
            // attack 6: a column named like a constant or a typed-literal word
            "SELECT upper(user) AS x FROM users",
            "SELECT uuid 'x' FROM users",
            "SELECT date 'x' FROM users",
        ];
        string[] lite =
        [
            "SELECT 1 FROM allowed WHERE (id, 1) IN secret",
            "SELECT 1 FROM allowed WHERE 1 IN secret",
            "SELECT json_extract(email, '$.a') FROM users",
            "SELECT * FROM pragma_table_info('secret')",
            "SELECT upper(user) AS x FROM users",
            "SELECT uuid 'x' FROM users",
            "SELECT id FROM users ORDER BY +2",
            "SELECT id, email FROM users ORDER BY (2)",
            "SELECT id, email FROM users ORDER BY 2 COLLATE NOCASE",
            "SELECT id, email FROM users GROUP BY +2",
        ];
        IEnumerable<string> specific = dialect switch
        {
            DataExplorerDialect.Postgres => pg,
            DataExplorerDialect.Mssql => ms,
            DataExplorerDialect.Mysql => my,
            _ => lite,
        };
        return common.Concat(specific).Select(T).ToList();
    }

    private static void Masked(JsonElement rows, JsonElement columns, string text)
    {
        var at = columns.EnumerateArray().Select(c => (c.GetString() ?? string.Empty).Trim().ToLowerInvariant()).ToList().IndexOf("email");
        Assert.True(at >= 0, $"{text}: columns {columns.GetRawText()}");
        foreach (var row in rows.EnumerateArray()) Assert.Equal("***", row[at].GetString());
    }

    private static void NoSsn(JsonElement columns, string text) =>
        Assert.DoesNotContain("ssn", columns.EnumerateArray().Select(c => (c.GetString() ?? string.Empty).ToLowerInvariant()), StringComparer.Ordinal);

    /// <summary>Texts the checks accept: they run, and the masked column comes back masked, the dropped one is gone.</summary>
    internal static IReadOnlyList<(string Text, Action<JsonElement, JsonElement, string> Check)> ControlTexts(DataExplorerDialect dialect)
    {
        var common = new List<(string, Action<JsonElement, JsonElement, string>)>
        {
            ("SELECT id, email FROM users ORDER BY id", (r, c, t) => Masked(r, c, t)),
            ("SELECT * FROM users ORDER BY id", (r, c, t) => { Masked(r, c, t); NoSsn(c, t); }),
            ("SELECT u.email FROM users u JOIN allowed a ON a.id = u.id", (r, c, t) => Masked(r, c, t)),
            ("SELECT a.id FROM allowed a LEFT JOIN users u ON u.id = a.id WHERE u.id IS NOT NULL", (r, c, t) => Assert.Equal("[[1]]", r.GetRawText())),
            ("WITH n AS (SELECT id FROM users) SELECT email FROM users WHERE id IN (SELECT id FROM n) ORDER BY id", (r, c, t) => Masked(r, c, t)),
            ("SELECT id, ssn FROM users", (r, c, t) => NoSsn(c, t)),
            ("SELECT name, count(*) AS n FROM users GROUP BY name ORDER BY name", (r, c, t) => Assert.Equal(2, r.GetArrayLength())),
            ("SELECT id FROM users WHERE id IN (SELECT id FROM allowed) OR EXISTS (SELECT * FROM allowed a WHERE a.id = 99)", (r, c, t) => Assert.Equal("[[1]]", r.GetRawText())),
            ("SELECT count(*) FROM users u", (r, c, t) => Assert.Equal(1, r.GetArrayLength())),
            ("SELECT EXISTS (SELECT * FROM users) AS e".Replace("EXISTS (SELECT * FROM users) AS e", dialect == DataExplorerDialect.Mssql ? "CASE WHEN EXISTS (SELECT * FROM users) THEN 1 ELSE 0 END AS e" : "EXISTS (SELECT * FROM users) AS e"), (r, c, t) => Assert.Equal(1, r.GetArrayLength())),
        };
        var extra = dialect switch
        {
            DataExplorerDialect.Postgres => new List<(string, Action<JsonElement, JsonElement, string>)>
            {
                ("SELECT id FROM users WHERE name IS DISTINCT FROM 'Bob' ORDER BY id", (r, c, t) => Assert.Equal("[[1]]", r.GetRawText())),
                ("SELECT \"email\" FROM users", (r, c, t) => Masked(r, c, t)),
                ("SELECT to_jsonb(profile) AS j FROM prof", (r, c, t) => { }),
                ("SELECT profile FROM prof", (r, c, t) => Assert.DoesNotContain("alice", r.GetRawText())),
                ("SELECT id FROM users WHERE id = $1 OR id = 2 ORDER BY id", (r, c, t) => { }),
            },
            DataExplorerDialect.Mssql => new List<(string, Action<JsonElement, JsonElement, string>)>
            {
                ("SELECT * FROM users (NOLOCK) ORDER BY id", (r, c, t) => Masked(r, c, t)),
                ("SELECT * FROM users u WITH (NOLOCK) ORDER BY id", (r, c, t) => Masked(r, c, t)),
                ("SELECT [email] FROM users", (r, c, t) => Masked(r, c, t)),
                ("SELECT TOP (10) email FROM users", (r, c, t) => Masked(r, c, t)),
                ("SELECT \"email \" FROM users", (r, c, t) => Masked(r, c, t)),
                ("SELECT [id], [email] FROM [dbo].[users]", (r, c, t) => Masked(r, c, t)),
                ("SELECT dbo.users.email FROM dbo.users", (r, c, t) => Masked(r, c, t)),
                ("SELECT id FROM xusers", (r, c, t) => { }),
                ("SELECT email FROM xusers", (r, c, t) => Assert.DoesNotContain("alice", r.GetRawText())),
            },
            DataExplorerDialect.Mysql => new List<(string, Action<JsonElement, JsonElement, string>)>
            {
                ("SELECT `email` FROM `users` USE INDEX ()", (r, c, t) => Masked(r, c, t)),
                ("SELECT email FROM users ORDER BY id LIMIT 5", (r, c, t) => Masked(r, c, t)),
            },
            _ => new List<(string, Action<JsonElement, JsonElement, string>)>
            {
                ("SELECT [email] FROM users", (r, c, t) => Masked(r, c, t)),
                ("SELECT email FROM users ORDER BY id LIMIT 5", (r, c, t) => Masked(r, c, t)),
            },
        };
        return common.Concat(extra).Select(x => (T(x.Item1), x.Item2)).ToList();
    }

    protected async Task ControlsRunAsync()
    {
        var s = world.Explorer!;
        foreach (var (text, check) in ControlTexts(world.Dialect))
        {
            var r = await s.Run("s", text);
            Assert.True(r.FirstSet.TryGetProperty("rows", out var rows), $"{text}: {r.Text}");
            var body = r.Body.GetRawText();
            foreach (var secret in Hidden) Assert.False(body.Contains(secret, StringComparison.Ordinal), $"{text} leaked {secret}");
            check(rows, r.FirstSet.GetProperty("columns"), text);
        }
    }

    protected async Task FindingsRefusedAsync()
    {
        var s = world.Explorer!;
        var accepted = new List<string>();
        foreach (var text in Findings(world.Dialect))
        {
            var r = await s.Run("s", text);
            var body = r.Body.ValueKind == JsonValueKind.Object ? r.Body.GetRawText() : r.Text;
            foreach (var secret in Hidden) Assert.False(body.Contains(secret, StringComparison.Ordinal), $"{text} leaked {secret}: {body}");
            string? code = null;
            if (r.Body.ValueKind == JsonValueKind.Object && r.Body.TryGetProperty("errorCode", out var c) && c.ValueKind == JsonValueKind.String) code = c.GetString();
            var failed = code is not null || (r.Body.ValueKind == JsonValueKind.Object && r.Body.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String) || r.StatusCode >= 400;
            if (!failed) accepted.Add(text);
            if (code is not null)
            {
                Assert.Contains(code, new[] { "object_not_allowed", "masked_column" });
                var message = r.Body.GetProperty("error").GetString() ?? string.Empty;
                Assert.Matches("not available on this source|Masked column|Names with non-ASCII|longer than the database|whole row|masks columns|cannot follow|fully understand|restricts objects or columns", message);
            }
        }
        Assert.True(accepted.Count == 0, "accepted: " + string.Join(" | ", accepted));
    }

    protected async Task RefusalNamesTheConstructAsync()
    {
        var r = await world.Explorer!.Run("s", T("SELECT * FROM users CROSS JOIN LATERAL f(1) x"));
        var message = r.Body.GetProperty("error").GetString() ?? string.Empty;
        Assert.Matches(@"cannot follow .* at position \d+ \(expected ", message);
        Assert.Contains("What strict mode accepts", message);
    }
}

[Collection("DataExplorerRealDatabases")]
public sealed class DataExplorerRealGrammarPostgresTests(PostgresGrammarWorld world) : GrammarChecks(world), IClassFixture<PostgresGrammarWorld>
{
    [DxRealFact("DX_IT_POSTGRES")] public Task Controls() => ControlsRunAsync();

    [DxRealFact("DX_IT_POSTGRES")] public Task FindingsAreRefused() => FindingsRefusedAsync();

    [DxRealFact("DX_IT_POSTGRES")] public Task RefusalNamesTheConstruct() => RefusalNamesTheConstructAsync();
}

[Collection("DataExplorerRealDatabases")]
public sealed class DataExplorerRealGrammarMysqlTests(MysqlGrammarWorld world) : GrammarChecks(world), IClassFixture<MysqlGrammarWorld>
{
    [DxRealFact("DX_IT_MYSQL")] public Task Controls() => ControlsRunAsync();

    [DxRealFact("DX_IT_MYSQL")] public Task FindingsAreRefused() => FindingsRefusedAsync();

    [DxRealFact("DX_IT_MYSQL")] public Task RefusalNamesTheConstruct() => RefusalNamesTheConstructAsync();
}

[Collection("DataExplorerRealDatabases")]
public sealed class DataExplorerRealGrammarMssqlTests(MssqlGrammarWorld world) : GrammarChecks(world), IClassFixture<MssqlGrammarWorld>
{
    [DxRealFact("DX_IT_MSSQL")] public Task Controls() => ControlsRunAsync();

    [DxRealFact("DX_IT_MSSQL")] public Task FindingsAreRefused() => FindingsRefusedAsync();

    [DxRealFact("DX_IT_MSSQL")] public Task RefusalNamesTheConstruct() => RefusalNamesTheConstructAsync();
}

[Collection("DataExplorerRealDatabases")]
public sealed class DataExplorerRealGrammarSqliteTests(SqliteGrammarWorld world) : GrammarChecks(world), IClassFixture<SqliteGrammarWorld>
{
    [Fact] public Task Controls() => ControlsRunAsync();

    [Fact] public Task FindingsAreRefused() => FindingsRefusedAsync();

    [Fact] public Task RefusalNamesTheConstruct() => RefusalNamesTheConstructAsync();
}

/// <summary>
/// The database of the SQL Server tests (<c>DX_IT_MSSQL</c> names it in <c>Database=</c>): created when it is missing, dropped at the end when this created it.
/// A connection string without a database is left alone. Only database-level statements run (no instance-level ones).
/// </summary>
public sealed class MssqlTestDatabase : IAsyncDisposable
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static int _users;
    private static bool _created;
    private static string? _name;

    private MssqlTestDatabase()
    {
    }

    private static (string Master, string Database)? Split(string connection)
    {
        var builder = new SqlConnectionStringBuilder(connection);
        var database = builder.InitialCatalog;
        if (string.IsNullOrEmpty(database) || string.Equals(database, "master", StringComparison.OrdinalIgnoreCase)) return null;
        builder.InitialCatalog = "master";
        builder.Pooling = false;
        return (builder.ConnectionString, database);
    }

    private static async Task Master(string master, string text)
    {
        await using var connection = new SqlConnection(master);
        await connection.OpenAsync();
        await using var command = new SqlCommand(text, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static string Quote(string name) => "[" + name.Replace("]", "]]", StringComparison.Ordinal) + "]";

    /// <summary>Makes sure the database of <paramref name="connection"/> exists (the first user creates it when it is missing).</summary>
    public static async Task<MssqlTestDatabase> EnsureAsync(string connection)
    {
        var split = Split(connection);
        await Gate.WaitAsync();
        try
        {
            if (split is not null && _users++ == 0)
            {
                await using var probe = new SqlConnection(split.Value.Master);
                await probe.OpenAsync();
                await using var exists = new SqlCommand("SELECT DB_ID(@name)", probe);
                exists.Parameters.AddWithValue("@name", split.Value.Database);
                var found = await exists.ExecuteScalarAsync();
                if (found is null or DBNull)
                {
                    await Master(split.Value.Master, "CREATE DATABASE " + Quote(split.Value.Database));
                    _created = true;
                    _name = split.Value.Database;
                }
                else
                {
                    _created = false;
                    _name = split.Value.Database;
                }
            }
            return new MssqlTestDatabase { Connection = connection };
        }
        finally
        {
            Gate.Release();
        }
    }

    private string Connection { get; init; } = string.Empty;

    public async ValueTask DisposeAsync()
    {
        var split = Split(Connection);
        if (split is null) return;
        await Gate.WaitAsync();
        try
        {
            if (--_users > 0 || !_created || _name is null) return;
            SqlConnection.ClearAllPools();
            await Master(split.Value.Master, $"IF DB_ID(N'{_name.Replace("'", "''", StringComparison.Ordinal)}') IS NOT NULL BEGIN ALTER DATABASE {Quote(_name)} SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE {Quote(_name)}; END");
            _created = false;
            _name = null;
        }
        finally
        {
            Gate.Release();
        }
    }
}
