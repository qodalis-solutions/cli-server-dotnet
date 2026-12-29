using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Config;
using Qodalis.Cli.Abstractions.Connections;
using Qodalis.Cli.Abstractions.Secrets;
using Qodalis.Cli.Connections;
using Qodalis.Cli.Plugin.Cache.Redis;
using Qodalis.Cli.Plugin.Databases;
using Qodalis.Cli.Plugin.Databases.EfCore;
using Qodalis.Cli.Plugin.Events.RabbitMq;
using Qodalis.Cli.Secrets;
using Qodalis.Cli.Tests.Secrets;

namespace Qodalis.Cli.Tests.Connections;

/// <summary>
/// The upgrade of a plugin's old settings stopped after each individual write (the process dies: the writes after it never happen, the undo path does not run) and started again:
/// nothing is lost (until the new setting is written the old values still resolve the database, after it the connection does), nothing is left in plaintext, the resolution is the
/// one of an uninterrupted run, and no duplicate connection or old managed secret is left behind.
/// </summary>
public sealed class UpgradeInterruptionTests
{
    private const string Password = "Zs3cretPw9";

    /// <summary>Counts the writes of the three stores (settings, connections, vault) and drops every write after the <see cref="StopAfter"/>-th: the process died there.</summary>
    private sealed class Gate
    {
        public int StopAfter = int.MaxValue;
        public int Writes;

        public bool Take()
        {
            if (Writes >= StopAfter) return false;
            Writes++;
            return true;
        }
    }

    private sealed class GatedConfig(ICliConfigStore inner, Gate gate) : ICliConfigStore
    {
        public string Source => inner.Source;
        public Task<CliConfigStoredSection> ReadAsync(string provider, string section, CancellationToken cancellationToken = default) => inner.ReadAsync(provider, section, cancellationToken);

        public Task<CliConfigStoredSection> WriteAsync(string provider, string section, IReadOnlyDictionary<string, JsonNode?> changes, long? expectedVersion = null, CancellationToken cancellationToken = default) =>
            gate.Take() ? inner.WriteAsync(provider, section, changes, expectedVersion, cancellationToken) : inner.ReadAsync(provider, section, cancellationToken);
    }

    private sealed class GatedConnections(ICliConnectionStore inner, Gate gate) : ICliConnectionStore
    {
        public bool Shared => false;
        public Task<CliConnectionDocument> LoadAsync() => inner.LoadAsync();
        public Task PutItemAsync(CliStoredConnection record, long? expectedVersion = null) => gate.Take() ? inner.PutItemAsync(record, expectedVersion) : Task.CompletedTask;
        public Task<bool> DeleteItemAsync(string name) => gate.Take() ? inner.DeleteItemAsync(name) : Task.FromResult(false);
        public Task PutDefaultsAsync(IReadOnlyDictionary<string, string> defaults) => gate.Take() ? inner.PutDefaultsAsync(defaults) : Task.CompletedTask;
        public Task PutUpgradedAsync(IReadOnlyList<string> upgraded) => gate.Take() ? inner.PutUpgradedAsync(upgraded) : Task.CompletedTask;
    }

    private sealed class GatedSecrets(ICliSecretStore inner, Gate gate) : ICliSecretStore
    {
        public bool Shared => false;
        public Task<IReadOnlyList<CliSecretRecord>> ListAsync(CancellationToken cancellationToken = default) => inner.ListAsync(cancellationToken);
        public Task<CliSecretRecord?> GetAsync(string name, CancellationToken cancellationToken = default) => inner.GetAsync(name, cancellationToken);
        public Task PutAsync(CliSecretRecord record, long? expectedVersion = null, CancellationToken cancellationToken = default) => gate.Take() ? inner.PutAsync(record, expectedVersion, cancellationToken) : Task.CompletedTask;
        public Task<bool> DeleteAsync(string name, CancellationToken cancellationToken = default) => gate.Take() ? inner.DeleteAsync(name, cancellationToken) : Task.FromResult(false);
    }

    /// <summary>One plugin kind: its settings and the old values an install of it had stored.</summary>
    public sealed record Kind(string Id, Func<List<CliConfigSectionDefinition>> Sections, JsonObject Stored, bool PasswordInString, bool ManagedReference = false)
    {
        public override string ToString() => $"{Id}{(ManagedReference ? " (a managed secret)" : "")}";
    }

    private static List<CliConfigSectionDefinition> Of(IEnumerable<CliConfigSettingDefinition> settings) => [new() { Id = "settings", Settings = [.. settings] }];

    private static JsonObject O(params (string, JsonNode?)[] pairs)
    {
        var o = new JsonObject();
        foreach (var (k, v) in pairs) o[k] = v;
        return o;
    }

    public static IEnumerable<object[]> Kinds() =>
    [
        [new Kind("audit-efcore", () => Of(CliEfPluginEntries.DatabaseSettings("audit.db")), O(("dialect", "postgres"), ("connectionString", $"Host=pg.example.com;Database=app;Password={Password}")), true)],
        [new Kind("audit-efcore", () => Of(CliEfPluginEntries.DatabaseSettings("audit.db")), O(("dialect", "sqlite"), ("connectionString", "app.db")), false)],
        [new Kind("audit-efcore", () => Of(CliEfPluginEntries.DatabaseSettings("audit.db")), O(("dialect", "postgres"), ("connectionString", CliSecretReferences.Of("old-conn"))), true, ManagedReference: true)],
        [new Kind("database-postgres", () => Of(new FakePostgresDriverEntry().Settings), O(("connectionString", $"Host=old.example.com;Database=app;Password={Password}")), true)],
        [new Kind("databases", () => Of(DatabasesPluginEntry.Settings), O(("name", "main"), ("dialect", "postgres"), ("connectionString", $"Host=db.example.com;Database=app;Password={Password}")), true)],
        [new Kind("cache-redis", () => Of(CacheRedisPluginEntry.Settings), O(("url", $"redis://:{Password}@127.0.0.1:6379/1"), ("keyPrefix", "p:")), true)],
        [new Kind("events-rabbitmq", () => Of(EventsRabbitMqPluginEntry.Settings), O(("url", $"amqp://u:{Password}@127.0.0.1:5672/vh"), ("exchange", "x")), true)],
    ];

    private static readonly string[] OldKeys = ["dialect", "connectionString", "url", "name"];

    /// <summary>The disk: what survives a stop.</summary>
    private sealed class World : IDisposable
    {
        public SecretsTempDir Dir { get; } = new();
        public InMemoryConfigStore Config { get; } = new();

        public string DataDir => Path.Combine(Dir.Path, "plugin-data");

        /// <summary>Starts the vault, the connections and the settings over the disk, runs <paramref name="act"/>, and shuts them down (a start after a stop reads what the disk holds).</summary>
        public async Task<T> WithAsync<T>(Kind kind, Gate gate, Func<CliSecrets, CliConnections, CliStoredConfigProvider, Task<T>> act)
        {
            var logger = new SecretsTestLogger();
            var secrets = new CliSecrets(new CliSecretsOptions { Store = new GatedSecrets(new JsonFileSecretStore(Dir.File("secrets.json")), gate), Keys = SecretsFixtures.KeysOf(1), Logger = logger });
            await secrets.StartAsync();
            var connections = new CliConnections(new CliConnectionsOptions
            {
                Store = new GatedConnections(new JsonFileConnectionStore(Dir.File("connections.json")), gate), Secrets = secrets, Logger = logger, DataDir = Dir.Path, TestTimeout = TimeSpan.FromSeconds(10),
            });
            await connections.StartAsync();
            var provider = new CliStoredConfigProvider(new CliStoredConfigProviderOptions { Id = kind.Id, Title = kind.Id, Sections = kind.Sections() });
            await provider.AttachStoreAsync(new GatedConfig(Config, gate));
            try { return await act(secrets, connections, provider); }
            finally
            {
                connections.Stop();
                secrets.Stop();
            }
        }

        public Task UpgradeAsync(Kind kind, Gate gate, LevelLogger log) =>
            WithAsync(kind, gate, async (secrets, connections, provider) =>
            {
                await CliConnectionUpgrade.RunAsync(new CliUpgradeArgs
                {
                    PluginId = kind.Id, Provider = provider, Sections = provider.Definitions, Connections = connections, Secrets = secrets, DataDir = Path.Combine(DataDir, kind.Id), Logger = log,
                });
                return 0;
            });

        public async Task SeedAsync(Kind kind)
        {
            var values = kind.Stored.ToDictionary(kv => kv.Key, kv => (JsonNode?)kv.Value?.DeepClone());
            if (kind.ManagedReference)
            {
                await WithAsync(kind, new Gate(), async (secrets, _, _) =>
                {
                    await secrets.SetAsync("old-conn", $"Host=pg.example.com;Database=app;Password={Password}", CliSecretSetOptions.OwnedBy(kind.Id, "old", managed: true));
                    return 0;
                });
            }
            await Config.WriteAsync(kind.Id, "settings", values, null);
        }

        public async Task<JsonObject> ValuesAsync(Kind kind)
        {
            var o = new JsonObject();
            foreach (var kv in (await Config.ReadAsync(kind.Id, "settings")).Values) o[kv.Key] = kv.Value?.DeepClone();
            return o;
        }

        /// <summary>What the plugin resolves now: the connection its setting names (its string), else the old string still stored (the old path, through the vault for a reference), else nothing.</summary>
        public async Task<(string Via, string? Value)> ResolvedAsync(Kind kind) =>
            await WithAsync(kind, new Gate(), async (secrets, connections, _) =>
            {
                var values = await ValuesAsync(kind);
                if (values["connection"]?.GetValue<string>() is { Length: > 0 } name) return ("connection", connections.Resolve(name)?.ConnectionString?.Replace(Dir.Path, "<dir>"));
                var text = (values["connectionString"] ?? values["url"])?.GetValue<string>();
                return ("old", text != null && CliSecretReferences.IsReference(text) ? secrets.Get(CliSecretReferences.NameOf(text)) : text);
            });

        public string Everything()
        {
            var text = new System.Text.StringBuilder();
            foreach (var file in new[] { "connections.json", "secrets.json" })
                if (File.Exists(Dir.File(file))) text.Append(File.ReadAllText(Dir.File(file)));
            return text.ToString();
        }

        public void Dispose() => Dir.Dispose();
    }

    /// <summary>The kind of a row of <see cref="UpgradeKeepsEveryInstallTests"/> (ef, driver, databases, redis, rabbit).</summary>
    public static Kind KindOf(string row) => (Kind)Kinds().ElementAt(row switch { "ef" => 0, "driver" => 3, "databases" => 4, "redis" => 5, _ => 6 })[0];

    [Theory]
    [MemberData(nameof(Kinds))]
    public Task AStopAfterAnyWrite_ThenTheStepAgain_LosesNothingAndLeavesNothingInPlaintext(Kind kind) => CheckAsync(kind);

    internal static async Task CheckAsync(Kind kind)
    {
        // An uninterrupted run: what the plugin ends on, and how many writes that takes
        using var reference = new World();
        await reference.SeedAsync(kind);
        var counted = new Gate();
        await reference.UpgradeAsync(kind, counted, new LevelLogger());
        var expectedValues = await reference.ValuesAsync(kind);
        var expectedName = expectedValues["connection"]!.GetValue<string>();
        var (via, expectedString) = await reference.ResolvedAsync(kind);
        Assert.Equal("connection", via);
        Assert.NotNull(expectedString);
        // What the old values resolved to: the string itself, or the secret it referenced
        var original = kind.ManagedReference ? $"Host=pg.example.com;Database=app;Password={Password}" : (kind.Stored["connectionString"] ?? kind.Stored["url"])!.GetValue<string>();
        var expectedCount = await reference.WithAsync(kind, new Gate(), (_, connections, _) => Task.FromResult(connections.List().Total));
        Assert.True(counted.Writes >= 3, $"only {counted.Writes} writes");

        for (var stopAfter = 0; stopAfter <= counted.Writes; stopAfter++)
        {
            var step = $"stopped after write {stopAfter} of {counted.Writes}";
            using var world = new World();
            await world.SeedAsync(kind);
            await world.UpgradeAsync(kind, new Gate { StopAfter = stopAfter }, new LevelLogger());

            // At the stop: the plugin still resolves its database, through the old values or through the connection
            var atStop = await world.ResolvedAsync(kind);
            Assert.True(atStop.Value == (atStop.Via == "connection" ? expectedString : original), $"{step}: it resolved a different database ({atStop.Via})");

            // The step again (and once more: nothing changes)
            for (var run = 0; run < 2; run++)
            {
                var log = new LevelLogger();
                await world.UpgradeAsync(kind, new Gate(), log);
                Assert.True(log.Warnings.Count == 0, $"{step}: {string.Join("; ", log.Warnings)}");
            }
            var values = await world.ValuesAsync(kind);
            Assert.True(expectedName == values["connection"]?.GetValue<string>(), $"{step}: the setting is {values["connection"]}");
            foreach (var old in OldKeys) Assert.True(expectedValues.ContainsKey(old) == values.ContainsKey(old), $"{step}: the old key {old} is {(values.ContainsKey(old) ? "left" : "gone")}");
            Assert.Equal(("connection", expectedString), await world.ResolvedAsync(kind));
            Assert.True(expectedCount == await world.WithAsync(kind, new Gate(), (_, connections, _) => Task.FromResult(connections.List().Total)), $"{step}: a connection is left over or missing");
            Assert.Contains(kind.Id, await world.WithAsync(kind, new Gate(), (_, connections, _) => Task.FromResult(connections.Upgraded())));
            if (kind.PasswordInString)
            {
                Assert.DoesNotContain(Password, values.ToJsonString());
                Assert.DoesNotContain(Password, world.Everything());
            }
            if (kind.ManagedReference) Assert.Null(await world.WithAsync(kind, new Gate(), (secrets, _, _) => Task.FromResult(secrets.DescribeSync("old-conn"))));
        }
    }
}
