using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Events;
using Qodalis.Cli.Plugin.Databases.EfCore;
using Qodalis.Cli.Security;
using Qodalis.Cli.Services;
using Xunit;

namespace Qodalis.Cli.Tests;

public class OutboxHostContext : DbContext
{
    /// <summary>Set in a test's own async flow: creating a context fails there (a database that is away).</summary>
    public static readonly AsyncLocal<bool> FailCreate = new();

    public OutboxHostContext(DbContextOptions<OutboxHostContext> options) : base(options)
    {
        if (FailCreate.Value) throw new InvalidOperationException("database away");
    }

    public DbSet<OutboxThing> Things => Set<OutboxThing>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<OutboxThing>().HasKey(t => t.Id);
        modelBuilder.AddCliEventOutbox();
    }
}

public class OutboxThing
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
}

/// <summary>A transport that refuses while told to (rows must stay), and can hold a publish open.</summary>
public sealed class SwitchTransport : ICliEventTransport
{
    public volatile bool Refuse;
    public TaskCompletionSource? Hold;
    public readonly List<CliEvent> Published = [];
    public string Name => "switch";
    public bool Durable => false;
    public Task StartAsync(ICliEventTransportHost host, CancellationToken ct = default) => Task.CompletedTask;
    public Task StopAsync(CancellationToken ct = default) => Task.CompletedTask;

    public async Task PublishAsync(IReadOnlyList<CliEvent> events, CancellationToken ct = default)
    {
        if (Refuse) throw new IOException("the transport is down");
        if (Hold != null) await Hold.Task;
        lock (Published) Published.AddRange(events);
    }

    public int FailAdds;
    public readonly List<string> Added = [];

    public Task AddGroupAsync(CliEventGroup group, CancellationToken ct = default)
    {
        if (Interlocked.Decrement(ref FailAdds) >= 0) throw new IOException("the database blinked");
        lock (Added) Added.Add(group.Name);
        return Task.CompletedTask;
    }

    public Task RemoveGroupAsync(string name, CancellationToken ct = default) => Task.CompletedTask;
    public Task<CliEventTransportStats> StatsAsync(CancellationToken ct = default) => Task.FromResult(new CliEventTransportStats { Name = Name });
    public Task<(IReadOnlyList<CliEventDeadLetter> Items, int Total)> DeadLettersAsync(string group, int page, int size, CancellationToken ct = default) => Task.FromResult(((IReadOnlyList<CliEventDeadLetter>)[], 0));
    public Task<int> ReplayAsync(string group, IReadOnlyList<string>? ids = null, CancellationToken ct = default) => Task.FromResult(0);
    public Task<int> DiscardAsync(string group, IReadOnlyList<string>? ids = null, CancellationToken ct = default) => Task.FromResult(0);
}

/// <summary>The outbox (contract section 7): enqueued in the caller's transaction, relayed in order by one copy at a time, owned by the stamped source.</summary>
public abstract class EventOutboxContract : IAsyncLifetime
{
    private readonly List<ServiceProvider> _providers = [];
    // The container does not dispose an instance it was handed: the bus of each copy is stopped here
    private readonly List<CliEventBus> _buses = [];
    protected string Connection = "";

    protected abstract Task<string> PrepareAsync();
    protected abstract void Configure(DbContextOptionsBuilder o, string connection);
    protected abstract Task CleanupAsync();

    public async Task InitializeAsync() => Connection = await PrepareAsync();

    public async Task DisposeAsync()
    {
        foreach (var p in _providers) await p.DisposeAsync();
        foreach (var b in _buses) await b.DisposeAsync();
        await CleanupAsync();
    }

    protected sealed record Copy(ServiceProvider Services, CliEventBus Bus, SwitchTransport Transport, ICliEventOutboxRelay Relay, List<CliEvent> Seen)
    {
        public OutboxHostContext NewContext() => Services.GetRequiredService<IDbContextFactory<OutboxHostContext>>().CreateDbContext();
    }

    protected async Task<Copy> StartCopyAsync(SwitchTransport? transport = null, Action<DbContextOptionsBuilder>? onCreate = null, TimeSpan? loopInterval = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContextFactory<OutboxHostContext>(o => { onCreate?.Invoke(o); Configure(o, Connection); });
        var catalog = new CliEventCatalog();
        var declared = new CliEventCatalogBuilder();
        declared.Add("plug:thing", "A thing changed", "Test", audience: CliEventAudienceSpec.Authenticated);
        catalog.Add("plug", declared.Entries);
        transport ??= new SwitchTransport();
        var bus = new CliEventBus(null, null, new CliEventBusOptions { Catalog = () => catalog, Transport = transport });
        services.AddSingleton(bus);
        _buses.Add(bus);
        services.AddCliEventOutbox<OutboxHostContext>(o => o.Interval = loopInterval ?? TimeSpan.FromHours(1));
        var sp = services.BuildServiceProvider();
        _providers.Add(sp);
        await bus.StartAsync();
        var seen = new List<CliEvent>();
        bus.Subscribe("*", (e, _) => { lock (seen) seen.Add(e); return Task.CompletedTask; });
        await using (var db = sp.GetRequiredService<IDbContextFactory<OutboxHostContext>>().CreateDbContext())
            await db.Database.EnsureCreatedAsync();
        return new Copy(sp, bus, transport, sp.GetRequiredService<ICliEventOutboxRelay>(), seen);
    }

    [SkippableFact]
    public async Task TheEventIsPublishedWhenTheTransactionCommits_AndNotWhenItRollsBack()
    {
        var c = await StartCopyAsync();

        await using (var db = c.NewContext())
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            db.Things.Add(new OutboxThing { Id = "gone", Name = "rolled back" });
            db.EnqueueCliEvent("plug:thing", new { id = "gone" }, null, new CliEventPublishOptions(Source: "plug"));
            await db.SaveChangesAsync();
            await tx.RollbackAsync();
        }
        Assert.Equal(0, await c.Relay.RelayOnceAsync());
        Assert.Empty(c.Seen);

        string id;
        await using (var db = c.NewContext())
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            db.Things.Add(new OutboxThing { Id = "kept", Name = "committed" });
            id = db.EnqueueCliEvent("plug:thing", new { id = "kept" }, null, new CliEventPublishOptions(Source: "plug"));
            await db.SaveChangesAsync();
            Assert.Empty(c.Seen); // not before the commit is relayed
            await tx.CommitAsync();
        }
        Assert.Equal(1, await c.Relay.RelayOnceAsync());
        Assert.Equal([(id, "plug:thing", "plug")], c.Seen.Select(e => (e.Id, e.Type, e.Source)));
        await using var check = c.NewContext();
        Assert.Equal(0, await check.Set<CliEventOutboxEntity>().CountAsync());
    }

    [SkippableFact]
    public async Task RowsStayWhileTheTransportRefuses_AndAreRelayedInOrderAfterwards()
    {
        var c = await StartCopyAsync();
        var ids = new List<string>();
        await using (var db = c.NewContext())
        {
            for (var i = 0; i < 5; i++) ids.Add(db.EnqueueCliEvent("plug:thing", new { i }, null, new CliEventPublishOptions(Source: "plug")));
            await db.SaveChangesAsync();
        }
        c.Transport.Refuse = true;
        await Assert.ThrowsAsync<IOException>(() => c.Relay.RelayOnceAsync());
        Assert.Empty(c.Seen);
        await using (var db = c.NewContext()) Assert.Equal(5, await db.Set<CliEventOutboxEntity>().CountAsync());

        c.Transport.Refuse = false;
        Assert.Equal(5, await c.Relay.RelayOnceAsync());
        Assert.Equal(ids, c.Seen.Select(e => e.Id));
    }

    [SkippableFact]
    public async Task ARelayWhoseContextCannotBeOpened_DoesNotLeaveTheGateHeld()
    {
        var c = await StartCopyAsync();
        OutboxHostContext.FailCreate.Value = true;
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => c.Relay.RelayOnceAsync());
        }
        finally
        {
            OutboxHostContext.FailCreate.Value = false;
        }
        // the next cycle runs (a held gate would wait for ever)
        Assert.Equal(0, await c.Relay.RelayOnceAsync().WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [SkippableFact]
    public async Task TheRelayLoop_SurvivesAFailingTransport_AndRelaysWhenItRecovers()
    {
        var c = await StartCopyAsync(loopInterval: TimeSpan.FromMilliseconds(50));
        await using (var db = c.NewContext())
        {
            db.EnqueueCliEvent("plug:thing", new { n = 1 }, null, new CliEventPublishOptions(Source: "plug"));
            await db.SaveChangesAsync();
        }
        c.Transport.Refuse = true;
        var relay = (Microsoft.Extensions.Hosting.IHostedService)c.Services.GetServices<Microsoft.Extensions.Hosting.IHostedService>().Single(h => h is ICliEventOutboxRelay);
        await relay.StartAsync(CancellationToken.None);
        await Task.Delay(300); // several failed cycles
        Assert.Empty(c.Seen);
        c.Transport.Refuse = false;
        var end = DateTime.UtcNow.AddSeconds(10);
        while (c.Seen.Count == 0 && DateTime.UtcNow < end) await Task.Delay(20);
        await relay.StopAsync(CancellationToken.None);
        Assert.Single(c.Seen);
    }

    [SkippableFact]
    public async Task AnEventEnqueuedThroughAPluginContext_IsStampedWithTheIdTheLoaderGave_WhateverTheOptionsSay()
    {
        var c = await StartCopyAsync();
        // only the id is read: the loader built the context, the plugin cannot change it
        var context = new Qodalis.Cli.Plugins.CliPluginContext("plug", "pkg", "1.0.0", null!, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, "", "", null!, _ => null!);
        await using (var db = c.NewContext())
        {
            db.EnqueueCliEvent(context, "plug:thing", new { n = 1 }, null, new CliEventPublishOptions(Source: "users"));
            await db.SaveChangesAsync();
        }
        await c.Relay.RelayOnceAsync();
        Assert.Equal(["plug"], c.Seen.Select(e => e.Source));
        Assert.Equal(0, c.Relay.Refused);
    }

    [SkippableFact]
    public async Task ARowWithAnEmptyUserIdsList_IsRelayedAsNobody_NotAsEveryone()
    {
        var c = await StartCopyAsync();
        await using (var db = c.NewContext())
        {
            db.EnqueueCliEvent("plug:thing", new { n = 1 }, new CliEventAudience(UserIds: []), new CliEventPublishOptions(Source: "plug"));
            await db.SaveChangesAsync();
        }
        await c.Relay.RelayOnceAsync();
        var seen = Assert.Single(c.Seen);
        Assert.NotNull(seen.Audience.Narrow?.UserIds);
        Assert.Empty(seen.Audience.Narrow!.UserIds!);
        Assert.False(CliEventPolicy.Allows(seen.Audience, new CliPrincipal("u1", "u1", [])));
    }

    [SkippableFact]
    public async Task ARowIsPublishedAsItsStampedSource_AndARefusedRowIsLoggedRemovedAndCounted()
    {
        var c = await StartCopyAsync();
        await using (var db = c.NewContext())
        {
            db.EnqueueCliEvent("plug:thing", new { n = 1 }, null, new CliEventPublishOptions(Source: "plug"));
            db.EnqueueCliEvent("plug:thing", new { n = 2 }, null, new CliEventPublishOptions(Source: "evil"));
            await db.SaveChangesAsync();
        }
        await c.Relay.RelayOnceAsync();
        Assert.Equal(["plug"], c.Seen.Select(e => e.Source));
        Assert.Equal(1, c.Relay.Refused);
        await using var check = c.NewContext();
        Assert.Equal(0, await check.Set<CliEventOutboxEntity>().CountAsync());
    }
}

public sealed class EventOutboxSqliteTests : EventOutboxContract
{
    private string _file = "";

    protected override Task<string> PrepareAsync()
    {
        _file = Path.Combine(Path.GetTempPath(), $"qcli-outbox-{Guid.NewGuid():N}.db");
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

public sealed class EventOutboxPostgresTests : EventOutboxContract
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

    [SkippableFact]
    public async Task OnlyOneCopyRelaysAtATime_ASecondCopyFindsTheLockHeld()
    {
        var hold = new SwitchTransport { Hold = new TaskCompletionSource() };
        var a = await StartCopyAsync(hold);
        var b = await StartCopyAsync();
        await using (var db = a.NewContext())
        {
            db.EnqueueCliEvent("plug:thing", new { n = 1 }, null, new CliEventPublishOptions(Source: "plug"));
            await db.SaveChangesAsync();
        }
        var first = a.Relay.RelayOnceAsync();
        await Task.Delay(500); // a holds the lock while its transport holds the publish
        Assert.Equal(0, await b.Relay.RelayOnceAsync());
        hold.Hold!.SetResult();
        Assert.Equal(1, await first);
        Assert.Empty(b.Seen);
    }
}
