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
        // One client for the commands and the API: Open-Meteo is listed in the health list as `weather` (contract 37)
        var health = new WeatherHealth();
        var http = health.Watch(options.HttpClient ?? CliWeatherCommandProcessor.SharedHttpClient);
        builder.Services.AddHostedService(sp => new WeatherHealthStartup(health, sp.GetService<Qodalis.Cli.Abstractions.Health.ICliServiceHealth>()));
        builder.AddModule(new WeatherModule(options.DefaultLocation, http));
        // The answers live in the server's cache unless the host gave a clock (tests): then the service keeps its own small cache on that clock
        builder.Services.AddSingleton(sp =>
        {
            var service = new WeatherService(http, options.DefaultLocation, options.TimeProvider);
            if (options.TimeProvider == null) service.UseCache(sp.GetService<Qodalis.Cli.Abstractions.Cache.ICliCache>()?.Namespace("weather"));
            return service;
        });
        builder.AddApplicationPart(assembly);
        builder.AddConsoleModule(WeatherConsolePage.Module, assembly);
        return builder;
    }
}
