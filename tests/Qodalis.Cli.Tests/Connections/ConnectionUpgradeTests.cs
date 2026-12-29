using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Qodalis.Cli.Abstractions.Config;
using Qodalis.Cli.Abstractions.Connections;
using Qodalis.Cli.Connections;
using Qodalis.Cli.Tests.Secrets;

namespace Qodalis.Cli.Tests.Connections;

/// <summary>A logger that keeps what it is given by level (the upgrade step's warnings and infos).</summary>
public sealed class LevelLogger : ILogger
{
    public List<string> Warnings { get; } = [];
    public List<string> Infos { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        var text = formatter(state, exception) + (exception != null ? " " + exception.Message : "");
        if (logLevel == LogLevel.Warning) Warnings.Add(text);
        else if (logLevel == LogLevel.Information) Infos.Add(text);
    }
}

/// <summary>The counterpart of cli-server-node <c>connection-upgrade.test.ts</c>: the shared before/after vectors and the behaviour of the per-plugin upgrade step.</summary>
public sealed class ConnectionUpgradeTests
{
    private static JsonObject Obj(JsonElement e) => (JsonObject)JsonNode.Parse(e.GetRawText())!;

    /// <summary>
    /// Cases of the shared fixture that describe a plugin this repository does not have (no case is skipped silently: <see cref="TheCasesThatDoNotApply_AreTheOnesNamedHere"/> pins the list).
    /// </summary>
    internal static readonly Dictionary<string, string> NotApplicable = new()
    {
        ["F5: a SQLite source on the default file is converted to a connection even when nothing was stored"] =
            "data-explorer-sql (a source served on data.db whether or not the file existed) is a Node plugin; here the only fieldDefaults declarations are the EF stores' own SQLite files, which exist only once the store used them, and an EF store with nothing configured and no file must need configuration (spec 2x)",
    };

    public static IEnumerable<object[]> Cases() =>
        SecretsFixtures.Section("upgrade").GetProperty("cases").EnumerateArray().Select(c => c.GetProperty("name").GetString()!)
            .Where(n => !NotApplicable.ContainsKey(n)).Select(n => new object[] { n });

    [Fact]
    public void TheCasesThatDoNotApply_AreTheOnesNamedHere()
    {
        var names = SecretsFixtures.Section("upgrade").GetProperty("cases").EnumerateArray().Select(c => c.GetProperty("name").GetString()!).ToHashSet();
        Assert.All(NotApplicable.Keys, n => Assert.Contains(n, names));
    }

    private static List<CliConfigSectionDefinition> SectionsOf(JsonElement sections) =>
        [.. sections.EnumerateArray().Select(s => new CliConfigSectionDefinition
        {
            Id = s.GetProperty("id").GetString()!,
            Settings = [.. s.GetProperty("settings").EnumerateArray().Select(x => new CliConfigSettingDefinition
            {
                Key = x.GetProperty("key").GetString()!,
                Type = x.GetProperty("type").GetString()!,
                Connection = x.TryGetProperty("connection", out var c) ? JsonSerializer.Deserialize<CliConfigConnectionDeclaration>(c.GetRawText()) : null,
            })],
        })];

    private static async Task<CliStoredConfigProvider> ProviderOf(InMemoryConfigStore store, string id, List<CliConfigSectionDefinition> sections, JsonElement stored)
    {
        foreach (var section in stored.EnumerateObject())
            if (section.Value.EnumerateObject().Any())
                await store.WriteAsync(id, section.Name, Obj(section.Value).ToDictionary(kv => kv.Key, kv => (JsonNode?)kv.Value?.DeepClone()), null);
        var provider = new CliStoredConfigProvider(new CliStoredConfigProviderOptions { Id = id, Title = id, Sections = sections });
        await provider.AttachStoreAsync(store);
        return provider;
    }

    private static CliUpgradeArgs Args(ConnectionsTestRig rig, CliStoredConfigProvider provider, string pluginId, List<CliConfigSectionDefinition> sections, ILogger logger, JsonObject? code = null, CliConnections? connections = null, bool existed = true) =>
        new()
        {
            PluginId = pluginId, Provider = provider, Sections = sections, CodeOptions = code ?? [], Connections = connections ?? rig.Connections, Secrets = rig.Secrets,
            DataDir = Path.Combine(rig.Dir.Path, "plugin-data"), Logger = logger, Existed = existed,
        };

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task VectorsUpgrade(string name)
    {
        var c = SecretsFixtures.Section("upgrade").GetProperty("cases").EnumerateArray().First(x => x.GetProperty("name").GetString() == name);
        using var rig = await ConnectionsTestRig.StartAsync();
        var store = new InMemoryConfigStore();
        var log = new LevelLogger();
        var dataDir = Path.Combine(rig.Dir.Path, "plugin-data");
        if (c.TryGetProperty("connectionsBefore", out var before))
            foreach (var b in before.EnumerateArray())
                await rig.Connections.CreateAsync(new CliConnectionInput { Name = b.GetProperty("name").GetString()!, Type = b.GetProperty("type").GetString()!, Settings = Obj(b.GetProperty("settings")) });
        if (c.TryGetProperty("upgradedBefore", out var upgradedBefore))
            foreach (var id in upgradedBefore.EnumerateArray()) await rig.Connections.MarkUpgradedAsync(id.GetString()!);
        foreach (var run in c.GetProperty("runs").EnumerateArray())
        {
            var sections = SectionsOf(run.GetProperty("sections"));
            var id = run.GetProperty("pluginId").GetString()!;
            var provider = await ProviderOf(store, id, sections, run.GetProperty("stored"));
            var existed = !run.TryGetProperty("existed", out var e) || e.GetBoolean();
            await CliConnectionUpgrade.RunAsync(Args(rig, provider, id, sections, log, Obj(run.GetProperty("codeOptions")), existed: existed));
        }
        // After the last run of a start: every kind with stored connections and no default gets the first created one
        await rig.Connections.SettleUpgradeAsync();

        // <dataDir> in the fixture is the plugin data folder
        JsonNode Subst(JsonElement e) => JsonNode.Parse(e.GetRawText().Replace("<dataDir>", JsonEncodedText.Encode(dataDir).ToString()))!;
        var want = c.GetProperty("expected");
        foreach (var plugin in want.GetProperty("stored").EnumerateObject())
        {
            var got = new JsonObject();
            foreach (var kv in (await store.ReadAsync(plugin.Name, "settings")).Values) got[kv.Key] = kv.Value?.DeepClone();
            Assert.True(JsonNode.DeepEquals(Subst(plugin.Value), got), $"stored {plugin.Name}: expected {plugin.Value} but was {got.ToJsonString()}");
        }
        var storedConnections = rig.Connections.List().Items.Where(x => x.Origin == CliConnectionOrigins.Stored).ToList();
        var wantConnections = want.GetProperty("connections").EnumerateArray().ToList();
        Assert.Equal(wantConnections.Select(x => x.GetProperty("name").GetString()!).Order(StringComparer.Ordinal), storedConnections.Select(x => x.Name).Order(StringComparer.Ordinal));
        foreach (var w in wantConnections)
        {
            var wn = w.GetProperty("name").GetString()!;
            var rec = rig.Connections.Get(wn)!;
            var resolved = rig.Connections.Resolve(wn)!;
            Assert.Equal(w.GetProperty("type").GetString(), rec.Type);
            var expectedString = ((JsonValue)Subst(w.GetProperty("connectionString"))).GetValue<string>();
            // The .NET form of a sqlite connection is the ADO.NET string over the file (pinned in ConnectionsCoreTests.DotnetForms); the other types hand the string over as written
            Assert.Equal(rec.Type == "sqlite" ? $"Data Source={expectedString}" : expectedString, resolved.ConnectionString);
            if (w.TryGetProperty("settings", out var settings))
                foreach (var kv in Subst(settings).AsObject()) Assert.Equal(kv.Value!.GetValue<string>(), resolved.Settings[kv.Key]!.GetValue<string>());
            var secretKeys = rec.Secrets.Where(s => s.Value.IsSet).Select(s => s.Key).Order(StringComparer.Ordinal).ToList();
            Assert.Equal(w.GetProperty("secretKeys").EnumerateArray().Select(k => k.GetString()!).Order(StringComparer.Ordinal), secretKeys);
            foreach (var k in secretKeys) Assert.True(rig.Secrets.DescribeSync($"connection:{wn}:{k}")?.Managed);
        }
        var defaults = want.GetProperty("defaults").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!);
        foreach (var kind in defaults.Keys) Assert.Equal(defaults[kind], rig.Connections.DefaultOf(kind)?.Name);
        Assert.Equal(defaults.Count, rig.Connections.List().Items.Select(x => x.Kind).Distinct().Count(k => rig.Connections.DefaultOf(k)?.Origin == CliConnectionOrigins.Stored));
        Assert.Equal(want.GetProperty("upgraded").EnumerateArray().Select(x => x.GetString()!), rig.Connections.Upgraded());
        Assert.Equal(want.GetProperty("warnings").GetInt32(), log.Warnings.Count);
        var externals = rig.Connections.List().Items.Where(x => x.Origin == CliConnectionOrigins.Code).ToList();
        Assert.Equal(want.GetProperty("externals").EnumerateArray().Select(x => x.GetProperty("name").GetString()!).Order(StringComparer.Ordinal), externals.Select(x => x.Name).Order(StringComparer.Ordinal));
        foreach (var w in want.GetProperty("externals").EnumerateArray())
            Assert.Equal(w.GetProperty("connectionString").GetString(), rig.Connections.Resolve(w.GetProperty("name").GetString())!.ConnectionString);
    }

    public static IEnumerable<object[]> EraCases() =>
        SecretsFixtures.Section("upgrade").GetProperty("eraCases").GetProperty("cases").EnumerateArray().Select((c, n) => new object[] { n });

    /// <summary>The server-level decision (spec 2x): whether the plugins of a start predate connections, from the data folder snapshot and the era marker.</summary>
    [Theory]
    [MemberData(nameof(EraCases))]
    public async Task VectorsEra(int n)
    {
        var c = SecretsFixtures.Section("upgrade").GetProperty("eraCases").GetProperty("cases").EnumerateArray().ElementAt(n);
        using var dir = new SecretsTempDir();
        var root = Path.Combine(dir.Path, "era");
        if (c.GetProperty("serverFiles").ValueKind == JsonValueKind.Array)
        {
            Directory.CreateDirectory(root);
            foreach (var name in c.GetProperty("serverFiles").EnumerateArray().Select(x => x.GetString()!))
            {
                if (name.EndsWith(".json", StringComparison.Ordinal)) File.WriteAllText(Path.Combine(root, name), "{}");
                else if (name == "plugin-data") Directory.CreateDirectory(Path.Combine(root, name));
                else File.WriteAllText(Path.Combine(root, name), "");
            }
        }
        var store = Path.Combine(dir.Path, "era-connections.json");
        var marked = c.GetProperty("markerRecorded").GetBoolean();
        File.WriteAllText(store, new JsonObject { ["format"] = 1, ["items"] = new JsonArray(), ["defaults"] = new JsonObject(), ["upgraded"] = marked ? new JsonArray("format:2", "era:2026-12-29T00:00:00.000Z") : new JsonArray() }.ToJsonString());
        using var rig = await ConnectionsTestRig.StartAsync();
        var connections = new CliConnections(new CliConnectionsOptions { Store = new JsonFileConnectionStore(store), Secrets = rig.Secrets, Logger = new SecretsTestLogger(), DataDir = root });
        await connections.StartAsync();
        Assert.Equal(c.GetProperty("expectedExisted").GetBoolean(), connections.DecideEra(CliConnections.ServerExistedBefore(root)));
        connections.Stop();
    }

    private static readonly CliConnectionLegacy DbLegacy = new() { From = "connectionString", TypeFrom = "dialect", NameFrom = "name", NameDefault = "main", TypeDefault = "postgres" };

    private static List<CliConfigSectionDefinition> Db() =>
    [
        new()
        {
            Id = "settings",
            Settings =
            [
                new() { Key = "connection", Type = CliConfigEntryTypes.Connection, Connection = new CliConfigConnectionDeclaration { Kind = "sql", Legacy = DbLegacy } },
                new() { Key = "migrationsFolder", Type = CliConfigEntryTypes.String },
            ],
        },
    ];

    private static async Task<CliStoredConfigProvider> Stored(InMemoryConfigStore store, string id, List<CliConfigSectionDefinition> sections, params (string Key, JsonNode Value)[] values)
    {
        if (values.Length > 0) await store.WriteAsync(id, "settings", values.ToDictionary(v => v.Key, v => (JsonNode?)v.Value), null);
        var provider = new CliStoredConfigProvider(new CliStoredConfigProviderOptions { Id = id, Title = id, Sections = sections });
        await provider.AttachStoreAsync(store);
        return provider;
    }

    private static async Task<JsonObject> Section(InMemoryConfigStore store, string id)
    {
        var o = new JsonObject();
        foreach (var kv in (await store.ReadAsync(id, "settings")).Values) o[kv.Key] = kv.Value?.DeepClone();
        return o;
    }

    [Fact]
    public async Task RunningTwice_ChangesNothing()
    {
        using var rig = await ConnectionsTestRig.StartAsync();
        var store = new InMemoryConfigStore();
        var log = new LevelLogger();
        var sections = Db();
        var provider = await Stored(store, "databases", sections, ("name", "main"), ("dialect", "postgres"), ("connectionString", "postgres://h/d"));
        await CliConnectionUpgrade.RunAsync(Args(rig, provider, "databases", sections, log));
        string Snapshot() => JsonSerializer.Serialize(new object[] { rig.Connections.List().Items.Select(i => i.ToJson()), Section(store, "databases").Result, rig.Connections.Upgraded() });
        var first = Snapshot();
        await CliConnectionUpgrade.RunAsync(Args(rig, provider, "databases", sections, log));
        Assert.Equal(first, Snapshot());
        Assert.Empty(log.Warnings);
    }

    /// <summary>A connections service whose writes fail: a stand-in for a disk or a store that gives out in the middle of the step.</summary>
    private sealed class FailingStore(ICliConnectionStore inner, Func<int, bool> failOn) : ICliConnectionStore
    {
        private int _puts;
        public bool Shared => inner.Shared;
        public Task<CliConnectionDocument> LoadAsync() => inner.LoadAsync();
        public Task PutItemAsync(CliStoredConnection record, long? expectedVersion = null) =>
            failOn(++_puts) ? throw new IOException("boom") : inner.PutItemAsync(record, expectedVersion);
        public Task<bool> DeleteItemAsync(string name) => inner.DeleteItemAsync(name);
        public Task PutDefaultsAsync(IReadOnlyDictionary<string, string> defaults) => inner.PutDefaultsAsync(defaults);
        public Task PutUpgradedAsync(IReadOnlyList<string> upgraded) => inner.PutUpgradedAsync(upgraded);
    }

    [Fact]
    public async Task AFailureWhileCreatingTheConnection_LeavesTheOldSettings_DoesNotRecordThePlugin_AndTheNextRunSucceeds()
    {
        using var dir = new SecretsTempDir();
        using var rig = await ConnectionsTestRig.StartAsync(new FailingStore(new JsonFileConnectionStore(dir.File("connections.json")), n => n == 1));
        var store = new InMemoryConfigStore();
        var log = new LevelLogger();
        var sections = Db();
        var provider = await Stored(store, "databases", sections, ("name", "main"), ("dialect", "postgres"), ("connectionString", "postgres://u:hunter2hunter2@h/d"));
        var before = await Section(store, "databases");
        await CliConnectionUpgrade.RunAsync(Args(rig, provider, "databases", sections, log));
        Assert.True(JsonNode.DeepEquals(before, await Section(store, "databases")));
        Assert.Empty(rig.Connections.Upgraded());
        Assert.Equal(0, rig.Connections.List().Total);
        var warning = Assert.Single(log.Warnings);
        Assert.Contains("boom", warning);
        Assert.DoesNotContain("hunter2", warning);
        // the old values are still stored: the plugin reads them for the run
        Assert.True((await Section(store, "databases")).ContainsKey("connectionString"));
        // the next start tries again and succeeds
        await CliConnectionUpgrade.RunAsync(Args(rig, provider, "databases", sections, new LevelLogger()));
        Assert.Equal(["databases"], rig.Connections.Upgraded());
        Assert.False((await Section(store, "databases")).ContainsKey("connectionString"));
    }

    private sealed class FailingConfigStore(InMemoryConfigStore inner, int failOnWrite) : ICliConfigStore
    {
        private int _writes;
        public string Source => inner.Source;
        public Task<CliConfigStoredSection> ReadAsync(string provider, string section, CancellationToken cancellationToken = default) => inner.ReadAsync(provider, section, cancellationToken);
        public Task<CliConfigStoredSection> WriteAsync(string provider, string section, IReadOnlyDictionary<string, JsonNode?> changes, long? expectedVersion = null, CancellationToken cancellationToken = default) =>
            ++_writes == failOnWrite ? throw new IOException("disk full") : inner.WriteAsync(provider, section, changes, expectedVersion, cancellationToken);
    }

    [Fact]
    public async Task AFailureAfterTheConnectionWasCreated_RemovesItAgain_AndKeepsTheOldSettings()
    {
        using var rig = await ConnectionsTestRig.StartAsync();
        var inner = new InMemoryConfigStore();
        var sections = Db();
        await Stored(inner, "databases", sections, ("name", "main"), ("dialect", "sqlite"), ("connectionString", "app.db"), ("migrationsFolder", "m"));
        var provider = new CliStoredConfigProvider(new CliStoredConfigProviderOptions { Id = "databases", Title = "databases", Sections = sections });
        // the first write sets the new setting, the second clears the old keys
        await provider.AttachStoreAsync(new FailingConfigStore(inner, 2));
        var before = await Section(inner, "databases");
        var log = new LevelLogger();
        await CliConnectionUpgrade.RunAsync(Args(rig, provider, "databases", sections, log));
        Assert.True(JsonNode.DeepEquals(before, await Section(inner, "databases")));
        Assert.Equal(0, rig.Connections.List().Total);
        Assert.Empty(rig.Connections.Upgraded());
        Assert.Contains("disk full", string.Join("\n", log.Warnings));
    }

    [Fact]
    public async Task TheMovedSecretIsInTheVault_AndTheOldSettingIsCleared()
    {
        using var rig = await ConnectionsTestRig.StartAsync();
        var store = new InMemoryConfigStore();
        var sections = Db();
        var provider = await Stored(store, "databases", sections, ("name", "main"), ("dialect", "postgres"), ("connectionString", "postgres://u:literal-secret-1@h/d"));
        await CliConnectionUpgrade.RunAsync(Args(rig, provider, "databases", sections, new LevelLogger()));
        Assert.Equal("postgres://u:literal-secret-1@h/d", rig.Secrets.Get("connection:main:connectionString"));
        Assert.DoesNotContain("literal-secret-1", (await Section(store, "databases")).ToJsonString());
        Assert.DoesNotContain("literal-secret-1", rig.Connections.Get("main")!.ToJson().ToJsonString());
    }

    [Fact]
    public async Task ASecretKeptInTheVaultUnderTheOldKey_MovesToTheConnection_AndTheOldManagedSecretGoes()
    {
        using var rig = await ConnectionsTestRig.StartAsync();
        await rig.Secrets.SetAsync("config:cache-redis:settings:url", "redis://:pw-secret-2@h:6379/0", new Qodalis.Cli.Abstractions.Secrets.CliSecretSetOptions { Owner = null, Managed = true });
        var sections = new List<CliConfigSectionDefinition>
        {
            new() { Id = "settings", Settings = [new() { Key = "connection", Type = CliConfigEntryTypes.Connection, Connection = new() { Kind = "redis", Legacy = new() { From = "url", Type = "redis" } } }] },
        };
        var store = new InMemoryConfigStore();
        var provider = await Stored(store, "cache-redis", sections, ("url", "secret://config:cache-redis:settings:url"));
        await CliConnectionUpgrade.RunAsync(Args(rig, provider, "cache-redis", sections, new LevelLogger()));
        Assert.Equal("redis://:pw-secret-2@h:6379/0", rig.Connections.Resolve("cache-redis")!.ConnectionString);
        Assert.True(JsonNode.DeepEquals(new JsonObject { ["connection"] = "cache-redis" }, await Section(store, "cache-redis")));
        Assert.Null(rig.Secrets.DescribeSync("config:cache-redis:settings:url"));
    }

    [Fact]
    public async Task APluginVersionWithoutLegacyDeclarations_IsNotTouched()
    {
        using var rig = await ConnectionsTestRig.StartAsync();
        var sections = new List<CliConfigSectionDefinition> { new() { Id = "settings", Settings = [new() { Key = "connectionString", Type = CliConfigEntryTypes.String }] } };
        var store = new InMemoryConfigStore();
        var provider = await Stored(store, "databases", sections, ("connectionString", "postgres://h/d"));
        await CliConnectionUpgrade.RunAsync(Args(rig, provider, "databases", sections, new LevelLogger()));
        Assert.Empty(rig.Connections.Upgraded());
        Assert.Equal(0, rig.Connections.List().Total);
        Assert.Equal("postgres://h/d", (await Section(store, "databases"))["connectionString"]!.GetValue<string>());
    }

    [Fact]
    public async Task CodeOptionsUnderOldKeys_BecomeACodeConnection_AndWarnOnce_NamingTheOption_ThePluginIsPointedAtItForTheRun()
    {
        using var rig = await ConnectionsTestRig.StartAsync();
        var store = new InMemoryConfigStore();
        var log = new LevelLogger();
        var sections = Db();
        var provider = await Stored(store, "databases", sections);
        await CliConnectionUpgrade.RunAsync(Args(rig, provider, "databases", sections, log, new JsonObject { ["connectionString"] = "postgres://code/db", ["dialect"] = "postgres" }));
        var warning = Assert.Single(log.Warnings);
        Assert.Contains("connectionString", warning);
        Assert.Matches("declare a connection", warning);
        var record = rig.Connections.Get("main")!;
        Assert.Equal(CliConnectionOrigins.Code, record.Origin);
        Assert.Equal("postgres", record.Type);
        Assert.Equal("main", provider.GetValue("settings", "connection")!.GetValue<string>());
        Assert.Equal(0, (await store.ReadAsync("databases", "settings")).Values.Count);
        Assert.Empty(rig.Connections.Upgraded());
    }

    [Fact]
    public async Task AnEmptyOldValueTheVersionOfThePluginHadNoDefaultFor_AndFieldDefaults_KeepTheStorageOfASQLiteFile()
    {
        // the old plugin opened <data dir>/data.db when it existed: that file is its storage (only then: the upgrade invents no database)
        using var rig = await ConnectionsTestRig.StartAsync();
        Directory.CreateDirectory(Path.Combine(rig.Dir.Path, "plugin-data"));
        File.WriteAllBytes(Path.Combine(rig.Dir.Path, "plugin-data", "data.db"), []);
        var sections = new List<CliConfigSectionDefinition>
        {
            new()
            {
                Id = "settings",
                Settings =
                [
                    new()
                    {
                        Key = "connection", Type = CliConfigEntryTypes.Connection,
                        Connection = new() { Kind = "sql", Legacy = new() { From = "connectionString", TypeFrom = "dialect", TypeDefault = "sqlite", FieldDefaults = new() { ["file"] = "data.db" } } },
                    },
                    new() { Key = "tablePrefix", Type = CliConfigEntryTypes.String },
                ],
            },
        };
        var store = new InMemoryConfigStore();
        var provider = await Stored(store, "users-efcore", sections, ("tablePrefix", "Q_"));
        await CliConnectionUpgrade.RunAsync(Args(rig, provider, "users-efcore", sections, new LevelLogger()));
        var resolved = rig.Connections.Resolve("users-efcore")!;
        Assert.Equal("sqlite", resolved.Type);
        Assert.Equal(Path.Combine(rig.Dir.Path, "plugin-data", "data.db"), resolved.Settings["file"]!.GetValue<string>());
        Assert.Equal("users-efcore", (await Section(store, "users-efcore"))["connection"]!.GetValue<string>());
        Assert.Equal("Q_", (await Section(store, "users-efcore"))["tablePrefix"]!.GetValue<string>());
    }
}
