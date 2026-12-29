using Qodalis.Server.Abstractions.Health;

namespace Qodalis.Server.Plugin.Weather;

/// <summary>
/// Open-Meteo in the health list (<c>weather</c>, contract 37): listed when the host starts (unknown until the first call), ok when it answered
/// (any status below 500: an unknown place is not a failure), failing when it could not be reached or answered 5xx, taken out when the host stops.
/// The commands and the API share one watched client, so every call counts.
/// </summary>
internal sealed class WeatherHealth
{
    private volatile QdPluginHealthHandle? _handle;

    /// <summary>Lists the entry (the host starts).</summary>
    public void Start(IQdServiceHealth? health) => _handle = QdPluginHealth.Register(health, "weather", "Weather", "Open-Meteo");

    /// <summary>Takes the entry out of the list; calls still in flight no longer report (the host stops).</summary>
    public void Stop() => _handle?.Unregister();

    /// <summary>A client that calls through <paramref name="inner"/> and reports what happened.</summary>
    public HttpClient Watch(HttpClient inner) => new(new WatchedHandler(inner, this));

    private sealed class WatchedHandler(HttpClient inner, WeatherHealth owner) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            try
            {
                // The outer client marked the request as sent; the inner one takes a copy (Open-Meteo is only read: no body)
                using var copy = new HttpRequestMessage(request.Method, request.RequestUri) { Version = request.Version, VersionPolicy = request.VersionPolicy };
                foreach (var header in request.Headers) copy.Headers.TryAddWithoutValidation(header.Key, header.Value);
                var response = await inner.SendAsync(copy, cancellationToken).ConfigureAwait(false);
                if ((int)response.StatusCode >= 500) owner._handle?.Failing($"HTTP {(int)response.StatusCode}: {response.ReasonPhrase}");
                else owner._handle?.Ok();
                return response;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // A caller that gave up is not Open-Meteo failing; a timeout or a refused connection is
                owner._handle?.Failing(ex);
                throw;
            }
        }
    }
}

internal sealed class WeatherHealthStartup(WeatherHealth health, IQdServiceHealth? registry) : Microsoft.Extensions.Hosting.IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        health.Start(registry);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        health.Stop();
        return Task.CompletedTask;
    }
}
