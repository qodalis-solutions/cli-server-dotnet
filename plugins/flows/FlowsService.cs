using Qodalis.Server.Expressions;
using Qodalis.Server.Parameters;
using ParameterList = Qodalis.Server.Parameters.Parameters;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Plugin.Flows.Yaml;
using Qodalis.Server.Security;

namespace Qodalis.Server.Plugin.Flows;

/// <summary>The permissions of the flows API.</summary>
public static class FlowsPermissions
{
    public const string Read = "flows:read", Edit = "flows:edit", Publish = "flows:publish", Run = "flows:run", Admin = "flows:admin", Tasks = "flows:tasks", Cache = "flows:cache";
}

/// <summary>The settings the plugin entry (or <see cref="QdFlowsBuilder.SetSettings"/>) reads live: what a change in the Console applies without a restart.</summary>
public sealed record FlowsRuntimeSettings
{
    public int MaxRunSeconds { get; init; } = FlowsServiceSettings.DefaultMaxRunSeconds;
    public int MaxRunDays { get; init; } = FlowsServiceSettings.DefaultMaxRunDays;
    public int MaxRunSteps { get; init; } = FlowsServiceSettings.DefaultMaxRunSteps;
    public int RunRetentionDays { get; init; } = FlowsServiceSettings.DefaultRunRetentionDays;
    public int WorkerIntervalMs { get; init; } = FlowsServiceSettings.DefaultWorkerIntervalMs;
    public int MaxParallelRuns { get; init; } = FlowsServiceSettings.DefaultMaxParallelRuns;
    public IReadOnlyList<string> HttpAllowedHosts { get; init; } = [];

    /// <summary>The plugin option <c>cacheNamespaces</c>: namespaces besides <c>flows.steps</c> that the <c>cache.invalidate</c> step may name (default none).</summary>
    public IReadOnlyList<string> CacheNamespaces { get; init; } = [];
}

/// <summary>The settings of the service the plugin reads from the configuration.</summary>
public sealed class FlowsServiceSettings
{
    private int? _maxRunSeconds, _maxRunDays, _maxRunSteps, _runRetentionDays, _workerIntervalMs, _maxParallelRuns;

    /// <summary>When set (<see cref="QdFlowsBuilder.SetSettings"/>) the four numbers are read from it at every use.</summary>
    internal Func<FlowsRuntimeSettings>? Live { get; set; }

    /// <summary>
    /// The longest a run may be active (since it started or was last picked up after a wait or a task; waiting does not use it up) before it ends <c>timed_out</c>; the
    /// default timeout of <see cref="FlowsService.WaitForRunAsync"/> (default 86400).
    /// </summary>
    public int? MaxRunSeconds
    {
        get => Live != null ? Live().MaxRunSeconds : _maxRunSeconds;
        set => _maxRunSeconds = value;
    }

    /// <summary>The whole life of a run, waits included, before it ends <c>timed_out</c>; a task <c>due</c> or a wait longer than this is an issue at publish (default 30, at most 365).</summary>
    public int? MaxRunDays
    {
        get => Live != null ? Live().MaxRunDays : _maxRunDays;
        set => _maxRunDays = value;
    }

    /// <summary>The steps one run may enter, each pass of a loop counting; over it the run fails with <c>step_limit</c> (default 10000, at most 100000).</summary>
    public int? MaxRunSteps
    {
        get => Live != null ? Live().MaxRunSteps : _maxRunSteps;
        set => _maxRunSteps = value;
    }

    /// <summary>Finished runs older than this many days are deleted once a day (default 30).</summary>
    public int? RunRetentionDays
    {
        get => Live != null ? Live().RunRetentionDays : _runRetentionDays;
        set => _runRetentionDays = value;
    }

    public const int DefaultWorkerIntervalMs = 2000, DefaultMaxParallelRuns = 10, DefaultMaxRunSeconds = 86_400, DefaultMaxRunDays = 30, DefaultMaxRunSteps = 10_000, DefaultRunRetentionDays = 30;

    /// <summary>How often a server instance looks for runs to advance (default 2000).</summary>
    public int? WorkerIntervalMs
    {
        get => Live != null ? Live().WorkerIntervalMs : _workerIntervalMs;
        set => _workerIntervalMs = value;
    }

    /// <summary>How many runs an instance advances at once (default 10).</summary>
    public int? MaxParallelRuns
    {
        get => Live != null ? Live().MaxParallelRuns : _maxParallelRuns;
        set => _maxParallelRuns = value;
    }

    /// <summary>
    /// <c>secrets.&lt;NAME&gt;</c> for the flows, asked first (then the environment variable <c>QD_FLOW_SECRET_&lt;NAME&gt;</c>, then an
    /// <see cref="Qodalis.Server.Abstractions.Flows.IFlowSecretService"/> another plugin registers). A missing secret is null.
    /// </summary>
    public Func<string, string?>? HostSecrets { get; set; }

    /// <summary>The hosts <c>action.http</c> may call (empty or unset: any public host); the plugin setting <c>httpAllowedHosts</c>. Read at every call.</summary>
    public Func<IReadOnlyList<string>>? HttpAllowedHosts { get; set; }

    private IReadOnlyList<string>? _cacheNamespaces;

    /// <summary>The plugin option <c>cacheNamespaces</c>: namespaces besides <c>flows.steps</c> a <c>cache.invalidate</c> step may name (default none). Read at every use.</summary>
    public IReadOnlyList<string> CacheNamespaces
    {
        get => Live != null ? Live().CacheNamespaces : _cacheNamespaces ?? [];
        set => _cacheNamespaces = value;
    }

    /// <summary>What <c>action.http</c> sends through (default: the SSRF-guarded client); tests reach a local server with it.</summary>
    public Qodalis.Server.Abstractions.Actions.HttpActionDeps? HttpAction { get; set; }
}

/// <summary>What the service needs of its host.</summary>
public sealed class FlowsServiceOptions
{
    public required IFlowsStore Store { get; init; }

    /// <summary>
    /// Whether the caller may use the named secret (the rules of the vault, in the caller's own view): saving a definition that newly reads a secret the caller may not use is refused,
    /// so a flow cannot be used to read what its author could not. Existing references keep working. Without it nothing is checked.
    /// </summary>
    public Func<QdPrincipal, string, bool>? SecretUse { get; init; }

    public required FlowStepRegistry Registry { get; init; }
    public required IQdEventBus EventBus { get; init; }

    /// <summary>True when the permission catalog has the permission (the validator warns about unknown ones).</summary>
    public required Func<string, bool> HasPermission { get; init; }

    /// <summary>Writes an audit entry (its timestamp is set by the service). Failures are logged, never thrown. Null: no audit.</summary>
    public Func<AuditEntry, CancellationToken, Task>? Audit { get; init; }

    /// <summary>The permissions a literal command line needs (the validator checks them against the definition's grants).</summary>
    public Func<string, IReadOnlyList<string>>? CommandPermissions { get; init; }

    /// <summary>The clock of every time the service writes or reads (default <see cref="TimeProvider.System"/>).</summary>
    public TimeProvider? TimeProvider { get; init; }

    public ILogger? Logger { get; init; }
    public FlowsServiceSettings? Settings { get; init; }

    /// <summary>Called after a run is queued (or cancelled, or retried), so the worker looks at it now instead of at its next tick.</summary>
    public Action? OnRunQueued { get; init; }

    /// <summary>True for an event type another plugin declares and does not let flows publish (<c>publishable</c> unset): a literal one in <c>publish_event</c> is then <c>reserved_event_type</c>.</summary>
    public Func<string, bool>? ReservedEventType { get; init; }

    /// <summary>Why a literal event type may not start or resume a flow that holds these permissions (<c>event_not_triggerable</c>, <c>event_permission</c>), or null (contract 3A.1).</summary>
    public Func<string, IReadOnlyList<string>, (string Code, string Message)?>? EventTrigger { get; init; }

    /// <summary>Closes the open tasks of a run, with their notifications (deleting a flow with <c>force</c> does it before the runs go). Null: there is no tasks service.</summary>
    public Func<string, Task>? CloseRunTasks { get; init; }

    /// <summary>The title of a definition source (<c>OriginTitle</c> of a flow).</summary>
    public Func<string, string?>? OriginTitle { get; init; }

    /// <summary>The server's cache, the namespace <c>flows</c>: <c>GET /flows/stats</c> is kept in it (contract 35.5). Null: nothing is kept.</summary>
    public Func<Qodalis.Server.Abstractions.Cache.IQdCache?>? Cache { get; init; }

    /// <summary>What other plugins guard about flows: who reads run data, who puts a version live (spec 19.1).</summary>
    public FlowGuardSet? Guards { get; init; }

    /// <summary>The last error the trigger of a flow raised in this process (<c>FlowView.LastTriggerError</c>).</summary>


    /// <summary>The view of the cache namespace <c>flows.steps</c>: where the results kept by the <c>cache</c> option of steps live; their entries of a flow go when it is published, disabled or deleted (contract 35.6).</summary>
    public Func<Qodalis.Server.Abstractions.Cache.IQdCache?>? StepCache { get; init; }
}

/// <summary>
/// The query of the list endpoints, as the strings of a query string so the service validates them like Node: <c>page</c> (1 to 1000000, default 1),
/// <c>size</c> (1 to 100, default 20); <see cref="Q"/>, <see cref="Enabled"/> and <see cref="Origin"/> filter flows; <see cref="Flow"/> (id or name),
/// <see cref="Status"/> (comma separated), <see cref="From"/> and <see cref="To"/> filter runs.
/// </summary>
public sealed record FlowQuery
{
    public string? Page { get; init; }
    public string? Size { get; init; }
    public string? Q { get; init; }
    public string? Enabled { get; init; }
    public string? Origin { get; init; }
    public string? Flow { get; init; }
    public string? Status { get; init; }
    public string? From { get; init; }
    public string? To { get; init; }

    /// <summary>Runs list: kinds the runs wait for, comma-separated (contract 23.1).</summary>
    public string? WaitingFor { get; init; }

    /// <summary>Runs list: a duration (<c>1h</c>, <c>2d</c>): only runs waiting longer than that.</summary>
    public string? WaitingOver { get; init; }

    /// <summary>Runs list: <c>true</c> or <c>false</c>, debug runs or the others.</summary>
    public string? Debug { get; init; }

    /// <summary>Runs list: <c>waiting</c> puts the longest-waiting first.</summary>
    public string? Sort { get; init; }

    /// <summary>A run id: the tasks of that run only (the tasks list).</summary>
    public string? Run { get; init; }

    /// <summary><c>all</c>: every task of every flow (the tasks list, <c>flows:admin</c>).</summary>
    public string? Scope { get; init; }
}

/// <summary>
/// The body of a create. The values are JSON nodes so the service can answer <c>invalid_field</c> for a wrong type, as the API does; a null member is
/// the same as one that is not there.
/// </summary>
public sealed record FlowCreateRequest
{
    public JsonNode? Name { get; init; }
    public JsonNode? Title { get; init; }
    public JsonNode? Description { get; init; }
    public JsonNode? Definition { get; init; }

    /// <summary>
    /// What a plugin made the flow from (a recipe and its values), set only by a plugin calling this service in process: the HTTP API and the MCP tools never fill it, so nobody can claim a flow was made by a recipe.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public FlowRecipeGiven? Recipe { get; init; }
}

/// <summary>A recipe marker as a plugin gives it (the hash is computed by the flows plugin from the draft that is saved).</summary>
public sealed record FlowRecipeGiven(string Recipe, JsonObject Params);

/// <summary>The body of a draft save: only what is given changes; <see cref="ExpectedRevision"/> is the <c>draftRevision</c> the caller loaded.</summary>
public sealed record FlowSaveRequest
{
    public JsonNode? Title { get; init; }
    public JsonNode? Description { get; init; }
    public JsonNode? Definition { get; init; }
    public JsonNode? ExpectedRevision { get; init; }

    /// <summary>A new marker from a plugin (see <see cref="FlowCreateRequest.Recipe"/>); without one the old marker is kept while the draft is still what the recipe made.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public FlowRecipeGiven? Recipe { get; init; }
}

public sealed record FlowDuplicateRequest
{
    public JsonNode? Name { get; init; }
    public JsonNode? Title { get; init; }
}

/// <summary>What a start of a run needs: the input (null: <c>{}</c>) and the version to run (<see cref="Version"/>, or <see cref="Draft"/>; neither: the published one).</summary>
public sealed record FlowRunRequest
{
    public JsonNode? Input { get; init; }
    public int? Version { get; init; }
    public bool Draft { get; init; }

    /// <summary>
    /// A test run (a plugin starting it for a person who is trying a button or a form): the input is an object that carries <c>test: true</c> and the flow's <c>overlap</c> limit is not applied
    /// (<c>maxQueued</c> still is: a test really does the work). The caller still needs <c>flows:run</c>. Never set by the HTTP API or the MCP tools.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Test { get; init; }

    /// <summary>A run whose input and trigger payload are used instead of <see cref="Input"/> (also without <see cref="Debug"/>).</summary>
    public string? FromRun { get; init; }

    /// <summary>A debug run records a trace per step and can be paused (contract 23): needs <c>flows:edit</c> besides <c>flows:run</c>.</summary>
    public bool Debug { get; init; }

    /// <summary><c>first</c> or <c>each</c>.</summary>
    public JsonNode? Pause { get; init; }

    /// <summary>Step ids to pause before.</summary>
    public JsonNode? Breakpoints { get; init; }

    /// <summary>Step id to <c>{ port, output? }</c>: the step is not executed.</summary>
    public JsonNode? Mocks { get; init; }
}

/// <summary>A flow row with the title of the source it comes from.</summary>
public record FlowListItem : FlowListRow
{
    public FlowListItem(FlowListRow row) : base(row)
    {
    }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? OriginTitle { get; init; }

    /// <summary>The caller may start the flow by hand (<c>flows:run</c> and, when the flow names runners, a match): the Run button follows it. Set by list and get.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? CanRun { get; init; }
}

/// <summary>A flow with its draft, the draft's revision and the issues of the draft.</summary>
public sealed record FlowView : FlowListItem
{
    public FlowView(FlowListRow row) : base(row)
    {
    }

    public JsonObject Definition { get; init; } = new();
    public int DraftRevision { get; init; }
    public IReadOnlyList<FlowIssue> Issues { get; init; } = [];

    /// <summary>The JSON Schema of what the manual trigger of the draft asks for (from its <c>params</c>, or its own <c>inputSchema</c>); absent when it asks for nothing: the run dialog builds its form from it.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public JsonObject? InputSchema { get; init; }

}

/// <summary>A failure of a plugin trigger: what it said and when.</summary>
public sealed record FlowTriggerError(string Message, string At, [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Code = null);

/// <summary>A run without its claim, with the definition it executes (its version's, or its copy of the draft).</summary>
public sealed record FlowRunView : FlowRunListRow
{
    public FlowRunView(FlowRunListRow row) : base(row)
    {
    }

    public JsonNode? Trigger { get; init; }
    public JsonNode? Input { get; init; }
    public JsonObject State { get; init; } = FlowRunRecord.EmptyState();
    public JsonNode? Output { get; init; }
    public string? DedupKey { get; init; }
    public JsonObject? Definition { get; init; }

    /// <summary>Why a queued or waiting run stands still (contract 23.1).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public FlowWaitingFor? WaitingFor { get; init; }
}

/// <summary>The result of <see cref="FlowsService.Validate"/>.</summary>
/// <summary>The body of <c>POST /yaml</c>: stored flows (<c>Ids</c>: a list of ids or names) or one definition with its name, title, description and enabled state.</summary>
public sealed record FlowYamlExportRequest
{
    public JsonNode? Ids { get; init; }
    public JsonNode? Name { get; init; }
    public JsonNode? Title { get; init; }
    public JsonNode? Description { get; init; }
    public JsonNode? Enabled { get; init; }
    public JsonNode? Definition { get; init; }
}

/// <summary>The answer of <c>POST /yaml</c>.</summary>
public sealed record FlowYamlText(string Yaml);

/// <summary>One flow of an import.</summary>
public sealed record FlowImported(string Id, string Name, bool Created, IReadOnlyList<FlowIssue> Issues);

/// <summary>The answer of publishing: the version, and the warnings of the published draft (validation and the guards of other plugins).</summary>
public sealed record FlowPublished(int Version, IReadOnlyList<FlowIssue> Issues);

/// <summary>The answer of <c>POST /import</c>.</summary>
public sealed record FlowImportResult(IReadOnlyList<FlowImported> Flows);

public sealed record FlowValidation(bool Valid, IReadOnlyList<FlowIssue> Issues);

/// <summary>A step type as a job sees it.</summary>
public sealed record FlowStepKind(string Title, bool Available, IReadOnlyList<string> Ports, IReadOnlyList<string> RequiredPermissions, JsonObject ConfigSchema);

public sealed record FlowWaitOptions
{
    /// <summary>How long to wait; default the setting <c>MaxRunSeconds</c> (86400).</summary>
    public TimeSpan? Timeout { get; init; }

    /// <summary>How often the store is read (default 200 ms).</summary>
    public TimeSpan? Poll { get; init; }
}

public sealed record FlowStepRunOptions
{
    public string? IdempotencyKey { get; init; }
    public string? Label { get; init; }

    /// <summary>The id the step sees as the run's (a job passes its execution id: it becomes the correlation id of the events the step publishes).</summary>
    public string? RunId { get; init; }
}

/// <summary>The flows service: everything the API, the commands, the jobs plugin and the engine do with flows, versions and runs, with the permission checks, audit and events.</summary>
public sealed partial class FlowsService
{
    /// <summary>Who may do everything: sources, jobs and code.</summary>
    public static readonly QdPrincipal SystemCaller = new("system", "system", ["*"]);

    private static readonly HashSet<string> ReservedNames = new(FlowModel.ReservedFlowNames, StringComparer.Ordinal);

    private readonly FlowsServiceOptions _options;
    private readonly IFlowsStore _store;
    private readonly FlowStepRegistry _registry;
    private readonly IQdEventBus _bus;
    private readonly TimeProvider _time;

    public FlowsService(FlowsServiceOptions options)
    {
        _options = options;
        _store = options.Store;
        _registry = options.Registry;
        _bus = options.EventBus.ForSource("flows");
        _time = options.TimeProvider ?? TimeProvider.System;
    }

    /// <summary>The names of the flows with these ids (what other plugins show: who did what, the members of a project); a flow that does not exist is left out.</summary>
    public async Task<IReadOnlyDictionary<string, string>> FlowNamesAsync(IReadOnlyCollection<string> ids, CancellationToken ct = default)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var id in ids.Distinct(StringComparer.Ordinal))
            if (await _store.GetFlowAsync(id, ct) is { } flow && flow.Id == id) names[id] = flow.Name;
        return names;
    }

    /// <summary>
    /// Ends the parked event waits of steps of <paramref name="stepType"/> in the runs of a flow (a plugin took away what the wait stands on): each such run's step fails with
    /// <paramref name="error"/>, so the flow's own error handling applies, and its wait rows are dropped. <paramref name="filter"/> judges a wait by <c>waitingFor.data</c>.
    /// </summary>
    public async Task<int> FailEventWaitsAsync(string flowId, string stepType, FlowStepErrorInfo error, Func<FlowWaitInfo, bool>? filter = null, CancellationToken ct = default)
    {
        // All the waiting runs are collected first, page by page, and only then ended: a run that is ended leaves `waiting`, so ending while paging would skip the page after it (spec 19.2)
        var candidates = new List<FlowRunListRow>();
        for (var page = 1; ; page++)
        {
            var waiting = await _store.ListRunsAsync(new FlowRunQuery
            {
                FlowId = flowId, Status = [FlowRunStatuses.Waiting], WaitingFor = [FlowWaitKinds.Event], WorkerBefore = FlowTime.Iso(UtcNow), Paging = new FlowPageRequest(page, WaitEndingPageSize),
            }, ct);
            candidates.AddRange(waiting.Items);
            if (waiting.Items.Count == 0 || page * WaitEndingPageSize >= waiting.Total) break;
        }
        var ended = 0;
        foreach (var row in candidates)
        {
            if (filter != null && !filter(new FlowWaitInfo(FlowModel.Text(row.WaitData ?? new JsonObject(), "type"), row.WaitData?["match"] as JsonObject))) continue;
            var run = await _store.GetRunAsync(row.Id, ct);
            if (run == null || run.State["tokens"] is not JsonArray { Count: > 0 } tokens || tokens[0] is not JsonObject token) continue;
            var nodeId = FlowModel.Text(token, "nodeId") ?? "";
            var visit = token["visit"] is JsonValue v && v.TryGetValue<int>(out var n) ? n : 1;
            var definition = run.DraftDefinition ?? (await _store.GetVersionAsync(run.FlowId, run.FlowVersion, ct))?.Definition;
            var node = (definition?["nodes"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(x => FlowModel.Text(x, "id") == nodeId);
            if (FlowModel.Text(node ?? new JsonObject(), "type") != stepType) continue;
            if (await SignalAsync(run.Id, nodeId, visit, new FlowSignalResult("out", Error: error), ct))
            {
                await _store.DeleteEventWaitsOfRunAsync(run.Id, nodeId, ct, visit.ToString(System.Globalization.CultureInfo.InvariantCulture));
                ended++;
            }
        }
        return ended;
    }

    /// <summary>Completes when the store is opened and migrated; throws when it cannot be opened.</summary>
    public Task ReadyAsync(CancellationToken ct = default) => _store.ReadyAsync(ct);

    /// <summary>How many waiting runs <see cref="FailEventWaitsAsync"/> reads from the store at a time.</summary>
    public int WaitEndingPageSize { get; set; } = 100;

    /// <summary>The guards of other plugins may refuse to let the caller put this definition of the flow live (403 <c>forbidden</c>).</summary>
    private async Task CheckGuardsAsync(QdPrincipal caller, FlowListRow flow, JsonObject definition, CancellationToken ct)
    {
        if (_options.Guards == null) return;
        var permissions = (definition["permissions"] as JsonArray)?.Select(TextOf).OfType<string>().ToList() ?? [];
        if (await _options.Guards.PublishRefusalAsync(caller, new FlowIdentity(flow.Id, flow.Name), permissions, ct) is { } refusal) throw FlowsException.Refused(refusal.Message);
    }

    /// <summary>Whether a guard hides the data of this flow's runs from the caller (cached for one answer by <paramref name="memo"/>).</summary>
    private async Task<bool> DataHiddenAsync(QdPrincipal caller, string flowId, string flowName, Dictionary<string, bool>? memo, CancellationToken ct)
    {
        if (_options.Guards == null) return false;
        if (memo != null && memo.TryGetValue(flowId, out var known)) return known;
        var hidden = await _options.Guards.HiddenAsync(caller, new FlowIdentity(flowId, flowName), ct);
        if (memo != null) memo[flowId] = hidden;
        return hidden;
    }

    /// <summary>The warnings the guards of other plugins give a definition (a flow that is not a member of the project its trigger names, ...).</summary>
    private async Task<List<FlowIssue>> GuardIssuesAsync(FlowListRow? flow, JsonObject definition, CancellationToken ct) =>
        _options.Guards == null ? [] : await _options.Guards.IssuesAsync(flow == null ? null : new FlowIdentity(flow.Id, flow.Name), definition, ct);

    public void RegisterStep(FlowStepType step, string pluginId) => _registry.Register(step, pluginId);

    public IReadOnlyList<FlowStepCatalogEntry> StepCatalog(QdPrincipal caller)
    {
        Require(caller, FlowsPermissions.Read);
        return _registry.Catalog();
    }

    // ------------------------------------------------------------------ helpers

    private DateTimeOffset UtcNow => _time.GetUtcNow();

    private string Now() => FlowTime.Iso(UtcNow);

    private static void Require(QdPrincipal caller, string permission)
    {
        if (!caller.Can(permission)) throw FlowsException.Forbidden(permission);
    }

    private static string Actor(QdPrincipal caller) => caller.UserName;

    private async Task AuditAsync(string evt, QdPrincipal caller, string target, string details, Dictionary<string, object?>? properties, CancellationToken ct)
    {
        if (_options.Audit == null) return;
        try
        {
            var name = Actor(caller);
            await _options.Audit(new AuditEntry
            {
                Timestamp = UtcNow.ToUnixTimeMilliseconds(), Event = evt, Username = name, UserId = caller.UserId, Actor = name, ActorId = caller.UserId,
                Target = target, Details = details, Properties = properties,
            }, ct);
        }
        catch (Exception ex)
        {
            _options.Logger?.LogWarning("flows: audit failed: {Message}", ex.Message);
        }
    }

    private async Task EmitAsync(string type, FlowListRow flow, CancellationToken ct, int? version = null)
    {
        var data = new Dictionary<string, object?> { ["flowId"] = flow.Id, ["name"] = flow.Name };
        if (version != null) data["version"] = version;
        // The results kept by the `cache` option of its steps go when a new version is published and when the flow is disabled or deleted (contract 35.6)
        if (type is "flow:published" or "flow:disabled" or "flow:deleted")
        {
            try
            {
                if (_options.StepCache?.Invoke() is { } steps) await steps.DeleteByTagAsync(FlowStepCache.Tag(flow.Id), CancellationToken.None);
            }
            catch (Exception ex)
            {
                _options.Logger?.LogWarning("flows: dropping the cached results of flow {Flow} failed: {Message}", flow.Name, ex.Message);
            }
        }
        // As Node's emit(): awaited by every caller and not caught, so a bus that fails fails the change that was already saved
        await _bus.PublishAsync(type, data, QdEventAudience.WithPermission(FlowsPermissions.Read), ct);
    }

    internal static FlowPageRequest Paging(FlowQuery query)
    {
        static int Whole(string? raw, string name, int min, int max, int fallback)
        {
            if (string.IsNullOrEmpty(raw)) return fallback;
            if (!raw.All(char.IsAsciiDigit) || !int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n < min || n > max)
                throw FlowsException.InvalidField(name, $"{name} must be a whole number from {min} to {max}");
            return n;
        }
        return new FlowPageRequest(Whole(query.Page, "page", 1, 1_000_000, 1), Whole(query.Size, "size", 1, 100, 20));
    }

    private async Task<FlowRecord> LoadAsync(string idOrName, CancellationToken ct) =>
        await _store.GetFlowAsync(idOrName, ct) ?? throw FlowsException.NotFound("flow");

    private static bool IsCode(FlowListRow flow) => flow.Origin == FlowOrigins.Code;

    private List<FlowIssue> IssuesOf(JsonObject definition) =>
        FlowValidator.Validate(definition, _registry, new FlowValidationContext(_options.HasPermission, _options.CommandPermissions, _options.Settings?.MaxRunDays, _options.ReservedEventType, _options.EventTrigger, _options.Settings?.CacheNamespaces));

    private FlowListItem Titled(FlowListRow row)
    {
        var title = OriginTitleOf(row.OriginSource);
        return new FlowListItem(row) { OriginTitle = string.IsNullOrEmpty(title) ? null : title };
    }

    /// <summary>Matches a caller against actors (users, groups, a permission): the plugin sets one that knows the users' groups; the default knows only the permission.</summary>
    public Func<QdPrincipal, FlowActors, CancellationToken, Task<bool>> ActorMatcher { get; set; } =
        (caller, actors, _) => Task.FromResult(!string.IsNullOrEmpty(actors.Permission) && caller.Can(actors.Permission));

    /// <summary>Whether the caller may start a flow by hand: <c>flows:run</c>, and when the flow names runners, one of them (or <c>flows:admin</c>).</summary>
    public async Task<bool> CanRunAsync(QdPrincipal caller, FlowActors? runners, CancellationToken ct = default)
    {
        if (!caller.Can(FlowsPermissions.Run)) return false;
        if (runners == null || runners.IsEmpty || caller.Can(FlowsPermissions.Admin)) return true;
        return await ActorMatcher(caller, runners, ct);
    }

    /// <summary>Whether the caller may start the flow by hand; null when there is no such flow. Jobs, custom actions and subflow steps are checked with this when they are saved.</summary>
    public async Task<bool?> MayRunAsync(QdPrincipal caller, string idOrName, CancellationToken ct = default)
    {
        var flow = await _store.GetFlowAsync(idOrName, ct);
        return flow == null ? null : await CanRunAsync(caller, flow.Runners, ct);
    }

    /// <summary>Saving a definition that starts other flows with <c>run_flow</c>: the saver may start each of them (a name written out; a template is only known at run time).</summary>
    private async Task CheckSubflowRunnersAsync(QdPrincipal caller, JsonObject definition, CancellationToken ct)
    {
        foreach (var node in (definition["nodes"] as JsonArray)?.OfType<JsonObject>() ?? [])
        {
            if (TextOf(node["type"]) != "control.subflow") continue;
            if (TextOf((node["config"] as JsonObject)?["flow"]) is not { Length: > 0 } name || name.Contains("{{", StringComparison.Ordinal)) continue;
            if (await MayRunAsync(caller, name, ct) == false) throw FlowsException.RunnerEscalation(name);
        }
    }

    /// <summary>The view of a flow with what the guards of other plugins add (warnings that need the flow's id): what every answer carrying <c>issues</c> returns.</summary>
    private async Task<FlowView> ViewOfAsync(FlowRecord flow, CancellationToken ct)
    {
        var view = View(flow);
        return view with { Issues = MergeIssues(view.Issues, await GuardIssuesAsync(flow, flow.Draft, ct)) };
    }

    private static List<FlowIssue> MergeIssues(IEnumerable<FlowIssue> a, IEnumerable<FlowIssue> b)
    {
        var first = a.ToList();
        var seen = new HashSet<string>(first.Select(i => $"{i.Code}|{i.NodeId}|{i.Field}"), StringComparer.Ordinal);
        first.AddRange(b.Where(i => seen.Add($"{i.Code}|{i.NodeId}|{i.Field}")));
        return first;
    }

    private FlowView View(FlowRecord flow)
    {
        var title = OriginTitleOf(flow.OriginSource);
        return new FlowView(flow.ToListRow())
        {
            OriginTitle = string.IsNullOrEmpty(title) ? null : title, Definition = (JsonObject)flow.Draft.DeepClone(), DraftRevision = flow.DraftRevision, Issues = IssuesOf(flow.Draft),
            InputSchema = ManualInputSchema(flow.Draft),
        };
    }

    /// <summary>The schema a manual trigger asks its input to fit: built from <c>params</c>, or the written <c>inputSchema</c>; null when it asks for nothing.</summary>
    public static JsonObject? ManualInputSchema(JsonObject definition)
    {
        var trigger = (definition["nodes"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(n => TextOf(n["id"]) == FlowModel.TriggerNodeId);
        if (trigger == null || TextOf(trigger["type"]) != "trigger.manual") return null;
        var config = trigger["config"] as JsonObject;
        if (config?["params"] is JsonArray list && ParameterList.Validate(list, "params").Count == 0) return ParameterList.ToSchema(list);
        return config?["inputSchema"] is JsonObject written ? (JsonObject)written.DeepClone() : null;
    }

    /// <summary>A definition from a request: an object that fits the size limits (its problems are reported by validation), canonicalized.</summary>
    private JsonObject DefinitionOf(JsonNode? raw)
    {
        if (raw is not JsonObject o || !(FlowExpression.IsNumber(o["schema"], out var schema) && schema == 1) || o["nodes"] is not JsonArray nodes || o["edges"] is not JsonArray edges)
            throw FlowsException.InvalidField("definition", "definition must be an object { schema: 1, nodes, edges }");
        if (nodes.Count > FlowModel.MaxNodes || edges.Count > FlowModel.MaxEdges || Encoding.UTF8.GetByteCount(o.ToJsonString()) > FlowModel.MaxDefinitionBytes)
            throw FlowsException.InvalidField("definition", $"a flow has at most {FlowModel.MaxNodes} nodes, {FlowModel.MaxEdges} edges and {FlowModel.MaxDefinitionBytes / 1024} KB");
        return FlowModel.Canonicalize(o, _registry);
    }

    private static string CheckName(JsonNode? name)
    {
        // These would be shadowed by the routes of the API (`GET /flows/steps`, `/runs`, ...)
        if (FlowExpression.IsString(name, out var text) && ReservedNames.Contains(text)) throw FlowsException.InvalidField("name", $"{text} is a reserved name");
        if (!FlowExpression.IsString(name, out text) || !FlowModel.FlowNamePattern.IsMatch(text))
            throw FlowsException.InvalidField("name", "name must start with a letter and have 1 to 60 lowercase letters, digits or hyphens");
        return text;
    }

    private static string? CheckText(JsonNode? value, string field, int max)
    {
        if (value == null) return null;
        if (!FlowExpression.IsString(value, out var text) || text.Length > max) throw FlowsException.InvalidField(field, $"{field} must be text of at most {max} characters");
        return text;
    }

    /// <summary>True when the draft is not the published definition (or nothing is published).</summary>
    private async Task<bool> ChangedFromPublishedAsync(FlowListRow flow, JsonObject draft, CancellationToken ct)
    {
        if (flow.PublishedVersion == null) return true;
        var published = await _store.GetVersionAsync(flow.Id, flow.PublishedVersion.Value, ct);
        return published == null || Stable(published.Definition) != Stable(draft);
    }

    // ------------------------------------------------------------------ pure helpers

    private static readonly JsonObject ManualDefinitionTemplate = new()
    {
        ["schema"] = 1,
        ["nodes"] = new JsonArray(new JsonObject { ["id"] = FlowModel.TriggerNodeId, ["type"] = "trigger.manual", ["config"] = new JsonObject() }),
        ["edges"] = new JsonArray(),
    };

    /// <summary>JSON with sorted keys: structural comparison, the key order is not part of a definition.</summary>
    public static string Stable(JsonNode? value)
    {
        var sb = new StringBuilder();
        Append(sb, value);
        return sb.ToString();
    }

    private static void Append(StringBuilder sb, JsonNode? value)
    {
        switch (value)
        {
            case JsonArray array:
                sb.Append('[');
                for (var i = 0; i < array.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    Append(sb, array[i]);
                }
                sb.Append(']');
                break;
            case JsonObject obj:
                sb.Append('{');
                var first = true;
                foreach (var key in obj.Select(p => p.Key).OrderBy(k => k, StringComparer.Ordinal))
                {
                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append(JsonValue.Create(key)!.ToJsonString()).Append(':');
                    Append(sb, obj[key]);
                }
                sb.Append('}');
                break;
            case null:
                sb.Append("null");
                break;
            default:
                // numbers as JavaScript prints them, so 1 and 1.0 are one value
                sb.Append(FlowExpression.IsNumber(value, out var d) ? Qodalis.Server.Abstractions.Helpers.QdJavaScript.NumberToString(d) : value.ToJsonString());
                break;
        }
    }

    private static string? TextOf(JsonNode? node) => FlowExpression.IsString(node, out var s) ? s : null;

    /// <summary>The columns a flow keeps of its trigger.</summary>
    public static FlowTrigger TriggerOf(JsonObject definition)
    {
        var nodes = (definition["nodes"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
        var node = nodes.FirstOrDefault(n => TextOf(n["id"]) == FlowModel.TriggerNodeId) ?? nodes.FirstOrDefault();
        var config = node?["config"] as JsonObject ?? new JsonObject();
        string? Of(string key) => TextOf(config[key]) is { Length: > 0 } s ? s : null;
        return new FlowTrigger(TextOf(node?["type"]) ?? "trigger.manual", Of("event"), Of("filter"), Of("cron"), Of("timeZone"));
    }

    /// <summary>The limits of a definition as the columns keep them (defaults filled in).</summary>
    public static FlowLimitColumns LimitsOf(JsonObject definition)
    {
        var limits = definition["limits"] as JsonObject;
        int Count(string key, int fallback) => FlowExpression.IsNumber(limits?[key], out var d) ? (int)d : fallback;
        return new FlowLimitColumns(Count("maxConcurrentRuns", FlowModel.DefaultMaxConcurrentRuns), TextOf(limits?["overlap"]) ?? FlowModel.DefaultOverlap, Count("maxQueued", FlowModel.DefaultMaxQueued));
    }

    /// <summary>Who may start the flow: the definition's <c>runners</c>, null when it names nobody.</summary>
    public static FlowActors? RunnersOf(JsonObject definition) => FlowActors.FromJson(definition["runners"]) is { IsEmpty: false } actors ? actors : null;

    /// <summary>What the flow belongs to: the definition's <c>scope</c>, null when it has none (or a malformed one, which validation refuses).</summary>
    public static FlowScope? ScopeOf(JsonObject definition) =>
        definition["scope"] is JsonObject o && FlowModel.ScopeProblem(o) == null ? new FlowScope((string)o["plugin"]!, (string)o["id"]!) : null;

    // ------------------------------------------------------------------ flows

    public async Task<FlowPage<FlowListItem>> ListAsync(QdPrincipal caller, FlowQuery? query = null, CancellationToken ct = default)
    {
        Require(caller, FlowsPermissions.Read);
        query ??= new FlowQuery();
        var paging = Paging(query);
        bool? enabled = null;
        if (!string.IsNullOrEmpty(query.Enabled))
        {
            if (query.Enabled is not ("true" or "false")) throw FlowsException.InvalidField("enabled", "enabled must be true or false");
            enabled = query.Enabled == "true";
        }
        FlowScope? scope = null;
        if (!string.IsNullOrEmpty(query.Scope))
        {
            var colon = query.Scope.IndexOf(':');
            if (colon > 0) scope = new FlowScope(query.Scope[..colon], query.Scope[(colon + 1)..]);
            if (scope == null || FlowModel.ScopeProblem(new JsonObject { ["plugin"] = scope.Plugin, ["id"] = scope.Id }) != null) throw FlowsException.InvalidField("scope", "scope must be <plugin>:<id>");
        }
        var page = await _store.ListFlowsAsync(new FlowListQuery { Q = Blank(query.Q), Enabled = enabled, Origin = Blank(query.Origin), Scope = scope, Paging = paging }, ct);
        var items = new List<FlowListItem>();
        foreach (var row in page.Items) items.Add(Titled(row) with { CanRun = await CanRunAsync(caller, row.Runners, ct) });
        return new FlowPage<FlowListItem>(items, page.Total);
    }

    private static string? Blank(string? text) => string.IsNullOrEmpty(text) ? null : text;

    public async Task<FlowView> GetAsync(QdPrincipal caller, string idOrName, CancellationToken ct = default)
    {
        Require(caller, FlowsPermissions.Read);
        var flow = await LoadAsync(idOrName, ct);
        var view = await ViewOfAsync(flow, ct);
        return view with { CanRun = await CanRunAsync(caller, flow.Runners, ct) };
    }

    /// <summary>The names of the secrets one step reads, by its settings.</summary>
    private List<string> SecretsOf(JsonObject node)
    {
        if (node["type"] is not JsonValue t || !t.TryGetValue<string>(out var type) || !_options.Registry.IsAvailable(type)) return [];
        return FlowSecretRules.NamesOf(_options.Registry.Get(type)?.ConfigSchema, node["config"] as JsonObject ?? []);
    }

    /// <summary>The inputs of a step: its type, settings and policy (the name, place and lane of the step are not inputs); keys in order, so equal content is equal text.</summary>
    private static string InputsOf(JsonObject node) => StableText(new JsonObject { ["type"] = node["type"]?.DeepClone(), ["config"] = node["config"]?.DeepClone(), ["policy"] = node["policy"]?.DeepClone() });

    private static string StableText(JsonNode? value) => value switch
    {
        JsonArray array => $"[{string.Join(',', array.Select(StableText))}]",
        JsonObject obj => $"{{{string.Join(',', obj.Where(p => p.Value != null).OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{System.Text.Json.JsonSerializer.Serialize(p.Key)}:{StableText(p.Value)}"))}}}",
        null => "null",
        _ => value.ToJsonString(),
    };

    /// <summary>
    /// A person who saves a definition may only keep a read of a secret they may not use themselves (their own view, rules for people included) where it was: the same step (id and
    /// type) with every input of it unchanged. A read in a new step, a step edited in any way, a moved or copied one is judged like a new read. Judged by the rules whether or not the
    /// secret exists; one message for every refusal.
    /// </summary>
    private void CheckSecretUse(QdPrincipal caller, JsonObject definition, JsonObject? before = null)
    {
        var may = _options.SecretUse;
        if (may == null || ReferenceEquals(caller, SystemCaller)) return;
        var prior = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var n in (before?["nodes"] as JsonArray)?.OfType<JsonObject>() ?? [])
            if (n["id"] is JsonValue idv && idv.TryGetValue<string>(out var oldId)) prior[oldId] = n;
        foreach (var node in (definition["nodes"] as JsonArray)?.OfType<JsonObject>() ?? [])
        {
            var refused = SecretsOf(node).Where(name => !may(caller, name)).ToList();
            if (refused.Count == 0) continue;
            if (node["id"] is JsonValue idv && idv.TryGetValue<string>(out var id) && prior.TryGetValue(id, out var old)
                && old["type"]?.ToJsonString() == node["type"]?.ToJsonString() && InputsOf(old) == InputsOf(node)) continue;
            throw FlowsException.InvalidField("definition", $"{Qodalis.Server.Abstractions.Secrets.QdSecretReferences.Refusal}: {refused[0]}");
        }
    }

    /// <summary>What <see cref="CreateAsync"/> checks before it writes: the permission, the name, texts and definition, and the secrets the caller may use. Writes nothing.</summary>
    public Task<(string Name, string Title, string Description, JsonObject Draft)> CheckCreateAsync(QdPrincipal caller, FlowCreateRequest body, CancellationToken ct = default)
    {
        Require(caller, FlowsPermissions.Edit);
        var name = CheckName(body.Name);
        var title = CheckText(body.Title, "title", 200) ?? name;
        var description = CheckText(body.Description, "description", 2000) ?? "";
        var draft = body.Definition == null ? (JsonObject)ManualDefinitionTemplate.DeepClone() : DefinitionOf(body.Definition);
        CheckSecretUse(caller, draft);
        return Task.FromResult((name, title, description, draft));
    }

    /// <param name="audit">False when the caller writes its own audit entry (an import).</param>
    public async Task<FlowView> CreateAsync(QdPrincipal caller, FlowCreateRequest body, bool audit = true, CancellationToken ct = default)
    {
        var (name, title, description, draft) = await CheckCreateAsync(caller, body, ct);
        var now = Now();
        var flow = new FlowRecord
        {
            Id = Guid.NewGuid().ToString(), Name = name, Title = title, Description = description, Enabled = false, PublishedVersion = null, HasDraftChanges = true,
            Trigger = TriggerOf(draft), Limits = LimitsOf(draft), Runners = RunnersOf(draft), Scope = ScopeOf(draft), Recipe = RecipeOf(body.Recipe, draft), Origin = FlowOrigins.Ui, CreatedAt = now, CreatedBy = Actor(caller), UpdatedAt = now, UpdatedBy = Actor(caller),
            Draft = draft, DraftRevision = 1,
        };
        await InsertAsync(flow, ct);
        if (audit) await AuditAsync("flows.create", caller, $"flow:{flow.Name}", $"Created flow {flow.Name}", new() { ["flowId"] = flow.Id }, ct);
        await EmitAsync("flow:created", flow, ct);
        return await ViewOfAsync(flow, ct);
    }

    /// <summary>The hash a recipe marker holds: of the draft as the plugin made it.</summary>
    private static string DraftHash(JsonObject draft) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(draft.ToJsonString()))).ToLowerInvariant();

    /// <summary>The marker of a flow a plugin makes from a recipe, bound to the draft it made.</summary>
    private static FlowRecipe? RecipeOf(FlowRecipeGiven? given, JsonObject draft) =>
        given == null || string.IsNullOrEmpty(given.Recipe) ? null : new FlowRecipe(given.Recipe, (JsonObject)given.Params.DeepClone(), DraftHash(draft));

    /// <summary>The marker after a save: the one given, else the old one while the draft is still what the recipe made, else none.</summary>
    private static FlowRecipe? RecipeKept(FlowRecord flow, JsonObject draft, FlowRecipeGiven? given) =>
        given != null ? RecipeOf(given, draft) : flow.Recipe != null && flow.Recipe.Hash == DraftHash(draft) ? flow.Recipe : null;

    private async Task InsertAsync(FlowRecord flow, CancellationToken ct)
    {
        try
        {
            await _store.InsertFlowAsync(flow, ct);
        }
        catch (FlowNameTakenException)
        {
            throw FlowsException.NameTaken(flow.Name);
        }
    }

    /// <summary>
    /// What <see cref="SaveDraftAsync"/> checks before it writes (the revision is compared with the stored one here and again, atomically, by the write).
    /// Writes nothing.
    /// </summary>
    public async Task<(FlowRecord Flow, int ExpectedRevision, string? Title, string? Description, JsonObject Draft)> CheckSaveDraftAsync(QdPrincipal caller, string idOrName,
        FlowSaveRequest body, CancellationToken ct = default)
    {
        Require(caller, FlowsPermissions.Edit);
        if (!(FlowExpression.IsNumber(body.ExpectedRevision, out var revisionValue) && revisionValue == Math.Floor(revisionValue) && revisionValue >= 1 && revisionValue <= int.MaxValue))
            throw FlowsException.InvalidField("expectedRevision", "expectedRevision must be the draftRevision you loaded");
        var expected = (int)revisionValue;
        var title = CheckText(body.Title, "title", 200);
        var description = CheckText(body.Description, "description", 2000);
        var definition = body.Definition == null ? null : DefinitionOf(body.Definition);
        var flow = await LoadAsync(idOrName, ct);
        if (IsCode(flow)) throw FlowsException.CodeFlow();
        var draft = definition ?? flow.Draft;
        if (definition != null) CheckSecretUse(caller, definition, flow.Draft);
        return (flow, expected, title, description, draft);
    }

    public async Task<FlowView> SaveDraftAsync(QdPrincipal caller, string idOrName, FlowSaveRequest body, bool audit = true, CancellationToken ct = default)
    {
        var (flow, expected, title, description, draft) = await CheckSaveDraftAsync(caller, idOrName, body, ct);
        var next = flow with
        {
            Title = title ?? flow.Title,
            Description = description ?? flow.Description,
            Draft = draft,
            Recipe = RecipeKept(flow, draft, body.Recipe),
            HasDraftChanges = await ChangedFromPublishedAsync(flow, draft, ct),
            // The trigger columns are those of the published version while there is one
            Trigger = flow.PublishedVersion == null ? TriggerOf(draft) : flow.Trigger,
            Limits = flow.PublishedVersion == null ? LimitsOf(draft) : flow.Limits,
            Runners = flow.PublishedVersion == null ? RunnersOf(draft) : flow.Runners,
            Scope = ScopeOf(draft),
            UpdatedAt = Now(),
            UpdatedBy = Actor(caller),
        };
        if (!await _store.UpdateFlowAsync(next, expected, ct))
        {
            var current = await _store.GetFlowAsync(flow.Id, ct) ?? throw FlowsException.NotFound("flow");
            throw FlowsException.Conflict(current.DraftRevision);
        }
        if (audit) await AuditAsync("flows.update", caller, $"flow:{flow.Name}", $"Updated the draft of flow {flow.Name}", new() { ["flowId"] = flow.Id }, ct);
        await EmitAsync("flow:updated", flow, ct);
        return await ViewOfAsync(next with { DraftRevision = expected + 1 }, ct);
    }

    public async Task RemoveAsync(QdPrincipal caller, string idOrName, bool force = false, CancellationToken ct = default)
    {
        Require(caller, FlowsPermissions.Edit);
        var flow = await LoadAsync(idOrName, ct);
        if (IsCode(flow)) throw FlowsException.CodeFlow();
        var unfinished = await _store.UnfinishedRunCountAsync(flow.Id, ct);
        if (unfinished > 0)
        {
            if (!force) throw FlowsException.HasActiveRuns(unfinished);
            for (var page = 1; ; page++)
            {
                var active = await _store.ListRunsAsync(new FlowRunQuery { FlowId = flow.Id, Status = FlowRunStatuses.Active, Paging = new FlowPageRequest(page, 100) }, ct);
                foreach (var run in active.Items)
                {
                    await _store.RequestCancelAsync(run.Id, ct);
                    // Its open tasks (and their notifications) are closed before the runs and tasks are deleted
                    if (_options.CloseRunTasks != null) await _options.CloseRunTasks(run.Id);
                }
                if (page * 100 >= active.Total) break;
            }
        }
        await _store.DeleteFlowAsync(flow.Id, ct);
        await AuditAsync("flows.delete", caller, $"flow:{flow.Name}", $"Deleted flow {flow.Name}", new() { ["flowId"] = flow.Id, ["force"] = force }, ct);
        await EmitAsync("flow:deleted", flow, ct);
    }

    public async Task<FlowView> DuplicateAsync(QdPrincipal caller, string idOrName, FlowDuplicateRequest body, CancellationToken ct = default)
    {
        Require(caller, FlowsPermissions.Edit);
        var name = CheckName(body.Name);
        var source = await LoadAsync(idOrName, ct);
        // A copy is a new flow: every read in it is judged like a new one
        CheckSecretUse(caller, source.Draft);
        var title = CheckText(body.Title, "title", 200) ?? source.Title;
        var now = Now();
        var flow = source with
        {
            Id = Guid.NewGuid().ToString(), Name = name, Title = title, Enabled = false, PublishedVersion = null, HasDraftChanges = true, Trigger = TriggerOf(source.Draft), Limits = LimitsOf(source.Draft), Runners = RunnersOf(source.Draft), Scope = ScopeOf(source.Draft), Recipe = null,
            Origin = FlowOrigins.Ui, OriginSource = null, OriginDetail = null, ContentHash = null, Missing = false, EnabledBySource = false, LastRun = null,
            CreatedAt = now, CreatedBy = Actor(caller), UpdatedAt = now, UpdatedBy = Actor(caller), Draft = (JsonObject)source.Draft.DeepClone(), DraftRevision = 1,
        };
        await InsertAsync(flow, ct);
        await AuditAsync("flows.create", caller, $"flow:{flow.Name}", $"Duplicated flow {source.Name} as {flow.Name}", new() { ["flowId"] = flow.Id, ["from"] = source.Id }, ct);
        await EmitAsync("flow:created", flow, ct);
        return await ViewOfAsync(flow, ct);
    }

    /// <summary>Checks the draft, or <paramref name="definition"/> when given. Writes nothing.</summary>
    public async Task<FlowValidation> ValidateAsync(QdPrincipal caller, string idOrName, JsonNode? definition = null, CancellationToken ct = default)
    {
        Require(caller, FlowsPermissions.Read);
        var flow = await LoadAsync(idOrName, ct);
        var checkedDefinition = definition == null ? flow.Draft : DefinitionOf(definition);
        var issues = IssuesOf(checkedDefinition);
        return new FlowValidation(FlowValidator.IsValid(issues), [.. issues, .. await GuardIssuesAsync(flow, checkedDefinition, ct)]);
    }

    // ------------------------------------------------------------------ versions and publishing

    /// <returns>The new version.</returns>
    public async Task<int> PublishAsync(QdPrincipal caller, string idOrName, JsonNode? note = null, CancellationToken ct = default) => (await PublishWithIssuesAsync(caller, idOrName, note, ct)).Version;

    /// <summary>
    /// What <see cref="PublishWithIssuesAsync"/> checks before it writes: the permission, a valid draft that differs from the published one, the permissions it
    /// lists, the subflow runners and the guards of other plugins. Writes nothing.
    /// </summary>
    public async Task<(FlowRecord Flow, string? Note, IReadOnlyList<FlowIssue> Issues)> CheckPublishAsync(QdPrincipal caller, string idOrName, JsonNode? note = null, CancellationToken ct = default)
    {
        Require(caller, FlowsPermissions.Publish);
        var text = CheckText(note, "note", 500);
        var flow = await LoadAsync(idOrName, ct);
        if (IsCode(flow)) throw FlowsException.CodeFlow();
        var issues = IssuesOf(flow.Draft);
        if (!FlowValidator.IsValid(issues)) throw FlowsException.InvalidDefinition(issues);
        if (!await ChangedFromPublishedAsync(flow, flow.Draft, ct)) throw FlowsException.NothingToPublish();
        var lacking = (flow.Draft["permissions"] as JsonArray)?.Select(TextOf).OfType<string>().Where(p => !caller.Can(p)).ToList() ?? [];
        if (lacking.Count > 0) throw FlowsException.PermissionEscalation(lacking);
        await CheckSubflowRunnersAsync(caller, flow.Draft, ct);
        await CheckGuardsAsync(caller, flow, flow.Draft, ct);
        return (flow, text, issues);
    }

    /// <summary>The published version of a flow as a definition (null before the first publication).</summary>
    public async Task<JsonObject?> PublishedDefinitionAsync(FlowRecord flow, CancellationToken ct = default) =>
        flow.PublishedVersion == null ? null : (await _store.GetVersionAsync(flow.Id, flow.PublishedVersion.Value, ct))?.Definition;

    /// <summary>Publishes the draft and answers the version with the warnings of the published draft.</summary>
    public async Task<FlowPublished> PublishWithIssuesAsync(QdPrincipal caller, string idOrName, JsonNode? note = null, CancellationToken ct = default)
    {
        var (flow, text, issues) = await CheckPublishAsync(caller, idOrName, note, ct);
        var newest = (await _store.ListVersionsAsync(flow.Id, new FlowPageRequest(1, 1), ct)).Items.FirstOrDefault();
        var version = Math.Max(newest?.Version ?? 0, flow.PublishedVersion ?? 0) + 1;
        var now = Now();
        await _store.InsertVersionAsync(new FlowVersionRecord
        {
            FlowId = flow.Id, Version = version, Definition = (JsonObject)flow.Draft.DeepClone(), Note = text, PublishedAt = now, PublishedBy = Actor(caller),
        }, ct);
        await _store.SetFlowStateAsync(flow.Id,
            new FlowStatePatch { PublishedVersion = new FlowSet<int?>(version), DraftChanged = false, Trigger = TriggerOf(flow.Draft), Limits = LimitsOf(flow.Draft), Runners = new FlowSet<FlowActors?>(RunnersOf(flow.Draft)) },
            new FlowStamp(now, new FlowSet<string?>(Actor(caller))), ct);
        await AuditAsync("flows.publish", caller, $"flow:{flow.Name}", $"Published version {version} of flow {flow.Name}", new() { ["flowId"] = flow.Id, ["version"] = version }, ct);
        // A new version may fix what the trigger refused: the stored error goes (not an edit of the flow)
        await _store.ClearTriggerErrorAsync([flow.Id], ct);
        await EmitAsync("flow:published", flow, ct, version);
        return new FlowPublished(version, MergeIssues(issues, await GuardIssuesAsync(flow, flow.Draft, ct)));
    }

    public async Task<FlowListRow> SetEnabledAsync(QdPrincipal caller, string idOrName, bool enabled, CancellationToken ct = default)
    {
        Require(caller, FlowsPermissions.Publish);
        var flow = await LoadAsync(idOrName, ct);
        if (IsCode(flow) && flow.EnabledBySource) throw FlowsException.CodeFlow();
        if (enabled && flow.PublishedVersion == null) throw FlowsException.NotPublished();
        if (enabled) await CheckGuardsAsync(caller, flow, (await _store.GetVersionAsync(flow.Id, flow.PublishedVersion!.Value, ct))?.Definition ?? flow.Draft, ct);
        var now = Now();
        await _store.SetFlowStateAsync(flow.Id, new FlowStatePatch { Enabled = enabled }, new FlowStamp(now, new FlowSet<string?>(Actor(caller))), ct);
        await AuditAsync(enabled ? "flows.enable" : "flows.disable", caller, $"flow:{flow.Name}", $"{(enabled ? "Enabled" : "Disabled")} flow {flow.Name}", new() { ["flowId"] = flow.Id }, ct);
        await EmitAsync(enabled ? "flow:enabled" : "flow:disabled", flow, ct);
        return flow.ToListRow() with { Enabled = enabled, UpdatedAt = now, UpdatedBy = Actor(caller) };
    }

    /// <summary>What a flow belongs to, or null: the site plugin's steps keep a flow scoped to a site inside that site. A run of a published version is bound by the scope that version declares, not the draft's.</summary>
    public async Task<FlowScope?> ScopeOfAsync(string idOrName, int version = 0, CancellationToken ct = default)
    {
        var flow = await _store.GetFlowAsync(idOrName, ct);
        if (flow == null) return null;
        if (version > 0 && await _store.GetVersionAsync(flow.Id, version, ct) is { } found) return ScopeOf(found.Definition);
        return flow.Scope;
    }

    /// <summary>
    /// Disables every enabled flow of a scope (what a plugin does when the thing the flows belong to is deleted); the flows stay, so they can be moved or read. A flow a
    /// definition source switches by its file (<c>EnabledBySource</c>) is left alone. Done by the plugin on its own account (<paramref name="by"/> names who asked); answers how many were disabled.
    /// </summary>
    public async Task<int> DisableScopeAsync(FlowScope scope, string by, CancellationToken ct = default)
    {
        // The rows are collected first: disabling a flow takes it out of the enabled list, which would move every later page
        var rows = new List<FlowListRow>();
        for (var page = 1; ; page++)
        {
            var batch = await _store.ListFlowsAsync(new FlowListQuery { Scope = scope, Enabled = true, Paging = new FlowPageRequest(page, 200) }, ct);
            rows.AddRange(batch.Items);
            if ((long)page * 200 >= batch.Total) break;
        }
        var disabled = 0;
        foreach (var row in rows)
        {
            if (row.EnabledBySource) continue;
            await _store.SetFlowStateAsync(row.Id, new FlowStatePatch { Enabled = false }, new FlowStamp(Now(), new FlowSet<string?>(by)), ct);
            await AuditAsync("flows.disable", SystemCaller, $"flow:{row.Name}", $"Disabled flow {row.Name}: {scope.Plugin} {scope.Id} was deleted", new() { ["flowId"] = row.Id, ["scope"] = $"{scope.Plugin}:{scope.Id}" }, ct);
            await EmitAsync("flow:disabled", row, ct);
            disabled++;
        }
        return disabled;
    }

    public async Task<FlowPage<FlowVersionListRow>> VersionsAsync(QdPrincipal caller, string idOrName, FlowQuery? query = null, CancellationToken ct = default)
    {
        Require(caller, FlowsPermissions.Read);
        var flow = await LoadAsync(idOrName, ct);
        return await _store.ListVersionsAsync(flow.Id, Paging(query ?? new FlowQuery()), ct);
    }

    public async Task<FlowVersionRecord> VersionAsync(QdPrincipal caller, string idOrName, int version, CancellationToken ct = default)
    {
        Require(caller, FlowsPermissions.Read);
        var flow = await LoadAsync(idOrName, ct);
        return await _store.GetVersionAsync(flow.Id, version, ct) ?? throw FlowsException.NotFound("version");
    }

    public async Task<FlowView> RestoreAsync(QdPrincipal caller, string idOrName, int version, CancellationToken ct = default)
    {
        Require(caller, FlowsPermissions.Edit);
        var flow = await LoadAsync(idOrName, ct);
        if (IsCode(flow)) throw FlowsException.CodeFlow();
        var found = await _store.GetVersionAsync(flow.Id, version, ct) ?? throw FlowsException.NotFound("version");
        var draft = (JsonObject)found.Definition.DeepClone();
        CheckSecretUse(caller, draft, flow.Draft);
        var next = flow with
        {
            Draft = draft,
            Recipe = RecipeKept(flow, draft, null),
            HasDraftChanges = await ChangedFromPublishedAsync(flow, draft, ct),
            Trigger = flow.PublishedVersion == null ? TriggerOf(draft) : flow.Trigger,
            Limits = flow.PublishedVersion == null ? LimitsOf(draft) : flow.Limits,
            Runners = flow.PublishedVersion == null ? RunnersOf(draft) : flow.Runners,
            Scope = ScopeOf(draft),
            UpdatedAt = Now(),
            UpdatedBy = Actor(caller),
        };
        if (!await _store.UpdateFlowAsync(next, flow.DraftRevision, ct))
            throw FlowsException.Conflict((await _store.GetFlowAsync(flow.Id, ct))?.DraftRevision ?? flow.DraftRevision);
        await AuditAsync("flows.restore", caller, $"flow:{flow.Name}", $"Restored version {version} of flow {flow.Name} into the draft", new() { ["flowId"] = flow.Id, ["version"] = version }, ct);
        await EmitAsync("flow:updated", flow, ct);
        return await ViewOfAsync(next with { DraftRevision = flow.DraftRevision + 1 }, ct);
    }

    // ------------------------------------------------------------------ runs

    /// <summary>Queues a run of a flow (a manual one by default; <paramref name="originKind"/> names the trigger kind). Answers the run's id.</summary>
    public async Task<string> StartRunAsync(string idOrName, FlowRunRequest? request = null, QdPrincipal? caller = null, string originKind = "manual", bool checkedAtSave = false, FlowSubflowOrigin? subflow = null, CancellationToken ct = default, bool openRunnersOnly = false)
    {
        caller ??= SystemCaller;
        // A subflow step was checked when its flow was saved (MayRun), not here
        if (subflow != null)
        {
            originKind = "flow";
            checkedAtSave = true;
        }
        request ??= new FlowRunRequest();
        Require(caller, FlowsPermissions.Run);
        var flow = await LoadAsync(idOrName, ct);
        JsonObject definition;
        int flowVersion;
        JsonObject? draftCopy = null;
        if (request.Draft)
        {
            Require(caller, FlowsPermissions.Edit);
            definition = flow.Draft;
            flowVersion = 0;
            draftCopy = (JsonObject)flow.Draft.DeepClone();
            // The draft runs with the permissions it declares: the caller must hold them all, as for publishing
            var lacking = (flow.Draft["permissions"] as JsonArray)?.Select(TextOf).OfType<string>().Where(p => !caller.Can(p)).ToList() ?? [];
            if (lacking.Count > 0) throw FlowsException.PermissionEscalation(lacking);
            await CheckSubflowRunnersAsync(caller, flow.Draft, ct);
        }
        else if (request.Version != null)
        {
            var found = await _store.GetVersionAsync(flow.Id, request.Version.Value, ct) ?? throw FlowsException.NotFound("version");
            definition = found.Definition;
            flowVersion = found.Version;
        }
        else
        {
            if (flow.PublishedVersion == null) throw FlowsException.NotPublished();
            var found = await _store.GetVersionAsync(flow.Id, flow.PublishedVersion.Value, ct) ?? throw FlowsException.NotPublished();
            definition = found.Definition;
            flowVersion = found.Version;
        }

        // Who may start it by hand: the version's runners. Triggers start runs by themselves and are not checked; a job, a custom action or a subflow step
        // (checkedAtSave) was checked when it was saved (MayRunAsync), not here
        // A flow named by a template could not be checked when it was saved: at run time it may only be one that limits nobody
        if (openRunnersOnly && flow.Runners is { IsEmpty: false }) throw FlowsException.TemplatedFlowLimited(flow.Name);
        // The runners are those of the latest published version, whatever version is run
        if (!checkedAtSave && !await CanRunAsync(caller, flow.Runners, ct)) throw FlowsException.NotRunner();
        // A start from another run takes its input and trigger payload; the debug options are checked against the definition that runs
        JsonNode? fromData = null;
        var startInput = request.Input;
        if (request.FromRun != null)
        {
            if (request.FromRun.Length == 0) throw FlowsException.InvalidRequest("fromRun must be a run id");
            Require(caller, FlowsPermissions.Read);
            var from = await _store.GetRunAsync(request.FromRun, ct) ?? throw FlowsException.NotFound("run");
            if (await DataHiddenAsync(caller, from.FlowId, from.FlowName, null, ct)) throw FlowsException.Refused("the data of that run is hidden from you");
            startInput = from.Input;
            fromData = (from.Trigger as JsonObject)?["data"];
        }
        var debugState = DebugOptions(caller, request, definition);
        // Whatever is not the published version as it is (the draft, a named version, a debug run: mocks steer what the steps do) needs the guard of publishing too (spec 19.2)
        if (FlowGuardRules.RunNeedsPublishGuard(request.Draft ? JsonValue.Create("draft") : request.Version != null ? JsonValue.Create(request.Version.Value) : null, flow.PublishedVersion, request.Debug))
            await CheckGuardsAsync(caller, flow, definition, ct);
        var triggerNode = (definition["nodes"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(n => TextOf(n["id"]) == FlowModel.TriggerNodeId);
        var manual = triggerNode != null && TextOf(triggerNode["type"]) == "trigger.manual" ? triggerNode["config"] as JsonObject : null;
        var schema = manual?["inputSchema"] as JsonObject;
        var given = FlowExpression.WholeNumbers(startInput?.DeepClone());
        JsonNode input = given ?? new JsonObject();
        if (manual?["params"] is JsonArray parameters)
        {
            // Parameters: the shared check, defaults applied, no value the list does not name
            try
            {
                input = FlowExpression.WholeNumbers(ParameterList.Check(parameters, given))!;
            }
            catch (ParameterValuesException ex)
            {
                throw FlowsException.InvalidInput(ex.Field.Length > 0 ? ex.Field : null, ex.Message);
            }
        }
        else if (schema != null && FlowConfigCheck.CheckInput(schema, input) is { } problem) throw FlowsException.InvalidInput(problem.Field, problem.Message);

        // The published version's limits are columns of the flow; another version or the draft brings its own
        var limits = request.Version == null && !request.Draft ? flow.Limits : LimitsOf(definition);
        var unfinished = await _store.UnfinishedRunCountAsync(flow.Id, ct);
        if (request.Test)
        {
            // a test run is not counted against the flow's overlap limit, and says so in its payload
            var testInput = input is JsonObject own ? (JsonObject)own.DeepClone() : new JsonObject();
            testInput["test"] = true;
            input = testInput;
        }
        else if (limits.Overlap == "skip" && unfinished >= limits.MaxConcurrentRuns) throw FlowsException.FlowBusy($"the flow already has {unfinished} unfinished run(s) (overlap: skip)");
        if (await _store.QueuedRunCountAsync(flow.Id, ct) >= limits.MaxQueued) throw FlowsException.FlowBusy($"the flow has {limits.MaxQueued} queued runs (maxQueued)");

        var by = new FlowStartedBy(caller.UserId, caller.UserName);
        var run = new FlowRunRecord
        {
            Id = Guid.NewGuid().ToString(), FlowId = flow.Id, FlowName = flow.Name, FlowVersion = flowVersion, Status = FlowRunStatuses.Queued, CorrelationId = subflow?.CorrelationId ?? Guid.NewGuid().ToString(),
            Hops = subflow?.Hops ?? 0, CancelRequested = false, StartedBy = by, CreatedAt = Now(),
            Trigger = TriggerOf(originKind, input, by, subflow, fromData),
            Input = input.DeepClone(),
            Debug = debugState != null,
            State = new JsonObject
            {
                ["tokens"] = new JsonArray(new JsonObject { ["id"] = Guid.NewGuid().ToString(), ["nodeId"] = FlowModel.TriggerNodeId, ["visit"] = 1, ["attempt"] = 1 }),
                ["vars"] = definition["variables"]?.DeepClone() ?? new JsonObject(),
                ["steps"] = new JsonObject(), ["visits"] = new JsonObject(), ["stepCount"] = 0,
                ["debug"] = debugState?.ToJson(),
            },
            DraftDefinition = draftCopy,
            // A subflow is started once: the key is the parent's run, step and visit, so starting again (a step that ran twice) answers the child it started
            DedupKey = subflow == null ? null : $"{subflow.RunId}:{subflow.NodeId}:{subflow.Visit}",
        };
        if (!await _store.InsertRunAsync(run, ct))
        {
            if (run.DedupKey != null && await _store.GetRunByDedupKeyAsync(run.DedupKey, ct) is { } existing) return existing.Id;
            throw FlowsException.FlowBusy("the run could not be queued");
        }
        await AuditAsync("flows.run", caller, $"flow:{flow.Name}", $"Started a run of flow {flow.Name}{(flowVersion == 0 ? " (draft)" : $" (version {flowVersion})")}",
            new() { ["flowId"] = flow.Id, ["runId"] = run.Id, ["version"] = flowVersion }, ct);
        _options.OnRunQueued?.Invoke();
        return run.Id;
    }

    private static JsonObject TriggerOf(string kind, JsonNode input, FlowStartedBy by, FlowSubflowOrigin? subflow, JsonNode? data = null)
    {
        var trigger = new JsonObject { ["kind"] = kind, ["input"] = input.DeepClone(), ["data"] = (data ?? input).DeepClone(), ["by"] = new JsonObject { ["userId"] = by.UserId, ["userName"] = by.UserName } };
        if (subflow != null)
        {
            trigger["parent"] = new JsonObject { ["runId"] = subflow.RunId, ["nodeId"] = subflow.NodeId, ["visit"] = subflow.Visit };
            trigger["wait"] = subflow.Wait;
        }
        return trigger;
    }

    /// <summary>Checks the debug options of a start (23.3) and builds the state of a debug run; null for an ordinary run.</summary>
    private FlowDebugState? DebugOptions(QdPrincipal caller, FlowRunRequest request, JsonObject definition)
    {
        var wants = request.Pause != null || request.Breakpoints != null || request.Mocks != null;
        if (!request.Debug)
        {
            if (wants) throw FlowsException.InvalidRequest("pause, breakpoints and mocks need debug: true");
            return null;
        }
        Require(caller, FlowsPermissions.Edit);
        string? pause = null;
        if (request.Pause != null)
        {
            if (!(FlowExpression.IsString(request.Pause, out var text) && text is "first" or "each")) throw FlowsException.InvalidRequest("pause must be 'first' or 'each'");
            pause = text;
        }
        return new FlowDebugState { Pause = pause, Breakpoints = CheckBreakpoints(request.Breakpoints, definition), Mocks = CheckMocks(request.Mocks, definition) };
    }

    private static List<string> CheckBreakpoints(JsonNode? value, JsonObject definition)
    {
        if (value == null) return [];
        if (value is not JsonArray list || list.Any(b => !FlowExpression.IsString(b, out _))) throw FlowsException.InvalidRequest("breakpoints must be a list of step ids");
        var ids = list.Select(b => FlowExpression.ToText(b)).Distinct().ToList();
        var known = (definition["nodes"] as JsonArray)?.OfType<JsonObject>().Select(n => TextOf(n["id"])).ToHashSet() ?? [];
        var unknown = ids.Where(id => !known.Contains(id)).ToList();
        if (unknown.Count > 0) throw FlowsException.InvalidRequest($"no step {string.Join(", ", unknown)} in the flow");
        return ids;
    }

    private JsonObject CheckMocks(JsonNode? value, JsonObject definition)
    {
        var output = new JsonObject();
        if (value == null) return output;
        if (value is not JsonObject mocks) throw FlowsException.InvalidRequest("mocks must be an object of step id to { port, output }");
        foreach (var (id, mock) in mocks)
        {
            var node = (definition["nodes"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(n => TextOf(n["id"]) == id) ?? throw FlowsException.InvalidRequest($"no step {id} in the flow");
            var type = TextOf(node["type"]) ?? "";
            if (type.StartsWith("trigger.", StringComparison.Ordinal) || type is "control.end" or "control.fail") throw FlowsException.InvalidRequest($"{id} ({type}) cannot be mocked");
            var m = mock as JsonObject;
            var port = FlowExpression.IsString(m?["port"], out var p) ? p : "out";
            var ports = _registry.NodePorts(type, node["config"] as JsonObject);
            if (!ports.Contains(port)) throw FlowsException.InvalidRequest($"{id} has no port {port} (it has {string.Join(", ", ports)})");
            var entry = new JsonObject { ["port"] = port };
            if (m != null && m.ContainsKey("output")) entry["output"] = m["output"]?.DeepClone();
            output[id] = entry;
        }
        return output;
    }

    /// <summary>The debugger's answer to a paused run (23.3): <c>step</c>, <c>continue</c> or <c>stop</c>, with the breakpoints and mocks that replace the run's.</summary>
    public async Task<JsonObject> DebugActionAsync(QdPrincipal caller, string id, JsonObject? body, CancellationToken ct = default)
    {
        Require(caller, FlowsPermissions.Run);
        Require(caller, FlowsPermissions.Edit);
        var run = await LoadRunAsync(id, ct);
        if (!run.Debug) throw FlowsException.NotDebug();
        var token = (run.State["tokens"] as JsonArray)?.FirstOrDefault() as JsonObject;
        var paused = token != null && FlowExpression.IsBool(token["pause"], out var pausedFlag) && pausedFlag;
        if (run.Status != FlowRunStatuses.Waiting || !paused) throw FlowsException.NotPaused();
        var action = FlowModel.Text(body, "action");
        if (action is not ("step" or "continue" or "stop")) throw FlowsException.InvalidRequest("action must be 'step', 'continue' or 'stop'");
        var definition = run.DraftDefinition ?? (await _store.GetVersionAsync(run.FlowId, run.FlowVersion, ct))?.Definition ?? new JsonObject { ["schema"] = 1, ["nodes"] = new JsonArray(), ["edges"] = new JsonArray() };
        var output = new JsonObject { ["action"] = action };
        if (body?["breakpoints"] != null) output["breakpoints"] = new JsonArray([.. CheckBreakpoints(body["breakpoints"], definition).Select(b => (JsonNode?)JsonValue.Create(b))]);
        if (body?["mocks"] != null)
        {
            // Mocks steer what the steps of the run do: the run's definition goes through the guard of publishing for the person who sends them (spec 19.2)
            await CheckGuardsAsync(caller, await LoadAsync(run.FlowId, ct), definition, ct);
            output["mocks"] = CheckMocks(body["mocks"], definition);
        }
        var nodeId = FlowModel.Text(token, "nodeId") ?? "";
        var visit = FlowExpression.IsNumber(token!["visit"], out var v) ? (int)v : 1;
        var outcome = await _store.SignalRunAsync(id, nodeId, visit, new FlowSignalResult("out", output), Now(), ct);
        if (outcome == FlowSignalOutcome.NotWaiting) throw FlowsException.NotPaused();
        await AuditAsync("flows.run.debug", caller, $"flow:{run.FlowName}", $"Debugger {action} on run {id} of flow {run.FlowName}", new() { ["flowId"] = run.FlowId, ["runId"] = id, ["action"] = action }, ct);
        _options.OnRunQueued?.Invoke();
        return new JsonObject { ["runId"] = id, ["action"] = action };
    }

    public async Task<FlowPage<FlowRunItem>> RunsAsync(QdPrincipal caller, FlowQuery? query = null, CancellationToken ct = default)
    {
        Require(caller, FlowsPermissions.Read);
        query ??= new FlowQuery();
        var paging = Paging(query);
        string? flowId = null;
        // A value that names no flow is used as a flow id: the runs of a deleted flow, or an empty page
        if (!string.IsNullOrEmpty(query.Flow)) flowId = (await _store.GetFlowAsync(query.Flow, ct))?.Id ?? query.Flow;
        IReadOnlyList<string>? status = null;
        if (!string.IsNullOrEmpty(query.Status))
        {
            var statuses = query.Status.Split(',');
            var known = FlowRunStatuses.Active.Concat(FlowRunStatuses.Finished).ToList();
            if (statuses.Any(s => !known.Contains(s))) throw FlowsException.InvalidField("status", $"status must be one of {string.Join(", ", known)}");
            status = statuses;
        }
        string? Time(string field, string? raw)
        {
            if (string.IsNullOrEmpty(raw)) return null;
            return FlowTime.Normalize(raw) ?? throw FlowsException.InvalidField(field, $"{field} must be an ISO date and time");
        }
        var kinds = string.IsNullOrEmpty(query.WaitingFor) ? null : query.WaitingFor.Split(',');
        if (kinds != null && kinds.Any(k => !FlowWaitKinds.All.Contains(k))) throw FlowsException.InvalidField("waitingFor", $"waitingFor must be some of {string.Join(", ", FlowWaitKinds.All)}");
        string? waitingBefore = null;
        if (!string.IsNullOrEmpty(query.WaitingOver))
        {
            var ms = FlowModel.ParseDuration(query.WaitingOver) ?? throw FlowsException.InvalidField("waitingOver", "waitingOver must be a duration such as 30m, 1h or 2d");
            waitingBefore = FlowTime.Iso(UtcNow.AddMilliseconds(-ms));
        }
        bool? debug = query.Debug switch { "true" => true, "false" => false, _ => null };
        if (!string.IsNullOrEmpty(query.Sort) && query.Sort != "waiting") throw FlowsException.InvalidField("sort", "sort must be waiting");
        // queue and worker are read from the queued runs inside the query, so the total is right for paging
        var result = await _store.ListRunsAsync(new FlowRunQuery
        {
            FlowId = flowId, Status = status, From = Time("from", query.From), To = Time("to", query.To), WaitingFor = kinds, WorkerBefore = FlowTime.Iso(UtcNow - FlowWaiting.WorkerWait),
            WaitingBefore = waitingBefore, Debug = debug, Sort = query.Sort == "waiting" ? "waiting" : null, Paging = paging,
        }, ct);
        var queuedFlows = result.Items.Where(r => r.Status == FlowRunStatuses.Queued).Select(r => r.FlowId).Distinct().ToList();
        var active = queuedFlows.Count > 0 ? await _store.ActiveRunCountsAsync(queuedFlows, ct) : new Dictionary<string, int>();
        var limits = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var id in queuedFlows) limits[id] = (await _store.GetFlowAsync(id, ct))?.Limits.MaxConcurrentRuns ?? int.MaxValue;
        var items = new List<FlowRunItem>();
        var memo = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var r in result.Items)
        {
            var item = new FlowRunItem(r) { WaitingFor = await FlowWaiting.ForAsync(r, UtcNow, active.GetValueOrDefault(r.FlowId), limits.GetValueOrDefault(r.FlowId, int.MaxValue), ct: ct) };
            items.Add(await DataHiddenAsync(caller, r.FlowId, r.FlowName, memo, ct) ? FlowGuardSet.HideRow(item) : item);
        }
        return new FlowPage<FlowRunItem>(items, result.Total);
    }

    /// <summary><c>GET /flows/stats</c> (contract 25.1), computed from the stored runs when asked. <paramref name="range"/> are the values of the <c>range</c> parameter: none, an empty one or <c>24h</c> is the default, a repeated one is refused.</summary>
    public async Task<FlowStatsAnswer> StatsAsync(QdPrincipal caller, IReadOnlyList<string>? range = null, CancellationToken ct = default)
    {
        Require(caller, FlowsPermissions.Read);
        var raw = range is null or { Count: 0 } ? FlowStatsRanges.Default : range.Count == 1 ? (range[0].Length == 0 ? FlowStatsRanges.Default : range[0]) : null;
        if (raw == null || !FlowStatsRanges.All.ContainsKey(raw)) throw FlowsException.InvalidField("range", $"range must be one of {string.Join(", ", FlowStatsRanges.All.Keys)}");
        if (_options.Cache?.Invoke() is not { } cache) return await HideStatsAsync(caller, await FlowStats.ComputeAsync(_store, raw, UtcNow, ct), ct);
        // The answer does not depend on the caller (only flows:read, checked above): one computation per range for 10 seconds, whichever copy and viewer asks; its `to` and
        // buckets are those of the computation that is kept. Nothing invalidates it: the time is the bound (contract 35.5).
        return await HideStatsAsync(caller, await cache.GetOrCreateAsync($"stats:{raw}", () => FlowStats.ComputeAsync(_store, raw, UtcNow, CancellationToken.None),
            new Qodalis.Server.Abstractions.Cache.QdCacheOptions { Ttl = StatsCacheSeconds, Tags = ["stats"] }, ct), ct);
    }

    /// <summary>The text of the last error of a flow may hold what its run read: left out for a caller a guard keeps from that data.</summary>
    private async Task<FlowStatsAnswer> HideStatsAsync(QdPrincipal caller, FlowStatsAnswer stats, CancellationToken ct)
    {
        if (_options.Guards == null) return stats;
        var memo = new Dictionary<string, bool>(StringComparer.Ordinal);
        var failing = new List<FlowStatsFailing>();
        foreach (var f in stats.Failing) failing.Add(await DataHiddenAsync(caller, f.FlowId, f.FlowName, memo, ct) ? f with { LastError = null } : f);
        return stats with { Failing = failing };
    }

    /// <summary>Seconds <c>GET /flows/stats</c> is kept in the cache (contract 35.5).</summary>
    public const int StatsCacheSeconds = 10;

    private async Task<FlowRunRecord> LoadRunAsync(string id, CancellationToken ct) =>
        await _store.GetRunAsync(id, ct) ?? throw FlowsException.NotFound("run");

    public async Task<FlowRunView> RunAsync(QdPrincipal caller, string id, CancellationToken ct = default)
    {
        Require(caller, FlowsPermissions.Read);
        var run = await LoadRunAsync(id, ct);
        var definition = run.DraftDefinition ?? (await _store.GetVersionAsync(run.FlowId, run.FlowVersion, ct))?.Definition;
        int? active = null, limit = null;
        if (run.Status == FlowRunStatuses.Queued)
        {
            active = (await _store.ActiveRunCountsAsync([run.FlowId], ct)).GetValueOrDefault(run.FlowId);
            limit = (await _store.GetFlowAsync(run.FlowId, ct))?.Limits.MaxConcurrentRuns;
        }
        var view = new FlowRunView(run.ToListRow())
        {
            WaitingFor = await FlowWaiting.ForAsync(run, UtcNow, active, limit, _store, true, ct),
            Trigger = run.Trigger?.DeepClone(), Input = run.Input?.DeepClone(), State = (JsonObject)run.State.DeepClone(), Output = run.Output?.DeepClone(), DedupKey = run.DedupKey,
            Definition = (JsonObject?)definition?.DeepClone(),
        };
        return await DataHiddenAsync(caller, run.FlowId, run.FlowName, null, ct) ? FlowGuardSet.HideRun(view) : view;
    }

    /// <summary>Why a run failed or where it is stuck (23.4): its status, what it waits for, the failing step with its error and input, and the trace of every step of a debug run.</summary>
    public async Task<JsonObject> ExplainRunAsync(QdPrincipal caller, string id, CancellationToken ct = default)
    {
        var run = await RunAsync(caller, id, ct);
        var rows = new List<FlowRunStepRecord>();
        for (var page = 1; page <= 10; page++)
        {
            var chunk = await StepsAsync(caller, id, new FlowQuery { Page = page.ToString(), Size = "100" }, ct);
            rows.AddRange(chunk.Items);
            if (page * 100 >= chunk.Total) break;
        }
        var failing = rows.LastOrDefault(r => r.Status is "failed" or "timed_out")
            ?? (TextOf(run.Error?["nodeId"]) is { Length: > 0 } errorNode ? rows.LastOrDefault(r => r.NodeId == errorNode) : null);
        var explained = new JsonObject { ["runId"] = run.Id, ["flow"] = run.FlowName, ["version"] = run.FlowVersion, ["status"] = run.Status, ["debug"] = run.Debug };
        if (run.WaitingFor != null) explained["waitingFor"] = JsonSerializer.SerializeToNode(run.WaitingFor, FlowsJsonAttribute.Options);
        if (run.Error != null) explained["error"] = run.Error.DeepClone();
        if (run.DataHidden == true) explained["dataHidden"] = true;
        if (failing != null)
            explained["failingStep"] = run.DataHidden == true
                ? new JsonObject
                {
                    ["nodeId"] = failing.NodeId, ["type"] = failing.Type, ["status"] = failing.Status, ["attempt"] = failing.Attempt,
                    ["error"] = failing.Error == null ? null : new JsonObject { ["code"] = FlowModel.Text(failing.Error, "code"), ["message"] = FlowGuardSet.Hidden },
                }
                : new JsonObject
                {
                    ["nodeId"] = failing.NodeId, ["type"] = failing.Type, ["status"] = failing.Status, ["attempt"] = failing.Attempt,
                    ["error"] = failing.Error?.DeepClone(), ["input"] = failing.Input?.DeepClone(), ["output"] = failing.Output?.DeepClone(),
                };
        explained["steps"] = new JsonArray([.. rows.Select(r =>
        {
            var item = new JsonObject { ["nodeId"] = r.NodeId, ["visit"] = r.Visit, ["status"] = r.Status, ["port"] = r.Port };
            if (r.Trace != null && run.DataHidden != true) item["trace"] = r.Trace.DeepClone();
            return (JsonNode?)item;
        })]);
        return explained;
    }

    public async Task<FlowPage<FlowRunStepRecord>> StepsAsync(QdPrincipal caller, string id, FlowQuery? query = null, CancellationToken ct = default)
    {
        Require(caller, FlowsPermissions.Read);
        var run = await LoadRunAsync(id, ct);
        var page = await _store.ListStepsAsync(id, Paging(query ?? new FlowQuery()), ct);
        if (!await DataHiddenAsync(caller, run.FlowId, run.FlowName, null, ct)) return page;
        return new FlowPage<FlowRunStepRecord>([.. page.Items.Select(FlowGuardSet.HideStep)], page.Total) { DataHidden = true };
    }

    public async Task CancelAsync(QdPrincipal caller, string id, CancellationToken ct = default)
    {
        Require(caller, FlowsPermissions.Run);
        var run = await LoadRunAsync(id, ct);
        if (!await _store.RequestCancelAsync(id, ct)) throw FlowsException.NotCancellable();
        await AuditAsync("flows.run.cancel", caller, $"flow:{run.FlowName}", $"Cancelled run {id} of flow {run.FlowName}", new() { ["flowId"] = run.FlowId, ["runId"] = id }, ct);
        _options.OnRunQueued?.Invoke();
    }

    /// <summary>
    /// The signal primitive: delivers <paramref name="result"/> to a run that waits for a signal at <paramref name="nodeId"/> and <paramref name="visit"/> (a step that answered
    /// <see cref="FlowStepResult.WaitForSignal"/>): the run is due at once and the node completes by the result's port (or fails with its error). For plugins and the tasks of
    /// people, not an API route. True when it was delivered or kept for the step to take as it parks; false when the run is finished, gone, past that step or already signalled.
    /// </summary>
    public async Task<bool> SignalAsync(string runId, string nodeId, int visit, FlowSignalResult result, CancellationToken ct = default)
    {
        var outcome = await _store.SignalRunAsync(runId, nodeId, visit, result, Now(), ct);
        if (outcome == FlowSignalOutcome.Delivered) _options.OnRunQueued?.Invoke();
        // Recorded: the step has not parked yet; the store gives the signal to it as it parks
        return outcome != FlowSignalOutcome.NotWaiting;
    }

    public async Task RetryAsync(QdPrincipal caller, string id, CancellationToken ct = default)
    {
        Require(caller, FlowsPermissions.Run);
        var run = await LoadRunAsync(id, ct);
        if (run.Status is not (FlowRunStatuses.Failed or FlowRunStatuses.TimedOut)) throw FlowsException.NotRetryable();
        // A retry is a start: the runners of the flow decide, as for a manual one
        if (await _store.GetFlowAsync(run.FlowId, ct) is { } owner && !await CanRunAsync(caller, owner.Runners, ct)) throw FlowsException.NotRunner();
        var tokens = run.State["tokens"] as JsonArray;
        var failedStep = (await _store.ListStepsByStatusAsync(id, [FlowRunStepStatuses.Failed], ct)).LastOrDefault();
        var nodeId = TextOf(run.Error?["nodeId"]) ?? TextOf((tokens?.FirstOrDefault() as JsonObject)?["nodeId"]) ?? failedStep?.NodeId;
        if (string.IsNullOrEmpty(nodeId)) throw FlowsException.NotRetryable();
        var state = (JsonObject)run.State.DeepClone();
        var steps = state["steps"] as JsonObject ?? new JsonObject();
        steps.Remove(nodeId);
        state["steps"] = steps;
        var visit = FlowExpression.IsNumber((run.State["visits"] as JsonObject)?[nodeId], out var visits) ? (int)visits : 0;
        state["tokens"] = new JsonArray(new JsonObject { ["id"] = Guid.NewGuid().ToString(), ["nodeId"] = nodeId, ["visit"] = visit + 1, ["attempt"] = 1 });
        if (await _store.RetryRunAsync(id, state, ct) == null) throw FlowsException.NotRetryable();
        await AuditAsync("flows.run.retry", caller, $"flow:{run.FlowName}", $"Retried run {id} of flow {run.FlowName} from {nodeId}", new() { ["flowId"] = run.FlowId, ["runId"] = id, ["nodeId"] = nodeId }, ct);
        _options.OnRunQueued?.Invoke();
    }

    /// <summary>Deletes finished runs older than <paramref name="olderThan"/> (<c>flows runs prune</c>); returns how many.</summary>
    public async Task<int> PruneRunsAsync(QdPrincipal caller, TimeSpan olderThan, CancellationToken ct = default)
    {
        Require(caller, FlowsPermissions.Admin);
        if (olderThan < TimeSpan.FromMinutes(1)) throw FlowsException.InvalidField("older", "older must be a duration of at least 1m");
        var before = FlowTime.Iso(UtcNow - olderThan);
        var removed = await _store.PruneRunsAsync(before, FlowStoreLimits.PruneBatchSize, ct);
        await AuditAsync("flows.runs.prune", caller, "flows", $"Pruned {removed} finished run(s) older than {before}", new() { ["removed"] = removed, ["before"] = before }, ct);
        return removed;
    }

    /// <summary>
    /// Waits until a run is finished (completed, failed, cancelled or timed_out), polling the store; answers the run as <see cref="RunAsync"/> shows it.
    /// Gives up with the run as it is after the timeout (default the setting <c>MaxRunSeconds</c>) or when <paramref name="ct"/> is cancelled.
    /// </summary>
    public async Task<FlowRunView> WaitForRunAsync(QdPrincipal caller, string id, FlowWaitOptions? options = null, CancellationToken ct = default)
    {
        var timeout = options?.Timeout ?? TimeSpan.FromSeconds(_options.Settings?.MaxRunSeconds ?? 86_400);
        var poll = options?.Poll ?? TimeSpan.FromMilliseconds(200);
        var limit = UtcNow + timeout;
        while (true)
        {
            var run = await RunAsync(caller, id, ct);
            if (FlowRunStatuses.Finished.Contains(run.Status) || ct.IsCancellationRequested || UtcNow >= limit) return run;
            try
            {
                await Task.Delay(poll, _time, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return run;
            }
        }
    }

    // ------------------------------------------------------------------ YAML

    private FlowYamlResult ReadYaml(JsonNode? yaml, FlowYamlDefaults? defaults)
    {
        if (!FlowExpression.IsString(yaml, out var text)) throw FlowsException.InvalidField("yaml", "yaml must be text");
        return FlowYamlReader.Read(text, _registry, new FlowValidationContext(_options.HasPermission, _options.CommandPermissions, null, _options.ReservedEventType, _options.EventTrigger, _options.Settings?.CacheNamespaces), defaults);
    }

    /// <summary>The JSON Schema of a flow as YAML for the step types available now, with the registry signature it was built for (<c>GET /schema</c>).</summary>
    public (JsonObject Schema, string Signature) YamlSchema(QdPrincipal caller)
    {
        Require(caller, FlowsPermissions.Read);
        return FlowYamlSchema.Get(_registry);
    }

    /// <summary>The reader's result for a text: the flows it gives and the problems with line and column. Writes nothing.</summary>
    /// <param name="defaults">An object <c>{ name?, title? }</c>: what a missing <c>name</c> and <c>title</c> keep (anything else is ignored).</param>
    public async Task<FlowYamlResult> YamlCheckAsync(QdPrincipal caller, JsonNode? yaml, JsonNode? defaults = null, CancellationToken ct = default)
    {
        Require(caller, FlowsPermissions.Read);
        FlowYamlDefaults? read = null;
        if (defaults is JsonObject d)
            read = new FlowYamlDefaults(FlowExpression.IsString(d["name"], out var name) ? name : null, FlowExpression.IsString(d["title"], out var title) ? title : null);
        var result = ReadYaml(yaml, read);
        // The guards get the stored flow of that name when there is one (so the membership is judged), else only the grant can be
        var flows = new List<Yaml.FlowYamlDocument>();
        foreach (var f in result.Flows)
            flows.Add(f with { Issues = MergeIssues(f.Issues, await GuardIssuesAsync(await _store.GetFlowAsync(f.Name, ct), f.Definition, ct)) });
        return result with { Flows = flows };
    }

    /// <summary>YAML text of the given flows (<c>Ids</c>: stored flows, by id or name) or of one definition given in the request.</summary>
    public async Task<FlowYamlText> ToYamlAsync(QdPrincipal caller, FlowYamlExportRequest body, CancellationToken ct = default)
    {
        Require(caller, FlowsPermissions.Read);
        if (body.Ids != null)
        {
            if (body.Ids is not JsonArray ids || ids.Count == 0 || ids.Any(i => !FlowExpression.IsString(i, out _)))
                throw FlowsException.InvalidField("ids", "ids must be a list of flow ids or names");
            var stored = new List<FlowYamlInput>();
            foreach (var id in ids)
            {
                var flow = await LoadAsync(id!.GetValue<string>(), ct);
                stored.Add(new FlowYamlInput(flow.Name, flow.Title, flow.Description, flow.Enabled, flow.Draft));
            }
            return new FlowYamlText(FlowYamlWriter.Write(stored, _registry));
        }
        var definition = DefinitionOf(body.Definition);
        var name = FlowExpression.IsString(body.Name, out var n) && n.Length > 0 ? n : "flow";
        var title = FlowExpression.IsString(body.Title, out var t) && t.Length > 0 ? t : name;
        var description = FlowExpression.IsString(body.Description, out var d) ? d : null;
        var enabled = body.Enabled is JsonValue v && v.TryGetValue<bool>(out var b) ? b : (bool?)null;
        return new FlowYamlText(FlowYamlWriter.Write([new FlowYamlInput(name, title, description, enabled, definition)], _registry));
    }

    /// <summary>
    /// Imports every flow of a text, or none: the text is read (any problem is 400 <c>invalid_yaml</c> with <c>errors</c>), the names are checked against the
    /// store, then the flows are written as drafts (disabled; <c>enabled: true</c> publishes and enables them, with the publisher's permission check).
    /// <c>overwrite</c> replaces the draft of an existing flow of the Console; a flow of a file or of code is never overwritten.
    /// </summary>
    public async Task<FlowImportResult> ImportYamlAsync(QdPrincipal caller, JsonNode? yaml, JsonNode? overwriteValue = null, CancellationToken ct = default)
    {
        Require(caller, FlowsPermissions.Edit);
        var overwrite = overwriteValue is JsonValue ov && ov.TryGetValue<bool>(out var flag) && flag;
        if (overwriteValue != null && !(overwriteValue is JsonValue { } bv && bv.TryGetValue<bool>(out _)))
            throw FlowsException.InvalidField("overwrite", "overwrite must be true or false");
        var read = ReadYaml(yaml, null);
        if (read.Errors.Count > 0) throw FlowsException.InvalidYaml([.. read.Errors.Select(e => (JsonNode?)JsonSerializer.SerializeToNode(e, FlowsJsonAttribute.Options))]);
        if (read.Flows.Count == 0) throw FlowsException.InvalidField("yaml", "the text holds no flow");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var existing = new Dictionary<string, FlowRecord>(StringComparer.Ordinal);
        foreach (var flow in read.Flows)
        {
            if (!seen.Add(flow.Name)) throw FlowsException.NameTaken(flow.Name);
            var found = await _store.GetFlowAsync(flow.Name, ct);
            if (found == null) continue;
            if (IsCode(found)) throw FlowsException.CodeFlow();
            if (!overwrite) throw FlowsException.NameTaken(flow.Name);
            existing[flow.Name] = found;
        }
        var publishing = read.Flows.Where(f => f.Enabled == true).ToList();
        if (publishing.Count > 0)
        {
            Require(caller, FlowsPermissions.Publish);
            foreach (var flow in publishing)
            {
                var lacking = (flow.Definition["permissions"] as JsonArray)?.Select(TextOf).OfType<string>().Where(p => !caller.Can(p)).ToList() ?? [];
                if (lacking.Count > 0) throw FlowsException.PermissionEscalation(lacking);
                await CheckSubflowRunnersAsync(caller, flow.Definition, ct);
            }
        }
        var result = new List<FlowImported>();
        foreach (var flow in read.Flows)
        {
            existing.TryGetValue(flow.Name, out var before);
            FlowView view;
            if (before != null)
                view = await SaveDraftAsync(caller, before.Id, new FlowSaveRequest
                {
                    Title = JsonValue.Create(flow.Title), Description = JsonValue.Create(flow.Description ?? ""), Definition = flow.Definition.DeepClone(), ExpectedRevision = JsonValue.Create(before.DraftRevision),
                }, audit: false, ct);
            else
                view = await CreateAsync(caller, new FlowCreateRequest
                {
                    Name = JsonValue.Create(flow.Name), Title = JsonValue.Create(flow.Title), Description = flow.Description == null ? null : JsonValue.Create(flow.Description), Definition = flow.Definition.DeepClone(),
                }, audit: false, ct);
            if (flow.Enabled == true)
            {
                try
                {
                    await PublishAsync(caller, view.Id, JsonValue.Create("Imported from YAML"), ct);
                }
                catch (FlowsException ex) when (ex.Code == "nothing_to_publish")
                {
                    // an overwrite that changed nothing has nothing new to publish
                }
                await SetEnabledAsync(caller, view.Id, true, ct);
            }
            await AuditAsync("flows.import", caller, $"flow:{flow.Name}", $"{(before != null ? "Replaced the draft of" : "Imported")} flow {flow.Name} from YAML",
                new() { ["flowId"] = view.Id, ["overwrite"] = before != null }, ct);
            result.Add(new FlowImported(view.Id, flow.Name, before == null, view.Issues));
        }
        return new FlowImportResult(result);
    }

    // ------------------------------------------------------------------ for other plugins (runtime jobs)

    private FlowEvalOptions EvalOptions() => new() { Now = () => UtcNow, Cache = _registry.Expressions };

    /// <summary>This host's parse caches (see <see cref="FlowStepRegistry.Expressions"/>).</summary>
    public FlowExpressionCache Expressions => _registry.Expressions;

    /// <summary>Evaluates an expression of the flows language against <paramref name="context"/> (the jobs plugin's event filters).</summary>
    public JsonNode? Evaluate(string expression, JsonNode? context) => FlowExpression.Evaluate(expression, context, EvalOptions());

    /// <summary>True when the expression of a filter is truthy for <paramref name="context"/>.</summary>
    public bool Matches(string expression, JsonNode? context) => FlowExpression.IsTruthy(Evaluate(expression, context));

    /// <summary>The problem of an expression's text, or null when it parses.</summary>
    public string? CheckExpression(string expression) => FlowExpression.Check(expression, _registry.Expressions)?.Message;

    /// <summary>Whether the HTTP step may call this address now: null, or why not (an <c>https</c> address whose host <c>httpAllowedHosts</c> lets through). The step checks again when it runs.</summary>
    public string? CheckHttpTarget(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed)) return "the address is not valid";
        if (parsed.Scheme != Uri.UriSchemeHttps) return "the address must start with https://";
        var allowed = _options.Settings?.HttpAllowedHosts?.Invoke() ?? [];
        return allowed.Count > 0 && !Qodalis.Server.Abstractions.Actions.HttpAction.HostAllowed(parsed.DnsSafeHost, allowed) ? $"the host {parsed.DnsSafeHost} is not one this server may call" : null;
    }

    /// <summary>A step type of the registry as a job sees it: null for an unknown type.</summary>
    public FlowStepKind? StepKind(string type)
    {
        var entry = _registry.Catalog().FirstOrDefault(e => e.Type == type);
        return entry == null ? null : new FlowStepKind(entry.Title, entry.Available, [.. entry.Ports], [.. entry.RequiredPermissions], entry.ConfigSchema);
    }

    /// <summary>The problems of a step type's settings, as data (no templates: a job has none). An unknown type has none.</summary>
    public IReadOnlyList<(string Field, string Message)> CheckStepConfig(string type, JsonObject config)
    {
        var step = _registry.Get(type);
        if (step == null) return [];
        return [.. FlowConfigCheck.CheckRendered(step.ConfigSchema, config).Where(i => i.Severity == "error").Select(i => (i.Field ?? "", i.Message))];
    }

    /// <summary>
    /// Runs one step type once, outside any flow, as <paramref name="caller"/> (a job's identity): the type must be available and have the port
    /// <c>out</c> only, the caller must hold its permissions, the settings are checked. Answers the step's output; a failing step throws its
    /// <see cref="FlowStepException"/>.
    /// </summary>
    public async Task<JsonNode?> RunStepAsync(string type, JsonObject config, QdPrincipal caller, FlowStepRunOptions? options = null, CancellationToken ct = default)
    {
        var step = _registry.Get(type);
        if (step == null || !_registry.IsAvailable(type)) throw new FlowStepException("step_unavailable", $"the step type {type} is not available");
        var ports = step.PortsOf != null ? step.PortsOf(config) : step.Ports;
        if (step.Execute == null || ports.Count != 1 || ports[0] != "out") throw new FlowStepException("config_error", $"{type} cannot run as a job (it needs the single port out)");
        var missing = QdPermissionMatcher.Missing(caller.Permissions, step.RequiredPermissions);
        if (missing.Count > 0) throw new FlowStepException("permission_denied", $"missing permission: {string.Join(", ", missing)}");
        var problems = CheckStepConfig(type, config);
        if (problems.Count > 0) throw new FlowStepException("config_error", problems[0].Message);
        var name = string.IsNullOrEmpty(caller.UserName) ? string.IsNullOrEmpty(caller.UserId) ? "job" : caller.UserId : caller.UserName;
        var label = options?.Label ?? name;
        var runId = options?.RunId ?? label;
        var context = new FlowStepContext
        {
            Config = config,
            Context = new FlowContext { Trigger = new JsonObject { ["kind"] = "job" }, Run = new FlowRunRef(runId, runId), Flow = new FlowRef(name, name, 0) },
            IdempotencyKey = options?.IdempotencyKey ?? $"{name}:{Guid.NewGuid()}",
            Caller = new QdPrincipal(string.IsNullOrEmpty(caller.UserId) ? name : caller.UserId, name, caller.Permissions),
            Logger = new StepLogger(_options.Logger),
            Now = () => UtcNow,
            Flow = new FlowRef(name, name, 0),
            RunId = runId,
            NodeId = type,
        };
        var result = await step.Execute(context, ct);
        if (result is FlowStepNext next) return next.Output;
        throw new FlowStepException("config_error", $"{type} did not finish in one go");
    }

    private sealed class StepLogger(ILogger? logger) : IFlowStepLogger
    {
        public void Log(string level, string message) =>
            logger?.Log(level switch { "debug" => LogLevel.Debug, "warn" => LogLevel.Warning, "error" => LogLevel.Error, _ => LogLevel.Information }, "{Message}", message);
    }
}
