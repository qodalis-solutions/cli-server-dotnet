using Microsoft.EntityFrameworkCore;
using Qodalis.Server.Abstractions.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Plugin.Databases;
using Qodalis.Server.Plugin.Databases.EfCore;

namespace Qodalis.Server.Plugin.Events.EfCore;

/// <summary>
/// The model of the delayed events alone: the table of <see cref="ScheduledEventEntity"/> and nothing else, for a database that only holds delayed events (the databases plugin's
/// connection named by the RabbitMQ plugin's <c>scheduleDatabase</c>), so the events tables are not created there.
/// </summary>
public sealed class ScheduledOnlyEventsDbContext(DbContextOptions<EventsDbContext> options) : EventsDbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.Ignore<EventEntity>();
        modelBuilder.Ignore<EventGroupEntity>();
        modelBuilder.Ignore<EventDeliveryEntity>();
    }
}

/// <summary>The store of delayed events in a database of the databases plugin (contract 28.1), for a transport that has none of its own (RabbitMQ).</summary>
public static class EfCoreScheduledEvents
{
    private sealed class Factory(DbContextOptions<EventsDbContext> options) : IDbContextFactory<EventsDbContext>
    {
        public EventsDbContext CreateDbContext() => new ScheduledOnlyEventsDbContext(options);
    }

    /// <summary>
    /// The scheduled events store in the database called <paramref name="name"/> of the databases plugin (null: its default SQL connection); null when the plugin or the database is missing (<paramref name="problem"/> says which).
    /// The table is created on first use.
    /// </summary>
    public static IQdScheduledEventStore? ForDatabase(IServiceProvider services, string? name, out string? problem)
    {
        problem = null;
        if (services.GetService<QdDatabases>() is not { } databases) { problem = "the databases plugin is not installed"; return null; }
        if (databases.Database(name) is not { } runner) { problem = name == null ? "there is no default SQL connection" : $"the databases plugin has no database named {name}"; return null; }
        var tables = QdEfTables.Resolve(new EfCoreEventTransportOptions(), EventsModelBuilderExtensions.TableBaseNames.ToDictionary(n => n, n => QdPreviousNames.FirstGenerationTable(n)));
        var builder = new DbContextOptionsBuilder<EventsDbContext>();
        QdEfDialects.Use(builder, runner.Dialect, runner.ConnectionString);
        builder.UseQdTables(tables);
        var gate = new SemaphoreSlim(1, 1);
        var ready = false;
        async Task EnsureAsync(EventsDbContext db, CancellationToken ct)
        {
            if (ready) return;
            await gate.WaitAsync(ct);
            try
            {
                if (ready) return;
                await QdEfStoreSchema.EnsureAsync(db, new Dictionary<string, string>(), ct);
                await QdEfStoreSchema.RewriteOfficialNamesAsync(db, typeof(ScheduledEventEntity), nameof(ScheduledEventEntity.Source), ct);
                ready = true;
            }
            finally
            {
                gate.Release();
            }
        }
        return new EfCoreScheduledEventStore(new Factory(builder.Options), null, EnsureAsync, new SemaphoreSlim(1, 1));
    }
}
