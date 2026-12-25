using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Cache;
using Qodalis.Cli.Plugin.Weather;
using Qodalis.Cli.Tests.Config;

namespace Qodalis.Cli.Tests;

/// <summary>Mounted with the server, the weather API keeps its answers in the server's cache (namespace <c>weather</c>).</summary>
public sealed class WeatherSharedCacheTests
{
    [Fact]
    public async Task TheAnswersAreInTheServersCache_OneFetchForConcurrentCallers_AndAFailureIsNotKept()
    {
        var handler = new WeatherTestSupport.Handler();
        await using var h = await ConfigTestHost.StartAsync(cli => cli.AddWeather(o => o.HttpClient = new HttpClient(handler)));
        var both = await Task.WhenAll(h.Client.GetAsync("/api/v1/qcli/weather/current?location=paris"), h.Client.GetAsync("/api/v1/qcli/weather/forecast?location=Paris"));
        Assert.All(both, r => Assert.True(r.IsSuccessStatusCode));
        Assert.Equal(1, handler.Lookups);
        var keys = (await h.Service<CliCache>().KeysAsync("weather", "", 1, 10)).Items;
        Assert.Equal("weather:place:paris", Assert.Single(keys).Key);
        await h.Client.GetAsync("/api/v1/qcli/weather/current?location=paris");
        Assert.Equal(1, handler.Lookups);

        var failing = new WeatherTestSupport.Handler(System.Net.HttpStatusCode.InternalServerError);
        await using var h2 = await ConfigTestHost.StartAsync(cli => cli.AddWeather(o => o.HttpClient = new HttpClient(failing)));
        Assert.False((await h2.Client.GetAsync("/api/v1/qcli/weather/current?location=oslo")).IsSuccessStatusCode);
        Assert.Empty((await h2.Service<CliCache>().KeysAsync("weather", "", 1, 10)).Items);
    }
}
