using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Config;
using Qodalis.Cli.Abstractions.Connections;
using Qodalis.Cli.Connections;
using Qodalis.Cli.Plugin.Databases.EfCore;
using Qodalis.Cli.Plugins;
using Qodalis.Cli.Tests.Secrets;

namespace Qodalis.Cli.Tests.Connections;

/// <summary>A driver plugin as the two real ones (database-postgres, database-mssql) are, without their packages.</summary>
public sealed class FakePostgresDriverEntry() : CliDatabaseDriverPluginEntry("postgres", "PostgreSQL");

/// <summary>The upgrade step for the EF Core stores and the driver plugins (Task A9): the refinements of <c>legacy</c> beyond the shared fixture.</summary>
public sealed class ConnectionUpgradeEfTests
{
    private const string UsersFile = "users.db";

    private static List<CliConfigSectionDefinition> Store(string file = UsersFile) =>
        [new() { Id = "settings", Settings = CliEfPluginEntries.DatabaseSettings(file) }];

    private static List<CliConfigSectionDefinition> Driver() => [new() { Id = "settings", Settings = [.. new FakePostgresDriverEntry().Settings] }];

    private static async Task<CliStoredConfigProvider> Stored(InMemoryConfigStore store, string id, List<CliConfigSectionDefinition> sections, params (string Key, JsonNode Value)[] values)
    {
        if (values.Length > 0) await store.WriteAsync(id, "settings", values.ToDictionary(v => v.Key, v => (JsonNode?)v.Value), null);
        var provider = new CliStoredConfigProvider(new CliStoredConfigProviderOptions { Id = id, Title = id, Sections = sections });
        await provider.AttachStoreAsync(store);
        return provider;
    }

    private static CliUpgradeArgs Args(ConnectionsTestRig rig, CliStoredConfigProvider provider, string id, List<CliConfigSectionDefinition> sections, LevelLogger log, JsonObject? code = null, Func<string, string?>? driver = null) =>
        new()
        {
            PluginId = id, Provider = provider, Sections = sections, CodeOptions = code ?? [], Connections = rig.Connections, Secrets = rig.Secrets, DriverConnection = driver,
            DataDir = Path.Combine(rig.Dir.Path, "plugin-data", id), Logger = log,
        };

    private static string PluginDir(ConnectionsTestRig rig, string id) => Path.Combine(rig.Dir.Path, "plugin-data", id);

    private static async Task<string?> SettingOf(InMemoryConfigStore store, string id, string key) =>
        (await store.ReadAsync(id, "settings")).Values.TryGetValue(key, out var v) ? v?.GetValue<string>() : null;

    [Fact]
    public async Task NothingStored_ButTheDefaultFileExists_TheFileBecomesASqliteConnectionNamedAfterThePlugin()
    {
        using var rig = await ConnectionsTestRig.StartAsync();
        var file = Path.Combine(PluginDir(rig, "users-efcore"), UsersFile);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, []);
        var store = new InMemoryConfigStore();
        var log = new LevelLogger();
        var provider = await Stored(store, "users-efcore", Store());
        await CliConnectionUpgrade.RunAsync(Args(rig, provider, "users-efcore", Store(), log));

        var record = rig.Connections.Get("users-efcore")!;
        Assert.Equal(("sqlite", CliConnectionOrigins.Stored), (record.Type, record.Origin));
        Assert.Equal($"Data Source={file}", rig.Connections.Resolve("users-efcore")!.ConnectionString);
        Assert.Equal("users-efcore", await SettingOf(store, "users-efcore", "connection"));
        Assert.Equal(["users-efcore"], rig.Connections.Upgraded());
        Assert.Empty(log.Warnings);
    }

    [Fact]
    public async Task NothingStored_AndNoFile_ThePluginExisted_ItsSettingBecomesNone_AndItIsRecorded()
    {
        using var rig = await ConnectionsTestRig.StartAsync();
        var store = new InMemoryConfigStore();
        var provider = await Stored(store, "users-efcore", Store());
        await CliConnectionUpgrade.RunAsync(Args(rig, provider, "users-efcore", Store(), new LevelLogger()));
        Assert.Equal(0, rig.Connections.List().Total);
        Assert.Equal(["users-efcore"], rig.Connections.Upgraded());
        // Spec 2x: a plugin that existed never ends with an empty setting; none = what it did with nothing configured (it needed configuration)
        Assert.Equal("none", await SettingOf(store, "users-efcore", "connection"));
    }

    [Fact]
    public async Task OnlyATablePrefixStored_NothingIsConverted_NoConnectionIsInvented_TheSettingBecomesNone()
    {
        using var rig = await ConnectionsTestRig.StartAsync();
        var store = new InMemoryConfigStore();
        var provider = await Stored(store, "users-efcore", Store(), ("tablePrefix", "Zz"));
        await CliConnectionUpgrade.RunAsync(Args(rig, provider, "users-efcore", Store(), new LevelLogger()));
        Assert.Equal(0, rig.Connections.List().Total);
        Assert.Null(rig.Connections.DefaultOf("sql"));
        Assert.Equal("none", await SettingOf(store, "users-efcore", "connection"));
        Assert.Equal("Zz", await SettingOf(store, "users-efcore", "tablePrefix"));
    }

    [Fact]
    public async Task OnlyASqliteDialectStored_AndNoFile_NothingIsConverted_TheOldKeysStay()
    {
        using var rig = await ConnectionsTestRig.StartAsync();
        var store = new InMemoryConfigStore();
        var provider = await Stored(store, "users-efcore", Store(), ("dialect", "sqlite"));
        await CliConnectionUpgrade.RunAsync(Args(rig, provider, "users-efcore", Store(), new LevelLogger()));
        Assert.Equal(0, rig.Connections.List().Total);
        Assert.Null(await SettingOf(store, "users-efcore", "connection"));
        Assert.Equal("sqlite", await SettingOf(store, "users-efcore", "dialect"));
    }

    [Fact]
    public async Task AConnectionTheUpgradeCreates_NeverBecomesTheDefaultOfItsKind()
    {
        using var rig = await ConnectionsTestRig.StartAsync();
        var store = new InMemoryConfigStore();
        var provider = await Stored(store, "users-efcore", Store(), ("dialect", "sqlite"), ("connectionString", "users-old.db"));
        await CliConnectionUpgrade.RunAsync(Args(rig, provider, "users-efcore", Store(), new LevelLogger()));
        Assert.Equal("users-efcore", await SettingOf(store, "users-efcore", "connection"));
        Assert.Null(rig.Connections.DefaultOf("sql"));
        Assert.False(rig.Connections.Get("users-efcore")!.IsDefault);
    }

    [Fact]
    public async Task AnOldSqliteConnectionStringInTheAdoForm_ContributesItsFile()
    {
        using var rig = await ConnectionsTestRig.StartAsync();
        var store = new InMemoryConfigStore();
        var path = Path.Combine(rig.Dir.Path, "elsewhere", "x.db");
        var provider = await Stored(store, "users-efcore", Store(), ("dialect", "sqlite"), ("connectionString", $"Data Source={path}"));
        await CliConnectionUpgrade.RunAsync(Args(rig, provider, "users-efcore", Store(), new LevelLogger()));
        Assert.Equal($"Data Source={path}", rig.Connections.Resolve("users-efcore")!.ConnectionString);
    }

    [Fact]
    public async Task AnOldPostgresDialectWithoutAString_DoesNotFail_AndResolvesTheDriverPluginsConnection()
    {
        using var rig = await ConnectionsTestRig.StartAsync();
        await rig.Connections.CreateAsync(new CliConnectionInput { Name = "database-postgres", Type = "postgres", Settings = new JsonObject { ["host"] = "h", ["database"] = "d" } });
        var store = new InMemoryConfigStore();
        var log = new LevelLogger();
        var provider = await Stored(store, "audit-efcore", Store("audit.db"), ("dialect", "postgres"), ("tablePrefix", "Zz"));
        await CliConnectionUpgrade.RunAsync(Args(rig, provider, "audit-efcore", Store("audit.db"), log));
        Assert.Empty(log.Warnings);
        Assert.Equal("database-postgres", await SettingOf(store, "audit-efcore", "connection"));
        Assert.False((await store.ReadAsync("audit-efcore", "settings")).Values.ContainsKey("dialect"));
        Assert.Equal(["database-postgres"], rig.Connections.List().Items.Select(c => c.Name));
        Assert.Contains("audit-efcore", rig.Connections.Upgraded());
    }

    [Fact]
    public async Task AnOldPostgresDialectWithoutAString_ResolvesTheConnectionTheDriverPluginActuallyUses_WhateverItIsNamed()
    {
        using var rig = await ConnectionsTestRig.StartAsync();
        await rig.Connections.CreateAsync(new CliConnectionInput { Name = "reused", Type = "postgres", Settings = new JsonObject { ["host"] = "reused.example.com", ["database"] = "d" } });
        await rig.Connections.CreateAsync(new CliConnectionInput { Name = "database-postgres", Type = "postgres", Settings = new JsonObject { ["host"] = "other.example.com", ["database"] = "d" } });
        var store = new InMemoryConfigStore();
        var provider = await Stored(store, "audit-efcore", Store("audit.db"), ("dialect", "postgres"));
        await CliConnectionUpgrade.RunAsync(Args(rig, provider, "audit-efcore", Store("audit.db"), new LevelLogger(), driver: id => id == "database-postgres" ? "reused" : null));
        Assert.Equal("reused", await SettingOf(store, "audit-efcore", "connection"));
    }

    [Fact]
    public async Task AnOldMssqlDialectWithoutAString_ResolvesTheMssqlDriversConnection_NotTheDefaultOne()
    {
        using var rig = await ConnectionsTestRig.StartAsync();
        await rig.Connections.CreateAsync(new CliConnectionInput { Name = "database-postgres", Type = "postgres", Settings = new JsonObject { ["host"] = "h", ["database"] = "d" } });
        await rig.Connections.CreateAsync(new CliConnectionInput { Name = "database-mssql", Type = "mssql", Settings = new JsonObject { ["host"] = "h", ["database"] = "d" } });
        var store = new InMemoryConfigStore();
        var provider = await Stored(store, "jobs-efcore", Store("jobs.db"), ("dialect", "mssql"));
        await CliConnectionUpgrade.RunAsync(Args(rig, provider, "jobs-efcore", Store("jobs.db"), new LevelLogger()));
        Assert.Equal("database-mssql", await SettingOf(store, "jobs-efcore", "connection"));
    }

    [Fact]
    public async Task AnOldPostgresDialectWithoutAString_AndNoDriverConnection_StaysNeedsConfiguration_TheOldKeysStay()
    {
        using var rig = await ConnectionsTestRig.StartAsync();
        var store = new InMemoryConfigStore();
        var log = new LevelLogger();
        var provider = await Stored(store, "audit-efcore", Store("audit.db"), ("dialect", "postgres"));
        await CliConnectionUpgrade.RunAsync(Args(rig, provider, "audit-efcore", Store("audit.db"), log));
        Assert.Empty(log.Warnings);
        Assert.Null(await SettingOf(store, "audit-efcore", "connection"));
        Assert.Equal("postgres", await SettingOf(store, "audit-efcore", "dialect"));
        Assert.Equal(0, rig.Connections.List().Total);
        Assert.DoesNotContain("audit-efcore", rig.Connections.Upgraded());
    }

    [Fact]
    public async Task TheUpgradeOfTheDriverAndOfAStore_CreatesTheirConnections_AndNeitherBecomesTheDefaultOfSql()
    {
        using var rig = await ConnectionsTestRig.StartAsync();
        var store = new InMemoryConfigStore();
        var log = new LevelLogger();
        var driver = await Stored(store, "database-postgres", Driver(), ("connectionString", "Host=pg.example.com;Port=5432;Database=app;Username=u;Password=pw"));
        await CliConnectionUpgrade.RunAsync(Args(rig, driver, "database-postgres", Driver(), log));

        var file = Path.Combine(PluginDir(rig, "users-efcore"), UsersFile);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, []);
        var users = await Stored(store, "users-efcore", Store());
        await CliConnectionUpgrade.RunAsync(Args(rig, users, "users-efcore", Store(), log));

        Assert.Null(rig.Connections.DefaultOf("sql"));
        Assert.Equal(["database-postgres", "users-efcore"], rig.Connections.List().Items.Select(c => c.Name).Order(StringComparer.Ordinal));
        Assert.Equal("database-postgres", await SettingOf(store, "database-postgres", "connection"));
        var stored = (await store.ReadAsync("database-postgres", "settings")).Values;
        Assert.False(stored.ContainsKey("connectionString"));
        Assert.Equal("postgres", rig.Connections.Get("database-postgres")!.Type);
        Assert.Equal("Host=pg.example.com;Port=5432;Database=app;Username=u;Password=pw", rig.Connections.Resolve("database-postgres")!.ConnectionString);
        Assert.Empty(log.Warnings);
    }
}
