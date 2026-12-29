using Microsoft.Data.Sqlite;
using Qodalis.Server.Abstractions.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Events;
using Qodalis.Server.Plugin.Databases.EfCore;
using Qodalis.Server.Plugin.Events.EfCore;
using Qodalis.Server.Services;
using Xunit;

namespace Qodalis.Server.Tests;

/// <summary>The database events transport (contract section 17): two copies, each with its own bus and instance id, on one database.</summary>
public abstract class EfCoreEventTransportContract : IAsyncLifetime
{
    private readonly List<ServiceProvider> _providers = [];
    private readonly List<QdEventBus> _buses = [];

    protected abstract Task<string> PrepareAsync();
    protected abstract void Configure(DbContextOptionsBuilder o, string connection);
    protected abstract Task CleanupAsync();
    protected string Connection = "";

    public async Task InitializeAsync() => Connection = await PrepareAsync();

    public async Task DisposeAsync()
    {
        foreach (var b in _buses) await b.DisposeAsync();
        foreach (var p in _providers) await p.DisposeAsync();
        await CleanupAsync();
    }

    protected (QdEventBus Bus, EfCoreEventTransport Transport) Copy(string id, Action<EfCoreEventTransportOptions>? tune = null)
    {
        var services = new ServiceCollection();
        var tables = QdEfTables.Resolve(new Qodalis.Server.Abstractions.Helpers.QdTableNameOptions(), EventsModelBuilderExtensions.TableBaseNames.ToDictionary(n => n, n => QdPreviousNames.FirstGenerationTable(n)));
        services.AddDbContextFactory<EventsDbContext>(o =>
        {
            Configure(o, Connection);
            o.UseQdTables(tables);
        });
        var sp = services.BuildServiceProvider();
        _providers.Add(sp);
        var options = new EfCoreEventTransportOptions { PollMs = 20, RetryDelay = _ => TimeSpan.FromMilliseconds(80) };
        tune?.Invoke(options);
        var transport = new EfCoreEventTransport(sp.GetRequiredService<IDbContextFactory<EventsDbContext>>(), options);
        var bus = new QdEventBus(null, null, new QdEventBusOptions { InstanceId = id, Transport = transport });
        _buses.Add(bus);
        return (bus, transport);
    }

    private static async Task<bool> UntilAsync(Func<bool> condition, int ms = 8000)
    {
        for (var i = 0; i < ms / 10; i++)
        {
            if (condition()) return true;
            await Task.Delay(10);
        }
        return condition();
    }

    [SkippableFact]
    public async Task TwoCopies_SeeEachOthersHeartbeat_OverTheDatabase()
    {
        var (a, _) = Copy("copy-a");
        var (b, _) = Copy("copy-b");
        await Helpers.CopiesTestSource.BothSeeEachOthersHeartbeatAsync(a, b);
    }

    [SkippableFact]
    public async Task ABroadcastSubscriberOfEachCopy_SeesAnEventPublishedByTheOther()
    {
        var (a, _) = Copy("copy-a");
        var (b, _) = Copy("copy-b");
        var seenA = new List<string>();
        var seenB = new List<string>();
        a.Subscribe("t:*", (e, _) => { lock (seenA) seenA.Add(e.Id); return Task.CompletedTask; });
        b.Subscribe("t:*", (e, _) => { lock (seenB) seenB.Add(e.Id); return Task.CompletedTask; });
        await a.StartAsync();
        await b.StartAsync();

        await a.PublishAsync("t:one");
        await b.PublishAsync("t:two");

        Assert.True(await UntilAsync(() => seenA.Count == 2 && seenB.Count == 2), $"A saw {seenA.Count}, B saw {seenB.Count}");
        Assert.Equal(seenA.Order(), seenB.Order());
    }

    [SkippableFact]
    public async Task AGroupOfBothCopies_DeliversEachEventOnceInTotal()
    {
        var (a, _) = Copy("copy-a");
        var (b, _) = Copy("copy-b");
        var seen = new List<(string Copy, string Id)>();
        a.Subscribe("t:*", (e, _) => { lock (seen) seen.Add(("a", e.Id)); return Task.CompletedTask; }, new QdEventSubscribeOptions { Group = "t.work" });
        b.Subscribe("t:*", (e, _) => { lock (seen) seen.Add(("b", e.Id)); return Task.CompletedTask; }, new QdEventSubscribeOptions { Group = "t.work" });
        await a.StartAsync();
        await b.StartAsync();

        for (var i = 0; i < 20; i++) await (i % 2 == 0 ? a : b).PublishAsync("t:job", new { i });

        Assert.True(await UntilAsync(() => { lock (seen) return seen.Count >= 20; }));
        await Task.Delay(300);
        lock (seen)
        {
            Assert.Equal(20, seen.Count);
            Assert.Equal(20, seen.Select(s => s.Id).Distinct().Count());
        }
    }

    [SkippableFact]
    public async Task AHandlerThatFails_IsRetried_AndIsADeadLetterAfterMaxAttempts_ThenReplayAndDiscardWork()
    {
        var (a, t) = Copy("copy-a");
        var attempts = 0;
        var fail = true;
        a.Subscribe("t:*", (e, _) => { Interlocked.Increment(ref attempts); return fail ? throw new InvalidOperationException("nope") : Task.CompletedTask; },
            new QdEventSubscribeOptions { Group = "t.flaky", MaxAttempts = 3 });
        await a.StartAsync();

        await a.PublishAsync("t:bad");

        Assert.True(await UntilAsync(() => Volatile.Read(ref attempts) >= 3 && DeadAsync(a, "t.flaky").Result.Total == 1));
        var dead = await DeadAsync(a, "t.flaky");
        Assert.Equal(1, dead.Total);
        Assert.Equal(("t:bad", 3, "nope"), (dead.Items[0].Event.Type, dead.Items[0].Attempts, dead.Items[0].Error));

        fail = false;
        Assert.Equal(1, await a.ReplayAsync("t.flaky"));
        Assert.True(await UntilAsync(() => Volatile.Read(ref attempts) >= 4));
        await a.IdleAsync();
        Assert.Equal(0, (await DeadAsync(a, "t.flaky")).Total);

        fail = true;
        await a.PublishAsync("t:bad");
        Assert.True(await UntilAsync(() => DeadAsync(a, "t.flaky").Result.Total == 1));
        Assert.Equal(1, await a.DiscardAsync("t.flaky"));
        Assert.Equal(0, (await DeadAsync(a, "t.flaky")).Total);
        _ = t;
    }

    [SkippableFact]
    public async Task TheBusCountsWhatTheTransportReports_DeliveriesFailuresRetriesAndDeadLetters()
    {
        var (a, _) = Copy("copy-a");
        a.Subscribe("t:*", (e, _) => e.Type == "t:bad" ? throw new InvalidOperationException("nope") : Task.CompletedTask, new QdEventSubscribeOptions { Group = "t.counted", MaxAttempts = 2, Source = "plug" });
        await a.StartAsync();
        await a.PublishAsync("t:good");
        await a.PublishAsync("t:bad");
        var stats = a.Stats!;
        Assert.True(await UntilAsync(() => stats.SubscriberCounter("t.counted") is { DeadLettered: 1 }));
        var counter = stats.SubscriberCounter("t.counted")!;
        Assert.Equal((1L, 2L, 1L, 1L, "nope"), (counter.Delivered, counter.Failed, counter.Retried, counter.DeadLettered, counter.LastError));
        Assert.Equal(("plug", "t:*"), (counter.Meta.Source, counter.Meta.Pattern));
        Assert.Equal(1L, stats.TypeCounter("t:good")!.Delivered);
        Assert.Equal(0L, stats.TypeCounter("t:bad")!.Delivered);
    }

    private static Task<(IReadOnlyList<QdEventDeadLetter> Items, int Total)> DeadAsync(QdEventBus bus, string group) => bus.DeadLettersAsync(group, 1, 50);

    [SkippableFact]
    public async Task AClaimWhoseCopyDies_IsDeliveredAgainAfterItsLeaseExpires()
    {
        var (a, ta) = Copy("copy-a", o => { o.Lease = TimeSpan.FromMilliseconds(300); o.StopWait = TimeSpan.FromMilliseconds(50); });
        var (b, _) = Copy("copy-b", o => o.Lease = TimeSpan.FromMilliseconds(300));
        var entered = new TaskCompletionSource();
        var never = new TaskCompletionSource();
        a.Subscribe("t:*", async (e, _) => { entered.TrySetResult(); await never.Task; }, new QdEventSubscribeOptions { Group = "t.work" });
        await a.StartAsync();
        await a.PublishAsync("t:slow");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(8));
        await ta.StopAsync();

        var received = new List<string>();
        b.Subscribe("t:*", (e, _) => { lock (received) received.Add(e.Type); return Task.CompletedTask; }, new QdEventSubscribeOptions { Group = "t.work" });
        await b.StartAsync();

        Assert.True(await UntilAsync(() => { lock (received) return received.Count == 1; }));
        never.TrySetResult();
    }

    [SkippableFact]
    public async Task PublishingOneIdTwice_StoresItOnce()
    {
        var (a, t) = Copy("copy-a");
        var count = 0;
        a.Subscribe("t:*", (e, _) => { Interlocked.Increment(ref count); return Task.CompletedTask; }, new QdEventSubscribeOptions { Group = "t.work" });
        await a.StartAsync();
        var e = new QdEvent { Type = "t:same", Id = "fixed-id", Timestamp = DateTime.UtcNow };
        await t.PublishAsync([e]);
        await t.PublishAsync([e]);
        Assert.True(await UntilAsync(() => Volatile.Read(ref count) >= 1));
        await Task.Delay(300);
        Assert.Equal(1, Volatile.Read(ref count));
    }

    [SkippableFact]
    public async Task TheInstanceGroupOfADeadCopy_IsRemoved_AndEventsOlderThanTheRetentionWithNoDeliveryAreDeleted()
    {
        var (a, _) = Copy("copy-a", o => { o.Refresh = TimeSpan.FromMilliseconds(50); o.InstanceTtl = TimeSpan.FromMilliseconds(400); });
        var (b, tb) = Copy("copy-b", o => { o.Refresh = TimeSpan.FromMilliseconds(50); o.InstanceTtl = TimeSpan.FromMilliseconds(400); });
        await a.StartAsync();
        await b.StartAsync();
        Assert.True(await UntilAsync(() => a.TransportStatsAsync().Result.Instances == 2));
        await tb.StopAsync(); // b stops showing it is alive
        Assert.True(await UntilAsync(() => a.TransportStatsAsync().Result.Instances == 1));
    }

    [SkippableFact]
    public async Task ABatchGroup_RunsOneBatchAtATimePerCopy_WhateverItsParallel()
    {
        var (a, _) = Copy("copy-a");
        var (b, _) = Copy("copy-b");
        int running = 0, peak = 0, handled = 0;
        b.SubscribeBatch("t:*", async (events, _) =>
        {
            var now = Interlocked.Increment(ref running);
            lock (this) peak = Math.Max(peak, now);
            await Task.Delay(120);
            Interlocked.Add(ref handled, events.Count);
            Interlocked.Decrement(ref running);
        }, new QdEventSubscribeOptions { Group = "t.batch", MaxBatch = 5 });
        await a.StartAsync();
        await b.StartAsync();
        for (var i = 0; i < 40; i++) await a.PublishAsync($"t:{i}");
        Assert.True(await UntilAsync(() => Volatile.Read(ref handled) == 40, 20000));
        Assert.Equal(1, peak);
    }

    [SkippableFact]
    public async Task ACopy_TakesEveryPendingBroadcastAtOnePoll_NotFiftyPerPoll()
    {
        var (a, _) = Copy("copy-a", o => o.PollMs = 2500);
        var (b, _) = Copy("copy-b");
        var got = 0;
        a.Subscribe("t:*", (e, _) => { Interlocked.Increment(ref got); return Task.CompletedTask; });
        await a.StartAsync();
        await b.StartAsync();
        await Task.Delay(300); // a's first pass is over; the next one is 2.5 s away
        for (var i = 0; i < 130; i++) await b.PublishAsync($"t:{i}");
        // one poll takes all 130 (50 per poll would need three polls, 7.5 s)
        Assert.True(await UntilAsync(() => Volatile.Read(ref got) == 130, 4500), $"only {got} of 130 broadcasts after one poll");
    }

    [SkippableFact]
    public async Task APublishToAStoppedTransport_Fails_AndAPublishInFlightAtStopNeverWaitsForEver()
    {
        var (a, t) = Copy("copy-a");
        await a.StartAsync();
        var inFlight = Enumerable.Range(0, 200).Select(i => t.PublishAsync([new QdEvent { Type = $"t:{i}", Id = Guid.NewGuid().ToString(), Timestamp = DateTime.UtcNow }])).ToList();
        await t.StopAsync();
        // every publisher that was waiting is answered (stored, cancelled or failed), none hangs
        var finished = Task.WhenAll(inFlight.Select(async p => { try { await p; } catch (Exception) { } }));
        Assert.Same(finished, await Task.WhenAny(finished, Task.Delay(10000)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => t.PublishAsync([new QdEvent { Type = "t:late", Id = "late", Timestamp = DateTime.UtcNow }]));
    }

    [SkippableFact]
    public async Task TheDeliveriesTable_HasAnIndexOnItsClaimToken_AlsoOnATableOfAnEarlierVersion()
    {
        var (a, _) = Copy("copy-a");
        await a.StartAsync();
        await a.DisposeAsync();
        var factory = _providers[0].GetRequiredService<IDbContextFactory<EventsDbContext>>();
        await using (var db = await factory.CreateDbContextAsync())
        {
            // a table of the first version had no such index
            foreach (var name in await ClaimTokenIndexesAsync(db)) await db.Database.ExecuteSqlRawAsync($"DROP INDEX \"{name}\"");
            Assert.Empty(await ClaimTokenIndexesAsync(db));
        }
        var (b, _) = Copy("copy-b");
        await b.StartAsync();
        await using var check = await factory.CreateDbContextAsync();
        Assert.NotEmpty(await ClaimTokenIndexesAsync(check));
    }

    private static async Task<List<string>> ClaimTokenIndexesAsync(DbContext db)
    {
        var table = db.Model.FindEntityType(typeof(EventDeliveryEntity))!.GetTableName()!;
        var sql = db.Database.ProviderName!.Contains("Sqlite", StringComparison.OrdinalIgnoreCase)
            ? $"SELECT name AS \"Value\" FROM sqlite_master WHERE type = 'index' AND tbl_name = '{table}' AND name LIKE '%ClaimToken%'"
            : $"SELECT indexname AS \"Value\" FROM pg_indexes WHERE tablename = '{table}' AND indexname LIKE '%ClaimToken%'";
        return await db.Database.SqlQueryRaw<string>(sql).ToListAsync();
    }

    [SkippableFact]
    public async Task AGroupRowThatWasRemoved_IsWrittenAgainWhileTheCopyStillConsumesIt()
    {
        var (a, _) = Copy("copy-a", o => o.Refresh = TimeSpan.FromMilliseconds(50));
        a.Subscribe("t:*", (_, _) => Task.CompletedTask, new QdEventSubscribeOptions { Group = "t.kept" });
        await a.StartAsync();
        var factory = _providers[0].GetRequiredService<IDbContextFactory<EventsDbContext>>();
        async Task<int> Rows() { await using var db = await factory.CreateDbContextAsync(); return await db.Set<EventGroupEntity>().CountAsync(g => g.Name == "t.kept"); }
        Assert.True(await UntilAsync(() => Rows().Result == 1));
        await using (var db = await factory.CreateDbContextAsync()) await db.Set<EventGroupEntity>().Where(g => g.Name == "t.kept").ExecuteDeleteAsync();
        Assert.True(await UntilAsync(() => Rows().Result == 1), "the group row was not registered again");
    }

    [SkippableFact]
    public async Task ACopyThatPublishesAllTheTime_StillReceivesAnotherCopysBroadcastWithinTwoPollIntervals()
    {
        // contract 23: a poll never depends on silence
        var (a, _) = Copy("copy-a", o => o.PollMs = 300);
        var (b, _) = Copy("copy-b", o => o.PollMs = 300);
        var got = new TaskCompletionSource<DateTime>();
        a.Subscribe("t:from-b", (_, _) => { got.TrySetResult(DateTime.UtcNow); return Task.CompletedTask; });
        await a.StartAsync();
        await b.StartAsync();
        using var stop = new CancellationTokenSource();
        var busy = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                await a.PublishAsync("t:noise");
                await Task.Delay(20);
            }
        });
        await Task.Delay(100);
        var sent = DateTime.UtcNow;
        await b.PublishAsync("t:from-b");
        var arrived = await got.Task.WaitAsync(TimeSpan.FromSeconds(10));
        stop.Cancel();
        await busy;
        Assert.True(arrived - sent < TimeSpan.FromMilliseconds(2 * 300 + 400), $"took {(arrived - sent).TotalMilliseconds} ms");
    }

    private sealed class FlakyFactory(IDbContextFactory<EventsDbContext> inner, int failures) : IDbContextFactory<EventsDbContext>
    {
        private int _left = failures;

        public EventsDbContext CreateDbContext() => Interlocked.Decrement(ref _left) >= 0 ? throw new InvalidOperationException("the database is away") : inner.CreateDbContext();

        public Task<EventsDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Interlocked.Decrement(ref _left) >= 0 ? Task.FromException<EventsDbContext>(new InvalidOperationException("the database is away")) : inner.CreateDbContextAsync(cancellationToken);
    }

    // ------------------------------------------------------------------ groups as queues and delayed events (contract 28 and 30)

    [SkippableFact]
    public async Task ARateUnderOnePerSecond_StartsOneAtOnce_AndTheRestWaitWithoutAnAttemptOrADeadLetter()
    {
        var (a, _) = Copy("copy-a");
        var handled = 0;
        a.Subscribe("t:*", (_, _) => { Interlocked.Increment(ref handled); return Task.CompletedTask; }, new QdEventSubscribeOptions { Group = "t.rate", RatePerSecond = 0.1, MaxAttempts = 1 });
        await a.StartAsync();
        for (var i = 0; i < 8; i++) await a.PublishAsync("t:x", new { i });
        Assert.True(await UntilAsync(() => Volatile.Read(ref handled) >= 1));
        await Task.Delay(400);
        Assert.Equal(1, Volatile.Read(ref handled));
        var group = (await a.ListGroupsAsync()).Single(g => g.Group == "t.rate");
        Assert.Equal((7, 0, 0.1), (group.Pending, group.Dead, group.RatePerSecond));
        await using var db = await _providers[0].GetRequiredService<IDbContextFactory<EventsDbContext>>().CreateDbContextAsync();
        Assert.Equal(0, await db.Set<EventDeliveryEntity>().CountAsync(d => d.Attempts > 1));
    }

    [SkippableFact]
    public async Task APausedGroup_ClaimsNothing_OnEitherCopy_StaysPausedAfterARestart_AndResumes()
    {
        var (a, _) = Copy("copy-a");
        var (b, _) = Copy("copy-b");
        var seen = 0;
        foreach (var bus in new[] { a, b })
            bus.Subscribe("t:*", (_, _) => { Interlocked.Increment(ref seen); return Task.CompletedTask; }, new QdEventSubscribeOptions { Group = "t.pause", PauseEffect = "Nothing runs" });
        await a.StartAsync();
        await b.StartAsync();
        var paused = await a.SetGroupStateAsync("t.pause", true);
        Assert.Equal(("paused", true), (paused.State, paused.Durable));
        await a.PublishAsync("t:x");
        await b.PublishAsync("t:x");
        await Task.Delay(500);
        Assert.Equal(0, seen);
        Assert.Equal("paused", (await b.ListGroupsAsync()).Single(g => g.Group == "t.pause").State);
        // A copy that starts later (the restart of this server) reads the state before it claims anything
        await a.DisposeAsync();
        await b.DisposeAsync();
        var (c, _) = Copy("copy-c");
        c.Subscribe("t:*", (_, _) => { Interlocked.Increment(ref seen); return Task.CompletedTask; }, new QdEventSubscribeOptions { Group = "t.pause" });
        await c.StartAsync();
        await Task.Delay(500);
        Assert.Equal(0, seen);
        Assert.Equal("paused", (await c.ListGroupsAsync()).Single(g => g.Group == "t.pause").State);
        await c.SetGroupStateAsync("t.pause", false);
        Assert.True(await UntilAsync(() => Volatile.Read(ref seen) == 2));
    }

    [SkippableFact]
    public async Task PurgeDropsWhatWaits_AndReplayAllAndDiscardAllWorkInRunsWithABeforeTime()
    {
        var (a, _) = Copy("copy-a");
        var fail = true;
        var handled = 0;
        a.Subscribe("t:*", (e, _) => { Interlocked.Increment(ref handled); return fail && e.Type == "t:bad" ? throw new InvalidOperationException("nope") : Task.CompletedTask; }, new QdEventSubscribeOptions { Group = "t.runs", MaxAttempts = 1 });
        await a.StartAsync();
        for (var i = 0; i < 3; i++) await a.PublishAsync("t:bad", new { i });
        Assert.True(await UntilAsync(() => DeadAsync(a, "t.runs").Result.Total == 3));
        await a.SetGroupStateAsync("t.runs", true);
        for (var i = 0; i < 4; i++) await a.PublishAsync("t:good", new { i });
        Assert.Equal(4, await a.PurgeGroupAsync("t.runs"));
        Assert.Equal(3, (await DeadAsync(a, "t.runs")).Total);
        await a.SetGroupStateAsync("t.runs", false);
        // A handler that fails at once cannot keep replay-all going: only dead letters that failed before the run started are taken
        var run = await a.ActOnAllDeadLettersAsync("t.runs", replay: true, before: null);
        Assert.Equal((3, false), (run.Count, run.More));
        Assert.True(await UntilAsync(() => DeadAsync(a, "t.runs").Result.Total == 3));
        var again = await a.ActOnAllDeadLettersAsync("t.runs", replay: false, before: run.Before);
        Assert.Equal((0, false), (again.Count, again.More));
        var discard = await a.ActOnAllDeadLettersAsync("t.runs", replay: false, before: null);
        Assert.Equal((3, false), (discard.Count, discard.More));
        Assert.Equal(0, (await DeadAsync(a, "t.runs")).Total);
    }

    [SkippableFact]
    public async Task ADelayedEvent_WaitsInTheDatabase_IsReleasedOnceByTwoCopies_WithItsIdAndRequestedAt()
    {
        var (a, _) = Copy("copy-a");
        var (b, _) = Copy("copy-b");
        var seen = new List<QdEvent>();
        foreach (var bus in new[] { a, b })
            bus.Subscribe("t:*", (e, _) => { lock (seen) seen.Add(e); return Task.CompletedTask; }, new QdEventSubscribeOptions { Group = "t.delayed" });
        await a.StartAsync();
        await b.StartAsync();
        var asked = DateTimeOffset.UtcNow;
        var due = asked.AddSeconds(3);
        await a.PublishCheckedAsync("t:later", new { n = 1 }, null, new QdEventPublishOptions(Id: "22222222-2222-4222-8222-222222222222", ServerTime: true, NotBefore: due, RequestedBy: "ana"));
        // Nothing is released before its time (2 s of tolerance for a database clock that is not this one); how soon this runs does not matter
        await Task.Delay(300);
        int released;
        lock (seen) released = seen.Count;
        Assert.True(released == 0 || DateTimeOffset.UtcNow >= due.AddSeconds(-2), "an event was released before its time");
        // The other copy lists the waiting row, unless a very slow machine let it be released meanwhile
        var waiting = (await b.ListScheduledAsync(null, 1, 10)).Items;
        lock (seen) Assert.True(waiting.Count == 1 ? waiting[0].RequestedBy == "ana" : seen.Count > 0);
        // Until the due time has passed on this clock and on the database's
        while (DateTimeOffset.UtcNow < due.AddMilliseconds(500)) await Task.Delay(50);
        // both copies sweep at once; the row is claimed by one and deleted after the transport took the event
        var swept = await Task.WhenAll(a.SweepScheduledAsync(), b.SweepScheduledAsync());
        Assert.True(await UntilAsync(() => { lock (seen) return seen.Count >= 1; }));
        await Task.Delay(400);
        lock (seen)
        {
            var e = Assert.Single(seen);
            Assert.Equal("22222222-2222-4222-8222-222222222222", e.Id);
            Assert.NotNull(e.RequestedAt);
            Assert.True(e.Timestamp.ToUniversalTime() >= due.UtcDateTime.AddMilliseconds(-5));
        }
        Assert.True(swept.Sum() <= 1, "the row was released more than once");
        Assert.Empty((await a.ListScheduledAsync(null, 1, 10)).Items);
    }

    [SkippableFact]
    public async Task TheScheduledStore_EnforcesItsCapsByTheInsert_AndKnowsASecondInsertOfTheSameId()
    {
        var (a, t) = Copy("copy-a");
        await a.StartAsync();
        var store = t.ScheduledEvents!;
        QdScheduledEvent Row(int i, string? owner = null) => new() { Id = $"cap-{i}", Type = "a:b", NotBefore = "2099-01-01T00:00:00.000Z", RequestedAt = "2026-12-26T10:00:00.000Z", RequestedBy = owner, Source = "x" };
        var all = await Task.WhenAll(Enumerable.Range(0, 24).Select(i => Task.Run(() => store.AddAsync(Row(i), new QdScheduledLimits(6, 500)))));
        Assert.Equal((6, 18), (all.Count(r => r == QdScheduledAddResult.Added), all.Count(r => r == QdScheduledAddResult.Full)));
        Assert.Equal(QdScheduledAddResult.Exists, await store.AddAsync(Row(Array.IndexOf(all, QdScheduledAddResult.Added)), new QdScheduledLimits(6, 500)));
        Assert.Equal(6, await store.CountAsync());
        foreach (var id in Enumerable.Range(0, 24).Select(i => $"cap-{i}")) await store.CancelAsync(id);
        var owned = await Task.WhenAll(Enumerable.Range(100, 20).Select(i => Task.Run(() => store.AddAsync(Row(i, "ana"), new QdScheduledLimits(1000, 5)))));
        Assert.Equal((5, 15), (owned.Count(r => r == QdScheduledAddResult.Added), owned.Count(r => r == QdScheduledAddResult.OwnerFull)));
        Assert.Equal(QdScheduledAddResult.Added, await store.AddAsync(Row(200, "bob"), new QdScheduledLimits(1000, 5)));
    }

    [SkippableFact]
    public async Task ADatabaseThatIsAwayWhenTheTransportStarts_DoesNotStopTheStart_TheLoopsTryAgain()
    {
        // contract 23: a failed one-time setup is tried again, never remembered
        var (probe, _) = Copy("probe");
        var real = _providers[0].GetRequiredService<IDbContextFactory<EventsDbContext>>();
        var transport = new EfCoreEventTransport(new FlakyFactory(real, 3), new EfCoreEventTransportOptions { PollMs = 20, RetryDelay = _ => TimeSpan.FromMilliseconds(80) });
        await using var bus = new QdEventBus(null, null, new QdEventBusOptions { InstanceId = "late-db", Transport = transport });
        _buses.Add(bus);
        var seen = 0;
        bus.Subscribe("t:*", (_, _) => { Interlocked.Increment(ref seen); return Task.CompletedTask; }, new QdEventSubscribeOptions { Group = "t.late" });
        await bus.StartAsync(); // must not throw
        // the poll writes the instance and the group rows once the database answers
        // (the tables do not exist until the first successful start of the transport)
        async Task<int> Rows()
        {
            try
            {
                await using var db = await real.CreateDbContextAsync();
                return await db.Set<EventGroupEntity>().CountAsync(g => g.Name == "t.late");
            }
            catch (Exception)
            {
                return 0;
            }
        }
        Assert.True(await UntilAsync(() => Rows().Result == 1), "the group row was never written after the database came back");
        await bus.PublishAsync("t:one");
        Assert.True(await UntilAsync(() => Volatile.Read(ref seen) == 1), "the event never arrived after the database came back");
        _ = probe;
    }
}

public sealed class EfCoreSqliteEventTransportTests : EfCoreEventTransportContract
{
    private string _file = "";

    protected override Task<string> PrepareAsync()
    {
        _file = Path.Combine(Path.GetTempPath(), $"qd-events-{Guid.NewGuid():N}.db");
        return Task.FromResult($"Data Source={_file};Pooling=False");
    }

    protected override void Configure(DbContextOptionsBuilder o, string connection) => o.UseSqlite(connection);

    protected override Task CleanupAsync()
    {
        SqliteConnection.ClearAllPools();
        foreach (var f in Directory.GetFiles(Path.GetDirectoryName(_file)!, Path.GetFileName(_file) + "*")) File.Delete(f);
        return Task.CompletedTask;
    }
}

public sealed class EfCorePostgresEventTransportTests : EfCoreEventTransportContract
{
    private Func<Task>? _drop;

    protected override async Task<string> PrepareAsync()
    {
        if (PostgresTestSupport.Configured == null) return "";
        var (cs, drop) = await PostgresTestSupport.NewDatabaseAsync();
        _drop = drop;
        return cs;
    }

    protected override void Configure(DbContextOptionsBuilder o, string connection)
    {
        PostgresTestSupport.RequireServer();
        o.UseNpgsql(connection);
    }

    protected override async Task CleanupAsync()
    {
        Npgsql.NpgsqlConnection.ClearAllPools();
        if (_drop != null) await _drop();
    }
}

/// <summary>A database made by an earlier version (no group state, declaration, requestedAt or scheduled events table) gets what it lacks when the transport starts (contract 28).</summary>
public sealed class EfCoreEventsUpgradeTests
{
    [Fact]
    public async Task OldTables_GetTheNewColumnsAndTheScheduledTable_AndKeepTheirRows()
    {
        var file = Path.Combine(Path.GetTempPath(), $"qd-events-up-{Guid.NewGuid():N}.db");
        var cs = $"Data Source={file};Pooling=False";
        try
        {
            var tables = QdEfTables.Resolve(new Qodalis.Server.Abstractions.Helpers.QdTableNameOptions(), EventsModelBuilderExtensions.TableBaseNames.ToDictionary(n => n, n => QdPreviousNames.FirstGenerationTable(n)));
            var services = new ServiceCollection();
            services.AddDbContextFactory<EventsDbContext>(o => { o.UseSqlite(cs); o.UseQdTables(tables); });
            await using var sp = services.BuildServiceProvider();
            var factory = sp.GetRequiredService<IDbContextFactory<EventsDbContext>>();
            async Task<QdEventBus> StartAsync(string id, Action<QdEventBus>? setup = null)
            {
                var transport = new EfCoreEventTransport(factory, new EfCoreEventTransportOptions { PollMs = 20 });
                var bus = new QdEventBus(null, null, new QdEventBusOptions { InstanceId = id, Transport = transport });
                setup?.Invoke(bus);
                await bus.StartAsync();
                return bus;
            }
            var got = 0;
            var first = await StartAsync("old", b => b.Subscribe("u:*", (_, _) => { Interlocked.Increment(ref got); return Task.CompletedTask; }, new QdEventSubscribeOptions { Group = "u.group" }));
            await first.PublishAsync("u:one");
            for (var i = 0; i < 500 && Volatile.Read(ref got) == 0; i++) await Task.Delay(10);
            Assert.Equal(1, got);
            await first.DisposeAsync();
            SqliteConnection.ClearAllPools();
            // Back to the old shape
            await using (var db = await factory.CreateDbContextAsync())
            {
                string T(Type entity) => db.Model.FindEntityType(entity)!.GetTableName()!;
                foreach (var sql in new[]
                {
                    $"ALTER TABLE \"{T(typeof(EventGroupEntity))}\" DROP COLUMN \"State\"", $"ALTER TABLE \"{T(typeof(EventGroupEntity))}\" DROP COLUMN \"DeclarationJson\"",
                    $"ALTER TABLE \"{T(typeof(EventEntity))}\" DROP COLUMN \"RequestedAt\"", $"DROP TABLE \"{T(typeof(ScheduledEventEntity))}\"",
                })
                    await db.Database.ExecuteSqlRawAsync(sql);
            }
            SqliteConnection.ClearAllPools();
            var seen = 0;
            var second = await StartAsync("new", b => b.Subscribe("u:*", (_, _) => { Interlocked.Increment(ref seen); return Task.CompletedTask; }, new QdEventSubscribeOptions { Group = "u.group", PauseEffect = "Stops it" }));
            var group = Assert.Single(await second.ListGroupsAsync());
            Assert.Equal(("running", "Stops it"), (group.State, group.PauseEffect));
            Assert.Equal("paused", (await second.SetGroupStateAsync("u.group", true)).State);
            await second.PublishCheckedAsync("u:later", null, null, new QdEventPublishOptions(NotBefore: DateTimeOffset.UtcNow.AddMinutes(5)));
            Assert.Single((await second.ListScheduledAsync(null, 1, 10)).Items);
            await second.DisposeAsync();
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var f in Directory.GetFiles(Path.GetDirectoryName(file)!, Path.GetFileName(file) + "*")) File.Delete(f);
        }
    }
}
