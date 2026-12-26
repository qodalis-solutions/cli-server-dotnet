using Qodalis.Cli.Plugin.Cache.Redis;
using Qodalis.Cli.Plugin.Config.Redis;
using StackExchange.Redis;

namespace Qodalis.Cli.Tests;

/// <summary>
/// The Redis config store's version query and the Redis cache's ping, over a socket to <see cref="FakeRespRedis"/> (NOT a real Redis, see there): the real StackExchange.Redis
/// client sends them and parses the replies. What stays unproven here is the Lua of <see cref="RedisConfigStore.VersionsScript"/> itself and the behaviour of a real server
/// (<c>QCLI_TEST_REDIS</c> runs the other tests against one).
/// </summary>
public sealed class RedisOverTheWireTests
{
    [Fact]
    public async Task TheVersionQuery_SendsOneEvalWithEveryKey_AndReadsTheVersionsBack_ZeroForAMissingOne()
    {
        using var redis = new FakeRespRedis();
        redis.Hashes["qcli:config:p:a"] = new() { ["version"] = "3", ["values"] = "{}" };
        redis.Hashes["qcli:config:q:b"] = new() { ["version"] = "12" };
        var store = new RedisConfigStore(new RedisConfigStoreOptions { Url = redis.Url });
        try
        {
            await store.ReadyAsync();
            var versions = await store.VersionsAsync([("p", "a"), ("p", "missing"), ("q", "b")]);
            Assert.Equal([3L, 0L, 12L], versions);
            // one round trip for all three, keyed by the store's own key names
            Assert.Single(redis.Commands, c => c.StartsWith("EVAL", StringComparison.Ordinal));
            Assert.Contains("EVAL 3 qcli:config:p:a qcli:config:p:missing qcli:config:q:b", redis.Commands);
            Assert.Empty(await store.VersionsAsync([]) ?? [1L]);
        }
        finally
        {
            await ((RedisConfigClient)store.Client).DisposeAsync();
        }
    }

    [Fact]
    public async Task ARedisThatRefusesTheScript_IsAnErrorOfTheQuery_NotASilentZero()
    {
        using var redis = new FakeRespRedis();
        var store = new RedisConfigStore(new RedisConfigStoreOptions { Url = redis.Url });
        try
        {
            await store.ReadyAsync();
            // the fake only knows the versions script: asking with another text is refused by the server, and the error reaches the caller
            await Assert.ThrowsAsync<RedisServerException>(() => store.Client.EvaluateAsync("return 1", ["k"], []));
        }
        finally
        {
            await ((RedisConfigClient)store.Client).DisposeAsync();
        }
    }

    [Fact]
    public async Task TheCachePing_SendsAPing_AndIsQuietWhenItIsAnswered()
    {
        using var redis = new FakeRespRedis();
        var store = new RedisCacheStore(new RedisCacheStoreOptions { Url = redis.Url });
        try
        {
            await store.PingAsync();
            Assert.Contains("PING", redis.Commands);
        }
        finally
        {
            await store.StopAsync();
        }
    }

    [Fact]
    public async Task TheCachePing_ThrowsWhenTheServerAnswersAnError()
    {
        using var redis = new FakeRespRedis { PingError = "LOADING Redis is loading the dataset in memory" };
        var store = new RedisCacheStore(new RedisCacheStoreOptions { Url = redis.Url });
        try
        {
            var error = await Assert.ThrowsAnyAsync<RedisException>(() => store.PingAsync());
            Assert.Contains("loading", error.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            await store.StopAsync();
        }
    }
}
