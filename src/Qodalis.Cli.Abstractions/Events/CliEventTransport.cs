using System.Text.RegularExpressions;
using System.Text.Json.Serialization;

namespace Qodalis.Cli.Abstractions.Events;

/// <summary>Options of <c>Subscribe</c>: without <see cref="Group"/> a handler is a broadcast subscriber of this copy; with one, one copy of the group acts on each event.</summary>
public sealed record CliEventSubscribeOptions
{
    /// <summary><c>&lt;plugin&gt;.&lt;purpose&gt;</c> (<c>flows.triggers</c>): delivery is at least once to one handler of the group; handlers must be idempotent (<c>event.Id</c> is stable).</summary>
    public string? Group { get; init; }

    /// <summary>Failed deliveries before the event is a dead letter of the group (default 5, 1 to 10).</summary>
    public int? MaxAttempts { get; init; }

    /// <summary>How many deliveries of the group run at once in one copy (1 to 100, default 10).</summary>
    public int? Parallel { get; init; }

    /// <summary>A batch group: the most events one handler call receives (1 to 200, default 50).</summary>
    public int? MaxBatch { get; init; }

    /// <summary>What the subscription does, in a few words (<c>Drops the entries another copy invalidated</c>): shown by <c>GET /events/subscribers</c>.</summary>
    public string? Title { get; init; }

    /// <summary>The subscription is plumbing of the server (not a reaction a person set up). Honoured only for the core and the official plugins (<see cref="CliEventSubscribers.OfficialSources"/>): the bus decides, another plugin cannot claim it.</summary>
    public bool System { get; init; }

    /// <summary>Stamped by the plugin's view of the bus (the id of the plugin that subscribes); a plugin cannot set it.</summary>
    public string? Source { get; init; }
}

/// <summary>Constants and helpers of the groups and their retries (contract 4.1).</summary>
public static partial class CliEventGroups
{
    public const int DefaultAttempts = 5;

    /// <summary>Deliveries of one group that run at once in one copy.</summary>
    public const int DefaultParallel = 10;

    /// <summary>The most deliveries of one group that may run at once in one copy.</summary>
    public const int MaxParallel = 100;

    /// <summary>The default size of a batch group's call.</summary>
    public const int DefaultBatch = 50;

    /// <summary>The most events one batch call receives.</summary>
    public const int MaxBatch = 200;

    /// <summary>A handler that runs longer than this is a failed delivery.</summary>
    public static readonly TimeSpan HandlerTimeout = TimeSpan.FromSeconds(60);

    /// <summary>The fixed delays before the 2nd, 3rd, ... delivery of one event to one group; the last repeats.</summary>
    public static readonly IReadOnlyList<TimeSpan> RetryDelays = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(18)];

    [GeneratedRegex("^[a-z][a-z0-9-]*(\\.[a-z][a-z0-9-]*)+$")]
    private static partial Regex NamePattern();

    /// <summary>A group name: <c>&lt;plugin&gt;.&lt;purpose&gt;</c>.</summary>
    public static bool IsValidName(string? name) => name != null && NamePattern().IsMatch(name);

    /// <summary>The delay before delivery number <c>attempt + 1</c> of an event whose <paramref name="attempt"/>-th delivery (1-based) just failed.</summary>
    public static TimeSpan RetryDelay(int attempt) => RetryDelays[Math.Min(Math.Max(attempt, 1), RetryDelays.Count) - 1];
}

/// <summary>A group as the transport knows it.</summary>
public sealed record CliEventGroup(string Name, string Pattern, int MaxAttempts, string Source, Func<CliEvent, CancellationToken, Task> Handler, int Parallel = CliEventGroups.DefaultParallel, CliEventBatch? Batch = null);

/// <summary>A batch group's handler: it receives a list of events (at most <paramref name="MaxBatch"/>), one call at a time per copy, and succeeds or fails as a whole.</summary>
public sealed record CliEventBatch(int MaxBatch, Func<IReadOnlyList<CliEvent>, CancellationToken, Task> Handler);

public sealed record CliEventGroupStats
{
    [JsonPropertyName("group")] public required string Group { get; init; }
    [JsonPropertyName("pattern")] public required string Pattern { get; init; }
    [JsonPropertyName("source")] public required string Source { get; init; }
    [JsonPropertyName("pending")] public int Pending { get; init; }
    [JsonPropertyName("inFlight")] public int InFlight { get; init; }
    [JsonPropertyName("dead")] public int Dead { get; init; }

    [JsonPropertyName("lastDeliveredAt")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LastDeliveredAt { get; init; }
}

public sealed record CliEventTransportStats
{
    [JsonPropertyName("name")] public required string Name { get; init; }
    [JsonPropertyName("durable")] public bool Durable { get; init; }

    [JsonPropertyName("instances")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Instances { get; init; }

    [JsonPropertyName("groups")] public IReadOnlyList<CliEventGroupStats> Groups { get; init; } = [];
}

public sealed record CliEventDeadLetter
{
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("group")] public required string Group { get; init; }
    [JsonPropertyName("event")] public required CliEvent Event { get; init; }
    [JsonPropertyName("attempts")] public int Attempts { get; init; }

    /// <summary>The last failure's message, at most 2,000 characters.</summary>
    [JsonPropertyName("error")] public string Error { get; init; } = "";

    [JsonPropertyName("failedAt")] public string FailedAt { get; init; } = "";
}

/// <summary>What the bus gives a transport.</summary>
public interface ICliEventTransportHost
{
    string InstanceId { get; }

    /// <summary>Delivers an event another copy published to this copy's broadcast subscribers.</summary>
    Task DeliverBroadcastAsync(CliEvent e, CancellationToken ct = default);

    void LogWarning(string message, Exception? error = null);
    void LogError(string message, Exception? error = null);
    void HealthOk();
    void HealthFailing(string message);

    /// <summary>
    /// A transport tells the bus what happened to a delivery to one of this copy's groups (contract 27.1), so the bus can count it: a delivery that succeeded, a
    /// failed attempt (<paramref name="error"/> is its message), a retry that was scheduled, an event that became a dead letter. Cheap; call it for every delivery.
    /// </summary>
    void Observe(string group, CliEventDelivery outcome, CliEvent e, string? error = null)
    {
    }
}

/// <summary>What a transport reports through <see cref="ICliEventTransportHost.Observe"/>.</summary>
public enum CliEventDelivery
{
    /// <summary>The group's handler took the event.</summary>
    Delivered,

    /// <summary>An attempt failed (every one counts, retries included).</summary>
    Failed,

    /// <summary>A new attempt was scheduled after a failure.</summary>
    Retried,

    /// <summary>The attempts ran out: the event is a dead letter of the group.</summary>
    Dead,
}

/// <summary>Moves events between copies of a server and to the groups (contract 4.4).</summary>
public interface ICliEventTransport
{
    /// <summary><c>memory</c>, <c>database</c>, <c>rabbitmq</c>.</summary>
    string Name { get; }

    /// <summary>Groups and dead letters survive a restart.</summary>
    bool Durable { get; }

    Task StartAsync(ICliEventTransportHost host, CancellationToken ct = default);
    Task StopAsync(CancellationToken ct = default);

    /// <summary>Accepts events for every group and every other copy. Throws when it could not.</summary>
    Task PublishAsync(IReadOnlyList<CliEvent> events, CancellationToken ct = default);

    Task AddGroupAsync(CliEventGroup group, CancellationToken ct = default);
    Task RemoveGroupAsync(string name, CancellationToken ct = default);
    Task<CliEventTransportStats> StatsAsync(CancellationToken ct = default);
    Task<(IReadOnlyList<CliEventDeadLetter> Items, int Total)> DeadLettersAsync(string group, int page, int size, CancellationToken ct = default);

    /// <summary>Ids omitted: every dead letter of the group. Answers how many were put back.</summary>
    Task<int> ReplayAsync(string group, IReadOnlyList<string>? ids = null, CancellationToken ct = default);

    Task<int> DiscardAsync(string group, IReadOnlyList<string>? ids = null, CancellationToken ct = default);

    /// <summary>
    /// The events delivered to a group, newest first, for a transport that records its deliveries (<c>GET /events/history?subscriber=</c>); null when it does not (every
    /// bundled one: the database transport deletes a delivery once it is handled).
    /// </summary>
    Task<(IReadOnlyList<CliEvent> Items, int Total)?> DeliveredToAsync(string group, int page, int size, CancellationToken ct = default) =>
        Task.FromResult<(IReadOnlyList<CliEvent> Items, int Total)?>(null);
}
