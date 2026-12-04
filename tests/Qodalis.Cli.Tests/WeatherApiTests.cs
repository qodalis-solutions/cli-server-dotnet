using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Models;
using Qodalis.Cli.Plugin.Weather;
using Qodalis.Cli.Tests.Config;
using Qodalis.Cli.Tests.Helpers;

namespace Qodalis.Cli.Tests;

/// <summary>
/// The weather plugin's API (<c>/api/v1/qcli/weather/current</c> and <c>/forecast</c>, wttr.in answered by a fake
/// handler), its cache, its protection on a protected server and the Console's Weather page.
/// </summary>
public sealed class WeatherApiTests : IDisposable
{
    private const string Api = "/api/v1/qcli/weather";

    private const string Answer = """
        {
          "current_condition": [{ "temp_C": "12", "FeelsLikeC": "10", "humidity": "71", "windspeedKmph": "14", "winddir16Point": "WSW",
                                  "weatherDesc": [{ "value": "Partly cloudy" }], "visibility": "10", "pressure": "", "localObsDateTime": "2026-12-03 10:15 AM" }],
          "nearest_area": [{ "areaName": [{ "value": "Paris" }], "country": [{ "value": "France" }] }],
          "weather": [
            { "date": "2026-12-03", "maxtempC": "11", "mintempC": "6", "hourly": [{}, {}, {}, {}, { "weatherDesc": [{ "value": "Light rain" }], "chanceofrain": "80" }] },
            { "date": "2026-12-04", "maxtempC": "7.5", "mintempC": "-1", "hourly": [{}, {}, {}, {}, { "weatherDesc": [{ "value": "Sunny" }], "chanceofrain": "0" }] },
            { "date": "2026-12-05", "maxtempC": "n/a", "mintempC": "2", "hourly": [{}, {}, {}, {}, { "weatherDesc": [{ "value": "Cloudy" }] }] }
          ]
        }
        """;

    private readonly List<string> _dirs = [];

    public void Dispose()
    {
        foreach (var dir in _dirs) Directory.Delete(dir, true);
    }

    /// <summary>Answers every request with <paramref name="status"/> and <paramref name="body"/>, recording the requests.</summary>
    private sealed class FakeHandler(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private static async Task<(ConfigTestHost Host, FakeHandler Handler, ManualTimeProvider Time)> StartAsync(
        HttpStatusCode status = HttpStatusCode.OK, string body = Answer, Func<string?>? defaultLocation = null)
    {
        var handler = new FakeHandler(status, body);
        var time = new ManualTimeProvider();
        time.SetUtcNow(new DateTimeOffset(2026, 12, 3, 10, 15, 0, TimeSpan.Zero));
        var host = await ConfigTestHost.StartAsync(cli => cli.AddWeather(o =>
        {
            o.HttpClient = new HttpClient(handler);
            o.DefaultLocation = defaultLocation;
            o.TimeProvider = time;
        }));
        return (host, handler, time);
    }

    private static async Task<(HttpStatusCode Status, string Body)> GetAsync(ConfigTestHost h, string path)
    {
        var res = await h.Client.GetAsync(path);
        return (res.StatusCode, await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public void TheMapping_GivesTheContractsObjects_NullForUnusableNumbers()
    {
        using var doc = JsonDocument.Parse(Answer);
        var current = WeatherData.Current(doc.RootElement, "paris", new DateTimeOffset(2026, 12, 3, 12, 15, 0, TimeSpan.FromHours(2)));
        Assert.Equal(new WeatherCurrent("paris", "Paris, France", "Partly cloudy", 12, 10, 71, 14, "WSW", 10, null, "2026-12-03T10:15:00Z"), current);

        var forecast = WeatherData.Forecast(doc.RootElement, "paris");
        Assert.Equal(("paris", "Paris, France", 3), (forecast.Query, forecast.Location, forecast.Days.Count));
        Assert.Equal(new WeatherForecastDay("2026-12-03", "Light rain", 6, 11, 80), forecast.Days[0]);
        Assert.Equal(new WeatherForecastDay("2026-12-04", "Sunny", -1, 7.5, 0), forecast.Days[1]);
        Assert.Equal(new WeatherForecastDay("2026-12-05", "Cloudy", 2, null, null), forecast.Days[2]);
        Assert.Single(WeatherData.Forecast(doc.RootElement, "paris", 1).Days);

        // An answer without the place, the conditions or the days is unusable; missing values are null
        using var empty = JsonDocument.Parse("{}");
        Assert.Equal("unexpected answer from wttr.in", Assert.Throws<InvalidOperationException>(() => WeatherData.Check(empty.RootElement)).Message);
        WeatherData.Check(doc.RootElement);
        using var bare = JsonDocument.Parse("""
            { "current_condition": [{}], "nearest_area": [{ "areaName": [{ "value": "Atlantis" }] }], "weather": [{ "hourly": [] }] }
            """);
        WeatherData.Check(bare.RootElement);
        Assert.Equal(new WeatherCurrent("x", "Atlantis", null, null, null, null, null, null, null, null, null),
            WeatherData.Current(bare.RootElement, "x", new DateTimeOffset(2026, 12, 3, 10, 15, 0, 450, TimeSpan.Zero)));
        Assert.Equal(new WeatherForecastDay("", null, null, null, null), Assert.Single(WeatherData.Forecast(bare.RootElement, "x").Days));
    }

    [Fact]
    public async Task Current_200_CamelCaseInTheContractsOrder()
    {
        var (h, handler, _) = await StartAsync();
        await using var _ = h;
        var (status, body) = await GetAsync(h, $"{Api}/current?location=%20Paris%20");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(
            "{\"query\":\"Paris\",\"location\":\"Paris, France\",\"condition\":\"Partly cloudy\",\"temperatureC\":12,\"feelsLikeC\":10," +
            "\"humidity\":71,\"windKmh\":14,\"windDirection\":\"WSW\",\"visibilityKm\":10,\"pressureHpa\":null," +
            "\"observedAt\":\"2026-12-03T10:15:00Z\"}", body);
        Assert.Equal("https://wttr.in/Paris?format=j1", Assert.Single(handler.Requests).RequestUri!.ToString());
    }

    [Fact]
    public async Task Forecast_200_ThreeDaysByDefault_OrTheDaysAsked()
    {
        var (h, _, _) = await StartAsync();
        await using var _ = h;
        var (status, body) = await GetAsync(h, $"{Api}/forecast?location=Paris");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(
            "{\"query\":\"Paris\",\"location\":\"Paris, France\",\"days\":[" +
            "{\"date\":\"2026-12-03\",\"condition\":\"Light rain\",\"minC\":6,\"maxC\":11,\"rain\":80}," +
            "{\"date\":\"2026-12-04\",\"condition\":\"Sunny\",\"minC\":-1,\"maxC\":7.5,\"rain\":0}," +
            "{\"date\":\"2026-12-05\",\"condition\":\"Cloudy\",\"minC\":2,\"maxC\":null,\"rain\":null}]}", body);

        using var one = JsonDocument.Parse((await GetAsync(h, $"{Api}/forecast?location=Paris&days=%201%20")).Body);
        Assert.Equal(1, one.RootElement.GetProperty("days").GetArrayLength());
        // Missing is the default; blank and repeated are refused
        using var missing = JsonDocument.Parse((await GetAsync(h, $"{Api}/forecast?location=Paris")).Body);
        Assert.Equal(3, missing.RootElement.GetProperty("days").GetArrayLength());
        Assert.Equal(HttpStatusCode.BadRequest, (await GetAsync(h, $"{Api}/forecast?location=Paris&days=")).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await GetAsync(h, $"{Api}/forecast?location=Paris&days=%20")).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await GetAsync(h, $"{Api}/forecast?location=Paris&days=1&days=2")).Status);
    }

    [Fact]
    public async Task WithoutALocation_TheDefaultPlace_ElseLondon()
    {
        var place = "  Berlin ";
        var (h, handler, _) = await StartAsync(defaultLocation: () => place);
        await using var _ = h;
        using (var doc = JsonDocument.Parse((await GetAsync(h, $"{Api}/current")).Body))
            Assert.Equal("Berlin", doc.RootElement.GetProperty("query").GetString());
        place = "";
        using (var doc = JsonDocument.Parse((await GetAsync(h, $"{Api}/forecast?location=%20%20")).Body))
            Assert.Equal("London", doc.RootElement.GetProperty("query").GetString());
        Assert.Equal(["https://wttr.in/Berlin?format=j1", "https://wttr.in/London?format=j1"], handler.Requests.Select(r => r.RequestUri!.ToString()));
    }

    [Theory]
    [InlineData("forecast?days=0")]
    [InlineData("forecast?days=4")]
    [InlineData("forecast?days=two")]
    [InlineData("forecast?days=1.5")]
    [InlineData("forecast?days=%2B2")]
    [InlineData("forecast?days=-1")]
    public async Task BadDays_400(string path)
    {
        var (h, handler, _) = await StartAsync();
        await using var _ = h;
        Assert.Equal((HttpStatusCode.BadRequest, "{\"error\":\"days must be a number from 1 to 3\"}"), await GetAsync(h, $"{Api}/{path}"));
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("current")]
    [InlineData("forecast")]
    public async Task ALocationOver100Characters_400(string route)
    {
        var (h, handler, _) = await StartAsync();
        await using var _ = h;
        Assert.Equal((HttpStatusCode.BadRequest, "{\"error\":\"location is too long (100 characters at most)\"}"),
            await GetAsync(h, $"{Api}/{route}?location={new string('a', 101)}"));
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(h, $"{Api}/{route}?location={new string('a', 100)}")).Status);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task AFailedOrUnusableAnswer_502()
    {
        var (down, _, _) = await StartAsync(HttpStatusCode.ServiceUnavailable, "down");
        await using (down)
        {
            Assert.Equal((HttpStatusCode.BadGateway, "{\"error\":\"failed to fetch weather data: HTTP 503: Service Unavailable\"}"),
                await GetAsync(down, $"{Api}/current?location=Paris"));
            Assert.Equal(HttpStatusCode.BadGateway, (await GetAsync(down, $"{Api}/forecast?location=Paris")).Status);
        }

        var (empty, handler, _) = await StartAsync(body: "{}");
        await using (empty)
        {
            var (status, body) = await GetAsync(empty, $"{Api}/current?location=Paris");
            Assert.Equal(HttpStatusCode.BadGateway, status);
            Assert.Equal("{\"error\":\"failed to fetch weather data: unexpected answer from wttr.in\"}", body);
            // An unusable answer is not cached
            await GetAsync(empty, $"{Api}/current?location=Paris");
            Assert.Equal(2, handler.Requests.Count);
        }
    }

    [Fact]
    public async Task OneUpstreamCall_ServesBothRoutes_PerPlace_For10Minutes()
    {
        var (h, handler, time) = await StartAsync();
        await using var _ = h;
        await GetAsync(h, $"{Api}/current?location=Paris");
        await GetAsync(h, $"{Api}/forecast?location=%20PARIS");
        using (var doc = JsonDocument.Parse((await GetAsync(h, $"{Api}/current?location=paris")).Body))
        {
            // The query asked for, and the time of the cached answer
            Assert.Equal("paris", doc.RootElement.GetProperty("query").GetString());
            Assert.Equal("2026-12-03T10:15:00Z", doc.RootElement.GetProperty("observedAt").GetString());
        }
        Assert.Single(handler.Requests);

        await GetAsync(h, $"{Api}/current?location=Rome");
        Assert.Equal(2, handler.Requests.Count);

        time.Advance(TimeSpan.FromMinutes(10));
        using (var doc = JsonDocument.Parse((await GetAsync(h, $"{Api}/current?location=Paris")).Body))
            Assert.Equal("2026-12-03T10:25:00Z", doc.RootElement.GetProperty("observedAt").GetString());
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task TheCacheKeeps100Places_DroppingTheOldest()
    {
        var handler = new FakeHandler(HttpStatusCode.OK, Answer);
        var service = new WeatherService(new HttpClient(handler));
        for (var i = 0; i <= WeatherService.CacheSize; i++) await service.CurrentAsync($"place{i}", default);
        await service.CurrentAsync("place100", default);
        await service.CurrentAsync("place1", default);
        Assert.Equal(101, handler.Requests.Count);
        await service.CurrentAsync("place0", default);
        Assert.Equal(102, handler.Requests.Count);
    }

    [Fact]
    public async Task OnAProtectedServer_ASignedInCaller_NoPermission()
    {
        var handler = new FakeHandler(HttpStatusCode.OK, Answer);
        await using var h = await UsersTestHost.StartAsync(o => o.ProtectServer = true,
            configureCli: cli => cli.AddWeather(o => o.HttpClient = new HttpClient(handler)));
        var root = await h.RootTokenAsync();
        var nobody = await h.UserWithPermissionsAsync(root, "nobody");

        await UsersTestHost.AssertErrorAsync(await h.GetAsync($"{Api}/current?location=Paris"), 401);
        await UsersTestHost.AssertErrorAsync(await h.GetAsync($"{Api}/forecast?location=Paris"), 401);
        Assert.Empty(handler.Requests);
        Assert.Equal(HttpStatusCode.OK, (await h.GetAsync($"{Api}/current?location=Paris", nobody)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await h.GetAsync($"{Api}/forecast?location=Paris", nobody)).StatusCode);
        Assert.Null(Security.CliRoutePolicy.Resolve("GET", $"{Api}/current").Permission);
    }

    [Fact]
    public async Task ThePage_IsAbsentWithoutABuild()
    {
        var assembly = typeof(CliWeatherController).Assembly;
        var builder = new CliBuilder(new ServiceCollection()).AddWeather();
        var embedded = CliBuilder.EmbeddedConsoleModule(assembly, "weather") != null;
        // Present only when this build of the package embeds the module (its npm package or the sibling Console build)
        Assert.Equal(embedded, builder.ConsoleExtensions.Any(e => e.Id == "weather"));

        await using var h = await ConfigTestHost.StartAsync(cli => cli.ConfigureConsoleModule("weather", null).AddWeather());
        Assert.DoesNotContain(h.Service<CliConsoleExtensions>().All, e => e.Id == "weather");
        Assert.Equal(HttpStatusCode.NotFound, (await h.Client.GetAsync("/qcli/modules/weather/extension.js")).StatusCode);
    }

    [Fact]
    public async Task ThePage_WithABuild_IsServedAndRegistered()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"qcli-weather-page-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        _dirs.Add(dir);
        File.WriteAllText(Path.Combine(dir, "extension.js"), "/*! @qodalis/console-module-weather 1.0.0-beta.34 */\nexport default {};");
        File.WriteAllText(Path.Combine(dir, "extension.css"), ".w{}");
        using var files = new PhysicalFileProvider(dir);

        await using var h = await ConfigTestHost.StartAsync(cli => cli.ConfigureConsoleModule("weather", files).AddWeather());
        var extension = Assert.Single(h.Service<CliConsoleExtensions>().All, e => e.Id == "weather");
        Assert.Equal(("Weather", "🌤️", "system", 100, (string?)null), (extension.Title, extension.Icon, extension.Group, extension.Order, extension.Permission));
        Assert.Equal(["overview"], extension.Widgets);
        Assert.Equal(("@qodalis/console-module-weather", "1.0.0-beta.34"), (extension.Package, extension.Version));
        Assert.Equal(["de", "es", "fr", "it", "ja", "ko", "pt", "ro", "ru", "zh"], extension.Titles!.Keys.Order());
        Assert.Equal(("Tiempo", "Météo", "Wetter", "Tempo", "Meteo", "天気", "날씨", "天气", "Погода", "Vremea"),
            (extension.Titles["es"], extension.Titles["fr"], extension.Titles["de"], extension.Titles["pt"], extension.Titles["it"],
             extension.Titles["ja"], extension.Titles["ko"], extension.Titles["zh"], extension.Titles["ru"], extension.Titles["ro"]));
        Assert.Matches(@"^/qcli/modules/weather/extension\.js\?v=[0-9a-f]{12}$", extension.Entry);
        Assert.Matches(@"^/qcli/modules/weather/extension\.css\?v=[0-9a-f]{12}$", Assert.Single(extension.Styles!));

        var js = await h.Client.GetAsync("/qcli/modules/weather/extension.js");
        Assert.Equal(HttpStatusCode.OK, js.StatusCode);
        Assert.Equal("no-cache", js.Headers.CacheControl?.ToString());
    }

    [Fact]
    public async Task ThePluginEntry_AddsTheApiAndPage_WithTheSettingAsTheDefaultPlace()
    {
        await using var h = await ConfigTestHost.StartAsync(cli => cli.AddPlugin<WeatherPluginEntry>(new { defaultLocation = "Paris" }));
        Assert.Equal("Paris", h.Service<WeatherService>().Resolve(null));
        Assert.Equal("Rome", h.Service<WeatherService>().Resolve(" Rome "));
        // The route is mapped: a bad request is answered before any fetch
        Assert.Equal(HttpStatusCode.BadRequest, (await h.Client.GetAsync($"{Api}/forecast?days=9")).StatusCode);
    }

    [Theory]
    [InlineData("2026-12-03 10:15 AM", true)]
    [InlineData("2026-12-03 9:05 pm", true)]
    [InlineData("2026-02-30 10:15 AM", false)]
    [InlineData("2026-12-03 13:15 PM", false)]
    [InlineData("2026-12-03 10:75 AM", false)]
    [InlineData("2026-12-03T10:15:00Z", false)]
    [InlineData("", false)]
    public void ObservedAt_IsNullWithoutAParseableObservationTime(string localObsDateTime, bool observed)
    {
        using var doc = JsonDocument.Parse(Answer.Replace("2026-12-03 10:15 AM", localObsDateTime));
        var current = Qodalis.Cli.Plugin.Weather.WeatherData.Current(doc.RootElement, "Paris", new DateTimeOffset(2026, 12, 3, 10, 15, 0, TimeSpan.Zero));
        Assert.Equal(observed ? "2026-12-03T10:15:00Z" : null, current.ObservedAt);
    }
}
