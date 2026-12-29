using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Plugin.Databases;

namespace Qodalis.Server.Tests;

/// <summary>The rules of contract section 22.3 that need no shared vector.</summary>
public sealed class FlowsRules223Tests
{
    private static async Task<QdSqlSession> OpenAsync()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        return new QdSqlSession(connection, QdSqlDialects.Sqlite, new ServiceCollection().BuildServiceProvider(), default);
    }

    [Fact]
    public async Task QuerySingleStatement_OnAConnectionWithoutBatches_RunsAsACommand_WithParameters_AndTheRowsAreTheSame()
    {
        var session = await OpenAsync();
        using var _ = session.Connection;
        // Microsoft.Data.Sqlite has no batches: the fallback is the plain command (the batch path is for Npgsql, which no test here has)
        Assert.False(session.Connection.CanCreateBatch);
        var rows = await session.QuerySingleStatementAsync("SELECT ? AS a, ? AS b", 7L, "x");
        Assert.Equal([(7L, "x")], rows.Select(r => ((long)r["a"]!, (string)r["b"]!)));
        Assert.Equal(await session.QueryAsync("SELECT 1 AS n"), await session.QuerySingleStatementAsync("SELECT 1 AS n"), new RowsComparer());
    }

    [Theory]
    [InlineData("SELECT $$'$$; COMMIT; DROP TABLE users; --'")]
    [InlineData("SELECT E'\\''; COMMIT; DELETE FROM users; --'")]
    [InlineData("SELECT 1; DELETE FROM users")]
    public void ThePostgresGuard_RefusesTheDollarQuoteAndEscapeStringBypassesOfTheReview_BeforeAnythingIsSent(string sql)
    {
        Assert.Contains("only one statement", DatabasesFlowSteps.NotReadOnly(sql, QdSqlDialects.Postgres));
    }

    private sealed class RowsComparer : IEqualityComparer<List<Dictionary<string, object?>>>
    {
        public bool Equals(List<Dictionary<string, object?>>? x, List<Dictionary<string, object?>>? y) =>
            x!.Count == y!.Count && x.Zip(y).All(p => p.First.Count == p.Second.Count && p.First.All(kv => Equals(kv.Value, p.Second[kv.Key])));

        public int GetHashCode(List<Dictionary<string, object?>> obj) => obj.Count;
    }
}
