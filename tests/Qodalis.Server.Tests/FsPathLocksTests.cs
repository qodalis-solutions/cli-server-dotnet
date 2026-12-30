using Qodalis.Server.Plugin.FileSystem;

namespace Qodalis.Server.Tests;

/// <summary>The per-path write locks (L4): one at a time per path, and none is kept once nobody holds or waits for it.</summary>
public class FsPathLocksTests
{
    [Fact]
    public async Task ALockIsFreedWhenItsLastUserLeaves()
    {
        var owner = new object();
        for (var i = 0; i < 100; i++) await FileStoragePathLocks.RunAsync(owner, $"/p{i}", () => Task.FromResult(i));
        Assert.Equal(0, FileStoragePathLocks.ActiveLocks(owner));
        await Assert.ThrowsAsync<InvalidOperationException>(() => FileStoragePathLocks.RunAsync<int>(owner, "/boom", () => throw new InvalidOperationException()));
        Assert.Equal(0, FileStoragePathLocks.ActiveLocks(owner));
    }

    [Fact]
    public async Task OneAtATimePerPath_AndTheLockStaysWhileSomeoneWaits()
    {
        var owner = new object();
        var inside = 0;
        var overlap = false;
        var release = new TaskCompletionSource();
        async Task<int> Work(bool first, bool same)
        {
            if (same && Interlocked.Increment(ref inside) > 1) overlap = true;
            if (first) await release.Task;
            if (same) Interlocked.Decrement(ref inside);
            return 1;
        }
        var a = FileStoragePathLocks.RunAsync(owner, "/same", () => Work(true, true));
        var b = FileStoragePathLocks.RunAsync(owner, "/same", () => Work(false, true));
        var c = FileStoragePathLocks.RunAsync(owner, "/other", () => Work(false, false));
        await c;
        Assert.Equal(1, FileStoragePathLocks.ActiveLocks(owner));
        release.SetResult();
        await Task.WhenAll(a, b);
        Assert.False(overlap);
        Assert.Equal(0, FileStoragePathLocks.ActiveLocks(owner));
    }
}
