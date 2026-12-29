using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;
using Qodalis.Server.Abstractions.Cache;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Health;
using Qodalis.Server.Cache;
using Qodalis.Server.Events;
using Qodalis.Server.Extensions;
using Qodalis.Server.Health;
using Qodalis.Server.Plugin.Admin.Extensions;
using Qodalis.Server.Plugin.Cache.Redis;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Helpers;
using StackExchange.Redis;

namespace Qodalis.Server.Tests;

/// <summary>
/// The health list is never empty (contract 37): <c>events</c>, <c>cache</c> and the settings store are listed as soon as the server started, with a description and the
/// state they have; <c>ok</c> only for what was started or contacted (38). The shared vectors are a copy of <c>2026-12-26-health-at-start-vectors.json</c>.
/// </summary>
public sealed class HealthAtStartTests : IAsyncLifetime
{
    private readonly List<IAsyncDisposable> _servers = [];
    private readonly List<string> _files = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var s in _servers) await s.DisposeAsync();
        foreach (var f in _files)
        {
            try { File.Delete(f); } catch (IOException) { }
        }
    }

    private static JsonObject Vectors()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("events-vectors.2026-12-26-health-at-start-vectors.json")
            ?? throw new FileNotFoundException("2026-12-26-health-at-start-vectors.json");
        return JsonNode.Parse(stream)!.AsObject();
    }

    private static JsonObject Core(string id) => Vectors()["core"]!.AsArray().Select(n => n!.AsObject()).Single(n => (string)n["id"]! == id);

    private sealed class Server(IHost host) : IAsyncDisposable
    {
        public IHost Host { get; } = host;
        public HttpClient Client { get; } = host.GetTestClient();
        public IQdServiceHealth Health => Host.Services.GetRequiredService<IQdServiceHealth>();
        public QdServiceStatus? Entry(string id) => Health.GetAll().FirstOrDefault(s => s.Id == id);

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await Host.StopAsync();
            Host.Dispose();
        }
    }

    /// <summary>A full host on the default (memory) event transport unless <paramref name="configure"/> sets another.</summary>
    private async Task<Server> StartAsync(Action<QdBuilder>? configure = null)
    {
        var builder = new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(s => s.AddControllers().AddQd(qd =>
            {
                qd.AllowAnonymousAdmin();
                configure?.Invoke(qd);
                qd.AddAdmin();
            }));
            web.Configure(app =>
            {
                app.UseWebSockets();
                app.UseRouting();
                app.UseEndpoints(e => e.MapControllers());
                app.UseQd();
            });
        });
        var server = new Server(await builder.StartAsyncOrDispose());
        _servers.Add(server);
        return server;
    }

    private sealed class NamedTransport(string name, string? words = null) : IQdEventTransport
    {
        public string Name => name;
        public bool Durable => false;
        public string? Describe() => words;
        public Task StartAsync(IQdEventTransportHost host, CancellationToken ct = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task PublishAsync(IReadOnlyList<QdEvent> events, CancellationToken ct = default) => Task.CompletedTask;
        public Task AddGroupAsync(QdEventGroup group, CancellationToken ct = default) => Task.CompletedTask;
        public Task RemoveGroupAsync(string name, CancellationToken ct = default) => Task.CompletedTask;
        public Task<QdEventTransportStats> StatsAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<(IReadOnlyList<QdEventDeadLetter> Items, int Total)> DeadLettersAsync(string group, int page, int size, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<int> ReplayAsync(string group, IReadOnlyList<string>? ids = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<int> DiscardAsync(string group, IReadOnlyList<string>? ids = null, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class NamedStore(string name, string? words = null) : IQdCacheStore
    {
        public string Name => name;
        public bool Shared => false;
        public bool Lists => false;
        public QdCacheLimits? Limits => null;
        public Action<string>? EvictionListener { get; set; }
        public string? Describe() => words;
        public Task<QdCacheStored?> GetAsync(string key, CancellationToken ct = default) => Task.FromResult<QdCacheStored?>(null);
        public Task SetAsync(string key, QdCacheStored entry, CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> DeleteAsync(string key, CancellationToken ct = default) => Task.FromResult(false);
        public Task<int> DeleteByTagAsync(string tag, bool quiet = false, CancellationToken ct = default) => Task.FromResult(0);
        public Task<int> DeleteByPrefixAsync(string prefix, bool quiet = false, CancellationToken ct = default) => Task.FromResult(0);
        public Task<(IReadOnlyList<QdCacheKeyInfo> Items, int Total)> KeysAsync(string prefix, string q, int page, int size, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<QdCacheStoreStats> StatsAsync(CancellationToken ct = default) => throw new NotSupportedException();
    }

    // ------------------------------------------------------------------ the vectors

    [Fact]
    public void TheVectors_EventTransportsAreDescribedAsTheyShould()
    {
        var events = Core("events");
        foreach (var (kind, text) in events["descriptionByTransport"]!.AsObject())
        {
            if (kind.Contains(':') || kind == "other") continue;
            Assert.Equal((string)text!, QdHealthDescriptions.EventTransport(new NamedTransport(kind)));
        }
        Assert.Equal("database (PostgreSQL)", QdHealthDescriptions.EventTransport(new NamedTransport("database", (string)events["descriptionByTransport"]!["database:postgres"]!)));
        Assert.Equal("nats", QdHealthDescriptions.EventTransport(new NamedTransport("nats")));
    }

    [Fact]
    public void TheVectors_CacheStoresAreDescribedAsTheyShould()
    {
        foreach (var (kind, text) in Core("cache")["descriptionByStore"]!.AsObject())
        {
            if (kind == "other") continue;
            Assert.Equal((string)text!, QdHealthDescriptions.CacheStore(new NamedStore(kind)));
        }
        Assert.Equal("custom", QdHealthDescriptions.CacheStore(new NamedStore("custom")));
    }

    [Theory]
    [InlineData("Npgsql.EntityFrameworkCore.PostgreSQL", "database:postgres")]
    [InlineData("Pomelo.EntityFrameworkCore.MySql", "database:mysql")]
    [InlineData("Microsoft.EntityFrameworkCore.SqlServer", "database:mssql")]
    [InlineData("Microsoft.EntityFrameworkCore.Sqlite", "database:sqlite")]
    public void TheVectors_TheDatabaseTransportNamesItsDialect(string provider, string vector)
    {
        var dialect = QdHealthDescriptions.DatabaseDialect(provider);
        Assert.Equal((string)Core("events")["descriptionByTransport"]![vector]!, $"database ({dialect})");
    }

    // ------------------------------------------------------------------ a default server

    [Fact]
    public async Task ADefaultServer_ListsEventsAndCacheAsOkWithTheirDescriptions_AndNoSettingsStore()
    {
        var server = await StartAsync();
        var events = Core("events");
        var cache = Core("cache");
        var e = server.Entry("events")!;
        Assert.Equal((string)events["name"]!, e.Name);
        Assert.Equal((string)events["descriptionByTransport"]!["memory"]!, e.Description);
        Assert.Equal((string)events["state"]!, e.State);
        var c = server.Entry("cache")!;
        Assert.Equal((string)cache["name"]!, c.Name);
        Assert.Equal((string)cache["descriptionByStore"]!["memory"]!, c.Description);
        Assert.Equal((string)cache["state"]!, c.State);
        Assert.Null(server.Entry("config"));
        Assert.Null(server.Entry("config:reload"));
    }

    [Fact]
    public async Task TheHealthyAttentionList_StaysEmpty_AndTheServicesRouteListsBothEntriesInNodesShape()
    {
        var server = await StartAsync();
        var attention = await server.Host.Services.GetRequiredService<QdAttentionService>().GetAsync();
        Assert.Equal(Vectors()["attentionOnHealthyServer"]!.AsArray().Count, attention.Items.Count);
        Assert.DoesNotContain(attention.Items, i => i.Id.StartsWith("service:", StringComparison.Ordinal));

        var json = JsonDocument.Parse(await server.Client.GetStringAsync("/api/v1/qd/status/services")).RootElement;
        var items = json.GetProperty("items").EnumerateArray().ToList();
        var events = items.Single(i => i.GetProperty("id").GetString() == "events");
        Assert.Equal(["id", "name", "description", "state", "since", "lastOkAt", "lastFailureAt", "lastError", "failuresInRow", "checks24h", "failures24h"],
            events.EnumerateObject().Select(p => p.Name));
        Assert.Equal("ok", events.GetProperty("state").GetString());
        Assert.Equal("memory", events.GetProperty("description").GetString());
        Assert.Equal("ok", items.Single(i => i.GetProperty("id").GetString() == "cache").GetProperty("state").GetString());
    }

    [Fact]
    public async Task ATransportThatWordsItself_IsShownInItsOwnWords_AndOneThatDoesNotByItsName()
    {
        var own = await StartAsync(qd => qd.Services.AddQdEventTransport(new NamedTransport("database", "database (PostgreSQL)")));
        Assert.Equal("database (PostgreSQL)", own.Entry("events")!.Description);
        var plain = await StartAsync(qd => qd.Services.AddQdEventTransport(new NamedTransport("nats")));
        Assert.Equal("nats", plain.Entry("events")!.Description);
        Assert.Equal("ok", plain.Entry("events")!.State);
    }

    [Fact]
    public async Task ACacheStoreIsDescribedByTheStoreInUse()
    {
        var server = await StartAsync(qd => qd.Services.AddSingleton<IQdCacheStore>(new NamedStore("redis")));
        var c = server.Entry("cache")!;
        Assert.Equal("Redis", c.Description);
        Assert.Equal("ok", c.State);
    }

    // ------------------------------------------------------------------ the transport fails and recovers

    private sealed class ProbeTransport : IQdEventTransport
    {
        private readonly MemoryEventTransport _inner = new();
        public IQdEventTransportHost? Host;
        public string Name => "memory";
        public bool Durable => false;
        public Exception? FailStart;
        public string? FailInStart;
        public async Task StartAsync(IQdEventTransportHost host, CancellationToken ct = default)
        {
            Host = host;
            if (FailStart != null) throw FailStart;
            await _inner.StartAsync(host, ct);
            if (FailInStart != null) host.HealthFailing(FailInStart);
        }
        public Task StopAsync(CancellationToken ct = default) => _inner.StopAsync(ct);
        public Task PublishAsync(IReadOnlyList<QdEvent> events, CancellationToken ct = default) => _inner.PublishAsync(events, ct);
        public Task AddGroupAsync(QdEventGroup group, CancellationToken ct = default) => _inner.AddGroupAsync(group, ct);
        public Task RemoveGroupAsync(string name, CancellationToken ct = default) => _inner.RemoveGroupAsync(name, ct);
        public Task<QdEventTransportStats> StatsAsync(CancellationToken ct = default) => _inner.StatsAsync(ct);
        public Task<(IReadOnlyList<QdEventDeadLetter> Items, int Total)> DeadLettersAsync(string group, int page, int size, CancellationToken ct = default) => _inner.DeadLettersAsync(group, page, size, ct);
        public Task<int> ReplayAsync(string group, IReadOnlyList<string>? ids = null, CancellationToken ct = default) => _inner.ReplayAsync(group, ids, ct);
        public Task<int> DiscardAsync(string group, IReadOnlyList<string>? ids = null, CancellationToken ct = default) => _inner.DiscardAsync(group, ids, ct);
    }

    [Fact]
    public async Task AFailingTransport_TurnsEventsFailing_AndBackToOk_AndShowsInTheAttentionListMeanwhile()
    {
        var transport = new ProbeTransport();
        var server = await StartAsync(qd => qd.Services.AddQdEventTransport(transport));
        Assert.Equal("ok", server.Entry("events")!.State);
        transport.Host!.HealthFailing("the broker is down");
        var failing = server.Entry("events")!;
        Assert.Equal("failing", failing.State);
        Assert.Equal("the broker is down", failing.LastError);
        Assert.Equal("memory", failing.Description);
        var attention = server.Host.Services.GetRequiredService<QdAttentionService>();
        Assert.Contains((await attention.GetAsync()).Items, i => i.Id == "service:events");
        transport.Host.HealthOk();
        Assert.Equal("ok", server.Entry("events")!.State);
    }

    [Fact]
    public async Task ATransportThatCannotStart_FailsEvents_AndTheStart()
    {
        var transport = new ProbeTransport { FailStart = new InvalidOperationException("refused") };
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => StartAsync(qd => qd.Services.AddQdEventTransport(transport)));
        Assert.Contains("refused", ex.ToString());
    }

    [Fact]
    public async Task ATransportThatReportsAFailureWhileItStarts_IsNotMadeOkByTheStart()
    {
        // The bus on its own: nothing is held, so only the start itself could make the entry ok
        var health = new QdServiceHealth();
        var transport = new ProbeTransport { FailInStart = "the database is not reachable yet" };
        var bus = new QdEventBus(null, null, new QdEventBusOptions { Transport = transport, Health = health });
        Assert.Equal("unknown", health.GetAll().Single(s => s.Id == "events").State);
        await bus.StartAsync();
        var events = health.GetAll().Single(s => s.Id == "events");
        Assert.Equal("failing", events.State);
        Assert.Equal("the database is not reachable yet", events.LastError);
        Assert.Equal("memory", events.Description);
        await bus.DisposeAsync();
    }

    [Fact]
    public async Task ABusOnItsOwn_ListsEventsAtOnceAndIsOkWhenTheDefaultTransportStarted()
    {
        var health = new QdServiceHealth();
        await using var bus = new QdEventBus(null, null, new QdEventBusOptions { Health = health });
        var events = health.GetAll().Single(s => s.Id == "events");
        Assert.Equal("ok", events.State);
        Assert.Equal("memory", events.Description);
    }

    // ------------------------------------------------------------------ the settings store

    private string TempFile()
    {
        var file = Path.Combine(Path.GetTempPath(), $"qd-health-{Guid.NewGuid():N}.json");
        _files.Add(file);
        return file;
    }

    [Fact]
    public async Task AStoredSettingsStore_IsListedAsConfig_OkOnceRead_DescribedByTheStore()
    {
        var file = TempFile();
        var server = await StartAsync(qd => qd.SetConfigStore(new JsonFileConfigStore(file)));
        var entry = server.Entry("config")!;
        Assert.Equal((string)Core("config")["name"]!, entry.Name);
        Assert.Equal("ok", entry.State);
        Assert.StartsWith("JSON file (", entry.Description);
        Assert.Contains("qd-health-", entry.Description);
        Assert.Null(server.Entry("config:reload"));
    }

    private sealed class FailingReadyStore : IQdConfigStore
    {
        public string Source => QdConfigSources.Database;
        public QdConfigStoreDescription? Describe() => new() { Kind = QdConfigStoreKinds.Custom, Title = "Down store", Detail = "x", Persistent = true };
        public Task ReadyAsync(CancellationToken cancellationToken = default) => Task.FromException(new InvalidOperationException("the database is down"));
        public Task<QdConfigStoredSection> ReadAsync(string provider, string section, CancellationToken cancellationToken = default) => Task.FromResult(QdConfigStoredSection.Empty);
        public Task<QdConfigStoredSection> WriteAsync(string provider, string section, IReadOnlyDictionary<string, JsonNode?> changes, long? expectedVersion = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    [Fact]
    public async Task ASettingsStoreThatCannotBeRead_IsFailing()
    {
        var server = await StartAsync(qd => qd.SetConfigStore(new FailingReadyStore()));
        var entry = server.Entry("config")!;
        Assert.Equal("failing", entry.State);
        Assert.Contains("the database is down", entry.LastError);
        Assert.Equal("Down store (x)", entry.Description);
    }

    // ------------------------------------------------------------------ a cache that connects lazily (contract 38)

    private static IConnectionMultiplexer Connection(bool answers)
    {
        var db = new Mock<IDatabase>();
        db.Setup(d => d.PingAsync(It.IsAny<CommandFlags>()))
            .Returns(answers ? Task.FromResult(TimeSpan.FromMilliseconds(1)) : Task.FromException<TimeSpan>(new RedisConnectionException(ConnectionFailureType.UnableToConnect, "connect ECONNREFUSED 127.0.0.1:6379")));
        var connection = new Mock<IConnectionMultiplexer>();
        connection.Setup(c => c.GetDatabase(It.IsAny<int>(), It.IsAny<object>())).Returns(db.Object);
        return connection.Object;
    }

    [Theory]
    [InlineData("redis", true)]
    [InlineData("redis", false)]
    [InlineData("hybrid", true)]
    [InlineData("hybrid", false)]
    public async Task CacheOnRedisOrTheHybridStore_IsOkOnlyAfterAPing_AndFailingWhenItFails(string mode, bool answers)
    {
        var back = new RedisCacheStore(new RedisCacheStoreOptions { Connection = Connection(answers), KeyPrefix = "qd:test:" });
        IQdCacheStore store = mode == "redis" ? back : new HybridCacheStore(back, new MemoryCacheStore());
        var server = await StartAsync(qd => qd.Services.AddSingleton(store));
        var c = server.Entry("cache")!;
        Assert.Equal(mode == "redis" ? "Redis" : "hybrid (memory and Redis)", c.Description);
        if (answers)
        {
            Assert.Equal("ok", c.State);
            Assert.Equal(0, c.FailuresInRow);
        }
        else
        {
            Assert.Equal("failing", c.State);
            Assert.Contains("ECONNREFUSED", c.LastError);
            // The same words as Node's: no store name in it
            Assert.StartsWith("the cache store does not answer: ", c.LastError);
        }
    }

    [Fact]
    public async Task TheMemoryStore_IsOkAtStartWithoutAPing()
    {
        var server = await StartAsync();
        Assert.Equal("ok", server.Entry("cache")!.State);
        Assert.Equal(1, server.Entry("cache")!.Checks24h);
    }
}
