using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Qodalis.Server.Abstractions.Cache;
using Qodalis.Server.Cache;

namespace Qodalis.Server.Tests;

/// <summary>The cache over <c>IDistributedCache</c>: entries shared, tags and prefixes by versions.</summary>
public sealed class DistributedCacheStoreTests
{
    private static QdCache Copy(IDistributedCache shared) => new(new QdCacheInit { Store = new DistributedCacheStore(shared) });

    private static IDistributedCache Shared() => new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions()));

    [Fact]
    public async Task TwoDeploymentsOnOneSharedCache_KeepToTheirOwnKeys_TagsAndPrefixesIncluded()
    {
        var shared = Shared();
        var one = new QdCache(new QdCacheInit { Store = new DistributedCacheStore(shared, null, "dep1") });
        var two = new QdCache(new QdCacheInit { Store = new DistributedCacheStore(shared, null, "dep2") });
        await one.SetAsync("k", "from-one", new QdCacheOptions { Tags = ["t"] });
        await two.SetAsync("k", "from-two", new QdCacheOptions { Tags = ["t"] });
        Assert.Equal("from-one", (await one.GetAsync<string>("k")).Value);
        await two.DeleteByTagAsync("t");
        Assert.False((await two.GetAsync<string>("k")).Found);
        Assert.Equal("from-one", (await one.GetAsync<string>("k")).Value);
    }

    [Fact]
    public async Task WithoutADeploymentId_TheKeysCarryDefault_SoADefaultDeploymentSharesAndAnotherOneDoesNot()
    {
        var shared = Shared();
        var bare = new QdCache(new QdCacheInit { Store = new DistributedCacheStore(shared) });
        var named = new QdCache(new QdCacheInit { Store = new DistributedCacheStore(shared, null, "default") });
        var other = new QdCache(new QdCacheInit { Store = new DistributedCacheStore(shared, null, "dep1") });
        await bare.SetAsync("k", "v");
        Assert.Equal("v", (await named.GetAsync<string>("k")).Value);
        Assert.False((await other.GetAsync<string>("k")).Found);
    }

    [Fact]
    public async Task TwoCopies_ShareEntries_AndATagOrPrefixDeleteOnOneIsSeenByTheOther()
    {
        var shared = Shared();
        var a = Copy(shared);
        var b = Copy(shared);
        await a.SetAsync("shop:one", "1", new QdCacheOptions { Tags = ["t"] });
        await a.SetAsync("shop:two", "2");
        Assert.Equal("1", (await b.GetAsync<string>("shop:one")).Value);
        await b.DeleteByTagAsync("t");
        Assert.False((await a.GetAsync<string>("shop:one")).Found);
        Assert.True((await a.GetAsync<string>("shop:two")).Found);
        // an entry written with the tag after the delete reads again
        await a.SetAsync("shop:one", "again", new QdCacheOptions { Tags = ["t"] });
        Assert.Equal("again", (await b.GetAsync<string>("shop:one")).Value);
        await Task.Delay(5);
        await a.DeleteByPrefixAsync("shop:");
        Assert.False((await b.GetAsync<string>("shop:one")).Found);
        Assert.False((await b.GetAsync<string>("shop:two")).Found);
        await Task.Delay(5);
        await b.SetAsync("shop:two", "fresh");
        Assert.Equal("fresh", (await a.GetAsync<string>("shop:two")).Value);
        Assert.True(await a.DeleteAsync("shop:two"));
        Assert.False((await b.GetAsync<string>("shop:two")).Found);
    }

    [Fact]
    public void TheStoreIsNamedDistributed_ListsNothing_AndMountsThroughTheExtension()
    {
        var services = new ServiceCollection();
        services.AddSingleton(Shared());
        services.AddQdCacheOverDistributedCache();
        using var provider = services.BuildServiceProvider();
        var store = Assert.IsType<DistributedCacheStore>(provider.GetRequiredService<IQdCacheStore>());
        Assert.Equal(("distributed", true, false), (store.Name, store.Shared, store.Lists));
    }
}
