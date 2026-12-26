using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Plugin.Databases.EfCore;

namespace Qodalis.Cli.Plugin.Events.EfCore;

/// <summary>Keeps the server's events in a database through EF Core.</summary>
public static class EfCoreEventsExtensions
{
    /// <summary>
    /// Sets the database events transport with the plugin's own <see cref="EventsDbContext"/>. The tables are created on first use.
    /// </summary>
    /// <param name="builder">The CLI builder.</param>
    /// <param name="configure">Configures the context's options (the provider and its connection).</param>
    /// <param name="options">Table names, poll interval, retention and the timings of the transport.</param>
    public static CliBuilder AddEventsEfCore(this CliBuilder builder, Action<DbContextOptionsBuilder> configure, Action<EfCoreEventTransportOptions>? options = null)
    {
        var transportOptions = new EfCoreEventTransportOptions();
        options?.Invoke(transportOptions);
        var tables = QcliEfTables.Resolve(transportOptions, EventsModelBuilderExtensions.TableBaseNames.ToDictionary(n => n, n => "qcli_" + n));
        builder.Services.AddDbContextFactory<EventsDbContext>(o =>
        {
            configure(o);
            o.UseQcliTables(tables);
        });
        builder.Services.AddSingleton<ICliEventTransport>(sp => new EfCoreEventTransport(sp.GetRequiredService<IDbContextFactory<EventsDbContext>>(), transportOptions));
        // The group rows are kept in the transport's own memory (the events never use the cache service): the plugin hands the Cache tab a function that reads their numbers
        builder.Services.AddHostedService(sp => new Qodalis.Cli.Cache.CliLocalCacheRegistrar(sp.GetService<Qodalis.Cli.Abstractions.Cache.ICliCache>(),
        [
            new Qodalis.Cli.Abstractions.Cache.CliLocalCacheRegistration
            {
                Name = "events-database.groups", Title = "Event groups read from the database",
                Stats = () => { var (entries, hits, misses) = ((EfCoreEventTransport)sp.GetRequiredService<ICliEventTransport>()).GroupRowStats(); return new(entries, 0, hits, misses); },
            },
        ]));
        return builder.AddInstalledPlugin(typeof(EfCoreEventTransport).Assembly);
    }
}
