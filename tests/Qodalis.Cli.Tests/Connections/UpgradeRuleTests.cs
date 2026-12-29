using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Qodalis.Cli.Abstractions.Config;
using Qodalis.Cli.Abstractions.Connections;
using Qodalis.Cli.Connections;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Plugin.Cache.Redis;
using Qodalis.Cli.Plugin.Databases;
using Qodalis.Cli.Plugin.Databases.EfCore;
using Qodalis.Cli.Plugin.Events.RabbitMq;
using Qodalis.Cli.Plugins;
using Qodalis.Cli.Tests.Helpers;
using Qodalis.Cli.Tests.Secrets;
using static Qodalis.Cli.Tests.Connections.PluginConnectionsSupport;

namespace Qodalis.Cli.Tests.Connections;

/// <summary>The rule "the upgrade keeps every install where it was" (spec 2x): the wording of none, the upgrade record, the settle step, a database added in code.</summary>
[Collection(ProcessEnvironment.Collection)]
public sealed class UpgradeRuleTests
{
    [Fact]
    public void EveryPluginSettingThatTakesAConnection_OffersNoneWithItsOwnWording()
    {
        var settings = CliEfPluginEntries.DatabaseSettings("x.db")
            .Concat(new FakePostgresDriverEntry().Settings)
            .Concat(DatabasesPluginEntry.Settings)
            .Concat(CacheRedisPluginEntry.Settings)
            .Concat(EventsRabbitMqPluginEntry.Settings)
            .Where(s => s.Type == CliConfigEntryTypes.Connection).ToList();
        Assert.True(settings.Count >= 6);
        foreach (var setting in settings)
        {
            Assert.True(setting.Connection!.Optional == true, setting.Key);
            Assert.StartsWith("None", setting.Connection.NoneLabel ?? "", StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task AStoredConnectionWithTheNameOfADatabaseAddedInCode_IsRefusedWithExists()
    {
        using var dir = new SecretsTempDir();
        await using var run = await StartAsync(dir.Path, "databases", cli =>
            cli.AddDatabases(d => d.AddDatabase("app", db => db.UseConnection(_ => new SqliteConnection("Data Source=:memory:")))));
        var connections = run.Builder.Connections!;
        Assert.Equal(CliConnectionOrigins.Code, connections.Get("app")!.Origin);
        var error = await ConnectionsTestRig.ErrorOf(() => connections.CreateAsync(new CliConnectionInput { Name = "app", Type = "sqlite", Settings = new JsonObject { ["file"] = Path.Combine(dir.Path, "x.db") } }));
        Assert.Equal("exists", error.Code);
        Assert.Equal(CliConnectionOrigins.Code, connections.Get("app")!.Origin);
    }

    private static readonly CliConnectionLegacy DbLegacy = new() { From = "connectionString", TypeFrom = "dialect", NameFrom = "name", NameDefault = "main", TypeDefault = "postgres" };

    private static List<CliConfigSectionDefinition> Db() =>
        [new() { Id = "settings", Settings = [new() { Key = "connection", Type = CliConfigEntryTypes.Connection, Connection = new CliConfigConnectionDeclaration { Kind = "sql", Legacy = DbLegacy } }] }];

    private static async Task<(CliStoredConfigProvider Provider, InMemoryConfigStore Store)> OldDatabasesAsync()
    {
        var store = new InMemoryConfigStore();
        await store.WriteAsync("databases", "settings", new Dictionary<string, JsonNode?> { ["name"] = "main", ["dialect"] = "postgres", ["connectionString"] = "postgres://h/d" }, null);
        var provider = new CliStoredConfigProvider(new CliStoredConfigProviderOptions { Id = "databases", Title = "databases", Sections = Db() });
        await provider.AttachStoreAsync(store);
        return (provider, store);
    }

    private static CliUpgradeArgs ArgsOf(ConnectionsTestRig rig, CliStoredConfigProvider provider, bool existed = true) =>
        new()
        {
            PluginId = "databases", Provider = provider, Sections = Db(), Connections = rig.Connections, Secrets = rig.Secrets, DataDir = Path.Combine(rig.Dir.Path, "plugin-data"),
            Logger = new LevelLogger(), Existed = existed,
        };

    private static JsonObject Record(ConnectionsTestRig rig) => (JsonObject)JsonNode.Parse(File.ReadAllText(rig.Dir.File("connections.json")))!;

    [Fact]
    public async Task TheUpgradeRecordHasFormat2_AndARecordOfTheFirstFormatIsReadAsEmpty()
    {
        using var rig = await ConnectionsTestRig.StartAsync();
        var (provider, _) = await OldDatabasesAsync();
        Assert.True(await CliConnectionUpgrade.RunAsync(ArgsOf(rig, provider)));
        await rig.Connections.SettleUpgradeAsync();
        var upgraded = Record(rig)["upgraded"]!.AsArray().Select(x => x!.GetValue<string>()).ToList();
        Assert.Equal("format:2", upgraded[0]);
        Assert.Contains("databases", upgraded);
        Assert.Equal(["databases"], rig.Connections.Upgraded());

        // A record written before the format entry existed: a development install upgrades again
        using var old = new SecretsTempDir();
        File.WriteAllText(old.File("connections.json"), new JsonObject { ["format"] = 1, ["items"] = new JsonArray(), ["defaults"] = new JsonObject(), ["upgraded"] = new JsonArray("databases", "cache-redis") }.ToJsonString());
        var service = new CliConnections(new CliConnectionsOptions { Store = new JsonFileConnectionStore(old.File("connections.json")), Secrets = rig.Secrets, Logger = new SecretsTestLogger(), DataDir = old.Path });
        await service.StartAsync();
        Assert.Empty(service.Upgraded());
        service.Stop();
    }

    [Fact]
    public async Task TheUpgradeCreatesItsConnectionsWithoutADefault_TheSettleStepGivesTheKindItsFirstCreatedOne_RecordedAndRepeatedAfterAStop()
    {
        using var rig = await ConnectionsTestRig.StartAsync();
        var (provider, _) = await OldDatabasesAsync();
        await CliConnectionUpgrade.RunAsync(ArgsOf(rig, provider));
        Assert.Equal("main", rig.Connections.Get("main")!.Name);
        Assert.Null(rig.Connections.DefaultOf("sql"));

        // The start stopped before the settle step: the next start settles (the record has no `settled` yet)
        rig.Connections.Stop();
        var again = new CliConnections(new CliConnectionsOptions { Store = new JsonFileConnectionStore(rig.Dir.File("connections.json")), Secrets = rig.Secrets, Logger = new SecretsTestLogger(), DataDir = rig.Dir.Path });
        await again.StartAsync();
        Assert.Null(again.DefaultOf("sql"));
        await again.SettleUpgradeAsync();
        Assert.Equal("main", again.DefaultOf("sql")!.Name);
        Assert.Contains("settled", Record(rig)["upgraded"]!.AsArray().Select(x => x!.GetValue<string>()));
        again.Stop();

        // Recorded: a later start does not choose again (an administrator who removed the default is not overruled)
        var third = new CliConnections(new CliConnectionsOptions { Store = new JsonFileConnectionStore(rig.Dir.File("connections.json")), Secrets = rig.Secrets, Logger = new SecretsTestLogger(), DataDir = rig.Dir.Path });
        await third.StartAsync();
        await third.CreateAsync(new CliConnectionInput { Name = "other", Type = "sqlite", Settings = new JsonObject { ["file"] = rig.Dir.File("o.db") } });
        Assert.Equal("main", third.DefaultOf("sql")!.Name);
        third.Stop();
    }

    [Fact]
    public async Task AFailedStepReturnsFalse_AndRecordsNothing()
    {
        using var rig = await ConnectionsTestRig.StartAsync();
        var store = new InMemoryConfigStore();
        await store.WriteAsync("databases", "settings", new Dictionary<string, JsonNode?> { ["name"] = "main", ["dialect"] = "nonsense-type", ["connectionString"] = "x" }, null);
        var provider = new CliStoredConfigProvider(new CliStoredConfigProviderOptions { Id = "databases", Title = "databases", Sections = Db() });
        await provider.AttachStoreAsync(store);
        Assert.False(await CliConnectionUpgrade.RunAsync(ArgsOf(rig, provider)));
        Assert.Empty(rig.Connections.Upgraded());
    }
}
