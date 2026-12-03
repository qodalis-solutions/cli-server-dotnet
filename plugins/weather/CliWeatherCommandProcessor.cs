using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Qodalis.Cli.Abstractions;
using Qodalis.Cli.Abstractions.Helpers;

namespace Qodalis.Cli.Plugin.Weather;

/// <summary>
/// CLI command processor that provides weather information for a given location.
/// Supports sub-commands for current conditions and multi-day forecasts.
/// </summary>
public class CliWeatherCommandProcessor : Cli.CliCommandProcessor, ICliOutputCommandProcessor
{
    private static readonly HttpClient SharedHttpClient = new();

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
        "Weather from wttr.in, fetched by the server. Give the place as the value or with --location; the default is London.";

    /// <inheritdoc />
    public override IEnumerable<ICliCommandProcessor>? Processors { get; set; }

    private readonly Func<string?>? _defaultLocation;
    private readonly HttpClient _http;

    /// <param name="defaultLocation">The place when a command names none (read on every command; default London).</param>
    /// <param name="httpClient">The client that calls wttr.in (default: one shared client).</param>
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

        var text = CliValueHelpers.GetPositionalText(command);
        if (!string.IsNullOrWhiteSpace(text))
            return text;

        return fallback;
    }

    /// <summary>
    /// The wttr.in answer for <paramref name="location"/> (<c>?format=j1</c>, header <c>User-Agent: qodalis-cli/1.0</c>);
    /// a non-2xx answer throws <see cref="HttpRequestException"/> <c>HTTP &lt;status&gt;: &lt;reason&gt;</c>.
    /// </summary>
    private static async Task<JsonElement> FetchDataAsync(HttpClient http, string location, CancellationToken cancellationToken)
    {
        var url = $"https://wttr.in/{Uri.EscapeDataString(location)}?format=j1";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("User-Agent", "qodalis-cli/1.0");
        using var response = await http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"HTTP {((int)response.StatusCode).ToString(CultureInfo.InvariantCulture)}: {response.ReasonPhrase}");
        return await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: cancellationToken);
    }

    /// <summary>A wttr.in number (sent as a string) as a number; null when it is not a finite one.</summary>
    private static double? Num(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Number) return value.GetDouble();
        if (value.ValueKind != JsonValueKind.String) return null;
        var text = value.GetString();
        if (string.IsNullOrWhiteSpace(text)) return null;
        return double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && double.IsFinite(n) ? n : null;
    }

    /// <summary><c>Paris, France</c>: the nearest area wttr.in found.</summary>
    private static string PlaceOf(JsonElement json)
    {
        var area = json.GetProperty("nearest_area")[0];
        return $"{area.GetProperty("areaName")[0].GetProperty("value").GetString()}, {area.GetProperty("country")[0].GetProperty("value").GetString()}";
    }

    /// <summary>A failed fetch or an answer without the fields read (not a cancellation of the request).</summary>
    private static bool IsFetchFailure(Exception ex, CancellationToken cancellationToken) =>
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
            var json = await FetchDataAsync(http, location, cancellationToken);
            var current = json.GetProperty("current_condition")[0];
            var place = PlaceOf(json);
            var entries = new List<KeyValuePair<string, object?>>
            {
                new("Condition", current.GetProperty("weatherDesc")[0].GetProperty("value").GetString()),
                new("Temperature (°C)", CliTyped.Number(Num(current.GetProperty("temp_C")))),
                new("Feels like (°C)", CliTyped.Number(Num(current.GetProperty("FeelsLikeC")))),
                new("Humidity (%)", CliTyped.Number(Num(current.GetProperty("humidity")))),
                new("Wind (km/h)", CliTyped.Number(Num(current.GetProperty("windspeedKmph")))),
                new("Wind direction", current.GetProperty("winddir16Point").GetString()),
                new("Visibility (km)", CliTyped.Number(Num(current.GetProperty("visibility")))),
                new("Pressure (hPa)", CliTyped.Number(Num(current.GetProperty("pressure")))),
            };
            progress.Done();
            output.Heading($"Weather for {place}", level: 2);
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
            var json = await FetchDataAsync(http, location, cancellationToken);
            var place = PlaceOf(json);
            var rows = json.GetProperty("weather").EnumerateArray().Select(day =>
            {
                var noon = day.GetProperty("hourly")[4];
                return new object?[]
                {
                    day.GetProperty("date").GetString(),
                    noon.GetProperty("weatherDesc")[0].GetProperty("value").GetString(),
                    Num(day.GetProperty("mintempC")),
                    Num(day.GetProperty("maxtempC")),
                    Num(noon.GetProperty("chanceofrain")),
                };
            }).ToList();
            progress.Done();
            output.Heading($"3-day forecast for {place}", level: 2);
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

    /// <summary>
    /// Fetches current weather conditions from wttr.in for the specified location (the text before output v2).
    /// </summary>
    internal static async Task<string> FetchWeather(HttpClient http, string location, CancellationToken cancellationToken)
    {
        try
        {
            var json = await FetchDataAsync(http, location, cancellationToken);

            var current = json.GetProperty("current_condition")[0];
            var temp = current.GetProperty("temp_C").GetString();
            var feelsLike = current.GetProperty("FeelsLikeC").GetString();
            var humidity = current.GetProperty("humidity").GetString();
            var windSpeed = current.GetProperty("windspeedKmph").GetString();
            var windDir = current.GetProperty("winddir16Point").GetString();
            var desc = current.GetProperty("weatherDesc")[0].GetProperty("value").GetString();
            var visibility = current.GetProperty("visibility").GetString();
            var pressure = current.GetProperty("pressure").GetString();

            return $"Weather for {PlaceOf(json)}\n" +
                   $"  Condition:   {desc}\n" +
                   $"  Temperature: {temp}°C (feels like {feelsLike}°C)\n" +
                   $"  Humidity:    {humidity}%\n" +
                   $"  Wind:        {windSpeed} km/h {windDir}\n" +
                   $"  Visibility:  {visibility} km\n" +
                   $"  Pressure:    {pressure} hPa";
        }
        catch (HttpRequestException ex)
        {
            return $"Failed to fetch weather data: {ex.Message}";
        }
    }

    /// <summary>
    /// Fetches a 3-day weather forecast from wttr.in for the specified location (the text before output v2).
    /// </summary>
    internal static async Task<string> FetchForecast(HttpClient http, string location, CancellationToken cancellationToken)
    {
        try
        {
            var json = await FetchDataAsync(http, location, cancellationToken);

            var lines = new List<string> { $"3-day forecast for {PlaceOf(json)}\n" };

            foreach (var day in json.GetProperty("weather").EnumerateArray())
            {
                var date = day.GetProperty("date").GetString();
                var maxTemp = day.GetProperty("maxtempC").GetString();
                var minTemp = day.GetProperty("mintempC").GetString();
                var desc = day.GetProperty("hourly")[4].GetProperty("weatherDesc")[0].GetProperty("value").GetString();
                var chanceOfRain = day.GetProperty("hourly")[4].GetProperty("chanceofrain").GetString();

                lines.Add($"  {date}: {desc}, {minTemp}°C - {maxTemp}°C, rain {chanceOfRain}%");
            }

            return string.Join("\n", lines);
        }
        catch (HttpRequestException ex)
        {
            return $"Failed to fetch forecast data: {ex.Message}";
        }
    }
}

/// <summary>
/// Sub-command processor that displays current weather conditions for a location.
/// </summary>
internal class WeatherCurrentProcessor(Func<string?>? defaultLocation, HttpClient http) : Cli.CliCommandProcessor, ICliOutputCommandProcessor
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
internal class WeatherForecastProcessor(Func<string?>? defaultLocation, HttpClient http) : Cli.CliCommandProcessor, ICliOutputCommandProcessor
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
