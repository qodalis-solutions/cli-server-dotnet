namespace Qodalis.Cli.Abstractions.Events;

/// <summary>
/// What a publisher may set on the envelope of an event; everything is optional
/// (<see cref="ICliEventBus.PublishAsync(string, object?, CliEventAudience?, CliEventPublishOptions?, CancellationToken)"/>).
/// </summary>
/// <param name="Id">The event's id; a new UUID v4 when empty.</param>
/// <param name="Source">Who publishes: a plugin id; <see cref="CoreSource"/> when empty.</param>
/// <param name="CorrelationId">Links the events of one chain of work.</param>
/// <param name="CausationId">The id of the event that caused this one.</param>
/// <param name="Hops">How many events caused this one; anything but a whole number of 1 or more is 0.</param>
/// <param name="Local">The event never leaves this process: it reaches this copy's broadcast subscribers only.</param>
/// <param name="NotBefore">Deliver the event at this time, at most 7 days ahead (earlier than now: at once). It waits in the scheduled events store and is published as an ordinary event when due (contract 28.1). Not with <c>Local</c>.</param>
/// <param name="RequestedAt">Set by the bus when it releases a scheduled event: the time it was asked for.</param>
/// <param name="RequestedBy">A delayed event's owner: the user name of the signed-in person or token that asked (at most 500 scheduled events each, contract 30); code that schedules leaves it out.</param>
/// <remarks><c>ServerTime</c>: the event takes the server's time whatever <c>timestamp</c> the data holds (what a person or a flow hands over: <c>events publish</c>, the HTTP route, a <c>publish_event</c> step; contract 21.3).</remarks>
public sealed record CliEventPublishOptions(
    string? Id = null,
    string? Source = null,
    string? CorrelationId = null,
    string? CausationId = null,
    int Hops = 0,
    bool Local = false,
    bool ServerTime = false,
    DateTimeOffset? NotBefore = null,
    string? RequestedAt = null,
    string? RequestedBy = null)
{
    /// <summary>The source of an event published without one: the server itself.</summary>
    public const string CoreSource = "core";

    /// <summary>The source of what the obsolete raw broadcast of the socket manager publishes: never core, so it cannot forge the events of a plugin or of the server.</summary>
    public const string RawBroadcastSource = "raw-broadcast";

    /// <summary>The source of an event a person published by hand (<c>events publish</c>).</summary>
    public const string ManualSource = "manual";
}
