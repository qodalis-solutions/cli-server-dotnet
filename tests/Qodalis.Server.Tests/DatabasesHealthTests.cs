using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Health;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Databases;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

/// <summary>Every database is in the health list as <c>databases:&lt;name&gt;</c> (contract 37): unknown until a session was opened, failing when opening one failed.</summary>
public sealed class DatabasesHealthTests : IAsyncLifetime
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"qd-databases-health-{Guid.NewGuid():N}.db");
    private UsersTestHost? _h;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_h != null) await _h.DisposeAsync();
        SqliteConnection.ClearAllPools();
        File.Delete(_file);
    }

    private async Task<UsersTestHost> StartAsync(string connectionString)
    {
        _h = await UsersTestHost.StartAsync(configureQd: qd => qd.AddDatabases(d => d
            .AddDatabase("main", db => db.UseConnection(_ => new SqliteConnection(connectionString)))));
        return _h;
    }

    private static QdServiceStatus? Entry(UsersTestHost h) => h.Host.Services.GetRequiredService<IQdServiceHealth>().GetAll().FirstOrDefault(s => s.Id == "databases:main");

    [Fact]
    public async Task EachDatabaseIsListed_AndOkRightAfterStart_WithoutAnyUse_BecauseThePluginProbesIt()
    {
        // The stores of other plugins open their own connections (Entity Framework), which the entry does not see: the plugin's own start-up probe is what makes it say ok
        var h = await StartAsync($"Data Source={_file}");
        var entry = Entry(h)!;
        Assert.Equal("Database: main", entry.Name);
        Assert.Equal("SQLite", entry.Description);
        await WaitForAsync(h, "ok");
        Assert.Equal("ok", Entry(h)!.State);
    }

    [Fact]
    public async Task ADatabaseThatCannotBeOpened_IsFailingRightAfterStart_WithoutAnyUse()
    {
        var missing = Path.Combine(Path.GetTempPath(), $"no-such-dir-{Guid.NewGuid():N}", "x.db");
        var h = await StartAsync($"Data Source={missing};Mode=ReadOnly");
        await WaitForAsync(h, "failing");
        Assert.False(string.IsNullOrEmpty(Entry(h)!.LastError));
    }

    private static async Task WaitForAsync(UsersTestHost h, string state)
    {
        for (var i = 0; i < 200 && Entry(h)?.State != state; i++) await Task.Delay(25);
        Assert.Equal(state, Entry(h)?.State);
    }

    [Fact]
    public async Task AConnectionThatCannotBeOpenedFailsTheEntry()
    {
        var missing = Path.Combine(Path.GetTempPath(), $"no-such-dir-{Guid.NewGuid():N}", "x.db");
        var h = await StartAsync($"Data Source={missing};Mode=ReadOnly");
        var databases = h.Host.Services.GetRequiredService<QdDatabases>();
        await Assert.ThrowsAnyAsync<Exception>(() => databases.Require("main").WithSessionAsync(_ => Task.FromResult(1)));
        var entry = Entry(h)!;
        Assert.Equal("failing", entry.State);
        Assert.False(string.IsNullOrEmpty(entry.LastError));
    }

    [Fact]
    public async Task AnErrorInsideTheSession_ADatabaseThatAnswered_DoesNotCount()
    {
        var h = await StartAsync($"Data Source={_file}");
        var databases = h.Host.Services.GetRequiredService<QdDatabases>();
        await Assert.ThrowsAsync<InvalidOperationException>(() => databases.Require("main").WithSessionAsync<int>(_ => throw new InvalidOperationException("a bad query")));
        Assert.Equal("ok", Entry(h)!.State);
    }

    [Fact]
    public async Task TheEntryLeavesTheListWhenTheHostStops()
    {
        var h = await StartAsync($"Data Source={_file}");
        var health = h.Host.Services.GetRequiredService<IQdServiceHealth>();
        Assert.NotNull(Entry(h));
        await h.Host.StopAsync();
        Assert.DoesNotContain(health.GetAll(), s => s.Id.StartsWith("databases:", StringComparison.Ordinal));
    }
}
