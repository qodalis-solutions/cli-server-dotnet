using System.Reflection;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Cache;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Cache;
using Qodalis.Server.Events;
using Qodalis.Server.Services;

namespace Qodalis.Server.Tests;

/// <summary>
/// The shared vectors of contract 35.8 (a copy of <c>2026-12-26-cache-one-mechanism-vectors.json</c>, run by every server): the key <c>cacheInvalidated</c> (what is published
/// for a delete, a tag invalidation, a clear and 101 keys, and what a receiving copy removes). The keys `stepCache` and `cacheInvalidate` are run by <c>FlowsStepCacheTests</c>.
/// </summary>
public sealed class CacheOneMechanismVectorTests : IAsyncLifetime
{
    private readonly List<IAsyncDisposable> _disposables = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var d in _disposables) await d.DisposeAsync();
    }

    private static JsonObject Part()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("events-vectors.2026-12-26-cache-one-mechanism-vectors.json")
            ?? throw new FileNotFoundException("2026-12-26-cache-one-mechanism-vectors.json");
        return JsonNode.Parse(stream)!["cacheInvalidated"]!.AsObject();
    }

    private static List<string>? Strings(JsonNode? node) => node is JsonArray a ? a.Select(x => (string)x!).ToList() : null;

    private static QdCacheChange ChangeOf(JsonObject change) => new()
    {
        Keys = Strings(change["keys"]), Tags = Strings(change["tags"]), Prefixes = Strings(change["prefixes"]), Pending = change["pending"]?.GetValue<bool>() == true,
    };

    private async Task<(QdCache Cache, QdEventBus Bus, List<JsonNode> Published)> RigAsync(string id)
    {
        var catalog = new QdEventCatalog();
        var builder = new QdEventCatalogBuilder();
        QdCoreEvents.Declare(builder);
        catalog.Add(QdCoreEvents.Source, builder.Entries);
        var bus = new QdEventBus(null, null, new QdEventBusOptions { InstanceId = id, Catalog = () => catalog });
        _disposables.Add(bus);
        var cache = new QdCache(new QdCacheInit { Store = new MemoryCacheStore(), Bus = bus });
        _disposables.Add(cache);
        var published = new List<JsonNode>();
        await bus.StartAsync();
        await cache.StartAsync(id, bus, transportShared: () => true);
        // after the cache's own subscription: the test sees what was published
        bus.Subscribe("cache:invalidated", (e, _) =>
        {
            lock (published) published.Add(JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(e.Data))!);
            return Task.CompletedTask;
        });
        return (cache, bus, published);
    }

    [Fact]
    public async Task Published_EveryVectorCase()
    {
        var part = Part();
        var origin = (string)part["origin"]!;
        var n = 0;
        foreach (var c in part["published"]!.AsArray())
        {
            var name = (string)c!["name"]!;
            var expected = c["expected"]!.ToJsonString();
            var events = QdCacheInvalidation.Events(origin, ChangeOf(c["change"]!.AsObject()));
            Assert.True(expected == JsonSerializer(events), $"{name}: {JsonSerializer(events)}");
            n++;
            if (c["operation"] is not JsonObject op) continue;
            // The same through the cache service
            var (cache, bus, published) = await RigAsync(origin);
            var kind = (string)op["op"]!;
            if (kind == "delete") await cache.DeleteAsync((string)op["key"]!);
            else if (kind == "deleteByTag") await cache.DeleteByTagAsync((string)op["tag"]!);
            else if (kind == "deleteByPrefix") await cache.DeleteByPrefixAsync((string)op["prefix"]!);
            else if (kind == "invalidateOnFollowUp")
            {
                // the follow-up of an event every copy received: the handler of invalidateOn deletes without announcing
                var tag = (string)op["tag"]!;
                cache.InvalidateOn("config:changed", _ => [tag]);
                await cache.SetAsync("x:a", 1, new QdCacheOptions { Tags = [tag] });
                await bus.PublishAsync("config:changed", new Dictionary<string, object?>());
                await Task.Delay(50);
                Assert.False((await cache.GetAsync<int>("x:a")).Found, name);
            }
            await Task.Delay(30);
            lock (published) Assert.True(expected == new JsonArray(published.Select(p => p.DeepClone()).ToArray()).ToJsonString(), $"{name} (service): {new JsonArray(published.Select(p => p.DeepClone()).ToArray()).ToJsonString()}");
        }
        Assert.Equal(10, n);
    }

    private static string JsonSerializer(IReadOnlyList<Dictionary<string, object?>> events) =>
        new JsonArray(events.Select(e => (JsonNode?)JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(e))).ToArray()).ToJsonString();

    [Fact]
    public async Task Received_EveryVectorCase()
    {
        var n = 0;
        foreach (var c in Part()["received"]!.AsArray())
        {
            var name = (string)c!["name"]!;
            var (cache, bus, _) = await RigAsync((string?)c["receiver"] ?? "copy-z");
            foreach (var e in c["entries"]!.AsArray())
                await cache.SetAsync((string)e!["key"]!, 1, new QdCacheOptions { Tags = Strings(e["tags"]) });
            var data = c["event"]!.AsObject().ToDictionary(kv => kv.Key, kv => (object?)Plain(kv.Value));
            await bus.PublishAsync(QdCacheLimitsAndNames.InvalidatedEvent, data, new QdEventAudience(Internal: true));
            await Task.Delay(60);
            var left = (await cache.KeysAsync(null, "", 1, 100)).Items.Select(k => k.Key).Order(StringComparer.Ordinal).ToList();
            Assert.True(string.Join(",", Strings(c["remaining"])!.Order(StringComparer.Ordinal)) == string.Join(",", left), $"{name}: {string.Join(",", left)}");
            n++;
        }
        Assert.Equal(7, n);
    }

    private static object? Plain(JsonNode? node) => node switch
    {
        JsonArray a => a.Select(Plain).ToList(),
        JsonValue v when v.GetValueKind() == System.Text.Json.JsonValueKind.True => true,
        JsonValue v when v.GetValueKind() == System.Text.Json.JsonValueKind.False => false,
        JsonValue v => v.GetValue<string>(),
        _ => null,
    };
}
