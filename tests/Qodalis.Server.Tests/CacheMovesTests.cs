using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Cache;
using Qodalis.Server.Abstractions.Health;
using Qodalis.Server.Cache;
using Qodalis.Server.Health;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Security;
using Qodalis.Server.Tests.Config;
using Qodalis.Server.Tests.Docker;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

/// <summary>
/// What moved onto the cache service (contract 35.5): the attention list and the docker compose-version check on <c>cache.Local</c>, <c>GET /flows/stats</c> per range
/// in the cache (10 s, tag <c>flows:stats</c>); each shows in the cache statistics under its namespace. (The update check has its own file: UpdatesCacheTests.)
/// </summary>
public sealed class CacheMovesTests
{
    private sealed class Probe(Action onCall) : IQdAttentionProvider
    {
        public string Source => "probe";

        public Task<IReadOnlyList<QdAttentionItem>> GetAsync(CancellationToken cancellationToken)
        {
            onCall();
            return Task.FromResult<IReadOnlyList<QdAttentionItem>>([new QdAttentionItem { Id = "p", Level = QdAttentionLevels.Warning, Title = "x" }]);
        }
    }

    private static async Task<List<string>> Namespaces(QdCache cache, string store) => (await cache.StatisticsAsync(store)).Namespaces.Select(n => n.Name).ToList();

    [Fact]
    public async Task TheAttentionList_IsComputedOnceForTheCacheTime_AndShownOnTheLocalCache_NotTheSharedOne()
    {
        var calls = 0;
        await using var h = await ConfigTestHost.StartAsync(qd => qd.Services.AddSingleton<IQdAttentionProvider>(new Probe(() => Interlocked.Increment(ref calls))));
        var service = h.Service<QdAttentionService>();
        var first = await service.GetAsync();
        await service.GetAsync();
        Assert.Equal(1, calls);
        Assert.Contains(first.Items, i => i.Id == "p");
        var cache = h.Service<QdCache>();
        Assert.Contains("attention", await Namespaces(cache, "local"));
        // this machine's: not in the main store
        Assert.DoesNotContain("attention", await Namespaces(cache, "main"));
    }

    [Fact]
    public async Task WithoutACache_TheAttentionServiceKeepsItsOwnResultForTheSameTime()
    {
        var calls = 0;
        var service = new QdAttentionService([new Probe(() => calls++)]);
        await service.GetAsync();
        await service.GetAsync();
        Assert.Equal(1, calls);
    }

    private static readonly QdPrincipal Reader = new("u1", "alice", ["flows:read"]);
    private static readonly QdPrincipal Nobody = new("u2", "bob", []);

    private static (FlowsService Service, QdCache Cache, FakeTimeProvider Clock) Flows()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T10:00:00.000Z", System.Globalization.CultureInfo.InvariantCulture));
        // the cache keeps its own clock, which no one moves: its ten seconds cannot run out however long a busy machine takes between two calls (the service's clock is the one that jumps hours)
        var cacheClock = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T10:00:00.000Z", System.Globalization.CultureInfo.InvariantCulture));
        var cache = new QdCache(new QdCacheInit { Store = new MemoryCacheStore(new MemoryCacheStoreOptions { Time = cacheClock }), Time = cacheClock });
        var service = new FlowsService(new FlowsServiceOptions
        {
            Store = new InMemoryFlowsStore(), Registry = new FlowStepRegistry(), EventBus = new RecordingBus(), HasPermission = _ => true, TimeProvider = clock,
            Cache = () => cache.Namespace("flows"),
        });
        return (service, cache, clock);
    }

    [Fact]
    public async Task FlowsStats_OneComputationPerRangeForTenSeconds_TaggedFlowsStats_ShownUnderTheNamespaceFlows_TheAnswerIsTheCachedComputations()
    {
        var (service, cache, clock) = Flows();
        using var _ = cache;
        var a = await service.StatsAsync(Reader, ["1h"]);
        // hours later by the service's clock: the kept answer is still the one computed at 10:00
        clock.Advance(TimeSpan.FromHours(2.5));
        var b = await service.StatsAsync(Reader, ["1h"]);
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(a), System.Text.Json.JsonSerializer.Serialize(b));
        var other = await service.StatsAsync(Reader, ["24h"]);
        Assert.NotEqual(a.To, other.To);
        var entry = await cache.EntryAsync("flows:stats:1h");
        Assert.NotNull(entry);
        Assert.Equal(["flows:stats"], entry!.Tags);
        // Ten seconds from the moment it was computed, by the cache's clock
        var expires = DateTimeOffset.Parse(entry.ExpiresAt, System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(DateTimeOffset.Parse("2026-12-26T10:00:10.000Z", System.Globalization.CultureInfo.InvariantCulture), expires);
        Assert.Equal(2, (await cache.StatisticsAsync()).Namespaces.First(n => n.Name == "flows").Entries);
        // dropped by its tag
        await cache.DeleteByTagAsync("flows:stats");
        Assert.NotEqual(a.To, (await service.StatsAsync(Reader, ["1h"])).To);
    }

    [Fact]
    public async Task FlowsStats_ThePermissionAndTheRangeAreCheckedBeforeTheCache()
    {
        var (service, cache, _) = Flows();
        using var _ = cache;
        Assert.Equal(403, (await Assert.ThrowsAsync<FlowsException>(() => service.StatsAsync(Nobody, ["1h"]))).Status);
        Assert.Equal(400, (await Assert.ThrowsAsync<FlowsException>(() => service.StatsAsync(Reader, ["bad"]))).Status);
        Assert.DoesNotContain("flows", await Namespaces(cache, "main"));
    }

    [Fact]
    public async Task TheDockerComposeCheck_AsksTheQdOnceForAMinute_AndShowsUnderTheNamespaceDockerOnTheLocalCache()
    {
        await using var h = await DockerHarness.StartAsync();
        var api = new DockerApi(h);
        Assert.Equal(200, (await api.Get("/compose")).Status);
        Assert.Equal(200, (await api.Get("/compose")).Status);
        Assert.Single(h.ComposeCalls().Where(c => c.Has("version")));
        Assert.Contains("docker", await Namespaces(h.Services.GetRequiredService<QdCache>(), "local"));
    }
}
