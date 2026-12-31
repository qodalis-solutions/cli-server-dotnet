using System.Net;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Net;
using Qodalis.Server.Plugin.Weather;
using static Qodalis.Server.Tests.SiteApi;

namespace Qodalis.Server.Tests;

/// <summary>
/// The weather plugin as the example of a block pack (port of <c>weather-block.test.ts</c>): it offers the block <c>weather:forecast</c> to the site builder when the host starts, owns its anonymous forecast route (which answers
/// only while the pack is on: 404 otherwise), asks Open-Meteo once per place, and limits by the shared client-address key.
/// </summary>
public abstract class WeatherBlockTests(SiteStoreKind kind) : SiteTestBase(kind)
{
    private const string Route = "/api/qd/weather/public/forecast";

    private async Task<WeatherTestSupport.Handler> StartWeather(string forecast = WeatherTestSupport.Wx, string geocoding = WeatherTestSupport.Geo)
    {
        var handler = new WeatherTestSupport.Handler(HttpStatusCode.OK, forecast, geocoding);
        await Start(qd: c => c.AddWeather(o => o.HttpClient = new HttpClient(handler)));
        return handler;
    }

    [Fact]
    public async Task TheWeatherPluginOffersItsBlockWhenTheHostStarts_AsItsOwnPack_WithTheScriptAndTheRoutes_AndTakesItBackWhenItStops()
    {
        await StartWeather();
        var pack = (await A.Get("/block-packs/weather")).Body!;
        pack.AssertHolds("""{ "id": "weather", "plugin": "weather", "scripts": true, "disabled": false, "publicRoutes": ["/api/qd/weather/public/"], "blocks": [{ "type": "weather:forecast", "name": "Weather forecast" }] }""");
        var script = await A.Get("/block-packs/weather/files/js/weather.js");
        Assert.Equal(200, script.Status);
        Assert.Contains("/api/qd/weather/public/forecast", script.Text);
        Assert.DoesNotContain("innerHTML", script.Text);
        Assert.Contains("credentials: 'omit'", script.Text);
        var site = await A.Site();
        Assert.Contains((await A.Get($"/catalog?site={Id(site)}")).Body!["blocks"]!.AsArray(), b => b!["type"]!.GetValue<string>() == "weather:forecast");
        await H.Host.StopAsync();
        Assert.False(H.Service.Blocks.Registered("weather"));
    }

    [Fact]
    public async Task ASwitchedOffPackAnswers404OnItsPublicRoute_SwitchedOnAgainItAnswers200_AndWithoutThePackTheRouteIs404()
    {
        await StartWeather();
        Assert.Equal(200, (await A.Fetch($"{Route}?city=Paris")).Status);
        Assert.True((await A.Put("/block-packs/weather/disabled", new { disabled = true })).Body!["disabled"]!.GetValue<bool>());
        var off = await A.Fetch($"{Route}?city=Paris");
        Assert.Equal(404, off.Status);
        Assert.Equal("""{"error":"not found"}""", off.Text);
        Assert.False((await A.Put("/block-packs/weather/disabled", new { disabled = false })).Body!["disabled"]!.GetValue<bool>());
        Assert.Equal(200, (await A.Fetch($"{Route}?city=Paris")).Status);
        H.Service.Blocks.Unregister("weather");
        Assert.Equal(404, (await A.Fetch($"{Route}?city=Paris")).Status);
    }

    [Fact]
    public async Task TheForecastIsPublic_NoCredentials_ImperialIsConverted_TheCityAndUnitsAreChecked_AnUnknownPlaceIsRemembered()
    {
        var handler = await StartWeather();
        var ok = await A.Fetch($"{Route}?city=Paris");
        Assert.Equal(200, ok.Status);
        Assert.Equal(("public, max-age=300", "nosniff"), (ok.Header("Cache-Control"), ok.Header("X-Content-Type-Options")));
        Assert.Null(ok.Header("Access-Control-Allow-Origin"));
        Assert.Equal(("Paris, France", "metric", 3), (ok.Body!["location"]!.GetValue<string>(), ok.Body["units"]!.GetValue<string>(), ok.Body["days"]!.AsArray().Count));
        ok.Body["days"]![0].AssertHolds("""{ "date": "2026-12-03", "condition": "Light rain", "min": 6, "max": 11, "rain": 80 }""");
        var imperial = (await A.Fetch($"{Route}?city=Paris&units=imperial")).Body!;
        Assert.Equal((43, 52), (imperial["days"]![0]!["min"]!.GetValue<int>(), imperial["days"]![0]!["max"]!.GetValue<int>()));
        // one lookup for the place however it is spelled or asked
        await A.Fetch($"{Route}?city=PARIS");
        await A.Fetch($"{Route}?city=%20paris%20%20");
        Assert.Equal(1, handler.Lookups);
        Assert.Equal(400, (await A.Fetch(Route)).Status);
        Assert.Equal(400, (await A.Fetch($"{Route}?city=Paris&city=Rome")).Status);
        Assert.Equal(400, (await A.Fetch($"{Route}?city=Pa<ris")).Status);
        Assert.Equal(400, (await A.Fetch($"{Route}?city={new string('a', 101)}")).Status);
        Assert.Equal(400, (await A.Fetch($"{Route}?city=Paris&units=kelvin")).Status);
    }

    [Fact]
    public async Task AnUnknownPlaceCostsOneLookup_TheUpstreamFailureSaysNothingOfTheUpstream()
    {
        var handler = await StartWeather(geocoding: """{ "results": [] }""");
        for (var i = 0; i < 3; i++)
        {
            var missing = await A.Fetch($"{Route}?city=Atlantis");
            Assert.Equal((404, """{"error":"place not found"}"""), (missing.Status, missing.Text));
        }
        Assert.Equal(1, handler.Lookups);
        var broken = new WeatherTestSupport.Handler(HttpStatusCode.InternalServerError);
        var other = new HttpClient(broken);
        await DisposeAsync();
        await Start(qd: c => c.AddWeather(o => o.HttpClient = other));
        var failed = await A.Fetch($"{Route}?city=Paris");
        Assert.Equal((502, """{"error":"the forecast is not available now"}"""), (failed.Status, failed.Text));
    }

    [Fact]
    public async Task EachAddressMayAskSixtyTimesAMinute_AndTheAddressIsCountedByTheSharedKey_IPv6By56_IPv4MappedAsIPv4()
    {
        await StartWeather();
        for (var i = 0; i < 60; i++) Assert.Equal(200, (await A.Fetch($"{Route}?city=Paris")).Status);
        Assert.Equal(429, (await A.Fetch($"{Route}?city=Paris")).Status);
        Assert.Equal("203.0.113.9", QdClientAddress.Key("::ffff:203.0.113.9"));
        Assert.Equal(QdClientAddress.Key("2001:db8:1:2:3:4:5:6"), QdClientAddress.Key("2001:db8:1:2:ffff::1"));
        Assert.NotEqual(QdClientAddress.Key("2001:db8:1:2:3:4:5:6"), QdClientAddress.Key("2001:db8:1:200::1"));
        // the site actions count by the same key
        Assert.Equal(QdClientAddress.Key("2001:db8:1:2:3:4:5:6"), Qodalis.Server.Plugin.Site.SitePressLimiter.IpKey("2001:db8:1:2:3:4:5:6"));
    }

    [Fact]
    public async Task OnlyASiteOnItsOwnHostNameMayReadTheRouteFromItsOwnOrigin_NoCorsHeaderOtherwise()
    {
        await StartWeather();
        var site = await A.Site("""{ "pathPrefix": "", "hosts": ["www.example.com"] }""");
        await A.Publish(Id(site), [Id(site, "homePageId")]);
        H.Service.InvalidateRouting();
        var allowed = await A.Fetch($"{Route}?city=Paris", configure: r => r.Headers.TryAddWithoutValidation("Origin", "https://www.example.com"));
        Assert.Equal("https://www.example.com", allowed.Header("Access-Control-Allow-Origin"));
        Assert.Contains("Origin", allowed.Header("Vary"));
        var stranger = await A.Fetch($"{Route}?city=Paris", configure: r => r.Headers.TryAddWithoutValidation("Origin", "https://evil.example"));
        Assert.Null(stranger.Header("Access-Control-Allow-Origin"));
    }

    [Theory]
    [InlineData("http://www.example.com", "http://www.example.com")]
    [InlineData("https://www.example.com:443", null)]
    [InlineData("https://www.example.com:8443", null)]
    [InlineData("http://www.example.com:9999", null)]
    [InlineData("ftp://www.example.com", null)]
    [InlineData("HTTPS://WWW.EXAMPLE.COM", null)]
    [InlineData("https://www.example.com/", null)]
    [InlineData("https://www.example.com.evil.example", null)]
    public async Task TheOriginIsComparedWholeSchemeHostAndPort_AndTheAnswerIsTheOriginOfTheSiteNotTheHeader(string origin, string? expected)
    {
        await StartWeather();
        var site = await A.Site("""{ "pathPrefix": "", "hosts": ["www.example.com"] }""");
        await A.Publish(Id(site), [Id(site, "homePageId")]);
        H.Service.InvalidateRouting();
        var res = await A.Fetch($"{Route}?city=Paris", configure: r => r.Headers.TryAddWithoutValidation("Origin", origin));
        Assert.Equal(expected, res.Header("Access-Control-Allow-Origin"));
    }
}

public sealed class WeatherBlockMemoryTests() : WeatherBlockTests(SiteStoreKind.Memory);

public sealed class WeatherBlockSqliteTests() : WeatherBlockTests(SiteStoreKind.Sqlite);
