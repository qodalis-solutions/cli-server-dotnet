using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;

namespace Qodalis.Cli.Plugin.Weather;

/// <summary>
/// The current weather of a place (<c>GET /api/v1/qcli/weather/current</c>, and what <c>weather current</c> shows).
/// Numbers are null when wttr.in sent no usable value.
/// </summary>
/// <param name="Query">The place asked for (after the default was applied).</param>
/// <param name="Location"><c>&lt;area&gt;, &lt;country&gt;</c>: the nearest area wttr.in found.</param>
/// <param name="Condition">The condition (<c>Partly cloudy</c>).</param>
/// <param name="TemperatureC">Temperature in °C.</param>
/// <param name="FeelsLikeC">Felt temperature in °C.</param>
/// <param name="Humidity">Humidity in percent.</param>
/// <param name="WindKmh">Wind speed in km/h.</param>
/// <param name="WindDirection">Wind direction (<c>WSW</c>).</param>
/// <param name="VisibilityKm">Visibility in km.</param>
/// <param name="PressureHpa">Pressure in hPa.</param>
/// <param name="ObservedAt">
/// When the answer was received, ISO 8601 UTC in whole seconds (<c>2026-12-03T10:15:00Z</c>); null when wttr.in
/// sent no observation time that can be parsed (<c>localObsDateTime</c>, <c>2026-12-03 11:15 AM</c>, has no zone:
/// only its presence counts).
/// </param>
public sealed record WeatherCurrent(
    string Query,
    string Location,
    string? Condition,
    double? TemperatureC,
    double? FeelsLikeC,
    double? Humidity,
    double? WindKmh,
    string? WindDirection,
    double? VisibilityKm,
    double? PressureHpa,
    string? ObservedAt);

/// <summary>One day of a forecast: the condition and chance of rain at noon, the day's min and max.</summary>
/// <param name="Date"><c>YYYY-MM-DD</c>.</param>
/// <param name="Condition">The condition at noon.</param>
/// <param name="MinC">Minimum temperature in °C.</param>
/// <param name="MaxC">Maximum temperature in °C.</param>
/// <param name="Rain">Chance of rain at noon in percent.</param>
public sealed record WeatherForecastDay(string Date, string? Condition, double? MinC, double? MaxC, double? Rain);

/// <summary>The forecast of a place (<c>GET /api/v1/qcli/weather/forecast</c>, and what <c>weather forecast</c> shows).</summary>
/// <param name="Query">The place asked for (after the default was applied).</param>
/// <param name="Location"><c>&lt;area&gt;, &lt;country&gt;</c>.</param>
/// <param name="Days">The days, first one today.</param>
public sealed record WeatherForecast(string Query, string Location, IReadOnlyList<WeatherForecastDay> Days);

/// <summary>
/// wttr.in (<c>?format=j1</c>): the fetch, and the one mapping of its JSON to <see cref="WeatherCurrent"/> and
/// <see cref="WeatherForecast"/>, used by the commands and the API.
/// </summary>
public static class WeatherData
{
    /// <summary>
    /// The wttr.in answer for <paramref name="location"/> (<c>?format=j1</c>, header <c>User-Agent: qodalis-cli/1.0</c>);
    /// a non-2xx answer throws <see cref="HttpRequestException"/> <c>HTTP &lt;status&gt;: &lt;reason&gt;</c>, an answer
    /// the mapping cannot read throws (<see cref="Check"/>).
    /// </summary>
    public static async Task<JsonElement> FetchAsync(HttpClient http, string location, CancellationToken cancellationToken)
    {
        var url = $"https://wttr.in/{Uri.EscapeDataString(location)}?format=j1";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("User-Agent", "qodalis-cli/1.0");
        using var response = await http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"HTTP {((int)response.StatusCode).ToString(CultureInfo.InvariantCulture)}: {response.ReasonPhrase}");
        var json = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: cancellationToken);
        Check(json);
        return json;
    }

    /// <summary>
    /// Throws <see cref="InvalidOperationException"/> <c>unexpected answer from wttr.in</c> when the answer lacks what
    /// the mapping reads (the place, the current conditions, the forecast days).
    /// </summary>
    public static void Check(JsonElement json)
    {
        var area = First(json, "nearest_area");
        if (area is not { } a || Text(First(a, "areaName"), "value") == null || First(json, "current_condition") == null ||
            !(json.ValueKind == JsonValueKind.Object && json.TryGetProperty("weather", out var days) && days.ValueKind == JsonValueKind.Array))
            throw new InvalidOperationException("unexpected answer from wttr.in");
    }

    /// <summary>The current weather in a wttr.in answer (<see cref="Check"/>ed); a value it lacks is null.</summary>
    public static WeatherCurrent Current(JsonElement json, string query, DateTimeOffset observedAt)
    {
        var current = First(json, "current_condition");
        return new WeatherCurrent(
            query,
            PlaceOf(json),
            Text(First(current, "weatherDesc"), "value"),
            Num(current, "temp_C"),
            Num(current, "FeelsLikeC"),
            Num(current, "humidity"),
            Num(current, "windspeedKmph"),
            Text(current, "winddir16Point"),
            Num(current, "visibility"),
            Num(current, "pressure"),
            IsObservationTime(Text(current, "localObsDateTime"))
                ? observedAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)
                : null);
    }

    /// <summary>True for wttr.in's <c>localObsDateTime</c> (<c>2026-12-03 11:15 AM</c>) when it names a real date and time.</summary>
    internal static bool IsObservationTime(string? value)
    {
        var m = System.Text.RegularExpressions.Regex.Match(value?.Trim() ?? string.Empty, @"^(\d{4})-(\d{2})-(\d{2}) (\d{1,2}):(\d{2}) (AM|PM)$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        if (!m.Success) return false;
        int N(int group) => int.Parse(m.Groups[group].Value, CultureInfo.InvariantCulture);
        int year = N(1), month = N(2), day = N(3), hour = N(4), minute = N(5);
        return year >= 1 && month is >= 1 and <= 12 && day >= 1 && day <= DateTime.DaysInMonth(year, month) && hour is >= 1 and <= 12 && minute <= 59;
    }

    /// <summary>
    /// The forecast in a wttr.in answer (<see cref="Check"/>ed), its first <paramref name="days"/> days (all when null):
    /// the condition and chance of rain at noon (the fifth 3-hour slot), the day's min and max; a value it lacks is null.
    /// </summary>
    public static WeatherForecast Forecast(JsonElement json, string query, int? days = null)
    {
        var list = json.ValueKind == JsonValueKind.Object && json.TryGetProperty("weather", out var weather) && weather.ValueKind == JsonValueKind.Array
            ? weather.EnumerateArray().ToList()
            : [];
        var mapped = list.Select(day =>
        {
            var noon = day.ValueKind == JsonValueKind.Object && day.TryGetProperty("hourly", out var hourly) &&
                       hourly.ValueKind == JsonValueKind.Array && hourly.GetArrayLength() > Noon
                ? hourly[Noon]
                : (JsonElement?)null;
            return new WeatherForecastDay(
                Text(day, "date", blank: true) ?? string.Empty,
                Text(First(noon, "weatherDesc"), "value"),
                Num(day, "mintempC"),
                Num(day, "maxtempC"),
                Num(noon, "chanceofrain"));
        });
        return new WeatherForecast(query, PlaceOf(json), (days is { } n ? mapped.Take(n) : mapped).ToList());
    }

    /// <summary>The 3-hour slot of a forecast day the condition and rain are read from (12:00).</summary>
    private const int Noon = 4;

    /// <summary><c>Paris, France</c>: the nearest area wttr.in found (<c>Paris</c> when it names no country).</summary>
    private static string PlaceOf(JsonElement json)
    {
        var area = First(json, "nearest_area");
        var name = Text(First(area, "areaName"), "value") ?? string.Empty;
        var country = Text(First(area, "country"), "value");
        return country != null ? $"{name}, {country}" : name;
    }

    /// <summary>The first item of an array property, or null.</summary>
    private static JsonElement? First(JsonElement? parent, string name) =>
        parent is { ValueKind: JsonValueKind.Object } p && p.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.Array && value.GetArrayLength() > 0
            ? value[0]
            : null;

    /// <summary>A text property; null when missing, not a string or (unless <paramref name="blank"/>) blank.</summary>
    private static string? Text(JsonElement? parent, string name, bool blank = false) =>
        parent is { ValueKind: JsonValueKind.Object } p && p.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String &&
        (blank || !string.IsNullOrWhiteSpace(value.GetString()))
            ? value.GetString()
            : null;

    /// <summary>A wttr.in number (sent as a string) as a number; null when missing or not a finite one.</summary>
    private static double? Num(JsonElement? parent, string name)
    {
        if (parent is not { ValueKind: JsonValueKind.Object } p || !p.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number) return value.TryGetDouble(out var d) && double.IsFinite(d) ? d : null;
        if (value.ValueKind != JsonValueKind.String) return null;
        var text = value.GetString();
        if (string.IsNullOrWhiteSpace(text)) return null;
        return double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && double.IsFinite(n) ? n : null;
    }
}
