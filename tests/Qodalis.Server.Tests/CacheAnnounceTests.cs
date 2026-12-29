using Microsoft.Data.Sqlite;
using Qodalis.Server.Abstractions.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Cache;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Cache;
using Qodalis.Server.Events;
using Qodalis.Server.Plugin.Admin.Services;
using Qodalis.Server.Plugin.Databases.EfCore;
using Qodalis.Server.Plugin.Events.EfCore;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

/// <summary>A delete on a store that is not shared is announced (contract 35.3): two copies on the SQLite database event transport with memory stores.</summary>
public sealed class CacheAnnounceTests : IAsyncLifetime
{
    private readonly List<IAsyncDisposable> _disposables = [];
    private readonly List<IDisposable> _sync = [];
    private readonly List<string> _files = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var d in _disposables) await d.DisposeAsync();
        foreach (var d in _sync) d.Dispose();
        SqliteConnection.ClearAllPools();
        foreach (var f in _files)
        {
            try { File.Delete(f); } catch (IOException) { }
        }
    }

    private sealed record Copy(QdCache Cache, QdEventBus Bus, List<Dictionary<string, object?>> Published, string Id);

    private static QdEventCatalog Catalog()
    {
        var catalog = new QdEventCatalog();
        var builder = new QdEventCatalogBuilder();
        QdCoreEvents.Declare(builder);
        catalog.Add(QdCoreEvents.Source, builder.Entries);
        return catalog;
    }

    private string NewBridge()
    {
        var file = Path.Combine(Path.GetTempPath(), $"qd-cache-announce-{Guid.NewGuid():N}.db");
        _files.Add(file);
        return file;
    }

    /// <summary>A copy: its own bus over the database transport (or the memory one), and its own cache over <paramref name="store"/>.</summary>
    private async Task<Copy> CopyAsync(string id, string? bridge, IQdCacheStore? store = null)
    {
        IQdEventTransport? transport = null;
        if (bridge != null)
        {
            var services = new ServiceCollection();
            var tables = QdEfTables.Resolve(new Qodalis.Server.Abstractions.Helpers.QdTableNameOptions(), EventsModelBuilderExtensions.TableBaseNames.ToDictionary(n => n, n => QdPreviousNames.FirstGenerationTable(n)));
            services.AddDbContextFactory<EventsDbContext>(o =>
            {
                o.UseSqlite($"Data Source={bridge};Pooling=False");
                o.UseQdTables(tables);
            });
            var sp = services.BuildServiceProvider();
            _sync.Add(sp);
            transport = new EfCoreEventTransport(sp.GetRequiredService<IDbContextFactory<EventsDbContext>>(), new EfCoreEventTransportOptions { PollMs = 20 });
        }
        var catalog = Catalog();
        var bus = new QdEventBus(null, null, new QdEventBusOptions { InstanceId = id, Transport = transport, Catalog = () => catalog });
        _disposables.Add(bus);
        var cache = new QdCache(new QdCacheInit { Store = store ?? new MemoryCacheStore(), Bus = bus });
        _disposables.Add(cache);
        var published = new List<Dictionary<string, object?>>();
        bus.Subscribe("cache:invalidated", (e, _) =>
        {
            lock (published) published.Add(new Dictionary<string, object?>(e.Data.ToDictionary(kv => kv.Key, kv => Normal(kv.Value))));
            return Task.CompletedTask;
        });
        await bus.StartAsync();
        await cache.StartAsync(id, bus);
        return new Copy(cache, bus, published, id);
    }

    /// <summary>Lists come back from the wire as JSON: the tests compare plain values.</summary>
    private static object? Normal(object? value) => value switch
    {
        System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.Array } a => a.EnumerateArray().Select(x => x.GetString()).ToList(),
        System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.True } => true,
        System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.String } s => s.GetString(),
        System.Text.Json.Nodes.JsonNode node => Normal(System.Text.Json.JsonDocument.Parse(node.ToJsonString()).RootElement.Clone()),
        System.Collections.IEnumerable items and not string => items.Cast<object?>().Select(i => i?.ToString()).ToList(),
        _ => value,
    };

    private static async Task<bool> UntilAsync(Func<Task<bool>> condition, int ms = 8000)
    {
        for (var i = 0; i < ms / 20; i++)
        {
            if (await condition()) return true;
            await Task.Delay(20);
        }
        return await condition();
    }

    /// <summary>
    /// Waits until every copy received a marker published now, after the action under test: what the action published (or did not) is complete once the marker is there, so an
    /// assertion that nothing happened needs no sleep. The marker is a <c>cache:invalidated</c> event of its own origin (the same stream and subscription as what is under test).
    /// </summary>
    private static async Task SettleAsync(params Copy[] copies)
    {
        var id = $"marker-{Guid.NewGuid():N}";
        await copies[0].Bus.PublishAsync("cache:invalidated", new Dictionary<string, object?> { ["origin"] = id, ["namespace"] = "marker", ["keys"] = new List<string> { $"marker:{id}" } },
            new QdEventAudience(Internal: true));
        Assert.True(await UntilAsync(() => Task.FromResult(copies.All(c =>
        {
            lock (c.Published) return c.Published.Any(d => (string?)d["origin"] == id);
        }))));
    }

    /// <summary>What the copies published, without the markers of <see cref="SettleAsync"/>.</summary>
    private static int Announced(params Copy[] copies) => copies.Sum(c =>
    {
        lock (c.Published) return c.Published.Count(d => !((string?)d["origin"] ?? "").StartsWith("marker-", StringComparison.Ordinal));
    });

    private static async Task<bool> Gone(QdCache cache, string key) => !(await cache.GetAsync<int>(key)).Found;

    private static string Describe(IEnumerable<Dictionary<string, object?>> events) =>
        string.Join("|", events.Select(e => string.Join(",", e.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}={(kv.Value is List<string?> l ? "[" + string.Join(";", l) + "]" : kv.Value)}"))));

    [Fact]
    public async Task ADeleteOnA_RemovesTheKeyOnB_APublishedOneEvent_AndDidNotApplyItsOwn()
    {
        var bridge = NewBridge();
        var a = await CopyAsync("copy-a", bridge);
        var b = await CopyAsync("copy-b", bridge);
        await a.Cache.SetAsync("x:k", 1);
        await b.Cache.SetAsync("x:k", 1);
        await b.Cache.SetAsync("x:other", 2);
        Assert.True(await a.Cache.DeleteAsync("x:k"));
        Assert.True(await UntilAsync(() => Gone(b.Cache, "x:k")));
        Assert.Equal(2, (await b.Cache.GetAsync<int>("x:other")).Value);
        await SettleAsync(a, b);
        Assert.Equal("keys=[x:k],namespace=x,origin=copy-a", Describe(a.Published.Where(d => (string?)d["origin"] == "copy-a")));
        // B did not announce what it applied
        Assert.Empty(b.Published.Where(d => (string?)d["origin"] == "copy-b"));
    }

    [Fact]
    public async Task ATagInvalidationAndANamespaceClear_ReachTheOtherCopy()
    {
        var bridge = NewBridge();
        var a = await CopyAsync("copy-a", bridge);
        var b = await CopyAsync("copy-b", bridge);
        await b.Cache.SetAsync("x:1", 1, new QdCacheOptions { Tags = ["x:t"] });
        await b.Cache.SetAsync("x:2", 2);
        await b.Cache.SetAsync("y:1", 3);
        await a.Cache.DeleteByTagAsync("x:t");
        Assert.True(await UntilAsync(() => Gone(b.Cache, "x:1")));
        Assert.Equal(2, (await b.Cache.GetAsync<int>("x:2")).Value);
        await a.Cache.DeleteByPrefixAsync("x:");
        Assert.True(await UntilAsync(() => Gone(b.Cache, "x:2")));
        Assert.Equal(3, (await b.Cache.GetAsync<int>("y:1")).Value);
        Assert.Equal("namespace=x,origin=copy-a,tags=[x:t]|all=True,namespace=x,origin=copy-a", Describe(a.Published.Where(d => (string?)d["origin"] == "copy-a")));
    }

    [Fact]
    public async Task AFollowUpDeleteOfInvalidateOn_IsNotAnnouncedAgain_EveryCopyReceivedTheEvent()
    {
        var bridge = NewBridge();
        var a = await CopyAsync("copy-a", bridge);
        var b = await CopyAsync("copy-b", bridge);
        a.Cache.InvalidateOn("config:changed", _ => ["t"]);
        b.Cache.InvalidateOn("config:changed", _ => ["t"]);
        await a.Cache.SetAsync("t", 1, new QdCacheOptions { Tags = ["t"] });
        await b.Cache.SetAsync("t", 1, new QdCacheOptions { Tags = ["t"] });
        await a.Bus.PublishAsync("config:changed", new Dictionary<string, object?> { ["provider"] = "p", ["section"] = "s", ["keys"] = new List<string>() });
        Assert.True(await UntilAsync(async () => await Gone(b.Cache, "t") && await Gone(a.Cache, "t")));
        await SettleAsync(a, b);
        Assert.Equal(0, Announced(a, b));
    }

    [Fact]
    public async Task AMemoryTransportAnnouncesNothing_AndNeitherDoesASharedStore()
    {
        var solo = await CopyAsync("copy-a", null);
        await solo.Cache.SetAsync("x:k", 1);
        await solo.Cache.DeleteAsync("x:k");
        await SettleAsync(solo);
        Assert.Equal(0, Announced(solo));

        var bridge = NewBridge();
        var a = await CopyAsync("copy-s", bridge, new SharedMemoryCacheStore());
        await a.Cache.SetAsync("x:k", 1);
        await a.Cache.DeleteAsync("x:k");
        await a.Cache.DeleteByTagAsync("x:t");
        await a.Cache.DeleteByPrefixAsync("x:");
        await SettleAsync(a);
        Assert.Equal(0, Announced(a));
    }

    [Fact]
    public async Task ThePluginStoreRefresh_AndTheDataExplorerRefresh_ClearBothCopies()
    {
        var bridge = NewBridge();
        var a = await CopyAsync("copy-a", bridge);
        var b = await CopyAsync("copy-b", bridge);
        var listA = new StoreListCache("console") { Cache = a.Cache.Namespace("admin") };
        var listB = new StoreListCache("console") { Cache = b.Cache.Namespace("admin") };
        var calls = 0;
        Task<System.Text.Json.Nodes.JsonObject> Load() => Task.FromResult(new System.Text.Json.Nodes.JsonObject { ["n"] = Interlocked.Increment(ref calls) });
        await listA.ReadAsync("search", "q", Load);
        await listB.ReadAsync("search", "q", Load);
        Assert.Equal(2, calls);
        Assert.True(await listA.RefreshAsync("search"));
        // B read from its own memory: after the announcement it asks the store again
        Assert.True(await UntilAsync(async () =>
        {
            var before = calls;
            await listB.ReadAsync("search", "q", Load);
            return calls > before;
        }));

        // the data explorer's schema: a refresh on A makes B read again
        var prefix = "data-explorer:schema:main:";
        await b.Cache.SetAsync(prefix + "abc", 1);
        await a.Cache.DeleteByPrefixAsync(prefix);
        Assert.True(await UntilAsync(() => Gone(b.Cache, prefix + "abc")));
    }

    [Fact]
    public async Task TheServerWiresIt_TwoServersOnASharedTransport_ADeleteOnOneClearsTheOther_TheEventIsDeclaredByTheCore()
    {
        var hub = new CopiesHub();
        await using var a = await CopyServer.StartAsync(hub, "copy-a");
        await using var b = await CopyServer.StartAsync(hub, "copy-b");
        var declared = a.Service<IQdEventCatalog>().Find("cache:invalidated")!;
        Assert.Equal("core", declared.Source);
        Assert.Equal(QdEventAudienceKind.Internal, declared.Audience.Kind);
        Assert.False(declared.Triggers);
        await a.Service<QdCache>().SetAsync("x:k", 1);
        await b.Service<QdCache>().SetAsync("x:k", 1);
        await a.Service<QdCache>().DeleteAsync("x:k");
        Assert.True(await UntilAsync(() => Gone(b.Service<QdCache>(), "x:k")));
        var subs = (await b.Client.GetStringAsync("/api/v1/qd/events/subscribers?size=100"));
        var doc = System.Text.Json.JsonDocument.Parse(subs).RootElement;
        var items = doc.TryGetProperty("items", out var i) ? i : doc;
        var mine = items.EnumerateArray().Where(s => s.GetProperty("pattern").GetString() == "cache:invalidated").ToList();
        var sub = Assert.Single(mine);
        Assert.Equal("cache", sub.GetProperty("source").GetString());
        Assert.True(sub.GetProperty("system").GetBoolean());
        Assert.Equal("Drops the entries another copy deleted", sub.GetProperty("title").GetString());

        // a solo server (the memory transport) has no such subscription
        await using var solo = await CopyServer.StartAsync(new CopiesHub(), "solo", qd => qd.ServerOptions.EventsTransport = "memory");
        var soloDoc = System.Text.Json.JsonDocument.Parse(await solo.Client.GetStringAsync("/api/v1/qd/events/subscribers?size=100")).RootElement;
        var soloItems = soloDoc.TryGetProperty("items", out var si) ? si : soloDoc;
        Assert.DoesNotContain(soloItems.EnumerateArray(), s => s.GetProperty("pattern").GetString() == "cache:invalidated");
    }

    // ------------------------------------------------------------------ a lost announcement is visible (contract 36)

    private sealed class LogLines : Microsoft.Extensions.Logging.ILogger
    {
        public readonly List<string> Warnings = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == Microsoft.Extensions.Logging.LogLevel.Warning) lock (Warnings) Warnings.Add(formatter(state, exception));
        }
    }

    /// <summary>A bus whose publish always fails, as when the transport is down.</summary>
    private static IQdEventBus BrokenBus()
    {
        var bus = new Moq.Mock<IQdEventBus>();
        bus.Setup(b => b.PublishAsync(Moq.It.IsAny<string>(), Moq.It.IsAny<object?>(), Moq.It.IsAny<QdEventAudience?>(), Moq.It.IsAny<CancellationToken>()))
            .Returns(Task.FromException(new InvalidOperationException("the transport is down")));
        bus.Setup(b => b.Subscribe(Moq.It.IsAny<string>(), Moq.It.IsAny<Func<QdEvent, CancellationToken, Task>>())).Returns(new Moq.Mock<IDisposable>().Object);
        bus.Setup(b => b.Subscribe(Moq.It.IsAny<string>(), Moq.It.IsAny<Func<QdEvent, CancellationToken, Task>>(), Moq.It.IsAny<QdEventSubscribeOptions>())).Returns(new Moq.Mock<IDisposable>().Object);
        return bus.Object;
    }

    [Fact]
    public async Task EveryAnnouncementThatCouldNotBePublished_IsCountedInTheStats_AndWarnedAboutOnceAMinute()
    {
        var time = new FakeTimeProvider();
        var log = new LogLines();
        var bus = BrokenBus();
        var cache = new QdCache(new QdCacheInit { Store = new MemoryCacheStore(), Time = time, Logger = log, Bus = bus });
        _disposables.Add(cache);
        await cache.StartAsync("copy-a", bus, transportShared: () => true);
        await cache.SetAsync("x:k", 1);
        Assert.Equal(0, (await cache.StatisticsAsync()).AnnounceFailures);
        await cache.DeleteAsync("x:k");
        await cache.DeleteAsync("x:k");
        await cache.DeleteByTagAsync("x:t");
        Assert.Equal(3, (await cache.StatisticsAsync()).AnnounceFailures);
        Assert.Single(log.Warnings);
        Assert.Contains("the transport is down", log.Warnings[0]);
        time.Advance(TimeSpan.FromSeconds(61));
        await cache.DeleteAsync("x:k");
        Assert.Equal(2, log.Warnings.Count);
        Assert.Equal(4, (await cache.StatisticsAsync()).AnnounceFailures);
    }

    /// <summary>The memory transport with a publish that fails: the real bus over a transport that is down.</summary>
    private sealed class DownTransport : IQdEventTransport
    {
        private readonly MemoryEventTransport _inner = new();
        public string Name => "down";
        public bool Durable => false;
        public Task StartAsync(IQdEventTransportHost host, CancellationToken ct = default) => _inner.StartAsync(host, ct);
        public Task StopAsync(CancellationToken ct = default) => _inner.StopAsync(ct);
        /// <summary>Whether a publish fails (default); set to false and the memory transport delivers.</summary>
        public volatile bool Down = true;
        public Task PublishAsync(IReadOnlyList<QdEvent> events, CancellationToken ct = default) => Down ? Task.FromException(new InvalidOperationException("the transport is down")) : _inner.PublishAsync(events, ct);
        public Task AddGroupAsync(QdEventGroup group, CancellationToken ct = default) => _inner.AddGroupAsync(group, ct);
        public Task RemoveGroupAsync(string name, CancellationToken ct = default) => _inner.RemoveGroupAsync(name, ct);
        public Task<QdEventTransportStats> StatsAsync(CancellationToken ct = default) => _inner.StatsAsync(ct);
        public Task<(IReadOnlyList<QdEventDeadLetter> Items, int Total)> DeadLettersAsync(string group, int page, int size, CancellationToken ct = default) => _inner.DeadLettersAsync(group, page, size, ct);
        public Task<int> ReplayAsync(string group, IReadOnlyList<string>? ids = null, CancellationToken ct = default) => _inner.ReplayAsync(group, ids, ct);
        public Task<int> DiscardAsync(string group, IReadOnlyList<string>? ids = null, CancellationToken ct = default) => _inner.DiscardAsync(group, ids, ct);
    }

    [Fact]
    public async Task OverTheRealBus_AnAnnouncementThatTheTransportRefuses_IsCounted_NotKept_AndNotRetried()
    {
        var log = new LogLines();
        var catalog = Catalog();
        var transport = new DownTransport();
        var bus = new QdEventBus(null, null, new QdEventBusOptions { InstanceId = "copy-a", Transport = transport, Catalog = () => catalog });
        _disposables.Add(bus);
        var cache = new QdCache(new QdCacheInit { Store = new MemoryCacheStore(), Logger = log, Bus = bus });
        _disposables.Add(cache);
        await bus.StartAsync();
        await cache.StartAsync("copy-a", bus, transportShared: () => true);
        await cache.SetAsync("x:k", 1);
        Assert.Equal(0, (await cache.StatisticsAsync()).AnnounceFailures);
        await cache.DeleteAsync("x:k");
        await cache.DeleteAsync("x:k");
        await cache.DeleteByTagAsync("x:t");
        // The bus's plain publish swallows a refusing transport; the cache's announcement must see it
        Assert.Equal(3, (await cache.StatisticsAsync()).AnnounceFailures);
        Assert.Single(log.Warnings);
        Assert.Contains("the transport is down", log.Warnings[0]);
        // dropped, not kept for another try: when the transport is back, a marker published after is the first and only thing delivered
        var delivered = new List<string>();
        bus.Subscribe("cache:invalidated", (e, _) =>
        {
            lock (delivered) delivered.Add(e.Data["origin"]?.ToString() ?? "");
            return Task.CompletedTask;
        });
        transport.Down = false;
        await bus.PublishAsync("cache:invalidated", new Dictionary<string, object?> { ["origin"] = "marker", ["namespace"] = "marker", ["keys"] = new List<string> { "marker:k" } }, new QdEventAudience(Internal: true));
        Assert.True(await UntilAsync(() => Task.FromResult(delivered.Contains("marker"))));
        lock (delivered) Assert.Equal(["marker"], delivered);
        Assert.Equal(3, (await cache.StatisticsAsync()).AnnounceFailures);
    }

    [Fact]
    public async Task ACopyThatAnnouncesNothing_CountsNothing()
    {
        var bus = BrokenBus();
        var cache = new QdCache(new QdCacheInit { Store = new MemoryCacheStore(), Bus = bus });
        _disposables.Add(cache);
        await cache.StartAsync("a", bus, transportShared: () => false);
        await cache.DeleteAsync("x:k");
        Assert.Equal(0, (await cache.StatisticsAsync()).AnnounceFailures);
    }
}
