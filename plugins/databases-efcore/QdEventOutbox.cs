using System.Data;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Services;

namespace Qodalis.Server.Plugin.Databases.EfCore;

/// <summary>A row of <c>QdEventOutbox</c>: an event written in the transaction of a change and not yet relayed (contract section 7).</summary>
public class QdEventOutboxEntity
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
public sealed class QdEventOutboxOptions
{
    /// <summary>How often rows are relayed.</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Rows relayed per cycle.</summary>
    public int Batch { get; set; } = 100;

    /// <summary>The database's name in the lock key <c>qd-outbox:&lt;database&gt;</c> (default <c>default</c>).</summary>
    public string Database { get; set; } = "default";

    /// <summary>Creates the outbox table when it does not exist (turn off when the host's migrations create it).</summary>
    public bool EnsureCreated { get; set; } = true;

    /// <summary>
    /// The host's own migrations own the schema: the <c>QcliEventOutbox</c> table of 3.0.0 is not renamed to <c>QdEventOutbox</c> here (the host renames it in its
    /// migration). Not needed with <see cref="EnsureCreated"/> off, which does the same.
    /// </summary>
    public bool OwnsSchema { get; set; }

    /// <summary>The table's name (default <c>QdEventOutbox</c>); give <c>ApplyQdEventOutbox</c> the same.</summary>
    public string Table { get; set; } = "QdEventOutbox";

    public string? Schema { get; set; }
}

/// <summary>The outbox on a host's <see cref="DbContext"/>: <c>modelBuilder.AddQdEventOutbox()</c>, <c>db.EnqueueQdEvent(...)</c>, <c>services.AddQdEventOutbox&lt;TContext&gt;()</c>.</summary>
public static class QdEventOutboxExtensions
{
    /// <summary>The migration source name of the outbox table (the databases page shows it).</summary>
    public const string MigrationSource = "qd-events-outbox";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static long _lastStamp;

    /// <summary>Adds the <c>QdEventOutbox</c> table to the model.</summary>
    public static ModelBuilder AddQdEventOutbox(this ModelBuilder modelBuilder, string table = "QdEventOutbox", string? schema = null)
    {
        modelBuilder.Entity<QdEventOutboxEntity>(e =>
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
        return QdEventWire.FormatTime(DateTimeOffset.FromUnixTimeMilliseconds(now).UtcDateTime);
    }

    /// <summary>
    /// Writes an event in the context's current unit of work: the row is saved by the caller's <c>SaveChanges</c> (in the transaction of the change) and
    /// goes with a rollback. The relay publishes it as <c>options.Source</c> (default <c>core</c>): whoever enqueues names the source it publishes as, and the bus
    /// checks ownership against it when the row is relayed. Answers the event id.
    /// </summary>
    /// <summary>
    /// <see cref="EnqueueQdEvent(DbContext, string, object?, QdEventAudience?, QdEventPublishOptions?)"/> for a plugin: the row is stamped with the id the LOADER
    /// gave the plugin (<see cref="Qodalis.Server.Plugins.QdPluginContext.PluginId"/>), whatever <c>options.Source</c> says, so a plugin cannot enqueue as another one.
    /// </summary>
    public static string EnqueueQdEvent(this DbContext db, Qodalis.Server.Plugins.QdPluginContext plugin, string type, object? data = null, QdEventAudience? audience = null, QdEventPublishOptions? options = null, TimeSpan? delay = null) =>
        db.EnqueueQdEvent(type, data, audience, (options ?? new QdEventPublishOptions()) with { Source = plugin.PluginId }, delay);

    /// <param name="delay">Deliver the event after this long (at most 7 days). The outbox stores the absolute time (<c>NotBefore</c>, computed here), so an outage of the relay does not push the event later: a row relayed
    /// after its time is published at once; before it, the event waits in the scheduled events store (contract 28.1). Not with <c>options.NotBefore</c>.</param>
    public static string EnqueueQdEvent(this DbContext db, string type, object? data = null, QdEventAudience? audience = null, QdEventPublishOptions? options = null, TimeSpan? delay = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        var id = options?.Id ?? Guid.NewGuid().ToString();
        var rest = (options ?? new QdEventPublishOptions()) with { Id = null };
        if (delay != null && rest.NotBefore != null) throw new ArgumentException("give a notBefore or a delay, not both");
        // The absolute time and the time it was asked for are fixed now, in the caller's transaction
        var now = DateTimeOffset.UtcNow;
        var due = delay != null ? now + delay : rest.NotBefore;
        if (due - now > QdScheduledEvents.MaxDelay) throw new ArgumentException("an event can be delayed by at most 7 days");
        if (delay is { } d && d < TimeSpan.Zero) throw new ArgumentException("the delay is 0 or more");
        rest = due > now ? rest with { NotBefore = due, RequestedAt = QdScheduledEvents.Iso(now) } : rest with { NotBefore = null };
        var dataJson = JsonSerializer.Serialize(data ?? new { }, Json);
        // What the relay would refuse for good later is refused now, in the caller's transaction (section 32)
        if (due > now)
        {
            if (System.Text.Encoding.UTF8.GetByteCount(dataJson) > QdScheduledEvents.MaxDataBytes)
                throw new QdEventScheduleException(400, "invalid_event", $"the data of a delayed event is at most {QdScheduledEvents.MaxDataBytes / 1024} KB");
            // The bus of the application (when the context was made by its container) knows whether its transport can hold a delayed event
            if (db.GetInfrastructure().GetService<IDbContextOptions>()?.FindExtension<CoreOptionsExtension>()?.ApplicationServiceProvider?.GetService<QdEventBus>() is { } bus)
                bus.EnsureCanDelay(dataJson);
        }
        db.Set<QdEventOutboxEntity>().Add(new QdEventOutboxEntity
        {
            Id = id,
            Type = type,
            DataJson = dataJson,
            AudienceJson = QdEventWire.AudienceToJson(audience ?? QdEventAudience.Everyone).ToJsonString(),
            OptionsJson = JsonSerializer.Serialize(rest, Json),
            CreatedAt = Stamp(),
        });
        return id;
    }

    /// <summary>Starts the relay of the outbox in <typeparamref name="TContext"/>: one copy at a time per database, rows published in order, then deleted.</summary>
    public static IServiceCollection AddQdEventOutbox<TContext>(this IServiceCollection services, Action<QdEventOutboxOptions>? configure = null) where TContext : DbContext
    {
        var options = new QdEventOutboxOptions();
        configure?.Invoke(options);
        services.AddSingleton(options);
        services.AddSingleton<QdEventOutboxRelay<TContext>>();
        services.AddSingleton<IQdEventOutboxRelay>(sp => sp.GetRequiredService<QdEventOutboxRelay<TContext>>());
        services.AddHostedService(sp => sp.GetRequiredService<QdEventOutboxRelay<TContext>>());
        services.AddSingleton<Qodalis.Server.Abstractions.Events.IQdCopyRuns>(sp => new OutboxCopyRuns<TContext>(sp.GetRequiredService<QdEventOutboxRelay<TContext>>()));
        return services;
    }
}

/// <summary>What a test or a Console page needs from a running relay.</summary>
public interface IQdEventOutboxRelay
{
    /// <summary>Rows removed since the start because the bus refused them for good (the stamped source does not own the type, a limit, too many hops).</summary>
    int Refused { get; }

    /// <summary>One cycle now; answers how many rows were relayed (0 when another copy holds the lock).</summary>
    Task<int> RelayOnceAsync(CancellationToken ct = default);
}

/// <summary>The relay: reads up to <see cref="QdEventOutboxOptions.Batch"/> rows in <c>CreatedAt</c> order every second and publishes them durably (the transport first).</summary>
public sealed class QdEventOutboxRelay<TContext>(IServiceProvider services, QdEventOutboxOptions options, ILogger<QdEventOutboxRelay<TContext>>? logger = null) : BackgroundService, IQdEventOutboxRelay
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
                    logger?.LogWarning("event outbox relay: {Type}: {Message}", ex.GetType().Name, Qodalis.Server.Secrets.QdLogSafe.Message(ex));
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
            var entity = db.Model.FindEntityType(typeof(QdEventOutboxEntity)) ?? throw new InvalidOperationException("the model has no outbox table: call modelBuilder.AddQdEventOutbox()");
            var table = entity.GetTableName()!;
            var schema = entity.GetSchema();
            await WithSessionAsync(db, ct, async s =>
            {
                // The outbox of 3.0.0 (QcliEventOutbox), when this process creates the table; a host whose migrations create it renames it there
                if (table.StartsWith(QdTableNames.DefaultPrefix, StringComparison.Ordinal) && !options.OwnsSchema)
                    await RenamePreviousAsync(s, QdPreviousNames.Table(table[QdTableNames.DefaultPrefix.Length..]), table, schema);
                if (await Qodalis.Server.Plugin.Databases.QdSqlSchema.TableExistsAsync(s, table, schema)) return;
                var d = s.Dialect;
                string Q(string n) => Qodalis.Server.Plugin.Databases.QdSqlSchema.QuoteIdent(d, n);
                var (key, longText, time) = d switch
                {
                    "postgres" => ("varchar(200)", "text", "varchar(30)"),
                    "mysql" => ("varchar(200)", "longtext", "varchar(30)"),
                    "mssql" => ("nvarchar(200)", "nvarchar(max)", "varchar(30)"),
                    _ => ("TEXT", "TEXT", "TEXT"),
                };
                var qt = Qodalis.Server.Plugin.Databases.QdSqlSchema.QuoteTable(d, table, schema);
                await s.ExecuteAsync($"CREATE TABLE {qt} ({Q("Id")} {key} NOT NULL, {Q("Type")} {key} NOT NULL, {Q("DataJson")} {longText} NOT NULL, {Q("AudienceJson")} {longText} NOT NULL, " +
                                     $"{Q("OptionsJson")} {longText} NOT NULL, {Q("CreatedAt")} {time} NOT NULL, CONSTRAINT {Q("PK_" + table)} PRIMARY KEY ({Q("Id")}))");
                await s.ExecuteAsync($"CREATE INDEX {Q("IX_" + table + "_CreatedAt")} ON {qt} ({Q("CreatedAt")})");
            });
        }
        _ready = true;
    }

    /// <summary>Renames the outbox table of 3.0.0 with its index; both tables existing is an error naming both.</summary>
    private static async Task RenamePreviousAsync(Qodalis.Server.Plugin.Databases.QdSqlSession s, string previous, string table, string? schema)
    {
        if (!await Qodalis.Server.Plugin.Databases.QdSqlSchema.TableExistsAsync(s, previous, schema)) return;
        if (await Qodalis.Server.Plugin.Databases.QdSqlSchema.TableExistsAsync(s, table, schema))
            throw new Qodalis.Server.Upgrade.QdUpgradeException($"both {previous} (3.0.0) and {table} exist: the server will not merge them. Drop or rename one of them and start again");
        await Qodalis.Server.Plugin.Databases.QdSqlSchema.AdoptLegacyTableAsync(s, previous, table, null, schema);
        var d = s.Dialect;
        string Q(string n) => Qodalis.Server.Plugin.Databases.QdSqlSchema.QuoteIdent(d, n);
        var (oldIndex, newIndex) = ("IX_" + previous + "_CreatedAt", "IX_" + table + "_CreatedAt");
        try
        {
            switch (d)
            {
                case Qodalis.Server.Plugin.Databases.QdSqlDialects.Postgres:
                    await s.ExecuteAsync($"ALTER INDEX IF EXISTS {Qodalis.Server.Plugin.Databases.QdSqlSchema.QuoteTable(d, oldIndex, schema)} RENAME TO {Q(newIndex)}");
                    await s.ExecuteAsync($"ALTER TABLE {Qodalis.Server.Plugin.Databases.QdSqlSchema.QuoteTable(d, table, schema)} RENAME CONSTRAINT {Q("PK_" + previous)} TO {Q("PK_" + table)}");
                    break;
                case Qodalis.Server.Plugin.Databases.QdSqlDialects.SqlServer:
                    var prefix = schema != null ? schema + "." : "";
                    await s.ExecuteAsync("EXEC sp_rename ?, ?, 'INDEX'", $"{prefix}{table}.{oldIndex}", newIndex);
                    await s.ExecuteAsync("EXEC sp_rename ?, ?, 'OBJECT'", prefix + "PK_" + previous, "PK_" + table);
                    break;
                case Qodalis.Server.Plugin.Databases.QdSqlDialects.MySql:
                    await s.ExecuteAsync($"ALTER TABLE {Q(table)} RENAME INDEX {Q(oldIndex)} TO {Q(newIndex)}");
                    break;
                default:
                    // SQLite cannot rename an index: made again under the new name
                    await s.ExecuteAsync($"DROP INDEX IF EXISTS {Q(oldIndex)}");
                    await s.ExecuteAsync($"CREATE INDEX IF NOT EXISTS {Q(newIndex)} ON {Qodalis.Server.Plugin.Databases.QdSqlSchema.QuoteTable(d, table, schema)} ({Q("CreatedAt")})");
                    break;
            }
        }
        catch (System.Data.Common.DbException)
        {
            // A name the old table did not have: nothing to rename
        }
    }

    private static async Task WithSessionAsync(TContext db, CancellationToken ct, Func<Qodalis.Server.Plugin.Databases.QdSqlSession, Task> work)
    {
        var connection = db.Database.GetDbConnection();
        var opened = connection.State != ConnectionState.Open;
        if (opened) await db.Database.OpenConnectionAsync(ct);
        try
        {
            var session = new Qodalis.Server.Plugin.Databases.QdSqlSession(connection, Qodalis.Server.Plugin.Databases.QdSqlDialects.Of(connection), db.GetInfrastructure(), ct)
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
            var bus = services.GetRequiredService<QdEventBus>();
            var key = $"qd-outbox:{options.Database}";
            var dialect = Qodalis.Server.Plugin.Databases.QdSqlDialects.Of(db.Database.GetDbConnection());
            // SQLite has one writer per file and needs no lock. Elsewhere the lock is a session lock: the connection is kept open while relaying
            if (dialect == Qodalis.Server.Plugin.Databases.QdSqlDialects.Sqlite) return await RelayRowsAsync(db, bus, ct);
            var connection = db.Database.GetDbConnection();
            await db.Database.OpenConnectionAsync(ct);
            try
            {
                var session = new Qodalis.Server.Plugin.Databases.QdSqlSession(connection, dialect, db.GetInfrastructure(), ct);
                if (!await Qodalis.Server.Plugin.Databases.QdSqlSchema.AcquireLockAsync(session, key, false)) return 0;
                try
                {
                    return await RelayRowsAsync(db, bus, ct);
                }
                finally
                {
                    try
                    {
                        await Qodalis.Server.Plugin.Databases.QdSqlSchema.ReleaseLockAsync(session, key);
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

    private async Task<int> RelayRowsAsync(TContext db, QdEventBus bus, CancellationToken ct)
    {
        // Rows that met a full store wait a minute before they are tried again, so a head of such rows does not fill every batch
        var now = Environment.TickCount64;
        foreach (var id in _busy.Where(b => b.Value <= now).Select(b => b.Key).ToList()) _busy.Remove(id);
        var waiting = _busy.Keys.ToList();
        var rows = await db.Set<QdEventOutboxEntity>().Where(r => !waiting.Contains(r.Id)).OrderBy(r => r.CreatedAt).ThenBy(r => r.Id).Take(Math.Max(1, options.Batch)).ToListAsync(ct);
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
                    var audience = QdEventWire.AudienceFromJson(JsonNode.Parse(row.AudienceJson) as JsonObject ?? []);
                    var stamped = JsonSerializer.Deserialize<QdEventPublishOptions>(row.OptionsJson, new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? new QdEventPublishOptions();
                    await bus.PublishDurableAsync(row.Type, data, audience, stamped with { Id = row.Id }, ct);
                    done.Add(row.Id);
                }
                catch (QdEventScheduleException ex) when (ex.Busy)
                {
                    // The store of delayed events is full: the row stays for a later cycle and the rows behind it go on (their order against this one is not kept)
                    if (!_busyLogged) logger?.LogWarning("outbox event {Type} ({Id}) waits: {Message}", row.Type, row.Id, Qodalis.Server.Secrets.QdLogSafe.Message(ex));
                    _busyLogged = true;
                    skipped = true;
                    _busy[row.Id] = Environment.TickCount64 + 60_000;
                }
                catch (Exception ex) when (ex is QdEventRefusedException or QdEventScheduleException { Refused: true })
                {
                    // Refused for good (the stamped source does not own the type, a limit, too many hops): kept, it would block the relay for ever
                    Interlocked.Increment(ref _refused);
                    logger?.LogWarning("outbox event {Type} ({Id}) was removed: {Message}", row.Type, row.Id, Qodalis.Server.Secrets.QdLogSafe.Message(ex));
                    done.Add(row.Id);
                }
                // Any other failure (the transport refuses): the row and the rows after it stay, in order
            }
        }
        finally
        {
            if (done.Count > 0) await db.Set<QdEventOutboxEntity>().Where(r => done.Contains(r.Id)).ExecuteDeleteAsync(CancellationToken.None);
        }
        if (!skipped) _busyLogged = false;
        return done.Count;
    }
}

/// <summary>Tells the heartbeat whether this copy relays the outbox.</summary>
internal sealed class OutboxCopyRuns<TContext>(QdEventOutboxRelay<TContext> relay) : Qodalis.Server.Abstractions.Events.IQdCopyRuns where TContext : DbContext
{
    public bool? Outbox => relay.IsRunning;
}
