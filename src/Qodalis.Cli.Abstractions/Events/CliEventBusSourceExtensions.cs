namespace Qodalis.Cli.Abstractions.Events;

/// <summary>Stamps a source on the events a bus reference publishes.</summary>
public static class CliEventBusSourceExtensions
{
    /// <summary>
    /// A view of <paramref name="bus"/> that stamps <paramref name="source"/> on every event it publishes (an
    /// <see cref="CliEventPublishOptions.Source"/> is ignored: a plugin cannot name another source; only the host's own bus
    /// reference may). A plugin takes its bus from the container and keeps <c>bus.ForSource("my-plugin")</c>, so its events are
    /// identified by plugin and cannot forge another plugin's types.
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
            inner.PublishAsync(type, data, audience, (options ?? new CliEventPublishOptions()) with { Source = source }, cancellationToken);

        public Task PublishCheckedAsync(string type, object? data, CliEventAudience? audience, CliEventPublishOptions? options, CancellationToken cancellationToken = default) =>
            inner.PublishCheckedAsync(type, data, audience, (options ?? new CliEventPublishOptions()) with { Source = source }, cancellationToken);

        public IDisposable Subscribe(string pattern, Func<CliEvent, CancellationToken, Task> handler) => inner.Subscribe(pattern, handler, new CliEventSubscribeOptions { Source = source });

        public IDisposable SubscribeBatch(string pattern, Func<IReadOnlyList<CliEvent>, CancellationToken, Task> handler, CliEventSubscribeOptions options) =>
            inner.SubscribeBatch(pattern, handler, options with { Source = source });

        public IDisposable Subscribe(string pattern, Func<CliEvent, CancellationToken, Task> handler, CliEventSubscribeOptions? options) =>
            inner.Subscribe(pattern, handler, (options ?? new CliEventSubscribeOptions()) with { Source = source });
    }
}
