using Microsoft.Extensions.Configuration;
using System.Reflection.Emit;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Plugin.Config.Redis;
using Qodalis.Server.Upgrade;
using StackExchange.Redis;

namespace Qodalis.Server.Tests.Upgrade;

/// <summary>Tests that set a variable of the real environment: they run alone.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class OldVariablesCollection
{
    public const string Name = "OldVariables";
}

/// <summary>
/// The first start after the upgrade from 3.0.0 (spec 2026-12-29-qd-rename-design): the old variables stop the start, the data folder moves, the stored
/// config sections and Redis keys follow their new names, and the plugins installed at run time are sorted. The tables and the history are in <see cref="UpgradeTablesTests"/>.
/// </summary>
public sealed class UpgradeConfigurationTests : IDisposable
{
    private readonly List<string> _dirs = [];

    public void Dispose()
    {
        foreach (var d in _dirs) try { Directory.Delete(d, true); } catch { /* best effort */ }
    }

    private string Temp()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"qd-upgrade-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        _dirs.Add(dir);
        return dir;
    }

    private static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "src", "Qodalis.Server.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("the repository root was not found");
    }

    // ------------------------------------------------------------------------------------------------ the variables

    [Fact]
    public void TheListOfOldVariables_IsTheSharedFixture()
    {
        var fixture = JsonNode.Parse(File.ReadAllText(Path.Combine(RepositoryRoot(), "fixtures", "upgrade", "old-variables.json")))!;
        var expected = fixture["variables"]!.AsArray().Select(v => (v!["old"]!.GetValue<string>(), v["new"]!.GetValue<string>())).ToList();
        Assert.Equal(expected, OldVariables.All.ToList());
        Assert.Equal(fixture["prefixes"]!.AsArray().Select(v => (v!["old"]!.GetValue<string>(), v["new"]!.GetValue<string>())).ToList(), OldVariables.Prefixes.ToList());
    }

    [Fact]
    public void EveryOldVariable_ItsNewNameIsTheSameWithQd()
    {
        Assert.All(OldVariables.All, v => Assert.Equal("QD_" + v.Old["QCLI_".Length..], v.New));
    }

    [Fact]
    public void AnOldVariable_StopsTheStart_NamingEachOneAndItsNewName()
    {
        var env = new Dictionary<string, string?> { ["QCLI_SECRETS_KEY"] = "x", ["QCLI_DATA_DIR"] = "/d", ["QCLI_FLOW_SECRET_PAYMENTS"] = "s", ["PATH"] = "/bin" };
        var error = Assert.Throws<QdUpgradeException>(() => QdUpgrade.RefuseOldConfiguration(env));
        var lines = error.Message.Split('\n');
        Assert.Contains("QCLI_DATA_DIR is no longer read; set QD_DATA_DIR", lines);
        Assert.Contains("QCLI_SECRETS_KEY is no longer read; set QD_SECRETS_KEY", lines);
        Assert.Contains("QCLI_FLOW_SECRET_PAYMENTS is no longer read; set QD_FLOW_SECRET_PAYMENTS", lines);
        Assert.Equal(3, lines.Length);
    }

    [Fact]
    public void WhatTheServerSetsForItsChildren_TheTestVariables_AndAnUnrelatedUrl_DoNotStopTheStart()
    {
        QdUpgrade.RefuseOldConfiguration(new Dictionary<string, string?>
        {
            ["QCLI_SHELL_ID"] = "1", ["QCLI_SHELL_TOKEN"] = "t", ["QCLI_URL"] = "http://x", ["QCLI_TEST_REDIS"] = "r", ["QD_SECRETS_KEY"] = "k", ["QCLI_FLOW_SECRET_"] = "bare",
        });
    }

    [Fact]
    public void TheEnvironment_WithoutAnOldVariable_PassesTheCheck() => QdUpgrade.RefuseOldConfiguration();

    [Collection(OldVariablesCollection.Name)]
    public sealed class OnAHost
    {
        [Fact]
        public void QcliSecretsKey_Set_StopsAddQd_BeforeAnythingIsOpened_NamingQdSecretsKey()
        {
            var saved = Environment.GetEnvironmentVariable("QCLI_SECRETS_KEY");
            Environment.SetEnvironmentVariable("QCLI_SECRETS_KEY", Convert.ToBase64String(Enumerable.Repeat((byte)7, 32).ToArray()));
            try
            {
                var configured = false;
                var services = new ServiceCollection();
                var error = Assert.Throws<QdUpgradeException>(() => services.AddControllers().AddQd(_ => configured = true));
                Assert.Contains("QCLI_SECRETS_KEY is no longer read; set QD_SECRETS_KEY", error.Message);
                Assert.False(configured, "nothing of the host's configuration ran: the vault's key file is never created");
            }
            finally
            {
                Environment.SetEnvironmentVariable("QCLI_SECRETS_KEY", saved);
            }
        }
    }

    // ------------------------------------------------------------------------------------------------ the Qcli configuration section

    private static Microsoft.Extensions.Configuration.IConfiguration Config(params (string Key, string Value)[] values) =>
        new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value)).Build();

    [Fact]
    public void AQcliSection_AnyChild_StopsTheStart_NamingTheOldAndTheNewSection()
    {
        var error = Assert.Throws<QdUpgradeException>(() => QdUpgrade.RefuseOldSection(Config(("Qcli:Config:Section", "x"), ("Qcli:Reports:Definitions:0:Id", "r"), ("Other:A", "1"))));
        var lines = error.Message.Split('\n');
        Assert.Contains("the configuration section Qcli:Config:Section is no longer read; use Qd:Config:Section", lines);
        Assert.Contains("the configuration section Qcli:Reports:Definitions:0:Id is no longer read; use Qd:Reports:Definitions:0:Id", lines);
        Assert.Throws<QdUpgradeException>(() => QdUpgrade.RefuseOldSection(Config(("qcli:config", "x"))));
    }

    [Fact]
    public void OnlyQd_Starts()
    {
        QdUpgrade.RefuseOldSection(Config(("Qd:Config:Section", "x"), ("Qdx:A", "1")));
        var services = new ServiceCollection();
        services.AddSingleton(Config(("Qd:Config:Section", "x")));
        services.AddControllers().AddQd(_ => { });
    }

    [Fact]
    public void AddQd_WithAQcliSectionInTheRegisteredConfiguration_Throws_AndAFactoryRegisteredOneStopsTheFirstHostedService()
    {
        var services = new ServiceCollection();
        services.AddSingleton(Config(("Qcli:Config:Section", "x")));
        Assert.Throws<QdUpgradeException>(() => services.AddControllers().AddQd(_ => { }));

        var late = new ServiceCollection();
        late.AddLogging();
        late.AddSingleton<Microsoft.Extensions.Configuration.IConfiguration>(_ => Config(("Qcli:Config:Section", "x")));
        late.AddControllers().AddQd(_ => { });
        using var provider = late.BuildServiceProvider();
        var first = provider.GetServices<Microsoft.Extensions.Hosting.IHostedService>().First();
        var error = Assert.Throws<QdUpgradeException>(() => first.StartAsync(default).GetAwaiter().GetResult());
        Assert.Contains("Qcli:Config:Section", error.Message);
    }

    // ------------------------------------------------------------------------------------------------ the data folder

    [Fact]
    public void TheDataFolder_OnlyTheOldOne_IsRenamed_WithItsContent_AndOneLine()
    {
        var root = Temp();
        Directory.CreateDirectory(Path.Combine(root, "qcli-data", "server-plugins"));
        File.WriteAllText(Path.Combine(root, "qcli-data", "secrets.json"), "{}");
        var lines = new List<string>();
        Assert.Equal(QdDataFolderMove.Moved, QdUpgrade.MoveDataFolder(Path.Combine(root, "qd-data"), lines.Add));
        Assert.False(Directory.Exists(Path.Combine(root, "qcli-data")));
        Assert.Equal("{}", File.ReadAllText(Path.Combine(root, "qd-data", "secrets.json")));
        Assert.True(Directory.Exists(Path.Combine(root, "qd-data", "server-plugins")));
        Assert.Single(lines);
        // The second start: nothing to do
        Assert.Equal(QdDataFolderMove.Absent, QdUpgrade.MoveDataFolder(Path.Combine(root, "qd-data"), lines.Add));
        Assert.Single(lines);
    }

    [Fact]
    public void TheDataFolder_BothExist_IsAnErrorNamingBoth_NothingMoves()
    {
        var root = Temp();
        Directory.CreateDirectory(Path.Combine(root, "qcli-data"));
        Directory.CreateDirectory(Path.Combine(root, "qd-data"));
        var error = Assert.Throws<QdUpgradeException>(() => QdUpgrade.MoveDataFolder(Path.Combine(root, "qd-data")));
        Assert.Contains(Path.Combine(root, "qcli-data"), error.Message);
        Assert.Contains(Path.Combine(root, "qd-data"), error.Message);
        Assert.True(Directory.Exists(Path.Combine(root, "qcli-data")));
    }

    [Fact]
    public void AConfiguredDataFolder_IsNeverTouched_EvenWithAnOldFolderBesideIt()
    {
        var root = Temp();
        Directory.CreateDirectory(Path.Combine(root, "qcli-data"));
        var configured = Path.Combine(root, "mine");
        Assert.Equal(configured, Qodalis.Server.Plugins.QdServerPluginsOptions.ResolveDataDir(configured, null));
        Assert.Equal(Path.Combine(root, "fromenv"), Qodalis.Server.Plugins.QdServerPluginsOptions.ResolveDataDir(null, Path.Combine(root, "fromenv")));
        Assert.True(Directory.Exists(Path.Combine(root, "qcli-data")));
        Assert.False(Directory.Exists(Path.Combine(root, "qd-data")));
    }

    // ------------------------------------------------------------------------------------------------ stored config

    [Fact]
    public async Task AFileWrittenBy30_ItsSectionsUnderQcliProviders_ReadUnderTheNewIds_AndSaveRenamed()
    {
        var file = Path.Combine(Temp(), "settings.json");
        File.WriteAllText(file, """
            {"qcli.secrets":{"main":{"version":3,"values":{"history":5}}},"qcli.data-sources":{"x":{"version":1,"values":{"a":1}}},"jobs":{"j":{"version":2,"values":{"b":2}}}}
            """);
        var store = new JsonFileConfigStore(file);
        Assert.Equal(3, (await store.ReadAsync("qd.secrets", "main")).Version);
        Assert.Equal(1, (await store.ReadAsync("qd.data-sources", "x")).Version);
        Assert.Equal(2, (await store.ReadAsync("jobs", "j")).Version);
        Assert.Equal(0, (await store.ReadAsync("qcli.secrets", "main")).Version);
        await store.WriteAsync("qd.secrets", "main", new Dictionary<string, JsonNode?> { ["history"] = 6 }, 3);
        var text = File.ReadAllText(file);
        Assert.DoesNotContain("qcli.", text);
        Assert.Contains("qd.secrets", text);
        // The new id wins when both exist
        var both = Path.Combine(Temp(), "both.json");
        File.WriteAllText(both, """{"qcli.secrets":{"main":{"version":1,"values":{"history":1}}},"qd.secrets":{"main":{"version":9,"values":{"history":9}}}}""");
        Assert.Equal(9, (await new JsonFileConfigStore(both).ReadAsync("qd.secrets", "main")).Version);
    }

    private sealed class FakeRedis : IRedisConfigClient
    {
        public List<(string From, string To)> Renamed { get; } = [];
        public string Where => "fake";
        public Task<IReadOnlyDictionary<string, string>> HashGetAllAsync(string key) => Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>());
        public Task<RedisResult> EvaluateAsync(string script, string key, RedisValue[] args) => throw new NotSupportedException();
        public Task<int> RenameKeysAsync(string from, string to)
        {
            Renamed.Add((from, to));
            return Task.FromResult(2);
        }
    }

    [Fact]
    public async Task Redis_TheConfigKeysOf30_AreRenamedOnce_UnderTheDefaultPrefixOnly()
    {
        var client = new FakeRedis();
        var store = new RedisConfigStore(new RedisConfigStoreOptions { Client = client });
        await store.ReadyAsync();
        await store.ReadyAsync();
        Assert.Equal([("qcli:config:", "qd:config:")], client.Renamed);

        var custom = new FakeRedis();
        await new RedisConfigStore(new RedisConfigStoreOptions { Client = custom, KeyPrefix = "app:cfg:" }).ReadyAsync();
        Assert.Empty(custom.Renamed);
    }

    // ------------------------------------------------------------------------------------------------ plugins installed at run time

    private static void WriteInstalled(string dir, params (string Name, string Package, string Version)[] plugins)
    {
        Directory.CreateDirectory(dir);
        var array = new JsonArray(plugins.Select(p => (JsonNode?)new JsonObject
        {
            ["name"] = p.Name, ["package"] = p.Package, ["version"] = p.Version, ["integrity"] = "sha512-x", ["installedAt"] = "2026-12-01T00:00:00Z", ["installedBy"] = "root",
        }).ToArray());
        File.WriteAllText(Path.Combine(dir, "installed.json"), new JsonObject { ["plugins"] = array }.ToJsonString());
        foreach (var p in plugins) Directory.CreateDirectory(Path.Combine(dir, p.Package, p.Version));
    }

    [Fact]
    public void AnOfficialPluginInstalledBy30_IsTakenOutOfTheList_ItsOldFolderRemoved_AndQueuedForTheNewPackage()
    {
        var dir = Path.Combine(Temp(), "server-plugins");
        WriteInstalled(dir, ("weather", "Qodalis.Cli.Plugin.Weather", "3.0.0"), ("tickets", "Acme.Tickets", "1.0.0"));
        var lines = new List<string>();
        var pending = QdPluginUpgrade.Prepare(dir, lines.Add);
        Assert.Equal([new QdPendingPluginUpgrade("weather", "Qodalis.Cli.Plugin.Weather", "3.0.0", "Qodalis.Server.Plugin.Weather")], pending);
        var left = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "installed.json")))!["plugins"]!.AsArray();
        Assert.Equal(["Acme.Tickets"], left.Select(p => p!["package"]!.GetValue<string>()));
        Assert.False(Directory.Exists(Path.Combine(dir, "Qodalis.Cli.Plugin.Weather")));
        Assert.True(Directory.Exists(Path.Combine(dir, "Acme.Tickets", "1.0.0")), "a plugin of someone else stays on disk");
        Assert.Single(lines);
        // The second start: the same list, nothing logged
        Assert.Equal(pending, QdPluginUpgrade.Prepare(dir, lines.Add));
        Assert.Single(lines);
        Assert.Equal(pending, QdPluginUpgrade.ReadPending(dir));
        // Installed again: the list empties and its file goes
        QdPluginUpgrade.WritePending(dir, []);
        Assert.Empty(QdPluginUpgrade.ReadPending(dir));
        Assert.False(File.Exists(Path.Combine(dir, QdPluginUpgrade.PendingFile)));
    }

    [Fact]
    public void ThePackageNamesOfTheOfficialPlugins_FollowTheMapping()
    {
        Assert.Equal("Qodalis.Server.Plugin.Users.EfCore", QdPluginUpgrade.NewOfficialPackage("Qodalis.Cli.Plugin.Users.EfCore"));
        Assert.Null(QdPluginUpgrade.NewOfficialPackage("Acme.Cli.Plugin.X"));
        Assert.Null(QdPluginUpgrade.NewOfficialPackage("Qodalis.Cli.Abstractions"));
        Assert.Equal("Qodalis.Server", QdPreviousNames.OfficialPackage("Qodalis.Cli"));
        Assert.Equal("Qodalis.Server.Plugin.Admin", QdPreviousNames.OfficialPackage("Qodalis.Cli.Plugin.Admin"));
        Assert.Equal("Qodalis.Client.Plugin.Admin", QdPreviousNames.OfficialPackage("Qodalis.Client.Plugin.Admin"));
        Assert.Equal("Qodalis.Clip", QdPreviousNames.OfficialPackage("Qodalis.Clip"));
    }

    [Fact]
    public void APluginBuiltFor30_IsRecognisedByItsReferenceToQodalisCli()
    {
        var folder = Path.Combine(Temp(), "plugin");
        Directory.CreateDirectory(folder);
        // An assembly that references Qodalis.Cli, as a plugin built for 3.0 does
        var core = new PersistedAssemblyBuilder(new System.Reflection.AssemblyName("Qodalis.Cli"), typeof(object).Assembly);
        var coreModule = core.DefineDynamicModule("Qodalis.Cli");
        var baseType = coreModule.DefineType("Qodalis.Cli.CliModule", System.Reflection.TypeAttributes.Public | System.Reflection.TypeAttributes.Class);
        baseType.CreateType();
        var plugin = new PersistedAssemblyBuilder(new System.Reflection.AssemblyName("OldPlugin"), typeof(object).Assembly);
        var pluginModule = plugin.DefineDynamicModule("OldPlugin");
        var derived = pluginModule.DefineType("OldPlugin.Mod", System.Reflection.TypeAttributes.Public | System.Reflection.TypeAttributes.Class, baseType);
        derived.CreateType();
        plugin.Save(Path.Combine(folder, "OldPlugin.dll"));
        Assert.True(QdPluginUpgrade.BuiltForPreviousVersion(folder));

        var current = Path.Combine(Temp(), "current");
        Directory.CreateDirectory(current);
        File.Copy(typeof(QdPluginUpgrade).Assembly.Location, Path.Combine(current, "Qodalis.Server.dll"));
        Assert.False(QdPluginUpgrade.BuiltForPreviousVersion(current));
        Assert.False(QdPluginUpgrade.BuiltForPreviousVersion(Path.Combine(Temp(), "missing")));
    }
}
