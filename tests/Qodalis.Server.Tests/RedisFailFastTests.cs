using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Qodalis.Server.Abstractions.Cache;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Cache;
using Qodalis.Server.Plugin.Cache.Redis;
using Qodalis.Server.Plugin.Config.Redis;
using Qodalis.Server.Tests.Helpers;
using StackExchange.Redis;

namespace Qodalis.Server.Tests;

/// <summary>
/// Contract 40, fail fast: after a command was not answered, or the connection was refused, the Redis cache store and the settings store answer "unavailable" at once for one second
/// instead of waiting for the timeout again; a ping always goes to Redis, and an answered ping ends the window. The Redis here is <see cref="FakeRespRedis"/>, which can hold its replies back.
/// </summary>
public sealed class RedisFailFastTests
{
    private static QdCacheStored Entry() => new()
    {
        Value = "\"v\"", WrittenAt = Now(), ExpiresAt = Now() + 60_000, StaleUntil = Now() + 60_000, Tags = [],
    };

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private static int Count(FakeRespRedis fake, string command)
    {
        lock (fake.Commands) return fake.Commands.Count(c => c == command);
    }

    private static int FreeClosedPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    [Fact]
    public async Task TheCacheStore_AfterATimeout_AnswersUnavailableAtOnce_NothingReachesRedis_ForOneSecond_ThenTriesAgain()
    {
        using var fake = new FakeRespRedis();
        var time = new FakeTimeProvider();
        await using var store = new RedisCacheStore(new RedisCacheStoreOptions { Url = fake.Url, Time = time });
        await store.PingAsync();
        fake.Hang = true;
        var timedOut = Stopwatch.StartNew();
        var first = await Assert.ThrowsAnyAsync<Exception>(() => store.GetAsync("a:k"));
        Assert.IsNotType<RedisStoreUnavailableException>(first);
        Assert.InRange(timedOut.Elapsed.TotalSeconds, 1, 5);

        var reached = Count(fake, "GET");
        var quick = Stopwatch.StartNew();
        for (var i = 0; i < 10; i++)
        {
            await Assert.ThrowsAsync<RedisStoreUnavailableException>(() => store.GetAsync("a:k"));
            await Assert.ThrowsAsync<RedisStoreUnavailableException>(() => store.SetAsync("a:k", Entry()));
            await Assert.ThrowsAsync<RedisStoreUnavailableException>(() => store.DeleteAsync("a:k"));
            await Assert.ThrowsAsync<RedisStoreUnavailableException>(() => store.LockAsync("a:k", 1000));
        }
        Assert.True(quick.Elapsed < TimeSpan.FromMilliseconds(1500), $"40 calls took {quick.Elapsed}");
        Assert.Equal(reached, Count(fake, "GET"));

        // The window ends after a second: the next call is sent again
        fake.Hang = false;
        time.Advance(TimeSpan.FromMilliseconds(1100));
        Assert.Null(await store.GetAsync("a:k"));
        Assert.Equal(reached + 1, Count(fake, "GET"));
    }

    [Fact]
    public async Task APing_AlwaysGoesToRedis_AndAnAnsweredPingEndsTheWindow()
    {
        using var fake = new FakeRespRedis();
        var time = new FakeTimeProvider();
        await using var store = new RedisCacheStore(new RedisCacheStoreOptions { Url = fake.Url, Time = time });
        await store.PingAsync();
        fake.Hang = true;
        await Assert.ThrowsAnyAsync<Exception>(() => store.GetAsync("a:k"));
        await Assert.ThrowsAsync<RedisStoreUnavailableException>(() => store.GetAsync("a:k"));

        var pings = Count(fake, "PING");
        var waited = Stopwatch.StartNew();
        var ping = await Assert.ThrowsAnyAsync<Exception>(() => store.PingAsync());
        Assert.IsNotType<RedisStoreUnavailableException>(ping); // it went to Redis and waited for it
        Assert.True(waited.Elapsed > TimeSpan.FromSeconds(1), $"the ping took {waited.Elapsed}");
        Assert.True(Count(fake, "PING") > pings);

        fake.Hang = false;
        await store.PingAsync();
        // The clock did not move: the answer closed the window
        Assert.Null(await store.GetAsync("a:k"));
    }

    [Fact]
    public async Task ARefusedConnection_OpensTheWindowToo()
    {
        await using var store = new RedisCacheStore(new RedisCacheStoreOptions { Url = $"redis://127.0.0.1:{FreeClosedPort()}/0", Time = new FakeTimeProvider() });
        var first = await Assert.ThrowsAnyAsync<Exception>(() => store.GetAsync("a:k"));
        Assert.IsNotType<RedisStoreUnavailableException>(first);
        var quick = Stopwatch.StartNew();
        for (var i = 0; i < 10; i++) await Assert.ThrowsAsync<RedisStoreUnavailableException>(() => store.GetAsync("a:k"));
        Assert.True(quick.Elapsed < TimeSpan.FromMilliseconds(1500), $"10 calls took {quick.Elapsed}");
    }

    [Fact]
    public async Task GetOrCreate_OnAnUnavailableStore_RunsTheFactoryOnceAndReturns_NeverOneTimeoutPerStep()
    {
        using var fake = new FakeRespRedis();
        // The store's clock stands still, so the one-second window cannot end in the middle of the test on a loaded machine
        await using var store = new RedisCacheStore(new RedisCacheStoreOptions { Url = fake.Url, Time = new FakeTimeProvider() });
        var cache = new QdCache(new QdCacheInit { Store = store });
        await store.PingAsync();
        fake.Hang = true;
        var runs = 0;
        int Sent() { lock (fake.Commands) return fake.Commands.Count; }
        var sentBefore = Sent();
        // read (one command, one timeout), then the lock and the write are refused at once: nothing more reaches Redis (counted, not timed: a loaded machine is slow)
        var value = await cache.GetOrCreateAsync("a:k", () => Task.FromResult(++runs), new QdCacheOptions { Ttl = 60 });
        Assert.Equal(1, value);
        Assert.Equal(1, runs);
        Assert.Equal(1, Sent() - sentBefore); // the GET only: no lock command, no write, so no second and third timeout

        for (var i = 0; i < 10; i++) Assert.Equal(i + 2, await cache.GetOrCreateAsync("a:k", () => Task.FromResult(++runs), new QdCacheOptions { Ttl = 60 }));
        Assert.Equal(1, Sent() - sentBefore); // the ten calls sent nothing
        Assert.Equal(11, runs); // nothing was stored: each call ran the factory, once
        fake.Hang = false;
    }

    [Fact]
    public async Task TheSettingsStore_AfterATimeout_AnswersUnavailableAtOnce_AndAPingGoesToRedis()
    {
        using var fake = new FakeRespRedis();
        var time = new FakeTimeProvider();
        await using var store = new RedisConfigStore(new RedisConfigStoreOptions { Url = fake.Url }, time);
        await store.ReadyAsync();
        fake.Hang = true;
        var timedOut = Stopwatch.StartNew();
        var first = await Assert.ThrowsAnyAsync<Exception>(() => store.ReadAsync("p", "s"));
        Assert.IsType<QdConfigStoreUnavailableException>(first);
        Assert.IsNotType<RedisConfigUnavailableException>(first.InnerException); // Redis was asked and did not answer
        Assert.InRange(timedOut.Elapsed.TotalSeconds, 1, 5);

        // the fake notes the command when it reads it: on a loaded machine that can come after the client's timeout
        for (var wait = 0; wait < 400 && Count(fake, "HGETALL") == 0; wait++) await Task.Delay(25);
        var reached = Count(fake, "HGETALL");
        var quick = Stopwatch.StartNew();
        for (var i = 0; i < 10; i++)
        {
            await Assert.ThrowsAsync<QdConfigStoreUnavailableException>(() => store.ReadAsync("p", "s"));
            await Assert.ThrowsAsync<QdConfigStoreUnavailableException>(() => store.WriteAsync("p", "s", new Dictionary<string, System.Text.Json.Nodes.JsonNode?> { ["k"] = 1 }));
        }
        Assert.True(quick.Elapsed < TimeSpan.FromMilliseconds(1500), $"20 calls took {quick.Elapsed}");
        Assert.Equal(reached, Count(fake, "HGETALL"));

        fake.Hang = false;
        // A ping goes to Redis and its answer ends the window (the replies held back come out first: on a loaded machine the ping may need another try)
        for (var attempt = 0; ; attempt++)
        {
            try { await store.PingAsync(); break; }
            catch (Exception) when (attempt < 4) { }
        }
        Assert.Empty((await store.ReadAsync("p", "s")).Values);
        Assert.Equal(reached + 1, Count(fake, "HGETALL"));
    }
}
