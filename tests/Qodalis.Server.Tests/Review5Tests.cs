using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Events;
using Qodalis.Server.Plugin.Databases.EfCore;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

public class R5Context(DbContextOptions<R5Context> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.AddQdEventOutbox();
}

/// <summary>A durable transport with no store for delayed events (RabbitMQ without RabbitEventTransportOptions.ScheduledEvents, the default).</summary>
public sealed class R5DurableNoStore : IQdEventTransport
{
    public readonly List<QdEvent> Published = [];
    public string Name => "rabbitmq-like";
    public bool Durable => true;
    public Task StartAsync(IQdEventTransportHost host, CancellationToken ct = default) => Task.CompletedTask;
    public Task StopAsync(CancellationToken ct = default) => Task.CompletedTask;
    public Task PublishAsync(IReadOnlyList<QdEvent> events, CancellationToken ct = default) { lock (Published) Published.AddRange(events); return Task.CompletedTask; }
    public Task AddGroupAsync(QdEventGroup group, CancellationToken ct = default) => Task.CompletedTask;
    public Task RemoveGroupAsync(string name, CancellationToken ct = default) => Task.CompletedTask;
    public Task<QdEventTransportStats> StatsAsync(CancellationToken ct = default) => Task.FromResult(new QdEventTransportStats { Name = Name, Durable = true });
    public Task<(IReadOnlyList<QdEventDeadLetter> Items, int Total)> DeadLettersAsync(string group, int page, int size, CancellationToken ct = default) => Task.FromResult(((IReadOnlyList<QdEventDeadLetter>)[], 0));
    public Task<int> ReplayAsync(string group, IReadOnlyList<string>? ids = null, CancellationToken ct = default) => Task.FromResult(0);
    public Task<int> DiscardAsync(string group, IReadOnlyList<string>? ids = null, CancellationToken ct = default) => Task.FromResult(0);
}

public sealed class R5Audit : IAuditStore
{
    public List<AuditEntry> Entries { get; } = [];
    public Task LogAsync(AuditEntry entry) { lock (Entries) Entries.Add(entry); return Task.CompletedTask; }
    public Task<List<AuditEntry>> GetEntriesAsync(AuditQueryOptions? options = null) => Task.FromResult(Entries.ToList());
    public Task ClearAsync() { Entries.Clear(); return Task.CompletedTask; }
    public Task<int> CountAsync(AuditQueryOptions? options = null) => Task.FromResult(Entries.Count);
}

public class Review5Tests
{
    private const string E = "/api/v1/qd/events";


    private static async Task<(ServiceProvider Sp, QdEventBus Bus, string File)> OutboxAsync(IQdEventTransport transport)
    {
        var file = Path.Combine(Path.GetTempPath(), $"r5-outbox-{Guid.NewGuid():N}.db");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContextFactory<R5Context>(o => o.UseSqlite($"Data Source={file};Pooling=False"));
        var bus = new QdEventBus(null, null, new QdEventBusOptions { Transport = transport });
        services.AddSingleton(bus);
        services.AddQdEventOutbox<R5Context>(o => o.Interval = TimeSpan.FromHours(1));
        var sp = services.BuildServiceProvider();
        await bus.StartAsync();
        await using (var db = sp.GetRequiredService<IDbContextFactory<R5Context>>().CreateDbContext()) await db.Database.EnsureCreatedAsync();
        return (sp, bus, file);
    }

    private static async Task DisposeOutboxAsync(ServiceProvider sp, QdEventBus bus, string file)
    {
        await bus.DisposeAsync();
        await sp.DisposeAsync();
        SqliteConnection.ClearAllPools();
        try { File.Delete(file); } catch { }
    }

    /// <summary>Section 32 / finding 1: a delayed event that the transport cannot hold is refused when it is enqueued, in the caller's transaction.</summary>
    [Fact]
    public async Task R5_2b_ADelay_OnATransportWithoutAStore_IsRefusedAtEnqueue()
    {
        var (sp, bus, file) = await OutboxAsync(new R5DurableNoStore());
        try
        {
            await using var db = sp.GetRequiredService<IDbContextFactory<R5Context>>().CreateDbContext();
            var ex = Assert.Throws<QdEventScheduleException>(() => db.EnqueueQdEvent("plug:later", new { n = 1 }, null, null, TimeSpan.FromMinutes(5)));
            Assert.Equal(409, ex.Status);
            Assert.Equal("delay_needs_database", ex.Code);
            // an immediate one is fine
            db.EnqueueQdEvent("plug:now", new { n = 1 });
        }
        finally { await DisposeOutboxAsync(sp, bus, file); }
    }

    /// <summary>Finding 8: delayed data over 16 KB is refused at enqueue, not deleted at relay time.</summary>
    [Fact]
    public async Task R5_8_DelayedDataOver16Kb_IsRefusedAtEnqueue()
    {
        var (sp, bus, file) = await OutboxAsync(new MemoryEventTransport());
        try
        {
            await using var db = sp.GetRequiredService<IDbContextFactory<R5Context>>().CreateDbContext();
            var ex = Assert.Throws<QdEventScheduleException>(() => db.EnqueueQdEvent("plug:later", new { text = new string('é', 9000) }, null, null, TimeSpan.FromMinutes(5)));
            Assert.Equal(400, ex.Status);
            db.EnqueueQdEvent("plug:later", new { text = new string('x', 100) }, null, null, TimeSpan.FromMinutes(5));
            db.EnqueueQdEvent("plug:big-now", new { text = new string('é', 9000) });
        }
        finally { await DisposeOutboxAsync(sp, bus, file); }
    }

    /// <summary>A row the transport refuses for good (409 on a store that was removed since the enqueue) is removed and the rows behind it go out.</summary>
    [Fact]
    public async Task R5_2c_ADelayedRowThatCannotBeHeld_IsRemoved_AndTheRowsBehindItGoOut()
    {
        var transport = new R5DurableNoStore();
        var (sp, bus, file) = await OutboxAsync(transport);
        try
        {
            await using (var db = sp.GetRequiredService<IDbContextFactory<R5Context>>().CreateDbContext())
            {
                // written directly: an older version (or another copy with a store) enqueued it
                db.Set<QdEventOutboxEntity>().Add(new QdEventOutboxEntity
                {
                    Id = "late", Type = "plug:later", DataJson = "{}", AudienceJson = QdEventWire.AudienceToJson(QdEventAudience.Everyone).ToJsonString(),
                    OptionsJson = $"{{\"notBefore\":\"{DateTimeOffset.UtcNow.AddMinutes(5):O}\"}}", CreatedAt = "2000-01-01T00:00:00.000Z",
                });
                db.EnqueueQdEvent("plug:now", new { n = 2 });
                await db.SaveChangesAsync();
            }
            var relay = sp.GetRequiredService<IQdEventOutboxRelay>();
            await relay.RelayOnceAsync();
            lock (transport.Published) Assert.Contains(transport.Published, e => e.Type == "plug:now");
            Assert.Equal(1, relay.Refused);
            await using var check = sp.GetRequiredService<IDbContextFactory<R5Context>>().CreateDbContext();
            Assert.Empty(await check.Set<QdEventOutboxEntity>().ToListAsync());
        }
        finally { await DisposeOutboxAsync(sp, bus, file); }
    }

    /// <summary>A full store (429) keeps the row and does not block the rows behind it.</summary>
    [Fact]
    public async Task R5_2d_AFullScheduledStore_KeepsTheRow_WithoutBlockingTheRowsBehindIt()
    {
        var transport = new MemoryEventTransport();
        var (sp, bus, file) = await OutboxAsync(transport);
        try
        {
            var store = (MemoryScheduledEventStore)bus.ScheduledStore!;
            for (var i = 0; i < store.Limit; i++)
                await store.AddAsync(new QdScheduledEvent { Id = $"f{i}", Type = "t:x", Data = new JsonObject(), Audience = new JsonObject(), Source = "core", NotBefore = QdScheduledEvents.Iso(DateTimeOffset.UtcNow.AddDays(1)), RequestedAt = QdScheduledEvents.Iso(DateTimeOffset.UtcNow) },
                    new QdScheduledLimits(store.Limit, int.MaxValue, null));
            var got = 0;
            bus.Subscribe("plug:now", (_, _) => { Interlocked.Increment(ref got); return Task.CompletedTask; });
            await using (var db = sp.GetRequiredService<IDbContextFactory<R5Context>>().CreateDbContext())
            {
                db.EnqueueQdEvent("plug:later", new { n = 1 }, null, null, TimeSpan.FromMinutes(5));
                db.EnqueueQdEvent("plug:now", new { n = 2 });
                await db.SaveChangesAsync();
            }
            var relay = sp.GetRequiredService<IQdEventOutboxRelay>();
            await relay.RelayOnceAsync();
            for (var i = 0; i < 200 && Volatile.Read(ref got) == 0; i++) await Task.Delay(10);
            Assert.Equal(1, Volatile.Read(ref got));
            Assert.Equal(0, relay.Refused);
            await using var check = sp.GetRequiredService<IDbContextFactory<R5Context>>().CreateDbContext();
            Assert.Equal(["plug:later"], (await check.Set<QdEventOutboxEntity>().ToListAsync()).Select(r => r.Type));
        }
        finally { await DisposeOutboxAsync(sp, bus, file); }
    }


    /// <summary>Section 32 / finding 1: the RabbitMQ plugin keeps delayed events in a database of the databases plugin (<c>scheduleDatabase</c>), which makes a delay possible there.</summary>
    [Fact]
    public async Task R5_2e_TheScheduleDatabase_HoldsDelayedEvents_InTheDatabasesPluginsConnection()
    {
        var file = Path.Combine(Path.GetTempPath(), $"r5-sched-{Guid.NewGuid():N}.db");
        try
        {
            var options = new Qodalis.Server.Abstractions.Helpers.QdTableNameOptions();
            var dbOptions = new Qodalis.Server.Plugin.Databases.QdMigrationDatabaseOptions().UseConnection(_ => new SqliteConnection($"Data Source={file};Pooling=False"));
            var services = new ServiceCollection();
            await using var bootstrap = services.BuildServiceProvider();
            var runner = new Qodalis.Server.Plugin.Databases.QdMigrationRunner("main", dbOptions, bootstrap);
            var withDatabases = new ServiceCollection().AddSingleton(new Qodalis.Server.Plugin.Databases.QdDatabases([runner], bootstrap)).BuildServiceProvider();
            var store = Qodalis.Server.Plugin.Events.EfCore.EfCoreScheduledEvents.ForDatabase(withDatabases, "main", out var problem);
            Assert.Null(problem);
            Assert.NotNull(store);
            Assert.True(store!.Durable);
            var result = await store.AddAsync(new QdScheduledEvent { Id = "d1", Type = "t:x", Data = new JsonObject(), Audience = new JsonObject(), NotBefore = QdScheduledEvents.Iso(DateTimeOffset.UtcNow.AddHours(1)), RequestedAt = QdScheduledEvents.Iso(DateTimeOffset.UtcNow) },
                new QdScheduledLimits(store.Limit, 500));
            Assert.Equal(QdScheduledAddResult.Added, result);
            Assert.Equal(1, (await store.ListAsync(null, 0, 10)).Total);
            // only the delayed events' table was made in that database
            await using var check = new SqliteConnection($"Data Source={file};Pooling=False");
            await check.OpenAsync();
            await using var cmd = check.CreateCommand();
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' ORDER BY name";
            var tables = new List<string>();
            await using (var reader = await cmd.ExecuteReaderAsync()) while (await reader.ReadAsync()) tables.Add(reader.GetString(0));
            Assert.Equal(["QdScheduledEvents"], tables.Where(t => !t.StartsWith("sqlite_")).Select(t => t));
            // a missing database or plugin is a problem, not a crash
            Assert.Null(Qodalis.Server.Plugin.Events.EfCore.EfCoreScheduledEvents.ForDatabase(withDatabases, "other", out var missing));
            Assert.Contains("no database named other", missing);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { File.Delete(file); } catch { }
        }
    }
    /// <summary>Contract 30: every operate action is audited when it is refused. With the users middleware in front, the policy refuses events:operate before the controller audits.</summary>
    [Fact]
    public async Task R5_1_ARefusedPause_ThroughTheUsersMiddleware_IsAudited()
    {
        var audit = new R5Audit();
        await using var h = await UsersTestHost.StartAsync(configureServices: s => s.AddSingleton<IAuditStore>(audit));
        var bus = h.Service<QdEventBus>();
        bus.Subscribe("t:*", (_, _) => Task.CompletedTask, new QdEventSubscribeOptions { Group = "test.queue" });
        var root = await h.RootTokenAsync();
        var admin = await h.UserWithPermissionsAsync(root, "evadmin", "events:read", "events:admin");
        var request = new HttpRequestMessage(HttpMethod.Post, $"{E}/groups/test.queue/purge");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", admin);
        var response = await h.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        string[] entries;
        lock (audit.Entries) entries = [.. audit.Entries.Select(e => $"{e.Event}|{e.Username}|{e.Target}")];
        Assert.Contains("events.group.purge|evadmin|test.queue refused forbidden", entries);
    }


    private static HttpRequestMessage As(HttpMethod method, string url, string token, object? body = null)
    {
        var request = new HttpRequestMessage(method, url) { Content = body == null ? null : JsonContent.Create(body) };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    /// <summary>Section 32: the older replay and discard obey the rules of the group actions: events:operate (audited when refused), confirm for a system group, at most 500 ids.</summary>
    [Fact]
    public async Task R5_OldDeadLetterRoutes_ObeyTheGroupActionRules()
    {
        var audit = new R5Audit();
        await using var h = await UsersTestHost.StartAsync(configureServices: s => s.AddSingleton<IAuditStore>(audit));
        var bus = h.Service<QdEventBus>();
        bus.Subscribe("t:*", (_, _) => Task.CompletedTask, new QdEventSubscribeOptions { Group = "test.queue" });
        bus.Subscribe("s:*", (_, _) => Task.CompletedTask, new QdEventSubscribeOptions { Group = "sys.queue", System = true });
        var root = await h.RootTokenAsync();
        var admin = await h.UserWithPermissionsAsync(root, "evadmin", "events:read", "events:admin");
        var operate = await h.UserWithPermissionsAsync(root, "evop", "events:read", "events:admin", "events:operate");
        string[] Entries() { lock (audit.Entries) return [.. audit.Entries.Select(e => $"{e.Event}|{e.Username}|{e.Target}")]; }

        // events:admin alone: refused and audited, for both routes
        Assert.Equal(HttpStatusCode.Forbidden, (await h.Client.SendAsync(As(HttpMethod.Post, $"{E}/dead-letters/replay", admin, new { group = "test.queue" }))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await h.Client.SendAsync(As(HttpMethod.Post, $"{E}/dead-letters/discard", admin, new { group = "test.queue" }))).StatusCode);
        Assert.Contains("events.replay|evadmin|test.queue refused forbidden", Entries());
        Assert.Contains("events.discard|evadmin|test.queue refused forbidden", Entries());

        // too many ids
        var many = Enumerable.Range(0, 501).Select(i => $"id{i}").ToArray();
        var tooMany = await h.Client.SendAsync(As(HttpMethod.Post, $"{E}/dead-letters/discard", operate, new { group = "test.queue", ids = many }));
        Assert.Equal(HttpStatusCode.BadRequest, tooMany.StatusCode);
        Assert.Contains("events.discard|evop|test.queue refused too_many_ids", Entries());

        // a system group needs its name as confirm
        var noConfirm = await h.Client.SendAsync(As(HttpMethod.Post, $"{E}/dead-letters/replay", operate, new { group = "sys.queue" }));
        Assert.Equal(HttpStatusCode.Conflict, noConfirm.StatusCode);
        Assert.Contains("events.replay|evop|sys.queue refused confirm_required", Entries());
        var confirmed = await h.Client.SendAsync(As(HttpMethod.Post, $"{E}/dead-letters/replay", operate, new { group = "sys.queue", confirm = "sys.queue" }));
        Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);
        Assert.Contains("events.replay|evop|sys.queue: 0", Entries());
    }

    /// <summary>Section 32: the scheduled list needs events:admin and is not filtered by audience.</summary>
    [Fact]
    public async Task R5_TheScheduledList_NeedsEventsAdmin()
    {
        await using var h = await UsersTestHost.StartAsync();
        var root = await h.RootTokenAsync();
        var reader = await h.UserWithPermissionsAsync(root, "evreader", "events:read");
        var admin = await h.UserWithPermissionsAsync(root, "evadmin", "events:read", "events:admin");
        Assert.Equal(HttpStatusCode.Forbidden, (await h.Client.SendAsync(As(HttpMethod.Get, $"{E}/scheduled", reader))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await h.Client.SendAsync(As(HttpMethod.Get, $"{E}/scheduled", admin))).StatusCode);
    }

    /// <summary>Contract 30: "when the bound is reached, publishes to THAT group fail". A full paused group makes the whole transport publish fail, so other groups miss the event.</summary>
    [Fact]
    public async Task R5_4_AFullPausedGroup_DoesNotStopOtherGroupsFromGettingTheirEvents()
    {
        var transport = new MemoryEventTransport(new MemoryEventTransportOptions { MaxPending = 3 });
        var bus = new QdEventBus(null, null, new QdEventBusOptions { Transport = transport });
        await using var _ = bus;
        var other = 0;
        bus.Subscribe("p:*", (_, _) => Task.CompletedTask, new QdEventSubscribeOptions { Group = "test.paused", MaxAttempts = 1 });
        bus.Subscribe("*", (_, _) => { Interlocked.Increment(ref other); return Task.CompletedTask; }, new QdEventSubscribeOptions { Group = "test.other", MaxAttempts = 1 });
        await bus.StartAsync();
        await bus.SetGroupStateAsync("test.paused", true);
        for (var i = 0; i < 5; i++) await bus.PublishAsync("p:x");
        for (var i = 0; i < 300 && Volatile.Read(ref other) < 5; i++) await Task.Delay(10);
        Assert.Equal(5, Volatile.Read(ref other));
    }

    private sealed class WarnHost : IQdEventTransportHost
    {
        public readonly List<string> Warnings = [];
        public string InstanceId => "warn";
        public Task DeliverBroadcastAsync(QdEvent e, CancellationToken ct = default) => Task.CompletedTask;
        public void LogWarning(string message, Exception? error = null) { lock (Warnings) Warnings.Add(message); }
        public void LogError(string message, Exception? error = null) { }
        public void HealthOk() { }
        public void HealthFailing(string message) { }
    }

    /// <summary>Section 32: a full group is reported once a minute, not on every publish.</summary>
    [Fact]
    public async Task R5_4b_AFullGroup_IsReportedOncePerMinute()
    {
        var clock = new FakeTimeProvider();
        var host = new WarnHost();
        var transport = new MemoryEventTransport(new MemoryEventTransportOptions { MaxPending = 2, Time = clock });
        await transport.StartAsync(host);
        await transport.AddGroupAsync(new QdEventGroup("g.full", "p:*", 5, "test", (_, _) => Task.CompletedTask));
        await transport.SetGroupStateAsync("g.full", true);
        QdEvent Event(int i) => new() { Id = $"e{i}", Type = "p:x", Timestamp = DateTime.UtcNow };
        for (var i = 0; i < 6; i++) await transport.PublishAsync([Event(i)]);
        lock (host.Warnings) Assert.Single(host.Warnings);
        clock.Advance(TimeSpan.FromMinutes(2));
        await transport.PublishAsync([Event(9)]);
        lock (host.Warnings) Assert.Equal(2, host.Warnings.Count);
        await transport.StopAsync();
    }

    /// <summary>
    /// The remote-log peer buckets are capped at 200 and never forgotten: after 200 copies have come and gone (instance ids are a fresh UUID per start by default), a new
    /// copy's warnings never reach this copy's logs page.
    /// </summary>
    [Fact]
    public async Task R5_3_RemoteLogsOfANewCopy_AreShown_After200CopiesCameAndWent()
    {
        var clock = new FakeTimeProvider();
        var bus = new QdEventBus(null, clock);
        await using var _ = bus;
        var shown = new List<QdRemoteLogEntry>();
        using var logs = new QdRemoteLogs(bus, () => e => { lock (shown) shown.Add(e); });
        logs.Start();
        Task Line(string instance) => bus.PublishAsync(QdCopyLimits.LogRemoteEvent, new Dictionary<string, object?>
        {
            ["instanceId"] = instance, ["host"] = instance, ["level"] = "WARN", ["message"] = "disk almost full", ["source"] = "x", ["timestamp"] = "2026-12-26T10:00:00.000Z",
        });
        for (var i = 0; i < 200; i++) await Line($"old-{i}");
        Assert.Equal(200, shown.Count);
        // a day later every one of those copies is long gone (restarted with new ids)
        clock.Advance(TimeSpan.FromDays(1));
        await Line("new-copy");
        Assert.Contains(shown, e => e.InstanceId == "new-copy");
    }


    /// <summary>Section 32: text from a peer loses bidirectional and zero-width characters; sums are clamped; a heartbeat sum builds in one pass.</summary>
    [Fact]
    public void R5_PeerText_LosesBidiAndZeroWidthCharacters_AndSumsAreClamped()
    {
        Assert.DoesNotContain('\u202e', QdCopyHeartbeats.Clean(JsonValue.Create("x\u202ey")));
        Assert.DoesNotContain('\u200b', QdCopyHeartbeats.Clean(JsonValue.Create("x\u200by")));
        QdHeartbeat Big(string id) => new(id, "all", "1", "2026-12-26T00:00:00.000Z", id, [], new QdHeartbeatRuns(null, null, null, []), [], null, null,
            QdCopyLimits.MaxCount, QdCopyLimits.MaxCount, QdCopyLimits.MaxCount, [new QdHeartbeatGroup("g", QdCopyLimits.MaxCount, 0, 0, 0)], [("t:x", QdCopyLimits.MaxCount)]);
        var sum = QdCopyProblems.Sum([Big("a"), Big("b"), Big("c")]);
        Assert.Equal(QdCopyLimits.MaxCount, sum.Published);
        Assert.Equal(QdCopyLimits.MaxCount, sum.Groups["g"].Delivered);
        Assert.Equal(QdCopyLimits.MaxCount, sum.Types["t:x"]);
    }

    /// <summary>Section 32: the heartbeat and the forwarded log line are declared by the core, so a server without the admin plugin does not treat them as undeclared types.</summary>
    [Fact]
    public void R5_TheCoreDeclares_ServerHeartbeat_AndLogRemote()
    {
        var catalog = new QdEventCatalog();
        var declarations = new QdEventCatalogBuilder();
        QdCoreEvents.Declare(declarations);
        catalog.Add(QdCoreEvents.Source, declarations.Entries);
        foreach (var type in new[] { "server:heartbeat", "log:remote" })
        {
            var declared = catalog.Find(type);
            Assert.NotNull(declared);
            Assert.False(declared!.Triggers);
            Assert.False(declared.History);
        }
    }

    /// <summary>Section 32, the shared vectors: <c>system: true</c> is honoured for the core and the fixed list of official plugin ids, never for a name that only starts like one.</summary>
    [Fact]
    public void R5_OfficialPlugins_AreAFixedList_SharedWithTheOtherServers()
    {
        using var stream = System.Reflection.Assembly.GetExecutingAssembly().GetManifestResourceStream("events-vectors.2026-12-26-review5-vectors.json")!;
        var vectors = JsonNode.Parse(stream)!["officialPlugins"]!;
        // Every case of the shared list, with this server's name for the same id (Node's scoped package names are ids here; "flows" alone is an id here too)
        const string Scope = "@qodalis/server-plugin-";
        foreach (var c in vectors["cases"]!.AsArray())
        {
            var source = c!["source"]!.GetValue<string>();
            var expected = c["official"]!.GetValue<bool>();
            if (source == "flows") continue;
            var mine = source.StartsWith(Scope, StringComparison.Ordinal) ? source[Scope.Length..] : source;
            Assert.Equal(expected, QdEventSubscribers.MaySetSystem(mine));
        }
        // The ids this server has from the shared list, and the names it must not honour
        foreach (var id in vectors["ids"]!.AsArray().Select(i => i!.GetValue<string>()).Where(i => QdEventSubscribers.OfficialPluginIds.Contains(i)))
            Assert.True(QdEventSubscribers.MaySetSystem(id), id);
        Assert.True(QdEventSubscribers.MaySetSystem("Qodalis.Server.Plugin.Flows"));
        Assert.True(QdEventSubscribers.MaySetSystem("core"));
        foreach (var name in new[] { "Qodalis.Server.Plugin.Evil", "Qodalis.Server.Plugin.Flows.Extra", "Qodalis.Server.Anything", "Qodalis.Server.Plugin", "evil", "flows-extra", "" })
            Assert.False(QdEventSubscribers.MaySetSystem(name), name);
        // every id has an assembly name and nothing else is in the table
        Assert.Equal(QdEventSubscribers.OfficialPluginIds.Order(), QdEventSubscribers.OfficialAssemblies.Keys.Order());
    }

    /// <summary>The ids of the list match the plugin folders of this repository (a new plugin must be added to the list on purpose).</summary>
    [Fact]
    public void R5_OfficialPluginIds_AreThePluginsOfThisRepository()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
        var plugins = Path.Combine(root, "plugins");
        if (!Directory.Exists(plugins)) return;
        var folders = Directory.GetDirectories(plugins).Select(Path.GetFileName).Where(n => Directory.GetFiles(Path.Combine(plugins, n!), "*.csproj").Length > 0).Order().ToList();
        // The three AI provider plugins are in the shared list before their folders exist here (they come with the providers, task D4): until then they are the ones without a folder
        string[] notYet = ["ai-anthropic", "ai-ollama", "ai-openai"];
        Assert.Equal(folders.Concat(notYet.Where(id => !folders.Contains(id))).Order(), QdEventSubscribers.OfficialPluginIds.Order());
    }

    /// <summary>Section 32: the PostgreSQL advisory lock of the scheduled events is one key per table, not one constant for the database.</summary>
    [Fact]
    public void R5_TheAdvisoryLockKey_IsDerivedFromTheTable()
    {
        var a = Qodalis.Server.Plugin.Events.EfCore.EfCoreScheduledEventStore.LockKey(null, "QdScheduledEvents");
        Assert.Equal(a, Qodalis.Server.Plugin.Events.EfCore.EfCoreScheduledEventStore.LockKey(null, "QdScheduledEvents"));
        Assert.NotEqual(a, Qodalis.Server.Plugin.Events.EfCore.EfCoreScheduledEventStore.LockKey(null, "other_ScheduledEvents"));
        Assert.NotEqual(a, Qodalis.Server.Plugin.Events.EfCore.EfCoreScheduledEventStore.LockKey("tenant2", "QdScheduledEvents"));
        Assert.NotEqual(7243901L, a);
    }

    /// <summary>Section 32: a malformed entry of a provider is left out, the answer is incomplete, and the route does not fail.</summary>
    [Fact]
    public async Task R5_AMalformedProviderEntry_IsLeftOut_AndTheAnswerIsIncomplete()
    {
        var registry = new QdEventSubscribersRegistry(() => null, () => []);
        registry.ForSource("Qodalis.Server.Plugin.Flows").Register(null, _ => Task.FromResult<IReadOnlyList<QdEventSubscriberDraft>>(
        [
            new QdEventSubscriberDraft("handler", "a:*"),
            null!,
            new QdEventSubscriberDraft("webhook", "a:*"),
            new QdEventSubscriberDraft("handler", ""),
            new QdEventSubscriberDraft("flow-wait", "a:*", Count: -1),
            new QdEventSubscriberDraft("flow", "user:*", "f1", "Welcome", "/flows/f1", ReadPermission: "flows:read"),
        ]));
        var (entries, incomplete) = await registry.CollectAsync();
        Assert.True(incomplete);
        Assert.Equal(["a:*", "user:*"], entries.Select(e => e.Pattern).Order());
    }
}
