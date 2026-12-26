using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Cache;
using Qodalis.Cli.Cache;
using Qodalis.Cli.Plugin.Flows;
using Qodalis.Cli.Tests.Helpers;

namespace Qodalis.Cli.Tests;

/// <summary>The key of the step cache (contract 39): one random key in the private namespace flows.steps-key, read once per process, dropped by a cache:invalidated that covers it.</summary>
public sealed class FlowStepCacheKeyTests
{
    private const string Full = $"{FlowStepCacheKey.Namespace}:{FlowStepCacheKey.Entry}";

    private static FlowStepCacheKey HolderOn(CliCache cache) => new(() => cache.Namespace(FlowStepCacheKey.Namespace, new CliCacheNamespaceOptions { Private = true }));

    private static Dictionary<string, object?> Event(params (string Name, object? Value)[] fields)
    {
        var data = new Dictionary<string, object?> { ["origin"] = "b" };
        foreach (var (name, value) in fields) data[name] = value;
        return data;
    }

    [Fact]
    public void TheNamespaceIsPrivateFromTheStart_ThoughNobodyDeclaredIt()
    {
        var cache = new CliCache(new CliCacheInit { Store = new MemoryCacheStore() });
        Assert.True(cache.IsPrivate(Full));
        Assert.True(cache.IsPrivate("flows.steps:f1:1:n:abc"));
        Assert.False(cache.IsPrivate("flows.stepsx:key"));
    }

    // ------------------------------------------------------------------ made once and kept

    [Fact]
    public async Task ThirtyTwoRandomBytesAsBase64_WithNoExpiryInPractice_ReadOncePerProcess()
    {
        var time = new FakeTimeProvider();
        var cache = new CliCache(new CliCacheInit { Store = new MemoryCacheStore(new MemoryCacheStoreOptions { Time = time }), Time = time });
        var holder = HolderOn(cache);
        var key = (await holder.GetAsync())!;
        Assert.Equal(32, key.Length);
        var stored = (await cache.GetAsync<string>(Full)).Value;
        Assert.Equal(Convert.ToBase64String(key), stored);
        Assert.Equal(44, stored!.Length);
        var entry = (await cache.EntryAsync(Full))!;
        Assert.True(DateTimeOffset.Parse(entry.ExpiresAt, System.Globalization.CultureInfo.InvariantCulture) - time.GetUtcNow() > TimeSpan.FromDays(5 * 365));
        // read once: the entry may vanish, the process keeps what it read
        await cache.DeleteAsync(Full);
        Assert.Equal(key, await holder.GetAsync());
        Assert.False((await cache.GetAsync<string>(Full)).Found);
    }

    [Fact]
    public async Task TwoKeysAreNeverTheSame_AndConcurrentFirstUsesMakeOne()
    {
        var one = HolderOn(new CliCache(new CliCacheInit { Store = new MemoryCacheStore() }));
        var other = HolderOn(new CliCache(new CliCacheInit { Store = new MemoryCacheStore() }));
        Assert.NotEqual(await one.GetAsync(), await other.GetAsync());
        var holder = HolderOn(new CliCache(new CliCacheInit { Store = new MemoryCacheStore() }));
        var keys = await Task.WhenAll(holder.GetAsync(), holder.GetAsync(), holder.GetAsync());
        Assert.Equal(keys[0], keys[1]);
        Assert.Equal(keys[1], keys[2]);
    }

    [Fact]
    public async Task WithoutACacheServiceThereIsNoKey() => Assert.Null(await new FlowStepCacheKey(() => null).GetAsync());

    [Fact]
    public async Task TwoCopiesOnOneSharedStoreGetTheSameKey_StoresThatAreNotSharedEachHaveTheirOwn()
    {
        var shared = new SharedMemoryCacheStore(locks: true);
        var a = HolderOn(new CliCache(new CliCacheInit { Store = shared }));
        var b = HolderOn(new CliCache(new CliCacheInit { Store = shared }));
        var both = await Task.WhenAll(a.GetAsync(), b.GetAsync());
        Assert.Equal(both[0], both[1]);
        var c = HolderOn(new CliCache(new CliCacheInit { Store = shared }));
        Assert.Equal(both[0], await c.GetAsync());
        var x = HolderOn(new CliCache(new CliCacheInit { Store = new MemoryCacheStore() }));
        var y = HolderOn(new CliCache(new CliCacheInit { Store = new MemoryCacheStore() }));
        Assert.NotEqual(await x.GetAsync(), await y.GetAsync());
    }

    [Theory]
    [InlineData("short")]
    [InlineData("AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8")] // 31 bytes of base64 without the padding
    [InlineData("not base64 at all!!")]
    public async Task AnEntryThatIsNotThirtyTwoBytesOfBase64IsReplaced_NotUsed(string stored)
    {
        var cache = new CliCache(new CliCacheInit { Store = new MemoryCacheStore() });
        await cache.SetAsync(Full, stored, new CliCacheOptions { Ttl = 60 });
        var key = (await HolderOn(cache).GetAsync())!;
        Assert.Equal(32, key.Length);
        Assert.Equal(Convert.ToBase64String(key), (await cache.GetAsync<string>(Full)).Value);
    }

    // ------------------------------------------------------------------ a cache:invalidated that covers the key drops the kept copy

    public static IEnumerable<object[]> Covering() =>
    [
        ["the key", Event(("namespace", FlowStepCacheKey.Namespace), ("keys", new List<string> { Full }))],
        ["the namespace as all", Event(("namespace", FlowStepCacheKey.Namespace), ("all", true))],
        ["everything", Event(("all", true))],
        ["the empty prefix", Event(("prefixes", new List<string> { "" }))],
        ["the prefix of the namespace", Event(("namespace", FlowStepCacheKey.Namespace), ("prefixes", new List<string> { $"{FlowStepCacheKey.Namespace}:" }))],
        ["the key among others", Event(("namespace", FlowStepCacheKey.Namespace), ("keys", new List<string> { "flows.steps-key:other", Full }))],
    ];

    public static IEnumerable<object[]> NotCovering() =>
    [
        ["the namespace flows.steps", Event(("namespace", "flows.steps"), ("all", true))],
        ["a key of flows.steps", Event(("namespace", "flows.steps"), ("keys", new List<string> { "flows.steps:f1:1:n:abc" }))],
        ["another key of the namespace", Event(("namespace", FlowStepCacheKey.Namespace), ("keys", new List<string> { "flows.steps-key:other" }))],
        ["a tag", Event(("namespace", "flows.steps"), ("tags", new List<string> { "flows.steps:flow:f1" }))],
        ["a prefix of flows.steps", Event(("prefixes", new List<string> { "flows.steps:" }))],
        ["another namespace", Event(("namespace", "users"), ("all", true))],
        ["nothing", new Dictionary<string, object?>()],
    ];

    [Theory]
    [MemberData(nameof(Covering))]
    public async Task Covered_TheNextUseReadsTheStoreAgainAndGetsTheNewKey(string name, Dictionary<string, object?> data)
    {
        Assert.True(FlowStepCacheKey.InvalidationCovers(data), name);
        var cache = new CliCache(new CliCacheInit { Store = new MemoryCacheStore() });
        var holder = HolderOn(cache);
        var first = (await holder.GetAsync())!;
        await cache.DeleteAsync(Full);
        holder.Invalidated(data);
        var second = (await holder.GetAsync())!;
        Assert.NotEqual(first, second);
        Assert.Equal(Convert.ToBase64String(second), (await cache.GetAsync<string>(Full)).Value);
    }

    [Theory]
    [MemberData(nameof(NotCovering))]
    public async Task NotCovered_TheKeptCopyStays(string name, Dictionary<string, object?> data)
    {
        Assert.False(FlowStepCacheKey.InvalidationCovers(data), name);
        var cache = new CliCache(new CliCacheInit { Store = new MemoryCacheStore() });
        var holder = HolderOn(cache);
        var first = (await holder.GetAsync())!;
        await cache.DeleteAsync(Full);
        holder.Invalidated(data);
        Assert.Equal(first, await holder.GetAsync());
    }

    [Fact]
    public async Task ACopyThatPicksUpTheKeyAnotherCopyMade_ReadsItFromTheSharedStore()
    {
        var shared = new SharedMemoryCacheStore(locks: true);
        var storeA = new CliCache(new CliCacheInit { Store = shared });
        var storeB = new CliCache(new CliCacheInit { Store = shared });
        var a = HolderOn(storeA);
        var b = HolderOn(storeB);
        var first = (await a.GetAsync())!;
        Assert.Equal(first, await b.GetAsync());
        // the key is lost and made again by b; a drops its copy on the event and reads b's
        await storeA.DeleteAsync(Full);
        Assert.False((await storeB.GetAsync<string>(Full)).Found);
        b.Invalidated(Event(("all", true)));
        var second = (await b.GetAsync())!;
        Assert.NotEqual(first, second);
        a.Invalidated(Event(("all", true)));
        Assert.Equal(second, await a.GetAsync());
    }

    [Fact]
    public async Task ADropWhileTheKeyIsBeingRead_IsNotUndoneByTheLateAnswer()
    {
        var gate = new TaskCompletionSource();
        var cache = new CliCache(new CliCacheInit { Store = new MemoryCacheStore() });
        var holder = new FlowStepCacheKey(() => new SlowView(cache.Namespace(FlowStepCacheKey.Namespace, new CliCacheNamespaceOptions { Private = true }), gate.Task));
        var pending = holder.GetAsync();
        holder.Invalidated(Event(("all", true)));
        gate.SetResult();
        var late = (await pending)!;
        await cache.DeleteAsync(Full);
        Assert.NotEqual(late, await holder.GetAsync());
    }

    /// <summary>A view whose GetOrCreate waits for a gate, so that a drop can happen while the key is being read.</summary>
    private sealed class SlowView(ICliCache inner, Task gate) : ICliCache
    {
        public Task<CliCacheResult<T>> GetAsync<T>(string key, CancellationToken cancellationToken = default) => inner.GetAsync<T>(key, cancellationToken);
        public Task SetAsync(string key, object? value, CliCacheOptions? options = null, CancellationToken cancellationToken = default) => inner.SetAsync(key, value, options, cancellationToken);
        public Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default) => inner.DeleteAsync(key, cancellationToken);
        public async Task<T> GetOrCreateAsync<T>(string key, Func<Task<T>> factory, CliCacheOptions? options = null, CancellationToken cancellationToken = default)
        {
            await gate;
            return await inner.GetOrCreateAsync(key, factory, options, cancellationToken);
        }
        public Task<int> DeleteByTagAsync(string tag, CancellationToken cancellationToken = default) => inner.DeleteByTagAsync(tag, cancellationToken);
        public Task<int> DeleteByPrefixAsync(string prefix, CancellationToken cancellationToken = default) => inner.DeleteByPrefixAsync(prefix, cancellationToken);
        public ICliCache Namespace(string name) => inner.Namespace(name);
        public IDisposable InvalidateOn(string pattern, Func<Qodalis.Cli.Abstractions.Events.CliEvent, IEnumerable<string>> tags) => inner.InvalidateOn(pattern, tags);
        public IDisposable InvalidatePrefixOn(string pattern, Func<Qodalis.Cli.Abstractions.Events.CliEvent, IEnumerable<string>> prefixes) => inner.InvalidatePrefixOn(pattern, prefixes);
        public ICliCache Local => inner.Local;
        public IDisposable RegisterLocal(CliLocalCacheRegistration registration) => inner.RegisterLocal(registration);
    }
}
