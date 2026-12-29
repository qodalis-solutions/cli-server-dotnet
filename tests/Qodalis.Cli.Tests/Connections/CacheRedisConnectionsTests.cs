using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Abstractions.Cache;
using Qodalis.Cli.Abstractions.Config;
using Qodalis.Cli.Abstractions.Connections;
using Qodalis.Cli.Connections;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Plugin.Cache.Redis;
using Qodalis.Cli.Plugins;
using Qodalis.Cli.Secrets;
using Qodalis.Cli.Tests.Helpers;
using Qodalis.Cli.Tests.Secrets;
using StackExchange.Redis;
using static Qodalis.Cli.Tests.Connections.PluginConnectionsSupport;

namespace Qodalis.Cli.Tests.Connections;

/// <summary>The Redis cache on connections (Task A9): counterpart of the cache-redis part of cli-server-node <c>plugin-connections.test.ts</c>, plus the comma password over the wire.</summary>
[Collection(ProcessEnvironment.Collection)]
public sealed class CacheRedisConnectionsTests
{
    /// <summary>A password that every list-like or key=value form of a connection string breaks on.</summary>
    private const string Nasty = "p,w;d\"1";

    private static string Endpoint(ConfigurationOptions options) => Assert.Single(options.EndPoints) switch
    {
        System.Net.DnsEndPoint d => $"{d.Host}:{d.Port}",
        System.Net.IPEndPoint { AddressFamily: System.Net.Sockets.AddressFamily.InterNetworkV6 } ip => $"[{ip.Address}]:{ip.Port}",
        System.Net.IPEndPoint ip => $"{ip.Address}:{ip.Port}",
        var other => other.ToString()!,
    };

    private static CliResolvedConnection Resolved(JsonObject settings, string? connectionString = null) =>
        new() { Name = "r", Type = "redis", Kind = "redis", Settings = CliConnectionTypes.WithFieldDefaults(CliConnectionTypes.Builtin.First(t => t.Id == "redis").Fields, settings), ConnectionString = connectionString };

    private static CliResolvedConnection ResolvedFor(FakeRespRedis fake, string? username = null, string? password = null)
    {
        var settings = new JsonObject { ["host"] = "127.0.0.1", ["port"] = fake.Port };
        if (username != null) settings["username"] = username;
        if (password != null) settings["password"] = password;
        return Resolved(settings);
    }

    // ConfigurationOf

    [Fact]
    public void ConfigurationOf_TakesHostPortUserPasswordDatabaseAndTlsFromTheFields()
    {
        var options = CacheRedisConnections.ConfigurationOf(Resolved(new JsonObject { ["host"] = "cache.example.com", ["port"] = 6380, ["username"] = "app", ["password"] = Nasty, ["database"] = 3, ["tls"] = true }));
        Assert.Equal("cache.example.com:6380", Endpoint(options));
        Assert.Equal(("app", Nasty, 3, true), (options.User, options.Password, options.DefaultDatabase, options.Ssl));
        Assert.False(options.AbortOnConnectFail);
    }

    [Fact]
    public void ConfigurationOf_TheFieldsOfAConnectionWithoutCredentials_LeaveThemOut()
    {
        var options = CacheRedisConnections.ConfigurationOf(Resolved(new JsonObject { ["host"] = "cache" }));
        Assert.Equal("cache:6379", Endpoint(options));
        Assert.Null(options.User);
        Assert.Null(options.Password);
        Assert.Equal((0, false), (options.DefaultDatabase ?? 0, options.Ssl));
    }

    [Fact]
    public void ConfigurationOf_AnIpv6Host_IsAnEndpointWithItsPort()
    {
        var options = CacheRedisConnections.ConfigurationOf(Resolved(new JsonObject { ["host"] = "::1", ["port"] = 6390 }));
        Assert.Equal("[::1]:6390", Endpoint(options));
    }

    [Fact]
    public void ConfigurationOf_KeepsTheClientsShortTimeoutsOfTheStore()
    {
        var options = CacheRedisConnections.ConfigurationOf(Resolved(new JsonObject { ["host"] = "cache" }));
        var parsed = RedisCacheStore.ParseUrl("redis://cache:6379");
        Assert.Equal((parsed.ConnectTimeout, parsed.ConnectRetry, parsed.SyncTimeout, parsed.AsyncTimeout), (options.ConnectTimeout, options.ConnectRetry, options.SyncTimeout, options.AsyncTimeout));
    }

    [Theory]
    [InlineData("redis://:oldpass@old-host:6380/2", "old-host:6380", null, "oldpass", 2, false)]
    [InlineData("rediss://u:pw@secure:6379", "secure:6379", "u", "pw", null, true)]
    [InlineData("cache:6379,password=pw,ssl=true,defaultDatabase=4", "cache:6379", null, "pw", 4, true)]
    public void ConfigurationOf_AnOverrideString_IsParsedAsTheOldUrlWas(string overrideString, string endpoint, string? user, string? password, int? database, bool tls)
    {
        var options = CacheRedisConnections.ConfigurationOf(Resolved(new JsonObject { ["connectionString"] = overrideString }, overrideString));
        Assert.Equal(endpoint, Endpoint(options));
        Assert.Equal((user, password, database, tls), (options.User, options.Password, options.DefaultDatabase, options.Ssl));
        Assert.False(options.AbortOnConnectFail);
    }

    [Fact]
    public void ConfigurationOf_TheOverrideWinsOverTheFields_AndAConnectionWithoutHostOrOverrideIsRefusedWithoutASecret()
    {
        var wins = CacheRedisConnections.ConfigurationOf(Resolved(new JsonObject { ["host"] = "ignored", ["password"] = "ignored-pw", ["connectionString"] = "redis://real:6379" }));
        Assert.Equal("real:6379", Endpoint(wins));
        Assert.Null(wins.Password);
        var error = Assert.Throws<InvalidOperationException>(() => CacheRedisConnections.ConfigurationOf(Resolved(new JsonObject { ["password"] = Nasty })));
        Assert.DoesNotContain(Nasty, error.Message);
        Assert.Throws<InvalidOperationException>(() => CacheRedisConnections.ConfigurationOf(new CliResolvedConnection { Name = "o", Type = "redis", Kind = "redis", Opaque = true }));
    }

    // Over the wire

    [Fact]
    public async Task APasswordWithCommasSemicolonsAndQuotes_AuthenticatesWithTheExactPassword_AndPingsOk()
    {
        using var fake = new FakeRespRedis();
        var resolved = ResolvedFor(fake, password: Nasty);
        // The StackExchange string cannot carry this password (it is split on commas): the connection has none, the fields are the source
        Assert.Null(CliConnectionTypes.Compose(CliConnectionTypes.Builtin.First(t => t.Id == "redis"), resolved.Settings));
        var store = new RedisCacheStore(new RedisCacheStoreOptions { Configuration = CacheRedisConnections.ConfigurationOf(resolved) });
        try
        {
            await store.PingAsync();
            Assert.Contains("PING", fake.Commands);
            lock (fake.Handshakes) Assert.Contains(fake.Handshakes, h => h[0] == "AUTH" && h.Length == 2 && h[1] == Nasty);
        }
        finally
        {
            await store.StopAsync();
        }
    }

    [Fact]
    public async Task AUsernameWithACommaToo_IsSentAsTheUserOfAnAclSignIn()
    {
        using var fake = new FakeRespRedis();
        var store = new RedisCacheStore(new RedisCacheStoreOptions { Configuration = CacheRedisConnections.ConfigurationOf(ResolvedFor(fake, "us,er", Nasty)) });
        try
        {
            await store.PingAsync();
            lock (fake.Handshakes) Assert.Contains(fake.Handshakes, h => h[0] == "AUTH" && h.Length == 3 && h[1] == "us,er" && h[2] == Nasty);
        }
        finally
        {
            await store.StopAsync();
        }
    }

    [Fact]
    public async Task TheStoreOfAConnectionsFields_ConnectsLazily_ThroughTheFactory_WhenFirstUsed()
    {
        using var fake = new FakeRespRedis();
        var calls = 0;
        var store = new RedisCacheStore(new RedisCacheStoreOptions { ConfigurationFactory = () => { calls++; return CacheRedisConnections.ConfigurationOf(ResolvedFor(fake, password: Nasty)); } });
        try
        {
            Assert.Equal(0, calls);
            await store.PingAsync();
            Assert.Equal(1, calls);
            lock (fake.Handshakes) Assert.Contains(fake.Handshakes, h => h[0] == "AUTH" && h[1] == Nasty);
        }
        finally
        {
            await store.StopAsync();
        }
    }

    [Fact]
    public void AStoreNeedsAnUrl_AConnectionOrAConfiguration()
    {
        Assert.Throws<ArgumentException>(() => new RedisCacheStore(new RedisCacheStoreOptions()));
        _ = new RedisCacheStore(new RedisCacheStoreOptions { Configuration = new ConfigurationOptions() });
        _ = new RedisCacheStore(new RedisCacheStoreOptions { ConfigurationFactory = () => new ConfigurationOptions() });
    }

    // The tester

    [Fact]
    public async Task TheTester_ConnectsWithTheFields_Pings_ReadsTheVersion_AndCloses()
    {
        using var fake = new FakeRespRedis();
        var outcome = await CacheRedisConnections.Tester()(ResolvedFor(fake, password: Nasty));
        Assert.True(outcome.Ok, outcome.Message);
        Assert.Equal("7.2.4", outcome.ServerVersion);
        Assert.Contains("PING", fake.Commands);
        Assert.Contains(fake.Commands, c => c.StartsWith("INFO", StringComparison.Ordinal) && c.Contains("server", StringComparison.OrdinalIgnoreCase));
        lock (fake.Handshakes) Assert.Contains(fake.Handshakes, h => h[0] == "AUTH" && h[1] == Nasty);
    }

    [Fact]
    public async Task TheTester_OnARefusedPort_SaysConnectionRefused_WithoutThePasswordOrTheConnectionString()
    {
        var connectionString = $"127.0.0.1:1,password={Nasty}";
        var resolved = Resolved(new JsonObject { ["host"] = "127.0.0.1", ["port"] = 1, ["password"] = "hunter2-hunter2" }, connectionString);
        var outcome = await CacheRedisConnections.Tester()(resolved);
        Assert.False(outcome.Ok);
        Assert.Contains("connection refused", outcome.Message);
        Assert.Contains("127.0.0.1:1", outcome.Message);
        Assert.DoesNotContain("hunter2-hunter2", outcome.Message);
        Assert.DoesNotContain(Nasty, outcome.Message);
    }

    [Fact]
    public async Task TheTester_AServerErrorThatEchoesThePassword_IsScrubbed()
    {
        using var fake = new FakeRespRedis { PingError = $"ERR the sign-in with {Nasty} failed" };
        var outcome = await CacheRedisConnections.Tester()(ResolvedFor(fake, password: Nasty));
        Assert.False(outcome.Ok);
        Assert.NotEmpty(outcome.Message!);
        Assert.DoesNotContain(Nasty, outcome.Message);
    }

    [Fact]
    public async Task TheTester_AWrongPassword_IsAnAuthenticationFailureNamingTheUser()
    {
        using var fake = new FakeRespRedis { PingError = "WRONGPASS invalid username-password pair or user is disabled." };
        var outcome = await CacheRedisConnections.Tester()(ResolvedFor(fake, "app", "hunter2-hunter2"));
        Assert.False(outcome.Ok);
        Assert.Equal("authentication failed for user app", outcome.Message);
    }

    [Fact]
    public async Task TheTester_OfAnOverrideConnection_UsesTheString()
    {
        using var fake = new FakeRespRedis();
        var url = $"redis://:{Uri.EscapeDataString(Nasty)}@127.0.0.1:{fake.Port}/0";
        var outcome = await CacheRedisConnections.Tester()(Resolved(new JsonObject { ["connectionString"] = url }, url));
        Assert.True(outcome.Ok, outcome.Message);
        lock (fake.Handshakes) Assert.Contains(fake.Handshakes, h => h[0] == "AUTH" && h[1] == Nasty);
    }

    // The setting

    [Fact]
    public void TheSettings_ConnectionOfKindRedis_ReplacesUrl_TheOldUrlIsItsLegacy_AndTheOthersStay()
    {
        var keys = CacheRedisPluginEntry.Settings.Select(s => s.Key).ToList();
        Assert.Equal(["connection", "keyPrefix", "mode"], keys);
        var setting = CacheRedisPluginEntry.Settings[0];
        Assert.Equal(CliConfigEntryTypes.Connection, setting.Type);
        Assert.True(setting.RequiresRestart);
        // Not required: a default connection or the environment variable is enough, and a Required setting without a stored value would mark the loaded plugin needs-configuration
        Assert.False(setting.Required);
        Assert.Equal("redis", setting.Connection!.Kind);
        Assert.Equal(("url", "redis"), (setting.Connection.Legacy!.From, setting.Connection.Legacy.Type));
    }

    // The plugin on a server

    private static RedisCacheStore? RedisStoreOf(IServiceProvider services) =>
        services.GetServices<ICliCacheStore>().Select(s => s switch { HybridCacheStore h => h.Redis, RedisCacheStore r => r, _ => null }).FirstOrDefault(s => s != null);

    private static string EndpointOf(Run run) => Endpoint(RedisStoreOf(run.Services)!.CurrentConfiguration()!);

    private static Task<Run> StartAsync(string dir, JsonObject? options = null, Action<CliBuilder>? configure = null) =>
        PluginConnectionsSupport.StartAsync(dir, "cache-redis", cli => cli.AddPlugin(new CacheRedisPluginEntry(), options, "cache-redis"), configure);

    [Fact]
    public async Task AConnectionTheSettingNames_WinsOverTheEnvironmentVariable_WhichWinsOverTheDefaultConnection()
    {
        using var env = Env("QCLI_CACHE_REDIS_URL", "redis://127.0.0.1:3/0");
        using var dir = new SecretsTempDir();
        SeedConnections(dir.Path, new() { ["redis"] = "r1" }, Redis("r1", "127.0.0.1", 1), Redis("r2", "127.0.0.1", 2));
        SeedSettings(dir.Path, "cache-redis", new JsonObject { ["connection"] = "r2" });
        await using (var named = await StartAsync(dir.Path))
        {
            Assert.Equal(CliServerPluginStatuses.Loaded, named.State.Status);
            Assert.Equal("127.0.0.1:2", EndpointOf(named));
        }

        SeedSettings(dir.Path, "cache-redis", new JsonObject());
        await using var viaEnv = await StartAsync(dir.Path);
        Assert.Equal("127.0.0.1:3", EndpointOf(viaEnv));
    }

    [Fact]
    public async Task WithoutANameOrAVariable_TheDefaultRedisConnectionIsUsed_AndThePluginStaysLoaded()
    {
        using var env = Env("QCLI_CACHE_REDIS_URL", null);
        using var dir = new SecretsTempDir();
        SeedConnections(dir.Path, new() { ["redis"] = "r1" }, Redis("r1", "127.0.0.1", 1), Redis("r2", "127.0.0.1", 2));
        await using var run = await StartAsync(dir.Path);
        Assert.Equal(CliServerPluginStatuses.Loaded, run.State.Status);
        Assert.Null(run.State.Missing);
        Assert.Equal("127.0.0.1:1", EndpointOf(run));
    }

    [Fact]
    public async Task AConnectionWithACommaPassword_IsUsedFromItsFields_NotFromAString()
    {
        using var env = Env("QCLI_CACHE_REDIS_URL", null);
        using var dir = new SecretsTempDir();
        var item = Item("r1", "redis", "redis", new JsonObject { ["host"] = "127.0.0.1", ["port"] = 1, ["username"] = "app", ["password"] = Nasty });
        SeedConnections(dir.Path, new() { ["redis"] = "r1" }, item);
        await using var run = await StartAsync(dir.Path);
        var options = RedisStoreOf(run.Services)!.CurrentConfiguration()!;
        // The seeded record keeps the password in a plain field: it is resolved as it is
        Assert.Equal(("app", Nasty), (options.User, options.Password));
    }

    [Fact]
    public async Task ConnectionNone_IgnoresTheDefaultConnection_ButNotTheEnvironmentVariable()
    {
        using var dir = new SecretsTempDir();
        SeedConnections(dir.Path, new() { ["redis"] = "r1" }, Redis("r1", "127.0.0.1", 1));
        SeedSettings(dir.Path, "cache-redis", new JsonObject { ["connection"] = "none" });
        using (var env = Env("QCLI_CACHE_REDIS_URL", null))
        {
            await using var none = await StartAsync(dir.Path);
            Assert.Equal(CliServerPluginStatuses.NeedsConfiguration, none.State.Status);
            Assert.Null(RedisStoreOf(none.Services));
        }
        using (var env = Env("QCLI_CACHE_REDIS_URL", "redis://127.0.0.1:3/0"))
        {
            await using var viaEnv = await StartAsync(dir.Path);
            Assert.Equal(CliServerPluginStatuses.Loaded, viaEnv.State.Status);
            Assert.Equal("127.0.0.1:3", EndpointOf(viaEnv));
        }
    }

    [Fact]
    public async Task WithNothing_ThePluginNeedsConfiguration_NamingTheConnection_AndTheCacheStaysInMemory()
    {
        using var env = Env("QCLI_CACHE_REDIS_URL", null);
        using var dir = new SecretsTempDir();
        await using var run = await StartAsync(dir.Path);
        Assert.Equal(CliServerPluginStatuses.NeedsConfiguration, run.State.Status);
        Assert.Equal(["connection"], run.State.Missing);
        Assert.Null(RedisStoreOf(run.Services));
    }

    [Fact]
    public async Task ANamedConnectionThatDoesNotExist_NeedsConfiguration_NamingIt_NotTheEnvironmentVariable()
    {
        using var env = Env("QCLI_CACHE_REDIS_URL", "redis://127.0.0.1:3/0");
        using var dir = new SecretsTempDir();
        SeedSettings(dir.Path, "cache-redis", new JsonObject { ["connection"] = "ghost" });
        await using var run = await StartAsync(dir.Path);
        Assert.Equal(CliServerPluginStatuses.NeedsConfiguration, run.State.Status);
        Assert.Contains(run.State.Missing!, m => m.Contains("ghost", StringComparison.Ordinal));
        Assert.Null(RedisStoreOf(run.Services));
    }

    [Fact]
    public async Task TheOldStoredUrl_RunsAsBefore_ThenBecomesTheConnectionCacheRedis_AndASecondStartUsesIt()
    {
        using var env = Env("QCLI_CACHE_REDIS_URL", null);
        using var dir = new SecretsTempDir();
        SeedSettings(dir.Path, "cache-redis", new JsonObject { ["url"] = "redis://:oldpass@127.0.0.1:6379/2", ["keyPrefix"] = "p:" });
        await using (var run = await StartAsync(dir.Path))
        {
            Assert.Equal(CliServerPluginStatuses.Loaded, run.State.Status);
            // For this run: exactly the old url
            var first = RedisStoreOf(run.Services)!.CurrentConfiguration()!;
            Assert.Equal(("oldpass", 2), (first.Password, first.DefaultDatabase));

            var record = run.Builder.Connections!.Get("cache-redis")!;
            // The upgrade made it without a default; after the last plugin of the start the first created one is the default of its kind (spec 2x)
            Assert.Equal(("redis", "redis", CliConnectionOrigins.Stored, true), (record.Type, record.Kind, record.Origin, record.IsDefault));
            // The secret is kept in the vault as the connection's managed secret
            Assert.True(record.Secrets["connectionString"].IsSet);
            Assert.True(run.Host.Service<CliSecrets>().DescribeSync(CliConnectionConstants.SecretName("cache-redis", "connectionString"))?.Managed == true);
            var stored = StoredValues(dir.Path, "cache-redis");
            Assert.Equal("cache-redis", stored["connection"]!.GetValue<string>());
            Assert.Equal("p:", stored["keyPrefix"]!.GetValue<string>());
            Assert.False(stored.ContainsKey("url"));
            Assert.Contains("cache-redis", run.Builder.Connections.Upgraded());
        }

        await using var again = await StartAsync(dir.Path);
        Assert.Equal(CliServerPluginStatuses.Loaded, again.State.Status);
        var second = RedisStoreOf(again.Services)!.CurrentConfiguration()!;
        Assert.Equal(("127.0.0.1:6379", "oldpass", 2), (Endpoint(second), second.Password, second.DefaultDatabase));
        Assert.Equal("p:", RedisStoreOf(again.Services)!.KeyPrefix);
    }

    [Fact]
    public async Task TheOldUrlAsACodeOption_RunsAsBefore_AndIsRegisteredAsACodeConnection_NotUpgraded()
    {
        using var env = Env("QCLI_CACHE_REDIS_URL", null);
        using var dir = new SecretsTempDir();
        await using var run = await StartAsync(dir.Path, new JsonObject { ["url"] = "redis://:codepass@127.0.0.1:4/1" });
        var options = RedisStoreOf(run.Services)!.CurrentConfiguration()!;
        Assert.Equal(("127.0.0.1:4", "codepass", 1), (Endpoint(options), options.Password, options.DefaultDatabase));
        Assert.Equal(CliConnectionOrigins.Code, run.Builder.Connections!.Get("cache-redis")!.Origin);
        Assert.DoesNotContain("cache-redis", run.Builder.Connections.Upgraded());
    }

    [Fact]
    public async Task AnOldStoredUrl_WinsOverTheEnvironmentVariableAndTheDefault_WhileTheSettingIsEmpty()
    {
        using var env = Env("QCLI_CACHE_REDIS_URL", "redis://127.0.0.1:3/0");
        using var dir = new SecretsTempDir();
        SeedConnections(dir.Path, new() { ["redis"] = "r1" }, Redis("r1", "127.0.0.1", 1));
        SeedSettings(dir.Path, "cache-redis", new JsonObject { ["url"] = "redis://127.0.0.1:5/0" });
        await using var run = await StartAsync(dir.Path);
        Assert.Equal("127.0.0.1:5", EndpointOf(run));
    }

    [Fact]
    public async Task WithASharedConnectionsStore_TheConnectionIsResolvedWhenTheCacheFirstConnects_NotWhileRegistering()
    {
        using var env = Env("QCLI_CACHE_REDIS_URL", null);
        foreach (var (named, expected) in new[] { ("r2", "127.0.0.1:2"), ("", "127.0.0.1:1") })
        {
            using var dir = new SecretsTempDir();
            SeedConnections(dir.Path, new() { ["redis"] = "r1" }, Redis("r1", "127.0.0.1", 1), Redis("r2", "127.0.0.1", 2));
            if (named.Length > 0) SeedSettings(dir.Path, "cache-redis", new JsonObject { ["connection"] = named });
            await using var run = await StartAsync(dir.Path, null, cli => cli.ConfigureConnections(o => o.Store = new SharedStore(new JsonFileConnectionStore(Path.Combine(dir.Path, "connections.json")))));
            Assert.Equal(CliServerPluginStatuses.Loaded, run.State.Status);
            Assert.Equal(expected, EndpointOf(run));
        }
    }

    [Fact]
    public async Task OnAServer_TheConnectionTestOfARedisConnection_RunsThePluginsTester_WithTheCommaPassword()
    {
        using var env = Env("QCLI_CACHE_REDIS_URL", null);
        using var fake = new FakeRespRedis();
        using var dir = new SecretsTempDir();
        await using var run = await StartAsync(dir.Path);
        var created = await run.Builder.Connections!.CreateAsync(new CliConnectionInput
        {
            Name = "live", Type = "redis", Settings = new JsonObject { ["host"] = "127.0.0.1", ["port"] = fake.Port, ["password"] = Nasty },
        });
        var result = await run.Builder.Connections.TestAsync(created.Name);
        Assert.True(result.Ok, result.Message);
        Assert.Null(result.Level);
        Assert.Equal("7.2.4", result.ServerVersion);
        lock (fake.Handshakes) Assert.Contains(fake.Handshakes, h => h[0] == "AUTH" && h[1] == Nasty);
    }

    [Fact]
    public async Task AHostThatAddsTheCacheInCodeWithAUrl_KeepsTheOldPath()
    {
        using var env = Env("QCLI_CACHE_REDIS_URL", null);
        using var dir = new SecretsTempDir();
        await using var run = await PluginConnectionsSupport.StartAsync(dir.Path, "cache-redis", cli => cli.AddCacheRedis(o => o.Url = "redis://:codepass@127.0.0.1:7/1"));
        var options = RedisStoreOf(run.Services)!.CurrentConfiguration()!;
        Assert.Equal(("127.0.0.1:7", "codepass", 1), (Endpoint(options), options.Password, options.DefaultDatabase));
    }
}
