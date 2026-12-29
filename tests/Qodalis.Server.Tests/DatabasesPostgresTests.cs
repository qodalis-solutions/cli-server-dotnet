using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Databases;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Security;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

/// <summary>
/// <c>databases.query</c> on a real PostgreSQL (contract section 22.3), run when <c>QD_TEST_POSTGRES</c> is set: the read-only path sends the statement as the only command of a batch, in a
/// read-only transaction, behind the per-dialect guard. The statements here are the multi-statement shapes of the review; the tables must be there afterwards.
/// </summary>
public sealed class DatabasesPostgresTests : IAsyncLifetime
{
    private static readonly QdPrincipal Root = FlowsService.SystemCaller;
    private Func<Task>? _drop;
    private string _connection = "";
    private UsersTestHost _host = null!;

    public async Task InitializeAsync()
    {
        (_connection, _drop) = await PostgresTestSupport.NewDatabaseAsync();
        await using (var seed = new NpgsqlConnection(_connection))
        {
            await seed.OpenAsync();
            await using var command = seed.CreateCommand();
            command.CommandText = "CREATE TABLE users (id int PRIMARY KEY, name text); INSERT INTO users VALUES (1,'ann'),(2,'bob'); CREATE TABLE orders (id serial PRIMARY KEY, customer text, total numeric); INSERT INTO orders (customer, total) VALUES ('ann', 10), ('bob', 25), ('ann', 40);";
            await command.ExecuteNonQueryAsync();
        }
        _host = await UsersTestHost.StartAsync(configureQd: qd => qd
            .AddDatabases(d => d.AddDatabase("main", db => db.UseConnection(_ => new NpgsqlConnection(_connection))))
            .AddFlows(f => f.WorkerIntervalMs = 20));
    }

    public async Task DisposeAsync()
    {
        if (_host != null) await _host.DisposeAsync();
        if (_drop != null) await _drop();
    }

    private async Task<long> CountAsync(string table)
    {
        await using var connection = new NpgsqlConnection(_connection);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"SELECT COUNT(*) FROM {table}", connection);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private async Task<FlowRunView> RunAsync(string name, string config, params string[] permissions)
    {
        var flows = _host.Host.Services.GetRequiredService<FlowsService>();
        var definition = JsonNode.Parse("""
            {"schema":1,"permissions":[@PERMS@],"nodes":[
              {"id":"trigger","type":"trigger.manual","config":{}},
              {"id":"step","type":"databases.query","config":@CONFIG@},
              {"id":"done","type":"control.end","config":{"output":"{{ steps.step.output }}"}},
              {"id":"failed","type":"control.end","config":{"output":{"error":"{{ steps.step.error.code }}","message":"{{ steps.step.error.message }}"}}}],
             "edges":[{"id":"e1","from":"trigger","to":"step","port":"out"},{"id":"e2","from":"step","to":"done","port":"out"},{"id":"e3","from":"step","to":"failed","port":"error"}]}
            """.Replace("@PERMS@", string.Join(",", permissions.Select(p => $"\"{p}\""))).Replace("@CONFIG@", config))!.AsObject();
        var made = await flows.CreateAsync(Root, new FlowCreateRequest { Name = JsonValue.Create(name), Definition = definition });
        await flows.PublishAsync(Root, made.Id);
        var id = await flows.StartRunAsync(name, null, new QdPrincipal("flow", "flow", [.. permissions, "flows:run"]));
        return await flows.WaitForRunAsync(Root, id, new FlowWaitOptions { Timeout = TimeSpan.FromSeconds(20), Poll = TimeSpan.FromMilliseconds(10) });
    }

    private static string Cfg(string sql, string? parameters = null) =>
        new JsonObject { ["connection"] = "main", ["sql"] = sql, ["parameters"] = parameters == null ? null : JsonNode.Parse(parameters) }.ToJsonString();

    [SkippableFact]
    public async Task AnOrdinaryRead_AndAReadWithParameters_Work()
    {
        var plain = await RunAsync("pg-plain", Cfg("SELECT COUNT(*) AS n FROM orders"), "databases:query");
        Assert.Equal(3L, (long)plain.Output!["rows"]![0]!["n"]!);
        var bound = await RunAsync("pg-bound", Cfg("SELECT customer, total FROM orders WHERE customer = @c ORDER BY id", """{"c":"ann"}"""), "databases:query");
        Assert.Equal(2, (int)bound.Output!["rowCount"]!);
        Assert.Equal("ann", (string)bound.Output["rows"]![0]!["customer"]!);
        // a keyword inside a dollar-quoted string is text
        var text = await RunAsync("pg-dollar", Cfg("SELECT $$a; DROP TABLE users$$ AS s"), "databases:query");
        Assert.Equal("a; DROP TABLE users", (string)text.Output!["rows"]![0]!["s"]!);
        Assert.Equal(2, await CountAsync("users"));
    }

    [SkippableTheory]
    [InlineData("SELECT $$'$$; COMMIT; DROP TABLE users; --'")]
    [InlineData("SELECT E'\\''; COMMIT; DROP TABLE users; --'")]
    [InlineData("SELECT 1; COMMIT; DROP TABLE users")]
    [InlineData("SELECT 1 /* a */ ; DROP TABLE users; /* b */")]
    [InlineData("SELECT a[1]; DROP TABLE users; SELECT b[2]")]
    public async Task AMultiStatementRead_FailsTheStep_AndTheTablesAreStillThere(string sql)
    {
        var run = await RunAsync("pg-hostile", Cfg(sql), "databases:query");
        Assert.Equal("config_error", (string?)run.Output?["error"]);
        Assert.Equal(2, await CountAsync("users"));
        Assert.Equal(3, await CountAsync("orders"));
    }

    [SkippableTheory]
    [InlineData("SELECT $$'$$; COMMIT; DROP TABLE users; --'")]
    [InlineData("SELECT 1; COMMIT; DROP TABLE users")]
    [InlineData("SELECT 1; DROP TABLE users")]
    [InlineData("DROP TABLE users")]
    [InlineData("DELETE FROM users")]
    public async Task WithTheGuardBypassed_TheServerAloneRefusesThem_OneStatementAndAReadOnlyTransaction(string sql)
    {
        var databases = _host.Host.Services.GetRequiredService<QdDatabases>().Database("main")!;
        await Assert.ThrowsAnyAsync<Exception>(() => databases.WithSessionAsync(s => DatabasesFlowSteps.RunReadOnlyAsync(s, sql, []), default));
        Assert.Equal(2, await CountAsync("users"));
        // and the connection of the next read is a clean one
        var rows = await databases.WithSessionAsync(s => DatabasesFlowSteps.RunReadOnlyAsync(s, "SELECT count(*) AS n FROM users", []), default);
        Assert.Equal(2L, Convert.ToInt64(rows[0]["n"]));
    }

    [SkippableFact]
    public async Task TheReadGoesAsABatchCommand_TheServerRefusesASecondStatementInIt()
    {
        var databases = _host.Host.Services.GetRequiredService<QdDatabases>().Database("main")!;
        await databases.WithSessionAsync(async s =>
        {
            Assert.True(s.Connection.CanCreateBatch);
            var failure = await Assert.ThrowsAsync<PostgresException>(() => s.QuerySingleStatementAsync("SELECT 1; SELECT 2"));
            Assert.Equal("42601", failure.SqlState);
            Assert.Contains("multiple commands", failure.Message);
            Assert.Equal(1L, Convert.ToInt64((await s.QuerySingleStatementAsync("SELECT 1 AS n;"))[0]["n"]));
            return 0;
        }, default);
    }
}
