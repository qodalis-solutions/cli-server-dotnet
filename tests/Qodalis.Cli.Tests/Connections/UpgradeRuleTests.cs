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

    // ---------------------------------------------------------------------------------------------------------------------------------
    // Whether a plugin predates connections is decided for the whole server (spec 2x), not from its folder
    // ---------------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void ADataFolderThatDidNotExist_IsEmpty_OrHoldsOnlyWhatTheFeatureWrites_IsFresh_AnyOtherFileMeansTheServerExisted()
    {
        using var dir = new SecretsTempDir();
        var d = Path.Combine(dir.Path, "snap");
        Assert.False(CliConnections.ServerExistedBefore(d));
        Directory.CreateDirectory(d);
        Assert.False(CliConnections.ServerExistedBefore(d));
        foreach (var f in new[] { "connections.json", "secrets.json", "secrets.key", "secrets-usage.json" }) File.WriteAllText(Path.Combine(d, f), "{}");
        Assert.False(CliConnections.ServerExistedBefore(d));
        File.WriteAllText(Path.Combine(d, "plugin-settings.json"), "{}");
        Assert.True(CliConnections.ServerExistedBefore(d));
    }

    private static string[] RecordOf(string dir) => ((JsonObject)JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "connections.json")))!)["upgraded"]!.AsArray().Select(x => x!.GetValue<string>()).ToArray();

    private static CliConnections ServiceOver(string dir, ConnectionsTestRig rig) =>
        new(new CliConnectionsOptions { Store = new JsonFileConnectionStore(Path.Combine(dir, "connections.json")), Secrets = rig.Secrets, Logger = new SecretsTestLogger(), DataDir = dir });

    [Fact]
    public async Task AStopBeforeTheMarker_RepeatsTheDecision_ForAnExistingServerAndAFreshOne()
    {
        using var rig = await ConnectionsTestRig.StartAsync();
        // An existing server: the start wrote the upgrade record of one plugin and stopped before the settle step (where its marker is written)
        var existing = Path.Combine(rig.Dir.Path, "existing");
        Directory.CreateDirectory(existing);
        File.WriteAllText(Path.Combine(existing, "plugin-settings.json"), "{}");
        var first = ServiceOver(existing, rig);
        await first.StartAsync();
        Assert.True(first.DecideEra(CliConnections.ServerExistedBefore(existing)));
        await first.MarkUpgradedAsync("messaging");
        Assert.DoesNotContain(RecordOf(existing), e => e.StartsWith("era:", StringComparison.Ordinal));
        first.Stop();
        // The files it wrote (connections.json and the vault's) are the feature's: the next start decides the same
        Assert.True(CliConnections.ServerExistedBefore(existing));
        var second = ServiceOver(existing, rig);
        await second.StartAsync();
        Assert.True(second.DecideEra(CliConnections.ServerExistedBefore(existing)));
        second.Stop();

        // A fresh server: the first write carries the marker; what the stopped start wrote of the feature does not matter
        var fresh = Path.Combine(rig.Dir.Path, "fresh");
        Directory.CreateDirectory(fresh);
        var f1 = ServiceOver(fresh, rig);
        await f1.StartAsync();
        Assert.False(f1.DecideEra(CliConnections.ServerExistedBefore(fresh)));
        await f1.MarkUpgradedAsync("messaging");
        Assert.Contains(RecordOf(fresh), e => e.StartsWith("era:", StringComparison.Ordinal));
        f1.Stop();
        File.WriteAllText(Path.Combine(fresh, "secrets.key"), "k");
        Assert.False(CliConnections.ServerExistedBefore(fresh));
        var f2 = ServiceOver(fresh, rig);
        await f2.StartAsync();
        Assert.False(f2.DecideEra(CliConnections.ServerExistedBefore(fresh)));
        f2.Stop();
    }

    [Fact]
    public async Task OnAnExistingServerTheMarkerIsWrittenAfterTheSettleStep_AndOnAFreshOneWithTheFirstWrite()
    {
        using var rig = await ConnectionsTestRig.StartAsync();
        var existing = Path.Combine(rig.Dir.Path, "existing");
        Directory.CreateDirectory(existing);
        File.WriteAllText(Path.Combine(existing, "plugin-settings.json"), "{}");
        var service = ServiceOver(existing, rig);
        await service.StartAsync();
        Assert.True(service.DecideEra(true));
        Assert.Null(service.Era());
        await service.SettleUpgradeAsync();
        Assert.NotNull(service.Era());
        Assert.Contains(RecordOf(existing), e => e.StartsWith("era:", StringComparison.Ordinal));
        service.Stop();

        // A server whose data folder does not exist yet creates nothing for it
        var missing = Path.Combine(rig.Dir.Path, "missing");
        var empty = ServiceOver(missing, rig);
        await empty.StartAsync();
        Assert.False(empty.DecideEra(false));
        await empty.SettleUpgradeAsync();
        Assert.False(Directory.Exists(missing));
        empty.Stop();
    }

    [Fact]
    public async Task TheStepRunTwice_ChangesNothing_ForAPluginThatExisted_AndForANewOne()
    {
        foreach (var existed in new[] { true, false })
        {
            using var rig = await ConnectionsTestRig.StartAsync();
            var store = new InMemoryConfigStore();
            var provider = new CliStoredConfigProvider(new CliStoredConfigProviderOptions { Id = "databases", Title = "databases", Sections = Db() });
            await provider.AttachStoreAsync(store);
            Assert.True(await CliConnectionUpgrade.RunAsync(ArgsOf(rig, provider, existed)));
            async Task<string> Snapshot() => string.Join(",", (await store.ReadAsync("databases", "settings")).Values.Select(kv => $"{kv.Key}={kv.Value}")) + "|" + string.Join(",", rig.Connections.Upgraded());
            var once = await Snapshot();
            Assert.Equal(existed ? "connection=none|databases" : "|databases", once);
            Assert.True(await CliConnectionUpgrade.RunAsync(ArgsOf(rig, provider, existed)));
            Assert.Equal(once, await Snapshot());
        }
    }

    // The host-level cases: what a whole start does with the server-level decision

    private static void SeedUnrelated(string dir) =>
        File.WriteAllText(Path.Combine(dir, "plugin-settings.json"), new JsonObject { ["unrelated"] = new JsonObject { ["settings"] = new JsonObject { ["version"] = 1, ["values"] = new JsonObject { ["x"] = 1 } } } }.ToJsonString());

    private static Task<Run> StartPlugins(string dir, params string[] ids) =>
        PluginConnectionsSupport.StartAsync(dir, ids[0], cli =>
        {
            foreach (var id in ids)
            {
                if (id == "audit-efcore") cli.AddPlugin(new Qodalis.Cli.Plugin.Audit.EfCore.AuditEfCorePluginEntry(), null, id);
                else cli.AddPlugin(new DatabasesPluginEntry(), null, id);
            }
        });

    [Fact]
    public async Task OnAFreshServerEveryPluginIsNew_EmptyMeansTheDefault_AcrossRestarts_AndNothingTheFeatureWroteMakesTheNextStartSeeAnExistingServer()
    {
        using var dir = new SecretsTempDir();
        await using (var first = await StartPlugins(dir.Path, "databases"))
        {
            await first.Builder.Connections!.CreateAsync(new CliConnectionInput { Name = "later-sql", Type = "sqlite", Settings = new JsonObject { ["file"] = Path.Combine(dir.Path, "later-sql.db") } });
        }
        for (var n = 0; n < 2; n++)
        {
            await using var run = await StartPlugins(dir.Path, "databases");
            // No settings file at all: a new plugin's setting stays unset, the server's default connection serves it
            Assert.False(File.Exists(Path.Combine(dir.Path, "plugin-settings.json")) && StoredValues(dir.Path, "databases")["connection"] != null, $"start {n + 2}");
            Assert.Equal("later-sql", run.Builder.Connections!.DefaultOf("sql")!.Name);
            Assert.Equal("later-sql", run.Builder.Connections.Resolve(null, "sql")!.Name);
            Assert.Contains("databases", run.Builder.Connections.Upgraded());
        }
        Assert.True(CliConnections.ServerExistedBefore(dir.Path));
    }

    [Fact]
    public async Task AnExistingServerWithoutAFolderOfItsOwn_KeepsAnInMemoryPluginOnNone_ForGood_AndTheMarkerIsRecorded()
    {
        using var dir = new SecretsTempDir();
        SeedUnrelated(dir.Path);
        await using (var first = await StartPlugins(dir.Path, "databases"))
        {
            Assert.Equal("none", StoredValues(dir.Path, "databases")["connection"]!.GetValue<string>());
            Assert.Contains(RecordOf(dir.Path), e => e.StartsWith("era:", StringComparison.Ordinal));
            await first.Builder.Connections!.CreateAsync(new CliConnectionInput { Name = "later-sql", Type = "sqlite", Settings = new JsonObject { ["file"] = Path.Combine(dir.Path, "later-sql.db") } });
        }
        await using var again = await StartPlugins(dir.Path, "databases");
        Assert.Equal("none", StoredValues(dir.Path, "databases")["connection"]!.GetValue<string>());
        Assert.Equal("later-sql", again.Builder.Connections!.DefaultOf("sql")!.Name);
    }

    [Fact]
    public async Task APluginFirstSeenAfterTheMarker_IsNew_ItKeepsAnEmptySetting_IsRecorded_AndTakesTheDefault()
    {
        using var dir = new SecretsTempDir();
        SeedUnrelated(dir.Path);
        await using (var first = await StartPlugins(dir.Path, "databases"))
            await first.Builder.Connections!.CreateAsync(new CliConnectionInput { Name = "later-sql", Type = "sqlite", Settings = new JsonObject { ["file"] = Path.Combine(dir.Path, "later-sql.db") } });
        // The audit store is installed later
        await using var second = await StartPlugins(dir.Path, "databases", "audit-efcore");
        Assert.True(string.IsNullOrEmpty(StoredValues(dir.Path, "audit-efcore")["connection"]?.GetValue<string>()));
        Assert.Contains("audit-efcore", second.Builder.Connections!.Upgraded());
        Assert.Equal(CliServerPluginStatuses.Loaded, second.Host.Service<CliServerPlugins>().States().Single(s => s.Name == "audit-efcore").Status);
        Assert.Equal("none", StoredValues(dir.Path, "databases")["connection"]!.GetValue<string>());
    }
}
