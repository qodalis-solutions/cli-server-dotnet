using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Plugin.Users.EfCore;
using Qodalis.Server.Plugin.Users.Models;

namespace Qodalis.Server.Tests.Upgrade;

/// <summary>The grants a 3.0.0 server stored (API token scopes): the removed permission <c>dashboard:install</c> becomes <c>console:install</c>, once.</summary>
public sealed class UpgradePermissionsTests : IDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");

    public UpgradePermissionsTests() => _connection.Open();

    public void Dispose() => _connection.Dispose();

    private EfCoreApiTokenStore Store()
    {
        var options = new DbContextOptionsBuilder<ApiTokenStorageDbContext>().UseSqlite(_connection).Options;
        return new EfCoreApiTokenStore(new SqliteContextFactory<ApiTokenStorageDbContext>(options, o => new ApiTokenStorageDbContext(o)));
    }

    [Fact]
    public void ThePermissionOf30_FollowsItsNewName_OthersStay()
    {
        Assert.Equal("console:install", QdPreviousNames.Permission("dashboard:install"));
        Assert.Equal("console:*", QdPreviousNames.Permission("Dashboard:*"));
        Assert.Equal("jobs:read", QdPreviousNames.Permission("jobs:read"));
        Assert.Equal("dashboards:x", QdPreviousNames.Permission("dashboards:x"));
    }

    private async Task Sql(string sql, params (string, object?)[] args)
    {
        await using var command = _connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in args) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        await command.ExecuteNonQueryAsync();
    }

    private async Task Insert(string id, string? scope) =>
        await Sql("INSERT INTO {T} (Id, UserId, Name, TokenHash, CreatedAt, Permissions) VALUES ($i, 'u', $i, $i, 1, $p)".Replace("{T}", await Table()), ("$i", id), ("$p", scope));

    private async Task<string> Table()
    {
        await using var command = _connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name LIKE '%ApiTokens'";
        return (string)(await command.ExecuteScalarAsync())!;
    }

    [Fact]
    public async Task TheTokensOf30_AreDeletedWithTheRenameOfTheirTable_OnlyThen()
    {
        // A 3.0.0 database: the table under its old name, with tokens of that release (every row there is from 3.0)
        await Store().GetTokensAsync();
        await Sql("ALTER TABLE QdApiTokens RENAME TO QcliApiTokens");
        await Insert("a", """["admin:access","dashboard:install"]""");
        await Insert("b", null);

        var store = Store();
        Assert.Empty(await store.GetTokensAsync());
        Assert.Equal("QdApiTokens", await Table());

        // A token created now survives every later start
        await store.CreateTokenAsync(new ApiToken { Id = "n", UserId = "u", Name = "n", TokenHash = "h", CreatedAt = 2, Permissions = ["console:install"] });
        Assert.Equal(["n"], (await Store().GetTokensAsync()).Select(t => t.Id));
        Assert.Equal(["n"], (await Store().GetTokensAsync()).Select(t => t.Id));
    }
}
