using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using MySqlConnector;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Config;
using Qodalis.Server.Plugin.Config.EfCore;
using Qodalis.Server.Plugin.Databases.EfCore;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests.Config;

/// <summary>A store that does not describe itself (a custom store named after its class).</summary>
internal sealed class VaultConfigStore(string source = QdConfigSources.Database) : IQdConfigStore
{
    private readonly InMemoryConfigStore _inner = new();

    public string Source { get; } = source;

    public Task<QdConfigStoredSection> ReadAsync(string provider, string section, CancellationToken cancellationToken = default) =>
        _inner.ReadAsync(provider, section, cancellationToken);

    public Task<QdConfigStoredSection> WriteAsync(string provider, string section, IReadOnlyDictionary<string, JsonNode?> changes,
        long? expectedVersion = null, CancellationToken cancellationToken = default) =>
        _inner.WriteAsync(provider, section, changes, expectedVersion, cancellationToken);
}

/// <summary>A store with its own description.</summary>
internal sealed class RedisLikeConfigStore : IQdConfigStore
{
    private readonly InMemoryConfigStore _inner = new();

    public string Source => QdConfigSources.Database;

    public QdConfigStoreDescription? Describe() =>
        new() { Kind = QdConfigStoreKinds.Database, Title = "Redis", Detail = "db 3", Persistent = true };

    public Task<QdConfigStoredSection> ReadAsync(string provider, string section, CancellationToken cancellationToken = default) =>
        _inner.ReadAsync(provider, section, cancellationToken);

    public Task<QdConfigStoredSection> WriteAsync(string provider, string section, IReadOnlyDictionary<string, JsonNode?> changes,
        long? expectedVersion = null, CancellationToken cancellationToken = default) =>
        _inner.WriteAsync(provider, section, changes, expectedVersion, cancellationToken);
}

/// <summary>
/// Config stores describe themselves (memory, JSON file relative or by name, database by provider, name and table with
/// credentials and connection strings never shown, custom stores), and providers say where their settings come from.
/// </summary>
public sealed class ConfigStoreDescriptionTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("qd-config-describe-").FullName;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, true);
    }

    private static string Json(QdConfigStoreDescription d) => JsonSerializer.Serialize(d);

    [Fact]
    public void InMemory_DescribesItself_LostOnRestart()
    {
        var d = QdConfigStoreHelpers.Describe(new InMemoryConfigStore());
        Assert.Equal("{\"kind\":\"memory\",\"title\":\"In memory\",\"detail\":\"\",\"persistent\":false}", Json(d));
        Assert.Equal("In memory, changes are lost on restart", QdConfigStoreHelpers.DescribeLine(d));
    }

    [Fact]
    public void AStoreWithoutADescription_IsACustomStoreNamedAfterItsClass_PersistentUnlessRuntime()
    {
        Assert.Equal("{\"kind\":\"custom\",\"title\":\"Custom store\",\"detail\":\"VaultConfigStore\",\"persistent\":true}",
            Json(QdConfigStoreHelpers.Describe(new VaultConfigStore())));
        Assert.False(QdConfigStoreHelpers.Describe(new VaultConfigStore(QdConfigSources.Runtime)).Persistent);
        Assert.Equal("Custom store (VaultConfigStore), kept across restarts",
            QdConfigStoreHelpers.DescribeLine(QdConfigStoreHelpers.Describe(new VaultConfigStore())));
    }

    [Fact]
    public void ACustomDescription_IsUsedAsGiven()
    {
        Assert.Equal("Redis (db 3), kept across restarts", QdConfigStoreHelpers.DescribeLine(QdConfigStoreHelpers.Describe(new RedisLikeConfigStore())));
    }

    [Fact]
    public void JsonFile_ByThePathRelativeToTheApp_OrTheFileNameOnlyOutsideIt()
    {
        Assert.Equal("{\"kind\":\"file\",\"title\":\"JSON file\",\"detail\":\"qd-demo-config.json\",\"persistent\":true}",
            Json(new JsonFileConfigStore(Path.Combine(_dir, "qd-demo-config.json")).Describe()!));
        Assert.Equal("data/config.json",
            new JsonFileConfigStore(Path.Combine(Directory.GetCurrentDirectory(), "data", "config.json")).Describe()!.Detail);
        Assert.Equal("qd-demo-config.json", new JsonFileConfigStore("qd-demo-config.json").Describe()!.Detail);
        Assert.Equal("JSON file (qd-demo-config.json), kept across restarts",
            QdConfigStoreHelpers.DescribeLine(new JsonFileConfigStore(Path.Combine(_dir, "qd-demo-config.json")).Describe()!));
    }

    [Fact]
    public void EfCore_ByProviderDatabaseAndTable_NeverTheConnectionString()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        Assert.Equal("{\"kind\":\"database\",\"title\":\"Database\",\"detail\":\"SQLite, table QdConfig\",\"persistent\":true}",
            Json(EfCoreConfigStoreTests.Create(connection).Describe()!));

        // A SQLite file by its name only, with the prefixed table
        var file = Path.Combine(_dir, "qd.db");
        var prefixed = QdEfTables.Resolve(new Qodalis.Server.Abstractions.Helpers.QdTableNameOptions { TablePrefix = "App" },
            new Dictionary<string, string> { ["Config"] = "QdConfig" });
        var options = new DbContextOptionsBuilder<ConfigStorageDbContext>().UseSqlite($"Data Source={file}").UseQdTables(prefixed).Options;
        var named = new EfCoreConfigStore(new SqliteContextFactory<ConfigStorageDbContext>(options, o => new ConfigStorageDbContext(o)));
        var detail = named.Describe()!.Detail;
        Assert.Equal("SQLite database qd.db, table AppConfig", detail);
        Assert.DoesNotContain(_dir, detail);
    }

    [Fact]
    public void EfCore_DatabaseNames_FromTheConnection_CredentialsNeverShown()
    {
        using var sqlServer = new SqlConnection("Server=db.internal,1433;Database=qd;User Id=sa;Password=s3cr3t;TrustServerCertificate=true");
        Assert.Equal("qd", EfCoreConfigStore.DatabaseName(sqlServer));
        using var mysql = new MySqlConnection("Server=db.internal;Database=shop;User=root;Password=s3cr3t");
        Assert.Equal("shop", EfCoreConfigStore.DatabaseName(mysql));
        using var memory = new SqliteConnection("Data Source=:memory:");
        Assert.Null(EfCoreConfigStore.DatabaseName(memory));
        Assert.Equal(("SQL Server", "PostgreSQL", "MySQL", "SQLite", "In-memory database"),
            (EfCoreConfigStore.ProviderTitle("Microsoft.EntityFrameworkCore.SqlServer"), EfCoreConfigStore.ProviderTitle("Npgsql.EntityFrameworkCore.PostgreSQL"),
             EfCoreConfigStore.ProviderTitle("Pomelo.EntityFrameworkCore.MySql"), EfCoreConfigStore.ProviderTitle("Microsoft.EntityFrameworkCore.Sqlite"),
             EfCoreConfigStore.ProviderTitle("Microsoft.EntityFrameworkCore.InMemory")));
    }

    [Fact]
    public void EfCore_ANonRelationalProvider_IsDescribedWithoutADatabaseName()
    {
        var options = new DbContextOptionsBuilder<ConfigStorageDbContext>().UseInMemoryDatabase("qd-describe").Options;
        var store = new EfCoreConfigStore(new SqliteContextFactory<ConfigStorageDbContext>(options, o => new ConfigStorageDbContext(o)));
        var d = store.Describe()!;
        Assert.Equal(("database", true), (d.Kind, d.Persistent));
        Assert.StartsWith("In-memory database, table ", d.Detail);
    }

    [Fact]
    public void ProviderStorage_ItsOwn_ElseCustomSavedOrReadByTheProvider()
    {
        Assert.Equal("{\"kind\":\"store\",\"description\":\"Changes are saved to its config store\",\"sources\":[]}",
            JsonSerializer.Serialize(QdConfigViews.Storage(ConfigApi.Billing())));
        Assert.Equal("{\"kind\":\"runtime\",\"description\":\"Read from the running server process\",\"sources\":[]}",
            JsonSerializer.Serialize(QdConfigViews.Storage(new QdServerConfigProvider())));
        Assert.Equal("{\"kind\":\"options\",\"description\":\"Server options and environment variables\",\"sources\":[\"Server options\",\"Environment variables\"]}",
            JsonSerializer.Serialize(QdConfigViews.Storage(new QdHostConfigProvider(() => []))));
        Assert.Equal(("custom", "Read by the provider"), StorageOf(new PlainProvider()));
        Assert.Equal(("custom", "Saved by the provider"), StorageOf(new PlainWriter()));
    }

    private static (string, string) StorageOf(IQdConfigProvider provider)
    {
        var s = QdConfigViews.Storage(provider);
        return (s.Kind, s.Description);
    }

    [Fact]
    public void HostStorage_ListsTheConfigurationSourcesInOrder_FileNamesOnly()
    {
        var app = Path.Combine(_dir, "app");
        Directory.CreateDirectory(app);
        var secrets = Path.Combine(_dir, "usersecrets", "0f3c");
        Directory.CreateDirectory(secrets);
        var root = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["contentRoot"] = app })
            .AddEnvironmentVariables("DOTNET_")
            .AddJsonFile(Path.Combine(app, "appsettings.json"), optional: true)
            .AddJsonFile(Path.Combine(app, "appsettings.Development.json"), optional: true)
            .AddJsonFile(Path.Combine(secrets, "secrets.json"), optional: true)
            .AddEnvironmentVariables()
            .AddCommandLine(["--Qd:Mode=demo"])
            .Build();
        var storage = QdConfigViews.Storage(new QdHostConfigProvider(() => [], root));
        Assert.Equal("configuration", storage.Kind);
        Assert.Equal(["Server options", "appsettings.json", "appsettings.Development.json", "User secrets", "Environment variables", "Command line"],
            storage.Sources);
        Assert.DoesNotContain(storage.Sources, s => s.Contains(_dir, StringComparison.Ordinal));

        // A chained configuration is expanded
        var chained = new ConfigurationBuilder().AddConfiguration(root).AddJsonFile(Path.Combine(app, "extra.json"), optional: true).Build();
        Assert.Equal(["appsettings.json", "appsettings.Development.json", "User secrets", "Environment variables", "Command line", "extra.json"],
            QdHostConfigProvider.ConfigurationSources(chained));
    }

    private sealed class PlainProvider : IQdConfigProvider
    {
        public string Id => "plain";
        public string Title => "Plain";

        public Task<IReadOnlyList<QdConfigSection>> GetSectionsAsync(QdConfigContext context, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<QdConfigSection>>([]);
    }

    private sealed class PlainWriter : IQdConfigProvider, IQdConfigWriter
    {
        public string Id => "writer";
        public string Title => "Writer";

        public Task<IReadOnlyList<QdConfigSection>> GetSectionsAsync(QdConfigContext context, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<QdConfigSection>>([]);

        public Task<IReadOnlyDictionary<string, string>> ValidateAsync(string sectionId, IReadOnlyDictionary<string, JsonNode?> changes,
            QdConfigContext context, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>());

        public Task<QdConfigUpdateResult> UpdateAsync(string sectionId, IReadOnlyDictionary<string, JsonNode?> changes,
            string? expectedVersion, QdConfigContext context, CancellationToken cancellationToken = default) =>
            Task.FromResult(new QdConfigUpdateResult());
    }
}
