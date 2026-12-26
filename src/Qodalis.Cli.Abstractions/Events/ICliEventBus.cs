namespace Qodalis.Cli.Abstractions.Events;

/// <summary>
/// The server's in-process event bus (one per server, registered by <c>AddCli</c>). Plugins and host applications
/// publish events and subscribe to them; the events WebSocket is one subscriber of <c>*</c> that delivers each event
/// to the sockets of its audience.
/// </summary>
public interface ICliEventBus
{
    /// <summary>
    /// Publishes an event. Handlers run in subscription order and the task completes when they all completed;
    /// a handler's exception is logged and never fails the publisher.
    /// </summary>
    /// <param name="type">The event type, <c>namespace:name</c>.</param>
    /// <param name="data">The fields: an anonymous object, a dictionary or a POCO; serialized camelCase and merged into
    /// the message. A <c>timestamp</c> field sets the event's time; <c>type</c> is reserved.</param>
    /// <param name="audience">Narrows who receives it over the events WebSocket (never widens the type's declaration); null: no narrowing.</param>
    /// <param name="cancellationToken">Passed to the handlers.</param>
    Task PublishAsync(string type, object? data = null, CliEventAudience? audience = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// <see cref="PublishAsync(string, object?, CliEventAudience?, CancellationToken)"/> with the envelope fields
    /// (<see cref="CliEventPublishOptions"/>): id, source, correlation, causation and hops. A bus that does not know
    /// the options publishes without them.
    /// </summary>
    Task PublishAsync(string type, object? data, CliEventAudience? audience, CliEventPublishOptions? options,
        CancellationToken cancellationToken = default) =>
        PublishAsync(type, data, audience, cancellationToken);

    /// <summary>
    /// Like <c>PublishAsync</c>, but throws where it stays silent: a delay the server cannot keep (<see cref="CliEventScheduleException"/>: 400 <c>invalid_event</c>,
    /// 409 <c>delay_needs_database</c>, 429 <c>too_many_scheduled</c>), a limit, the owner of the type. The route, the command and the <c>publish_event</c> step use it
    /// when they delay. A bus that does not know it publishes as <c>PublishAsync</c>.
    /// </summary>
    Task PublishCheckedAsync(string type, object? data, CliEventAudience? audience, CliEventPublishOptions? options, CancellationToken cancellationToken = default) =>
        PublishAsync(type, data, audience, options, cancellationToken);

    /// <summary>
    /// Subscribes to the events whose type matches <paramref name="pattern"/> (see <see cref="CliEventPattern"/>).
    /// Handlers receive every matching event regardless of its audience. Dispose the result to unsubscribe.
    /// Broadcast: every server copy that subscribes receives every matching event.
    /// </summary>
    IDisposable Subscribe(string pattern, Func<CliEvent, CancellationToken, Task> handler);

    /// <summary>
    /// <see cref="Subscribe(string, Func{CliEvent, CancellationToken, Task})"/> with options: with <see cref="CliEventSubscribeOptions.Group"/>
    /// one handler among the copies that subscribe with the same group acts on each event (at least once, retried, then a dead letter).
    /// A bus that does not know groups subscribes as broadcast.
    /// </summary>
    IDisposable Subscribe(string pattern, Func<CliEvent, CancellationToken, Task> handler, CliEventSubscribeOptions? options) => Subscribe(pattern, handler);

    /// <summary>
    /// A group whose handler receives a list of events (at most <c>MaxBatch</c>, 1 to 200, default 50; one call at a time per copy) and succeeds
    /// or fails as a whole: when it throws, every event of the call is delivered again by the group's rules, each counting an attempt. A transport
    /// hands over what is ready, without waiting to fill a batch. <c>options.Group</c> is required. A bus that cannot do groups calls the handler
    /// for each event as a broadcast subscription.
    /// </summary>
    IDisposable SubscribeBatch(string pattern, Func<IReadOnlyList<CliEvent>, CancellationToken, Task> handler, CliEventSubscribeOptions options) =>
        Subscribe(pattern, (e, ct) => handler([e], ct));
}
