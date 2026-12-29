using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Qodalis.Server.Abstractions.Events;

namespace Qodalis.Server.Extensions;

/// <summary>Registers an events transport (a transport plugin calls it while it mounts).</summary>
public static class QdEventTransportExtensions
{
    /// <summary>
    /// Sets <typeparamref name="T"/> as the events transport of the server. Two plugins setting one is an error that names both
    /// (found when the bus is created); <c>QD_EVENTS_TRANSPORT=memory</c> ignores it.
    /// </summary>
    public static IServiceCollection AddQdEventTransport<T>(this IServiceCollection services) where T : class, IQdEventTransport
    {
        services.AddSingleton<IQdEventTransport, T>();
        return services;
    }

    /// <summary>Sets an already built transport.</summary>
    public static IServiceCollection AddQdEventTransport(this IServiceCollection services, IQdEventTransport transport)
    {
        services.AddSingleton(transport);
        return services;
    }
}
