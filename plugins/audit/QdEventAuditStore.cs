using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Security;

namespace Qodalis.Server.Plugin.Audit;

/// <summary>
/// Wraps the server's <see cref="IAuditStore"/> (the audit plugin registers it around whichever store is set) and
/// publishes <c>audit:recorded</c> (audience <c>audit:read</c>) with the entry, as the audit API returns it, after
/// every <see cref="LogAsync"/>: the users plugin's entries and the host's own alike. The entry's <c>timestamp</c> is
/// the event's (ISO 8601 on the wire).
/// </summary>
public sealed class QdEventAuditStore : IAuditStore
{
    /// <summary>The event type.</summary>
    public const string RecordedEvent = "audit:recorded";

    private static readonly QdEventAudience Audience = QdEventAudience.WithPermission(QdRoutePolicy.AuditRead);

    private readonly IQdEventBus? _events;

    /// <summary>Initializes a new instance of <see cref="QdEventAuditStore"/>.</summary>
    /// <param name="inner">The store that keeps the log.</param>
    /// <param name="events">The bus the events are published on; none when null.</param>
    public QdEventAuditStore(IAuditStore inner, IQdEventBus? events)
    {
        Inner = inner;
        _events = events.ForSource(AuditEvents.Source);
    }

    /// <summary>The store that keeps the log.</summary>
    public IAuditStore Inner { get; }

    /// <summary>The store behind <paramref name="store"/> when it is a <see cref="QdEventAuditStore"/>.</summary>
    public static IAuditStore Unwrap(IAuditStore store) => store is QdEventAuditStore events ? events.Inner : store;

    /// <inheritdoc />
    public async Task LogAsync(AuditEntry entry)
    {
        StampOrigin(entry);
        await Inner.LogAsync(entry);
        if (_events != null) await _events.PublishAsync(RecordedEvent, entry, Audience);
    }

    /// <summary>
    /// Every entry written while a tool call with an origin runs (the assistant's) says so: <c>metadata.via</c> and <c>metadata.viaId</c>.
    /// A <c>via</c> the entry already carries is kept; without an origin the entry is left as it is.
    /// </summary>
    private static void StampOrigin(AuditEntry entry)
    {
        if (QdToolOriginScope.Current is not { } origin || entry.Metadata?.Via != null) return;
        var metadata = entry.Metadata ??= new AuditMetadata();
        metadata.Via = origin.Kind;
        metadata.ViaId = origin.Id;
    }

    /// <inheritdoc />
    public Task<List<AuditEntry>> GetEntriesAsync(AuditQueryOptions? options = null) => Inner.GetEntriesAsync(options);

    /// <inheritdoc />
    public Task<int> CountAsync(AuditQueryOptions? options = null) => Inner.CountAsync(options);

    /// <inheritdoc />
    public Task<AuditStatistics> GetStatisticsAsync(AuditQueryOptions options, long bucketMs, int buckets) => Inner.GetStatisticsAsync(options, bucketMs, buckets);

    /// <inheritdoc />
    public Task ClearAsync() => Inner.ClearAsync();

    /// <inheritdoc />
    public Task<int> PruneAsync(DateTimeOffset before, CancellationToken cancellationToken = default) =>
        Inner.PruneAsync(before, cancellationToken);
}
