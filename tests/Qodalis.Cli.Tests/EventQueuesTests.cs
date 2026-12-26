using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Abstractions.Audit;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Events;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Security;
using Qodalis.Cli.Services;
using Qodalis.Cli.Tests.Helpers;

namespace Qodalis.Cli.Tests;

/// <summary>Groups are the queues (contract 28 and 30) on the memory transport: rate, pause, purge, the declarations, delayed events and their caps, and the routes.</summary>
public sealed class EventQueuesTests
{
    private const string E = "/api/v1/qcli/events";

    private static (CliEventBus Bus, MemoryEventTransport Transport, FakeTimeProvider Time) Make(Action<MemoryEventTransportOptions>? tune = null, Func<ICliEventCatalog?>? catalog = null, ICliEventTransport? wrap = null)
    {
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T10:00:00Z"));
        var options = new MemoryEventTransportOptions { Time = time };
        tune?.Invoke(options);
        var transport = new MemoryEventTransport(options);
        var bus = new CliEventBus(null, time, new CliEventBusOptions { Transport = wrap ?? transport, Catalog = catalog });
        return (bus, transport, time);
    }

    private static async Task<bool> UntilAsync(Func<bool> condition, int ms = 5000)
    {
        for (var i = 0; i < ms / 10 && !condition(); i++) await Task.Delay(10);
        return condition();
    }

    /// <summary>
    /// Moves the fake clock by <paramref name="step"/> until <paramref name="done"/>: the sweep timer skips a tick while the sweep of an earlier tick is still running, so one
    /// jump past the due time can miss on a slow machine; the next tick then finds the row. The deadline only bounds work that must finish.
    /// </summary>
    private static async Task<bool> AdvanceUntilAsync(FakeTimeProvider time, TimeSpan step, Func<bool> done, int ms = 30_000)
    {
        for (var i = 0; i < ms / 10; i++)
        {
            time.Advance(step);
            if (done()) return true;
            await Task.Delay(10);
        }
        return done();
    }

    // ------------------------------------------------------------------ rate, pause, purge

    [Fact]
    public async Task ARateLimitedGroup_StartsTwoNowAndTwoPerSecondAfter_AndNeverDeadLettersWhatWaited()
    {
        var (bus, _, time) = Make();
        var handled = 0;
        bus.Subscribe("r:*", (_, _) => { Interlocked.Increment(ref handled); return Task.CompletedTask; }, new CliEventSubscribeOptions { Group = "test.rate", RatePerSecond = 2, MaxAttempts = 1 });
        await bus.StartAsync();
        for (var i = 0; i < 5; i++) await bus.PublishAsync("r:x");
        Assert.Equal(2, handled);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await UntilAsync(() => Volatile.Read(ref handled) == 4), $"handled {handled}");
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await UntilAsync(() => Volatile.Read(ref handled) == 5), $"handled {handled}");
        Assert.Equal(0, (await bus.DeadLettersAsync("test.rate", 1, 10)).Total);
        var group = Assert.Single(await bus.ListGroupsAsync());
        Assert.Equal(2, group.RatePerSecond);
    }

    [Fact]
    public async Task ARateUnderOnePerSecond_StartsOneNow_AndTheRestWaitWithoutAnAttempt()
    {
        var (bus, _, time) = Make();
        var handled = 0;
        bus.Subscribe("r:*", (_, _) => { Interlocked.Increment(ref handled); return Task.CompletedTask; }, new CliEventSubscribeOptions { Group = "test.slow", RatePerSecond = 0.1, MaxAttempts = 1 });
        await bus.StartAsync();
        for (var i = 0; i < 50; i++) await bus.PublishAsync("r:x");
        Assert.Equal(1, handled);
        Assert.Equal(49, (await bus.ListGroupsAsync()).Single().Pending);
        time.Advance(TimeSpan.FromSeconds(10));
        Assert.True(await UntilAsync(() => Volatile.Read(ref handled) == 2));
        Assert.Equal(0, (await bus.ListGroupsAsync()).Single().Dead);
    }

    [Fact]
    public async Task APausedGroup_StartsNothing_ShowsItsState_AndResumesWithWhatWaited()
    {
        var (bus, _, _) = Make();
        var handled = 0;
        bus.Subscribe("p:*", (_, _) => { Interlocked.Increment(ref handled); return Task.CompletedTask; }, new CliEventSubscribeOptions { Group = "test.pause", PauseEffect = "Nothing runs" });
        await bus.StartAsync();
        var paused = await bus.SetGroupStateAsync("test.pause", true);
        Assert.Equal(("paused", "running", false), paused);
        for (var i = 0; i < 3; i++) await bus.PublishAsync("p:x");
        Assert.Equal(0, handled);
        var info = (await bus.ListGroupsAsync()).Single();
        Assert.Equal(("paused", 3, "Nothing runs", false), (info.State, info.Pending, info.PauseEffect, info.Durable));
        await bus.SetGroupStateAsync("test.pause", false);
        Assert.True(await UntilAsync(() => Volatile.Read(ref handled) == 3));
    }

    [Fact]
    public async Task APausedGroupThatIsFull_RefusesPublishes_InsteadOfDeadLetteringWhatNobodyTried()
    {
        var (bus, transport, _) = Make(o => o = o);
        var small = new MemoryEventTransport(new MemoryEventTransportOptions { MaxPending = 3 });
        var tight = new CliEventBus(null, null, new CliEventBusOptions { Transport = small });
        tight.Subscribe("p:*", (_, _) => Task.CompletedTask, new CliEventSubscribeOptions { Group = "test.full", MaxAttempts = 1 });
        await tight.StartAsync();
        await tight.SetGroupStateAsync("test.full", true);
        for (var i = 0; i < 3; i++) await tight.PublishAsync("p:x");
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => small.PublishAsync([new CliEvent { Type = "p:x" }]));
        Assert.Contains("test.full", refused.Message);
        Assert.Equal(0, (await tight.ListGroupsAsync()).Single().Dead);
        Assert.Equal(3, (await tight.ListGroupsAsync()).Single().Pending);
        _ = (bus, transport);
    }

    [Fact]
    public async Task Purge_DropsWhatWaits_NeverWhatRunsOrTheDeadLetters()
    {
        var (bus, _, _) = Make();
        var gate = new TaskCompletionSource();
        var calls = 0;
        bus.Subscribe("q:*", async (e, _) =>
        {
            if (Interlocked.Increment(ref calls) == 1) await gate.Task;
            if (e.Data.ContainsKey("fail")) throw new InvalidOperationException("no");
        }, new CliEventSubscribeOptions { Group = "test.purge", Parallel = 1, MaxAttempts = 1 });
        bus.Subscribe("q:*", (_, _) => Task.CompletedTask, new CliEventSubscribeOptions { Group = "test.other" });
        await bus.StartAsync();
        for (var i = 0; i < 4; i++) await bus.PublishAsync("q:x", new { n = i });
        Assert.Equal(1, (await bus.ListGroupsAsync()).Single(g => g.Group == "test.purge").InFlight);
        Assert.Equal(3, await bus.PurgeGroupAsync("test.purge"));
        gate.SetResult();
        await bus.IdleAsync();
        Assert.Equal(1, calls);
        Assert.Equal(0, (await bus.ListGroupsAsync()).Single(g => g.Group == "test.other").Pending);
    }

    [Fact]
    public async Task TheActionsRefuseWhatIsNotAQueue_AndAskASystemGroupToConfirm()
    {
        var (bus, _, _) = Make();
        bus.Subscribe("u:*", (_, _) => Task.CompletedTask, new CliEventSubscribeOptions { Group = "flows.triggers", Source = "flows", System = true, Purge = true });
        bus.Subscribe("u:*", (_, _) => Task.CompletedTask, new CliEventSubscribeOptions { Group = "identity.links", Source = "identity", System = true, Purge = false });
        bus.Subscribe("u:*", (_, _) => Task.CompletedTask, new CliEventSubscribeOptions { Group = "test.plain" });
        await bus.StartAsync();
        Assert.Equal(404, (await Assert.ThrowsAsync<CliEventGroupException>(() => bus.SetGroupStateAsync("nope.group", true))).Status);
        Assert.Equal(404, (await Assert.ThrowsAsync<CliEventGroupException>(() => bus.SetGroupStateAsync("instance.abc", true))).Status);
        Assert.DoesNotContain(await bus.ListGroupsAsync(), g => g.Group.StartsWith("instance."));
        Assert.Equal("confirm_required", (await Assert.ThrowsAsync<CliEventGroupException>(() => bus.SetGroupStateAsync("flows.triggers", true))).Code);
        Assert.Equal("confirm_required", (await Assert.ThrowsAsync<CliEventGroupException>(() => bus.SetGroupStateAsync("flows.triggers", true, "other"))).Code);
        Assert.Equal("paused", (await bus.SetGroupStateAsync("flows.triggers", true, "flows.triggers")).State);
        Assert.Equal("not_purgeable", (await Assert.ThrowsAsync<CliEventGroupException>(() => bus.PurgeGroupAsync("identity.links", "identity.links"))).Code);
        Assert.Equal("paused", (await bus.SetGroupStateAsync("test.plain", true)).State);
    }

    [Fact]
    public void ASubscriptionWithARateOutsideTheRange_IsRefused_AndTheDeclarationTravelsWithTheGroup()
    {
        var (bus, _, _) = Make();
        bus.StartAsync().GetAwaiter().GetResult();
        Assert.Throws<ArgumentOutOfRangeException>(() => bus.Subscribe("a:*", (_, _) => Task.CompletedTask, new CliEventSubscribeOptions { Group = "test.a", RatePerSecond = 0.05 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => bus.Subscribe("a:*", (_, _) => Task.CompletedTask, new CliEventSubscribeOptions { Group = "test.b", RatePerSecond = 1001 }));
        bus.Subscribe("a:*", (_, _) => Task.CompletedTask, new CliEventSubscribeOptions { Group = "test.c", RatePerSecond = 1000, Title = "C", PauseEffect = "  stops C  " });
        var info = bus.ListGroupsAsync().GetAwaiter().GetResult().Single();
        Assert.Equal(("C", "stops C", 1000.0), (info.Title, info.PauseEffect, info.RatePerSecond));
    }

    // ------------------------------------------------------------------ delayed events

    private static CliEventPublishOptions Later(DateTimeOffset at, string? by = null, string? id = null) => new(Id: id, Source: "manual", ServerTime: true, NotBefore: at, RequestedBy: by);

    [Fact]
    public async Task ADelayedEvent_IsNotOnTheTransportBeforeItsTime_AndIsReleasedOnceWithItsIdAndTheTimeItWasAskedFor()
    {
        var (bus, _, time) = Make();
        var broadcast = new List<CliEvent>();
        var grouped = new List<CliEvent>();
        bus.Subscribe("d:*", (e, _) => { lock (broadcast) broadcast.Add(e); return Task.CompletedTask; });
        bus.Subscribe("d:*", (e, _) => { lock (grouped) grouped.Add(e); return Task.CompletedTask; }, new CliEventSubscribeOptions { Group = "test.delay" });
        await bus.StartAsync();
        var asked = time.GetUtcNow();
        await bus.PublishCheckedAsync("d:x", new { n = 1 }, null, Later(asked.AddSeconds(30), id: "11111111-1111-4111-8111-111111111111"));
        Assert.Empty(broadcast);
        Assert.Empty(grouped);
        Assert.Single((await bus.ListScheduledAsync(null, 1, 10)).Items);
        Assert.Equal(0, await bus.SweepScheduledAsync());
        // The sweep's own timer (every five seconds) releases it; a second sweep finds nothing
        Assert.True(await AdvanceUntilAsync(time, TimeSpan.FromSeconds(31), () => { lock (broadcast) return broadcast.Count == 1; }));
        Assert.Equal(0, await bus.SweepScheduledAsync());
        await bus.IdleAsync();
        var e = Assert.Single(broadcast);
        Assert.Single(grouped);
        Assert.Equal("11111111-1111-4111-8111-111111111111", e.Id);
        Assert.Equal(CliScheduledEvents.Iso(asked), e.RequestedAt);
        // The time it was released, not the time it was asked for or due
        Assert.True(e.Timestamp >= asked.AddSeconds(30).UtcDateTime && e.Timestamp <= time.GetUtcNow().UtcDateTime, CliEventWire.FormatTime(e.Timestamp));
        Assert.Empty((await bus.ListScheduledAsync(null, 1, 10)).Items);
        // the sweep's own timer releases it as well, every five seconds
        await bus.PublishCheckedAsync("d:y", null, null, Later(time.GetUtcNow().AddSeconds(2)));
        Assert.True(await AdvanceUntilAsync(time, TimeSpan.FromSeconds(5), () => { lock (broadcast) return broadcast.Count == 2; }));
    }

    [Fact]
    public async Task ARowIsDeletedBeforeAnyLocalHandlerRuns_AndAHundredsDueTogetherAreAllOutInOneSweep()
    {
        var (bus, _, time) = Make();
        var rowsLeftWhenHandled = new List<bool>();
        bus.Subscribe("m:*", (e, _) => { lock (rowsLeftWhenHandled) rowsLeftWhenHandled.Add(bus.FindScheduledAsync(e.Id).GetAwaiter().GetResult() != null); return Task.CompletedTask; });
        await bus.StartAsync();
        for (var i = 0; i < 250; i++) await bus.PublishCheckedAsync("m:x", new { i }, null, Later(time.GetUtcNow().AddSeconds(5)));
        time.Advance(TimeSpan.FromSeconds(6));
        Assert.True(await UntilAsync(() => { lock (rowsLeftWhenHandled) return rowsLeftWhenHandled.Count == 250; }));
        Assert.DoesNotContain(true, rowsLeftWhenHandled);
        Assert.Equal(0, (await bus.ListScheduledAsync(null, 1, 10)).Total);
    }

    [Fact]
    public async Task APublishThatFailsAtRelease_LeavesTheRow_AndTheNextSweepReleasesItOnce()
    {
        var inner = new MemoryEventTransport();
        var flaky = new FlakyTransport(inner);
        var (bus, _, time) = Make(wrap: flaky);
        var seen = 0;
        bus.Subscribe("f:*", (_, _) => { Interlocked.Increment(ref seen); return Task.CompletedTask; });
        await bus.StartAsync();
        await bus.PublishCheckedAsync("f:x", null, null, Later(time.GetUtcNow().AddSeconds(1)));
        flaky.Fail = true;
        time.Advance(TimeSpan.FromSeconds(2));
        await UntilAsync(() => false, 200);
        Assert.Equal(0, seen);
        Assert.Single((await bus.ListScheduledAsync(null, 1, 10)).Items);
        flaky.Fail = false;
        time.Advance(TimeSpan.FromSeconds(6));
        Assert.True(await UntilAsync(() => Volatile.Read(ref seen) == 1));
        await UntilAsync(() => false, 200);
        Assert.Equal(1, seen);
    }

    [Fact]
    public async Task TheAudienceOfAReleasedEvent_IsTheCatalogsAtRelease_ForADeclaredType()
    {
        var catalog = new CliEventCatalog();
        var (bus, _, time) = Make(catalog: () => catalog);
        CliEvent? seen = null;
        bus.Subscribe("late:*", (e, _) => { seen = e; return Task.CompletedTask; });
        await bus.StartAsync();
        // asked while the type is not declared (internal), released after a plugin declared it for the holders of x:read
        await bus.PublishCheckedAsync("late:thing", null, null, Later(time.GetUtcNow().AddSeconds(1)));
        var builder = new CliEventCatalogBuilder();
        builder.Add("late:thing", "A late type", "Late", audience: CliEventAudienceSpec.WithPermission("x:read"), publishable: true);
        catalog.Add("late", builder.Entries);
        time.Advance(TimeSpan.FromSeconds(6));
        Assert.True(await UntilAsync(() => seen != null));
        Assert.Equal("x:read", seen!.Audience.Permission);
        Assert.False(seen.Audience.Internal);
    }

    [Fact]
    public async Task TheCapsAreEnforcedByTheInsert_ASmallEventAndFiveHundredPerOwner()
    {
        var (bus, _, time) = Make();
        await bus.StartAsync();
        var big = await Assert.ThrowsAsync<CliEventScheduleException>(() => bus.PublishCheckedAsync("c:x", new { text = new string('a', 17 * 1024) }, null, Later(time.GetUtcNow().AddMinutes(1))));
        Assert.Equal((400, "invalid_event"), (big.Status, big.Code));
        for (var i = 0; i < CliScheduledEvents.MaxPerCaller; i++) await bus.PublishCheckedAsync("c:x", null, null, Later(time.GetUtcNow().AddMinutes(1), "ana"));
        var full = await Assert.ThrowsAsync<CliEventScheduleException>(() => bus.PublishCheckedAsync("c:x", null, null, Later(time.GetUtcNow().AddMinutes(1), "ana")));
        Assert.Equal((429, "too_many_scheduled"), (full.Status, full.Code));
        // another person, and code that schedules (no owner), are not limited by it
        await bus.PublishCheckedAsync("c:x", null, null, Later(time.GetUtcNow().AddMinutes(1), "bob"));
        await bus.PublishCheckedAsync("c:x", null, null, Later(time.GetUtcNow().AddMinutes(1)));
        var tooFar = await Assert.ThrowsAsync<CliEventScheduleException>(() => bus.PublishCheckedAsync("c:x", null, null, Later(time.GetUtcNow().AddDays(8))));
        Assert.Equal(400, tooFar.Status);
    }

    [Fact]
    public async Task TheMemoryStoreCapsHoldUnderConcurrency_AndTheSameIdIsDone()
    {
        var store = new MemoryScheduledEventStore();
        CliScheduledEvent Row(int i, string? owner = null) => new() { Id = $"id-{i}", Type = "a:b", NotBefore = "2026-12-26T11:00:00.000Z", RequestedAt = "2026-12-26T10:00:00.000Z", RequestedBy = owner };
        var results = await Task.WhenAll(Enumerable.Range(0, 30).Select(i => Task.Run(() => store.AddAsync(Row(i), new CliScheduledLimits(5, 500)))));
        Assert.Equal(5, results.Count(r => r == CliScheduledAddResult.Added));
        Assert.Equal(25, results.Count(r => r == CliScheduledAddResult.Full));
        Assert.Equal(5, await store.CountAsync());
        Assert.Equal(CliScheduledAddResult.Exists, await store.AddAsync(Row(Array.IndexOf(results, CliScheduledAddResult.Added)), new CliScheduledLimits(5, 500)));
        var owned = new MemoryScheduledEventStore();
        var own = await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Task.Run(() => owned.AddAsync(Row(i, "ana"), new CliScheduledLimits(100, 4)))));
        Assert.Equal(4, own.Count(r => r == CliScheduledAddResult.Added));
        Assert.Equal(16, own.Count(r => r == CliScheduledAddResult.OwnerFull));
        var bytes = new MemoryScheduledEventStore();
        var big = new CliScheduledEvent { Id = "big", Type = "a:b", NotBefore = "x", RequestedAt = "y", Data = new JsonObject { ["t"] = new string('a', 100) } };
        Assert.Equal(CliScheduledAddResult.Full, await bytes.AddAsync(big, new CliScheduledLimits(10, 10, 50)));
    }

    [Fact]
    public async Task ADurableTransportWithoutADatabase_RefusesADelay_AndALocalEventCannotBeDelayed()
    {
        await using var bus = new CliEventBus(null, null, new CliEventBusOptions { Transport = new DurableWithoutStore() });
        await bus.StartAsync();
        var refused = await Assert.ThrowsAsync<CliEventScheduleException>(() => bus.PublishCheckedAsync("x:y", null, null, Later(DateTimeOffset.UtcNow.AddMinutes(1))));
        Assert.Equal((409, "delay_needs_database"), (refused.Status, refused.Code));
        var (memory, _, time) = Make();
        await memory.StartAsync();
        var local = await Assert.ThrowsAsync<CliEventScheduleException>(() => memory.PublishCheckedAsync("x:y", null, null, new CliEventPublishOptions(Local: true, NotBefore: time.GetUtcNow().AddMinutes(1))));
        Assert.Equal(400, local.Status);
        // PublishAsync never throws: it logs what it could not delay
        await memory.PublishAsync("x:y", null, null, new CliEventPublishOptions(NotBefore: time.GetUtcNow().AddDays(9)));
    }

    [Fact]
    public async Task TheNumbersCountScheduledEventsPerType()
    {
        var (bus, _, time) = Make();
        await bus.StartAsync();
        await bus.PublishCheckedAsync("n:one", null, null, Later(time.GetUtcNow().AddMinutes(1)));
        await bus.PublishCheckedAsync("n:one", null, null, Later(time.GetUtcNow().AddMinutes(1)));
        await bus.PublishCheckedAsync("n:two", null, null, Later(time.GetUtcNow().AddMinutes(1)));
        var counts = await bus.ScheduledCountsAsync();
        Assert.Equal((2, 1), (counts["n:one"], counts["n:two"]));
    }

    private sealed class FlakyTransport(ICliEventTransport inner) : ICliEventTransport
    {
        public bool Fail { get; set; }
        public string Name => inner.Name;
        public bool Durable => inner.Durable;
        public Task StartAsync(ICliEventTransportHost host, CancellationToken ct = default) => inner.StartAsync(host, ct);
        public Task StopAsync(CancellationToken ct = default) => inner.StopAsync(ct);
        public Task PublishAsync(IReadOnlyList<CliEvent> events, CancellationToken ct = default) => Fail ? throw new IOException("broker away") : inner.PublishAsync(events, ct);
        public Task AddGroupAsync(CliEventGroup group, CancellationToken ct = default) => inner.AddGroupAsync(group, ct);
        public Task RemoveGroupAsync(string name, CancellationToken ct = default) => inner.RemoveGroupAsync(name, ct);
        public Task<CliEventTransportStats> StatsAsync(CancellationToken ct = default) => inner.StatsAsync(ct);
        public Task<(IReadOnlyList<CliEventDeadLetter> Items, int Total)> DeadLettersAsync(string group, int page, int size, CancellationToken ct = default) => inner.DeadLettersAsync(group, page, size, ct);
        public Task<int> ReplayAsync(string group, IReadOnlyList<string>? ids = null, CancellationToken ct = default) => inner.ReplayAsync(group, ids, ct);
        public Task<int> DiscardAsync(string group, IReadOnlyList<string>? ids = null, CancellationToken ct = default) => inner.DiscardAsync(group, ids, ct);
    }

    private sealed class DurableWithoutStore : ICliEventTransport
    {
        public string Name => "durable-test";
        public bool Durable => true;
        public Task StartAsync(ICliEventTransportHost host, CancellationToken ct = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task PublishAsync(IReadOnlyList<CliEvent> events, CancellationToken ct = default) => Task.CompletedTask;
        public Task AddGroupAsync(CliEventGroup group, CancellationToken ct = default) => Task.CompletedTask;
        public Task RemoveGroupAsync(string name, CancellationToken ct = default) => Task.CompletedTask;
        public Task<CliEventTransportStats> StatsAsync(CancellationToken ct = default) => Task.FromResult(new CliEventTransportStats { Name = Name, Durable = true });
        public Task<(IReadOnlyList<CliEventDeadLetter> Items, int Total)> DeadLettersAsync(string group, int page, int size, CancellationToken ct = default) => Task.FromResult(((IReadOnlyList<CliEventDeadLetter>)[], 0));
        public Task<int> ReplayAsync(string group, IReadOnlyList<string>? ids = null, CancellationToken ct = default) => Task.FromResult(0);
        public Task<int> DiscardAsync(string group, IReadOnlyList<string>? ids = null, CancellationToken ct = default) => Task.FromResult(0);
    }

    // ------------------------------------------------------------------ the routes, through the users middleware

    private sealed class CapturingAudit : IAuditStore
    {
        public List<AuditEntry> Entries { get; } = [];
        public Task LogAsync(AuditEntry entry) { lock (Entries) Entries.Add(entry); return Task.CompletedTask; }
        public Task<List<AuditEntry>> GetEntriesAsync(AuditQueryOptions? options = null) => Task.FromResult(Entries.ToList());
        public Task ClearAsync() => Task.CompletedTask;
        public Task<int> CountAsync(AuditQueryOptions? options = null) => Task.FromResult(Entries.Count);
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> Call(HttpClient client, HttpMethod method, string path, string? token, object? body = null)
    {
        var request = new HttpRequestMessage(method, path) { Content = body == null ? null : JsonContent.Create(body) };
        if (token != null) request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    [Fact]
    public async Task TheRoutesAreKnownToThePolicy_AndActingNeedsEventsOperateThroughTheUsersMiddleware()
    {
        Assert.Equal("events:admin", CliRoutePolicy.Resolve("GET", $"{E}/groups").Permission);
        foreach (var path in new[] { "/groups/a.b/pause", "/groups/a.b/resume", "/groups/a.b/purge", "/groups/a.b/dead-letters/replay-all", "/groups/a.b/dead-letters/discard-all" })
            Assert.Equal("events:admin", CliRoutePolicy.Resolve("POST", E + path).Permission);
        // events:operate is checked (and a refusal audited) by the controller, not by the gate in front of it (section 32)
        Assert.Equal("events:read", CliRoutePolicy.Resolve("DELETE", $"{E}/scheduled/abc").Permission);
        Assert.Equal("events:admin", CliRoutePolicy.Resolve("GET", $"{E}/scheduled").Permission);
        var audit = new CapturingAudit();
        await using var h = await UsersTestHost.StartAsync(configureServices: s => s.AddSingleton<IAuditStore>(audit));
        var bus = h.Service<CliEventBus>();
        bus.Subscribe("t:*", (_, _) => Task.CompletedTask, new CliEventSubscribeOptions { Group = "test.queue" });
        bus.Subscribe("t:*", (_, _) => Task.CompletedTask, new CliEventSubscribeOptions { Group = "flows.triggers", Source = "flows", System = true });
        var root = await h.RootTokenAsync();
        var admin = await h.UserWithPermissionsAsync(root, "evadmin", "events:read", "events:admin");
        var operatorToken = await h.UserWithPermissionsAsync(root, "evoperator", "events:read", "events:admin", "events:operate");
        var reader = await h.UserWithPermissionsAsync(root, "evreader", "events:read");

        Assert.Equal(HttpStatusCode.Unauthorized, (await Call(h.Client, HttpMethod.Get, $"{E}/groups", null)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await Call(h.Client, HttpMethod.Get, $"{E}/groups", reader)).Status);
        var list = await Call(h.Client, HttpMethod.Get, $"{E}/groups?q=test", admin);
        Assert.Equal(HttpStatusCode.OK, list.Status);
        Assert.Equal("test.queue", list.Body.GetProperty("items")[0].GetProperty("group").GetString());
        var denied = await Call(h.Client, HttpMethod.Post, $"{E}/groups/test.queue/pause", admin);
        Assert.Equal(HttpStatusCode.Forbidden, denied.Status);
        Assert.Contains("events:operate", denied.Body.GetRawText());
        lock (audit.Entries) Assert.Contains("events.group.pause|evadmin|test.queue refused forbidden", audit.Entries.Select(e => $"{e.Event}|{e.Username}|{e.Target}"));

        var paused = await Call(h.Client, HttpMethod.Post, $"{E}/groups/test.queue/pause", operatorToken);
        Assert.Equal(HttpStatusCode.OK, paused.Status);
        Assert.Equal(("test.queue", "paused", "running", false), (paused.Body.GetProperty("group").GetString(), paused.Body.GetProperty("state").GetString(), paused.Body.GetProperty("previous").GetString(), paused.Body.GetProperty("durable").GetBoolean()));
        var system = await Call(h.Client, HttpMethod.Post, $"{E}/groups/flows.triggers/pause", operatorToken);
        Assert.Equal((HttpStatusCode.Conflict, "confirm_required"), (system.Status, system.Body.GetProperty("code").GetString()));
        Assert.Equal(HttpStatusCode.OK, (await Call(h.Client, HttpMethod.Post, $"{E}/groups/flows.triggers/pause?confirm=flows.triggers", operatorToken)).Status);
        Assert.Equal(HttpStatusCode.OK, (await Call(h.Client, HttpMethod.Post, $"{E}/groups/flows.triggers/resume", operatorToken, new { confirm = "flows.triggers" })).Status);
        var unknown = await Call(h.Client, HttpMethod.Post, $"{E}/groups/no.such/purge", operatorToken);
        Assert.Equal((HttpStatusCode.NotFound, "unknown_group"), (unknown.Status, unknown.Body.GetProperty("code").GetString()));
        var purged = await Call(h.Client, HttpMethod.Post, $"{E}/groups/test.queue/purge", operatorToken);
        Assert.Equal(0, purged.Body.GetProperty("purged").GetInt32());
        var replay = await Call(h.Client, HttpMethod.Post, $"{E}/groups/test.queue/dead-letters/replay-all", operatorToken);
        Assert.Equal((0, false), (replay.Body.GetProperty("count").GetInt32(), replay.Body.GetProperty("more").GetBoolean()));
        Assert.True(replay.Body.TryGetProperty("before", out _));

        // every outcome is in the audit log, with who and what
        string[] entries;
        lock (audit.Entries) entries = [.. audit.Entries.Select(e => $"{e.Event}|{e.Username}|{e.Target}")];
        Assert.Contains("events.group.pause|evoperator|test.queue running -> paused", entries);
        Assert.Contains("events.group.pause|evoperator|flows.triggers refused confirm_required", entries);
        Assert.Contains("events.group.pause|evoperator|flows.triggers running -> paused", entries);
        Assert.Contains("events.group.purge|evoperator|no.such refused unknown_group", entries);
        Assert.Contains("events.group.purge|evoperator|test.queue 0", entries);
        Assert.Contains("events.group.replay-all|evoperator|test.queue 0", entries);
    }

    [Fact]
    public async Task ScheduledEventsOverHttp_PublishWithADelay_AreListedByAudience_AndCancelledOnlyByWhoCouldSeeThem()
    {
        var audit = new CapturingAudit();
        await using var h = await UsersTestHost.StartAsync(configureServices: s => s.AddSingleton<IAuditStore>(audit), configureCli: cli => cli.AddEventsOnce("shop", e => e
            .Add("shop:secret", "A secret", "Shop", audience: CliEventAudienceSpec.WithPermission("secret:read"), schema: CliEventPolicy.Fields("n"), publishable: true)));
        var root = await h.RootTokenAsync();
        var admin = await h.UserWithPermissionsAsync(root, "evadmin", "events:read", "events:admin", "events:publish", "events:operate");
        var publisher = await h.UserWithPermissionsAsync(root, "evpub", "events:read", "events:publish", "events:operate");
        var secretReader = await h.UserWithPermissionsAsync(root, "evsecret", "events:read", "events:operate", "secret:read");

        var both = await Call(h.Client, HttpMethod.Post, $"{E}/publish", admin, new { type = "shop:secret", data = new { n = "1" }, notBefore = "2099-01-01T00:00:00Z", delaySeconds = 5 });
        Assert.True(both.Status == HttpStatusCode.BadRequest, both.Body.GetRawText());
        Assert.Equal("invalid_event", both.Body.GetProperty("code").GetString());
        var ok = await Call(h.Client, HttpMethod.Post, $"{E}/publish", admin, new { type = "shop:secret", data = new { n = "7" }, delaySeconds = 120 });
        Assert.Equal(HttpStatusCode.Created, ok.Status);
        var id = ok.Body.GetProperty("id").GetString()!;
        Assert.True(ok.Body.TryGetProperty("notBefore", out var due) && due.GetString()!.EndsWith('Z'));

        var asAdmin = await Call(h.Client, HttpMethod.Get, $"{E}/scheduled", admin);
        Assert.Equal(1, asAdmin.Body.GetProperty("total").GetInt32());
        var row = asAdmin.Body.GetProperty("items")[0];
        Assert.Equal((id, "shop:secret", "manual", "evadmin", "7"), (row.GetProperty("id").GetString(), row.GetProperty("type").GetString(), row.GetProperty("source").GetString(), row.GetProperty("requestedBy").GetString(), row.GetProperty("data").GetProperty("n").GetString()));
        // the list is for events:admin (section 32); a caller outside the audience cannot cancel a row
        Assert.Equal(HttpStatusCode.Forbidden, (await Call(h.Client, HttpMethod.Get, $"{E}/scheduled", publisher)).Status);
        var hidden = await Call(h.Client, HttpMethod.Delete, $"{E}/scheduled/{id}", publisher);
        Assert.Equal((HttpStatusCode.NotFound, "unknown_scheduled"), (hidden.Status, hidden.Body.GetProperty("code").GetString()));
        Assert.Equal(HttpStatusCode.Forbidden, (await Call(h.Client, HttpMethod.Get, $"{E}/scheduled?type=shop:*", secretReader)).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await Call(h.Client, HttpMethod.Delete, $"{E}/scheduled/{id}", secretReader)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Call(h.Client, HttpMethod.Delete, $"{E}/scheduled/{id}", secretReader)).Status);

        string[] entries;
        lock (audit.Entries) entries = [.. audit.Entries.Select(e => $"{e.Event}|{e.Username}|{e.Target}")];
        Assert.Contains(entries, e => e.StartsWith($"events.publish|evadmin|shop:secret {id} notBefore="));
        Assert.Contains($"events.scheduled.cancel|evpub|{id} refused unknown_scheduled", entries);
        Assert.Contains($"events.scheduled.cancel|evsecret|{id}", entries);
    }

    [Fact]
    public async Task EventsOperate_IsOneOfThePermissionsAnAnonymousCallerOfAnUnprotectedServerDoesNotHave()
    {
        Assert.Contains("events:operate", CliCommandPermissions.SignInRequired);
        var options = new CliServerOptions();
        Assert.False(CliCommandPermissions.AnonymousCan(options, "events:operate"));
        Assert.True(CliCommandPermissions.AnonymousCan(options, "events:admin"));
        Assert.True(CliCommandPermissions.AnonymousCan(new CliServerOptions { AllowAnonymousAdmin = true }, "events:operate"));
        await Task.CompletedTask;
    }
}
