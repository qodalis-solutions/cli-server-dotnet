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

    [Fact]
    public async Task ATokenScopeStoredBy30_IsRewritten_AtTheFirstStart_AndLeftAloneAfter()
    {
        await Store().GetTokensAsync();
        // Rows as 3.0.0 wrote them
        foreach (var (id, scope) in new[] { ("a", """["admin:access","dashboard:install"]"""), ("b", """["dashboard:*","console:install"]"""), ("c", """["jobs:read"]"""), ("d", null) })
        {
            await using var command = _connection.CreateCommand();
            command.CommandText = "INSERT INTO QdApiTokens (Id, UserId, Name, TokenHash, CreatedAt, Permissions) VALUES ($i, 'u', $i, $i, 1, $p)";
            command.Parameters.AddWithValue("$i", id);
            command.Parameters.AddWithValue("$p", (object?)scope ?? DBNull.Value);
            await command.ExecuteNonQueryAsync();
        }

        var store = Store();
        var tokens = (await store.GetTokensAsync()).ToDictionary(t => t.Id);
        Assert.Equal(["admin:access", "console:install"], tokens["a"].Permissions);
        Assert.Equal(["console:*", "console:install"], tokens["b"].Permissions);
        Assert.Equal(["jobs:read"], tokens["c"].Permissions);
        Assert.Null(tokens["d"].Permissions);
        // Another start: nothing changes
        Assert.Equal(["admin:access", "console:install"], (await Store().GetTokenAsync("a"))!.Permissions);
    }
}
