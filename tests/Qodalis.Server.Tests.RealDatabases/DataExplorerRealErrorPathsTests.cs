using System.Diagnostics;
using System.Text.Json;
using Npgsql;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Plugin.DataExplorer.Postgres;

namespace Qodalis.Server.Tests.RealDatabases;

/// <summary>
/// The error paths of the PostgreSQL provider on a real server (Follow-up 8, B; the port of Node's <c>data-explorer-real-error-paths.test.ts</c> for the engine
/// where the Node driver hung): a statement that fails must answer with the database's error at once on every path (execute, a script, explain, export, a write)
/// and the source must work afterwards. Npgsql sends <c>Sync</c> itself after the server's error, so it has no hang; this proves it. Runs when
/// <c>DX_IT_POSTGRES</c> is set; everything it creates is named <c>it_h_...</c> and is dropped.
/// </summary>
[Collection("DataExplorerRealDatabases")]
public sealed class DataExplorerRealErrorPathsPostgresTests : IAsyncLifetime
{
    private const string Var = "DX_IT_POSTGRES";
    private static readonly TimeSpan Fast = TimeSpan.FromSeconds(8);
    private RealExplorer? _s;
    private NpgsqlConnection? _admin;

    private static string Connection()
    {
        var (host, port, user, password, database) = RealExplorer.ParseUrl(Environment.GetEnvironmentVariable(Var)!);
        return new NpgsqlConnectionStringBuilder { Host = host, Port = port, Username = user, Password = password, Database = database }.ToString();
    }

    private async Task Sql(string text)
    {
        await using var command = new NpgsqlCommand(text, _admin);
        await command.ExecuteNonQueryAsync();
    }

    public async Task InitializeAsync()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(Var))) return;
        _admin = new NpgsqlConnection(Connection());
        await _admin.OpenAsync();
        await Sql("DROP TABLE IF EXISTS public.it_h_items");
        await Sql("CREATE TABLE public.it_h_items (id int PRIMARY KEY, label text)");
        await Sql("INSERT INTO public.it_h_items VALUES (1, 'a'), (2, 'b')");
        _s = await RealExplorer.StartWithAsync(DataExplorerLanguage.Sql, DataExplorerDialect.Postgres,
            (new PostgresDataExplorerProvider(Connection()), "ro", o => o.ReadOnly = true),
            (new PostgresDataExplorerProvider(Connection()), "rw", o => o.ReadOnly = false));
    }

    public async Task DisposeAsync()
    {
        if (_s != null) await _s.DisposeAsync();
        if (_admin != null)
        {
            try { await Sql("DROP TABLE IF EXISTS public.it_h_items"); } catch (Exception) { }
            await _admin.DisposeAsync();
        }
    }

    public static IEnumerable<object[]> Failing() =>
    [
        ["unknown column", "SELECT nosuch FROM it_h_items"],
        ["unknown table", "SELECT * FROM it_h_nosuch_table"],
        ["syntax error", "SELEC 1"],
        ["division by zero", "SELECT 1/0 AS x"],
        ["explain of an unknown column", "EXPLAIN SELECT nosuch FROM it_h_items"],
        ["explain analyze of a division by zero", "EXPLAIN ANALYZE SELECT 1/0 AS x"],
        ["show of an unknown setting", "SHOW it_h_nosuch_setting"],
    ];

    private async Task ItStillWorksAsync()
    {
        var ok = await _s!.Run("ro", "SELECT count(*) AS n FROM it_h_items");
        Assert.True(ok.Body.GetProperty("success").GetBoolean(), ok.Text);
    }

    [DxRealTheory(Var)]
    [MemberData(nameof(Failing))]
    public async Task ExecuteAnswersTheDatabaseErrorAtOnce(string label, string text)
    {
        var started = Stopwatch.StartNew();
        var res = await _s!.Run("ro", text);
        Assert.True(started.Elapsed < Fast, $"{label}: took {started.Elapsed}");
        Assert.False(res.Body.GetProperty("success").GetBoolean(), $"{label}: {res.Text}");
        Assert.False(string.IsNullOrEmpty(res.Body.GetProperty("error").GetString()), label);
        await ItStillWorksAsync();
    }

    [DxRealTheory(Var)]
    [MemberData(nameof(Failing))]
    public async Task AScriptAnswersTheDatabaseErrorAtOnce(string label, string text)
    {
        var started = Stopwatch.StartNew();
        var res = await _s!.Run("ro", $"SELECT 1; {text}");
        Assert.True(started.Elapsed < Fast, $"{label}: took {started.Elapsed}");
        Assert.False(res.Body.GetProperty("success").GetBoolean(), $"{label}: {res.Text}");
        await ItStillWorksAsync();
    }

    [DxRealTheory(Var)]
    [MemberData(nameof(Failing))]
    public async Task ExplainAnswersAtOnce(string label, string text)
    {
        var started = Stopwatch.StartNew();
        var res = await _s!.Post("/explain", new { source = "ro", query = text });
        Assert.True(started.Elapsed < Fast, $"{label}: took {started.Elapsed}");
        Assert.NotEqual(0, res.StatusCode);
        await ItStillWorksAsync();
    }

    [DxRealTheory(Var)]
    [MemberData(nameof(Failing))]
    public async Task ExportAnswersAtOnce(string label, string text)
    {
        var started = Stopwatch.StartNew();
        var res = await _s!.Download(new { source = "ro", query = text, format = "csv" });
        Assert.True(started.Elapsed < Fast, $"{label}: took {started.Elapsed}");
        Assert.NotEqual(0, res.StatusCode);
        await ItStillWorksAsync();
    }

    [DxRealTheory(Var)]
    [InlineData("INSERT INTO it_h_nosuch_table VALUES (1, 'x')")]
    [InlineData("UPDATE it_h_items SET nosuch = 1")]
    [InlineData("DELETE FROM it_h_nosuch_table")]
    [InlineData("INSERT INTO it_h_items VALUES ('not a number', 'x')")]
    public async Task AFailingWriteAnswersAtOnce(string text)
    {
        var started = Stopwatch.StartNew();
        var res = await _s!.Run("rw", text);
        Assert.True(started.Elapsed < Fast, $"took {started.Elapsed}");
        Assert.False(res.Body.GetProperty("success").GetBoolean(), res.Text);
        await ItStillWorksAsync();
    }
}
