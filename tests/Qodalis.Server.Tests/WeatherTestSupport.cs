using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Weather;

namespace Qodalis.Server.Tests;

/// <summary>Open-Meteo answers and a fake handler for the weather tests (Open-Meteo is never called).</summary>
internal static class WeatherTestSupport
{
    public const string GeocodingHost = "geocoding-api.open-meteo.com";

    /// <summary>The geocoder's answer for Paris (one result).</summary>
    public const string Geo = """
        { "results": [{ "name": "Paris", "country": "France", "country_code": "FR", "admin1": "Île-de-France Region", "latitude": 48.85341, "longitude": 2.3488 }] }
        """;

    /// <summary>A forecast answer (the first day has every value, the second misses the maxima's tail, the third has none).</summary>
    public const string Wx = """
        {
          "utc_offset_seconds": 3600,
          "current": { "time": "2026-12-03T11:15", "temperature_2m": 12.4, "apparent_temperature": 9.5, "relative_humidity_2m": 71, "weather_code": 2,
                       "wind_speed_10m": 13.5, "wind_direction_10m": 250, "pressure_msl": 1016.2, "visibility": 10040 },
          "daily": {
            "time": ["2026-12-03", "2026-12-04", "2026-12-05"],
            "weather_code": [61, 0, 3],
            "temperature_2m_max": [10.6, 9.4],
            "temperature_2m_min": [5.5, 4.6],
            "precipitation_probability_max": [80, 0]
          }
        }
        """;

    public static string GeocodingUrl(string encodedName) => $"https://{GeocodingHost}/v1/search?name={encodedName}&count=10&language=en&format=json";

    public static string ForecastUrl(string latitude, string longitude) =>
        $"https://api.open-meteo.com/v1/forecast?latitude={latitude}&longitude={longitude}&current=temperature_2m,apparent_temperature,relative_humidity_2m,weather_code,wind_speed_10m,wind_direction_10m,pressure_msl,visibility&daily=weather_code,temperature_2m_max,temperature_2m_min,precipitation_probability_max&timezone=auto&forecast_days=3&wind_speed_unit=kmh";

    /// <summary>The Open-Meteo answer of a JSON text, as the mapping gets it.</summary>
    public static WeatherAnswer Answer(string json, string name = "Paris", string? country = "France") =>
        new(name, country, JsonDocument.Parse(json).RootElement.Clone());

    /// <summary><see cref="Wx"/> with another <c>current</c> and offset.</summary>
    public static WeatherAnswer WithCurrent(JsonObject current, int offset = 0)
    {
        var data = JsonNode.Parse(Wx)!.AsObject();
        data["utc_offset_seconds"] = offset;
        data["current"] = current;
        return Answer(data.ToJsonString());
    }

    /// <summary>
    /// Answers the geocoder with <c>geocoding</c> and the forecast with <c>forecast</c> (status <c>status</c>), recording
    /// the requests.
    /// </summary>
    public sealed class Handler(HttpStatusCode status = HttpStatusCode.OK, string forecast = Wx, string geocoding = Geo) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        public IEnumerable<string> Urls => Requests.Select(r => r.RequestUri!.OriginalString);

        public int Lookups => Requests.Count(r => r.RequestUri!.Host == GeocodingHost);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            var body = request.RequestUri!.Host == GeocodingHost ? geocoding : forecast;
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }
}
