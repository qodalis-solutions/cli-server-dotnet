using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Site;

namespace Qodalis.Server.Plugin.Weather;

/// <summary>
/// Offers the block <c>weather:forecast</c> to the site builder while the server runs: registers the pack with the site plugin's <c>site.blocks</c> when the host starts (so the order the two plugins load in does not matter) and
/// takes it back when it stops. Without the site plugin nothing is registered and the public route answers 404. A refused pack is logged by the site plugin; the weather plugin loads either way.
/// </summary>
internal sealed class WeatherBlocksStartup(WeatherSiteBlocks blocks, ILogger<WeatherBlocksStartup>? logger = null) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (blocks.Get() is { } set)
            {
                var result = set.Register(WeatherBlockPack.Pack(), WeatherBlockPack.Id);
                if (!result.Ok) logger?.LogWarning("weather: the block pack was refused by the site plugin: {Errors}", string.Join("; ", result.Errors.Select(e => e.Message)));
            }
        }
        catch (Exception ex)
        {
            // the weather plugin works without its block
            logger?.LogWarning("weather: the block pack could not be offered: {Message}", ex.Message);
        }
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        try { blocks.Get()?.Unregister(WeatherBlockPack.Id); }
        catch (Exception) { /* the server is stopping */ }
        return Task.CompletedTask;
    }
}
