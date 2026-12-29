using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Security;

namespace Qodalis.Server.Plugin.Tasks;

public sealed partial class TasksService
{
    // ------------------------------------------------------------------ flows: limits, guards and waits (spec 19.1)

    /// <summary>A flow creates at most <c>FlowTasksPerRun</c> tasks in a run and <c>FlowTasksPerHour</c> in an hour (0: no limit); the step then fails with <c>limit_reached</c>.</summary>
    private async Task CheckFlowLimitsAsync(TasksCallerFlow flow)
    {
        var perRun = Settings.FlowTasksPerRun;
        var perHour = Settings.FlowTasksPerHour;
        if (perRun <= 0 && perHour <= 0) return;
        var inRun = perRun > 0 && flow.RunId != null ? await _store.CountFlowTasksAsync(sourceRefPrefix: flow.RunId) : 0;
        var since = Now.AddHours(-1).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);
        var inHour = perHour > 0 ? await _store.CountFlowTasksAsync(reporterId: TasksKinds.FlowActorId(flow.Id), since: since) : 0;
        if (FlowRules.FlowLimitDecision(perRun, perHour, inRun, inHour) is not { } over) return;
        // A step that runs again and finds the task it made is no new task: it is answered by the store
        if (flow.Key != null && await _store.CountFlowTasksAsync(sourceRefPrefix: flow.Key) > 0) return;
        throw TasksException.LimitReached(over.Limit == "run" ? $"a flow creates at most {over.Max} tasks in one run" : $"a flow creates at most {over.Max} tasks in an hour");
    }

    /// <summary>The projects a flow is a member of, with their members (read once for the guards).</summary>
    private async Task<List<(ProjectRecord Project, IReadOnlyList<MemberRecord> Members, string FlowRole)>> FlowProjectsAsync(string flowId)
    {
        var mine = await _store.MembershipsOfAsync("flow", flowId);
        if (mine.Count == 0) return [];
        var ids = Unique(mine.Select(m => m.ProjectId));
        var projects = await _store.GetProjectsAsync(ids);
        var members = await _store.GetMembersOfAsync(ids);
        return [.. projects.Select(p => (p, (IReadOnlyList<MemberRecord>)[.. members.Where(m => m.ProjectId == p.Id)], mine.First(m => m.ProjectId == p.Id).Role))];
    }

    /// <summary>The caller as the tasks service sees them, or null when they hold no <c>tasks:use</c> (nothing is open to them).</summary>
    private async Task<Access?> GuardSubjectAsync(QdPrincipal caller)
    {
        try
        {
            // The person who started or published, never the flow's own memberships (spec 19.2): a command a step runs is judged as the account behind it,
            // so a flow does not stand for a person (it would see the data of the projects it is a member of, and put another flow of them live)
            return await AccessAsync(TasksCaller.Of(caller, ignoreFlow: true));
        }
        catch (TasksException err) when (err.Status == 403)
        {
            return null;
        }
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (bool Value, long At)> _restricted = new(StringComparer.Ordinal);

    /// <summary>The guards the flows plugin asks (registered in DI as <see cref="IFlowGuards"/>): who reads what the runs of a flow hold, who puts a version of it live.</summary>
    public IFlowGuards FlowGuards => _guards ??= new TasksFlowGuards(this);

    private IFlowGuards? _guards;

    private sealed class TasksFlowGuards(TasksService service) : IFlowGuards
    {
        public async Task<bool> CanSeeRunDataAsync(QdPrincipal caller, FlowIdentity flow, CancellationToken cancellationToken = default)
        {
            var admin = caller.Can(TasksNames.Admin);
            var projects = await service.FlowProjectsAsync(flow.Id);
            if (!projects.Any(p => p.Project.Private)) return true;
            if (admin) return true;
            var access = await service.GuardSubjectAsync(caller);
            return FlowRules.RunDataDecision(false, projects.Select(p => (p.Project.Private, access != null && TasksRules.RoleIn(p.Project.Private, p.Members, access.Subject) != null)));
        }

        public async Task<bool> RestrictsRunDataAsync(FlowIdentity flow, CancellationToken cancellationToken = default)
        {
            if (service._restricted.TryGetValue(flow.Id, out var known) && Environment.TickCount64 - known.At < 5000) return known.Value;
            var value = (await service.FlowProjectsAsync(flow.Id)).Any(p => p.Project.Private);
            service._restricted[flow.Id] = (value, Environment.TickCount64);
            return value;
        }

        public async Task<FlowGuardRefusal?> CanPublishAsync(QdPrincipal caller, FlowIdentity flow, IReadOnlyList<string> permissions, CancellationToken cancellationToken = default)
        {
            var admin = caller.Can(TasksNames.Admin);
            var projects = await service.FlowProjectsAsync(flow.Id);
            var grantsAdmin = QdPermissionMatcher.HasPermission(permissions, TasksNames.Admin);
            if (projects.Count == 0 && !grantsAdmin) return null;
            var access = await service.GuardSubjectAsync(caller);
            var decision = FlowRules.PublishDecisionOf(admin, grantsAdmin,
                projects.Select(p => new PublishProject(p.Project.Key, p.FlowRole, access != null ? TasksRules.RoleIn(p.Project.Private, p.Members, access.Subject) : null)));
            return decision.Allowed ? null : new FlowGuardRefusal(FlowRules.PublishRefusalText(decision));
        }

        public async Task<IReadOnlyList<FlowGuardIssue>> ValidateAsync(FlowIdentity? flow, FlowGuardDefinition definition, CancellationToken cancellationToken = default)
        {
            var output = new List<FlowGuardIssue>();
            var uses = definition.Nodes.Where(n => n.Type == "trigger.task" || n.Type.StartsWith("tasks.", StringComparison.Ordinal)).ToList();
            if (uses.Count == 0) return output;
            if (!QdPermissionMatcher.HasPermission(definition.Permissions, TasksNames.Use))
                output.Add(new FlowGuardIssue("tasks_use_missing", "the flow does not grant tasks:use: its task steps and trigger will fail", uses[0].Id, "permissions"));
            if (!string.IsNullOrEmpty(flow?.Id))
            {
                var keys = (await service.FlowProjectsAsync(flow.Id)).Select(p => p.Project.Key).ToHashSet(StringComparer.Ordinal);
                foreach (var node in definition.Nodes)
                {
                    var written = node.Type is "trigger.task" or "tasks.create" ? FlowStepText(node.Config["project"]) : node.Type.StartsWith("tasks.", StringComparison.Ordinal) ? (FlowStepText(node.Config["ref"]) ?? "").Split('-')[0] : null;
                    if (written == null || written.Trim().Length == 0 || written.Contains("{{", StringComparison.Ordinal)) continue;
                    var key = written.Trim().ToUpperInvariant();
                    if (!keys.Contains(key))
                        output.Add(new FlowGuardIssue("not_a_member", $"the flow is not a member of the project {key}: ask a project admin to add it in the project's members", node.Id, node.Type is "trigger.task" or "tasks.create" ? "project" : "ref"));
                }
            }
            return output;
        }

        private static string? FlowStepText(System.Text.Json.Nodes.JsonNode? node) => node is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    }

    /// <summary>Whether the task exists (not deleted), whoever may read it: a wait tells a task that is gone from one it can no longer read.</summary>
    public async Task<bool> TaskExistsAsync(string id) => await _store.GetTaskByIdAsync(id) != null;

    /// <summary>The waits of a flow on tasks of a project end with <c>forbidden</c> (the flow lost its place there).</summary>
    private async Task EndFlowWaitsAsync(string flowId, string projectKey)
    {
        var port = _options.Flows?.Invoke();
        if (port == null) return;
        var prefix = $"{projectKey}-";
        try
        {
            await port.FailEventWaitsAsync(flowId, "tasks.wait", new FlowStepErrorInfo("forbidden", $"the flow is no longer a member of the project {projectKey}"),
                wait => (wait.Match?["ref"] is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<string>(out var text) ? text : "").StartsWith(prefix, StringComparison.Ordinal));
        }
        catch (Exception err)
        {
            _options.Logger?.LogWarning("tasks: ending the waits of flow {Flow}: {Message}", flowId, err.Message);
        }
    }

    /// <summary>
    /// The role a flow has in a project as a member of it (null when it is not in the members list, whatever <c>tasks:admin</c> would give it, and when the project is hidden from it): the rule of
    /// <c>trigger.task</c>, which fires only for projects the flow is a member of.
    /// </summary>
    public async Task<string?> FlowMemberRoleAsync(TasksCaller caller, string projectKey)
    {
        var access = await AccessAsync(caller);
        try
        {
            var ctx = await ProjectAsync(access, projectKey, "viewer");
            return ctx.Member ? ctx.Role : null;
        }
        catch (TasksException err) when (err.Status == 404)
        {
            return null;
        }
    }

    // ------------------------------------------------------------------ stale memberships

    /// <summary>What a prune of the memberships of flows that no longer exist did: the flows it took out of projects, the memberships removed, and why it did nothing when it did not.</summary>
    public sealed record FlowPruneResult(int Flows, int Memberships, string? Skipped = null);

    /// <summary>How long the prune waits for the flows plugin to be ready before it gives up until the next time.</summary>
    public static readonly TimeSpan FlowsReadyTimeout = TimeSpan.FromSeconds(30);

    /// <summary>How many flow ids one lookup of the names asks about.</summary>
    public const int PruneLookupPage = 200;

    // ------------------------------------------------------------------ My work providers

    private readonly List<IDisposable> _providerWatches = [];

    private void DropProviderWatches()
    {
        IDisposable[] taken;
        lock (_providerWatches)
        {
            taken = [.. _providerWatches];
            _providerWatches.Clear();
        }
        foreach (var off in taken) off.Dispose();
    }

    /// <summary>
    /// The cached My work counts go when an event a provider named in <see cref="Qodalis.Server.Abstractions.Tasks.IMyWorkProvider.InvalidateOn"/> is published (the flows plugin: the events that open or
    /// close an approval), on every copy. Called when a provider is registered or removed and when the cache is set.
    /// </summary>
    public void WatchProviders()
    {
        DropProviderWatches();
        var cache = Cache;
        if (cache == null) return;
        var watches = new List<IDisposable>();
        foreach (var type in MyWork.InvalidateOn().Distinct(StringComparer.Ordinal))
            watches.Add(cache.InvalidateOn(type, _ => ["mywork"], "Drops the cached My work counts of the tasks plugin"));
        lock (_providerWatches) _providerWatches.AddRange(watches);
    }

    private Task? _startupPrune;

    /// <summary>Starts the prune that follows the start-up of the plugin (it waits for the flows plugin to be ready); never throws.</summary>
    public void StartPruneInBackground() => _startupPrune = Task.Run(async () =>
    {
        try
        {
            await PruneStaleFlowMembersAsync();
        }
        catch (Exception err)
        {
            _options.Logger?.LogWarning("tasks: pruning the memberships of flows that no longer exist: {Message}", err.Message);
        }
    });

    /// <summary>Completes when the prune that follows the start-up is done (immediately when none was started).</summary>
    public Task WhenStartupPruneAsync() => _startupPrune ?? Task.CompletedTask;

    /// <summary>
    /// Takes out of the projects the members of kind <c>flow</c> whose flow no longer exists (it was deleted while the server was down, the plugin was not registered yet, or another
    /// copy did it). It asks the flows plugin which of the ids exist only after the plugin says it is ready (its store opened and migrated; at most 30 seconds), in pages of
    /// <see cref="PruneLookupPage"/> ids, and removes only when every answer succeeded: a plugin that is absent, not ready, that throws or whose store failed to open removes nothing
    /// (it is logged; the next cleanup tries again). Never from an empty answer to a failed or partial call.
    /// </summary>
    public async Task<FlowPruneResult> PruneStaleFlowMembersAsync(CancellationToken ct = default)
    {
        var port = _options.Flows?.Invoke();
        if (port == null) return new FlowPruneResult(0, 0, "the flows plugin is not there");
        var ids = await _store.MemberSubjectsAsync("flow");
        if (ids.Count == 0) return new FlowPruneResult(0, 0);
        try
        {
            await port.WhenReadyAsync(ct).WaitAsync(FlowsReadyTimeout, _options.Time ?? TimeProvider.System, ct);
        }
        catch (Exception err) when (err is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            var why = err is TimeoutException ? "the flows plugin was not ready within 30 seconds" : $"the flows plugin is not ready: {err.Message}";
            _options.Logger?.LogWarning("tasks: not pruning the memberships of flows that no longer exist, {Why}; the next cleanup tries again", why);
            return new FlowPruneResult(0, 0, why);
        }
        var found = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            for (var at = 0; at < ids.Count; at += PruneLookupPage)
                foreach (var id in (await port.NamesAsync([.. ids.Skip(at).Take(PruneLookupPage)], ct)).Keys) found.Add(id);
        }
        catch (Exception err) when (err is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _options.Logger?.LogWarning("tasks: not pruning the memberships of flows that no longer exist, the lookup of the flows failed: {Message}; the next cleanup tries again", err.Message);
            return new FlowPruneResult(0, 0, $"the lookup of the flows failed: {err.Message}");
        }
        var missing = ids.Where(id => !found.Contains(id)).ToList();
        if (missing.Count == 0) return new FlowPruneResult(0, 0);
        var removed = await RemoveFlowsFromProjectsAsync(missing);
        foreach (var project in await _store.GetProjectsAsync([.. removed.Keys]))
            _options.Logger?.LogInformation("tasks: removed {Count} memberships of flows that no longer exist from the project {Project}", removed[project.Id], project.Key);
        return new FlowPruneResult(missing.Count, removed.Values.Sum());
    }

    /// <summary>The removal of the deleted tasks and the prune of the memberships of flows that are gone: what the daily job <c>tasks.cleanup</c> does.</summary>
    public async Task<(int Removed, FlowPruneResult Pruned)> DailyCleanupAsync(CancellationToken ct = default) => (await CleanupAsync(), await PruneStaleFlowMembersAsync(ct));
}
