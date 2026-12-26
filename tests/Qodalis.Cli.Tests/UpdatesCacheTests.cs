using Qodalis.Cli.Abstractions.Cache;
using Qodalis.Cli.Cache;
using Qodalis.Cli.Plugin.Admin.Services;
using Qodalis.Cli.Tests.Helpers;

namespace Qodalis.Cli.Tests;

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

    private sealed record Copy(UpdateChecker Checker, FakeNuGetFeed Feed, CliCache Cache);

    private Copy NewCopy(ICliCacheStore? store, FakeTimeProvider time, string? file = null, bool withCache = true)
    {
        var feed = new FakeNuGetFeed { Versions = ["1.0.0-beta.99"] };
        var cache = new CliCache(new CliCacheInit { Store = store ?? new MemoryCacheStore(), Time = time });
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
        await a.Checker.CheckAsync();
        Assert.Equal(2, a.Feed.Calls.Count);
    }

    [Fact]
    public async Task WithoutACache_OrWhenTheFileIsTheOnlyMemory_TheCheckerWorksAsBefore_TheFileIsTheColdStart()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"qcli-updates-cache-{Guid.NewGuid():N}");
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
    public async Task ItShowsOnTheCacheStats_UnderTheAdminNamespace()
    {
        var time = new FakeTimeProvider();
        var a = NewCopy(new SharedMemoryCacheStore(time), time);
        await a.Checker.CheckAsync();
        var stats = await a.Cache.StatisticsAsync();
        Assert.Equal(1, stats.Namespaces.First(n => n.Name == "admin").Entries);
    }
}
