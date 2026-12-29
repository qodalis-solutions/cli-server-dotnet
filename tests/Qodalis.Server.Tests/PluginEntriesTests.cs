using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Config;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Audit;
using Qodalis.Server.Plugin.Audit.Extensions;
using Qodalis.Server.Plugin.Aws;
using Qodalis.Server.Plugin.Aws.Processors;
using Qodalis.Server.Plugin.DataExplorer.Postgres;
using Qodalis.Server.Plugin.DataExplorer.Sql;
using Qodalis.Server.Plugin.Audit.EfCore;
using Qodalis.Server.Plugin.Config.EfCore;
using Qodalis.Server.Plugin.Config.Redis;
using Qodalis.Server.Plugin.Databases;
using Qodalis.Server.Plugin.Databases.EfCore;
using Qodalis.Server.Plugin.Docs;
using Qodalis.Server.Plugin.FileSystem.EfCore;
using Qodalis.Server.Plugin.Logs.Seq;
using Qodalis.Server.Plugin.Portal;
using Qodalis.Server.Plugin.PublicApi;
using Qodalis.Server.Plugin.Users;
using Qodalis.Server.Plugin.Jobs;
using Qodalis.Server.Plugin.Jobs.EfCore;
using Qodalis.Server.Plugin.FileSystem;
using Qodalis.Server.Plugin.FileSystem.Json;
using Qodalis.Server.Plugin.FileSystem.S3;
using Qodalis.Server.Plugin.FileSystem.Sqlite;
using Qodalis.Server.Plugin.Weather;
using Qodalis.Server.Plugins;
using Qodalis.Server.Services;

namespace Qodalis.Server.Tests;

/// <summary>The official plugins' entries, added in code (the same entries the marketplace installs).</summary>
[Collection("ServerPlugins")]
public class PluginEntriesTests : IAsyncLifetime
{
    private readonly List<string> _dirs = [];
    private readonly List<IHost> _hosts = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var host in _hosts)
        {
            await host.StopAsync();
            host.Dispose();
        }
        foreach (var dir in _dirs)
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    private string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"qd-plugin-entries-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        _dirs.Add(dir);
        return dir;
    }

    private async Task<(IHost Host, string Dir)> StartAsync(Action<QdBuilder> configure, string? dir = null)
    {
        dir ??= TempDir();
        var host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(s => s.AddControllers().AddQd(qd =>
            {
                qd.ConfigureServerPlugins(o => o.DataDir = dir);
                configure(qd);
            }));
            web.Configure(app =>
            {
                app.UseRouting();
                app.UseEndpoints(e => e.MapControllers());
                app.UseQd();
            });
        }).StartAsyncOrDispose();
        _hosts.Add(host);
        await host.Services.GetRequiredService<QdConfigRegistry>().ReadyAsync();
        return (host, dir);
    }

    private static Task SetAsync(IHost host, string provider, string key, JsonNode? value) =>
        host.Services.GetRequiredService<IQdConfigService>().UpdateAsync(provider, "settings",
            new QdConfigUpdateRequest { Changes = new Dictionary<string, JsonNode?> { [key] = value } }, new QdConfigContext(null, _ => true));

    private static async Task<IReadOnlyList<QdServerPluginState>> States(IHost host)
    {
        var plugins = host.Services.GetRequiredService<QdServerPlugins>();
        await plugins.CheckSettingsAsync();
        return plugins.States();
    }

    private static Task<string> Run(IHost host, string command, string? value = null)
    {
        var processor = host.Services.GetRequiredService<ICliCommandRegistry>().FindProcessor(command)!;
        return processor.HandleAsync(new CliProcessCommand { Command = command, Value = value });
    }

    [Fact]
    public async Task Weather_TheDefaultLocationIsASetting_ReadOnEveryCommand()
    {
        var (host, _) = await StartAsync(qd => qd.AddPlugin<WeatherPluginEntry>(new { defaultLocation = "Paris" }));
        var weather = (CliWeatherCommandProcessor)host.Services.GetRequiredService<ICliCommandRegistry>().FindProcessor("weather")!;
        Assert.Equal("weather", (await States(host)).Single().Name);
        Assert.Equal("Paris", CliWeatherCommandProcessor.GetLocation(new CliProcessCommand { Command = "weather" }, ReadFallback(host)));
        await SetAsync(host, "weather", "defaultLocation", "Oslo");
        Assert.Equal("Oslo", ReadFallback(host));
        Assert.NotNull(weather);
    }

    private static string ReadFallback(IHost host)
    {
        var provider = host.Services.GetServices<IQdConfigProvider>().OfType<QdStoredConfigProvider>().Single(p => p.Id == "weather");
        return CliWeatherCommandProcessor.Fallback(() => provider.Text("defaultLocation"));
    }

    [Fact]
    public async Task Aws_RegionProfileAndKeys_AreAppliedAtStartAndWhenChanged_TheKeysSecrets()
    {
        var (host, _) = await StartAsync(qd => qd.AddPlugin<AwsPluginEntry>(new { region = "eu-north-1" }));
        var aws = host.Services.GetServices<ICliCommandProcessor>().OfType<AwsCommandProcessor>().Single();
        Assert.Equal("eu-north-1", aws.ConfigService.GetConfigSummary()["Region"]);
        await SetAsync(host, "aws", "profile", "work");
        await SetAsync(host, "aws", "accessKeyId", "AKIAEXAMPLEKEY123");
        await SetAsync(host, "aws", "secretAccessKey", "s3cret");
        var summary = aws.ConfigService.GetConfigSummary();
        Assert.Equal(("work", "****"), (summary["Profile"], summary["Secret Access Key"]));
        Assert.StartsWith("AKIA", summary["Access Key ID"]);
        var view = await host.Services.GetRequiredService<IQdConfigService>().GetAsync("aws", new QdConfigContext(null, _ => true));
        var key = view.Sections.Single().Entries.Single(e => e.Key == "secretAccessKey");
        Assert.Equal((true, null, true), (key.Sensitive, key.Value, key.IsSet));
    }

    [Fact]
    public async Task Docs_ServesTheGuidesOfItsFolder_AtItsPath_WithoutTheHostsMiddleware()
    {
        var dir = TempDir();
        Directory.CreateDirectory(Path.Combine(dir, "plugin-data", "docs", "guides"));
        File.WriteAllText(Path.Combine(dir, "plugin-data", "docs", "guides", "start.md"), "---\ntitle: Start\n---\nHello {{ name }}");
        var (host, _) = await StartAsync(qd => qd.AddPlugin<DocsPluginEntry>(new { folder = "guides", basePath = "/help", name = "Acme" }), dir);
        var client = host.GetTestClient();
        var list = await client.GetStringAsync("/help/pages");
        Assert.Contains("start", list);
        Assert.Contains("Hello Acme", await client.GetStringAsync("/help/pages/start"));
        Assert.Contains("start", await Run(host, "docs"));
    }

    [Fact]
    public async Task Audit_KeepsTheLogInMemory_WithItsSizeASetting()
    {
        var (host, _) = await StartAsync(qd => qd.AddPlugin<AuditPluginEntry>(new { maxEntries = 250 }));
        var store = host.Services.GetRequiredKeyedService<IAuditStore>("Qodalis.Server.Plugin.Audit.InnerStore");
        Assert.Equal(250, Assert.IsType<InMemoryAuditStore>(store).MaxEntries);
        Assert.Contains(host.Services.GetRequiredService<Qodalis.Server.Models.QdInstalledPlugins>().All, p => p.Id == "Qodalis.Server.Plugin.Audit" && p.Source == "code");
    }

    [Fact]
    public async Task FileSystem_FoldersRequired_NeedsConfigurationUntilSet_ReadOnlyByDefault()
    {
        var root = TempDir();
        File.WriteAllText(Path.Combine(root, "a.txt"), "A");
        var (host, _) = await StartAsync(qd => qd.AddPlugin<FileSystemPluginEntry>());
        var state = (await States(host)).Single();
        Assert.Equal((QdServerPluginStatuses.NeedsConfiguration, "filesystem"), (state.Status, state.Name));
        Assert.Equal(["settings.roots"], state.Missing);
        var storage = host.Services.GetRequiredService<IFileStorageProvider>();
        await Assert.ThrowsAsync<FileStorageNotConfiguredError>(() => storage.ListAsync(root));

        var (configured, _) = await StartAsync(qd => qd.AddPlugin<FileSystemPluginEntry>(new { roots = new[] { root } }));
        var files = configured.Services.GetRequiredService<IFileStorageProvider>();
        Assert.Equal("A", await files.ReadFileAsync(Path.Combine(root, "a.txt")));
        await Assert.ThrowsAsync<FileStorageReadOnlyError>(() => files.WriteFileAsync(Path.Combine(root, "b.txt"), "B"));
        Assert.Equal(QdServerPluginStatuses.Loaded, (await States(configured)).Single().Status);
    }

    [Fact]
    public async Task JsonFile_WritableWhenReadOnlyIsOff_InThePluginsDataDir_AndOneStorageOnly()
    {
        var (host, dir) = await StartAsync(qd => qd.AddPlugin<JsonFilePluginEntry>(new { readOnly = false }));
        var files = host.Services.GetRequiredService<IFileStorageProvider>();
        await files.MkdirAsync("/docs");
        await files.WriteFileAsync("/docs/a.txt", "A");
        Assert.Equal("A", await files.ReadFileAsync("/docs/a.txt"));
        Assert.True(File.Exists(Path.Combine(dir, "plugin-data", "filesystem-json", "files.json")));

        var (two, _) = await StartAsync(qd =>
        {
            qd.AddPlugin<JsonFilePluginEntry>();
            qd.AddPlugin<SqlitePluginEntry>();
        });
        var states = await States(two);
        Assert.Equal(QdServerPluginStatuses.Loaded, states.Single(s => s.Name == "filesystem-json").Status);
        var sqlite = states.Single(s => s.Name == "filesystem-sqlite");
        Assert.Equal((QdServerPluginStatuses.Failed, "the filesystem storage is already set by the host or another plugin"), (sqlite.Status, sqlite.Error));
    }

    [Fact]
    public async Task Sqlite_AndS3_FromTheirSettings_S3NeedsABucket()
    {
        var (sqlite, dir) = await StartAsync(qd => qd.AddPlugin<SqlitePluginEntry>(new { readOnly = false }));
        var files = sqlite.Services.GetRequiredService<IFileStorageProvider>();
        await files.WriteFileAsync("/a.txt", "A");
        Assert.Equal("A", await files.ReadFileAsync("/a.txt"));
        Assert.True(File.Exists(Path.Combine(dir, "plugin-data", "filesystem-sqlite", "files.db")));

        var (s3, _) = await StartAsync(qd => qd.AddPlugin<S3PluginEntry>());
        var state = (await States(s3)).Single();
        Assert.Equal(["settings.bucket"], state.Missing);
        await Assert.ThrowsAsync<FileStorageNotConfiguredError>(() => s3.Services.GetRequiredService<IFileStorageProvider>().ListAsync("/"));
        var view = await s3.Services.GetRequiredService<IQdConfigService>().GetAsync("filesystem-s3", new QdConfigContext(null, _ => true));
        Assert.True(view.Sections.Single().Entries.Single(e => e.Key == "bucket").Required);
    }

    [Fact]
    public async Task DataExplorerSources_AddedOnceConfigured_TheDataExplorersRulesOnTheLaterOnes()
    {
        var (host, dir) = await StartAsync(qd =>
        {
            // The host's own source keeps its rules; the plugins' sources follow the data explorer entry's
            qd.AddDataExplorerProvider(new SqlDataExplorerProvider("Data Source=:memory:"), o => { o.Name = "host"; o.Description = "h"; o.ReadOnly = false; o.MaxRows = 5000; });
            qd.AddPlugin<SqlPluginEntry>(new { name = "local", readOnly = false });
            qd.AddPlugin<PostgresPluginEntry>();
            qd.AddPlugin<DataExplorerPluginEntry>(new { forceReadOnly = true, maxRows = 50, rateLimitQueries = 10 });
        });
        var states = await States(host);
        // The data explorer (Core) registers before its sources (Source), whatever order they were added in
        var providers = host.Services.GetServices<IQdConfigProvider>().Select(p => p.Id).Where(id => id.StartsWith("data-explorer", StringComparison.Ordinal));
        // The provider plugins have no settings of their own any more (they are source types): the postgres one loads and waits for a source on a connection
        Assert.Equal(["data-explorer", "data-explorer-sql", "data-explorer-postgres"], providers);
        var postgres = states.Single(s => s.Name == "data-explorer-postgres");
        Assert.Equal(QdServerPluginStatuses.Loaded, postgres.Status);

        var registry = host.Services.GetRequiredService<Qodalis.Server.Services.DataExplorerRegistry>();
        Assert.Equal(["host", "local"], registry.GetSources().Select(s => s.Name).Order());
        var local = registry.Get("local")!.Value.Options;
        Assert.Equal((true, 50, 10), (local.ReadOnly, local.MaxRows, local.RateLimit!.MaxQueries));
        var own = registry.Get("host")!.Value.Options;
        Assert.Equal((false, 5000, null), (own.ReadOnly, own.MaxRows, own.RateLimit));
    }

    [Fact]
    public async Task Jobs_AndItsDatabaseStorage_FromTheirEntries()
    {
        var (host, dir) = await StartAsync(qd =>
        {
            qd.AddPlugin<JobsPluginEntry>();
            qd.AddPlugin<JobsEfCorePluginEntry>(new { connectionString = "jobs.db" });
        });
        Assert.NotNull(host.Services.GetService<IQdJobScheduler>());
        Assert.IsType<EfCoreJobStorageProvider>(host.Services.GetRequiredService<Qodalis.Server.Abstractions.Jobs.IQdJobStorageProvider>());
        Assert.All(await States(host), s => Assert.Equal(QdServerPluginStatuses.Loaded, s.Status));

        // Without a connection (the server has no database of its own) it needs configuration and the jobs stay in memory
        var (own, _) = await StartAsync(qd =>
        {
            qd.AddPlugin<JobsPluginEntry>();
            qd.AddPlugin<JobsEfCorePluginEntry>();
        });
        Assert.IsNotType<EfCoreJobStorageProvider>(own.Services.GetRequiredService<Qodalis.Server.Abstractions.Jobs.IQdJobStorageProvider>());
        Assert.Equal(QdServerPluginStatuses.NeedsConfiguration, (await States(own)).Single(s => s.Name == "jobs-efcore").Status);

        // A connection that does not exist: the jobs stay in memory
        var (memory, _) = await StartAsync(qd =>
        {
            qd.AddPlugin<JobsPluginEntry>();
            qd.AddPlugin<JobsEfCorePluginEntry>(new { connection = "ghost" });
        });
        Assert.IsNotType<EfCoreJobStorageProvider>(memory.Services.GetRequiredService<Qodalis.Server.Abstractions.Jobs.IQdJobStorageProvider>());
        var storage = (await States(memory)).Single(s => s.Name == "jobs-efcore");
        Assert.Equal(QdServerPluginStatuses.NeedsConfiguration, storage.Status);
        Assert.Equal(["settings.connection (there is no connection ghost)"], storage.Missing);
    }

    [Fact]
    public async Task EfStores_ReadTheirConnectionAtStart_FromPluginSettingsJson_AfterASavedSetting()
    {
        var dir = TempDir();
        // Without a setting the store has no database (the server has none of its own)
        var (first, _) = await StartAsync(qd => qd.AddPlugin<AuditEfCorePluginEntry>(), dir);
        Assert.Null(first.Services.GetService<IAuditStore>());
        Assert.Equal(QdServerPluginStatuses.NeedsConfiguration, (await States(first)).Single().Status);
        await SetAsync(first, "audit-efcore", "connection", "none");
        Assert.Contains("audit-efcore", File.ReadAllText(Path.Combine(dir, QdServerPlugins.SettingsFile)));
        // none is what the store did with nothing configured: its own SQLite file when it has one (it has none yet: it still needs configuration)
        Directory.CreateDirectory(Path.Combine(dir, "plugin-data", "audit-efcore"));
        File.WriteAllBytes(Path.Combine(dir, "plugin-data", "audit-efcore", "audit.db"), []);

        var (next, _) = await StartAsync(qd => qd.AddPlugin<AuditEfCorePluginEntry>(), dir);
        // The store alone: the audit plugin (not added here) would wrap it and serve it
        Assert.IsType<EfCoreAuditStore>(next.Services.GetRequiredService<IAuditStore>());
        Assert.Equal(QdServerPluginStatuses.Loaded, (await States(next)).Single().Status);
    }

    /// <summary>
    /// The audit plugin's assembly loaded again in a context of its own, as a plugin installed from the marketplace loads
    /// the copy its folder carries (audit next to audit-efcore, or the users plugin's).
    /// </summary>
    private sealed class IsolatedAuditContext() : System.Runtime.Loader.AssemblyLoadContext("isolated-audit", isCollectible: true)
    {
        public System.Reflection.Assembly Audit { get; private set; } = null!;

        public IsolatedAuditContext Load()
        {
            Audit = LoadFromAssemblyPath(Path.Combine(AppContext.BaseDirectory, "Qodalis.Server.Plugin.Audit.dll"));
            Assert.NotSame(typeof(AuditPluginEntry).Assembly, Audit);
            return this;
        }

        protected override System.Reflection.Assembly? Load(System.Reflection.AssemblyName assemblyName) => null;

        public IQdPluginEntry Entry() => (IQdPluginEntry)Activator.CreateInstance(Audit.GetType(typeof(AuditPluginEntry).FullName!, throwOnError: true)!)!;

        public void AddAudit(QdBuilder qd) =>
            Audit.GetType(typeof(Qodalis.Server.Plugin.Audit.Extensions.QdBuilderAuditExtensions).FullName!, throwOnError: true)!
                .GetMethod(nameof(Qodalis.Server.Plugin.Audit.Extensions.QdBuilderAuditExtensions.AddAudit))!.Invoke(null, [qd]);
    }

    [Fact]
    public async Task AuditFromTheMarketplace_WithAuditEfCore_ServesTheLogOnce_FromTheDatabase()
    {
        // audit-efcore only provides the store: the audit plugin's copy (another load context) adds the routes, once.
        // Each from its own copy, both used to add them (500: the request matched multiple endpoints).
        var isolated = new IsolatedAuditContext().Load();
        var (host, _) = await StartAsync(qd =>
        {
            qd.AddPlugin(isolated.Entry());
            qd.AddPlugin<AuditEfCorePluginEntry>(new { connectionString = "audit.db" });
        });
        Assert.All(await States(host), s => Assert.Equal(QdServerPluginStatuses.Loaded, s.Status));
        Assert.IsType<EfCoreAuditStore>(host.Services.GetRequiredKeyedService<IAuditStore>("Qodalis.Server.Plugin.Audit.InnerStore"));
        await host.Services.GetRequiredService<IAuditStore>().LogAsync(new AuditEntry { Event = "note", Username = "alice", Timestamp = 1 });

        var response = await host.GetTestClient().GetAsync("/api/v1/qd/audit");

        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("alice", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task AuditEfCore_BeforeTheMarketplaceAudit_IsWrappedOnce()
    {
        // The other order: the audit plugin's copy wraps the store audit-efcore set. Each copy used to take the other's
        // wrapper for the store and wrap it again under the same key: the wrapper resolved itself and the request hung.
        var isolated = new IsolatedAuditContext().Load();
        var (host, _) = await StartAsync(qd =>
        {
            qd.AddPlugin<AuditEfCorePluginEntry>(new { connectionString = "audit.db" });
            qd.AddPlugin(isolated.Entry());
        });

        // Off the test's thread: a wrapper resolving itself never returns
        var (inner, response) = await Task.Run(async () =>
            (host.Services.GetRequiredKeyedService<IAuditStore>("Qodalis.Server.Plugin.Audit.InnerStore"),
                await host.GetTestClient().GetAsync("/api/v1/qd/audit"))).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.IsType<EfCoreAuditStore>(inner);
        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task AuditInCode_WithAuditEfCore_InEitherOrder_KeepsTheDatabaseStore()
    {
        var (before, _) = await StartAsync(qd =>
        {
            qd.AddAudit();
            qd.AddPlugin<AuditEfCorePluginEntry>(new { connectionString = "audit.db" });
        });
        var (after, _) = await StartAsync(qd =>
        {
            qd.AddPlugin<AuditEfCorePluginEntry>(new { connectionString = "audit.db" });
            qd.AddPlugin<AuditPluginEntry>();
        });
        foreach (var host in new[] { before, after })
        {
            Assert.IsType<EfCoreAuditStore>(QdEventAuditStore.Unwrap(host.Services.GetRequiredService<IAuditStore>()));
            Assert.Equal(System.Net.HttpStatusCode.OK, (await host.GetTestClient().GetAsync("/api/v1/qd/audit")).StatusCode);
        }
    }

    [Fact]
    public async Task TwoCopiesOfTheAuditPlugin_AddTheRoutesOnce()
    {
        // The users plugin from the marketplace adds the audit plugin from its own copy, next to the audit plugin's
        var isolated = new IsolatedAuditContext().Load();
        var (host, _) = await StartAsync(qd =>
        {
            qd.AddAudit();
            isolated.AddAudit(qd);
        });

        Assert.Equal(System.Net.HttpStatusCode.OK, (await host.GetTestClient().GetAsync("/api/v1/qd/audit")).StatusCode);
    }

    [Fact]
    public async Task AnEfStoreWhoseProviderIsNotInstalled_Fails_AndTheServerStarts()
    {
        // The mssql provider (Microsoft.EntityFrameworkCore.SqlServer) is not referenced (the postgres one is, for the PostgreSQL test mode): the plugin fails while it
        // registers, instead of the server's start failing when the store is first resolved
        var (host, _) = await StartAsync(qd => qd.AddPlugin<AuditEfCorePluginEntry>(new { dialect = "mssql", connectionString = "Server=localhost" }));
        var state = (await States(host)).Single();
        Assert.Equal(QdServerPluginStatuses.Failed, state.Status);
        Assert.StartsWith("the mssql provider is not installed", state.Error);
        Assert.Contains("install the database-mssql plugin", state.Error);
        Assert.Null(host.Services.GetService<IAuditStore>());
        // Its settings stay, so the dialect can be corrected before the next restart
        Assert.Equal("audit-efcore", state.Settings);
        await SetAsync(host, "audit-efcore", "connection", "none");

        Assert.Throws<InvalidOperationException>(() => QdEfDialects.EnsureInstalled("mssql"));
        Assert.Throws<InvalidOperationException>(() => QdEfDialects.EnsureInstalled("oracle"));
        QdEfDialects.EnsureInstalled("sqlite");
    }

    /// <summary>A driver plugin of the dialect the tests have (sqlite), as database-postgres and database-mssql are.</summary>
    [QdPlugin(typeof(SqliteDriverEntry), Id = "database-sqlite", Order = QdPluginOrder.Driver)]
    public sealed class SqliteDriverEntry() : QdDatabaseDriverPluginEntry("sqlite", "SQLite", "Microsoft.Data.Sqlite", "Microsoft.EntityFrameworkCore.Sqlite");

    public sealed class BrokenDriverEntry() : QdDatabaseDriverPluginEntry("postgres", "PostgreSQL", "Acme.Nowhere");

    [Fact]
    public async Task ADriverWithoutAConnection_NeedsConfiguration_ItsDialectStillRegistered()
    {
        QdBuilder? builder = null;
        var (host, _) = await StartAsync(qd =>
        {
            builder = qd;
            qd.AddPlugin<SqliteDriverEntry>(id: "database-sqlite");
        });
        var state = (await States(host)).Single();
        Assert.Equal((QdServerPluginStatuses.NeedsConfiguration, "database-sqlite"), (state.Status, state.Settings));
        Assert.Equal(["settings.connection"], state.Missing);
        // Its driver serves the stores that set a connection of their own
        var driver = builder!.DatabaseDrivers.Find("sqlite")!;
        Assert.Equal(("database-sqlite", null), (driver.Plugin, driver.ConnectionString));
        Assert.Null(builder.DatabaseDrivers.ConnectionString("sqlite"));
        Assert.Null(builder.DatabaseDrivers.Find("postgres"));
    }

    [Fact]
    public async Task TheDatabasesPlugin_AndTheEfStores_UseTheDriversConnection_UnlessTheySetTheirOwn()
    {
        var dir = TempDir();
        var shared = Path.Combine(dir, "shared.db");
        var own = Path.Combine(dir, "own.db");
        QdBuilder? builder = null;
        var (host, _) = await StartAsync(qd =>
        {
            builder = qd;
            // Added last: the order (Driver) still runs it first; the old dialect without a string is the driver plugin's connection
            qd.AddPlugin<AuditEfCorePluginEntry>(new { dialect = "sqlite" });
            qd.AddPlugin<JobsPluginEntry>();
            qd.AddPlugin<JobsEfCorePluginEntry>(new { connectionString = own });
            qd.AddPlugin<DatabasesPluginEntry>(new { dialect = "sqlite" });
            qd.AddPlugin<SqliteDriverEntry>(new { connectionString = $"Data Source={shared}" }, "database-sqlite");
        }, dir);
        Assert.All(await States(host), s => Assert.Equal(QdServerPluginStatuses.Loaded, s.Status));
        var providers = host.Services.GetServices<IQdConfigProvider>().Select(p => p.Id).ToList();
        Assert.True(providers.IndexOf("database-sqlite") < providers.IndexOf("audit-efcore"));
        var driver = builder!.DatabaseDrivers.Find("sqlite")!;
        Assert.Equal(("database-sqlite", $"Data Source={shared}"), (driver.Plugin, driver.ConnectionString));

        // The audit store keeps its entries in the driver's database, the jobs store in its own
        Assert.IsType<EfCoreAuditStore>(host.Services.GetRequiredService<IAuditStore>());
        Assert.Equal(System.Net.HttpStatusCode.OK, (await host.GetTestClient().GetAsync("/api/v1/qd/databases")).StatusCode);
        var main = host.Services.GetRequiredService<QdDatabases>().Require("main");
        Assert.NotNull(await main.StatusAsync());
        Assert.True(File.Exists(shared));
        Assert.True(File.Exists(own));
    }

    [Fact]
    public async Task AStoreOfADialectWithADriverPlugin_WithoutAnyConnection_NeedsTheirOne()
    {
        var (host, _) = await StartAsync(qd =>
        {
            qd.AddPlugin<AuditEfCorePluginEntry>(new { dialect = "postgres" });
            qd.AddPlugin<DatabasesPluginEntry>(new { dialect = "mssql" });
            qd.AddPlugin<JobsPluginEntry>();
            qd.AddPlugin<JobsEfCorePluginEntry>();
        });
        var states = await States(host);
        Assert.All(states.Where(s => s.Name is not "jobs"), s => Assert.Equal(QdServerPluginStatuses.NeedsConfiguration, s.Status));
        Assert.Equal(["settings.connectionString or the database-postgres plugin's connection"], states.Single(s => s.Name == "audit-efcore").Missing);
        Assert.Equal(["settings.connectionString or the database-mssql plugin's connection"], states.Single(s => s.Name == "databases").Missing);
        // A store without any old value has no database either
        Assert.Equal(["settings.connection"], states.Single(s => s.Name == "jobs-efcore").Missing);
        Assert.Null(host.Services.GetService<IAuditStore>());
    }

    [Fact]
    public async Task ADriverMissingAnAssembly_Fails_WithIt()
    {
        var (host, _) = await StartAsync(qd => qd.AddPlugin<BrokenDriverEntry>(new { connectionString = "Host=localhost" }, "database-postgres"));
        var state = (await States(host)).Single();
        Assert.Equal(QdServerPluginStatuses.Failed, state.Status);
        Assert.Equal("the postgres driver is incomplete: Acme.Nowhere is missing (reinstall the database-postgres plugin)", state.Error);
    }

    [Fact]
    public async Task APluginAssemblyTheHostOnlyReferences_RoutesNothing()
    {
        // The host references Qodalis.Server.Plugin.Databases (a dependency of the EF Core stores) without adding the
        // databases plugin: its API is a missing route (404), not a controller without its services (500)
        var (host, _) = await StartAsync(_ => { });
        var client = host.GetTestClient();
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await client.GetAsync("/api/v1/qd/databases")).StatusCode);
        var (withDatabases, _) = await StartAsync(qd => qd.AddPlugin<DatabasesPluginEntry>(new { dialect = "sqlite", connectionString = "main.db" }));
        Assert.Equal(System.Net.HttpStatusCode.OK, (await withDatabases.GetTestClient().GetAsync("/api/v1/qd/databases")).StatusCode);
    }

    [Fact]
    public async Task TheFilesystemApiTurnedOff_AnswersAMissingRoute()
    {
        // 404 without "error": the Console's Files page then says the filesystem plugin is not installed
        var (host, _) = await StartAsync(_ => { });
        var res = await host.GetTestClient().GetAsync("/api/qd/fs/ls?path=/");
        Assert.Equal(System.Net.HttpStatusCode.NotFound, res.StatusCode);
        var body = JsonNode.Parse(await res.Content.ReadAsStringAsync())!.AsObject();
        Assert.False(body.ContainsKey("error"));
        Assert.Equal("FS_DISABLED", body["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task ConfigStores_BecomeTheDefaultStore_TheirOwnSettingsStayInTheFile()
    {
        var dir = TempDir();
        var (host, _) = await StartAsync(qd =>
        {
            qd.AddPlugin<ConfigEfCorePluginEntry>(new { connectionString = "config.db" });
            qd.AddPlugin<WeatherPluginEntry>();
        }, dir);
        Assert.IsType<EfCoreConfigStore>(host.Services.GetRequiredService<QdConfigRegistry>().DefaultStore);
        await SetAsync(host, "weather", "defaultLocation", "Rome");
        Assert.False(File.Exists(Path.Combine(dir, QdServerPlugins.SettingsFile)) &&
            File.ReadAllText(Path.Combine(dir, QdServerPlugins.SettingsFile)).Contains("Rome"));
        var (again, _) = await StartAsync(qd =>
        {
            qd.AddPlugin<ConfigEfCorePluginEntry>(new { connectionString = "config.db" });
            qd.AddPlugin<WeatherPluginEntry>();
        }, dir);
        var weather = again.Services.GetServices<IQdConfigProvider>().OfType<QdStoredConfigProvider>().Single(p => p.Id == "weather");
        Assert.Equal("Rome", weather.Text("defaultLocation"));

        var (redis, _) = await StartAsync(qd => qd.AddPlugin<RedisConfigPluginEntry>());
        Assert.IsType<InMemoryConfigStore>(redis.Services.GetRequiredService<QdConfigRegistry>().DefaultStore);
        Assert.Equal(["settings.url"], (await States(redis)).Single().Missing);
    }

    [Fact]
    public async Task Users_ProtectsTheServerFromTheFirstRequest_PublicApiAndPortalNeedWhatTheyBuildOn()
    {
        var (alone, _) = await StartAsync(qd =>
        {
            qd.AddPlugin<PublicApiPluginEntry>();
            qd.AddPlugin<PortalPluginEntry>();
        });
        var states = await States(alone);
        Assert.Equal(["users plugin"], states.Single(s => s.Name == "public-api").Missing);
        Assert.Equal(["docs or public-api plugin"], states.Single(s => s.Name == "portal").Missing);
        Assert.All(states, s => Assert.Equal(QdServerPluginStatuses.NeedsConfiguration, s.Status));

        var (host, _) = await StartAsync(qd =>
        {
            qd.AddPlugin<PortalPluginEntry>();
            qd.AddPlugin<PublicApiPluginEntry>(new { requestsPerDay = 100 });
            qd.AddPlugin<UsersPluginEntry>(new { defaultAdminPassword = "root-password-1" });
            qd.AddPlugin<DocsPluginEntry>();
        });
        states = await States(host);
        Assert.All(states, s => Assert.Equal(QdServerPluginStatuses.Loaded, s.Status));
        var client = host.GetTestClient();
        Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/qd/commands")).StatusCode);
        Assert.True(host.Services.GetRequiredService<Qodalis.Server.Security.QdServerOptions>().RequireAuthentication);
        Assert.Equal("users-plugin", states.Single(s => s.Name == "users").Settings);
        Assert.Equal(System.Net.HttpStatusCode.OK, (await client.GetAsync("/qd/api/openapi.json")).StatusCode);
    }

    [Fact]
    public async Task Databases_FromItsSettings_WithTheDriverOfItsDialect_AndLogsSeqNeedsAUrl()
    {
        var (host, dir) = await StartAsync(qd =>
        {
            qd.AddPlugin<DatabasesPluginEntry>(new { dialect = "sqlite", connectionString = "app.db", migrationsFolder = "migrations" });
            qd.AddPlugin<SeqLogsPluginEntry>();
        });
        var databases = host.Services.GetRequiredService<QdDatabases>();
        var main = (await databases.OverviewAsync()).Single();
        Assert.Equal(("main", "sqlite"), (main.Name, main.Dialect));
        Assert.True(Directory.Exists(Path.Combine(dir, "plugin-data", "databases", "migrations")));
        var states = await States(host);
        Assert.Equal(QdServerPluginStatuses.Loaded, states.Single(s => s.Name == "databases").Status);
        Assert.Equal(["settings.serverUrl"], states.Single(s => s.Name == "logs-seq").Missing);
        Assert.Throws<InvalidOperationException>(() => QdDbConnections.Create("oracle", "x"));
    }

    [Fact]
    public async Task FileSystemEfCore_KeepsFilesInItsDatabase()
    {
        var (host, dir) = await StartAsync(qd => qd.AddPlugin<FileSystemEfCorePluginEntry>(new { connectionString = "files.db", readOnly = false }));
        var files = host.Services.GetRequiredService<IFileStorageProvider>();
        await files.WriteFileAsync("/a.txt", "A");
        Assert.Equal("A", await files.ReadFileAsync("/a.txt"));
        Assert.True(File.Exists(Path.Combine(dir, "plugin-data", "filesystem-efcore", "files.db")));
    }
}
