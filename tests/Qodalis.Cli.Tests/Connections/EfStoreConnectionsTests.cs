using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Abstractions.Config;
using Qodalis.Cli.Abstractions.Connections;
using Qodalis.Cli.Connections;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Plugin.Audit.EfCore;
using Qodalis.Cli.Plugin.Config.EfCore;
using Qodalis.Cli.Plugin.Content.EfCore;
using Qodalis.Cli.Plugin.DataExplorer.EfCore;
using Qodalis.Cli.Plugin.Databases.EfCore;
using Qodalis.Cli.Plugin.Events.EfCore;
using Qodalis.Cli.Plugin.FileSystem.EfCore;
using Qodalis.Cli.Plugin.Flows.EfCore;
using Qodalis.Cli.Plugin.Jobs.EfCore;
using Qodalis.Cli.Plugin.Messaging.EfCore;
using Qodalis.Cli.Plugin.PublicApi.EfCore;
using Qodalis.Cli.Plugin.Reports.EfCore;
using Qodalis.Cli.Plugin.Tasks.EfCore;
using Qodalis.Cli.Plugin.Users.EfCore;
using Qodalis.Cli.Plugins;
using Qodalis.Cli.Secrets;
using Qodalis.Cli.Tests.Helpers;
using Qodalis.Cli.Tests.Secrets;

namespace Qodalis.Cli.Tests.Connections;

/// <summary>One EF Core store plugin of the table-driven tests: how it is added and which database its context is pointed at.</summary>
public sealed record EfStoreProbe(string Id, string File, Action<CliBuilder, JsonObject?> Add, Func<IServiceProvider, (string? ConnectionString, string? Provider)> Open)
{
    public override string ToString() => Id;

    public static EfStoreProbe Of<TEntry, TContext>(string id, string file) where TEntry : ICliPluginEntry, new() where TContext : DbContext =>
        new(id, file, (cli, options) => cli.AddPlugin(new TEntry(), options, id), sp =>
        {
            using var db = sp.GetRequiredService<IDbContextFactory<TContext>>().CreateDbContext();
            return (db.Database.GetConnectionString(), db.Database.ProviderName);
        });

    /// <summary>The three stores the host tests cover: users (needs the users plugin), audit and tasks.</summary>
    public static IEnumerable<object[]> Stores() =>
    [
        [Of<UsersEfCorePluginEntry, Qodalis.Cli.Plugin.Users.EfCore.ApiTokenStorageDbContext>("users-efcore", "users.db")],
        [Of<AuditEfCorePluginEntry, Qodalis.Cli.Plugin.Audit.EfCore.AuditStorageDbContext>("audit-efcore", "audit.db")],
        [Of<TasksEfCorePluginEntry, Qodalis.Cli.Plugin.Tasks.EfCore.TasksDbContext>("tasks-efcore", "tasks.db")],
    ];
}

/// <summary>The twelve EF Core stores pick a connection (Task A9): counterpart of the SQL part of cli-server-node <c>plugin-connections.test.ts</c>.</summary>
[Collection(ProcessEnvironment.Collection)]
public sealed class EfStoreConnectionsTests
{
    public static IEnumerable<object[]> Stores() => EfStoreProbe.Stores();

    private static JsonObject SqliteItem(string name, string file)
    {
        var now = DateTime.UtcNow.ToString("o");
        return new JsonObject
        {
            ["name"] = name, ["type"] = "sqlite", ["kind"] = "sql", ["settings"] = new JsonObject { ["file"] = file },
            ["secrets"] = new JsonObject(), ["version"] = 1, ["createdAt"] = now, ["updatedAt"] = now,
        };
    }

    private static JsonObject ServerItem(string name, string type)
    {
        var now = DateTime.UtcNow.ToString("o");
        return new JsonObject
        {
            ["name"] = name, ["type"] = type, ["kind"] = "sql", ["settings"] = new JsonObject { ["host"] = "db.example.com", ["database"] = "app", ["username"] = "u" },
            ["secrets"] = new JsonObject(), ["version"] = 1, ["createdAt"] = now, ["updatedAt"] = now,
        };
    }

    private static void SeedConnections(string dir, string? defaultName, params JsonObject[] items) =>
        File.WriteAllText(Path.Combine(dir, "connections.json"), new JsonObject
        {
            ["format"] = 1, ["items"] = new JsonArray(items.Select(i => (JsonNode)i.DeepClone()).ToArray()),
            ["defaults"] = defaultName == null ? new JsonObject() : new JsonObject { ["sql"] = defaultName }, ["upgraded"] = new JsonArray(),
        }.ToJsonString());

    private static void SeedSettings(string dir, string id, JsonObject values) =>
        File.WriteAllText(Path.Combine(dir, "plugin-settings.json"), new JsonObject { [id] = new JsonObject { ["settings"] = new JsonObject { ["version"] = 1, ["values"] = values } } }.ToJsonString());

    private static JsonObject StoredValues(string dir, string id) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "plugin-settings.json")))?[id]?["settings"]?["values"] as JsonObject ?? [];

    private static string PluginFile(string dir, string id, string file) => Path.Combine(dir, "plugin-data", id, file);

    private sealed class Run(UsersTestHost host, CliBuilder builder, EfStoreProbe probe) : IAsyncDisposable
    {
        public CliBuilder Builder => builder;
        public UsersTestHost Host => host;
        public (string? ConnectionString, string? Provider) Opened => probe.Open(host.Host.Services);
        public CliServerPluginState State => host.Service<CliServerPlugins>().States().Single(s => s.Name == probe.Id);

        public async ValueTask DisposeAsync()
        {
            builder.Connections?.Stop();
            host.Service<CliSecrets>().Stop();
            await host.DisposeAsync();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        }
    }

    private static async Task<Run> StartAsync(string dir, EfStoreProbe probe, JsonObject? options = null, Action<CliBuilder>? configure = null)
    {
        CliBuilder builder = null!;
        var host = await UsersTestHost.StartAsync(configureCli: cli =>
        {
            builder = cli;
            cli.ConfigureServerPlugins(o => o.DataDir = dir);
            configure?.Invoke(cli);
            probe.Add(cli, options);
        });
        await host.Service<CliServerPlugins>().CheckSettingsAsync();
        return new Run(host, builder, probe);
    }

    [Theory]
    [MemberData(nameof(Stores))]
    public async Task AFreshInstall_WithADefaultSqlConnection_UsesIt(EfStoreProbe probe)
    {
        using var dir = new SecretsTempDir();
        SeedConnections(dir.Path, "a", SqliteItem("a", dir.File("a.db")), SqliteItem("b", dir.File("b.db")));
        await using var run = await StartAsync(dir.Path, probe);
        Assert.Equal(CliServerPluginStatuses.Loaded, run.State.Status);
        Assert.Equal($"Data Source={dir.File("a.db")}", run.Opened.ConnectionString);
    }

    [Theory]
    [MemberData(nameof(Stores))]
    public async Task AFreshInstall_WithoutAnyConnection_NeedsConfiguration_AndCreatesNoDatabase(EfStoreProbe probe)
    {
        using var dir = new SecretsTempDir();
        await using var run = await StartAsync(dir.Path, probe);
        Assert.Equal(CliServerPluginStatuses.NeedsConfiguration, run.State.Status);
        Assert.Equal(["settings.connection"], run.State.Missing);
        Assert.False(File.Exists(PluginFile(dir.Path, probe.Id, probe.File)));
        Assert.Equal(0, run.Builder.Connections!.List().Total);
    }

    [Theory]
    [MemberData(nameof(Stores))]
    public async Task ANamedConnection_IsTheOneItUses(EfStoreProbe probe)
    {
        using var dir = new SecretsTempDir();
        SeedConnections(dir.Path, "a", SqliteItem("a", dir.File("a.db")), SqliteItem("b", dir.File("b.db")));
        SeedSettings(dir.Path, probe.Id, new JsonObject { ["connection"] = "b" });
        await using var run = await StartAsync(dir.Path, probe);
        Assert.Equal($"Data Source={dir.File("b.db")}", run.Opened.ConnectionString);
        Assert.Equal("b", StoredValues(dir.Path, probe.Id)["connection"]!.GetValue<string>());
    }

    [Theory]
    [MemberData(nameof(Stores))]
    public async Task None_UsesItsOwnSqliteFileWhenItHasOne_EvenWithADefaultConnection(EfStoreProbe probe)
    {
        using var dir = new SecretsTempDir();
        SeedConnections(dir.Path, "a", SqliteItem("a", dir.File("a.db")));
        SeedSettings(dir.Path, probe.Id, new JsonObject { ["connection"] = "none" });
        var file = PluginFile(dir.Path, probe.Id, probe.File);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, []);
        await using var run = await StartAsync(dir.Path, probe);
        Assert.Equal(CliServerPluginStatuses.Loaded, run.State.Status);
        Assert.Equal($"Data Source={PluginFile(dir.Path, probe.Id, probe.File)}", run.Opened.ConnectionString);
    }

    [Theory]
    [MemberData(nameof(Stores))]
    public async Task None_WithoutAFileOfItsOwn_NeedsConfiguration_NeverTheDefaultConnection(EfStoreProbe probe)
    {
        using var dir = new SecretsTempDir();
        SeedConnections(dir.Path, "a", SqliteItem("a", dir.File("a.db")));
        SeedSettings(dir.Path, probe.Id, new JsonObject { ["connection"] = "none" });
        await using var run = await StartAsync(dir.Path, probe);
        Assert.Equal(CliServerPluginStatuses.NeedsConfiguration, run.State.Status);
        Assert.Equal(["settings.connection: no connection chosen"], run.State.Missing);
        Assert.False(File.Exists(PluginFile(dir.Path, probe.Id, probe.File)));
    }

    [Theory]
    [MemberData(nameof(Stores))]
    public async Task AnInstallWithItsDefaultFile_KeepsIt_EvenWithADefaultConnection_AndTheFileBecomesAConnection(EfStoreProbe probe)
    {
        using var dir = new SecretsTempDir();
        SeedConnections(dir.Path, "a", SqliteItem("a", dir.File("a.db")));
        var file = PluginFile(dir.Path, probe.Id, probe.File);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, []);
        await using (var run = await StartAsync(dir.Path, probe))
        {
            Assert.Equal($"Data Source={file}", run.Opened.ConnectionString);
            var converted = run.Builder.Connections!.Get(probe.Id)!;
            Assert.Equal(("sqlite", CliConnectionOrigins.Stored), (converted.Type, converted.Origin));
            Assert.Equal($"Data Source={file}", run.Builder.Connections.Resolve(probe.Id)!.ConnectionString);
            Assert.Equal("a", run.Builder.Connections.DefaultOf("sql")!.Name);
            Assert.Equal(probe.Id, StoredValues(dir.Path, probe.Id)["connection"]!.GetValue<string>());
            Assert.Contains(probe.Id, run.Builder.Connections.Upgraded());
        }

        // The second start reads the connection it was converted to
        await using var again = await StartAsync(dir.Path, probe);
        Assert.Equal($"Data Source={file}", again.Opened.ConnectionString);
        Assert.Equal(2, again.Builder.Connections!.List().Total);
    }

    [Theory]
    [MemberData(nameof(Stores))]
    public async Task TheOldSettings_RunOnTheOldFile_AndBecomeAConnection_ASecondStartUses(EfStoreProbe probe)
    {
        using var dir = new SecretsTempDir();
        SeedSettings(dir.Path, probe.Id, new JsonObject { ["dialect"] = "sqlite", ["connectionString"] = "app.db", ["tablePrefix"] = "Zz" });
        var file = PluginFile(dir.Path, probe.Id, "app.db");
        await using (var run = await StartAsync(dir.Path, probe))
        {
            Assert.Equal($"Data Source={file}", run.Opened.ConnectionString);
            var converted = run.Builder.Connections!.Get(probe.Id)!;
            Assert.Equal("sqlite", converted.Type);
            Assert.Equal($"Data Source={file}", run.Builder.Connections.Resolve(probe.Id)!.ConnectionString);
            var stored = StoredValues(dir.Path, probe.Id);
            Assert.Equal(probe.Id, stored["connection"]!.GetValue<string>());
            Assert.False(stored.ContainsKey("dialect") || stored.ContainsKey("connectionString"));
            Assert.Equal("Zz", stored["tablePrefix"]!.GetValue<string>());
        }

        await using var again = await StartAsync(dir.Path, probe);
        Assert.Equal($"Data Source={file}", again.Opened.ConnectionString);
        Assert.Equal(1, again.Builder.Connections!.List().Total);
    }

    [Theory]
    [MemberData(nameof(Stores))]
    public async Task TheOldCodeOptions_KeepWorkingForTheRun_AndAreRegisteredAsACodeConnection(EfStoreProbe probe)
    {
        using var dir = new SecretsTempDir();
        await using var run = await StartAsync(dir.Path, probe, new JsonObject { ["dialect"] = "sqlite", ["connectionString"] = "code.db" });
        Assert.Equal($"Data Source={PluginFile(dir.Path, probe.Id, "code.db")}", run.Opened.ConnectionString);
        Assert.Equal(CliConnectionOrigins.Code, run.Builder.Connections!.Get(probe.Id)!.Origin);
        Assert.DoesNotContain(probe.Id, run.Builder.Connections.Upgraded());
    }

    [Fact]
    public async Task AnOldDialectWithoutAConnectionString_UsesTheDriverPluginsConnection_ThenTheConnectionOfItsPlugin()
    {
        var probe = EfStoreProbe.Stores().Select(s => (EfStoreProbe)s[0]).Single(p => p.Id == "audit-efcore");
        using var dir = new SecretsTempDir();
        SeedConnections(dir.Path, "a", SqliteItem("a", dir.File("a.db")), ServerItem("database-postgres", "postgres"));
        SeedSettings(dir.Path, probe.Id, new JsonObject { ["dialect"] = "postgres" });
        void Driver(CliBuilder cli) => cli.DatabaseDrivers.Add(new Qodalis.Cli.Plugins.CliDatabaseDriver { Dialect = "postgres", Plugin = "database-postgres", ConnectionString = "Host=driver.example.com;Database=app" });
        await using (var run = await StartAsync(dir.Path, probe, null, Driver))
        {
            var (connectionString, provider) = run.Opened;
            Assert.Equal("Host=driver.example.com;Database=app", connectionString);
            Assert.Contains("Npgsql", provider);
            var stored = StoredValues(dir.Path, probe.Id);
            Assert.Equal("database-postgres", stored["connection"]!.GetValue<string>());
            Assert.False(stored.ContainsKey("dialect"));
        }

        await using var again = await StartAsync(dir.Path, probe);
        Assert.Contains("Host=db.example.com", again.Opened.ConnectionString);
        Assert.Contains("Npgsql", again.Opened.Provider);
    }

    [Fact]
    public async Task AnOldDialectWithoutAnyConnection_NeedsConfiguration_WithTheOldWords()
    {
        var probe = EfStoreProbe.Stores().Select(s => (EfStoreProbe)s[0]).Single(p => p.Id == "audit-efcore");
        using var dir = new SecretsTempDir();
        SeedSettings(dir.Path, probe.Id, new JsonObject { ["dialect"] = "postgres" });
        await using var run = await StartAsync(dir.Path, probe);
        Assert.Equal(CliServerPluginStatuses.NeedsConfiguration, run.State.Status);
        Assert.Equal(["settings.connectionString or the database-postgres plugin's connection"], run.State.Missing);
        Assert.IsNotType<EfCoreAuditStore>(run.Host.Host.Services.GetService<Qodalis.Cli.Abstractions.Audit.IAuditStore>());
    }

    [Fact]
    public async Task ANamedConnectionThatDoesNotExist_NeedsConfiguration_NamingIt()
    {
        var probe = EfStoreProbe.Stores().Select(s => (EfStoreProbe)s[0]).Single(p => p.Id == "tasks-efcore");
        using var dir = new SecretsTempDir();
        SeedConnections(dir.Path, "a", SqliteItem("a", dir.File("a.db")));
        SeedSettings(dir.Path, probe.Id, new JsonObject { ["connection"] = "ghost" });
        await using var run = await StartAsync(dir.Path, probe);
        Assert.Equal(CliServerPluginStatuses.NeedsConfiguration, run.State.Status);
        Assert.Contains(run.State.Missing!, m => m.Contains("ghost", StringComparison.Ordinal) && m.Contains("settings.connection", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AConnectionOfATypeWithoutAnEfDialect_NeedsConfiguration_NamingTheMissingDriver()
    {
        var probe = EfStoreProbe.Stores().Select(s => (EfStoreProbe)s[0]).Single(p => p.Id == "audit-efcore");
        using var dir = new SecretsTempDir();
        SeedConnections(dir.Path, "my", ServerItem("my", "mysql"));
        await using var run = await StartAsync(dir.Path, probe);
        Assert.Equal(CliServerPluginStatuses.NeedsConfiguration, run.State.Status);
        Assert.Contains(run.State.Missing!, m => m.Contains("no driver installed for the mysql type", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ADefaultPostgresConnection_IsUsedWithTheNpgsqlProvider()
    {
        var probe = EfStoreProbe.Stores().Select(s => (EfStoreProbe)s[0]).Single(p => p.Id == "tasks-efcore");
        using var dir = new SecretsTempDir();
        SeedConnections(dir.Path, "pg", ServerItem("pg", "postgres"));
        await using var run = await StartAsync(dir.Path, probe);
        var (connectionString, provider) = run.Opened;
        Assert.Contains("Host=db.example.com", connectionString);
        Assert.Contains("Npgsql", provider);
    }

    /// <summary>A store that cannot be read while the plugins register (a database settings store): the records answer nothing then, but once the server started.</summary>
    private sealed class SharedStore(ICliConnectionStore inner) : ICliConnectionStore
    {
        public bool Shared => true;
        public Task<CliConnectionDocument> LoadAsync() => inner.LoadAsync();
        public Task PutItemAsync(CliStoredConnection record, long? expectedVersion = null) => inner.PutItemAsync(record, expectedVersion);
        public Task<bool> DeleteItemAsync(string name) => inner.DeleteItemAsync(name);
        public Task PutDefaultsAsync(IReadOnlyDictionary<string, string> defaults) => inner.PutDefaultsAsync(defaults);
        public Task PutUpgradedAsync(IReadOnlyList<string> upgraded) => inner.PutUpgradedAsync(upgraded);
    }

    [Theory]
    [InlineData("b", "b.db")]
    [InlineData("", "a.db")]
    public async Task WithASharedConnectionsStore_TheConnectionIsResolvedWhenTheContextIsBuilt_NotWhileRegistering(string named, string expectedFile)
    {
        var probe = EfStoreProbe.Stores().Select(s => (EfStoreProbe)s[0]).Single(p => p.Id == "tasks-efcore");
        using var dir = new SecretsTempDir();
        SeedConnections(dir.Path, "a", SqliteItem("a", dir.File("a.db")), SqliteItem("b", dir.File("b.db")));
        if (named.Length > 0) SeedSettings(dir.Path, probe.Id, new JsonObject { ["connection"] = named });
        await using var run = await StartAsync(dir.Path, probe, null, cli => cli.ConfigureConnections(o => o.Store = new SharedStore(new JsonFileConnectionStore(Path.Combine(dir.Path, "connections.json")))));
        Assert.Equal(CliServerPluginStatuses.Loaded, run.State.Status);
        Assert.Equal($"Data Source={dir.File(expectedFile)}", run.Opened.ConnectionString);
    }

    /// <summary>A plugin entry that keeps what <c>EfStore</c> hands back, to build context options the way the stores that build them on every use do (the filesystem, the migrations).</summary>
    private sealed class CaptureEntry : ICliPluginEntry
    {
        public static Action<DbContextOptionsBuilder>? Configure;

        public void Register(CliPluginContext context) => Configure = context.EfStore("Capture", "Keeps its Configure", "cap.db").Configure;
    }

    private static string? OpenedBy(Action<DbContextOptionsBuilder> configure)
    {
        var options = new DbContextOptionsBuilder<DbContext>();
        configure(options);
        using var db = new DbContext(options.Options);
        return db.Database.GetConnectionString();
    }

    private static async Task<Run> StartCaptureAsync(string dir, JsonObject? settings = null)
    {
        CaptureEntry.Configure = null;
        if (settings != null) SeedSettings(dir, "capture-efcore", settings);
        CliBuilder builder = null!;
        var host = await UsersTestHost.StartAsync(configureCli: cli =>
        {
            builder = cli;
            cli.ConfigureServerPlugins(o => o.DataDir = dir);
            cli.ConfigureConnections(o => o.Store = new SharedStore(new JsonFileConnectionStore(Path.Combine(dir, "connections.json"))));
            cli.AddPlugin(new CaptureEntry(), null, "capture-efcore");
        });
        await host.Service<CliServerPlugins>().CheckSettingsAsync();
        return new Run(host, builder, EfStoreProbe.Stores().Select(x => (EfStoreProbe)x[0]).First());
    }

    [Fact]
    public async Task WithASharedConnectionsStore_TheDefaultIsResolvedOncePerRun_AChangedDefaultAppliesAfterARestart()
    {
        using var dir = new SecretsTempDir();
        SeedConnections(dir.Path, "a", SqliteItem("a", dir.File("a.db")), SqliteItem("b", dir.File("b.db")));
        await using (var run = await StartCaptureAsync(dir.Path))
        {
            Assert.Equal($"Data Source={dir.File("a.db")}", OpenedBy(CaptureEntry.Configure!));
            await run.Builder.Connections!.SetDefaultAsync("b");
            // The plugin keeps the database it opened: the setting needs a restart
            Assert.Equal($"Data Source={dir.File("a.db")}", OpenedBy(CaptureEntry.Configure!));
        }
        await using var again = await StartCaptureAsync(dir.Path);
        Assert.Equal($"Data Source={dir.File("b.db")}", OpenedBy(CaptureEntry.Configure!));
    }

    [Fact]
    public async Task WithASharedConnectionsStore_ANamedConnectionDeletedWhileRunning_StillOpensTheDatabaseItOpened()
    {
        using var dir = new SecretsTempDir();
        SeedConnections(dir.Path, "a", SqliteItem("a", dir.File("a.db")), SqliteItem("b", dir.File("b.db")));
        await using var run = await StartCaptureAsync(dir.Path, new JsonObject { ["connection"] = "b" });
        Assert.Equal($"Data Source={dir.File("b.db")}", OpenedBy(CaptureEntry.Configure!));
        await run.Builder.Connections!.DeleteAsync("b", force: true);
        Assert.Equal($"Data Source={dir.File("b.db")}", OpenedBy(CaptureEntry.Configure!));
    }

    [Fact]
    public async Task WithASharedConnectionsStore_ABuildThatFindsNoConnection_IsNotRemembered_TheNextOneFindsTheDefaultThatWasCreatedMeanwhile()
    {
        using var dir = new SecretsTempDir();
        await using var run = await StartCaptureAsync(dir.Path);
        Assert.Throws<InvalidOperationException>(() => OpenedBy(CaptureEntry.Configure!));
        Assert.False(File.Exists(PluginFile(dir.Path, "capture-efcore", "cap.db")));
        await run.Builder.Connections!.CreateAsync(new CliConnectionInput { Name = "a", Type = "sqlite", Settings = new JsonObject { ["file"] = dir.File("a.db") } });
        Assert.Equal($"Data Source={dir.File("a.db")}", OpenedBy(CaptureEntry.Configure!));
    }

    [Fact]
    public async Task WithASharedConnectionsStoreAndNoDefault_AFreshInstallHasNoDatabase_TheContextIsNotBuilt_AndNoFileIsCreated()
    {
        var probe = EfStoreProbe.Stores().Select(s => (EfStoreProbe)s[0]).Single(p => p.Id == "tasks-efcore");
        using var dir = new SecretsTempDir();
        await using var run = await StartAsync(dir.Path, probe, null, cli => cli.ConfigureConnections(o => o.Store = new SharedStore(new JsonFileConnectionStore(Path.Combine(dir.Path, "connections.json")))));
        Assert.Throws<InvalidOperationException>(() => run.Opened);
        Assert.False(File.Exists(PluginFile(dir.Path, probe.Id, probe.File)));
    }

    public static IEnumerable<object[]> AllTwelve() =>
    [
        ["audit-efcore", "audit.db"], ["content-efcore", "content.db"], ["data-explorer-efcore", "data-explorer.db"], ["events-efcore", "events.db"],
        ["filesystem-efcore", "files.db"], ["flows-efcore", "flows.db"], ["jobs-efcore", "jobs.db"], ["messaging-efcore", "messaging.db"],
        ["public-api-efcore", "public-api.db"], ["reports-efcore", "reports.db"], ["tasks-efcore", "tasks.db"], ["users-efcore", "users.db"],
    ];

    [Theory]
    [MemberData(nameof(AllTwelve))]
    public void TheSettingOfEachStore_IsAConnectionOfKindSql_WithTheOldDialectAndConnectionStringAsItsLegacy(string id, string file)
    {
        var sections = new[]
        {
            new CliConfigSectionDefinition { Id = "settings", Settings = Qodalis.Cli.Plugin.Databases.EfCore.CliEfPluginEntries.DatabaseSettings(file) },
        };
        var keys = sections[0].Settings.Select(s => s.Key).ToList();
        Assert.True(keys.SequenceEqual(["connection", "tablePrefix"]), $"{id}: {string.Join(",", keys)}");
        var connection = sections[0].Settings[0];
        Assert.Equal(CliConfigEntryTypes.Connection, connection.Type);
        Assert.True(connection.RequiresRestart);
        Assert.False(connection.Required);
        Assert.Equal(("sql", true), (connection.Connection!.Kind, connection.Connection.Optional));
        var legacy = connection.Connection.Legacy!;
        Assert.Equal(("connectionString", "dialect", "sqlite", "default"), (legacy.From, legacy.TypeFrom, legacy.TypeDefault, legacy.EmptyMeans));
        Assert.Equal(file, legacy.FieldDefaults!["file"]);
        Assert.Equal(new Dictionary<string, string> { ["postgres"] = "database-postgres", ["mssql"] = "database-mssql" }, legacy.EmptyMeansByType);
    }

    [Fact]
    public async Task EveryStoreEntry_RegistersTheConnectionSetting_AndTheConfigStoreKeepsItsDialectAndConnectionString()
    {
        using var dir = new SecretsTempDir();
        CliBuilder builder = null!;
        var host = await UsersTestHost.StartAsync(configureCli: cli =>
        {
            builder = cli;
            cli.ConfigureServerPlugins(o => o.DataDir = dir.Path);
            cli.AddPlugin(new AuditEfCorePluginEntry(), null, "audit-efcore");
            cli.AddPlugin(new ContentEfCorePluginEntry(), null, "content-efcore");
            cli.AddPlugin(new DataExplorerEfCorePluginEntry(), null, "data-explorer-efcore");
            cli.AddPlugin(new EventsEfCorePluginEntry(), null, "events-efcore");
            cli.AddPlugin(new FileSystemEfCorePluginEntry(), null, "filesystem-efcore");
            cli.AddPlugin(new FlowsEfCorePluginEntry(), null, "flows-efcore");
            cli.AddPlugin(new JobsEfCorePluginEntry(), null, "jobs-efcore");
            cli.AddPlugin(new MessagingEfCorePluginEntry(), null, "messaging-efcore");
            cli.AddPlugin(new PublicApiEfCorePluginEntry(), null, "public-api-efcore");
            cli.AddPlugin(new ReportsEfCorePluginEntry(), null, "reports-efcore");
            cli.AddPlugin(new TasksEfCorePluginEntry(), null, "tasks-efcore");
            cli.AddPlugin(new UsersEfCorePluginEntry(), null, "users-efcore");
            cli.AddPlugin(new ConfigEfCorePluginEntry(), null, "config-efcore");
        });
        try
        {
            var providers = host.Host.Services.GetServices<ICliConfigProvider>().OfType<CliStoredConfigProvider>().ToDictionary(p => p.Id);
            foreach (var row in AllTwelve())
            {
                var provider = providers[(string)row[0]];
                var keys = provider.Definitions.SelectMany(s => s.Settings).Select(s => s.Key).ToList();
                Assert.Contains("connection", keys);
                Assert.DoesNotContain("dialect", keys);
                Assert.DoesNotContain("connectionString", keys);
                var setting = provider.Definitions.SelectMany(s => s.Settings).Single(s => s.Key == "connection");
                Assert.Equal((CliConfigEntryTypes.Connection, "sql", (string)row[1]), (setting.Type, setting.Connection!.Kind, setting.Connection.Legacy!.FieldDefaults!["file"]));
            }
            var config = providers["config-efcore"].Definitions.SelectMany(s => s.Settings).Select(s => s.Key).ToList();
            Assert.Equal(["dialect", "connectionString", "tablePrefix"], config);
            Assert.Equal(CliConfigEntryTypes.Secret, providers["config-efcore"].Definitions.SelectMany(s => s.Settings).Single(s => s.Key == "connectionString").Type);
        }
        finally
        {
            builder.Connections?.Stop();
            host.Service<CliSecrets>().Stop();
            await host.DisposeAsync();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        }
    }
}
