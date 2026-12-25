using Qodalis.Cli.Events;
using Qodalis.Cli.Security;
using Qodalis.Cli.Services;

namespace Qodalis.Cli.Tests;

/// <summary>Buses whose catalog holds some plugin's declarations, so audience and ownership follow the declarations as on a server.</summary>
internal static class EventTestBuses
{
    public static CliEventBus With(params (string Source, Action<CliEventCatalogBuilder> Declare)[] plugins)
    {
        var catalog = new CliEventCatalog();
        foreach (var (source, declare) in plugins)
        {
            var builder = new CliEventCatalogBuilder();
            declare(builder);
            catalog.Add(source, builder.Entries);
        }
        return new CliEventBus(null, null, new CliEventBusOptions { Catalog = () => catalog });
    }

    /// <summary>A socket manager over a bus whose catalog declares each of <paramref name="types"/> as a publishable type for every signed-in caller.</summary>
    public static (CliEventSocketManager Manager, CliEventBus Bus) Sockets(params string[] types)
    {
        var catalog = new CliEventCatalog();
        var builder = new CliEventCatalogBuilder();
        foreach (var type in types)
            builder.Add(type, "test", "Test", audience: Qodalis.Cli.Abstractions.Events.CliEventAudienceSpec.Authenticated, schema: Qodalis.Cli.Abstractions.Events.CliEventPolicy.Fields("n"), publishable: true);
        catalog.Add("test", builder.Entries);
        var bus = new CliEventBus(null, null, new CliEventBusOptions { Catalog = () => catalog });
        var manager = new CliEventSocketManager(Microsoft.Extensions.Logging.Abstractions.NullLogger<CliEventSocketManager>.Instance, bus, null, catalog);
        return (manager, bus);
    }

    /// <summary>A socket manager over a bus with these plugins' declarations (the catalog is shared).</summary>
    public static (CliEventSocketManager Manager, CliEventBus Bus) SocketsWith(CliServerOptions? options, params (string Source, Action<CliEventCatalogBuilder> Declare)[] plugins)
    {
        var catalog = new CliEventCatalog();
        foreach (var (source, declare) in plugins)
        {
            var builder = new CliEventCatalogBuilder();
            declare(builder);
            catalog.Add(source, builder.Entries);
        }
        var bus = new CliEventBus(null, null, new CliEventBusOptions { Catalog = () => catalog });
        return (new CliEventSocketManager(Microsoft.Extensions.Logging.Abstractions.NullLogger<CliEventSocketManager>.Instance, bus, options, catalog), bus);
    }

    public static CliEventBus Jobs() => With((Qodalis.Cli.Plugin.Jobs.JobsEvents.Source, Qodalis.Cli.Plugin.Jobs.JobsEvents.Declare));

    public static CliEventBus Core() => With((CliCoreEvents.Source, CliCoreEvents.Declare));
}
