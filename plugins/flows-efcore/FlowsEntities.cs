namespace Qodalis.Cli.Plugin.Flows.EfCore;

// Dates are ISO 8601 UTC text (2026-12-24T10:00:00.000Z) on every provider, so text order is time order and the conditional updates compare text. Documents are JSON text.

/// <summary>A row of <c>QcliFlows</c>: the draft document and the columns the lists, the trigger index and the worker read without it.</summary>
public class FlowEntity
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public bool Enabled { get; set; }
    public string DraftJson { get; set; } = "{}";
    public int DraftRevision { get; set; } = 1;
    public int? PublishedVersion { get; set; }
    public bool DraftChanged { get; set; }
    public string TriggerType { get; set; } = "";
    public string? TriggerEvent { get; set; }
    public string? TriggerCron { get; set; }
    public string? TriggerTimeZone { get; set; }
    public string? TriggerFilter { get; set; }
    public int MaxConcurrentRuns { get; set; } = 10;
    public string Overlap { get; set; } = "queue";
    public int MaxQueued { get; set; } = 1000;
    public string Origin { get; set; } = "ui";
    public string? OriginSource { get; set; }
    public string? OriginDetail { get; set; }
    public string? ContentHash { get; set; }
    public bool Missing { get; set; }
    public bool EnabledBySource { get; set; }
    public string? LastRunId { get; set; }
    public string? LastRunStatus { get; set; }
    public string? LastRunAt { get; set; }
    public string CreatedAt { get; set; } = "";
    public string? CreatedBy { get; set; }
    public string UpdatedAt { get; set; } = "";
    public string? UpdatedBy { get; set; }
}

/// <summary>A row of <c>QcliFlowVersions</c>: a published definition, never changed.</summary>
public class FlowVersionEntity
{
    public string FlowId { get; set; } = "";
    public int Version { get; set; }
    public string DefinitionJson { get; set; } = "{}";
    public string? Note { get; set; }
    public string PublishedAt { get; set; } = "";
    public string? PublishedBy { get; set; }
}

/// <summary>A row of <c>QcliFlowRuns</c>.</summary>
public class FlowRunEntity
{
    public string Id { get; set; } = "";
    public string FlowId { get; set; } = "";
    public string FlowName { get; set; } = "";
    public int FlowVersion { get; set; }
    public string Status { get; set; } = "";
    public string TriggerJson { get; set; } = "null";
    public string InputJson { get; set; } = "null";
    public string StateJson { get; set; } = "{}";
    public string? OutputJson { get; set; }
    public string? ErrorJson { get; set; }
    public string? DraftDefinitionJson { get; set; }
    public string CorrelationId { get; set; } = "";
    public int Hops { get; set; }
    public string? DedupKey { get; set; }
    public bool CancelRequested { get; set; }
    public string? StartedBy { get; set; }
    public string CreatedAt { get; set; } = "";
    public string? StartedAt { get; set; }
    public string? CompletedAt { get; set; }
    public string? WakeAt { get; set; }
    public string? ClaimToken { get; set; }
    public string? LeaseUntil { get; set; }
}

/// <summary>A row of <c>QcliFlowRunSteps</c>.</summary>
public class FlowRunStepEntity
{
    public string RunId { get; set; } = "";
    public int Seq { get; set; }
    public string NodeId { get; set; } = "";
    public string Type { get; set; } = "";
    public string Status { get; set; } = "";
    public int Visit { get; set; }
    public int Attempt { get; set; }
    public string? Port { get; set; }
    public string? InputJson { get; set; }
    public string? OutputJson { get; set; }
    public string? ErrorJson { get; set; }
    public string StartedAt { get; set; } = "";
    public string? CompletedAt { get; set; }
}

/// <summary>A row of <c>QcliFlowActions</c>: a custom action (contract section 7a); <see cref="GroupName"/> is the palette group (GROUP is a keyword).</summary>
public class FlowActionEntity
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Title { get; set; } = "";
    public string GroupName { get; set; } = "Custom";
    public string DefinitionJson { get; set; } = "{}";
    public int Revision { get; set; } = 1;
    public string CreatedAt { get; set; } = "";
    public string? CreatedBy { get; set; }
    public string UpdatedAt { get; set; } = "";
    public string? UpdatedBy { get; set; }
}
