namespace Qodalis.Cli.Plugin.Events.EfCore;

/// <summary>A row of <c>QcliEvents</c>: an event kept while a delivery of it is pending (or dead).</summary>
public class EventEntity
{
    public string Id { get; set; } = "";
    public string Type { get; set; } = "";
    public string Source { get; set; } = "";
    public string Timestamp { get; set; } = "";
    public string DataJson { get; set; } = "{}";
    public string AudienceJson { get; set; } = "{}";
    public string? CorrelationId { get; set; }
    public string? CausationId { get; set; }
    public int Hops { get; set; }
    public string CreatedAt { get; set; } = "";
}

/// <summary>A row of <c>QcliEventGroups</c>: a delivery group, or the instance group of one server copy (<c>Kind</c> <c>instance</c>: broadcast).</summary>
public class EventGroupEntity
{
    public string Name { get; set; } = "";
    public string Pattern { get; set; } = "";
    public string Source { get; set; } = "";
    public string Kind { get; set; } = "group";
    public int MaxAttempts { get; set; }
    public string SeenAt { get; set; } = "";
    public string? DeliveredAt { get; set; }
}

/// <summary>A row of <c>QcliEventDeliveries</c>: one event for one group (or instance), <c>pending</c> or <c>dead</c>.</summary>
public class EventDeliveryEntity
{
    public string Id { get; set; } = "";
    public string EventId { get; set; } = "";
    public string GroupName { get; set; } = "";
    public string Status { get; set; } = "pending";
    public int Attempts { get; set; }
    public string AvailableAt { get; set; } = "";
    public string? ClaimToken { get; set; }
    public string? LeaseUntil { get; set; }
    public string? Error { get; set; }
    public string? FailedAt { get; set; }
}
