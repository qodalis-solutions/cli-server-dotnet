namespace Qodalis.Server.Abstractions.Audit;

/// <summary>What <see cref="IAuditStore.GetStatisticsAsync"/> answers: counts over the whole range, not capped like a page of entries.</summary>
/// <param name="Total">The entries that match the filters in the range.</param>
/// <param name="Counts">The entries per time bucket, one number per bucket.</param>
/// <param name="ByEvent">The entries per event, the most frequent first.</param>
/// <param name="ByActor">The entries per actor (who did it), the most active first, at most <see cref="MaxActors"/>; entries without an actor are left out.</param>
/// <param name="Actors">How many distinct actors the entries have.</param>
/// <param name="BucketEvents">The entries per event inside each bucket (one list per bucket, the most frequent first).</param>
/// <param name="Oldest">The timestamp (epoch milliseconds) of the first matching entry; null when none match.</param>
/// <param name="Newest">The timestamp (epoch milliseconds) of the last matching entry; null when none match.</param>
public sealed record AuditStatistics(int Total, int[] Counts, List<AuditEventCount> ByEvent, List<AuditActorCount> ByActor, int Actors,
    List<AuditEventCount>[] BucketEvents, long? Oldest, long? Newest)
{
    /// <summary>The most actors <see cref="ByActor"/> lists.</summary>
    public const int MaxActors = 20;
}

/// <summary>How many entries an actor has.</summary>
public sealed record AuditActorCount(string Actor, int Count);

/// <summary>How many entries an event has.</summary>
public sealed record AuditEventCount(string Event, int Count);
