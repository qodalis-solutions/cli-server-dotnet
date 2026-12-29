using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Qodalis.Server.Abstractions.Cache;
using Qodalis.Server.Abstractions.Health;
using Qodalis.Server.Cache;
using Qodalis.Server.Health;
using Qodalis.Server.Plugin.Config.Redis;

namespace Qodalis.Server.Tests;

/// <summary>A Redis that hangs: the config store gives up in about two seconds, and the cache health entry turns ok only when Redis answers a ping, not when memory answers a read.</summary>
public sealed class RedisHangTests
{
    [Fact]
    public async Task TheConfigStore_GivesUpOnARedisThatAcceptsAndNeverAnswers_InAboutTwoSeconds()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var clients = new List<TcpClient>();
        _ = Task.Run(async () => { try { while (true) clients.Add(await listener.AcceptTcpClientAsync()); } catch { } });
        try
        {
            var store = new RedisConfigStore(new RedisConfigStoreOptions { Url = $"redis://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}" });
            var started = Stopwatch.StartNew();
            var read = store.ReadAsync("p", "s");
            var done = await Task.WhenAny(read, Task.Delay(60_000));
            Assert.Same(read, done);
            Assert.True(read.IsFaulted, "a Redis that never answers was read");
            await Assert.ThrowsAnyAsync<Exception>(() => read); // observed
            Assert.InRange(started.Elapsed.TotalSeconds, 0, 50); // the connection attempt and the command, two seconds each; the rest is room for a busy machine (a Redis that is never given up on takes the whole minute)
            await store.DisposeAsync();
        }
        finally
        {
            listener.Stop();
            foreach (var c in clients) c.Dispose();
        }
    }

    private sealed class MemoryWithADownBackend : IQdCacheStore
    {
        private readonly MemoryCacheStore _memory = new();
        public bool Up = true;
        public int Pings;
        public string Name => "hybrid";
        public bool Shared => false;
        public bool Lists => true;
        public QdCacheLimits? Limits => null;
        public Action<string>? EvictionListener { get => _memory.EvictionListener; set => _memory.EvictionListener = value; }
        public bool CanLock => false;
        public Task<QdCacheStored?> GetAsync(string key, CancellationToken ct = default) => _memory.GetAsync(key, ct);
        public Task SetAsync(string key, QdCacheStored entry, CancellationToken ct = default) => Up ? _memory.SetAsync(key, entry, ct) : throw new IOException("redis down");
        public Task<bool> DeleteAsync(string key, CancellationToken ct = default) => Up ? _memory.DeleteAsync(key, ct) : throw new IOException("redis down");
        public Task<int> DeleteByTagAsync(string tag, bool quiet = false, CancellationToken ct = default) => _memory.DeleteByTagAsync(tag, quiet, ct);
        public Task<int> DeleteByPrefixAsync(string prefix, bool quiet = false, CancellationToken ct = default) => _memory.DeleteByPrefixAsync(prefix, quiet, ct);
        public Task<(IReadOnlyList<QdCacheKeyInfo> Items, int Total)> KeysAsync(string prefix, string q, int page, int size, CancellationToken ct = default) => _memory.KeysAsync(prefix, q, page, size, ct);
        public Task<QdCacheStoreStats> StatsAsync(CancellationToken ct = default) => _memory.StatsAsync(ct);
        public Task<Func<Task>?> LockAsync(string key, int milliseconds, CancellationToken ct = default) => Task.FromResult<Func<Task>?>(null);
        public Task PingAsync(CancellationToken ct = default)
        {
            Interlocked.Increment(ref Pings);
            return Up ? Task.CompletedTask : throw new IOException("redis down");
        }
    }

    [Fact]
    public async Task AHitFromMemory_DoesNotTurnTheCacheHealthOk_WhileRedisIsDown_OnlyAPingThatWorksDoes()
    {
        var store = new MemoryWithADownBackend();
        var health = new QdServiceHealth();
        var cache = new QdCache(new QdCacheInit { Store = store, Health = health });
        string State() => health.GetAll().Single(s => s.Id == QdCache.HealthId).State;
        await cache.SetAsync("a:k", "v");
        store.Up = false;
        await cache.SetAsync("a:k2", "v"); // the write fails: failing
        Assert.Equal(QdServiceStates.Failing, State());
        for (var i = 0; i < 5; i++) Assert.True((await cache.GetAsync<string>("a:k")).Found);
        Assert.Equal(QdServiceStates.Failing, State());
        store.Up = true;
        Assert.True((await cache.GetAsync<string>("a:k")).Found);
        Assert.Equal(QdServiceStates.Ok, State());
        Assert.True(store.Pings > 0);
    }
}
