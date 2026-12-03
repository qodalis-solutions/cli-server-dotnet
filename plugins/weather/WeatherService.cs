using System.Text.Json;

namespace Qodalis.Cli.Plugin.Weather;

/// <summary>
/// The weather API's source: wttr.in answers cached in memory per place (lower-cased, trimmed) for
/// <see cref="CacheDuration"/>, at most <see cref="CacheSize"/> places (the oldest dropped), shared by the current and
/// forecast routes. The commands fetch live and do not use it.
/// </summary>
public sealed class WeatherService
{
    /// <summary>How long an answer is reused.</summary>
    public static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(10);

    /// <summary>The most places kept.</summary>
    public const int CacheSize = 100;

    private readonly HttpClient _http;
    private readonly Func<string?>? _defaultLocation;
    private readonly TimeProvider _time;
    private readonly object _lock = new();
    // Insertion order = age: the first entry is the oldest
    private readonly Dictionary<string, LinkedListNode<Entry>> _entries = new(StringComparer.Ordinal);
    private readonly LinkedList<Entry> _order = new();

    private sealed record Entry(string Key, JsonElement Json, DateTimeOffset FetchedAt);

    /// <param name="httpClient">The client that calls wttr.in (default: the commands' shared client).</param>
    /// <param name="defaultLocation">The place when a request names none (default London).</param>
    /// <param name="time">The clock (tests).</param>
    public WeatherService(HttpClient? httpClient = null, Func<string?>? defaultLocation = null, TimeProvider? time = null)
    {
        _http = httpClient ?? CliWeatherCommandProcessor.SharedHttpClient;
        _defaultLocation = defaultLocation;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>The place asked for, trimmed, or the default place when it is missing or blank.</summary>
    public string Resolve(string? location) =>
        string.IsNullOrWhiteSpace(location) ? CliWeatherCommandProcessor.Fallback(_defaultLocation) : location.Trim();

    /// <summary>The current weather of <paramref name="query"/> (a resolved place).</summary>
    public async Task<WeatherCurrent> CurrentAsync(string query, CancellationToken cancellationToken)
    {
        var (json, fetchedAt) = await GetAsync(query, cancellationToken);
        return WeatherData.Current(json, query, fetchedAt);
    }

    /// <summary>The first <paramref name="days"/> days of the forecast of <paramref name="query"/> (a resolved place).</summary>
    public async Task<WeatherForecast> ForecastAsync(string query, int days, CancellationToken cancellationToken)
    {
        var (json, _) = await GetAsync(query, cancellationToken);
        return WeatherData.Forecast(json, query, days);
    }

    private async Task<(JsonElement Json, DateTimeOffset FetchedAt)> GetAsync(string query, CancellationToken cancellationToken)
    {
        var key = query.Trim().ToLowerInvariant();
        lock (_lock)
        {
            if (_entries.TryGetValue(key, out var node))
            {
                if (_time.GetUtcNow() - node.Value.FetchedAt < CacheDuration) return (node.Value.Json, node.Value.FetchedAt);
                _order.Remove(node);
                _entries.Remove(key);
            }
        }

        var json = await WeatherData.FetchAsync(_http, query, cancellationToken);
        // Only answers the mapping can read get here (FetchAsync checks them)
        var fetchedAt = _time.GetUtcNow();

        lock (_lock)
        {
            if (_entries.Remove(key, out var stale)) _order.Remove(stale);
            _entries[key] = _order.AddLast(new Entry(key, json, fetchedAt));
            while (_entries.Count > CacheSize)
            {
                _entries.Remove(_order.First!.Value.Key);
                _order.RemoveFirst();
            }
        }
        return (json, fetchedAt);
    }
}
