using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Qodalis.Cli.Plugin.Weather;

/// <summary>
/// The current weather of a place (<c>GET /api/v1/qcli/weather/current</c>, and what <c>weather current</c> shows).
/// Numbers are null when Open-Meteo sent no usable value.
/// </summary>
/// <param name="Query">The place asked for (after the default was applied).</param>
/// <param name="Location"><c>&lt;name&gt;, &lt;country&gt;</c> of the geocoding result (<c>&lt;name&gt;</c> alone without a country; coordinates as asked).</param>
/// <param name="Condition">The condition (<c>Partly cloudy</c>, the WMO weather code as text).</param>
/// <param name="TemperatureC">Temperature in °C, whole.</param>
/// <param name="FeelsLikeC">Felt temperature in °C, whole.</param>
/// <param name="Humidity">Humidity in percent, whole.</param>
/// <param name="WindKmh">Wind speed in km/h, whole.</param>
/// <param name="WindDirection">Wind direction as a 16-point compass name (<c>WSW</c>).</param>
/// <param name="VisibilityKm">Visibility in km, one decimal.</param>
/// <param name="PressureHpa">Pressure in hPa, whole.</param>
/// <param name="ObservedAt">
/// The observation time (<c>current.time</c>, local, minus <c>utc_offset_seconds</c>), ISO 8601 UTC in whole seconds
/// (<c>2026-12-03T10:15:00Z</c>); null when Open-Meteo's time cannot be parsed.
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

/// <summary>One day of a forecast: the day's condition (WMO code), temperatures and highest chance of rain.</summary>
/// <param name="Date"><c>YYYY-MM-DD</c>.</param>
/// <param name="Condition">The condition of the day's WMO weather code.</param>
/// <param name="MinC">Minimum temperature in °C, whole.</param>
/// <param name="MaxC">Maximum temperature in °C, whole.</param>
/// <param name="Rain">The day's highest chance of rain in percent.</param>
public sealed record WeatherForecastDay(string Date, string? Condition, double? MinC, double? MaxC, double? Rain);

/// <summary>The forecast of a place (<c>GET /api/v1/qcli/weather/forecast</c>, and what <c>weather forecast</c> shows).</summary>
/// <param name="Query">The place asked for (after the default was applied).</param>
/// <param name="Location"><c>&lt;name&gt;, &lt;country&gt;</c>.</param>
/// <param name="Days">The days, first one today.</param>
public sealed record WeatherForecast(string Query, string Location, IReadOnlyList<WeatherForecastDay> Days);

/// <summary>The place Open-Meteo's geocoder found (or the coordinates as asked), and the forecast answer for it.</summary>
/// <param name="Name">The geocoding result's <c>name</c>; for a coordinate place the text as asked.</param>
/// <param name="Country">The geocoding result's <c>country</c>; null without one (and for coordinates).</param>
/// <param name="Data">Open-Meteo's forecast answer (<c>current</c>, <c>daily</c>, <c>utc_offset_seconds</c>).</param>
public sealed record WeatherAnswer(string Name, string? Country, JsonElement Data);

/// <summary>The place is unknown to the geocoder; the API answers 404 for it.</summary>
public sealed class PlaceNotFoundException(string place) : Exception($"place not found: {place}");

/// <summary>
/// Open-Meteo: the geocoding and forecast fetch, and the one mapping of its JSON to <see cref="WeatherCurrent"/> and
/// <see cref="WeatherForecast"/>, used by the commands and the API.
/// </summary>
public static partial class WeatherData
{
    /// <summary>Days of the forecast the plugin asks for (and the API's maximum).</summary>
    public const int ForecastDays = 3;

    private const string GeocodingUrl = "https://geocoding-api.open-meteo.com/v1/search";
    private const string ForecastUrl = "https://api.open-meteo.com/v1/forecast";

    private const string ForecastParams =
        "current=temperature_2m,apparent_temperature,relative_humidity_2m,weather_code,wind_speed_10m,wind_direction_10m,pressure_msl,visibility" +
        "&daily=weather_code,temperature_2m_max,temperature_2m_min,precipitation_probability_max" +
        "&timezone=auto&forecast_days=3&wind_speed_unit=kmh";

    /// <summary>WMO weather codes as text.</summary>
    private static readonly Dictionary<int, string> WmoConditions = new()
    {
        [0] = "Clear",
        [1] = "Mainly clear",
        [2] = "Partly cloudy",
        [3] = "Overcast",
        [45] = "Fog",
        [48] = "Freezing fog",
        [51] = "Light drizzle",
        [53] = "Drizzle",
        [55] = "Heavy drizzle",
        [56] = "Light freezing drizzle",
        [57] = "Freezing drizzle",
        [61] = "Light rain",
        [63] = "Rain",
        [65] = "Heavy rain",
        [66] = "Light freezing rain",
        [67] = "Freezing rain",
        [71] = "Light snow",
        [73] = "Snow",
        [75] = "Heavy snow",
        [77] = "Snow grains",
        [80] = "Light rain shower",
        [81] = "Rain shower",
        [82] = "Heavy rain shower",
        [85] = "Light snow shower",
        [86] = "Heavy snow shower",
        [95] = "Thunderstorm",
        [96] = "Thunderstorm with light hail",
        [99] = "Thunderstorm with heavy hail",
    };

    private static readonly string[] Compass = ["N", "NNE", "NE", "ENE", "E", "ESE", "SE", "SSE", "S", "SSW", "SW", "WSW", "W", "WNW", "NW", "NNW"];

    [GeneratedRegex(@"^\s*(-?[0-9]+(?:\.[0-9]+)?)\s*,\s*(-?[0-9]+(?:\.[0-9]+)?)\s*$")]
    private static partial Regex CoordinatesPattern();

    [GeneratedRegex(@"^([0-9]{4})-([0-9]{2})-([0-9]{2})T([0-9]{2}):([0-9]{2})$")]
    private static partial Regex ObservationTimePattern();

    private static async Task<JsonElement> GetJsonAsync(HttpClient http, string url, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("User-Agent", "qodalis-cli/1.0");
        using var response = await http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"HTTP {((int)response.StatusCode).ToString(CultureInfo.InvariantCulture)}: {response.ReasonPhrase}");
        return await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: cancellationToken);
    }

    /// <summary>
    /// <c>&lt;lat&gt;,&lt;lon&gt;</c> (decimal numbers, latitude in [-90, 90], longitude in [-180, 180]) as numbers;
    /// null for any other place.
    /// </summary>
    public static (double Latitude, double Longitude)? ParseCoordinates(string place)
    {
        var m = CoordinatesPattern().Match(place);
        if (!m.Success) return null;
        var latitude = double.Parse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture);
        var longitude = double.Parse(m.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture);
        return Math.Abs(latitude) <= 90 && Math.Abs(longitude) <= 180 ? (latitude, longitude) : null;
    }

    /// <summary>
    /// Picks the geocoding result: without a qualifier the first, else the first whose <c>country</c>,
    /// <c>country_code</c> or <c>admin1</c> equals it (case-insensitive), else the first.
    /// </summary>
    private static JsonElement PickResult(List<JsonElement> results, string qualifier)
    {
        if (qualifier.Length > 0)
        {
            var q = qualifier.ToLowerInvariant();
            foreach (var r in results)
            {
                if (new[] { "country", "country_code", "admin1" }.Any(key => Text(r, key, blank: true) is { } v && v.ToLowerInvariant() == q))
                    return r;
            }
        }
        return results[0];
    }

    /// <summary>
    /// Geocodes <paramref name="place"/> with Open-Meteo (a <c>&lt;lat&gt;,&lt;lon&gt;</c> place is not geocoded; the
    /// place is split at its first comma into a name and a qualifier), then fetches the forecast. Throws
    /// <see cref="PlaceNotFoundException"/> for an unknown place, <see cref="HttpRequestException"/>
    /// <c>HTTP &lt;status&gt;: &lt;reason&gt;</c> for a non-2xx answer, <see cref="InvalidOperationException"/> for an
    /// answer that cannot be mapped.
    /// </summary>
    public static async Task<WeatherAnswer> FetchAsync(HttpClient http, string place, CancellationToken cancellationToken)
    {
        var asked = place.Trim();
        double latitude;
        double longitude;
        string name;
        string? country;
        if (ParseCoordinates(asked) is { } coordinates)
        {
            (latitude, longitude) = coordinates;
            name = asked;
            country = null;
        }
        else
        {
            var comma = asked.IndexOf(',');
            var query = (comma < 0 ? asked : asked[..comma]).Trim();
            var qualifier = comma < 0 ? string.Empty : asked[(comma + 1)..].Trim();
            var geo = await GetJsonAsync(http,
                $"{GeocodingUrl}?name={EncodeUriComponent(query)}&count=10&language=en&format=json", cancellationToken);
            var results = geo.ValueKind == JsonValueKind.Object && geo.TryGetProperty("results", out var list) && list.ValueKind == JsonValueKind.Array
                ? list.EnumerateArray().Where(r => r.ValueKind is JsonValueKind.Object or JsonValueKind.Array).ToList()
                : [];
            if (results.Count == 0) throw new PlaceNotFoundException(asked);
            var hit = PickResult(results, qualifier);
            if (Num(Prop(hit, "latitude")) is not { } lat || Num(Prop(hit, "longitude")) is not { } lon)
                throw new InvalidOperationException("unexpected answer from Open-Meteo");
            latitude = lat;
            longitude = lon;
            name = Text(hit, "name") ?? query;
            country = Text(hit, "country");
        }
        var data = await GetJsonAsync(http,
            $"{ForecastUrl}?latitude={JsNumber(latitude)}&longitude={JsNumber(longitude)}&{ForecastParams}", cancellationToken);
        Check(data);
        return new WeatherAnswer(name, country, data);
    }

    /// <summary>
    /// Throws <see cref="InvalidOperationException"/> <c>unexpected answer from Open-Meteo</c> when the JSON lacks what
    /// the mapping reads (the current conditions and the forecast days).
    /// </summary>
    public static void Check(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object ||
            !data.TryGetProperty("current", out var current) || current.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array) ||
            !data.TryGetProperty("daily", out var daily) || daily.ValueKind != JsonValueKind.Object ||
            !daily.TryGetProperty("time", out var time) || time.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("unexpected answer from Open-Meteo");
    }

    /// <summary><c>Paris, France</c> (<c>Paris</c> when the place has no country).</summary>
    public static string PlaceOf(WeatherAnswer answer) =>
        string.IsNullOrEmpty(answer.Country) ? answer.Name : $"{answer.Name}, {answer.Country}";

    /// <summary>The current conditions of an answer (<see cref="Check"/>ed); a value it lacks is null.</summary>
    public static WeatherCurrent Current(WeatherAnswer answer, string query)
    {
        var data = answer.Data;
        var current = Prop(data, "current");
        return new WeatherCurrent(
            query,
            PlaceOf(answer),
            ConditionOf(Prop(current, "weather_code")),
            Round(Prop(current, "temperature_2m")),
            Round(Prop(current, "apparent_temperature")),
            Round(Prop(current, "relative_humidity_2m")),
            Round(Prop(current, "wind_speed_10m")),
            CompassOf(Prop(current, "wind_direction_10m")),
            Num(Prop(current, "visibility")) is { } meters ? Round(meters / 1000, 1) : null,
            Round(Prop(current, "pressure_msl")),
            ObservedAt(Prop(current, "time"), Prop(data, "utc_offset_seconds")));
    }

    /// <summary>The first <paramref name="days"/> days (default 3) of an answer's forecast (<see cref="Check"/>ed).</summary>
    public static WeatherForecast Forecast(WeatherAnswer answer, string query, int days = ForecastDays)
    {
        var daily = Prop(answer.Data, "daily");
        var dates = Prop(daily, "time") is { ValueKind: JsonValueKind.Array } time ? time.EnumerateArray().ToList() : [];
        JsonElement? At(string key, int i) =>
            Prop(daily, key) is { ValueKind: JsonValueKind.Array } list && i < list.GetArrayLength() ? list[i] : null;
        var mapped = dates.Take(days).Select((date, i) => new WeatherForecastDay(
            JsString(date),
            ConditionOf(At("weather_code", i)),
            Round(At("temperature_2m_min", i)),
            Round(At("temperature_2m_max", i)),
            Num(At("precipitation_probability_max", i)))).ToList();
        return new WeatherForecast(query, PlaceOf(answer), mapped);
    }

    /// <summary>A property of an object (<c>null</c> when missing or <paramref name="parent"/> is no object).</summary>
    private static JsonElement? Prop(JsonElement? parent, string name) =>
        parent is { ValueKind: JsonValueKind.Object } p && p.TryGetProperty(name, out var value) ? value : null;

    /// <summary>A finite number; null otherwise (numbers sent as strings are not accepted).</summary>
    private static double? Num(JsonElement? value) =>
        value is { ValueKind: JsonValueKind.Number } v && v.TryGetDouble(out var d) && double.IsFinite(d) ? d : null;

    /// <summary>A text property; null when missing, not a string or (unless <paramref name="blank"/>) blank.</summary>
    private static string? Text(JsonElement? parent, string name, bool blank = false) =>
        Prop(parent, name) is { ValueKind: JsonValueKind.String } value && (blank || !string.IsNullOrWhiteSpace(value.GetString()))
            ? value.GetString()
            : null;

    /// <summary>Rounded half away from zero to a whole number (or to <paramref name="digits"/> decimals); null when not a finite number.</summary>
    private static double? Round(JsonElement? value, int digits = 0) => Num(value) is { } n ? Round(n, digits) : null;

    private static double Round(double n, int digits)
    {
        var f = Math.Pow(10, digits);
        var r = Math.Sign(n) * Math.Round(Math.Abs(n) * f, MidpointRounding.AwayFromZero) / f;
        return r == 0 ? 0 : r;
    }

    private static string? ConditionOf(JsonElement? code) =>
        Num(code) is { } n && n == Math.Floor(n) && Math.Abs(n) < int.MaxValue && WmoConditions.TryGetValue((int)n, out var text) ? text : null;

    private static string? CompassOf(JsonElement? degrees)
    {
        if (Num(degrees) is not { } n) return null;
        var index = Math.Floor(n / 22.5 + 0.5);
        return Compass[(int)(((index % 16) + 16) % 16)];
    }

    /// <summary><c>current.time</c> (local <c>YYYY-MM-DDTHH:MM</c>) minus the UTC offset, as ISO 8601 UTC in whole seconds; null when unparsable.</summary>
    private static string? ObservedAt(JsonElement? time, JsonElement? offsetSeconds)
    {
        if (time is not { ValueKind: JsonValueKind.String } t) return null;
        var m = ObservationTimePattern().Match(t.GetString()!.Trim());
        if (!m.Success) return null;
        int N(int group) => int.Parse(m.Groups[group].Value, CultureInfo.InvariantCulture);
        int year = N(1), month = N(2), day = N(3), hour = N(4), minute = N(5);
        if (year < 1 || month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(year, month) || hour > 23 || minute > 59) return null;
        var offset = Num(offsetSeconds) ?? 0;
        try
        {
            var local = new DateTime(year, month, day, hour, minute, 0, DateTimeKind.Utc);
            // Like JS: the time value is truncated to whole milliseconds, the ISO string drops them
            var utc = local.AddTicks(-(long)Math.Truncate(offset * 1000) * TimeSpan.TicksPerMillisecond);
            return utc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    /// <summary>JavaScript's <c>String(value)</c> for a JSON value (<c>null</c> is empty here, as <c>String(x ?? '')</c>).</summary>
    private static string JsString(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString()!,
        JsonValueKind.Number => JsNumber(value.GetDouble()),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        JsonValueKind.Array => string.Join(',', value.EnumerateArray().Select(e => e.ValueKind is JsonValueKind.Null ? string.Empty : JsString(e))),
        JsonValueKind.Object => "[object Object]",
        _ => string.Empty,
    };

    /// <summary>
    /// A number as JavaScript's <c>String(number)</c> writes it: invariant culture, the shortest digits that read back
    /// the same (<c>51.5</c>, not <c>51.50</c>), integers without <c>.0</c>, <c>-0</c> as <c>0</c>, exponents from
    /// <c>1e21</c> and below <c>1e-6</c>.
    /// </summary>
    public static string JsNumber(double value)
    {
        if (double.IsNaN(value)) return "NaN";
        if (double.IsInfinity(value)) return value > 0 ? "Infinity" : "-Infinity";
        if (value == 0) return "0";
        // The shortest round-trip digits and the decimal exponent n: value = 0.<digits> * 10^n
        var r = Math.Abs(value).ToString("R", CultureInfo.InvariantCulture);
        var exponent = 0;
        var e = r.IndexOf('E');
        if (e >= 0)
        {
            exponent = int.Parse(r[(e + 1)..], CultureInfo.InvariantCulture);
            r = r[..e];
        }
        var dot = r.IndexOf('.');
        var digits = dot < 0 ? r : r.Remove(dot, 1);
        var pointAt = (dot < 0 ? r.Length : dot) + exponent;
        var leading = digits.Length - digits.TrimStart('0').Length;
        digits = digits.TrimStart('0').TrimEnd('0');
        var n = pointAt - leading;
        var k = digits.Length;
        var sb = new StringBuilder();
        if (value < 0) sb.Append('-');
        if (k <= n && n <= 21) sb.Append(digits).Append('0', n - k);
        else if (0 < n && n <= 21) sb.Append(digits, 0, n).Append('.').Append(digits, n, k - n);
        else if (-6 < n && n <= 0) sb.Append("0.").Append('0', -n).Append(digits);
        else
        {
            var exp = n - 1;
            sb.Append(digits[0]);
            if (k > 1) sb.Append('.').Append(digits, 1, k - 1);
            sb.Append('e').Append(exp < 0 ? '-' : '+').Append(Math.Abs(exp).ToString(CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }

    /// <summary>JavaScript's <c>encodeURIComponent</c>: everything but <c>A-Z a-z 0-9 - _ . ! ~ * ' ( )</c> is percent-encoded (UTF-8).</summary>
    public static string EncodeUriComponent(string value) =>
        Uri.EscapeDataString(value).Replace("%21", "!").Replace("%2A", "*").Replace("%27", "'").Replace("%28", "(").Replace("%29", ")");
}
