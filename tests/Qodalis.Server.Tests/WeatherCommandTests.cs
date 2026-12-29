using System.Net;
using System.Text;
using Qodalis.Server.Models;
using Qodalis.Server.Plugin.Weather;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Config;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

/// <summary>
/// The weather plugin's commands on output v2 (Open-Meteo answered by a fake handler): <c>weather</c> /
/// <c>weather current</c> (progress, heading, typed key-value), <c>weather forecast</c> / <c>fc</c> (progress, heading,
/// table), the v1 plain text, and failed fetches (the progress fails, an error, exit 1).
/// </summary>
public sealed class WeatherCommandTests
{
    private static async Task<(ConfigTestHost Host, WeatherTestSupport.Handler Handler)> StartAsync(HttpStatusCode status = HttpStatusCode.OK,
        string forecast = WeatherTestSupport.Wx, Func<string?>? defaultLocation = null, string geocoding = WeatherTestSupport.Geo)
    {
        var handler = new WeatherTestSupport.Handler(status, forecast, geocoding);
        var host = await ConfigTestHost.StartAsync(qd => qd.AddModule(new WeatherModule(defaultLocation, new HttpClient(handler))));
        return (host, handler);
    }

    private static Task<OutputCommands.Result> Stream(ConfigTestHost h, string line) =>
        OutputCommands.StreamAsync(h.Client, h.Service<ICliCommandRegistry>(), line);

    private static Task<(int ExitCode, string Text)> Plain(ConfigTestHost h, string line) =>
        ConfigCommands.PlainAsync(h.Client, h.Service<ICliCommandRegistry>(), line);

    private const string CurrentText =
        "Fetching the weather for Paris\nWeather for Paris, France\nCondition: Partly cloudy\nTemperature (°C): 12\nFeels like (°C): 10\n" +
        "Humidity (%): 71\nWind (km/h): 14\nWind direction: WSW\nVisibility (km): 10\nPressure (hPa): 1016";

    [Fact]
    public async Task Current_V1PlainText_AndTheWeatherAloneIsCurrent()
    {
        var (h, handler) = await StartAsync();
        await using var _ = h;
        Assert.Equal((0, CurrentText), await Plain(h, "weather current Paris"));
        Assert.Equal((0, CurrentText), await Plain(h, "weather Paris"));
        Assert.Equal((0, CurrentText), await Plain(h, "weather --location Paris"));
        Assert.Equal([WeatherTestSupport.GeocodingUrl("Paris"), WeatherTestSupport.ForecastUrl("48.85341", "2.3488")], handler.Urls.Take(2));
        Assert.Equal("qodalis-cli/1.0", string.Join(' ', handler.Requests[0].Headers.GetValues("User-Agent")));
        // The commands fetch live: a geocoding and a forecast request per command
        Assert.Equal(6, handler.Requests.Count);
    }

    [Fact]
    public async Task Current_V2_ProgressThenHeadingAndTypedKeyValue()
    {
        var (h, _) = await StartAsync(defaultLocation: () => "New York");
        await using var __ = h;
        var result = await Stream(h, "weather");
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(["ProgressOutput", "HeadingOutput", "KeyValueOutput"], result.Blocks.Select(b => b.GetType().Name));
        var progress = Assert.IsType<ProgressOutput>(result.Blocks[0]);
        Assert.Equal(("progress-1", "Fetching the weather for New York", true, (string?)null), (progress.Id, progress.Label, progress.Done, progress.Tone));
        var heading = Assert.IsType<HeadingOutput>(result.Blocks[1]);
        Assert.Equal(("Weather for Paris, France", 2), (heading.Text, heading.Level));
        var entries = Assert.IsType<KeyValueOutput>(result.Blocks[2]).Entries!;
        Assert.Equal(["Condition", "Temperature (°C)", "Feels like (°C)", "Humidity (%)", "Wind (km/h)", "Wind direction", "Visibility (km)", "Pressure (hPa)"],
            entries.Select(e => e.Key));
        Assert.Equal([null, "number", "number", "number", "number", null, "number", "number"], entries.Select(e => e.Type));
        Assert.Equal("12", entries[1].Value!.ToString());
        Assert.Equal("10", entries[6].Value!.ToString());
    }

    [Fact]
    public async Task Forecast_V2AndV1_ATablePerDay_NonNumbersAreNull()
    {
        var (h, _) = await StartAsync();
        await using var __ = h;
        var result = await Stream(h, "weather forecast Paris");
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(["ProgressOutput", "HeadingOutput", "TableOutput"], result.Blocks.Select(b => b.GetType().Name));
        Assert.Equal("Fetching the forecast for Paris", Assert.IsType<ProgressOutput>(result.Blocks[0]).Label);
        Assert.Equal("3-day forecast for Paris, France", Assert.IsType<HeadingOutput>(result.Blocks[1]).Text);
        var table = Assert.IsType<TableOutput>(result.Blocks[2]);
        Assert.Equal(["date text Date", "condition text Condition", "min number Min (°C)", "max number Max (°C)", "rain number Rain (%)"],
            table.Columns!.Select(c => $"{c.Key} {c.Type} {c.Title}"));
        Assert.Null(table.RowCommands);
        Assert.Equal(string.Join('\n',
            "Fetching the forecast for Paris",
            "3-day forecast for Paris, France",
            "Date | Condition | Min (°C) | Max (°C) | Rain (%)",
            "2026-12-03 | Light rain | 6 | 11 | 80",
            "2026-12-04 | Clear | 5 | 9 | 0",
            "2026-12-05 | Overcast |  |  | "), result.Text);
        Assert.Equal((0, result.Text), await Plain(h, "weather fc Paris"));
    }

    [Fact]
    public async Task AFailedFetch_TheProgressFails_ThenAnError_Exit1()
    {
        var (h, _) = await StartAsync(HttpStatusCode.ServiceUnavailable, "down");
        await using var __ = h;
        var result = await Stream(h, "weather Paris");
        Assert.Equal(1, result.ExitCode);
        var progress = Assert.IsType<ProgressOutput>(result.Blocks[0]);
        Assert.Equal((true, "error"), (progress.Done, progress.Tone));
        var error = Assert.IsType<TextOutput>(result.Blocks[1]);
        Assert.Equal(("error", "Error: failed to fetch weather data: HTTP 503: Service Unavailable"), (error.Style, error.Value));
        var forecast = await Stream(h, "weather forecast Paris");
        Assert.Equal(1, forecast.ExitCode);
        Assert.Equal("Error: failed to fetch forecast data: HTTP 503: Service Unavailable", Assert.IsType<TextOutput>(forecast.Blocks[^1]).Value);
        Assert.Equal(1, (await Plain(h, "weather Paris")).ExitCode);
    }

    [Fact]
    public async Task AnAnswerWithoutTheFields_IsAFailedFetch()
    {
        var (h, _) = await StartAsync(forecast: "{}");
        await using var __ = h;
        var result = await Stream(h, "weather current Paris");
        Assert.Equal(1, result.ExitCode);
        Assert.Equal("Error: failed to fetch weather data: unexpected answer from Open-Meteo", Assert.IsType<TextOutput>(result.Blocks[^1]).Value);
    }

    [Fact]
    public async Task AnUnknownPlace_TheProgressFails_ThenAPlaceNotFoundError_Exit1_NoForecastRequest()
    {
        var (h, handler) = await StartAsync(geocoding: "{}");
        await using var __ = h;
        var result = await Stream(h, "weather current Qzxqzx");
        Assert.Equal(1, result.ExitCode);
        var progress = Assert.IsType<ProgressOutput>(result.Blocks[0]);
        Assert.Equal((true, "error"), (progress.Done, progress.Tone));
        Assert.Equal("Error: failed to fetch weather data: place not found: Qzxqzx", Assert.IsType<TextOutput>(result.Blocks[^1]).Value);
        var forecast = await Stream(h, "weather forecast Qzxqzx");
        Assert.Equal("Error: failed to fetch forecast data: place not found: Qzxqzx", Assert.IsType<TextOutput>(forecast.Blocks[^1]).Value);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("not json")]
    [InlineData("""{"current":{"time":"x"}}""")]
    public async Task TheTextHandlers_AnUnusableAnswer_IsAFailedFetch_NotAnException(string forecast)
    {
        var http = new HttpClient(new WeatherTestSupport.Handler(forecast: forecast));
        var current = await CliWeatherCommandProcessor.FetchWeather(http, "Paris", CancellationToken.None);
        Assert.StartsWith("Error: failed to fetch weather data: ", current);
        var days = await CliWeatherCommandProcessor.FetchForecast(http, "Paris", CancellationToken.None);
        Assert.StartsWith("Error: failed to fetch forecast data: ", days);
        if (forecast == "{}")
        {
            Assert.Equal("Error: failed to fetch weather data: unexpected answer from Open-Meteo", current);
            Assert.Equal("Error: failed to fetch forecast data: unexpected answer from Open-Meteo", days);
        }
    }
}
