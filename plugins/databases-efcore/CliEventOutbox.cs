using System.Data;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Services;

namespace Qodalis.Cli.Plugin.Databases.EfCore;

/// <summary>A row of <c>QcliEventOutbox</c>: an event written in the transaction of a change and not yet relayed (contract section 7).</summary>
public class CliEventOutboxEntity
{
    public string Id { get; set; } = "";
    public string Type { get; set; } = "";
    public string DataJson { get; set; } = "{}";
    public string AudienceJson { get; set; } = "{}";

    /// <summary>The envelope fields and the <c>source</c> the enqueuer stamped; the relay publishes the row as that source.</summary>
    public string OptionsJson { get; set; } = "{}";

    public string CreatedAt { get; set; } = "";
}

/// <summary>Options of the outbox relay.</summary>
public sealed class CliEventOutboxOptions
{
    /// <summary>How often rows are relayed.</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Rows relayed per cycle.</summary>
    public int Batch { get; set; } = 100;

    /// <summary>The database's name in the lock key <c>qcli-outbox:&lt;database&gt;</c> (default <c>default</c>).</summary>
    public string Database { get; set; } = "default";

    /// <summary>Creates the outbox table when it does not exist (turn off when the host's migrations create it).</summary>
    public bool EnsureCreated { get; set; } = true;

    /// <summary>The table's name (default <c>QcliEventOutbox</c>); give <c>ApplyCliEventOutbox</c> the same.</summary>
    public string Table { get; set; } = "QcliEventOutbox";

    public string? Schema { get; set; }
}

/// <summary>The outbox on a host's <see cref="DbContext"/>: <c>modelBuilder.AddCliEventOutbox()</c>, <c>db.EnqueueCliEvent(...)</c>, <c>services.AddCliEventOutbox&lt;TContext&gt;()</c>.</summary>
public static class CliEventOutboxExtensions
{
    /// <summary>The migration source name of the outbox table (the databases page shows it).</summary>
    public const string MigrationSource = "qcli-events-outbox";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static long _lastStamp;

    /// <summary>Adds the <c>QcliEventOutbox</c> table to the model.</summary>
    public static ModelBuilder AddCliEventOutbox(this ModelBuilder modelBuilder, string table = "QcliEventOutbox", string? schema = null)
    {
        modelBuilder.Entity<CliEventOutboxEntity>(e =>
        {
            e.ToTable(table, schema);
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.CreatedAt);
            e.Property(x => x.Id).HasMaxLength(200);
            e.Property(x => x.Type).HasMaxLength(200);
            e.Property(x => x.CreatedAt).HasMaxLength(30);
        });
        return modelBuilder;
    }

    /// <summary>ISO times that never repeat inside this process, so rows enqueued in one millisecond keep their order.</summary>
    private static string Stamp()
    {
        long now, last;
        do
        {
            last = Interlocked.Read(ref _lastStamp);
            now = Math.Max(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), last + 1);
        } while (Interlocked.CompareExchange(ref _lastStamp, now, last) != last);
        return CliEventWire.FormatTime(DateTimeOffset.FromUnixTimeMilliseconds(now).UtcDateTime);
    }

    /// <summary>
    /// Writes an event in the context's current unit of work: the row is saved by the caller's <c>SaveChanges</c> (in the transaction of the change) and
    /// goes with a rollback. The relay publishes it as <c>options.Source</c> (default <c>core</c>): whoever enqueues names the source it publishes as, and the bus
    /// checks ownership against it when the row is relayed. Answers the event id.
    /// </summary>
    /// <summary>
    /// <see cref="EnqueueCliEvent(DbContext, string, object?, CliEventAudience?, CliEventPublishOptions?)"/> for a plugin: the row is stamped with the id the LOADER
    /// gave the plugin (<see cref="Qodalis.Cli.Plugins.CliPluginContext.PluginId"/>), whatever <c>options.Source</c> says, so a plugin cannot enqueue as another one.
    /// </summary>
    public static string EnqueueCliEvent(this DbContext db, Qodalis.Cli.Plugins.CliPluginContext plugin, string type, object? data = null, CliEventAudience? audience = null, CliEventPublishOptions? options = null, TimeSpan? delay = null) =>
        db.EnqueueCliEvent(type, data, audience, (options ?? new CliEventPublishOptions()) with { Source = plugin.PluginId }, delay);

    /// <param name="delay">Deliver the event after this long (at most 7 days). The outbox stores the absolute time (<c>NotBefore</c>, computed here), so an outage of the relay does not push the event later: a row relayed
    /// after its time is published at once; before it, the event waits in the scheduled events store (contract 28.1). Not with <c>options.NotBefore</c>.</param>
    public static string EnqueueCliEvent(this DbContext db, string type, object? data = null, CliEventAudience? audience = null, CliEventPublishOptions? options = null, TimeSpan? delay = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        var id = options?.Id ?? Guid.NewGuid().ToString();
        var rest = (options ?? new CliEventPublishOptions()) with { Id = null };
        if (delay != null && rest.NotBefore != null) throw new ArgumentException("give a notBefore or a delay, not both");
        // The absolute time and the time it was asked for are fixed now, in the caller's transaction
        var now = DateTimeOffset.UtcNow;
        var due = delay != null ? now + delay : rest.NotBefore;
        if (due - now > CliScheduledEvents.MaxDelay) throw new ArgumentException("an event can be delayed by at most 7 days");
        if (delay is { } d && d < TimeSpan.Zero) throw new ArgumentException("the delay is 0 or more");
        rest = due > now ? rest with { NotBefore = due, RequestedAt = CliScheduledEvents.Iso(now) } : rest with { NotBefore = null };
        var dataJson = JsonSerializer.Serialize(data ?? new { }, Json);
        // What the relay would refuse for good later is refused now, in the caller's transaction (section 32)
        if (due > now)
        {
            if (System.Text.Encoding.UTF8.GetByteCount(dataJson) > CliScheduledEvents.MaxDataBytes)
                throw new CliEventScheduleException(400, "invalid_event", $"the data of a delayed event is at most {CliScheduledEvents.MaxDataBytes / 1024} KB");
            // The bus of the application (when the context was made by its container) knows whether its transport can hold a delayed event
            if (db.GetInfrastructure().GetService<IDbContextOptions>()?.FindExtension<CoreOptionsExtension>()?.ApplicationServiceProvider?.GetService<CliEventBus>() is { } bus)
                bus.EnsureCanDelay(dataJson);
        }
        db.Set<CliEventOutboxEntity>().Add(new CliEventOutboxEntity
        {
            Id = id,
            Type = type,
            DataJson = dataJson,
            AudienceJson = CliEventWire.AudienceToJson(audience ?? CliEventAudience.Everyone).ToJsonString(),
            OptionsJson = JsonSerializer.Serialize(rest, Json),
            CreatedAt = Stamp(),
        });
        return id;
    }

    /// <summary>Starts the relay of the outbox in <typeparamref name="TContext"/>: one copy at a time per database, rows published in order, then deleted.</summary>
    public static IServiceCollection AddCliEventOutbox<TContext>(this IServiceCollection services, Action<CliEventOutboxOptions>? configure = null) where TContext : DbContext
    {
        var options = new CliEventOutboxOptions();
        configure?.Invoke(options);
        services.AddSingleton(options);
        services.AddSingleton<CliEventOutboxRelay<TContext>>();
        services.AddSingleton<ICliEventOutboxRelay>(sp => sp.GetRequiredService<CliEventOutboxRelay<TContext>>());
        services.AddHostedService(sp => sp.GetRequiredService<CliEventOutboxRelay<TContext>>());
        services.AddSingleton<Qodalis.Cli.Abstractions.Events.ICliCopyRuns>(sp => new OutboxCopyRuns<TContext>(sp.GetRequiredService<CliEventOutboxRelay<TContext>>()));
        return services;
    }
}

/// <summary>What a test or a Console page needs from a running relay.</summary>
public interface ICliEventOutboxRelay
{
    /// <summary>Rows removed since the start because the bus refused them for good (the stamped source does not own the type, a limit, too many hops).</summary>
    int Refused { get; }

    /// <summary>One cycle now; answers how many rows were relayed (0 when another copy holds the lock).</summary>
    Task<int> RelayOnceAsync(CancellationToken ct = default);
}

/// <summary>The relay: reads up to <see cref="CliEventOutboxOptions.Batch"/> rows in <c>CreatedAt</c> order every second and publishes them durably (the transport first).</summary>
public sealed class CliEventOutboxRelay<TContext>(IServiceProvider services, CliEventOutboxOptions options, ILogger<CliEventOutboxRelay<TContext>>? logger = null) : BackgroundService, ICliEventOutboxRelay
    where TContext : DbContext
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile bool _ready;
    private int _refused;
    private bool _busyLogged;
    private readonly Dictionary<string, long> _busy = [];

    public int Refused => Volatile.Read(ref _refused);

    /// <summary>Whether this copy runs the relay now (started and not finished): what its heartbeat says (contract 29.1).</summary>
    public bool IsRunning => ExecuteTask is { IsCompleted: false };

    private async Task<(TContext Db, IAsyncDisposable? Scope)> OpenAsync()
    {
        if (services.GetService<IDbContextFactory<TContext>>() is { } factory) return (await factory.CreateDbContextAsync(), null);
        var scope = services.CreateAsyncScope();
        return (scope.ServiceProvider.GetRequiredService<TContext>(), scope);
    }

    private static async ValueTask CloseAsync(TContext db, IAsyncDisposable? scope)
    {
        if (scope != null) await scope.DisposeAsync();
        else await db.DisposeAsync();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(options.Interval);
        try
        {
            do
            {
                try
                {
                    await RelayOnceAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger?.LogWarning("event outbox relay: {Type}: {Message}", ex.GetType().Name, Qodalis.Cli.Secrets.CliLogSafe.Message(ex));
                }
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task EnsureTableAsync(TContext db, CancellationToken ct)
    {
        if (_ready) return;
        if (options.EnsureCreated)
        {
            var entity = db.Model.FindEntityType(typeof(CliEventOutboxEntity)) ?? throw new InvalidOperationException("the model has no outbox table: call modelBuilder.AddCliEventOutbox()");
            var table = entity.GetTableName()!;
            var schema = entity.GetSchema();
            await WithSessionAsync(db, ct, async s =>
            {
                if (await Qodalis.Cli.Plugin.Databases.CliSqlSchema.TableExistsAsync(s, table, schema)) return;
                var d = s.Dialect;
                string Q(string n) => Qodalis.Cli.Plugin.Databases.CliSqlSchema.QuoteIdent(d, n);
                var (key, longText, time) = d switch
                {
                    "postgres" => ("varchar(200)", "text", "varchar(30)"),
                    "mysql" => ("varchar(200)", "longtext", "varchar(30)"),
                    "mssql" => ("nvarchar(200)", "nvarchar(max)", "varchar(30)"),
                    _ => ("TEXT", "TEXT", "TEXT"),
                };
                var qt = Qodalis.Cli.Plugin.Databases.CliSqlSchema.QuoteTable(d, table, schema);
                await s.ExecuteAsync($"CREATE TABLE {qt} ({Q("Id")} {key} NOT NULL, {Q("Type")} {key} NOT NULL, {Q("DataJson")} {longText} NOT NULL, {Q("AudienceJson")} {longText} NOT NULL, " +
                                     $"{Q("OptionsJson")} {longText} NOT NULL, {Q("CreatedAt")} {time} NOT NULL, CONSTRAINT {Q("PK_" + table)} PRIMARY KEY ({Q("Id")}))");
                await s.ExecuteAsync($"CREATE INDEX {Q("IX_" + table + "_CreatedAt")} ON {qt} ({Q("CreatedAt")})");
            });
        }
        _ready = true;
    }

    private static async Task WithSessionAsync(TContext db, CancellationToken ct, Func<Qodalis.Cli.Plugin.Databases.CliSqlSession, Task> work)
    {
        var connection = db.Database.GetDbConnection();
        var opened = connection.State != ConnectionState.Open;
        if (opened) await db.Database.OpenConnectionAsync(ct);
        try
        {
            var session = new Qodalis.Cli.Plugin.Databases.CliSqlSession(connection, Qodalis.Cli.Plugin.Databases.CliSqlDialects.Of(connection), db.GetInfrastructure(), ct)
            {
                Transaction = db.Database.CurrentTransaction?.GetDbTransaction(),
            };
            await work(session);
        }
        finally
        {
            if (opened) await db.Database.CloseConnectionAsync();
        }
    }

    /// <inheritdoc />
    public async Task<int> RelayOnceAsync(CancellationToken ct = default)
    {
        // One cycle at a time in this process
        await _gate.WaitAsync(ct);
        TContext? db = null;
        IAsyncDisposable? scope = null;
        try
        {
            // Opening the context is inside the try: a failure here must not leave the gate held
            (db, scope) = await OpenAsync();
            db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;
            await EnsureTableAsync(db, ct);
            var bus = services.GetRequiredService<CliEventBus>();
            var key = $"qcli-outbox:{options.Database}";
            var dialect = Qodalis.Cli.Plugin.Databases.CliSqlDialects.Of(db.Database.GetDbConnection());
            // SQLite has one writer per file and needs no lock. Elsewhere the lock is a session lock: the connection is kept open while relaying
            if (dialect == Qodalis.Cli.Plugin.Databases.CliSqlDialects.Sqlite) return await RelayRowsAsync(db, bus, ct);
            var connection = db.Database.GetDbConnection();
            await db.Database.OpenConnectionAsync(ct);
            try
            {
                var session = new Qodalis.Cli.Plugin.Databases.CliSqlSession(connection, dialect, db.GetInfrastructure(), ct);
                if (!await Qodalis.Cli.Plugin.Databases.CliSqlSchema.AcquireLockAsync(session, key, false)) return 0;
                try
                {
                    return await RelayRowsAsync(db, bus, ct);
                }
                finally
                {
                    try
                    {
                        await Qodalis.Cli.Plugin.Databases.CliSqlSchema.ReleaseLockAsync(session, key);
                    }
                    catch (Exception)
                    {
                        // the lock goes with the connection
                    }
                }
            }
            finally
            {
                await db.Database.CloseConnectionAsync();
            }
        }
        finally
        {
            if (db != null) await CloseAsync(db, scope);
            _gate.Release();
        }
    }

    private async Task<int> RelayRowsAsync(TContext db, CliEventBus bus, CancellationToken ct)
    {
        // Rows that met a full store wait a minute before they are tried again, so a head of such rows does not fill every batch
        var now = Environment.TickCount64;
        foreach (var id in _busy.Where(b => b.Value <= now).Select(b => b.Key).ToList()) _busy.Remove(id);
        var waiting = _busy.Keys.ToList();
        var rows = await db.Set<CliEventOutboxEntity>().Where(r => !waiting.Contains(r.Id)).OrderBy(r => r.CreatedAt).ThenBy(r => r.Id).Take(Math.Max(1, options.Batch)).ToListAsync(ct);
        if (rows.Count == 0) return 0;
        var done = new List<string>();
        var skipped = false;
        try
        {
            foreach (var row in rows)
            {
                try
                {
                    var data = JsonNode.Parse(row.DataJson) as JsonObject ?? [];
                    var audience = CliEventWire.AudienceFromJson(JsonNode.Parse(row.AudienceJson) as JsonObject ?? []);
                    var stamped = JsonSerializer.Deserialize<CliEventPublishOptions>(row.OptionsJson, new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? new CliEventPublishOptions();
                    await bus.PublishDurableAsync(row.Type, data, audience, stamped with { Id = row.Id }, ct);
                    done.Add(row.Id);
                }
                catch (CliEventScheduleException ex) when (ex.Busy)
                {
                    // The store of delayed events is full: the row stays for a later cycle and the rows behind it go on (their order against this one is not kept)
                    if (!_busyLogged) logger?.LogWarning("outbox event {Type} ({Id}) waits: {Message}", row.Type, row.Id, Qodalis.Cli.Secrets.CliLogSafe.Message(ex));
                    _busyLogged = true;
                    skipped = true;
                    _busy[row.Id] = Environment.TickCount64 + 60_000;
                }
                catch (Exception ex) when (ex is CliEventRefusedException or CliEventScheduleException { Refused: true })
                {
                    // Refused for good (the stamped source does not own the type, a limit, too many hops): kept, it would block the relay for ever
                    Interlocked.Increment(ref _refused);
                    logger?.LogWarning("outbox event {Type} ({Id}) was removed: {Message}", row.Type, row.Id, Qodalis.Cli.Secrets.CliLogSafe.Message(ex));
                    done.Add(row.Id);
                }
                // Any other failure (the transport refuses): the row and the rows after it stay, in order
            }
        }
        finally
        {
            if (done.Count > 0) await db.Set<CliEventOutboxEntity>().Where(r => done.Contains(r.Id)).ExecuteDeleteAsync(CancellationToken.None);
        }
        if (!skipped) _busyLogged = false;
        return done.Count;
    }
}

/// <summary>Tells the heartbeat whether this copy relays the outbox.</summary>
internal sealed class OutboxCopyRuns<TContext>(CliEventOutboxRelay<TContext> relay) : Qodalis.Cli.Abstractions.Events.ICliCopyRuns where TContext : DbContext
{
    public bool? Outbox => relay.IsRunning;
}
