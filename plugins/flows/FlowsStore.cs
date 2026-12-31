using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Flows;

namespace Qodalis.Server.Plugin.Flows;

// ---------------------------------------------------------------------------------------------------------------------
// Records

/// <summary>A flow's origin: <c>ui</c> (made in the Console or the API) or <c>code</c> (from code or a file).</summary>
public static class FlowOrigins
{
    public const string Ui = "ui", Code = "code";
}

/// <summary>The statuses of a run.</summary>
public static class FlowRunStatuses
{
    public const string Queued = "queued", Running = "running", Waiting = "waiting", Completed = "completed", Failed = "failed", Cancelled = "cancelled", TimedOut = "timed_out";

    public static readonly IReadOnlyList<string> Active = [Queued, Running, Waiting];
    public static readonly IReadOnlyList<string> Finished = [Completed, Failed, Cancelled, TimedOut];

    /// <summary>The statuses a run counts against <c>maxConcurrentRuns</c> while it holds a slot.</summary>
    public static readonly IReadOnlyList<string> Slot = [Running, Waiting];
}

/// <summary>The trigger of a flow as kept in columns (of the published version, else of the draft), so lists and the trigger index read no document.</summary>
public sealed record FlowTrigger(
    string Type = "trigger.manual",
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Event = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Filter = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Cron = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? TimeZone = null);

/// <summary>The limits of the published version (else of the draft), kept as columns so the worker and the trigger index read no document.</summary>
public sealed record FlowLimitColumns(int MaxConcurrentRuns = 10, string Overlap = "queue", int MaxQueued = 1000);

/// <summary>The last run of a flow: its id, status and start (its creation time while it has not started).</summary>
public sealed record FlowLastRun(string Id, string Status, string StartedAt);

/// <summary>What a flow belongs to: the id of a plugin and an id of that plugin's (<c>site</c> and a site id). Optional, no other meaning for the flows plugin.</summary>
public sealed record FlowScope(string Plugin, string Id);

/// <summary>What a plugin made a flow from: the recipe's id and values, and the hash of the draft as the plugin made it (the marker counts only while the draft is still that).</summary>
public sealed record FlowRecipe(string Recipe, JsonObject Params, string Hash);

/// <summary>A flow without its draft document: what <c>GET /flows</c> lists.</summary>
public record FlowListRow
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Title { get; init; } = "";
    public string Description { get; init; } = "";
    public bool Enabled { get; init; }

    /// <summary>The published version, null while nothing is published.</summary>
    public int? PublishedVersion { get; init; }

    /// <summary>The canonical draft differs from the published definition (or nothing is published).</summary>
    public bool HasDraftChanges { get; init; }

    public FlowTrigger Trigger { get; init; } = new();
    public FlowLimitColumns Limits { get; init; } = new();

    /// <summary>Who may start the flow by hand (the <c>runners</c> of the published version, else of the draft); null when it names nobody.</summary>
    public FlowActors? Runners { get; init; }

    /// <summary>What the flow belongs to (the draft's <c>scope</c>); null: nothing.</summary>
    public FlowScope? Scope { get; init; }

    /// <summary>Set by a plugin that made the flow from a recipe: kept while the draft is what it was made as (<see cref="FlowRecipe.Hash"/>), cleared by the first change made another way.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public FlowRecipe? Recipe { get; init; }

    public string Origin { get; init; } = FlowOrigins.Ui;
    public string? OriginSource { get; init; }
    public string? OriginDetail { get; init; }

    /// <summary>SHA-256 of the canonical definition with title, description and enabled (definition sources).</summary>
    public string? ContentHash { get; init; }

    /// <summary>A flow of a source that no longer has it.</summary>
    public bool Missing { get; init; }

    /// <summary>A file sets <c>enabled</c>, which then decides (409 <c>code_flow</c> on enable/disable).</summary>
    public bool EnabledBySource { get; init; }

    public FlowLastRun? LastRun { get; init; }

    /// <summary>What a plugin trigger last failed or refused for this flow (kept with the flow, not an edit of it); null: none. Written by <see cref="IFlowsStore.RecordTriggerErrorAsync"/> and <see cref="IFlowsStore.ClearTriggerErrorAsync"/> only: saving a flow never touches it.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public FlowTriggerError? LastTriggerError { get; init; }

    public string CreatedAt { get; init; } = "";
    public string? CreatedBy { get; init; }
    public string UpdatedAt { get; init; } = "";
    public string? UpdatedBy { get; init; }
}

/// <summary>A flow with its draft.</summary>
public sealed record FlowRecord : FlowListRow
{
    public JsonObject Draft { get; init; } = new() { ["schema"] = 1, ["nodes"] = new JsonArray(), ["edges"] = new JsonArray() };

    /// <summary>Starts at 1; every save of the draft adds one.</summary>
    public int DraftRevision { get; init; } = 1;

    /// <summary>A copy that shares no JSON with this one.</summary>
    public FlowRecord Copy() => this with { Draft = (JsonObject)Draft.DeepClone() };

    public FlowListRow ToListRow() => new()
    {
        Id = Id, Name = Name, Title = Title, Description = Description, Enabled = Enabled, PublishedVersion = PublishedVersion, HasDraftChanges = HasDraftChanges, Trigger = Trigger, Limits = Limits, Runners = Runners, Scope = Scope, Recipe = Recipe,
        Origin = Origin, OriginSource = OriginSource, OriginDetail = OriginDetail, ContentHash = ContentHash, Missing = Missing, EnabledBySource = EnabledBySource, LastRun = LastRun, LastTriggerError = LastTriggerError,
        CreatedAt = CreatedAt, CreatedBy = CreatedBy, UpdatedAt = UpdatedAt, UpdatedBy = UpdatedBy,
    };
}

/// <summary>Runs waiting for an event type, counted per flow (<c>GET /events/subscribers</c>).</summary>
public sealed record FlowEventWaitCount(string FlowId, string FlowName, string Type, int Count);

/// <summary>What the trigger index needs of a published, enabled flow.</summary>
public sealed record FlowTriggerRow(string Id, string Name, int PublishedVersion, FlowTrigger Trigger, FlowLimitColumns Limits, bool HasTriggerError = false);

public record FlowVersionListRow
{
    public string FlowId { get; init; } = "";
    public int Version { get; init; }
    public string? Note { get; init; }
    public string PublishedAt { get; init; } = "";
    public string? PublishedBy { get; init; }
}

public sealed record FlowVersionRecord : FlowVersionListRow
{
    public JsonObject Definition { get; init; } = new();

    public FlowVersionRecord Copy() => this with { Definition = (JsonObject)Definition.DeepClone() };
}

/// <summary>Who started a run.</summary>
public sealed record FlowStartedBy(string UserId, string UserName);

/// <summary>A run without its documents: what <c>GET /flows/runs</c> lists (no state, trigger, input or output).</summary>
public record FlowRunListRow
{
    public string Id { get; init; } = "";
    public string FlowId { get; init; } = "";
    public string FlowName { get; init; } = "";

    /// <summary>0 for a run of the draft.</summary>
    public int FlowVersion { get; init; }

    public string Status { get; init; } = FlowRunStatuses.Queued;

    /// <summary><c>{ code, message, nodeId? }</c>.</summary>
    public JsonObject? Error { get; init; }

    public string CorrelationId { get; init; } = "";
    public int Hops { get; init; }
    public bool CancelRequested { get; init; }
    public FlowStartedBy? StartedBy { get; init; }
    public string CreatedAt { get; init; } = "";
    public string? StartedAt { get; init; }
    public string? CompletedAt { get; init; }

    /// <summary>A debug run records a trace per step and can be paused (contract section 23).</summary>
    public bool Debug { get; init; }

    /// <summary>When a waiting run is due.</summary>
    public string? WakeAt { get; init; }

    /// <summary>What the run waits for, since when, and why: columns written when it parks and cleared when it resumes (contract 23.1). <c>queue</c> and <c>worker</c> are never stored.</summary>
    public string? WaitKind { get; init; }

    public string? WaitNodeId { get; init; }
    public string? WaitSince { get; init; }
    public string? WaitRef { get; init; }
    public string? WaitDetail { get; init; }

    /// <summary>The facts of the wait as fields per kind (at most 2 KB; contract 23.1).</summary>
    public JsonObject? WaitData { get; init; }

    /// <summary>True when a guard of another plugin hides what the run holds from the caller (its input, outputs, variables and error texts).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? DataHidden { get; init; }
}

/// <summary>What a queued or waiting run waits for (contract 23.1).</summary>
public static class FlowWaitKinds
{
    public const string Task = "task", Event = "event", Timer = "timer", Retry = "retry", Subflow = "subflow", Debugger = "debugger", Queue = "queue", Worker = "worker";

    /// <summary>The kinds written with a park.</summary>
    public static readonly IReadOnlyList<string> Stored = [Task, Event, Timer, Retry, Subflow, Debugger];

    public static readonly IReadOnlyList<string> All = [.. Stored, Queue, Worker];
}

public sealed record FlowRunRecord : FlowRunListRow
{
    public JsonNode? Trigger { get; init; }
    public JsonNode? Input { get; init; }

    /// <summary><c>{ tokens, vars, steps, visits, stepCount }</c> (the engine owns its shape).</summary>
    public JsonObject State { get; init; } = EmptyState();

    public JsonNode? Output { get; init; }

    /// <summary>A run of the draft keeps a copy of it.</summary>
    public JsonObject? DraftDefinition { get; init; }

    /// <summary>Unique among runs; null when the run has none.</summary>
    public string? DedupKey { get; init; }

    public string? ClaimToken { get; init; }
    public string? LeaseUntil { get; init; }

    public static JsonObject EmptyState() => new() { ["tokens"] = new JsonArray(), ["vars"] = new JsonObject(), ["steps"] = new JsonObject(), ["visits"] = new JsonObject(), ["stepCount"] = 0 };

    /// <summary>A copy that shares no JSON with this one.</summary>
    public FlowRunRecord Copy() => this with
    {
        Error = (JsonObject?)Error?.DeepClone(), Trigger = Trigger?.DeepClone(), Input = Input?.DeepClone(), State = (JsonObject)State.DeepClone(), Output = Output?.DeepClone(),
        DraftDefinition = (JsonObject?)DraftDefinition?.DeepClone(),
    };

    public FlowRunListRow ToListRow() => new()
    {
        Id = Id, FlowId = FlowId, FlowName = FlowName, FlowVersion = FlowVersion, Status = Status, Error = (JsonObject?)Error?.DeepClone(), CorrelationId = CorrelationId, Hops = Hops,
        CancelRequested = CancelRequested, StartedBy = StartedBy, CreatedAt = CreatedAt, StartedAt = StartedAt, CompletedAt = CompletedAt,
        Debug = Debug, WakeAt = WakeAt, WaitKind = WaitKind, WaitNodeId = WaitNodeId, WaitSince = WaitSince, WaitRef = WaitRef, WaitDetail = WaitDetail, WaitData = WaitData,
    };
}

/// <summary>The statuses of a step row.</summary>
public static class FlowRunStepStatuses
{
    public const string Running = "running", Waiting = "waiting", Completed = "completed", Failed = "failed", Skipped = "skipped", Cancelled = "cancelled", TimedOut = "timed_out";
}

public sealed record FlowRunStepRecord
{
    public string RunId { get; init; } = "";
    public int Seq { get; init; }
    public string NodeId { get; init; } = "";
    public string Type { get; init; } = "";
    public string Status { get; init; } = FlowRunStepStatuses.Running;
    public int Visit { get; init; }
    public int Attempt { get; init; }
    public string? Port { get; init; }
    public JsonNode? Input { get; init; }
    public JsonNode? Output { get; init; }

    /// <summary><c>{ code, message }</c>.</summary>
    public JsonObject? Error { get; init; }

    public string StartedAt { get; init; } = "";
    public string? CompletedAt { get; init; }

    /// <summary>Only a debug run has one (contract 23.2): <c>{ evaluations, vars, decision, mocked, events, truncated }</c>.</summary>
    public JsonObject? Trace { get; init; }

    /// <summary>True when a guard of another plugin hides what the step holds from the caller.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? DataHidden { get; init; }

    public FlowRunStepRecord Copy() => this with { Input = Input?.DeepClone(), Output = Output?.DeepClone(), Error = (JsonObject?)Error?.DeepClone(), Trace = (JsonObject?)Trace?.DeepClone() };
}

// ---------------------------------------------------------------------------------------------------------------------
// Queries

/// <summary>A page: 1-based <see cref="Page"/> of <see cref="Size"/> rows.</summary>
public readonly record struct FlowPageRequest(int Page, int Size)
{
    public int Skip => Math.Max(0, (Page - 1) * Size);

    public static FlowPageRequest All => new(1, int.MaxValue);
}

/// <summary>The duration sample of <c>GET /flows/stats</c> holds at most this many finished runs (the most recently completed).</summary>
public static class FlowStatsLimits
{
    public const int SampleLimit = 5000;
}

/// <summary>ISO times on <c>CreatedAt</c> (<paramref name="From"/> inclusive, <paramref name="To"/> exclusive); <paramref name="BucketSeconds"/> is 60 or 3600.</summary>
public sealed record FlowStatsQuery(string From, string To, int BucketSeconds, int SampleLimit);

/// <summary>Runs in the range by flow id, the name stored on the run and status: how many, the latest <c>CreatedAt</c> and the latest <c>CompletedAt ?? CreatedAt</c>.</summary>
public sealed record FlowStatsFlowGroup(string FlowId, string FlowName, string Status, int Runs, string LastCreatedAt, string LastDoneAt);

/// <summary>Runs in the range by bucket start (an ISO time at a bucket boundary) and status; empty buckets are absent.</summary>
public sealed record FlowStatsBucketGroup(string At, string Status, int Runs);

/// <summary>A finished run of the duration sample.</summary>
public sealed record FlowStatsSample(string FlowId, string StartedAt, string CompletedAt);

/// <summary>The runs in each active status at this moment (not limited by the range) and the oldest <c>WaitSince</c> of the waiting ones.</summary>
public sealed record FlowStatsNow(int Queued, int Running, int Waiting, string? WaitingSince);

/// <summary>What the store groups for the stats answer; <see cref="FlowStats"/> assembles the answer from it.</summary>
public sealed record FlowStatsRows(int FlowsTotal, int FlowsEnabled, FlowStatsNow Now, IReadOnlyList<FlowStatsFlowGroup> ByFlow, IReadOnlyList<FlowStatsBucketGroup> ByBucket, IReadOnlyList<FlowStatsSample> Sample);

public sealed record FlowPage<T>(IReadOnlyList<T> Items, int Total)
{
    /// <summary>True on a page of step rows a guard hid the data of.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? DataHidden { get; init; }
}

public sealed record FlowListQuery
{
    /// <summary>Text in the name or the title (case-insensitive).</summary>
    public string? Q { get; init; }

    public bool? Enabled { get; init; }

    /// <summary><c>ui</c>, <c>code</c> or a source id.</summary>
    public string? Origin { get; init; }

    /// <summary>Only the flows whose scope is this one.</summary>
    public FlowScope? Scope { get; init; }

    public FlowPageRequest Paging { get; init; } = new(1, 20);
}

public sealed record FlowRunQuery
{
    /// <summary>A flow id.</summary>
    public string? FlowId { get; init; }

    public IReadOnlyList<string>? Status { get; init; }

    /// <summary>ISO times on <c>CreatedAt</c> (<c>From</c> inclusive, <c>To</c> exclusive).</summary>
    public string? From { get; init; }

    public string? To { get; init; }

    /// <summary>
    /// Only runs that wait for one of these kinds; <c>queue</c> (queued, the flow is at its <c>maxConcurrentRuns</c>) and <c>worker</c> (queued before <see cref="WorkerBefore"/>, the flow has room)
    /// are read from the queued runs.
    /// </summary>
    public IReadOnlyList<string>? WaitingFor { get; init; }

    /// <summary>The time before which a queued run counts as waiting for a worker.</summary>
    public string? WorkerBefore { get; init; }

    /// <summary>Only runs waiting since this time or before (ISO).</summary>
    public string? WaitingBefore { get; init; }

    public bool? Debug { get; init; }

    /// <summary><c>waiting</c>: the longest-waiting first.</summary>
    public string? Sort { get; init; }

    public FlowPageRequest Paging { get; init; } = new(1, 20);
}

/// <summary>A value to set, as opposed to one to leave alone (a patch may set a nullable column to null).</summary>
public readonly record struct FlowSet<T>(T Value)
{
    public static implicit operator FlowSet<T>(T value) => new(value);
}

/// <summary>What <see cref="IFlowsStore.SetFlowStateAsync"/> may change: everything but the draft and its revision. A member left null is not touched.</summary>
public sealed record FlowStatePatch
{
    public bool? Enabled { get; init; }
    public bool? Missing { get; init; }
    public bool? EnabledBySource { get; init; }
    public FlowSet<int?>? PublishedVersion { get; init; }
    public bool? DraftChanged { get; init; }
    public FlowTrigger? Trigger { get; init; }
    public FlowLimitColumns? Limits { get; init; }
    public FlowSet<FlowActors?>? Runners { get; init; }
    public FlowSet<FlowScope?>? Scope { get; init; }
    public FlowSet<FlowRecipe?>? Recipe { get; init; }
    public FlowSet<string?>? ContentHash { get; init; }
    public string? Origin { get; init; }
    public FlowSet<string?>? OriginSource { get; init; }
    public FlowSet<string?>? OriginDetail { get; init; }
}

/// <summary>The change stamp and who made the change (<see cref="UpdatedBy"/> is set only when given).</summary>
public sealed record FlowStamp(string UpdatedAt, FlowSet<string?>? UpdatedBy = null);

/// <summary>How many flows there are and the latest <c>UpdatedAt</c>: another instance's change moves it.</summary>
public sealed record FlowChangeStamp(int Count, string? Latest);

public sealed record FlowClaim(string Token, string LeaseUntil);

public sealed record FlowRunCounts(int Queued, int Active);

/// <summary>Several steps written together with a checkpoint.</summary>
public sealed record FlowStepWrites(IReadOnlyList<FlowRunStepRecord>? Insert = null, IReadOnlyList<FlowRunStepRecord>? Update = null);

/// <summary>A custom action (contract section 7a) as stored: the definition plus what the list and the revision guard need.</summary>
public sealed record FlowActionRecord
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Title { get; init; } = "";
    public string Group { get; init; } = "Custom";
    public JsonObject Definition { get; init; } = new();
    public int Revision { get; init; } = 1;
    public string CreatedAt { get; init; } = "";
    public string? CreatedBy { get; init; }
    public string UpdatedAt { get; init; } = "";
    public string? UpdatedBy { get; init; }

    /// <summary>A copy that shares no JSON with this one.</summary>
    public FlowActionRecord Copy() => this with { Definition = (JsonObject)Definition.DeepClone() };
}

/// <summary>How many open tasks a person has and how many of them they claimed.</summary>
public sealed record FlowTaskCounts(int Open, int ClaimedByMe, [property: System.Text.Json.Serialization.JsonIgnore] int ClaimedByOthers = 0);

/// <summary>A flow name is taken (the <c>Name</c> unique index).</summary>
public sealed class FlowNameTakenException(string flowName) : Exception($"the flow name {flowName} is taken")
{
    public string FlowName { get; } = flowName;
}

/// <summary>Limits shared by the stores.</summary>
public static class FlowStoreLimits
{
    /// <summary>The unfinished runs of a flow a candidate scan of one claim tick looks past (see <see cref="IFlowsStore.ClaimRunsAsync"/>): ten times the limit.</summary>
    public const int ClaimCandidateFactor = 10;

    /// <summary>The fewest candidates a claim tick scans.</summary>
    public const int ClaimCandidateMinimum = 100;

    public const int MemoryFinishedRunCap = 1000;
    public const int PruneBatchSize = 500;
}

/// <summary>
/// Where flows, versions, runs and step rows live. The memory store and the EF Core store pass one test suite. Reads of lists never load documents:
/// <see cref="FlowListRow"/> has no draft, <see cref="FlowRunListRow"/> no state, trigger, input or output.
/// </summary>
public interface IFlowsStore
{
    /// <summary><c>memory</c> or <c>sql</c>.</summary>
    string Kind { get; }

    Task ReadyAsync(CancellationToken ct = default);

    // Flows
    Task<FlowPage<FlowListRow>> ListFlowsAsync(FlowListQuery query, CancellationToken ct = default);

    /// <summary>Enabled flows with a published version, trigger columns only (the trigger index).</summary>
    Task<IReadOnlyList<FlowTriggerRow>> ListTriggerFlowsAsync(CancellationToken ct = default);

    Task<FlowRecord?> GetFlowAsync(string idOrName, CancellationToken ct = default);

    /// <summary>Throws <see cref="FlowNameTakenException"/> when the name is taken.</summary>
    Task InsertFlowAsync(FlowRecord flow, CancellationToken ct = default);

    /// <summary>
    /// Writes the flow's fields (everything but its id, creation and last run) when its draft revision is still <paramref name="expectedRevision"/>,
    /// and sets the revision to <c>expectedRevision + 1</c>. False (nothing written) when it moved.
    /// </summary>
    Task<bool> UpdateFlowAsync(FlowRecord flow, int expectedRevision, CancellationToken ct = default);

    /// <summary>Changes state columns without touching the draft or its revision; the stamp moves <c>UpdatedAt</c>. False when there is no such flow.</summary>
    /// <summary>
    /// Stores the flow's last trigger error unless one is stored that is younger than <paramref name="minInterval"/> (judged by the stored <c>At</c> against <c>error.At</c>, so several copies write no
    /// more often than one); answers whether it wrote. Not an edit: <c>UpdatedAt</c>, <c>UpdatedBy</c>, the draft revision and the published version stay.
    /// </summary>
    Task<bool> RecordTriggerErrorAsync(string flowId, FlowTriggerError error, TimeSpan minInterval, CancellationToken ct = default);

    /// <summary>Clears the stored trigger error of these flows; answers how many had one (one count and, only when some had one, one update).</summary>
    Task<int> ClearTriggerErrorAsync(IReadOnlyCollection<string> flowIds, CancellationToken ct = default);

    Task<bool> SetFlowStateAsync(string id, FlowStatePatch patch, FlowStamp stamp, CancellationToken ct = default);

    /// <summary>Deletes the flow, its versions, runs and step rows.</summary>
    Task DeleteFlowAsync(string id, CancellationToken ct = default);

    /// <summary>One query: how many flows there are and the latest <c>UpdatedAt</c>.</summary>
    Task<FlowChangeStamp> ChangeStampAsync(CancellationToken ct = default);

    // Custom actions
    /// <summary>Ordered by name; <paramref name="q"/> matches the name and the title (case-insensitive, plain text).</summary>
    Task<FlowPage<FlowActionRecord>> ListActionsAsync(string? q, FlowPageRequest paging, CancellationToken ct = default);

    /// <summary>Every action, by name (the registry loads them at start and when the stamp moved).</summary>
    Task<IReadOnlyList<FlowActionRecord>> AllActionsAsync(CancellationToken ct = default);

    Task<FlowActionRecord?> GetActionAsync(string idOrName, CancellationToken ct = default);

    /// <summary>Throws <see cref="FlowNameTakenException"/> when the name is taken.</summary>
    Task InsertActionAsync(FlowActionRecord action, CancellationToken ct = default);

    /// <summary>Writes the action when its revision is still <paramref name="expectedRevision"/>, and sets it to <c>expectedRevision + 1</c>. False when it moved or is gone.</summary>
    Task<bool> UpdateActionAsync(FlowActionRecord action, int expectedRevision, CancellationToken ct = default);

    Task DeleteActionAsync(string id, CancellationToken ct = default);

    /// <summary>One query: how many actions there are and the latest <c>UpdatedAt</c> (another instance's change moves it).</summary>
    Task<FlowChangeStamp> ActionStampAsync(CancellationToken ct = default);

    // Tasks for people (contract section 7c)
    /// <summary>False when a task of that run, node and visit exists already (a step runs once per visit).</summary>
    Task<bool> InsertTaskAsync(FlowTaskRecord task, CancellationToken ct = default);

    Task<FlowTaskRecord?> GetTaskAsync(string id, CancellationToken ct = default);

    Task<FlowTaskRecord?> GetTaskByVisitAsync(string runId, string nodeId, int visit, CancellationToken ct = default);

    /// <summary>Newest first. With <see cref="FlowTaskQuery.Mine"/>: tasks whose actors hold one of the keys, plus those the user claimed.</summary>
    Task<FlowPage<FlowTaskRecord>> ListTasksAsync(FlowTaskQuery query, CancellationToken ct = default);

    /// <summary>The open tasks of the user's keys and how many of them the user claimed; with <paramref name="now"/>, an open task past its due time is not counted.</summary>
    Task<FlowTaskCounts> CountTasksAsync(FlowTaskMine mine, string? now = null, CancellationToken ct = default);

    /// <summary>The distinct permissions named by the actors of open tasks (a holder of a wildcard cannot be found by an index).</summary>
    Task<IReadOnlyList<string>> OpenTaskPermissionsAsync(CancellationToken ct = default);

    /// <summary>Takes an open task nobody else claimed.</summary>
    Task<bool> ClaimTaskAsync(string id, FlowTaskPerson by, string at, CancellationToken ct = default);

    /// <summary>Gives a claim up: by <paramref name="byId"/> (null: whoever holds it).</summary>
    Task<bool> ReleaseTaskAsync(string id, string? byId, CancellationToken ct = default);

    /// <summary>Completes an open task that is unclaimed or claimed by <paramref name="by"/>; false when it is not (or is closed already).</summary>
    Task<bool> CompleteTaskAsync(string id, FlowTaskPerson by, FlowTaskAnswer done, string at, CancellationToken ct = default);

    /// <summary>Closes an open task as <c>cancelled</c> or <c>expired</c>.</summary>
    Task<bool> CloseTaskAsync(string id, string status, string at, CancellationToken ct = default);

    /// <summary>Cancels the open tasks of a run and answers them.</summary>
    Task<IReadOnlyList<FlowTaskRecord>> CloseTasksOfRunAsync(string runId, string at, CancellationToken ct = default);

    /// <summary>Replaces the actors of an open task and drops its claim.</summary>
    Task<bool> ReassignTaskAsync(string id, FlowActors actors, CancellationToken ct = default);

    /// <summary>Open tasks whose due time has passed, earliest first.</summary>
    Task<IReadOnlyList<FlowTaskRecord>> DueTasksAsync(string now, int limit, CancellationToken ct = default);

    /// <summary>Open tasks whose reminder is due; <see cref="ClearRemindAsync"/> marks one as reminded.</summary>
    Task<IReadOnlyList<FlowTaskRecord>> RemindableTasksAsync(string now, int limit, CancellationToken ct = default);

    Task ClearRemindAsync(string id, CancellationToken ct = default);

    // Versions
    Task InsertVersionAsync(FlowVersionRecord version, CancellationToken ct = default);

    Task<FlowVersionRecord?> GetVersionAsync(string flowId, int version, CancellationToken ct = default);

    /// <summary>Newest first.</summary>
    Task<FlowPage<FlowVersionListRow>> ListVersionsAsync(string flowId, FlowPageRequest paging, CancellationToken ct = default);

    // Runs
    /// <summary>False when the run's <c>DedupKey</c> exists.</summary>
    Task<bool> InsertRunAsync(FlowRunRecord run, CancellationToken ct = default);

    /// <summary>The run with that <c>DedupKey</c> (null: none).</summary>
    Task<FlowRunRecord?> GetRunByDedupKeyAsync(string key, CancellationToken ct = default);

    /// <summary>One transaction; skips runs whose <c>DedupKey</c> exists (or repeats within the batch); answers how many were new.</summary>
    Task<int> InsertRunsAsync(IReadOnlyList<FlowRunRecord> runs, CancellationToken ct = default);

    /// <summary>
    /// Claims up to <paramref name="limit"/> runs, oldest first: <c>queued</c> ones that have a slot, <c>waiting</c> ones with <c>WakeAt &lt;= now</c> and
    /// <c>running</c> ones whose lease expired (or was released). Claimed runs become <c>running</c> with the claim's token and lease; the full records are
    /// answered. <paramref name="maxConcurrent"/> gives a flow's <c>maxConcurrentRuns</c>; a queued run is claimed only while the flow's <c>running</c> +
    /// <c>waiting</c> runs (counted by one grouped query for all the flows that have a queued candidate, plus those this call claims) stay below it.
    /// With nothing due this is one query. Scans at most <c>limit * 10</c> (at least 100) candidates, so a flow at its limit cannot starve the others.
    /// The claim itself is ONE conditional update that repeats the due condition, so of two instances claiming one run exactly one wins.
    /// </summary>
    Task<IReadOnlyList<FlowRunRecord>> ClaimRunsAsync(string now, int limit, FlowClaim claim, Func<string, int> maxConcurrent, CancellationToken ct = default);

    /// <summary>Runs holding a slot (<c>running</c> + <c>waiting</c>) per flow, one grouped query; all flows when <paramref name="flowIds"/> is null.</summary>
    Task<IReadOnlyDictionary<string, int>> ActiveRunCountsAsync(IReadOnlyCollection<string>? flowIds = null, CancellationToken ct = default);

    /// <summary>Queued and held (running + waiting) runs of the given flows, in one grouped query (the trigger counters).</summary>
    Task<IReadOnlyDictionary<string, FlowRunCounts>> RunCountsAsync(IReadOnlyCollection<string> flowIds, CancellationToken ct = default);

    /// <summary><c>queued</c> runs of a flow (<c>limits.maxQueued</c>).</summary>
    Task<int> QueuedRunCountAsync(string flowId, CancellationToken ct = default);

    /// <summary><c>queued</c>, <c>running</c> and <c>waiting</c> runs of a flow (deleting it).</summary>
    Task<int> UnfinishedRunCountAsync(string flowId, CancellationToken ct = default);

    /// <summary>
    /// A checkpoint, as ONE transaction: writes the run (when <paramref name="claimToken"/> is still its claim), inserts the steps (a row that exists is
    /// replaced) and updates the others, and moves the flow's last-run columns. False, with nothing written, when the claim was lost.
    /// </summary>
    Task<bool> SaveRunAsync(FlowRunRecord run, string claimToken, FlowStepWrites? steps = null, CancellationToken ct = default);

    Task<bool> RenewLeaseAsync(string runId, string claimToken, string leaseUntil, CancellationToken ct = default);

    /// <summary>Gives the claim up (a drain): the run is claimable at once.</summary>
    Task<bool> ReleaseClaimAsync(string runId, string claimToken, CancellationToken ct = default);

    Task<FlowRunRecord?> GetRunAsync(string id, CancellationToken ct = default);

    /// <summary>Newest first.</summary>
    Task<FlowPage<FlowRunListRow>> ListRunsAsync(FlowRunQuery query, CancellationToken ct = default);

    /// <summary>The grouped counts and the duration sample behind <c>GET /flows/stats</c>: counts are grouped in the store, only the sample reads rows.</summary>
    Task<FlowStatsRows> RunStatsAsync(FlowStatsQuery query, CancellationToken ct = default);

    /// <summary>
    /// The error code of the most recent failed or timed-out run (by <c>CompletedAt ?? CreatedAt</c>, then the larger id) of each flow among the runs created in
    /// <c>[from, to)</c>; null when that run has no error code. A flow without such a run is absent.
    /// </summary>
    Task<IReadOnlyDictionary<string, string?>> LastFailureCodesAsync(IReadOnlyCollection<string> flowIds, string from, string to, CancellationToken ct = default);

    /// <summary>Sets <c>CancelRequested</c> on a <c>queued</c>, <c>running</c> or <c>waiting</c> run; false for a finished or unknown run.</summary>
    Task<bool> RequestCancelAsync(string runId, CancellationToken ct = default);

    /// <summary>The flag <see cref="RequestCancelAsync"/> set (one narrow read: a checkpoint never writes it, so a cancel made during one is not lost).</summary>
    Task<bool> IsCancelRequestedAsync(string runId, CancellationToken ct = default);

    /// <summary>
    /// Puts a <c>failed</c> or <c>timed_out</c> run back to <c>queued</c> in one conditional update: <paramref name="state"/> replaces its state, and its
    /// output, error, start, completion, wake time, claim and cancel request are cleared (<c>CreatedAt</c> is kept). Answers the run, or null when it is
    /// not in one of those statuses (or is gone).
    /// </summary>
    Task<FlowRunRecord?> RetryRunAsync(string runId, JsonObject state, CancellationToken ct = default);

    /// <summary>
    /// Delivers <paramref name="result"/> to a run for the step at <paramref name="nodeId"/> and <paramref name="visit"/>, in one transaction that locks the run row.
    /// A <c>waiting</c> run parked there on a signal (its token has <c>wait</c> and <c>signal</c> and no result): the result goes into the token and the run's <c>WakeAt</c> becomes
    /// <paramref name="wakeAt"/> (<see cref="FlowSignalOutcome.Delivered"/>). An unfinished run whose token is on that node and visit but not parked yet (the step made something
    /// answerable and is still executing): the signal is KEPT with the run, at most one per node and visit, a second is ignored (<see cref="FlowSignalOutcome.Recorded"/>);
    /// <see cref="SaveRunAsync"/> hands it to the step in the write that parks it. <see cref="FlowSignalOutcome.NotWaiting"/> for anything else (gone, finished, another node or visit,
    /// a result already). Kept signals go with the write that ends the run.
    /// </summary>
    Task<FlowSignalOutcome> SignalRunAsync(string runId, string nodeId, int visit, FlowSignalResult result, string wakeAt, CancellationToken ct = default);

    /// <summary>Ordered by <c>Seq</c>.</summary>
    Task<FlowPage<FlowRunStepRecord>> ListStepsAsync(string runId, FlowPageRequest paging, CancellationToken ct = default);

    /// <summary>All the step rows of a run in one of these statuses, by <c>Seq</c> (not paged: what cancelling children, retrying and rebuilding event waits need).</summary>
    Task<IReadOnlyList<FlowRunStepRecord>> ListStepsByStatusAsync(string runId, IReadOnlyCollection<string> statuses, CancellationToken ct = default);

    /// <summary>Deletes finished runs completed before <paramref name="before"/>, and their steps, <paramref name="batchSize"/> runs per transaction; how many runs.</summary>
    Task<int> PruneRunsAsync(string before, int batchSize = FlowStoreLimits.PruneBatchSize, CancellationToken ct = default);

    // ------------------------------------------------------------------ webhook tokens (one per flow)

    /// <summary>The flow a webhook token belongs to.</summary>
    Task<string?> FlowOfHookAsync(string token, CancellationToken ct = default);

    /// <summary>The token of a flow, if it has one.</summary>
    Task<string?> HookOfFlowAsync(string flowId, CancellationToken ct = default);

    /// <summary>Gives the flow this token (replacing its old one). False when another flow has the token.</summary>
    Task<bool> SetHookAsync(string flowId, string token, string at, CancellationToken ct = default);

    // ------------------------------------------------------------------ event waits (contract section 8)

    /// <summary>Stores the wait of a <c>wait_for_event</c> step (the row of the same run, step and token is replaced).</summary>
    Task AddEventWaitAsync(FlowEventWaitRow wait, CancellationToken ct = default);

    /// <summary>The waits for any of these event types, oldest first (one query for a whole batch of events).</summary>
    Task<IReadOnlyList<FlowEventWaitRow>> ListEventWaitsAsync(IReadOnlyCollection<string> types, CancellationToken ct = default);

    /// <summary>Deletes waits by id; how many.</summary>
    Task<int> DeleteEventWaitsAsync(IReadOnlyCollection<string> ids, CancellationToken ct = default);

    /// <summary>
    /// Deletes every wait of a run (whichever process ends the run does it), or only those of one step (a wait that timed out), or of one visit of a step (<paramref name="tokenId"/>,
    /// which narrows <paramref name="stepId"/>); how many.
    /// </summary>
    Task<int> DeleteEventWaitsOfRunAsync(string runId, string? stepId = null, CancellationToken ct = default, string? tokenId = null);

    /// <summary>
    /// Records the waits of one visit of a step of a plugin (all rows share the run, step and token): the rows of that visit written before are replaced by these. An empty list
    /// writes nothing.
    /// </summary>
    Task InsertEventWaitsAsync(IReadOnlyList<FlowEventWaitRow> waits, CancellationToken ct = default);

    /// <summary>How many waits the store holds, for one run or all (tests, "needs attention").</summary>
    Task<int> CountEventWaitsAsync(string? runId = null, CancellationToken ct = default);

    /// <summary>The waits there are, per flow and awaited type, at most <paramref name="limit"/> (by flow name, then type; ordinal): what <c>GET /events/subscribers</c> lists as <c>flow-wait</c>.</summary>
    Task<IReadOnlyList<FlowEventWaitCount>> EventWaitCountsAsync(int limit, CancellationToken ct = default);
}

/// <summary>
/// A row of <c>FlowEventWaits</c>: a run parked on <c>wait_for_event</c>. <c>StepId</c> is the node id and <c>TokenId</c> the visit of that node (what a signal needs).
/// <c>MatchJson</c> is <c>{ match?, filter?, until, permissions }</c>: what the event must carry, when the wait ends by itself and what the run may read (checked at delivery).
/// </summary>
public sealed record FlowEventWaitRow(string Id, string RunId, string StepId, string TokenId, string Type, string? MatchJson, string CreatedAt);

/// <summary>What <see cref="IFlowsStore.SignalRunAsync"/> did with a signal.</summary>
public enum FlowSignalOutcome
{
    /// <summary>The run was parked on the signal: the result is in its token and it is due.</summary>
    Delivered,
    /// <summary>The step has not parked yet: the signal is kept with the run for the park.</summary>
    Recorded,
    /// <summary>Nothing to deliver to or keep for.</summary>
    NotWaiting,
}

/// <summary>The signal primitive's rules on a run's state, shared by the stores: which token a signal may be delivered to, and the result as the token keeps it.</summary>
public static class FlowSignals
{
    /// <summary>True when <paramref name="token"/> is parked for a signal at the node and visit and has no result yet.</summary>
    public static bool Delivers(JsonObject token, string nodeId, int visit) =>
        FlowModel.Text(token, "nodeId") == nodeId
        && Qodalis.Server.Expressions.FlowExpression.IsNumber(token["visit"], out var at) && (int)at == visit
        && Qodalis.Server.Expressions.FlowExpression.IsBool(token["signal"], out var signal) && signal
        && token["result"] == null;

    /// <summary>True when <paramref name="token"/> is on the node and visit and has no result yet (parked or not).</summary>
    public static bool IsAt(JsonObject token, string nodeId, int visit) =>
        FlowModel.Text(token, "nodeId") == nodeId
        && Qodalis.Server.Expressions.FlowExpression.IsNumber(token["visit"], out var at) && (int)at == visit
        && token["result"] == null;

    /// <summary>True when the token has <c>wait</c> (a timer or a subflow-less wait, not a signal): nothing to keep for it.</summary>
    public static bool IsWaiting(JsonObject token) => Qodalis.Server.Expressions.FlowExpression.IsBool(token["wait"], out var w) && w;

    /// <summary>
    /// The park of a run: when <paramref name="state"/>'s token is parked for a signal (and has no result) and <paramref name="kept"/> (<c>[{ nodeId, visit, result }]</c>) holds a signal for its node
    /// and visit, removes that signal from <paramref name="kept"/>, sets it as the token's result and answers true (the run is due at once).
    /// </summary>
    public static bool TakeKept(JsonArray kept, JsonObject state)
    {
        if (state["tokens"] is not JsonArray { Count: > 0 } tokens || tokens[0] is not JsonObject tok) return false;
        var nodeId = FlowModel.Text(tok, "nodeId") ?? "";
        if (!Qodalis.Server.Expressions.FlowExpression.IsNumber(tok["visit"], out var at) || !Delivers(tok, nodeId, (int)at)) return false;
        for (var i = 0; i < kept.Count; i++)
        {
            if (kept[i] is not JsonObject k || FlowModel.Text(k, "nodeId") != nodeId || !Qodalis.Server.Expressions.FlowExpression.IsNumber(k["visit"], out var kv) || (int)kv != (int)at) continue;
            tok["result"] = (k["result"] as JsonObject ?? new JsonObject()).DeepClone();
            kept.RemoveAt(i);
            return true;
        }
        return false;
    }

    /// <summary>The result as stored in the token: <c>{ port?, output?, vars?, error?: { code, message } }</c>.</summary>
    public static JsonObject ToJson(FlowSignalResult result)
    {
        var json = new JsonObject();
        if (result.Port != null) json["port"] = result.Port;
        if (result.Output != null) json["output"] = result.Output.DeepClone();
        if (result.Vars != null) json["vars"] = result.Vars.DeepClone();
        if (result.Error != null) json["error"] = new JsonObject { ["code"] = result.Error.Code, ["message"] = result.Error.Message };
        return json;
    }
}
