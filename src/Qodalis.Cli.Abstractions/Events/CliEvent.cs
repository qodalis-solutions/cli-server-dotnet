namespace Qodalis.Cli.Abstractions.Events;

/// <summary>
/// A server event published on <see cref="ICliEventBus"/>. The events WebSocket (<c>/ws/v1/qcli/events</c>) sends it
/// to the sockets of its <see cref="Audience"/> as one flat JSON object: <c>type</c>, <c>timestamp</c> and the
/// fields of <see cref="Data"/>.
/// </summary>
public sealed class CliEvent
{
    /// <summary>The event type, <c>namespace:name</c> (e.g. <c>job:completed</c>).</summary>
    public required string Type { get; init; }

    /// <summary>When the event happened (UTC).</summary>
    public DateTime Timestamp { get; init; }

    /// <summary>The publisher's fields (camelCase), merged into the wire message; <c>type</c> and <c>timestamp</c> are reserved.</summary>
    public IReadOnlyDictionary<string, object?> Data { get; init; } = new Dictionary<string, object?>();

    /// <summary>
    /// Who may receive the event outside the server's own code, as the bus resolved it from the type's declaration and the
    /// publisher's narrowing (not sent on the wire). Empty: nobody.
    /// </summary>
    public CliEventAudience Audience { get; init; } = new();

    /// <summary>The event never leaves this process: it reaches this copy's broadcast subscribers only.</summary>
    public bool Local { get; init; }

    /// <summary>A UUID v4, unique per published event. Not part of the wire message.</summary>
    public string Id { get; init; } = Guid.NewGuid().ToString();

    /// <summary>Who published it: a plugin id, <c>core</c> by default. Not part of the wire message.</summary>
    public string Source { get; init; } = CliEventPublishOptions.CoreSource;

    /// <summary>Links the events of one chain of work (a flow run, a request). Not part of the wire message.</summary>
    public string? CorrelationId { get; init; }

    /// <summary>The <see cref="Id"/> of the event that caused this one. Not part of the wire message.</summary>
    public string? CausationId { get; init; }

    /// <summary>How many events in a chain caused this one (0 for a first event); lets a consumer stop loops.</summary>
    public int Hops { get; init; }

    /// <summary>Set on a delayed event when it is released: the time the publish was asked for (<see cref="Timestamp"/> is then the release time). Contract 28.1; not part of the socket message.</summary>
    public string? RequestedAt { get; init; }

    /// <summary>A copy of this event with other <paramref name="data"/> (what a socket sends: only the declared fields).</summary>
    /// <summary>A copy with another audience (the copy that delivers resolves it from its own catalog).</summary>
    public CliEvent WithAudience(CliEventAudience audience) => new()
    {
        Type = Type, Timestamp = Timestamp, Data = Data, Audience = audience, Local = Local, Id = Id, Source = Source,
        CorrelationId = CorrelationId, CausationId = CausationId, Hops = Hops, RequestedAt = RequestedAt,
    };

    public CliEvent WithData(IReadOnlyDictionary<string, object?> data) => new()
    {
        Type = Type, Timestamp = Timestamp, Data = data, Audience = Audience, Local = Local, Id = Id, Source = Source,
        CorrelationId = CorrelationId, CausationId = CausationId, Hops = Hops, RequestedAt = RequestedAt,
    };
}
