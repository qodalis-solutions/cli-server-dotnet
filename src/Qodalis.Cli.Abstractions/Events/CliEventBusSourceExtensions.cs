namespace Qodalis.Cli.Abstractions.Events;

/// <summary>Stamps a source on the events a bus reference publishes.</summary>
public static class CliEventBusSourceExtensions
{
    /// <summary>
    /// A view of <paramref name="bus"/> that stamps <paramref name="source"/> on every event published without one (an
    /// explicit <see cref="CliEventPublishOptions.Source"/> wins); <c>Subscribe</c> passes through. A plugin takes its
    /// bus from the container and keeps <c>bus.ForSource("my-plugin")</c>, so its events are identified by plugin.
    /// </summary>
    /// <returns><paramref name="bus"/> itself when it is null or <paramref name="source"/> is empty.</returns>
    [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(bus))]
    public static ICliEventBus? ForSource(this ICliEventBus? bus, string source) =>
        bus == null || string.IsNullOrWhiteSpace(source) ? bus : new SourceStampedEventBus(bus, source);

    private sealed class SourceStampedEventBus(ICliEventBus inner, string source) : ICliEventBus
    {
        public Task PublishAsync(string type, object? data = null, CliEventAudience? audience = null, CancellationToken cancellationToken = default) =>
            inner.PublishAsync(type, data, audience, new CliEventPublishOptions(Source: source), cancellationToken);

        public Task PublishAsync(string type, object? data, CliEventAudience? audience, CliEventPublishOptions? options,
            CancellationToken cancellationToken = default) =>
            inner.PublishAsync(type, data, audience,
                string.IsNullOrEmpty(options?.Source) ? (options ?? new CliEventPublishOptions()) with { Source = source } : options,
                cancellationToken);

        public IDisposable Subscribe(string pattern, Func<CliEvent, CancellationToken, Task> handler) => inner.Subscribe(pattern, handler);
    }
}
