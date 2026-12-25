using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Extensions;

namespace Qodalis.Cli.Plugin.Weather;

/// <summary>Registers the weather plugin.</summary>
public static class CliBuilderWeatherExtensions
{
    /// <summary>
    /// Adds the weather plugin: the <c>weather</c> commands, its API (<c>GET /api/v1/qcli/weather/current</c> and
    /// <c>/forecast</c>) and the Console's Weather page when the package carries its build. Once per builder.
    /// </summary>
    public static CliBuilder AddWeather(this CliBuilder builder, Action<WeatherOptions>? configure = null)
    {
        if (builder.Services.Any(d => d.ServiceType == typeof(WeatherService))) return builder;
        var options = new WeatherOptions();
        configure?.Invoke(options);

        var assembly = typeof(CliWeatherController).Assembly;
        builder.AddInstalledPlugin(assembly);
        builder.AddModule(new WeatherModule(options.DefaultLocation, options.HttpClient));
        // The answers live in the server's cache unless the host gave a clock (tests): then the service keeps its own small cache on that clock
        builder.Services.AddSingleton(sp =>
        {
            var service = new WeatherService(options.HttpClient, options.DefaultLocation, options.TimeProvider);
            if (options.TimeProvider == null) service.UseCache(sp.GetService<Qodalis.Cli.Abstractions.Cache.ICliCache>()?.Namespace("weather"));
            return service;
        });
        builder.AddApplicationPart(assembly);
        builder.AddConsoleModule(WeatherConsolePage.Module, assembly);
        return builder;
    }
}
