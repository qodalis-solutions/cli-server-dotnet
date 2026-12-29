using Microsoft.Extensions.Hosting;

namespace Qodalis.Server.Tests;

public static class HostStartExtensions
{
    /// <summary>
    /// <see cref="HostingAbstractionsHostBuilderExtensions.StartAsync(IHostBuilder, CancellationToken)"/>, except that a host that fails to start is disposed:
    /// its bus, caches and other services have started their timers by then, and nobody else holds the host to stop them.
    /// </summary>
    public static async Task<IHost> StartAsyncOrDispose(this IHostBuilder builder, CancellationToken cancellationToken = default)
    {
        var host = builder.Build();
        try
        {
            await host.StartAsync(cancellationToken);
            return host;
        }
        catch
        {
            await DisposeQuietlyAsync(host);
            throw;
        }
    }

    private static async Task DisposeQuietlyAsync(IHost host)
    {
        try
        {
            if (host is IAsyncDisposable asyncDisposable) await asyncDisposable.DisposeAsync();
            else host.Dispose();
        }
        catch
        {
            // The failure that matters is the one of the start
        }
    }
}
