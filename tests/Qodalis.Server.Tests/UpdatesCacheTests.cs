using Qodalis.Server.Abstractions.Cache;
using Qodalis.Server.Cache;
using Qodalis.Server.Plugin.Admin.Services;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

/// <summary>The update check on the cache service (contract 35.5): one copy checks, the others read; the file stays as the cold start.</summary>
public sealed class UpdatesCacheTests : IAsyncLifetime
{
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);
    private readonly List<IDisposable> _disposables = [];
    private readonly List<string> _dirs = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync()
    {
        foreach (var d in _disposables) d.Dispose();
        foreach (var dir in _dirs)
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
        return Task.CompletedTask;
    }

    private sealed record Copy(UpdateChecker Checker, FakeNuGetFeed Feed, QdCache Cache);

    private Copy NewCopy(IQdCacheStore? store, FakeTimeProvider time, string? file = null, bool withCache = true)
    {
        var feed = new FakeNuGetFeed { Versions = ["1.0.0-beta.99"] };
        var cache = new QdCache(new QdCacheInit { Store = store ?? new MemoryCacheStore(), Time = time });
        _disposables.Add(cache);
        var checker = new UpdateChecker(new UpdateCheckerSources
        {
            ServerVersion = () => "1.0.0-beta.33",
            NuGetFeed = FakeNuGetFeed.Feed,
            HttpHandler = feed,
            Cache = withCache ? () => cache.Namespace("admin") : null,
            File = file,
            Time = time,
        }, new AdminUpdateCheckOptions { Interval = 6 * Hour });
        _disposables.Add(checker);
        return new Copy(checker, feed, cache);
    }

    [Fact]
    public async Task TheCheckingCopyWritesAdminUpdatesForTwiceTheInterval_AnotherCopyReadsItWithoutAskingNuGet()
    {
        var time = new FakeTimeProvider();
        var store = new SharedMemoryCacheStore(time);
        var a = NewCopy(store, time);
        var b = NewCopy(store, time);
        var done = await a.Checker.CheckAsync();
        Assert.True(done.Server!.UpdateAvailable);
        Assert.Equal("1.0.0-beta.99", done.Server.Latest);
        Assert.Single(a.Feed.Calls);
        var entry = await a.Cache.EntryAsync("admin:updates");
        Assert.NotNull(entry);
        var ttl = DateTimeOffset.Parse(entry!.ExpiresAt, System.Globalization.CultureInfo.InvariantCulture) - time.GetUtcNow();
        Assert.InRange(ttl, 12 * Hour - TimeSpan.FromMinutes(1), 12 * Hour);
        // the other copy has never checked: it answers what A kept
        Assert.Null(b.Checker.Result().CheckedAt);
        var read = await b.Checker.CurrentAsync();
        Assert.Equal(done.CheckedAt, read.CheckedAt);
        Assert.Equal("1.0.0-beta.99", read.Server!.Latest);
        Assert.Empty(b.Feed.Calls);
    }

    [Fact]
    public async Task AScheduledCheckIsSkippedWhenTheKeptResultIsRecent_AndRunsWhenOld_AForcedCheckAlwaysRuns()
    {
        var time = new FakeTimeProvider();
        var store = new SharedMemoryCacheStore(time);
        var a = NewCopy(store, time);
        var b = NewCopy(store, time);
        await a.Checker.CheckAsync();
        await b.Checker.CheckIfDueAsync();
        Assert.Empty(b.Feed.Calls);
        time.Advance(TimeSpan.FromHours(5.7));
        await b.Checker.CheckIfDueAsync();
        Assert.Single(b.Feed.Calls);
        // A reads what B just wrote
        Assert.Equal(b.Checker.Result().CheckedAt, (await a.Checker.CurrentAsync()).CheckedAt);
        // a forced check runs (a check that another copy finished in the last second is the one it takes)
        time.Advance(TimeSpan.FromSeconds(2));
        await a.Checker.CheckAsync();
        Assert.Equal(2, a.Feed.Calls.Count);
    }

    [Fact]
    public async Task WithoutACache_OrWhenTheFileIsTheOnlyMemory_TheCheckerWorksAsBefore_TheFileIsTheColdStart()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"qd-updates-cache-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        _dirs.Add(dir);
        var file = Path.Combine(dir, UpdateChecker.FileName);
        await File.WriteAllTextAsync(file, """{"checkedAt":"2026-12-20T10:00:00.000Z","server":null,"consolePlugins":[],"serverPlugins":[],"codePlugins":[],"count":0}""");
        var time = new FakeTimeProvider();
        var a = NewCopy(null, time, file, withCache: false);
        Assert.Equal("2026-12-20T10:00:00.000Z", a.Checker.Result().CheckedAt);
        Assert.Equal("2026-12-20T10:00:00.000Z", (await a.Checker.CurrentAsync()).CheckedAt);
        var withCache = NewCopy(null, time, file);
        // nothing kept yet: the file's result stands
        Assert.Equal("2026-12-20T10:00:00.000Z", (await withCache.Checker.CurrentAsync()).CheckedAt);
        await withCache.Checker.CheckAsync();
        Assert.NotEqual("2026-12-20T10:00:00.000Z", (await withCache.Checker.CurrentAsync()).CheckedAt);
    }

    [Fact]
    public async Task ItShowsOnTheCacheStats_UnderTheAdminNamespace_TheResultAndTheOneSecondMarkerTheWaitingCopiesTake()
    {
        var time = new FakeTimeProvider();
        var a = NewCopy(new SharedMemoryCacheStore(time), time);
        await a.Checker.CheckAsync();
        var stats = await a.Cache.StatisticsAsync();
        Assert.Equal(2, stats.Namespaces.First(n => n.Name == "admin").Entries);
        Assert.NotNull(await a.Cache.EntryAsync("admin:updates"));
    }

    // ------------------------------------------------------------------ one copy checks (contract 36)

    [Fact]
    public async Task TwoCopiesThatTickTogether_OneAsksNuGet_BothEndWithTheResult()
    {
        var time = new FakeTimeProvider();
        var store = new SharedMemoryCacheStore(time, locks: true);
        var a = NewCopy(store, time);
        var b = NewCopy(store, time);
        var gate = new TaskCompletionSource();
        a.Feed.Gate = gate.Task;
        b.Feed.Gate = gate.Task;
        var first = a.Checker.CheckIfDueAsync();
        var second = b.Checker.CheckIfDueAsync();
        // the copy that got the lock is inside its fetch; the other one waits for it
        Assert.True(await CopyServer.UntilAsync(() => a.Feed.Calls.Count + b.Feed.Calls.Count == 1));
        Assert.True(await CopyServer.UntilAsync(() => store.LockRequests.Count >= 2));
        gate.SetResult();
        var results = await Task.WhenAll(first, second);
        Assert.Equal(1, a.Feed.Calls.Count + b.Feed.Calls.Count);
        Assert.All(results, r => Assert.Equal("1.0.0-beta.99", r.Server?.Latest));
    }

    [Fact]
    public async Task TheFactoryOfTheCheckMayTakeAsLongAsItsFetches_NotOnlyThe30SecondsOfTheCacheDefault()
    {
        var time = new FakeTimeProvider();
        var store = new SharedMemoryCacheStore(time, locks: true);
        var a = NewCopy(store, time);
        var gate = new TaskCompletionSource();
        a.Feed.Gate = gate.Task;
        var check = a.Checker.CheckAsync();
        Assert.True(await CopyServer.UntilAsync(() => a.Feed.Calls.Count == 1));
        // The factory's timer must exist before the clock moves, or the clock moves past a timer that is created later and nothing wakes it
        for (var i = 0; i < 1000 && time.ActiveTimers == 0; i++) await Task.Delay(10);
        Assert.True(time.ActiveTimers > 0, "the factory timer was never created");
        // A slow NuGet: three minutes later the fetch is still allowed (its own limit is 15 s a request, the check's is the sum)
        // The fake clock runs every due timer inside Advance, so a factory that was cut would be cut by now; the marker is the gate: the fetch is released after the advance and must still answer
        time.Advance(TimeSpan.FromMinutes(3));
        gate.SetResult();
        Assert.Equal("1.0.0-beta.99", (await check).Server!.Latest);
    }

    [Fact]
    public async Task TheCheckTakesTheCacheLockForTheTimeOfItsFetchesAnd30Seconds_BeforeItFetches_AndNeverDeletesTheKeptResultFirst()
    {
        var time = new FakeTimeProvider();
        var store = new SharedMemoryCacheStore(time, locks: true);
        var a = NewCopy(store, time);
        await a.Checker.CheckAsync();
        time.Advance(TimeSpan.FromSeconds(2)); // the one-second marker of the first check is gone
        await a.Checker.CheckAsync();
        Assert.Equal(2, a.Feed.Calls.Count);
        Assert.NotEmpty(store.LockRequests);
        // The lock outlives the check: the most its fetches can take (two lists of 10 pages and NuGet, 15 s each) and 30 s more (contract 38)
        Assert.All(store.LockRequests, ms => Assert.Equal((2 * 10 + 1) * 15_000 + 30_000, ms));
        Assert.DoesNotContain("admin:updates", store.Deleted);
        Assert.Empty(store.Deleted);
    }

    [Fact]
    public async Task ACopyThatChecksLate_ReadsWhatTheOtherStored_InsteadOfFetching()
    {
        var time = new FakeTimeProvider();
        var store = new SharedMemoryCacheStore(time, locks: true);
        var a = NewCopy(store, time);
        var b = NewCopy(store, time);
        await a.Checker.CheckIfDueAsync();
        var read = await b.Checker.CheckIfDueAsync();
        Assert.Empty(b.Feed.Calls);
        Assert.Equal("1.0.0-beta.99", read.Server?.Latest);
    }

    [Fact]
    public async Task ACheckThatFailed_IsNotStored()
    {
        var time = new FakeTimeProvider();
        var a = NewCopy(new SharedMemoryCacheStore(time, locks: true), time);
        a.Feed.Down = true;
        var result = await a.Checker.CheckAsync();
        Assert.False(string.IsNullOrEmpty(result.Error));
        Assert.Null(await a.Cache.EntryAsync("admin:updates"));
    }
}
