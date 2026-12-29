using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Cache;
using Qodalis.Server.Abstractions.Connections;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Audit.EfCore;
using Qodalis.Server.Plugin.Cache.Redis;
using Qodalis.Server.Plugin.Databases;
using Qodalis.Server.Plugin.Events.RabbitMq;
using Qodalis.Server.Plugin.Tasks.EfCore;
using Qodalis.Server.Plugins;
using Qodalis.Server.Tests.Helpers;
using Qodalis.Server.Tests.Secrets;
using RabbitMQ.Client;
using StackExchange.Redis;
using static Qodalis.Server.Tests.Connections.PluginConnectionsSupport;

namespace Qodalis.Server.Tests.Connections;

/// <summary>
/// Every plugin kind that picks a connection (EF store, driver plugin, databases, Redis cache, RabbitMQ events) keeps resolving the database it resolved before the upgrade of its old settings:
/// the first start (the old settings in use, the upgrade step runs once the server started), a restart (the converted settings) and a second restart (the step run again).
/// The server has no database of its own: a plugin that existed with nothing configured ends with an explicit <c>none</c> (needs configuration, or its own file), so a connection an administrator
/// creates later, the first of its kind and so the default, never captures it. A plugin installed later (or on a fresh server) keeps an empty setting: empty means the default of its kind.
/// </summary>
[Collection(ProcessEnvironment.Collection)]
public sealed class UpgradeKeepsEveryInstallTests
{
    private const string Secret = "a-secret-that-is-at-least-32-characters-long";
    private const string NeedsConfiguration = "needs-configuration";
    private const string NoDatabase = "none";

    /// <summary>What a row says: the old settings, how they were given, what the plugin resolved before the upgrade and what the upgrade leaves.</summary>
    public sealed record Row(string Kind, string Scenario, JsonObject? Stored, JsonObject? Code, string? EnvValue, bool FileOnDisk, string Expected, string? ConvertedTo, bool CodeConnection = false, bool TwoPlugins = false,
        bool Fresh = false, string? AfterAdmin = null, string? Written = null)
    {
        public override string ToString() => $"{Kind}: {Scenario}";
    }

    // Rows. Fresh: the plugin is new (nothing of it existed before), so empty means the default of its kind: AfterAdmin is what it resolves to once an administrator created the first
    // connection of the kind. Written: the explicit value the upgrade leaves in the connection setting of a plugin that existed with nothing to convert (none), when the row converts nothing.

    private static JsonObject O(params (string, JsonNode?)[] pairs)
    {
        var o = new JsonObject();
        foreach (var (k, v) in pairs) o[k] = v;
        return o;
    }

    /// <summary>The rows. <c>{dir}</c> in an expected target is the data folder of the run.</summary>
    public static IEnumerable<object[]> Rows()
    {
        var rows = new List<Row>
        {
            // EF Core store (audit)
            new("ef", "a stored connection string", O(("dialect", "sqlite"), ("connectionString", "app.db")), null, null, false, "Data Source={dir}/plugin-data/audit-efcore/app.db", "audit-efcore"),
            new("ef", "a stored postgres string", O(("dialect", "postgres"), ("connectionString", "Host=pg.example.com;Database=app")), null, null, false, "Host=pg.example.com;Database=app", "audit-efcore"),
            new("ef", "a code-configured string", null, O(("dialect", "sqlite"), ("connectionString", "code.db")), null, false, "Data Source={dir}/plugin-data/audit-efcore/code.db", "audit-efcore", CodeConnection: true),
            new("ef", "nothing but the sqlite file on disk", null, null, null, true, "Data Source={dir}/plugin-data/audit-efcore/audit.db", "audit-efcore"),
            new("ef", "nothing at all", null, null, null, false, NeedsConfiguration, null, Written: "none"),
            new("ef", "only a table prefix stored", O(("tablePrefix", "Zz")), null, null, false, NeedsConfiguration, null, Written: "none"),
            new("ef", "dialect postgres with an empty string", O(("dialect", "postgres")), null, null, false, NeedsConfiguration, null),
            new("ef", "a stop after each write", null, null, null, false, "", null),
            new("ef", "a stored none", O(("connection", "none")), null, null, false, NeedsConfiguration, null, Written: "none"),
            new("ef", "a stored none with its own file on disk", O(("connection", "none")), null, null, true, "Data Source={dir}/plugin-data/audit-efcore/audit.db", null, Written: "none"),
            new("ef", "a new plugin: empty means the default connection", null, null, null, false, NeedsConfiguration, null, Fresh: true, AfterAdmin: "Data Source={dir}/later-sql.db"),
            new("ef", "two plugins sharing one string", O(("dialect", "sqlite"), ("connectionString", "{dir}/shared.db")), null, null, false, "Data Source={dir}/shared.db", "audit-efcore", TwoPlugins: true),
            // Driver plugin (database-postgres)
            new("driver", "a stored connection string", O(("connectionString", "Host=old.example.com;Database=app")), null, null, false, "Host=old.example.com;Database=app", "database-postgres"),
            new("driver", "a code-configured string", null, O(("connectionString", "Host=code.example.com;Database=app")), null, false, "Host=code.example.com;Database=app", "database-postgres", CodeConnection: true),
            new("driver", "nothing at all", null, null, null, false, NeedsConfiguration, null, Written: "none"),
            new("driver", "a stop after each write", null, null, null, false, "", null),
            new("driver", "a stored none", O(("connection", "none")), null, null, false, NeedsConfiguration, null, Written: "none"),
            // Databases plugin
            new("databases", "a stored connection string", O(("name", "main"), ("dialect", "sqlite"), ("connectionString", "app.db")), null, null, false, "marker:old", "main"),
            new("databases", "a code-configured string", null, O(("name", "main"), ("dialect", "sqlite"), ("connectionString", "app.db")), null, false, "marker:old", "main", CodeConnection: true),
            new("databases", "nothing at all", null, null, null, false, NoDatabase, null, Written: "none"),
            new("databases", "a stored none", O(("connection", "none")), null, null, false, NoDatabase, null, Written: "none"),
            new("databases", "a stop after each write", null, null, null, false, "", null),
            new("databases", "dialect postgres with an empty string", O(("dialect", "postgres")), null, null, false, NeedsConfiguration, null),
            // Redis cache
            new("redis", "a stored url", O(("url", "redis://:oldpass@127.0.0.1:6379/2")), null, null, false, "127.0.0.1:6379|oldpass|2", "cache-redis"),
            new("redis", "a code-configured url", null, O(("url", "redis://:codepass@127.0.0.1:6380/1")), null, false, "127.0.0.1:6380|codepass|1", "cache-redis", CodeConnection: true),
            new("redis", "an env-configured url", null, null, "redis://:envpass@127.0.0.1:3/0", false, "127.0.0.1:3|envpass|0", null, Written: "none"),
            new("redis", "nothing at all", null, null, null, false, NeedsConfiguration, null, Written: "none"),
            new("redis", "a stored none", O(("connection", "none")), null, null, false, NeedsConfiguration, null, Written: "none"),
            new("redis", "a stored none keeps the environment url", O(("connection", "none")), null, "redis://:envpass@127.0.0.1:3/0", false, "127.0.0.1:3|envpass|0", null, Written: "none"),
            new("redis", "a new plugin: empty means the default connection", null, null, null, false, NeedsConfiguration, null, Fresh: true, AfterAdmin: "later-redis-host:6379||0"),
            new("redis", "a stop after each write", null, null, null, false, "", null),
            // RabbitMQ events
            new("rabbit", "a stored url", O(("url", "amqp://old-user:old-pass@127.0.0.1:2/vh")), null, null, false, "127.0.0.1:2|old-user|old-pass|vh", "events-rabbitmq"),
            new("rabbit", "a code-configured url", null, O(("url", "amqp://code-user:code-pass@127.0.0.1:4/vc")), null, false, "127.0.0.1:4|code-user|code-pass|vc", "events-rabbitmq", CodeConnection: true),
            new("rabbit", "an env-configured url", null, null, "amqp://env-user:env-pass@127.0.0.1:3/ve", false, "127.0.0.1:3|env-user|env-pass|ve", null, Written: "none"),
            new("rabbit", "nothing at all", null, null, null, false, NeedsConfiguration, null, Written: "none"),
            new("rabbit", "a stored none", O(("connection", "none")), null, null, false, NeedsConfiguration, null, Written: "none"),
            new("rabbit", "a new plugin: empty means the default connection", null, null, null, false, NeedsConfiguration, null, Fresh: true, AfterAdmin: "later-mq-host:5672|guest|guest|/"),
            new("rabbit", "a stop after each write", null, null, null, false, "", null),
        };
        return rows.Select(r => new object[] { r });
    }

    private static string PluginIdOf(string kind) => kind switch { "ef" => "audit-efcore", "driver" => "database-postgres", "databases" => "databases", "redis" => "cache-redis", _ => "events-rabbitmq" };

    private static string KindOfConnection(string kind) => kind switch { "ef" or "driver" or "databases" => "sql", "redis" => "redis", _ => "rabbitmq" };

    private static Task<Run> StartAsync(string dir, Row row, JsonObject? code, string[]? plugins = null)
    {
        var id = PluginIdOf(row.Kind);
        return PluginConnectionsSupport.StartAsync(dir, id, qd =>
        {
            switch (row.Kind)
            {
                case "ef":
                    qd.AddPlugin(new AuditEfCorePluginEntry(), code, "audit-efcore");
                    if (row.TwoPlugins) qd.AddPlugin(new TasksEfCorePluginEntry(), code, "tasks-efcore");
                    break;
                case "driver": qd.AddPlugin(new FakePostgresDriverEntry(), code, id); break;
                case "databases": qd.AddPlugin(new DatabasesPluginEntry(), code, id); break;
                case "redis": qd.AddPlugin(new CacheRedisPluginEntry(), code, id); break;
                default:
                    var all = code?.DeepClone().AsObject() ?? [];
                    all["secret"] = Secret;
                    qd.AddPlugin(new EventsRabbitMqPluginEntry(), all, id);
                    break;
            }
        });
    }

    private static string StateOf(Run run, string id) => run.Host.Service<QdServerPlugins>().States().Single(s => s.Name == id).Status;

    /// <summary>The database the plugin resolved, as a comparable text: its connection, a marker read from it, or needs-configuration.</summary>
    private static async Task<string> TargetAsync(Run run, Row row)
    {
        var id = PluginIdOf(row.Kind);
        switch (row.Kind)
        {
            case "ef":
                string Ef(string plugin, Func<IServiceProvider, (string? ConnectionString, string? Provider)> open) =>
                    StateOf(run, plugin) == QdServerPluginStatuses.Loaded ? open(run.Services).ConnectionString! : NeedsConfiguration;
                var audit = EfStoreProbe.Of<AuditEfCorePluginEntry, Qodalis.Server.Plugin.Audit.EfCore.AuditStorageDbContext>("audit-efcore", "audit.db");
                var first = Ef("audit-efcore", audit.Open);
                if (!row.TwoPlugins) return first;
                var tasks = EfStoreProbe.Of<TasksEfCorePluginEntry, Qodalis.Server.Plugin.Tasks.EfCore.TasksDbContext>("tasks-efcore", "tasks.db");
                var second = Ef("tasks-efcore", tasks.Open);
                return first == second ? first : $"{first} != {second}";
            case "driver":
                return StateOf(run, id) == QdServerPluginStatuses.Loaded ? run.Builder.DatabaseDrivers.Find("postgres")?.ConnectionString ?? NeedsConfiguration : NeedsConfiguration;
            case "databases":
                if (StateOf(run, id) == QdServerPluginStatuses.NeedsConfiguration) return NeedsConfiguration;
                var runner = run.Host.Service<QdDatabases>().Database("main");
                if (runner == null) return NoDatabase;
                var rows = await runner.WithSessionAsync(s => s.QueryAsync("SELECT v FROM marker"));
                return "marker:" + rows[0]["v"];
            case "redis":
                var redis = run.Services.GetServices<IQdCacheStore>().Select(s => s switch { HybridCacheStore h => h.Redis, RedisCacheStore r => r, _ => null }).FirstOrDefault(s => s != null);
                if (StateOf(run, id) != QdServerPluginStatuses.Loaded || redis == null) return NeedsConfiguration;
                var o = redis.CurrentConfiguration()!;
                var ep = Assert.Single(o.EndPoints);
                var host = ep is System.Net.DnsEndPoint d ? $"{d.Host}:{d.Port}" : ep.ToString()!;
                return $"{host}|{o.Password}|{o.DefaultDatabase ?? 0}";
            default:
                var transport = run.Services.GetServices<IQdEventTransport>().OfType<RabbitEventTransport>().FirstOrDefault();
                if (StateOf(run, id) != QdServerPluginStatuses.Loaded || transport == null) return NeedsConfiguration;
                var f = new ConnectionFactory { Uri = new Uri(transport.CurrentUrl) };
                return $"{f.Endpoint.HostName}:{f.Endpoint.Port}|{f.UserName}|{f.Password}|{f.VirtualHost}";
        }
    }

    /// <summary>What an administrator who sets up connections later does: the first connection of the row's kind (it becomes the default of its kind).</summary>
    private static async Task CreateLaterAsync(Run run, Row row, string dir)
    {
        var connections = run.Builder.Connections!;
        switch (row.Kind)
        {
            case "redis": await connections.CreateAsync(new QdConnectionInput { Name = "later-redis", Type = "redis", Settings = new JsonObject { ["host"] = "later-redis-host", ["port"] = 6379 } }); break;
            case "rabbit": await connections.CreateAsync(new QdConnectionInput { Name = "later-mq", Type = "rabbitmq", Settings = new JsonObject { ["host"] = "later-mq-host", ["port"] = 5672 } }); break;
            default: await connections.CreateAsync(new QdConnectionInput { Name = "later-sql", Type = "sqlite", Settings = new JsonObject { ["file"] = Path.Combine(dir, "later-sql.db") } }); break;
        }
    }

    /// <summary>
    /// The state of the server before the first start. A server that existed before the feature has a file of its own in the data folder (here the settings of some other plugin): every plugin of its
    /// first start existed, whether or not it has a folder or settings of its own. A fresh server has nothing: every plugin is new.
    /// </summary>
    private static void SeedExisting(string dir, Row row)
    {
        if (row.Fresh) return;
        File.WriteAllText(Path.Combine(dir, "plugin-settings.json"), new JsonObject { ["unrelated"] = new JsonObject { ["settings"] = new JsonObject { ["version"] = 1, ["values"] = new JsonObject { ["x"] = 1 } } } }.ToJsonString());
    }

    private static void SeedMarkerDatabase(string dir)
    {
        var folder = Path.Combine(dir, "plugin-data", "databases");
        Directory.CreateDirectory(folder);
        using var c = new SqliteConnection($"Data Source={Path.Combine(folder, "app.db")}");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "CREATE TABLE marker (v TEXT); INSERT INTO marker VALUES ('old')";
        cmd.ExecuteNonQuery();
    }

    [Theory]
    [MemberData(nameof(Rows))]
    public async Task UpgradeKeepsEveryInstallOnItsDatabase(Row row)
    {
        // The process stops after each individual write of the upgrade and the step runs again: nothing lost, nothing left in plaintext, the same resolution
        if (row.Scenario == "a stop after each write")
        {
            await UpgradeInterruptionTests.CheckAsync(UpgradeInterruptionTests.KindOf(row.Kind));
            return;
        }
        using var clearRedis = Env("QD_CACHE_REDIS_URL", row.Kind == "redis" ? row.EnvValue : null);
        using var clearRabbit = Env("QD_RABBITMQ_URL", row.Kind == "rabbit" ? row.EnvValue : null);
        using var clearSecret = Env("QD_EVENTS_SECRET", null);
        using var dir = new SecretsTempDir();
        var id = PluginIdOf(row.Kind);
        var expected = row.Expected.Replace("{dir}", dir.Path);
        if (row.Kind == "databases" && (row.Stored != null || row.Code != null) && row.Expected.StartsWith("marker", StringComparison.Ordinal)) SeedMarkerDatabase(dir.Path);
        SeedExisting(dir.Path, row);
        if (row.FileOnDisk)
        {
            var file = Path.Combine(dir.Path, "plugin-data", id, "audit.db");
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllBytes(file, []);
        }
        JsonObject? Resolve(JsonObject? o)
        {
            if (o == null) return null;
            var copy = o.DeepClone().AsObject();
            foreach (var k in copy.Select(kv => kv.Key).ToList()) if (copy[k] is JsonValue v && v.TryGetValue<string>(out var s)) copy[k] = s.Replace("{dir}", dir.Path);
            return copy;
        }
        var stored = Resolve(row.Stored);
        var code = Resolve(row.Code);
        if (stored != null)
        {
            var all = new JsonObject { [id] = new JsonObject { ["settings"] = new JsonObject { ["version"] = 1, ["values"] = stored.DeepClone() } } };
            if (row.TwoPlugins) all["tasks-efcore"] = all[id]!.DeepClone();
            File.WriteAllText(Path.Combine(dir.Path, "plugin-settings.json"), all.ToJsonString());
        }

        // The first start: the old settings are in use, the upgrade step runs once the server started
        var firstTotal = -1;
        await using (var run = await StartAsync(dir.Path, row, code))
        {
            Assert.Equal(expected, await TargetAsync(run, row));
            var connections = run.Builder.Connections!;
            // Right after the upgrade: what it leaves
            var values = File.Exists(Path.Combine(dir.Path, "plugin-settings.json")) ? StoredValues(dir.Path, id) : [];
            // The upgrade made its connection without promoting it; after the last plugin the first created one is the default of its kind
            Assert.Equal(row.ConvertedTo != null && !row.CodeConnection ? row.ConvertedTo : null, connections.DefaultOf(KindOfConnection(row.Kind))?.Name);
            // The era marker is recorded: from the first start on a plugin without an upgrade record is new
            Assert.Contains("\"era:", File.ReadAllText(Path.Combine(dir.Path, "connections.json")));
            if (row.ConvertedTo != null && !row.CodeConnection)
            {
                Assert.Equal(row.ConvertedTo, values["connection"]?.GetValue<string>());
                Assert.Equal(row.TwoPlugins ? 1 : 1, connections.List().Total);
                Assert.Equal(QdConnectionOrigins.Stored, connections.Get(row.ConvertedTo)!.Origin);
                Assert.Contains(id, connections.Upgraded());
                foreach (var old in new[] { "dialect", "connectionString", "url", "name" }) Assert.False(values.ContainsKey(old), $"the old key {old} is left in plaintext");
            }
            else if (row.CodeConnection)
            {
                Assert.Equal(QdConnectionOrigins.Code, connections.Get(row.ConvertedTo!)!.Origin);
                Assert.DoesNotContain(id, connections.Upgraded());
                Assert.Equal(0, connections.List().Items.Count(c => c.Origin == QdConnectionOrigins.Stored));
            }
            else
            {
                Assert.Equal(0, connections.List().Total);
                // A plugin that existed holds an explicit value (none); a new plugin keeps an empty one (the default of its kind); either way it is recorded, unless old values wait for a connection
                Assert.Equal(row.Written, values["connection"]?.GetValue<string>());
                var waiting = row.Stored?.ContainsKey("dialect") == true && row.Written == null && !row.Fresh;
                Assert.Equal(!waiting, connections.Upgraded().Contains(id));
                if (row.Stored?.ContainsKey("dialect") == true) Assert.Equal(row.Stored["dialect"]!.GetValue<string>(), values["dialect"]?.GetValue<string>());
            }
            firstTotal = connections.List().Total;
        }

        // A restart reads the converted settings; a second one runs the step again
        for (var restart = 1; restart <= 2; restart++)
        {
            await using var again = await StartAsync(dir.Path, row, code);
            Assert.Equal(expected, await TargetAsync(again, row));
            Assert.Equal(firstTotal, again.Builder.Connections!.List().Total);
            Assert.Equal(row.ConvertedTo != null && !row.CodeConnection ? row.ConvertedTo : null, again.Builder.Connections.DefaultOf(KindOfConnection(row.Kind))?.Name);
        }

        // An administrator creates the first connection of the kind (the default of it): a plugin that existed stays where it was, a new one takes the default
        await using (var admin = await StartAsync(dir.Path, row, code)) await CreateLaterAsync(admin, row, dir.Path);
        for (var restart = 1; restart <= 2; restart++)
        {
            await using var later = await StartAsync(dir.Path, row, code);
            Assert.Equal((row.AfterAdmin ?? row.Expected).Replace("{dir}", dir.Path), await TargetAsync(later, row));
        }
    }
}
