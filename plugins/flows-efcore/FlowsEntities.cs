namespace Qodalis.Server.Plugin.Flows.EfCore;

// Dates are ISO 8601 UTC text (2026-12-24T10:00:00.000Z) on every provider, so text order is time order and the conditional updates compare text. Documents are JSON text.

/// <summary>A row of <c>QdFlows</c>: the draft document and the columns the lists, the trigger index and the worker read without it.</summary>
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

    /// <summary>Who may start the flow by hand (JSON of the actors); null: anyone with <c>flows:run</c>.</summary>
    public string? RunnersJson { get; set; }

    /// <summary>What the flow belongs to: the plugin (<c>site</c>) and its id; both null when it belongs to nothing.</summary>
    public string? ScopePlugin { get; set; }
    public string? ScopeId { get; set; }

    /// <summary>What a plugin made the flow from (JSON <c>{ recipe, params, hash }</c>, migration 13); null: nothing.</summary>
    public string? RecipeJson { get; set; }

    public string Origin { get; set; } = "ui";
    public string? OriginSource { get; set; }
    public string? OriginDetail { get; set; }
    public string? ContentHash { get; set; }
    public bool Missing { get; set; }
    public bool EnabledBySource { get; set; }

    /// <summary>The last trigger error (JSON of <c>{ Message, At, Code }</c>), null when none; written only by the store's record and clear methods.</summary>
    public string? LastTriggerErrorJson { get; set; }
    public string? LastRunId { get; set; }
    public string? LastRunStatus { get; set; }
    public string? LastRunAt { get; set; }
    public string CreatedAt { get; set; } = "";
    public string? CreatedBy { get; set; }
    public string UpdatedAt { get; set; } = "";
    public string? UpdatedBy { get; set; }
}

/// <summary>A row of <c>QdFlowVersions</c>: a published definition, never changed.</summary>
public class FlowVersionEntity
{
    public string FlowId { get; set; } = "";
    public int Version { get; set; }
    public string DefinitionJson { get; set; } = "{}";
    public string? Note { get; set; }
    public string PublishedAt { get; set; } = "";
    public string? PublishedBy { get; set; }
}

/// <summary>A row of <c>QdFlowRuns</c>.</summary>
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
    /// <summary>Signals that came before their step parked the run: <c>[{ nodeId, visit, result }]</c>; written only by the signal and park paths.</summary>
    public string? PendingJson { get; set; }
    public string? StartedBy { get; set; }
    public string CreatedAt { get; set; } = "";
    public string? StartedAt { get; set; }
    public string? CompletedAt { get; set; }
    public string? WakeAt { get; set; }
    public string? ClaimToken { get; set; }
    public string? LeaseUntil { get; set; }
    /// <summary>A debug run records a trace per step and can be paused; null for an ordinary run.</summary>
    public bool? Debug { get; set; }
    /// <summary>What the run waits for (contract 23.1): written when it parks, cleared when it is claimed.</summary>
    public string? WaitKind { get; set; }
    public string? WaitNodeId { get; set; }
    public string? WaitSince { get; set; }
    public string? WaitRef { get; set; }
    public string? WaitDetail { get; set; }
    public string? WaitDataJson { get; set; }
}

/// <summary>A row of <c>QdFlowRunSteps</c>.</summary>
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
    /// <summary>Only a debug run has one (contract 23.2).</summary>
    public string? TraceJson { get; set; }
}

/// <summary>A row of <c>QdFlowActions</c>: a custom action (contract section 7a); <see cref="GroupName"/> is the palette group (GROUP is a keyword).</summary>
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

/// <summary>A row of <c>QdFlowTasks</c>: a task for people (contract section 7c). The actors are also indexed in <see cref="FlowTaskActorEntity"/>.</summary>
public class FlowTaskEntity
{
    public string Id { get; set; } = "";
    public string RunId { get; set; } = "";
    public string FlowId { get; set; } = "";
    public string FlowName { get; set; } = "";
    public string NodeId { get; set; } = "";
    public int Visit { get; set; }
    public string Title { get; set; } = "";
    public string? Description { get; set; }
    public string? FormJson { get; set; }
    public string OutcomesJson { get; set; } = "[]";
    public string ActorsJson { get; set; } = "{}";
    public string Status { get; set; } = "open";
    public string? ClaimedBy { get; set; }
    public string? ClaimedByName { get; set; }
    public string? ClaimedAt { get; set; }
    public string? CompletedBy { get; set; }
    public string? CompletedByName { get; set; }
    public string? CompletedAt { get; set; }
    public string? Outcome { get; set; }
    public string? ValuesJson { get; set; }
    public string? Comment { get; set; }
    public string? DueAt { get; set; }
    public string? RemindAt { get; set; }
    public string CreatedAt { get; set; } = "";
}

/// <summary>A row of <c>QdFlowTaskActors</c>: one key (<c>user</c>, <c>group</c> or <c>permission</c> and its value) of the actors of a task, so "my tasks" is one indexed query.</summary>
public class FlowTaskActorEntity
{
    public string TaskId { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Value { get; set; } = "";
}

/// <summary>A row of <c>QdFlowHooks</c>: the webhook token of a flow (one per flow; the token is the credential of the public hook route).</summary>
public class FlowHookEntity
{
    public string Token { get; set; } = "";
    public string FlowId { get; set; } = "";
    public string CreatedAt { get; set; } = "";
}

/// <summary>A row of <c>QdFlowEventWaits</c>: a run parked on <c>wait_for_event</c> (the event type, what it must match, until when, the permissions of the run).</summary>
public class FlowEventWaitEntity
{
    public string Id { get; set; } = "";
    public string RunId { get; set; } = "";
    public string StepId { get; set; } = "";
    public string TokenId { get; set; } = "";
    public string Type { get; set; } = "";
    public string? MatchJson { get; set; }
    public string CreatedAt { get; set; } = "";
}
