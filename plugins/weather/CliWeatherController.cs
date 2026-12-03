using System.Globalization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Qodalis.Cli.Plugin.Weather;

/// <summary>
/// The weather API (<c>/api/v1/qcli/weather</c>), the Console's Weather page reads it: the current weather and the
/// forecast of a place, from wttr.in through <see cref="WeatherService"/> (cached for 10 minutes). On a protected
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
    public Task<IActionResult> Current([FromQuery] string? location, CancellationToken cancellationToken)
    {
        if (InvalidLocation(location) is { } error) return Task.FromResult(error);
        return FetchAsync(() => weather.CurrentAsync(weather.Resolve(location), cancellationToken), cancellationToken);
    }

    /// <summary>The forecast of <paramref name="location"/>, <paramref name="days"/> days (1 to 3, default 3).</summary>
    [HttpGet("forecast")]
    public Task<IActionResult> Forecast([FromQuery] string? location, [FromQuery] string? days, CancellationToken cancellationToken)
    {
        if (InvalidLocation(location) is { } error) return Task.FromResult(error);
        var count = 3;
        // Blank is the default; else digits only, 1 to 3
        if (!string.IsNullOrWhiteSpace(days) && (!int.TryParse(days.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out count) || count is < 1 or > 3))
            return Task.FromResult<IActionResult>(Error(StatusCodes.Status400BadRequest, "days must be a number from 1 to 3"));
        return FetchAsync(() => weather.ForecastAsync(weather.Resolve(location), count, cancellationToken), cancellationToken);
    }

    private IActionResult? InvalidLocation(string? location) =>
        location != null && location.Trim().Length > MaxLocationLength
            ? Error(StatusCodes.Status400BadRequest, $"location is too long ({MaxLocationLength} characters at most)")
            : null;

    /// <summary>200 with the answer; 502 <c>failed to fetch weather data: &lt;message&gt;</c> when wttr.in fails or answers something unusable.</summary>
    private async Task<IActionResult> FetchAsync<T>(Func<Task<T>> fetch, CancellationToken cancellationToken)
    {
        try
        {
            return Ok(await fetch());
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return Error(StatusCodes.Status502BadGateway, $"failed to fetch weather data: {ex.Message}");
        }
    }

    private ObjectResult Error(int status, string message) => StatusCode(status, new { error = message });
}
