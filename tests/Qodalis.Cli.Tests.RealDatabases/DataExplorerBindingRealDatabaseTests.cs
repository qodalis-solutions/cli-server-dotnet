using System.Text.Json;
using Microsoft.Data.SqlClient;
using MySqlConnector;
using Npgsql;
using Qodalis.Cli.Abstractions.DataExplorer;
using Qodalis.Cli.Plugin.DataExplorer.Mssql;
using Qodalis.Cli.Plugin.DataExplorer.Mysql;
using Qodalis.Cli.Plugin.DataExplorer.Postgres;

namespace Qodalis.Cli.Tests.RealDatabases;

/// <summary>
/// The named <c>@parameter</c> binding of the PostgreSQL, MySQL and SQL Server sources against real servers
/// (<c>QCLI_TEST_PG</c>, <c>QCLI_TEST_MYSQL</c>, <c>QCLI_TEST_MSSQL</c>): lists, dates sent as text, nulls, repeated names, a missing
/// name and an injection attempt that stays a value. Each run uses its own table.
/// </summary>
public class DataExplorerBindingRealDatabaseTests
{
    private static string Connection(string variable) => Environment.GetEnvironmentVariable(variable)!;

    private static object J(string json) => JsonSerializer.Deserialize<JsonElement>(json);

    private static async Task<DataExplorerResult> RunAsync(IDataExplorerProvider provider, string query, Dictionary<string, object>? parameters = null, bool readOnly = true) =>
        await provider.ExecuteAsync(new DataExplorerExecutionContext
        {
            Query = query,
            Parameters = parameters ?? [],
            Options = new DataExplorerProviderOptions { Name = "db", Description = "", ReadOnly = readOnly },
        });

    private static List<string> Ids(DataExplorerResult result) => result.Rows!.Select(r => Convert.ToString(((object[])r)[0])!).ToList();

    private static async Task BindingAsync(IDataExplorerProvider provider, string table, string dateType, Func<Task> dropTable)
    {
        try
        {
            Assert.True((await RunAsync(provider, $"CREATE TABLE {table} (id INT PRIMARY KEY, region VARCHAR(20), amount DECIMAL(10,2), sold_at {dateType}, note VARCHAR(40) NULL)", readOnly: false)).Success);
            Assert.True((await RunAsync(provider, $@"INSERT INTO {table} (id, region, amount, sold_at, note) VALUES
                (1, 'north', 10, '2026-12-01 10:00:00', NULL), (2, 'north', 20, '2026-12-02 10:00:00', 'a'), (3, 'south', 30, '2026-12-03 10:00:00', 'b'),
                (4, 'east', 40, '2026-12-04 10:00:00', 'c'), (5, 'west', 50, '2026-12-05 10:00:00', 'd')", readOnly: false)).Success);

            // a list, a date as text, a repeated name
            var list = await RunAsync(provider,
                $"SELECT id FROM {table} WHERE region IN (@regions) AND sold_at >= @from AND (amount >= @min OR amount >= @min) ORDER BY id",
                new() { ["regions"] = J("[\"north\",\"south\"]"), ["from"] = "2026-12-02", ["min"] = J("20") });
            Assert.True(list.Success, list.Error);
            Assert.Equal(["2", "3"], Ids(list));

            // an empty list matches nothing; a number from JSON; a null
            var empty = await RunAsync(provider, $"SELECT id FROM {table} WHERE region IN (@regions)", new() { ["regions"] = J("[]") });
            Assert.True(empty.Success, empty.Error);
            Assert.Empty(empty.Rows!);
            var byNumber = await RunAsync(provider, $"SELECT id FROM {table} WHERE id = @id", new() { ["id"] = J("3") });
            Assert.Equal(["3"], Ids(byNumber));
            var nulls = await RunAsync(provider, $"SELECT id FROM {table} WHERE note IS NULL AND COALESCE(@nothing, 'x') = 'x'", new() { ["nothing"] = null! });
            Assert.True(nulls.Success, nulls.Error);
            Assert.Equal(["1"], Ids(nulls));

            // a missing name is an error with the code (the executor turns it into a result), before the database is asked
            var missing = await Assert.ThrowsAsync<MissingParameterException>(() =>
                RunAsync(provider, $"SELECT id FROM {table} WHERE region = @region AND id > @min", new() { ["region"] = "north" }));
            Assert.Equal("missing_parameter", missing.Code);
            Assert.Equal("Missing parameter: @min", missing.Message);

            // an injection attempt stays a value
            var injected = await RunAsync(provider, $"SELECT id FROM {table} WHERE region = @region", new() { ["region"] = "north' OR '1'='1" });
            Assert.True(injected.Success, injected.Error);
            Assert.Empty(injected.Rows!);
            Assert.Equal(["5"], Ids(await RunAsync(provider, $"SELECT COUNT(*) FROM {table}")));

            // names inside strings and comments are not parameters
            var literal = await RunAsync(provider, $"SELECT id FROM {table} WHERE note <> '@nope' /* @ignored */ AND id = @id -- @gone", new() { ["id"] = J("2") });
            Assert.True(literal.Success, literal.Error);
            Assert.Equal(["2"], Ids(literal));
        }
        finally
        {
            await dropTable();
        }
    }

    [RealDbFact("QCLI_TEST_PG")]
    public async Task Binding_OnPostgres()
    {
        var table = "t" + Guid.NewGuid().ToString("N")[..8];
        var connection = Connection("QCLI_TEST_PG");
        await BindingAsync(new PostgresDataExplorerProvider(connection), table, "TIMESTAMPTZ", async () =>
        {
            await using var c = new NpgsqlConnection(connection);
            await c.OpenAsync();
            await using var cmd = new NpgsqlCommand($"DROP TABLE IF EXISTS {table}", c);
            await cmd.ExecuteNonQueryAsync();
        });
    }

    [RealDbFact("QCLI_TEST_MYSQL")]
    public async Task Binding_OnMySql()
    {
        var table = "t" + Guid.NewGuid().ToString("N")[..8];
        var connection = Connection("QCLI_TEST_MYSQL");
        await BindingAsync(new MysqlDataExplorerProvider(connection), table, "DATETIME", async () =>
        {
            await using var c = new MySqlConnection(connection);
            await c.OpenAsync();
            await using var cmd = new MySqlCommand($"DROP TABLE IF EXISTS {table}", c);
            await cmd.ExecuteNonQueryAsync();
        });
    }

    [RealDbFact("QCLI_TEST_MSSQL")]
    public async Task Binding_OnSqlServer()
    {
        var table = "t" + Guid.NewGuid().ToString("N")[..8];
        var connection = Connection("QCLI_TEST_MSSQL");
        await BindingAsync(new MssqlDataExplorerProvider(connection), table, "DATETIME2", async () =>
        {
            await using var c = new SqlConnection(connection);
            await c.OpenAsync();
            await using var cmd = new SqlCommand($"DROP TABLE IF EXISTS {table}", c);
            await cmd.ExecuteNonQueryAsync();
        });
    }
}
