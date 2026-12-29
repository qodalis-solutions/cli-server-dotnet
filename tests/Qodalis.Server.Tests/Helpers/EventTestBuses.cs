using Qodalis.Server.Events;
using Qodalis.Server.Security;
using Qodalis.Server.Services;

namespace Qodalis.Server.Tests;

/// <summary>Buses whose catalog holds some plugin's declarations, so audience and ownership follow the declarations as on a server.</summary>
internal static class EventTestBuses
{
    public static QdEventBus With(params (string Source, Action<QdEventCatalogBuilder> Declare)[] plugins)
    {
        var catalog = new QdEventCatalog();
        foreach (var (source, declare) in plugins)
        {
            var builder = new QdEventCatalogBuilder();
            declare(builder);
            catalog.Add(source, builder.Entries);
        }
        return new QdEventBus(null, null, new QdEventBusOptions { Catalog = () => catalog });
    }

    /// <summary>A socket manager over a bus whose catalog declares each of <paramref name="types"/> as a publishable type for every signed-in caller.</summary>
    public static (QdEventSocketManager Manager, QdEventBus Bus) Sockets(params string[] types)
    {
        var catalog = new QdEventCatalog();
        var builder = new QdEventCatalogBuilder();
        foreach (var type in types)
            builder.Add(type, "test", "Test", audience: Qodalis.Server.Abstractions.Events.QdEventAudienceSpec.Authenticated, schema: Qodalis.Server.Abstractions.Events.QdEventPolicy.Fields("n"), publishable: true);
        catalog.Add("test", builder.Entries);
        var bus = new QdEventBus(null, null, new QdEventBusOptions { Catalog = () => catalog });
        var manager = new QdEventSocketManager(Microsoft.Extensions.Logging.Abstractions.NullLogger<QdEventSocketManager>.Instance, bus, null, catalog);
        return (manager, bus);
    }

    /// <summary>A socket manager over a bus with these plugins' declarations (the catalog is shared).</summary>
    public static (QdEventSocketManager Manager, QdEventBus Bus) SocketsWith(QdServerOptions? options, params (string Source, Action<QdEventCatalogBuilder> Declare)[] plugins)
    {
        var catalog = new QdEventCatalog();
        foreach (var (source, declare) in plugins)
        {
            var builder = new QdEventCatalogBuilder();
            declare(builder);
            catalog.Add(source, builder.Entries);
        }
        var bus = new QdEventBus(null, null, new QdEventBusOptions { Catalog = () => catalog });
        return (new QdEventSocketManager(Microsoft.Extensions.Logging.Abstractions.NullLogger<QdEventSocketManager>.Instance, bus, options, catalog), bus);
    }

    public static QdEventBus Jobs() => With((Qodalis.Server.Plugin.Jobs.JobsEvents.Source, Qodalis.Server.Plugin.Jobs.JobsEvents.Declare));

    public static QdEventBus Core() => With((QdCoreEvents.Source, QdCoreEvents.Declare));
}
