namespace Qodalis.Server.Abstractions.Events;

/// <summary>Stamps a source on the events a bus reference publishes.</summary>
public static class QdEventBusSourceExtensions
{
    /// <summary>
    /// A view of <paramref name="bus"/> that stamps <paramref name="source"/> on every event it publishes (an
    /// <see cref="QdEventPublishOptions.Source"/> is ignored: a plugin cannot name another source; only the host's own bus
    /// reference may). A plugin takes its bus from the container and keeps <c>bus.ForSource("my-plugin")</c>, so its events are
    /// identified by plugin and cannot forge another plugin's types.
    /// </summary>
    /// <returns><paramref name="bus"/> itself when it is null or <paramref name="source"/> is empty.</returns>
    [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(bus))]
    public static IQdEventBus? ForSource(this IQdEventBus? bus, string source) =>
        bus == null || string.IsNullOrWhiteSpace(source) ? bus : new SourceStampedEventBus(bus, source);

    private sealed class SourceStampedEventBus(IQdEventBus inner, string source) : IQdEventBus
    {
        public Task PublishAsync(string type, object? data = null, QdEventAudience? audience = null, CancellationToken cancellationToken = default) =>
            inner.PublishAsync(type, data, audience, new QdEventPublishOptions(Source: source), cancellationToken);

        public Task PublishAsync(string type, object? data, QdEventAudience? audience, QdEventPublishOptions? options,
            CancellationToken cancellationToken = default) =>
            inner.PublishAsync(type, data, audience, (options ?? new QdEventPublishOptions()) with { Source = source }, cancellationToken);

        public Task PublishCheckedAsync(string type, object? data, QdEventAudience? audience, QdEventPublishOptions? options, CancellationToken cancellationToken = default) =>
            inner.PublishCheckedAsync(type, data, audience, (options ?? new QdEventPublishOptions()) with { Source = source }, cancellationToken);

        public IDisposable Subscribe(string pattern, Func<QdEvent, CancellationToken, Task> handler) => inner.Subscribe(pattern, handler, new QdEventSubscribeOptions { Source = source });

        public IDisposable SubscribeBatch(string pattern, Func<IReadOnlyList<QdEvent>, CancellationToken, Task> handler, QdEventSubscribeOptions options) =>
            inner.SubscribeBatch(pattern, handler, options with { Source = source });

        public IDisposable Subscribe(string pattern, Func<QdEvent, CancellationToken, Task> handler, QdEventSubscribeOptions? options) =>
            inner.Subscribe(pattern, handler, (options ?? new QdEventSubscribeOptions()) with { Source = source });
    }
}
