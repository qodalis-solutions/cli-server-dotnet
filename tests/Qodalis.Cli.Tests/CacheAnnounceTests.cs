using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Abstractions.Cache;
using Qodalis.Cli.Abstractions.DataExplorer;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Cache;
using Qodalis.Cli.Events;
using Qodalis.Cli.Plugin.Admin.Services;
using Qodalis.Cli.Plugin.Databases.EfCore;
using Qodalis.Cli.Plugin.Events.EfCore;
using Qodalis.Cli.Services;
using Qodalis.Cli.Tests.Helpers;

namespace Qodalis.Cli.Tests;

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

    private sealed record Copy(CliCache Cache, CliEventBus Bus, List<Dictionary<string, object?>> Published, string Id);

    private static CliEventCatalog Catalog()
    {
        var catalog = new CliEventCatalog();
        var builder = new CliEventCatalogBuilder();
        CliCoreEvents.Declare(builder);
        catalog.Add(CliCoreEvents.Source, builder.Entries);
        return catalog;
    }

    private string NewBridge()
    {
        var file = Path.Combine(Path.GetTempPath(), $"qcli-cache-announce-{Guid.NewGuid():N}.db");
        _files.Add(file);
        return file;
    }

    /// <summary>A copy: its own bus over the database transport (or the memory one), and its own cache over <paramref name="store"/>.</summary>
    private async Task<Copy> CopyAsync(string id, string? bridge, ICliCacheStore? store = null)
    {
        ICliEventTransport? transport = null;
        if (bridge != null)
        {
            var services = new ServiceCollection();
            var tables = QcliEfTables.Resolve(new Qodalis.Cli.Abstractions.Helpers.QcliTableNameOptions(), EventsModelBuilderExtensions.TableBaseNames.ToDictionary(n => n, n => "qcli_" + n));
            services.AddDbContextFactory<EventsDbContext>(o =>
            {
                o.UseSqlite($"Data Source={bridge};Pooling=False");
                o.UseQcliTables(tables);
            });
            var sp = services.BuildServiceProvider();
            _sync.Add(sp);
            transport = new EfCoreEventTransport(sp.GetRequiredService<IDbContextFactory<EventsDbContext>>(), new EfCoreEventTransportOptions { PollMs = 20 });
        }
        var catalog = Catalog();
        var bus = new CliEventBus(null, null, new CliEventBusOptions { InstanceId = id, Transport = transport, Catalog = () => catalog });
        _disposables.Add(bus);
        var cache = new CliCache(new CliCacheInit { Store = store ?? new MemoryCacheStore(), Bus = bus });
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

    private static async Task<bool> Gone(CliCache cache, string key) => !(await cache.GetAsync<int>(key)).Found;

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
        await Task.Delay(150);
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
        await b.Cache.SetAsync("x:1", 1, new CliCacheOptions { Tags = ["x:t"] });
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
        await a.Cache.SetAsync("t", 1, new CliCacheOptions { Tags = ["t"] });
        await b.Cache.SetAsync("t", 1, new CliCacheOptions { Tags = ["t"] });
        await a.Bus.PublishAsync("config:changed", new Dictionary<string, object?> { ["provider"] = "p", ["section"] = "s", ["keys"] = new List<string>() });
        Assert.True(await UntilAsync(async () => await Gone(b.Cache, "t") && await Gone(a.Cache, "t")));
        await Task.Delay(150);
        Assert.Equal(0, a.Published.Count + b.Published.Count);
    }

    /// <summary>A memory store that says it is shared (what the Redis store is): the cache service leaves its deletes to it.</summary>
    private sealed class SharedMemoryStore : ICliCacheStore
    {
        private readonly MemoryCacheStore _inner = new();
        public string Name => "redis";
        public bool Shared => true;
        public bool Lists => true;
        public CliCacheLimits? Limits => null;
        public Action<string>? EvictionListener { get => _inner.EvictionListener; set => _inner.EvictionListener = value; }
        public Task<CliCacheStored?> GetAsync(string key, CancellationToken ct = default) => _inner.GetAsync(key, ct);
        public Task SetAsync(string key, CliCacheStored entry, CancellationToken ct = default) => _inner.SetAsync(key, entry, ct);
        public Task<bool> DeleteAsync(string key, CancellationToken ct = default) => _inner.DeleteAsync(key, ct);
        public Task<int> DeleteByTagAsync(string tag, bool quiet = false, CancellationToken ct = default) => _inner.DeleteByTagAsync(tag, quiet, ct);
        public Task<int> DeleteByPrefixAsync(string prefix, bool quiet = false, CancellationToken ct = default) => _inner.DeleteByPrefixAsync(prefix, quiet, ct);
        public Task<(IReadOnlyList<CliCacheKeyInfo> Items, int Total)> KeysAsync(string prefix, string q, int page, int size, CancellationToken ct = default) => _inner.KeysAsync(prefix, q, page, size, ct);
        public Task<CliCacheStoreStats> StatsAsync(CancellationToken ct = default) => _inner.StatsAsync(ct);
    }

    [Fact]
    public async Task AMemoryTransportAnnouncesNothing_AndNeitherDoesASharedStore()
    {
        var solo = await CopyAsync("copy-a", null);
        await solo.Cache.SetAsync("x:k", 1);
        await solo.Cache.DeleteAsync("x:k");
        await Task.Delay(100);
        Assert.Empty(solo.Published);

        var bridge = NewBridge();
        var a = await CopyAsync("copy-s", bridge, new SharedMemoryStore());
        await a.Cache.SetAsync("x:k", 1);
        await a.Cache.DeleteAsync("x:k");
        await a.Cache.DeleteByTagAsync("x:t");
        await a.Cache.DeleteByPrefixAsync("x:");
        await Task.Delay(150);
        Assert.Empty(a.Published);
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
        var declared = a.Service<ICliEventCatalog>().Find("cache:invalidated")!;
        Assert.Equal("core", declared.Source);
        Assert.Equal(CliEventAudienceKind.Internal, declared.Audience.Kind);
        Assert.False(declared.Triggers);
        await a.Service<CliCache>().SetAsync("x:k", 1);
        await b.Service<CliCache>().SetAsync("x:k", 1);
        await a.Service<CliCache>().DeleteAsync("x:k");
        Assert.True(await UntilAsync(() => Gone(b.Service<CliCache>(), "x:k")));
        var subs = (await b.Client.GetStringAsync("/api/v1/qcli/events/subscribers?size=100"));
        var doc = System.Text.Json.JsonDocument.Parse(subs).RootElement;
        var items = doc.TryGetProperty("items", out var i) ? i : doc;
        var mine = items.EnumerateArray().Where(s => s.GetProperty("pattern").GetString() == "cache:invalidated").ToList();
        var sub = Assert.Single(mine);
        Assert.Equal("cache", sub.GetProperty("source").GetString());
        Assert.True(sub.GetProperty("system").GetBoolean());
        Assert.Equal("Drops the entries another copy deleted", sub.GetProperty("title").GetString());

        // a solo server (the memory transport) has no such subscription
        await using var solo = await CopyServer.StartAsync(new CopiesHub(), "solo", cli => cli.ServerOptions.EventsTransport = "memory");
        var soloDoc = System.Text.Json.JsonDocument.Parse(await solo.Client.GetStringAsync("/api/v1/qcli/events/subscribers?size=100")).RootElement;
        var soloItems = soloDoc.TryGetProperty("items", out var si) ? si : soloDoc;
        Assert.DoesNotContain(soloItems.EnumerateArray(), s => s.GetProperty("pattern").GetString() == "cache:invalidated");
    }
}
