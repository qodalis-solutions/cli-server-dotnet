using System.Globalization;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Helpers;

namespace Qodalis.Server.Plugin.Weather;

/// <summary>
/// CLI command processor that provides weather information for a given location.
/// Supports sub-commands for current conditions and multi-day forecasts.
/// </summary>
public class CliWeatherCommandProcessor : Server.CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <inheritdoc />
    public override bool? ReadOnly { get; set; } = true;
    internal static readonly HttpClient SharedHttpClient = new();

    /// <inheritdoc />
    public override string Command { get; set; } = "weather";
    public override bool? AcceptsRawInput { get; set; } = true;
    /// <inheritdoc />
    public override string Description { get; set; } = "Shows weather information for a location";

    public override string? Module { get; set; } = "weather";

    public override string? Icon { get; set; } = "🌤";

    public override IEnumerable<CliCommandExample>? Examples { get; set; } =
    [
        new("weather London", "Current weather in London"),
        new("weather forecast --location Paris", "Three-day forecast for Paris"),
    ];

    public override string? Documentation { get; set; } =
        "Weather from Open-Meteo, fetched by the server. Give the place as the value or with --location; the default is London.";

    /// <inheritdoc />
    public override IEnumerable<ICliCommandProcessor>? Processors { get; set; }

    private readonly Func<string?>? _defaultLocation;
    private readonly HttpClient _http;

    /// <param name="defaultLocation">The place when a command names none (read on every command; default London).</param>
    /// <param name="httpClient">The client that calls Open-Meteo (default: one shared client).</param>
    public CliWeatherCommandProcessor(Func<string?>? defaultLocation = null, HttpClient? httpClient = null)
    {
        _defaultLocation = defaultLocation;
        _http = httpClient ?? SharedHttpClient;
        Processors = [new WeatherCurrentProcessor(defaultLocation, _http), new WeatherForecastProcessor(defaultLocation, _http)];
    }

    /// <summary>The place when a command names none.</summary>
    internal static string Fallback(Func<string?>? defaultLocation) =>
        defaultLocation?.Invoke() is { } place && !string.IsNullOrWhiteSpace(place) ? place.Trim() : "London";

    /// <inheritdoc />
    public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
    [
        new CliCommandParameterDescriptor
        {
            Name = "location",
            Aliases = ["-l"],
            Description = "Location to get weather for (city name)",
            Type = CommandParameterType.String,
            DefaultValue = "London",
            Examples = ["Paris", "New York"],
        },
    ];

    /// <inheritdoc />
    public override async Task<string> HandleAsync(CliProcessCommand command, CancellationToken cancellationToken = default)
    {
        var location = GetLocation(command, Fallback(_defaultLocation));
        return await FetchWeather(_http, location, cancellationToken);
    }

    /// <summary><c>weather</c> alone: the current weather (see <see cref="WriteCurrentAsync"/>).</summary>
    public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken) =>
        WriteCurrentAsync(_http, output, GetLocation(command, Fallback(_defaultLocation)), cancellationToken);

    /// <summary>
    /// Extracts the location from the command arguments, falling back to "London".
    /// </summary>
    internal static string GetLocation(CliProcessCommand command, string fallback = "London")
    {
        if (command.Args.TryGetValue("location", out var loc))
            return loc.ToString()!;

        var text = QdValueHelpers.GetPositionalText(command);
        if (!string.IsNullOrWhiteSpace(text))
            return text;

        return fallback;
    }

    /// <summary>A failed fetch or an answer without the fields read (not a cancellation of the request).</summary>
    internal static bool IsFetchFailure(Exception ex, CancellationToken cancellationToken) =>
        ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested;

    /// <summary>
    /// <c>weather</c> and <c>weather current</c>, output v2: a progress while fetching, a heading
    /// <c>Weather for &lt;city&gt;, &lt;country&gt;</c> and a key-value Condition, Temperature (°C), Feels like (°C),
    /// Humidity (%), Wind (km/h) (numbers), Wind direction, Visibility (km), Pressure (hPa) (numbers). A failed fetch:
    /// the progress fails, then <c>Error: failed to fetch weather data: &lt;message&gt;</c>, exit 1.
    /// </summary>
    internal static async Task<int> WriteCurrentAsync(HttpClient http, ICliOutput output, string location, CancellationToken cancellationToken)
    {
        var progress = output.Progress($"Fetching the weather for {location}");
        try
        {
            var weather = WeatherData.Current(await WeatherData.FetchAsync(http, location, cancellationToken), location);
            var entries = new List<KeyValuePair<string, object?>>
            {
                new("Condition", weather.Condition),
                new("Temperature (°C)", CliTyped.Number(weather.TemperatureC)),
                new("Feels like (°C)", CliTyped.Number(weather.FeelsLikeC)),
                new("Humidity (%)", CliTyped.Number(weather.Humidity)),
                new("Wind (km/h)", CliTyped.Number(weather.WindKmh)),
                new("Wind direction", weather.WindDirection),
                new("Visibility (km)", CliTyped.Number(weather.VisibilityKm)),
                new("Pressure (hPa)", CliTyped.Number(weather.PressureHpa)),
            };
            progress.Done();
            output.Heading($"Weather for {weather.Location}", level: 2);
            output.KeyValue(entries);
            return 0;
        }
        catch (Exception ex) when (IsFetchFailure(ex, cancellationToken))
        {
            progress.Fail();
            output.Error($"Error: failed to fetch weather data: {ex.Message}");
            return 1;
        }
    }

    /// <summary>
    /// <c>weather forecast</c>, output v2: a progress while fetching, a heading
    /// <c>3-day forecast for &lt;city&gt;, &lt;country&gt;</c> and a table Date (text, <c>YYYY-MM-DD</c>), Condition (at
    /// noon), Min (°C), Max (°C), Rain (%) (numbers), one row per day. A failed fetch: the progress fails, then
    /// <c>Error: failed to fetch forecast data: &lt;message&gt;</c>, exit 1.
    /// </summary>
    internal static async Task<int> WriteForecastAsync(HttpClient http, ICliOutput output, string location, CancellationToken cancellationToken)
    {
        var progress = output.Progress($"Fetching the forecast for {location}");
        try
        {
            var forecast = WeatherData.Forecast(await WeatherData.FetchAsync(http, location, cancellationToken), location);
            var rows = forecast.Days.Select(day => new object?[] { day.Date, day.Condition, day.MinC, day.MaxC, day.Rain }).ToList();
            progress.Done();
            output.Heading($"3-day forecast for {forecast.Location}", level: 2);
            output.Table(rows,
                [Col.Text("Date"), Col.Text("Condition"), Col.Number("Min (°C)", "min"), Col.Number("Max (°C)", "max"), Col.Number("Rain (%)", "rain")]);
            return 0;
        }
        catch (Exception ex) when (IsFetchFailure(ex, cancellationToken))
        {
            progress.Fail();
            output.Error($"Error: failed to fetch forecast data: {ex.Message}");
            return 1;
        }
    }

    private static string N(double? value) => value?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;

    /// <summary>
    /// Fetches current weather conditions from Open-Meteo for the specified location (the text before output v2).
    /// </summary>
    internal static async Task<string> FetchWeather(HttpClient http, string location, CancellationToken cancellationToken)
    {
        try
        {
            var w = WeatherData.Current(await WeatherData.FetchAsync(http, location, cancellationToken), location);
            return $"Weather for {w.Location}\n" +
                   $"  Condition:   {w.Condition}\n" +
                   $"  Temperature: {N(w.TemperatureC)}°C (feels like {N(w.FeelsLikeC)}°C)\n" +
                   $"  Humidity:    {N(w.Humidity)}%\n" +
                   $"  Wind:        {N(w.WindKmh)} km/h {w.WindDirection}\n" +
                   $"  Visibility:  {N(w.VisibilityKm)} km\n" +
                   $"  Pressure:    {N(w.PressureHpa)} hPa";
        }
        catch (Exception ex) when (IsFetchFailure(ex, cancellationToken))
        {
            return $"Error: failed to fetch weather data: {ex.Message}";
        }
    }

    /// <summary>
    /// Fetches a 3-day weather forecast from Open-Meteo for the specified location (the text before output v2).
    /// </summary>
    internal static async Task<string> FetchForecast(HttpClient http, string location, CancellationToken cancellationToken)
    {
        try
        {
            var forecast = WeatherData.Forecast(await WeatherData.FetchAsync(http, location, cancellationToken), location);
            var lines = new List<string> { $"3-day forecast for {forecast.Location}\n" };
            foreach (var day in forecast.Days)
                lines.Add($"  {day.Date}: {day.Condition}, {N(day.MinC)}°C - {N(day.MaxC)}°C, rain {N(day.Rain)}%");
            return string.Join("\n", lines);
        }
        catch (Exception ex) when (IsFetchFailure(ex, cancellationToken))
        {
            return $"Error: failed to fetch forecast data: {ex.Message}";
        }
    }
}

/// <summary>
/// Sub-command processor that displays current weather conditions for a location.
/// </summary>
internal class WeatherCurrentProcessor(Func<string?>? defaultLocation, HttpClient http) : Server.CliCommandProcessor, ICliOutputCommandProcessor
{
    public override string Command { get; set; } = "current";
    public override bool? AcceptsRawInput { get; set; } = true;
    public override string Description { get; set; } = "Shows current weather conditions";

    public override IEnumerable<CliCommandExample>? Examples { get; set; } =
    [
        new("weather current Berlin", "Current weather in Berlin"),
    ];

    public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
    [
        new CliCommandParameterDescriptor
        {
            Name = "location",
            Aliases = ["-l"],
            Description = "Location to get weather for (city name)",
            Type = CommandParameterType.String,
            DefaultValue = "London",
            Examples = ["Paris", "New York"],
        },
    ];

    public override async Task<string> HandleAsync(CliProcessCommand command, CancellationToken cancellationToken = default)
    {
        var location = CliWeatherCommandProcessor.GetLocation(command, CliWeatherCommandProcessor.Fallback(defaultLocation));
        return await CliWeatherCommandProcessor.FetchWeather(http, location, cancellationToken);
    }

    public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken) =>
        CliWeatherCommandProcessor.WriteCurrentAsync(http, output,
            CliWeatherCommandProcessor.GetLocation(command, CliWeatherCommandProcessor.Fallback(defaultLocation)), cancellationToken);
}

/// <summary>
/// Sub-command processor that displays a 3-day weather forecast for a location.
/// </summary>
internal class WeatherForecastProcessor(Func<string?>? defaultLocation, HttpClient http) : Server.CliCommandProcessor, ICliOutputCommandProcessor
{
    public override string Command { get; set; } = "forecast";
    public override bool? AcceptsRawInput { get; set; } = true;
    public override string Description { get; set; } = "Shows a 3-day weather forecast";

    public override IEnumerable<string>? Aliases { get; set; } = ["fc"];

    public override IEnumerable<CliCommandExample>? Examples { get; set; } =
    [
        new("weather forecast Tokyo", "Three-day forecast for Tokyo"),
    ];

    public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
    [
        new CliCommandParameterDescriptor
        {
            Name = "location",
            Aliases = ["-l"],
            Description = "Location to get weather for (city name)",
            Type = CommandParameterType.String,
            DefaultValue = "London",
            Examples = ["Paris", "New York"],
        },
    ];

    public override async Task<string> HandleAsync(CliProcessCommand command, CancellationToken cancellationToken = default)
    {
        var location = CliWeatherCommandProcessor.GetLocation(command, CliWeatherCommandProcessor.Fallback(defaultLocation));
        return await CliWeatherCommandProcessor.FetchForecast(http, location, cancellationToken);
    }

    public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken) =>
        CliWeatherCommandProcessor.WriteForecastAsync(http, output,
            CliWeatherCommandProcessor.GetLocation(command, CliWeatherCommandProcessor.Fallback(defaultLocation)), cancellationToken);
}
