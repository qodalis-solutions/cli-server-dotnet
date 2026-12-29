using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Health;
using Qodalis.Server.Config;
using Qodalis.Server.Health;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

/// <summary>Settings catch up (contract 36): a failed reload is tried again with a backoff, and a copy compares its sections' versions with the store on a timer.</summary>
public sealed class ConfigReloaderTests
{
    /// <summary>A store that counts what it is asked, can fail its reads and can leave out <c>VersionsAsync</c>.</summary>
    private sealed class CountingStore(bool versions = true) : IQdConfigStore
    {
        private readonly InMemoryConfigStore _inner = new();
        public int Reads;
        public int FailReads;
        /// <summary>When set, a read waits for it before it answers (so that two reloads are in flight at once).</summary>
        public volatile TaskCompletionSource? ReadGate;
        public readonly List<IReadOnlyList<(string, string)>> VersionCalls = [];
        public string Source => "database";

        public async Task<QdConfigStoredSection> ReadAsync(string provider, string section, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Reads);
            if (ReadGate is { } gate) await gate.Task;
            if (Interlocked.Decrement(ref FailReads) >= 0) throw new InvalidOperationException("the store is down");
            Interlocked.Exchange(ref FailReads, 0);
            return await _inner.ReadAsync(provider, section, cancellationToken);
        }

        public async Task<IReadOnlyList<long>?> VersionsAsync(IReadOnlyList<(string Provider, string Section)> sections, CancellationToken cancellationToken = default)
        {
            if (!versions) return null;
            lock (VersionCalls) VersionCalls.Add(sections.ToList());
            return await _inner.VersionsAsync(sections, cancellationToken);
        }

        public Task<QdConfigStoredSection> WriteAsync(string provider, string section, IReadOnlyDictionary<string, JsonNode?> changes, long? expectedVersion = null, CancellationToken cancellationToken = default) =>
            _inner.WriteAsync(provider, section, changes, expectedVersion, cancellationToken);

        public int VersionQueries
        {
            get
            {
                lock (VersionCalls) return VersionCalls.Count;
            }
        }
    }

    /// <summary>Records every report (the health service keeps only the last state).</summary>
    private sealed class RecordingHealth : IQdServiceHealth
    {
        public readonly List<string> Reports = [];
        public void Register(string id, string name, string? description = null) { }
        public void ReportOk(string id) { lock (Reports) Reports.Add("ok"); }
        public void ReportFailure(string id, string error) { lock (Reports) Reports.Add("failing: " + error); }
        public IReadOnlyList<QdServiceStatus> GetAll() => [];
        public int Count(Func<string, bool> match)
        {
            lock (Reports) return Reports.Count(match);
        }
        public string? First(Func<string, bool> match)
        {
            lock (Reports) return Reports.FirstOrDefault(match);
        }
    }

    private sealed class Rig : IDisposable
    {
        public CountingStore Store;
        public QdStoredConfigProvider Provider;
        public FakeTimeProvider Time = new();
        public RecordingHealth Health = new();
        public QdConfigReloader Reloader;
        public readonly List<int> Applied = [];

        public Rig(bool versions = true)
        {
            Store = new CountingStore(versions);
            Provider = new QdStoredConfigProvider(new QdStoredConfigProviderOptions
            {
                Id = "billing",
                Title = "Billing",
                Sections = [new QdConfigSectionDefinition { Id = "invoices", Settings = [new() { Key = "a", Type = "number", Default = 0, Apply = v => { lock (Applied) Applied.Add((int)v!); } }] }],
            });
            var registry = new QdConfigRegistry(Store);
            registry.Add(Provider);
            Reloader = new QdConfigReloader(registry, "x", Health, null, new QdConfigCatchUpOptions { TimeProvider = Time });
        }

        public async Task StartAsync()
        {
            await Provider.AttachStoreAsync(Store); // holds version 0
            await Store.WriteAsync("billing", "invoices", new Dictionary<string, JsonNode?> { ["a"] = 1 });
            Interlocked.Exchange(ref Store.Reads, 0); // the reads of the attach do not count
        }

        public long Held => Provider.HeldVersions().Sections.Single().Version;

        public Task Event() => Reloader.HandleAsync(new QdEvent { Type = "config:changed", Data = new Dictionary<string, object?> { ["provider"] = "billing", ["section"] = "invoices", ["origin"] = "other" } }, "core");

        public void Dispose() => Reloader.Dispose();
    }

    private static Task<bool> Until(Func<bool> condition) => CopyServer.UntilAsync(condition);

    [Fact]
    public async Task AFailedReload_IsTriedAgainAfter5s_Doubling_UntilItWorks_ThenTheHealthEntryClears()
    {
        using var rig = new Rig();
        await rig.StartAsync();
        rig.Store.FailReads = 3;
        var start = rig.Time.Peek;
        await rig.Event();
        Assert.Equal(1, rig.Store.Reads);
        Assert.Equal(1, rig.Health.Count(r => r.StartsWith("failing")));
        Assert.Equal(start + TimeSpan.FromSeconds(5), rig.Time.NextDue);

        rig.Time.Advance(TimeSpan.FromMilliseconds(4999));
        Assert.Equal(1, rig.Store.Reads);
        rig.Time.Advance(TimeSpan.FromMilliseconds(1)); // 5 s
        Assert.True(await Until(() => rig.Store.Reads == 2 && rig.Time.NextDue == start + TimeSpan.FromSeconds(15)));
        rig.Time.Advance(TimeSpan.FromSeconds(10)); // + 10 s
        Assert.True(await Until(() => rig.Store.Reads == 3 && rig.Time.NextDue == start + TimeSpan.FromSeconds(35)));
        rig.Time.Advance(TimeSpan.FromSeconds(20)); // + 20 s: the fourth works
        Assert.True(await Until(() => rig.Store.Reads == 4 && rig.Held == 1 && rig.Health.Count(r => r == "ok") == 1));
        Assert.Equal(0, rig.Time.ActiveTimers);
        rig.Time.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(4, rig.Store.Reads);
    }

    [Theory]
    [InlineData(0, 5)]
    [InlineData(1, 10)]
    [InlineData(2, 20)]
    [InlineData(5, 160)]
    [InlineData(6, 300)]
    [InlineData(7, 300)]
    [InlineData(500, 300)]
    public void TheBackoffIs5sDoubling_AtMost5Minutes(int attempts, int seconds) =>
        Assert.Equal(TimeSpan.FromSeconds(seconds), QdConfigReloader.RetryDelay(attempts, TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(5)));

    [Fact]
    public async Task Every5Minutes_TheVersionsAreComparedInOneQuery_AndTheSectionsBehindAreReloaded()
    {
        using var rig = new Rig();
        await rig.StartAsync();
        await rig.Reloader.CheckAsync(); // brings version 1 here, so that nothing is behind below
        rig.Store.VersionCalls.Clear();
        var reads = rig.Store.Reads;
        rig.Reloader.Start();
        rig.Time.Advance(TimeSpan.FromMinutes(5));
        Assert.True(await Until(() => rig.Store.VersionQueries == 1));
        Assert.Equal([("billing", "invoices")], rig.Store.VersionCalls[0]);
        Assert.Equal(reads, rig.Store.Reads); // not behind: nothing reloaded
        await rig.Store.WriteAsync("billing", "invoices", new Dictionary<string, JsonNode?> { ["a"] = 2 }); // an announcement was lost
        rig.Time.Advance(TimeSpan.FromMinutes(5));
        Assert.True(await Until(() => rig.Held == 2));
        Assert.Equal([1, 2], rig.Applied);
    }

    [Fact]
    public async Task ASectionThatIsBehind_RaisesTheHealthEntryUntilItIsCaughtUp()
    {
        using var rig = new Rig();
        await rig.StartAsync();
        rig.Store.FailReads = 1;
        rig.Reloader.Start();
        rig.Time.Advance(TimeSpan.FromMinutes(5));
        Assert.True(await Until(() => rig.Health.Count(r => r.StartsWith("failing")) >= 1));
        Assert.Contains("behind", rig.Health.First(r => r.StartsWith("failing")));
        Assert.Equal(0, rig.Health.Count(r => r == "ok"));
        Assert.True(await Until(() => rig.Time.NextDue != null && rig.Time.ActiveTimers == 2));
        rig.Time.Advance(TimeSpan.FromSeconds(5)); // the retry works
        Assert.True(await Until(() => rig.Held == 1 && rig.Health.Count(r => r == "ok") == 1));
    }

    [Fact]
    public async Task AStoreWithoutVersions_MakesEverySectionBeReadAgain()
    {
        using var rig = new Rig(versions: false);
        await rig.StartAsync();
        var before = rig.Store.Reads;
        rig.Reloader.Start();
        rig.Time.Advance(TimeSpan.FromMinutes(5));
        Assert.True(await Until(() => rig.Held == 1));
        Assert.Equal(before + 1, rig.Store.Reads);
        Assert.Empty(rig.Health.Reports); // nothing is known to be behind
    }

    [Fact]
    public async Task Stop_EndsTheTimers_NoCheckAndNoRetryRunsAfterwards()
    {
        using var rig = new Rig();
        await rig.StartAsync();
        rig.Store.FailReads = 1000;
        rig.Reloader.Start();
        await rig.Event();
        Assert.Equal(2, rig.Time.ActiveTimers); // the check and the retry
        rig.Reloader.Stop();
        Assert.Equal(0, rig.Time.ActiveTimers);
        rig.Time.Advance(TimeSpan.FromHours(1));
        Assert.Equal(0, rig.Store.VersionQueries);
        Assert.Equal(1, rig.Store.Reads);
    }

    [Fact]
    public async Task TwoFailingReloadsOfOneSectionAtOnce_LeaveOneRetryTimer_AndStopLeavesNoneToFire()
    {
        using var rig = new Rig();
        await rig.StartAsync();
        rig.Store.FailReads = 1000;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Store.ReadGate = gate;
        var first = rig.Event();
        var second = rig.Event();
        // Both took the (empty) retry slot before either failed; the provider runs them one after the other
        Assert.True(await Until(() => rig.Store.Reads == 1));
        gate.SetResult();
        await Task.WhenAll(first, second);
        Assert.Equal(1, rig.Time.ActiveTimers); // the second timer replaced the first, which was disposed
        rig.Reloader.Stop();
        Assert.Equal(0, rig.Time.ActiveTimers);
        rig.Time.Advance(TimeSpan.FromHours(1));
        Assert.Equal(2, rig.Store.Reads); // the two reloads only: nothing fired after Stop
    }

    [Fact]
    public async Task TheStoresAnswerTheVersionsOfTheSectionsAskedFor_ZeroForNone()
    {
        var memory = new InMemoryConfigStore();
        await memory.WriteAsync("p", "s", new Dictionary<string, JsonNode?> { ["a"] = 1 });
        await memory.WriteAsync("p", "s", new Dictionary<string, JsonNode?> { ["a"] = 2 });
        IReadOnlyList<(string, string)> ask = [("p", "s"), ("p", "none")];
        Assert.Equal([2L, 0L], await memory.VersionsAsync(ask));

        var path = Path.Combine(Path.GetTempPath(), $"qd-versions-{Guid.NewGuid():N}.json");
        try
        {
            var file = new JsonFileConfigStore(path);
            await file.WriteAsync("p", "s", new Dictionary<string, JsonNode?> { ["a"] = 1 });
            Assert.Equal([1L, 0L], await file.VersionsAsync(ask));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
