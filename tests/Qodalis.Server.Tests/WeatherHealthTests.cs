using System.Net;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Health;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Weather;
using Qodalis.Server.Tests.Config;

namespace Qodalis.Server.Tests;

/// <summary>Open-Meteo is in the health list from the start (<c>weather</c>): unknown until a call was made, failing when it cannot be reached or answers 5xx, gone when the host stops (contract 37, 38).</summary>
public sealed class WeatherHealthTests
{
    private const string Api = "/api/v1/qd/weather";

    private sealed class Switch : HttpMessageHandler
    {
        public string Mode = "ok";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Mode == "down") throw new HttpRequestException("Name or service not known (api.open-meteo.com:443)");
            if (Mode == "error") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            var body = request.RequestUri!.Host == WeatherTestSupport.GeocodingHost ? WeatherTestSupport.Geo : WeatherTestSupport.Wx;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private static Task<ConfigTestHost> StartAsync(Switch handler) =>
        ConfigTestHost.StartAsync(qd => qd.AddWeather(o => o.HttpClient = new HttpClient(handler)));

    private static QdServiceStatus? Entry(ConfigTestHost h) => h.Service<IQdServiceHealth>().GetAll().FirstOrDefault(s => s.Id == "weather");

    [Fact]
    public async Task IsListedAtStartAsUnknown_OkAfterAnAnswer_FailingWhenItCannotBeReachedOrAnswers5xx_OkAgainAfter()
    {
        var handler = new Switch();
        await using var h = await StartAsync(handler);
        var listed = Entry(h)!;
        Assert.Equal(("Weather", "Open-Meteo", "unknown"), (listed.Name, listed.Description, listed.State));

        Assert.Equal(HttpStatusCode.OK, (await h.Client.GetAsync($"{Api}/current?location=paris")).StatusCode);
        Assert.Equal("ok", Entry(h)!.State);

        handler.Mode = "down";
        await h.Client.GetAsync($"{Api}/current?location=lyon");
        var down = Entry(h)!;
        Assert.Equal("failing", down.State);
        Assert.Contains("api.open-meteo.com", down.LastError);

        handler.Mode = "error";
        await h.Client.GetAsync($"{Api}/current?location=nice");
        Assert.Equal("failing", Entry(h)!.State);

        handler.Mode = "ok";
        await h.Client.GetAsync($"{Api}/current?location=paris2");
        Assert.Equal("ok", Entry(h)!.State);
    }

    [Fact]
    public async Task AnUnknownPlaceIsNotAFailure()
    {
        await using var h = await ConfigTestHost.StartAsync(qd => qd.AddWeather(o =>
            o.HttpClient = new HttpClient(new WeatherTestSupport.Handler(geocoding: "{}"))));
        Assert.Equal(HttpStatusCode.NotFound, (await h.Client.GetAsync($"{Api}/current?location=nowhere")).StatusCode);
        Assert.Equal("ok", Entry(h)!.State);
    }

    [Fact]
    public async Task TheEntryLeavesTheListWhenTheHostStops_AndALateAnswerDoesNotBringItBack()
    {
        var handler = new Switch();
        var h = await StartAsync(handler);
        var health = h.Service<IQdServiceHealth>();
        var weather = h.Service<WeatherService>();
        Assert.NotNull(Entry(h));
        await h.DisposeAsync();
        Assert.DoesNotContain(health.GetAll(), s => s.Id == "weather");
        // a request still in flight answers after the stop
        await weather.CurrentAsync("paris", CancellationToken.None);
        Assert.DoesNotContain(health.GetAll(), s => s.Id == "weather");
    }
}
