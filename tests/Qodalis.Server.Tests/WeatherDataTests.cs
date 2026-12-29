using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Weather;
using static Qodalis.Server.Tests.WeatherTestSupport;

namespace Qodalis.Server.Tests;

/// <summary>
/// The weather plugin's mapping of Open-Meteo's answers (shared by the commands and the API), the geocoding lookup
/// (place splitting, qualifier match, coordinates), the JS-compatible number and URL formatting.
/// </summary>
public sealed class WeatherDataTests
{
    private static WeatherCurrent Current(string currentJson, int offset = 0) => WeatherData.Current(WithCurrent(JsonNode.Parse(currentJson)!.AsObject(), offset), "x");

    [Fact]
    public void Current_RoundedNumbers_TheWmoCondition_TheCompassName_TheObservationTimeInUtc()
    {
        Assert.Equal(new WeatherCurrent("paris", "Paris, France", "Partly cloudy", 12, 10, 71, 14, "WSW", 10, 1016, "2026-12-03T10:15:00Z"),
            WeatherData.Current(Answer(Wx), "paris"));
    }

    [Fact]
    public void Current_RoundingIsHalfAwayFromZero_VisibilityToOneDecimal()
    {
        var c = Current("""{"temperature_2m":-0.5,"apparent_temperature":2.5,"wind_speed_10m":-2.5,"pressure_msl":0.4,"visibility":24140}""");
        Assert.Equal((-1d, 3d, -3d, 0d, 24.1), (c.TemperatureC, c.FeelsLikeC, c.WindKmh, c.PressureHpa, c.VisibilityKm));
        Assert.Equal(0d, Current("""{"temperature_2m":-0.4}""").TemperatureC);
        Assert.False(double.IsNegative(Current("""{"temperature_2m":-0.4}""").TemperatureC!.Value));
        Assert.Equal(0d, Current("""{"visibility":0}""").VisibilityKm);
        Assert.Equal(-3d, Current("""{"temperature_2m":-2.5}""").TemperatureC);
        Assert.Equal(3d, Current("""{"temperature_2m":2.5}""").TemperatureC);
        Assert.Equal(1d, Current("""{"temperature_2m":0.5}""").TemperatureC);
    }

    [Fact]
    public void Current_MissingOrNonNumericValuesAreNull_AnUnknownWeatherCodeIsNull()
    {
        var c = Current("""{"temperature_2m":"x","relative_humidity_2m":null,"weather_code":4,"pressure_msl":"1000","wind_speed_10m":"5"}""");
        Assert.Equal(new WeatherCurrent("x", "Paris, France", null, null, null, null, null, null, null, null, null), c);
        foreach (var time in new[] { "\"\"", "\"yesterday\"", "\"2026-13-03T11:15\"", "\"2026-12-03T25:15\"", "\"2026-12-03 11:15\"", "\"2026-02-30T10:00\"", "\"2026-12-03T10:75\"", "5", "null" })
            Assert.Null(Current($$"""{"time":{{time}}}""").ObservedAt);
        Assert.Equal("2026-12-03T10:15:00Z", Current("""{"time":" 2026-12-03T11:15 "}""", 3600).ObservedAt);
        // A weather code that is not a whole number is unknown
        Assert.Null(Current("""{"weather_code":61.5}""").Condition);
        Assert.Equal("Clear", Current("""{"weather_code":-0.0}""").Condition);
    }

    [Fact]
    public void Current_TheSixteenPointCompass_IndexIsFloorOfDegreesOver22Point5PlusHalf_Modulo16()
    {
        string? Dir(double deg) => Current($$"""{"wind_direction_10m":{{deg.ToString(CultureInfo.InvariantCulture)}}}""").WindDirection;
        Assert.Equal(["N", "N", "NNE", "NNE", "NE", "E", "S", "W", "N", "N", "N", "N", "NNE"],
            new[] { 0, 11.24, 11.25, 22.5, 45, 90, 180, 270, 348.75, 349, 359, 360, 382.5 }.Select(Dir));
        Assert.Equal("NNW", Dir(337.5));
        Assert.Equal("NNW", Dir(-22.5));
        Assert.Equal("N", Dir(-11.25 + 0.0001));
    }

    [Fact]
    public void Current_ObservedAtSubtractsTheUtcOffset_AlsoNegative_AlsoAcrossMidnight_MissingOffsetIsZero()
    {
        Assert.Equal("2026-12-07T13:15:00Z", Current("""{"time":"2026-12-07T22:15"}""", 32400).ObservedAt);
        Assert.Equal("2026-12-08T02:30:00Z", Current("""{"time":"2026-12-07T23:30"}""", -10800).ObservedAt);
        Assert.Equal("2026-12-06T23:10:00Z", Current("""{"time":"2026-12-07T00:10"}""", 3600).ObservedAt);
        var data = JsonNode.Parse(Wx)!.AsObject();
        data.Remove("utc_offset_seconds");
        Assert.Equal("2026-12-03T11:15:00Z", WeatherData.Current(Answer(data.ToJsonString()), "x").ObservedAt);
        data["utc_offset_seconds"] = "3600";
        Assert.Equal("2026-12-03T11:15:00Z", WeatherData.Current(Answer(data.ToJsonString()), "x").ObservedAt);
    }

    [Fact]
    public void Location_NameCountry_OrTheNameAlone()
    {
        Assert.Equal("Oslo", WeatherData.Current(Answer(Wx, "Oslo", null), "x").Location);
        Assert.Equal("Oslo", WeatherData.Current(Answer(Wx, "Oslo", ""), "x").Location);
    }

    [Fact]
    public void Forecast_TheWmoConditionAndRoundedMinMaxPerDay_NullWhenUnknown_LimitedToDays()
    {
        var forecast = WeatherData.Forecast(Answer(Wx), "paris");
        Assert.Equal(("paris", "Paris, France"), (forecast.Query, forecast.Location));
        Assert.Equal([
            new WeatherForecastDay("2026-12-03", "Light rain", 6, 11, 80),
            new WeatherForecastDay("2026-12-04", "Clear", 5, 9, 0),
            new WeatherForecastDay("2026-12-05", "Overcast", null, null, null),
        ], forecast.Days);
        Assert.Single(WeatherData.Forecast(Answer(Wx), "paris", 1).Days);
        // The rain chance is not rounded; a date that is no string is written like JS String()
        var odd = WeatherData.Forecast(Answer("""{"current":{},"daily":{"time":[null,5,1.5,true,"x"],"precipitation_probability_max":[12.5]}}"""), "x", 5);
        Assert.Equal(["", "5", "1.5", "true", "x"], odd.Days.Select(d => d.Date));
        Assert.Equal(12.5, odd.Days[0].Rain);
    }

    [Fact]
    public void Check_NeedsTheCurrentConditionsAndTheForecastDays()
    {
        foreach (var junk in new[] { "{}", """{"current":null,"daily":{"time":[]}}""", """{"current":{}}""", """{"current":{},"daily":{}}""", """{"current":{},"daily":{"time":"x"}}""", "[]", "5" })
            Assert.Equal("unexpected answer from Open-Meteo",
                Assert.Throws<InvalidOperationException>(() => WeatherData.Check(Answer(junk).Data)).Message);
        WeatherData.Check(Answer("""{"current":{},"daily":{"time":[]}}""").Data);
    }

    private static readonly string Texas = """{ "name": "Paris", "country": "United States", "country_code": "US", "admin1": "Texas", "latitude": 33.66094, "longitude": -95.55551 }""";
    private static readonly string France = """{ "name": "Paris", "country": "France", "country_code": "FR", "admin1": "Île-de-France Region", "latitude": 48.85341, "longitude": 2.3488 }""";
    private static readonly string TwoParis = $$"""{ "results": [{{Texas}}, {{France}}] }""";

    private static async Task<(WeatherAnswer Answer, List<string> Urls)> Lookup(string place, string geocoding = "")
    {
        var handler = new Handler(geocoding: geocoding.Length > 0 ? geocoding : TwoParis);
        var answer = await WeatherData.FetchAsync(new HttpClient(handler), place, default);
        return (answer, handler.Urls.ToList());
    }

    [Fact]
    public async Task Lookup_WithoutAQualifierTheFirstResultIsUsed()
    {
        var (answer, urls) = await Lookup("Paris");
        Assert.Equal(("Paris", "United States"), (answer.Name, answer.Country));
        Assert.Equal(ForecastUrl("33.66094", "-95.55551"), urls[1]);
    }

    [Theory]
    [InlineData("France")]
    [InlineData("france")]
    [InlineData("FR")]
    [InlineData("fr")]
    [InlineData("Île-de-France Region")]
    public async Task Lookup_AQualifierMatchesTheCountryTheCodeOrTheRegion_CaseInsensitive(string qualifier)
    {
        var (answer, urls) = await Lookup($"Paris, {qualifier}");
        Assert.Equal(("Paris", "France"), (answer.Name, answer.Country));
        Assert.Equal(GeocodingUrl("Paris"), urls[0]);
    }

    [Fact]
    public async Task Lookup_QualifierEdgeCases()
    {
        Assert.Equal("United States", (await Lookup("Paris,Texas")).Answer.Country);
        Assert.Equal("France", (await Lookup("  Paris  ,  fr ")).Answer.Country);
        // A qualifier that matches nothing falls back to the first result; only the first comma splits
        Assert.Equal("United States", (await Lookup("Paris, Atlantis")).Answer.Country);
        Assert.Equal(GeocodingUrl("Paris"), (await Lookup("Paris, France, Europe")).Urls[0]);
    }

    [Fact]
    public async Task Lookup_TheNameIsUrlEncodedLikeEncodeUriComponent()
    {
        Assert.Equal(GeocodingUrl("Sao%20Paulo"), (await Lookup("Sao Paulo, Brazil")).Urls[0]);
        Assert.Equal(GeocodingUrl("Z%C3%BCrich"), (await Lookup("Zürich")).Urls[0]);
        Assert.Equal(GeocodingUrl("a!b*c'd(e)f~g-h_i.j%26k%2Fl%3Fm"), (await Lookup("a!b*c'd(e)f~g-h_i.j&k/l?m")).Urls[0]);
    }

    [Fact]
    public async Task Lookup_ACoordinatePlaceIsNotGeocoded_AndIsNamedAsAsked()
    {
        var (answer, urls) = await Lookup(" 51.5 , -0.12 ");
        Assert.Equal(("51.5 , -0.12", (string?)null), (answer.Name, answer.Country));
        Assert.Equal([ForecastUrl("51.5", "-0.12")], urls);
        Assert.Equal("51.5 , -0.12", WeatherData.Current(answer, "q").Location);
        // The bounds; other shapes are names. Integer, padded and negative-zero coordinates are written like JS String(number)
        Assert.Equal([ForecastUrl("90", "180")], (await Lookup("90,180")).Urls);
        Assert.Equal([ForecastUrl("-90", "-180")], (await Lookup("-90,-180")).Urls);
        Assert.Equal([ForecastUrl("10", "20")], (await Lookup("10, 20")).Urls);
        Assert.Equal([ForecastUrl("51.5", "0")], (await Lookup("51.50,-0.0")).Urls);
        Assert.Equal([ForecastUrl("12.5", "7")], (await Lookup("012.50,007")).Urls);
        foreach (var odd in new[] { "91,10", "10,181", "1,2,3", "a,b", "1e1,2", ".5,1" })
            Assert.Contains("geocoding", (await Lookup(odd)).Urls[0]);
    }

    [Fact]
    public async Task Lookup_NotFound_AnErrorNamingThePlaceAsAsked()
    {
        var error = await Assert.ThrowsAsync<PlaceNotFoundException>(() => Lookup("Qzxqzx", "{}"));
        Assert.Equal("place not found: Qzxqzx", error.Message);
        error = await Assert.ThrowsAsync<PlaceNotFoundException>(() => Lookup("  Qzxqzx, Nowhere ", """{"results":[]}"""));
        Assert.Equal("place not found: Qzxqzx, Nowhere", error.Message);
    }

    [Fact]
    public async Task Lookup_ANon2xxAnswerIsAnHttpError()
    {
        var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            WeatherData.FetchAsync(new HttpClient(new Handler(HttpStatusCode.TooManyRequests)), "Paris", default));
        Assert.Equal("HTTP 429: Too Many Requests", error.Message);
    }

    [Theory]
    [InlineData(51.5, "51.5")]
    [InlineData(2.0, "2")]
    [InlineData(100.0, "100")]
    [InlineData(-0.0, "0")]
    [InlineData(0.1, "0.1")]
    [InlineData(48.85341, "48.85341")]
    [InlineData(-95.55551, "-95.55551")]
    [InlineData(0.000001, "0.000001")]
    [InlineData(1e-7, "1e-7")]
    [InlineData(1.5e-7, "1.5e-7")]
    [InlineData(0.0123, "0.0123")]
    [InlineData(1e20, "100000000000000000000")]
    [InlineData(1e21, "1e+21")]
    [InlineData(1.2345e25, "1.2345e+25")]
    [InlineData(123456789012345680000.0, "123456789012345680000")]
    [InlineData(5e-324, "5e-324")]
    [InlineData(double.MaxValue, "1.7976931348623157e+308")]
    [InlineData(-179.99999999999997, "-179.99999999999997")]
    [InlineData(0.30000000000000004, "0.30000000000000004")]
    public void JsNumber_IsTheShortestRoundTripLikeJavaScriptStringOfANumber(double value, string expected)
    {
        Assert.Equal(expected, WeatherData.JsNumber(value));
        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            Assert.Equal(expected, WeatherData.JsNumber(value));
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
    }
}
