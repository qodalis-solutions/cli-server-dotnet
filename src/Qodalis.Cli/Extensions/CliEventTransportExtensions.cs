using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Qodalis.Cli.Abstractions.Events;

namespace Qodalis.Cli.Extensions;

/// <summary>Registers an events transport (a transport plugin calls it while it mounts).</summary>
public static class CliEventTransportExtensions
{
    /// <summary>
    /// Sets <typeparamref name="T"/> as the events transport of the server. Two plugins setting one is an error that names both
    /// (found when the bus is created); <c>QCLI_EVENTS_TRANSPORT=memory</c> ignores it.
    /// </summary>
    public static IServiceCollection AddCliEventTransport<T>(this IServiceCollection services) where T : class, ICliEventTransport
    {
        services.AddSingleton<ICliEventTransport, T>();
        return services;
    }

    /// <summary>Sets an already built transport.</summary>
    public static IServiceCollection AddCliEventTransport(this IServiceCollection services, ICliEventTransport transport)
    {
        services.AddSingleton(transport);
        return services;
    }
}
