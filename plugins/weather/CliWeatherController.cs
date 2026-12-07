using System.Globalization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Qodalis.Cli.Plugin.Weather;

/// <summary>
/// The weather API (<c>/api/v1/qcli/weather</c>), the Console's Weather page reads it: the current weather and the
/// forecast of a place, from Open-Meteo through <see cref="WeatherService"/> (cached for 10 minutes). On a protected
/// server any signed-in caller may read it (no permission, like the commands).
/// </summary>
[ApiController]
[Route("api/v1/qcli/weather")]
public sealed class CliWeatherController(WeatherService weather) : ControllerBase
{
    /// <summary>The longest place accepted.</summary>
    public const int MaxLocationLength = 100;

    /// <summary>The current weather of <paramref name="location"/> (default: the plugin's <c>defaultLocation</c>).</summary>
    [HttpGet("current")]
    public Task<IActionResult> Current(CancellationToken cancellationToken)
    {
        var location = AskedLocation();
        if (InvalidLocation(location) is { } error) return Task.FromResult(error);
        return FetchAsync(() => weather.CurrentAsync(weather.Resolve(location), cancellationToken), cancellationToken);
    }

    /// <summary>The forecast of <paramref name="location"/>, <paramref name="days"/> days (1 to 3, default 3).</summary>
    [HttpGet("forecast")]
    public Task<IActionResult> Forecast(CancellationToken cancellationToken)
    {
        var location = AskedLocation();
        if (InvalidLocation(location) is { } error) return Task.FromResult(error);
        var count = 3;
        // Missing: 3; anything else must be 1 to 3 in digits (blank, 1.5 or a repeated days is 400)
        var raw = Request.Query["days"];
        if (raw.Count > 0 && (raw.Count > 1 || !int.TryParse((raw[0] ?? string.Empty).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out count) || count is < 1 or > 3))
            return Task.FromResult<IActionResult>(Error(StatusCodes.Status400BadRequest, "days must be a number from 1 to 3"));
        return FetchAsync(() => weather.ForecastAsync(weather.Resolve(location), count, cancellationToken), cancellationToken);
    }

    /// <summary>The <c>location</c> query value; null when missing or repeated (Express gives an array, which the default place replaces).</summary>
    private string? AskedLocation()
    {
        var raw = Request.Query["location"];
        return raw.Count == 1 ? raw[0] : null;
    }

    private IActionResult? InvalidLocation(string? location) =>
        location != null && location.Trim().Length > MaxLocationLength
            ? Error(StatusCodes.Status400BadRequest, $"location is too long ({MaxLocationLength} characters at most)")
            : null;

    /// <summary>200 with the answer; 404 <c>place not found: &lt;place&gt;</c>; 502 <c>failed to fetch weather data: &lt;message&gt;</c> when Open-Meteo fails or answers something unusable.</summary>
    private async Task<IActionResult> FetchAsync<T>(Func<Task<T>> fetch, CancellationToken cancellationToken)
    {
        try
        {
            return Ok(await fetch());
        }
        catch (PlaceNotFoundException ex)
        {
            return Error(StatusCodes.Status404NotFound, ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return Error(StatusCodes.Status502BadGateway, $"failed to fetch weather data: {ex.Message}");
        }
    }

    private ObjectResult Error(int status, string message) => StatusCode(status, new { error = message });
}
