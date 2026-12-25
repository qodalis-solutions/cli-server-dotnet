using Npgsql;
using Xunit;

namespace Qodalis.Cli.Tests;

/// <summary>
/// The PostgreSQL mode of the tests: <c>QCLI_TEST_POSTGRES</c> is a connection string (an Npgsql one, or a <c>postgres://user:password@host:port/db</c> URL as the Node and Python suites
/// take); without it the tests that need a server are skipped. Each test class makes its own database and drops it.
/// </summary>
public static class PostgresTestSupport
{
    public static string? Configured
    {
        get
        {
            var value = Environment.GetEnvironmentVariable("QCLI_TEST_POSTGRES");
            if (string.IsNullOrWhiteSpace(value)) return null;
            if (!value.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase) && !value.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase)) return value;
            var uri = new Uri(value);
            var user = uri.UserInfo.Split(':', 2);
            return new NpgsqlConnectionStringBuilder
            {
                Host = uri.Host, Port = uri.Port > 0 ? uri.Port : 5432, Username = Uri.UnescapeDataString(user[0]), Password = user.Length > 1 ? Uri.UnescapeDataString(user[1]) : null,
                Database = uri.AbsolutePath.Trim('/'),
            }.ConnectionString;
        }
    }

    public static void RequireServer() => Skip.If(Configured == null, "QCLI_TEST_POSTGRES is not set");

    /// <summary>Creates a database and returns its connection string and a function that drops it.</summary>
    public static async Task<(string ConnectionString, Func<Task> Drop)> NewDatabaseAsync()
    {
        RequireServer();
        var admin = Configured!;
        var name = "qcli_" + Guid.NewGuid().ToString("N");
        await using (var connection = new NpgsqlConnection(admin))
        {
            await connection.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE \"{name}\"", connection);
            await create.ExecuteNonQueryAsync();
        }
        var own = new NpgsqlConnectionStringBuilder(admin) { Database = name }.ConnectionString;
        return (own, async () =>
        {
            NpgsqlConnection.ClearAllPools();
            await using var connection = new NpgsqlConnection(admin);
            await connection.OpenAsync();
            await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE)", connection);
            await drop.ExecuteNonQueryAsync();
        });
    }
}
