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
/// The weather plugin's API (<c>/api/v1/qcli/weather/current</c> and <c>/forecast</c>, Open-Meteo answered by a fake
/// handler), its cache, its protection on a protected server and the Console's Weather page.
/// </summary>
public sealed class WeatherApiTests : IDisposable
{
    private const string Api = "/api/v1/qcli/weather";

    private readonly List<string> _dirs = [];

    public void Dispose()
    {
        foreach (var dir in _dirs) Directory.Delete(dir, true);
    }

    private static async Task<(ConfigTestHost Host, WeatherTestSupport.Handler Handler, ManualTimeProvider Time)> StartAsync(
        HttpStatusCode status = HttpStatusCode.OK, string forecast = WeatherTestSupport.Wx, Func<string?>? defaultLocation = null,
        string geocoding = WeatherTestSupport.Geo)
    {
        var handler = new WeatherTestSupport.Handler(status, forecast, geocoding);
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

    private static string Geocoding(string encodedName) => WeatherTestSupport.GeocodingUrl(encodedName);

    private static string Forecast(string lat, string lon) => WeatherTestSupport.ForecastUrl(lat, lon);

    [Fact]
    public async Task Current_200_CamelCaseInTheContractsOrder()
    {
        var (h, handler, _) = await StartAsync();
        await using var _ = h;
        var (status, body) = await GetAsync(h, $"{Api}/current?location=%20paris%20");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(
            "{\"query\":\"paris\",\"location\":\"Paris, France\",\"condition\":\"Partly cloudy\",\"temperatureC\":12,\"feelsLikeC\":10," +
            "\"humidity\":71,\"windKmh\":14,\"windDirection\":\"WSW\",\"visibilityKm\":10,\"pressureHpa\":1016," +
            "\"observedAt\":\"2026-12-03T10:15:00Z\"}", body);
        Assert.Equal([Geocoding("paris"), Forecast("48.85341", "2.3488")], handler.Urls);
        Assert.Equal("qodalis-cli/1.0", string.Join(' ', handler.Requests[0].Headers.GetValues("User-Agent")));
    }

    [Theory]
    [InlineData("current")]
    [InlineData("forecast")]
    public async Task ARepeatedLocation_IsIgnored_TheDefaultPlaceIsUsed_LikeNode(string route)
    {
        var (h, handler, _) = await StartAsync(defaultLocation: () => "Berlin");
        await using var _ = h;
        var (status, _) = await GetAsync(h, $"{Api}/{route}?location=Paris&location=London");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(Geocoding("Berlin"), handler.Urls.First());
        // Even two over-long values are not a 400: Node ignores the array
        var longValue = new string('a', 101);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(h, $"{Api}/{route}?location={longValue}&location={longValue}")).Status);
    }

    [Fact]
    public async Task Forecast_200_ThreeDaysByDefault_OrTheDaysAsked()
    {
        var (h, _, _) = await StartAsync();
        await using var _ = h;
        var (status, body) = await GetAsync(h, $"{Api}/forecast?location=paris");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(
            "{\"query\":\"paris\",\"location\":\"Paris, France\",\"days\":[" +
            "{\"date\":\"2026-12-03\",\"condition\":\"Light rain\",\"minC\":6,\"maxC\":11,\"rain\":80}," +
            "{\"date\":\"2026-12-04\",\"condition\":\"Clear\",\"minC\":5,\"maxC\":9,\"rain\":0}," +
            "{\"date\":\"2026-12-05\",\"condition\":\"Overcast\",\"minC\":null,\"maxC\":null,\"rain\":null}]}", body);

        using var one = JsonDocument.Parse((await GetAsync(h, $"{Api}/forecast?location=Paris&days=%201%20")).Body);
        Assert.Equal(1, one.RootElement.GetProperty("days").GetArrayLength());
        using var two = JsonDocument.Parse((await GetAsync(h, $"{Api}/forecast?location=Paris&days=2")).Body);
        Assert.Equal(2, two.RootElement.GetProperty("days").GetArrayLength());
        // Blank and repeated are refused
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
        Assert.Equal([Geocoding("Berlin"), Geocoding("London")], handler.Urls.Where(u => u.Contains("geocoding")));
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
        Assert.Equal(1, handler.Lookups);
    }

    [Fact]
    public async Task AFailedOrUnusableAnswer_502_NotCached()
    {
        var (down, downHandler, _) = await StartAsync(HttpStatusCode.ServiceUnavailable, "down");
        await using (down)
        {
            Assert.Equal((HttpStatusCode.BadGateway, "{\"error\":\"failed to fetch weather data: HTTP 503: Service Unavailable\"}"),
                await GetAsync(down, $"{Api}/current?location=Paris"));
            Assert.Equal(HttpStatusCode.BadGateway, (await GetAsync(down, $"{Api}/forecast?location=Paris")).Status);
            Assert.Equal(2, downHandler.Requests.Count);
        }

        foreach (var junk in new[] { """{"error":true,"reason":"Parameter latitude is invalid"}""", """{"current":{"time":"x"}}""", """{"daily":{"time":[]}}""", "[]", "\"x\"" })
        {
            var (empty, _, _) = await StartAsync(forecast: junk);
            await using (empty)
            {
                var (status, body) = await GetAsync(empty, $"{Api}/forecast?location=nowhere");
                Assert.Equal((HttpStatusCode.BadGateway, "{\"error\":\"failed to fetch weather data: unexpected answer from Open-Meteo\"}"), (status, body));
            }
        }

        // A geocoding hit without usable coordinates is unusable too
        var (nocoords, _, _) = await StartAsync(geocoding: """{"results":[{"name":"X","latitude":"1","longitude":2}]}""");
        await using (nocoords)
            Assert.Equal((HttpStatusCode.BadGateway, "{\"error\":\"failed to fetch weather data: unexpected answer from Open-Meteo\"}"),
                await GetAsync(nocoords, $"{Api}/current?location=x"));
    }

    [Theory]
    [InlineData("""{"generationtime_ms":0.1}""")]
    [InlineData("""{"results":[]}""")]
    [InlineData("""{"results":[null,5]}""")]
    public async Task APlaceTheGeocoderDoesNotKnow_404_TheForecastIsNotRequested_NotCached(string geocoding)
    {
        var (h, handler, _) = await StartAsync(geocoding: geocoding);
        await using var _ = h;
        foreach (var route in new[] { "current", "forecast" })
            Assert.Equal((HttpStatusCode.NotFound, "{\"error\":\"place not found: Qzxqzx\"}"), await GetAsync(h, $"{Api}/{route}?location=%20Qzxqzx%20"));
        Assert.Equal([Geocoding("Qzxqzx"), Geocoding("Qzxqzx")], handler.Urls);
    }

    [Fact]
    public async Task OneLookup_ServesBothRoutes_PerPlace_For10Minutes()
    {
        var (h, handler, time) = await StartAsync();
        await using var _ = h;
        await GetAsync(h, $"{Api}/current?location=Paris");
        await GetAsync(h, $"{Api}/forecast?location=%20PARIS");
        using (var doc = JsonDocument.Parse((await GetAsync(h, $"{Api}/current?location=paris")).Body))
            // The query asked for; the observation time is Open-Meteo's, not the time of the fetch
            Assert.Equal(("paris", "2026-12-03T10:15:00Z"), (doc.RootElement.GetProperty("query").GetString(), doc.RootElement.GetProperty("observedAt").GetString()));
        Assert.Equal(2, handler.Requests.Count);

        await GetAsync(h, $"{Api}/current?location=Rome");
        Assert.Equal(4, handler.Requests.Count);

        time.Advance(TimeSpan.FromMinutes(10));
        await GetAsync(h, $"{Api}/current?location=Paris");
        Assert.Equal(6, handler.Requests.Count);
    }

    [Fact]
    public async Task TheCacheKeeps100Places_DroppingTheOldest()
    {
        var handler = new WeatherTestSupport.Handler();
        var service = new WeatherService(new HttpClient(handler));
        for (var i = 0; i <= WeatherService.CacheSize; i++) await service.CurrentAsync($"place{i}", default);
        await service.CurrentAsync("place100", default);
        await service.CurrentAsync("place1", default);
        Assert.Equal(101, handler.Lookups);
        await service.CurrentAsync("place0", default);
        Assert.Equal(102, handler.Lookups);
    }

    [Fact]
    public async Task OnAProtectedServer_ASignedInCaller_NoPermission()
    {
        var handler = new WeatherTestSupport.Handler();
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
}
