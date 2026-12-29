using Microsoft.EntityFrameworkCore;
using Qodalis.Server.Abstractions.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Databases.EfCore;

namespace Qodalis.Server.Plugin.Events.EfCore;

/// <summary>Keeps the server's events in a database through EF Core.</summary>
public static class EfCoreEventsExtensions
{
    /// <summary>
    /// Sets the database events transport with the plugin's own <see cref="EventsDbContext"/>. The tables are created on first use.
    /// </summary>
    /// <param name="builder">The CLI builder.</param>
    /// <param name="configure">Configures the context's options (the provider and its connection).</param>
    /// <param name="options">Table names, poll interval, retention and the timings of the transport.</param>
    public static QdBuilder AddEventsEfCore(this QdBuilder builder, Action<DbContextOptionsBuilder> configure, Action<EfCoreEventTransportOptions>? options = null)
    {
        var transportOptions = new EfCoreEventTransportOptions();
        options?.Invoke(transportOptions);
        var tables = QdEfTables.Resolve(transportOptions, EventsModelBuilderExtensions.TableBaseNames.ToDictionary(n => n, n => QdPreviousNames.FirstGenerationTable(n)));
        builder.Services.AddDbContextFactory<EventsDbContext>(o =>
        {
            configure(o);
            o.UseQdTables(tables);
        });
        builder.Services.AddSingleton<IQdEventTransport>(sp => new EfCoreEventTransport(sp.GetRequiredService<IDbContextFactory<EventsDbContext>>(), transportOptions));
        // The group rows are kept in the transport's own memory (the events never use the cache service): the plugin hands the Cache tab a function that reads their numbers
        builder.Services.AddHostedService(sp => new Qodalis.Server.Cache.QdLocalCacheRegistrar(sp.GetService<Qodalis.Server.Abstractions.Cache.IQdCache>(),
        [
            new Qodalis.Server.Abstractions.Cache.QdLocalCacheRegistration
            {
                Name = "events-database.groups", Title = "Event groups read from the database",
                Stats = () => { var (entries, hits, misses) = ((EfCoreEventTransport)sp.GetRequiredService<IQdEventTransport>()).GroupRowStats(); return new(entries, 0, hits, misses); },
            },
        ]));
        return builder.AddInstalledPlugin(typeof(EfCoreEventTransport).Assembly);
    }
}
