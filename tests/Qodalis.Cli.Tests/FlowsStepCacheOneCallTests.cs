using System.Diagnostics;
using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Cache;
using Qodalis.Cli.Abstractions.Flows;
using Qodalis.Cli.Cache;
using Qodalis.Cli.Plugin.Cache.Redis;
using Qodalis.Cli.Plugin.Flows;

namespace Qodalis.Cli.Tests;

/// <summary>
/// Contract 40, one call per cached step: the call of a step with <c>cache</c> is the factory of the cache's get-or-create (the store's lock between copies), so concurrent first runs of one key make one
/// call; a failed call is not stored and the next waiter calls; the wait is bounded by the step's timeout; with the store unavailable the step calls without the lock. The shared vectors cover the cases
/// that need only a memory store (<c>together</c> in <see cref="FlowsStepCacheTests"/>); these are what needs a store that is shared, held elsewhere, dead or real.
/// </summary>
[Collection("Real Redis")]
public sealed class FlowsStepCacheOneCallTests
{
    private static string? Url => Environment.GetEnvironmentVariable("QCLI_TEST_REDIS") is { Length: > 0 } v ? v : null;

    private static Task<byte[]?> TestKey() => Task.FromResult<byte[]?>(Enumerable.Range(0, 32).Select(i => (byte)i).ToArray());

    private static FlowStepContext Ctx(string key, int? timeoutMs = null, string flowId = "f1") => new()
    {
        Config = new JsonObject { ["cache"] = new JsonObject { ["key"] = key, ["ttlSeconds"] = 60 } },
        Context = new FlowContext { Run = new FlowRunRef("r", "c"), Flow = new FlowRef(flowId, "x", 1) },
        IdempotencyKey = "r:n:1",
        Caller = new Qodalis.Cli.Security.CliPrincipal("flow:x", "flow:x", []),
        Flow = new FlowRef(flowId, "x", 1),
        RunId = "r",
        NodeId = "n",
        TimeoutMs = timeoutMs,
    };

    private sealed class Upstream(params JsonNode?[] outputs)
    {
        public int Calls;
        public Func<FlowStepContext, CancellationToken, Task<FlowStepResult>> Step => async (_, _) =>
        {
            var n = Interlocked.Increment(ref Calls) - 1;
            await Task.Delay(30);
            return outputs[Math.Min(n, outputs.Length - 1)] is { } output
                ? FlowStepResult.Next("out", output.DeepClone())
                : throw new FlowStepException("upstream_down", "down");
        };
    }

    /// <summary>A shared store whose lock another copy holds for ever, and that holds nothing.</summary>
    private sealed class LockHeldElsewhere : ICliCacheStore
    {
        public string Name => "redis";
        public bool Shared => true;
        public bool Lists => false;
        public CliCacheLimits? Limits => null;
        public Action<string>? EvictionListener { get; set; }
        public bool CanLock => true;
        public int LockTries;
        public Task<CliCacheStored?> GetAsync(string key, CancellationToken ct = default) => Task.FromResult<CliCacheStored?>(null);
        public Task SetAsync(string key, CliCacheStored entry, CancellationToken ct = default) => Task.CompletedTask;
        public Task<bool> DeleteAsync(string key, CancellationToken ct = default) => Task.FromResult(false);
        public Task<int> DeleteByTagAsync(string tag, bool quiet = false, CancellationToken ct = default) => Task.FromResult(0);
        public Task<int> DeleteByPrefixAsync(string prefix, bool quiet = false, CancellationToken ct = default) => Task.FromResult(0);
        public Task<(IReadOnlyList<CliCacheKeyInfo> Items, int Total)> KeysAsync(string prefix, string q, int page, int size, CancellationToken ct = default) => Task.FromResult<(IReadOnlyList<CliCacheKeyInfo>, int)>(([], 0));
        public Task<CliCacheStoreStats> StatsAsync(CancellationToken ct = default) => Task.FromResult(new CliCacheStoreStats(0, 0, []));
        public Task<Func<Task>?> LockAsync(string key, int milliseconds, CancellationToken ct = default)
        {
            Interlocked.Increment(ref LockTries);
            return Task.FromResult<Func<Task>?>(null);
        }
    }

    private static bool Cached(FlowStepResult r) => r is FlowStepNext { Output: JsonObject o } && o["cached"]?.GetValue<bool>() == true;

    [Fact]
    public async Task ALockHeldElsewhereForTheWholeTimeout_NeverHangsTheStep_ItEndsWithinTheStepsTimeout()
    {
        var store = new LockHeldElsewhere();
        var steps = new CliCache(new CliCacheInit { Store = store }).Namespace(FlowStepCache.Namespace);
        var upstream = new Upstream(new JsonObject { ["status"] = 200 });
        var wrapped = FlowStepCache.Wrap(upstream.Step, () => steps, FlowStepCacheKind.Http, TestKey);
        var started = Stopwatch.StartNew();
        var result = await wrapped(Ctx("k", timeoutMs: 1000), CancellationToken.None);
        // waited for the other copy up to the step's one second, then called; the cache's own lock time is ten, so under eight seconds is the step's limit that ended the wait (a busy machine adds to the one second)
        Assert.InRange(started.Elapsed.TotalSeconds, 0.9, 8);
        Assert.False(Cached(result));
        Assert.Equal(1, upstream.Calls);
        Assert.True(store.LockTries > 1);
    }

    [Fact]
    public async Task AFailingCall_IsRethrownAsItWas_AndIsNotStored()
    {
        var steps = new CliCache(new CliCacheInit { Store = new MemoryCacheStore() }).Namespace(FlowStepCache.Namespace);
        var upstream = new Upstream(null, new JsonObject { ["status"] = 200 });
        var wrapped = FlowStepCache.Wrap(upstream.Step, () => steps, FlowStepCacheKind.Http, TestKey);
        var error = await Assert.ThrowsAsync<FlowStepException>(() => wrapped(Ctx("k"), CancellationToken.None));
        Assert.Equal("upstream_down", error.Code);
        var next = await wrapped(Ctx("k"), CancellationToken.None);
        Assert.False(Cached(next)); // the failure was not stored: this one called
        Assert.True(Cached(await wrapped(Ctx("k"), CancellationToken.None)));
        Assert.Equal(2, upstream.Calls);
    }

    [Fact]
    public async Task ADebugRun_ReadsButNeverStoresAndNeverLocks()
    {
        var store = new LockHeldElsewhere();
        var steps = new CliCache(new CliCacheInit { Store = store }).Namespace(FlowStepCache.Namespace);
        var upstream = new Upstream(new JsonObject { ["status"] = 200 });
        var wrapped = FlowStepCache.Wrap(upstream.Step, () => steps, FlowStepCacheKind.Http, TestKey);
        var debug = new FlowStepContext
        {
            Config = Ctx("k").Config, Context = Ctx("k").Context, IdempotencyKey = "r:n:1", Caller = Ctx("k").Caller, Flow = Ctx("k").Flow, RunId = "r", NodeId = "n", Debug = true,
        };
        await wrapped(debug, CancellationToken.None);
        Assert.Equal(0, store.LockTries);
        Assert.Equal(1, upstream.Calls);
    }

    [Fact]
    public async Task WithTheStoreUnavailable_EachRunCallsOnceWithoutTheLock_AndNoSecondTimeout()
    {
        using var fake = new FakeRespRedis();
        await using var store = new RedisCacheStore(new RedisCacheStoreOptions { Url = fake.Url, Time = new Qodalis.Cli.Tests.Helpers.FakeTimeProvider() }); // the window cannot end mid-test
        var steps = new CliCache(new CliCacheInit { Store = store }).Namespace(FlowStepCache.Namespace);
        await store.PingAsync();
        fake.Hang = true;
        var upstream = new Upstream(new JsonObject { ["status"] = 200 });
        var wrapped = FlowStepCache.Wrap(upstream.Step, () => steps, FlowStepCacheKind.Http, TestKey);
        // counted, not timed (a loaded machine is slow): what reaches Redis is the read alone, one timeout, and then nothing: the lock and the write are refused at once
        int Sent() { lock (fake.Commands) return fake.Commands.Count; }
        var sentBefore = Sent();
        Assert.False(Cached(await wrapped(Ctx("k"), CancellationToken.None)));
        // the fake notes a command when it reads it, which on a loaded machine can come after the client gave up
        for (var wait = 0; wait < 400 && Sent() == sentBefore; wait++) await Task.Delay(25);
        Assert.Equal(1, Sent() - sentBefore);
        Assert.False(Cached(await wrapped(Ctx("k"), CancellationToken.None)));
        Assert.Equal(1, Sent() - sentBefore);
        Assert.Equal(2, upstream.Calls);
        fake.Hang = false;
    }

    // ------------------------------------------------------------------ two copies on one real Redis

    private static ICliCache Copy(string prefix)
    {
        var store = new RedisCacheStore(new RedisCacheStoreOptions { Url = Url, KeyPrefix = prefix });
        return new CliCache(new CliCacheInit { Store = store }).Namespace(FlowStepCache.Namespace);
    }

    [SkippableFact]
    public async Task TwoCopiesOnOneRedis_FifteenCallersEach_MakeOneCall_AndTwentyNineAnswerCached()
    {
        Skip.If(Url == null, "QCLI_TEST_REDIS names a Redis");
        var prefix = $"qcli:cache:test-{Guid.NewGuid():N}:";
        var upstream = new Upstream(new JsonObject { ["status"] = 200, ["body"] = "ok" });
        // Each copy keeps its own cache (as two server processes do)
        var copyA = Copy(prefix);
        var copyB = Copy(prefix);
        var a = FlowStepCache.Wrap(upstream.Step, () => copyA, FlowStepCacheKind.Http, TestKey);
        var b = FlowStepCache.Wrap(upstream.Step, () => copyB, FlowStepCacheKind.Http, TestKey);
        var results = await Task.WhenAll(Enumerable.Range(0, 30).Select(i => (i % 2 == 0 ? a : b)(Ctx("cross"), CancellationToken.None)));
        Assert.Equal(1, upstream.Calls);
        Assert.Equal(29, results.Count(Cached));
        Assert.All(results, r => Assert.Equal(200, (int)((FlowStepNext)r).Output!["status"]!));
    }

    [SkippableFact]
    public async Task TwoCopiesOnOneRedis_AFirstCallThatFails_IsNotStored_TheNextWaiterCalls_OneRunFails()
    {
        Skip.If(Url == null, "QCLI_TEST_REDIS names a Redis");
        var prefix = $"qcli:cache:test-{Guid.NewGuid():N}:";
        var upstream = new Upstream(null, new JsonObject { ["status"] = 200 });
        var copyA = Copy(prefix);
        var copyB = Copy(prefix);
        var a = FlowStepCache.Wrap(upstream.Step, () => copyA, FlowStepCacheKind.Http, TestKey);
        var b = FlowStepCache.Wrap(upstream.Step, () => copyB, FlowStepCacheKind.Http, TestKey);
        var outcomes = await Task.WhenAll(Enumerable.Range(0, 12).Select(async i =>
        {
            try { return await (i % 2 == 0 ? a : b)(Ctx("cross-fail"), CancellationToken.None); }
            catch (FlowStepException) { return null; }
        }));
        Assert.Equal(2, upstream.Calls);
        Assert.Equal(1, outcomes.Count(o => o == null));
        Assert.Equal(10, outcomes.Count(o => o != null && Cached(o)));
    }
}
