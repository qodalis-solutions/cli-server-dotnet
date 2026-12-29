using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Connections;
using Qodalis.Server.Connections;
using Qodalis.Server.Plugin.Databases;
using Qodalis.Server.Tests.Connections;

namespace Qodalis.Server.Tests;

/// <summary>The databases plugin on connections: <c>Database(name?)</c> over any SQL connection (opened on first use, reopened after a change) and the testers.</summary>
public sealed class DatabasesConnectionsTests : IDisposable
{
    private readonly ConnectionsTestRig _rig;
    private readonly ServiceProvider _services = new ServiceCollection().BuildServiceProvider();

    public DatabasesConnectionsTests() => _rig = ConnectionsTestRig.StartAsync().GetAwaiter().GetResult();

    public void Dispose()
    {
        _services.Dispose();
        SqliteConnection.ClearAllPools();
        _rig.Dispose();
    }

    private QdDatabases Databases() => new([], _services, new QdPluginConnections(() => _rig.Connections, () => []));

    private string FileOf(string name) => _rig.Dir.File(name);

    private Task CreateAsync(string name, string file) =>
        _rig.Connections.CreateAsync(new QdConnectionInput { Name = name, Type = "sqlite", Settings = new JsonObject { ["file"] = file } });

    private static Task<List<Dictionary<string, object?>>> RowsAsync(QdMigrationRunner runner, string sql) => runner.WithSessionAsync(s => s.QueryAsync(sql));

    [Fact]
    public async Task DatabaseWithNoName_ReturnsARunnerOnTheDefaultSqlConnection()
    {
        var databases = Databases();
        Assert.Null(databases.Database());
        await CreateAsync("first", FileOf("first.db"));
        await CreateAsync("second", FileOf("second.db"));
        var runner = databases.Database()!;
        Assert.Equal(("first", "sqlite"), (runner.Name, runner.Dialect));
        Assert.Same(runner, databases.Database("first"));
    }

    [Fact]
    public async Task TwoStoredSqliteConnections_GiveTwoRunners_OpenedOnTheFirstCallAndThenKept()
    {
        var databases = Databases();
        await CreateAsync("a", FileOf("a.db"));
        await CreateAsync("b", FileOf("b.db"));
        Assert.Empty(databases.Databases);
        var a = databases.Database("a")!;
        var b = databases.Database("b")!;
        Assert.NotSame(a, b);
        Assert.Same(a, databases.Database("a"));
        await a.WithSessionAsync(s => s.ExecuteAsync("CREATE TABLE only_a (id INTEGER)"));
        Assert.Single(await RowsAsync(a, "SELECT name FROM sqlite_master WHERE name = 'only_a'"));
        Assert.Empty(await RowsAsync(b, "SELECT name FROM sqlite_master WHERE name = 'only_a'"));
        Assert.Null(databases.Database("nope"));
    }

    [Fact]
    public async Task UpdatingAConnectionsFile_ReopensTheRunnerOnTheNextCall()
    {
        var databases = Databases();
        await CreateAsync("a", FileOf("one.db"));
        var first = databases.Database("a")!;
        await first.WithSessionAsync(s => s.ExecuteAsync("CREATE TABLE in_one (id INTEGER)"));
        await _rig.Connections.UpdateAsync("a", null, new JsonObject { ["file"] = FileOf("two.db") }, _rig.Connections.Get("a")!.Version);
        var second = databases.Database("a")!;
        Assert.NotSame(first, second);
        Assert.Empty(await RowsAsync(second, "SELECT name FROM sqlite_master WHERE name = 'in_one'"));
        Assert.True(File.Exists(FileOf("two.db")));
    }

    [Fact]
    public async Task ADeletedConnection_IsNoLongerThere()
    {
        var databases = Databases();
        await CreateAsync("a", FileOf("a.db"));
        Assert.NotNull(databases.Database("a"));
        await _rig.Connections.DeleteAsync("a");
        Assert.Null(databases.Database("a"));
        Assert.Empty(databases.Databases);
        await Assert.ThrowsAsync<QdMigrationException>(() => databases.SummaryAsync("a"));
    }

    [Fact]
    public async Task TheConnectionsAreListedByName_WithoutOpeningAny_AndTheOverviewDoesNotOpenThemEither()
    {
        var databases = Databases();
        await CreateAsync("a", FileOf("a.db"));
        await CreateAsync("b", FileOf("b.db"));
        Assert.Equal([("a", "sqlite", false, false, true), ("b", "sqlite", false, false, false)],
            databases.SqlConnections().Select(c => (c.Name, c.Dialect, c.Opaque, c.Opened, c.IsDefault)));
        var overview = await databases.OverviewAsync();
        Assert.Equal([("a", true), ("b", true)], overview.Select(o => (o.Name, NotOpened: o.Opened == false)));
        Assert.Empty(databases.Databases);
        databases.Database("b");
        Assert.True(databases.SqlConnections().Single(c => c.Name == "b").Opened);
        Assert.Null((await databases.OverviewAsync()).Single(o => o.Name == "b").Opened);
    }

    private static QdResolvedConnection Resolved(string type, JsonObject settings, string? connectionString) =>
        new() { Name = "t", Type = type, Kind = "sql", Settings = settings, ConnectionString = connectionString };

    [Fact]
    public async Task TheSqliteTester_ReportsOkAndAVersion()
    {
        var file = FileOf("t.db");
        var result = await DatabasesPluginEntry.SqlConnectionTester("sqlite")(Resolved("sqlite", new JsonObject { ["file"] = file }, $"Data Source={file}"));
        Assert.True(result.Ok);
        Assert.Matches(@"^\d+\.\d+", result.ServerVersion);
    }

    [Fact]
    public async Task ThePostgresTester_ReportsAScrubbedFailure_ForAnUnreachableServer()
    {
        const string password = "hunter2-secret";
        var connectionString = $"Host=127.0.0.1;Port=1;Database=d;Username=app;Password={password}";
        var settings = new JsonObject { ["host"] = "127.0.0.1", ["port"] = 1, ["database"] = "d", ["username"] = "app", ["password"] = password };
        var result = await DatabasesPluginEntry.SqlConnectionTester("postgres")(Resolved("postgres", settings, connectionString));
        Assert.False(result.Ok);
        Assert.False(string.IsNullOrEmpty(result.Message));
        Assert.DoesNotContain(password, result.Message);
        Assert.DoesNotContain(connectionString, result.Message);
    }

    [Fact]
    public async Task ATesterScrubsTheSecretsOutOfTheDriversOwnMessage()
    {
        const string password = "hunter2-secret";
        // The driver's own message repeats part of the connection string (an unknown keyword is quoted)
        var tester = DatabasesPluginEntry.SqlConnectionTester("sqlite", (_, _) => new SqliteConnection($"Data Source=x.db;{password}=1"));
        var result = await tester(Resolved("sqlite", new JsonObject { ["password"] = password }, $"Data Source=x.db;{password}=1"));
        Assert.Contains("***", result.Message);
        Assert.False(result.Ok);
        Assert.DoesNotContain(password, result.Message);
    }

    [Fact]
    public async Task ATester_SaysThatTheDriverPackageIsNotInstalled_BeforeAnythingElse()
    {
        var tester = DatabasesPluginEntry.SqlConnectionTester("mysql", (_, _) => throw new QdDriverMissingException("mysql", "MySqlConnector"));
        // no connection string either: the driver comes first
        var result = await tester(Resolved("mysql", [], null));
        Assert.Equal(new QdConnectionTestOutcome(false, "the MySqlConnector package is not installed"), result);
    }

    [Fact]
    public void AMissingDriver_IsAnInvalidOperation_ThatNamesThePackage()
    {
        var error = new QdDriverMissingException("postgres", "Npgsql");
        Assert.IsAssignableFrom<InvalidOperationException>(error);
        Assert.Equal("Npgsql", error.Package);
        Assert.Contains("Npgsql", error.Message);
    }
}
