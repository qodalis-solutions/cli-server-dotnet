using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Qodalis.Server.Abstractions.Net;
using Qodalis.Server.Abstractions.Site;

namespace Qodalis.Server.Plugin.Weather;

/// <summary>Where the weather plugin finds the site plugin's block service (<c>site.blocks</c>): bound to the plugin when the loader started it, else the shared one. Null while the site plugin is not there.</summary>
public sealed class WeatherSiteBlocks(Func<ISiteBlocks?> resolve)
{
    public ISiteBlocks? Get() => resolve();
}

/// <summary>
/// The anonymous forecast of the weather plugin, for the block <c>weather:forecast</c> of the site plugin (and anything else on a public page): <c>GET /api/qd/weather/public/forecast?city=&amp;units=metric|imperial</c>.
/// It answers only while the block pack is registered and switched on (the site plugin decides, this route obeys: 404 otherwise), asks Open-Meteo once per place and cache lifetime (an unknown place is remembered as long), makes
/// at most <see cref="UpstreamCallsPerMinute"/> upstream lookups a minute for everybody and answers each address (<see cref="QdClientAddress.Key"/>: IPv6 by its /56) at most <see cref="RequestsPerMinute"/> times a minute. No CORS header unless a site on
/// its own host name asks from its own origin. The answer has no credentials and says nothing of what the upstream said when it failed.
/// </summary>
[ApiController]
[Route(Prefix)]
public sealed class WeatherPublicController(WeatherService weather, WeatherSiteBlocks blocks, WeatherPublicState state) : ControllerBase
{
    /// <summary>The address the route is mounted at (also the <c>publicRoutes</c> entry of the block pack).</summary>
    public const string Prefix = "/api/qd/weather/public";

    public const int MaxCityLength = 100;
    public const int RequestsPerMinute = 60;
    public const int UpstreamCallsPerMinute = 30;

    private static readonly Regex City = new(@"^[\p{L}\p{M}][\p{L}\p{M} .,'’-]*\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static double? ToF(double? c) => c is null ? null : Math.Round(c.Value * 9 / 5 + 32, MidpointRounding.AwayFromZero);

    [HttpGet("forecast")]
    public async Task<IActionResult> Forecast([FromQuery] string[]? city, [FromQuery] string[]? units, CancellationToken ct)
    {
        var set = blocks.Get();
        if (set == null || !set.Has(WeatherBlockPack.Id)) return NotFound(new { error = "not found" });
        if (!state.Requests.Allow(QdClientAddress.Key(HttpContext.Connection.RemoteIpAddress?.ToString()) ?? "unknown")) return await Send(set, 429, new { error = "too many requests" });
        if (city is not { Length: 1 } || units is { Length: > 1 }) return await Send(set, 400, new { error = "city is required; city and units are text" });
        var place = Regex.Replace(city[0].Trim(), @"\s+", " ");
        if (place.Length == 0 || place.Length > MaxCityLength || !City.IsMatch(place)) return await Send(set, 400, new { error = $"city is a place name of letters, spaces and - ' . , ({MaxCityLength} characters at most)" });
        var unit = units is { Length: 1 } && units[0].Length > 0 ? units[0] : "metric";
        if (unit is not ("metric" or "imperial")) return await Send(set, 400, new { error = "units is metric or imperial" });
        var key = place.ToLowerInvariant();
        var hit = state.Answer(key);
        if (hit == null)
        {
            if (!state.Upstream.Allow("upstream"))
            {
                // over the cap for everybody together: an older answer is better than none
                hit = state.Stale(key);
                if (hit == null) return await Send(set, 503, new { error = "the forecast is busy, try again in a minute" });
            }
            else
            {
                try
                {
                    hit = new WeatherPublicState.Cached(state.Now(), await weather.ForecastAsync(place, 3, ct), false);
                }
                catch (PlaceNotFoundException)
                {
                    // an unknown place is remembered too (as long as an answer), so a made-up name costs one lookup; a failure of the upstream is not
                    hit = new WeatherPublicState.Cached(state.Now(), null, true);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    return await Send(set, 502, new { error = "the forecast is not available now" });
                }
                state.Remember(key, hit);
            }
        }
        if (hit.Missing) return await Send(set, 404, new { error = "place not found" }, "public, max-age=300");
        var imperial = unit == "imperial";
        return await Send(set, 200, new
        {
            location = hit.Forecast!.Location, units = unit,
            days = hit.Forecast.Days.Select(d => new { date = d.Date, condition = d.Condition, min = imperial ? ToF(d.MinC) : d.MinC, max = imperial ? ToF(d.MaxC) : d.MaxC, rain = d.Rain }).ToList(),
        }, "public, max-age=300");
    }

    private async Task<IActionResult> Send(ISiteBlocks set, int status, object body, string cacheControl = "no-store")
    {
        Response.Headers.CacheControl = cacheControl;
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        Response.Headers.Vary = "Origin";
        // No CORS by default: the block runs on the server's own origin. A site on its own host name may read it, and only that origin.
        var origin = Request.Headers.Origin.ToString();
        if (origin.Length > 0 && await set.OriginAllowedAsync(origin)) Response.Headers.AccessControlAllowOrigin = origin;
        return StatusCode(status, body);
    }
}

/// <summary>What the public forecast keeps in memory: the answers by place (500, 10 minutes, unknown places too), the per-address and the upstream limiters.</summary>
public sealed class WeatherPublicState(TimeProvider? time = null)
{
    public sealed record Cached(DateTimeOffset At, WeatherForecast? Forecast, bool Missing);

    private const int Entries = 500;
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly object _lock = new();
    private readonly LinkedList<string> _order = new();
    private readonly Dictionary<string, (Cached Value, LinkedListNode<string> Node)> _answers = new(StringComparer.Ordinal);

    public MinuteLimiter Requests { get; } = new(WeatherPublicController.RequestsPerMinute, () => time ?? TimeProvider.System);
    public MinuteLimiter Upstream { get; } = new(WeatherPublicController.UpstreamCallsPerMinute, () => time ?? TimeProvider.System);

    public DateTimeOffset Now() => _time.GetUtcNow();

    /// <summary>A fresh answer for a place, or null.</summary>
    public Cached? Answer(string key)
    {
        lock (_lock) return _answers.TryGetValue(key, out var e) && _time.GetUtcNow() - e.Value.At < Lifetime ? e.Value : null;
    }

    /// <summary>An answer however old.</summary>
    public Cached? Stale(string key)
    {
        lock (_lock) return _answers.TryGetValue(key, out var e) ? e.Value : null;
    }

    public void Remember(string key, Cached value)
    {
        lock (_lock)
        {
            if (_answers.Remove(key, out var old)) _order.Remove(old.Node);
            _answers[key] = (value, _order.AddLast(key));
            while (_answers.Count > Entries)
            {
                _answers.Remove(_order.First!.Value);
                _order.RemoveFirst();
            }
        }
    }

    /// <summary>A sliding-minute limiter per key (in memory, capped at 5,000 keys).</summary>
    public sealed class MinuteLimiter(int limit, Func<TimeProvider> time)
    {
        private const int MaxKeys = 5000;
        private readonly object _lock = new();
        private readonly Dictionary<string, List<long>> _hits = new(StringComparer.Ordinal);
        private readonly LinkedList<string> _order = new();
        private readonly Dictionary<string, LinkedListNode<string>> _nodes = new(StringComparer.Ordinal);

        public bool Allow(string key)
        {
            var now = time().GetUtcNow().ToUnixTimeMilliseconds();
            lock (_lock)
            {
                var recent = (_hits.GetValueOrDefault(key) ?? []).Where(at => now - at < 60_000).ToList();
                if (recent.Count >= limit)
                {
                    _hits[key] = recent;
                    return false;
                }
                recent.Add(now);
                _hits[key] = recent;
                if (_nodes.Remove(key, out var node)) _order.Remove(node);
                _nodes[key] = _order.AddLast(key);
                if (_hits.Count > MaxKeys)
                {
                    var oldest = _order.First!.Value;
                    _order.RemoveFirst();
                    _nodes.Remove(oldest);
                    _hits.Remove(oldest);
                }
                return true;
            }
        }
    }
}
