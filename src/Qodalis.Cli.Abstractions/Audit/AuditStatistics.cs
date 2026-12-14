namespace Qodalis.Cli.Abstractions.Audit;

/// <summary>What <see cref="IAuditStore.GetStatisticsAsync"/> answers: counts over the whole range, not capped like a page of entries.</summary>
/// <param name="Total">The entries that match the filters in the range.</param>
/// <param name="Counts">The entries per time bucket, one number per bucket.</param>
/// <param name="ByEvent">The entries per event, the most frequent first.</param>
public sealed record AuditStatistics(int Total, int[] Counts, List<AuditEventCount> ByEvent);

/// <summary>How many entries an event has.</summary>
public sealed record AuditEventCount(string Event, int Count);
