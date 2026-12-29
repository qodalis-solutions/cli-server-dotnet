using Qodalis.Server.Abstractions;

namespace Qodalis.Server.Plugin.Weather;

/// <summary>
/// CLI module that registers weather-related command processors.
/// </summary>
public class WeatherModule : Server.CliModule
{
    /// <inheritdoc />
    public override string Name => "weather";
    /// <inheritdoc />
    public override string Version => "1.0.0";
    /// <inheritdoc />
    public override string Description => "Provides weather information commands";

    /// <inheritdoc />
    public override string? Icon => "🌤️";

    /// <inheritdoc />
    public override IEnumerable<ICliCommandProcessor> Processors { get; }

    /// <param name="defaultLocation">The place when a command names none, read on every command (default London).</param>
    /// <param name="httpClient">The client that calls Open-Meteo (default: one shared client).</param>
    public WeatherModule(Func<string?>? defaultLocation = null, HttpClient? httpClient = null)
    {
        Processors = [new CliWeatherCommandProcessor(defaultLocation, httpClient)];
    }
}
