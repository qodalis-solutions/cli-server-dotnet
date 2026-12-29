using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Flows;

namespace Qodalis.Server.Tests.Helpers;

/// <summary>Wraps a flows store: records the name of every call (what the counted tests read), and can make the next saves throw.</summary>
public sealed class CountingFlowsStore(IFlowsStore inner) : IFlowsStore
{
    private readonly List<string> _calls = [];

    public IFlowsStore Inner { get; } = inner;

    /// <summary>The next this many <see cref="SaveRunAsync"/> calls throw (a database that went away).</summary>
    public int FailSaves { get; set; }

    /// <summary>The save with this ordinal (1-based, counting from the last <see cref="ResetCalls"/>) throws once.</summary>
    public int FailSaveNumber { get; set; }

    /// <summary>Runs before every <see cref="InsertRunsAsync"/> reaches the inner store (hold it, or throw: a database that went away).</summary>
    public Func<IReadOnlyList<FlowRunRecord>, Task>? OnInsertRuns { get; set; }

    /// <summary>Runs before every <see cref="GetVersionAsync"/> (throw: a database that went away).</summary>
    public Func<Task>? OnGetVersion { get; set; }

    public List<string> Calls
    {
        get
        {
            lock (_calls) return [.. _calls];
        }
    }

    public int Count(string name) => Calls.Count(c => c == name);

    public void ResetCalls()
    {
        lock (_calls) _calls.Clear();
    }

    private void Record(string name)
    {
        lock (_calls) _calls.Add(name);
    }

    public string Kind => Inner.Kind;

    public Task ReadyAsync(CancellationToken ct = default) => Inner.ReadyAsync(ct);

    public Task<FlowPage<FlowListRow>> ListFlowsAsync(FlowListQuery query, CancellationToken ct = default) { Record(nameof(ListFlowsAsync)); return Inner.ListFlowsAsync(query, ct); }

    public Task<IReadOnlyList<FlowTriggerRow>> ListTriggerFlowsAsync(CancellationToken ct = default) { Record(nameof(ListTriggerFlowsAsync)); return Inner.ListTriggerFlowsAsync(ct); }

    public Task<FlowRecord?> GetFlowAsync(string idOrName, CancellationToken ct = default) { Record(nameof(GetFlowAsync)); return Inner.GetFlowAsync(idOrName, ct); }

    public Task InsertFlowAsync(FlowRecord flow, CancellationToken ct = default) { Record(nameof(InsertFlowAsync)); return Inner.InsertFlowAsync(flow, ct); }

    public Task<bool> UpdateFlowAsync(FlowRecord flow, int expectedRevision, CancellationToken ct = default) { Record(nameof(UpdateFlowAsync)); return Inner.UpdateFlowAsync(flow, expectedRevision, ct); }

    public Task<bool> RecordTriggerErrorAsync(string flowId, FlowTriggerError error, TimeSpan minInterval, CancellationToken ct = default) { Record(nameof(RecordTriggerErrorAsync)); return Inner.RecordTriggerErrorAsync(flowId, error, minInterval, ct); }
    public Task<int> ClearTriggerErrorAsync(IReadOnlyCollection<string> flowIds, CancellationToken ct = default) { Record(nameof(ClearTriggerErrorAsync)); return Inner.ClearTriggerErrorAsync(flowIds, ct); }
    public Task<bool> SetFlowStateAsync(string id, FlowStatePatch patch, FlowStamp stamp, CancellationToken ct = default) { Record(nameof(SetFlowStateAsync)); return Inner.SetFlowStateAsync(id, patch, stamp, ct); }

    public Task DeleteFlowAsync(string id, CancellationToken ct = default) { Record(nameof(DeleteFlowAsync)); return Inner.DeleteFlowAsync(id, ct); }

    // Tasks for people
    public Task<bool> InsertTaskAsync(FlowTaskRecord task, CancellationToken ct = default) { Record(nameof(InsertTaskAsync)); return Inner.InsertTaskAsync(task, ct); }

    public Task<FlowTaskRecord?> GetTaskAsync(string id, CancellationToken ct = default) { Record(nameof(GetTaskAsync)); return Inner.GetTaskAsync(id, ct); }

    public Task<FlowTaskRecord?> GetTaskByVisitAsync(string runId, string nodeId, int visit, CancellationToken ct = default) { Record(nameof(GetTaskByVisitAsync)); return Inner.GetTaskByVisitAsync(runId, nodeId, visit, ct); }

    public Task<FlowPage<FlowTaskRecord>> ListTasksAsync(FlowTaskQuery query, CancellationToken ct = default) { Record(nameof(ListTasksAsync)); return Inner.ListTasksAsync(query, ct); }

    public Task<FlowTaskCounts> CountTasksAsync(FlowTaskMine mine, string? now = null, CancellationToken ct = default) { Record(nameof(CountTasksAsync)); return Inner.CountTasksAsync(mine, now, ct); }

    public Task<IReadOnlyList<string>> OpenTaskPermissionsAsync(CancellationToken ct = default) { Record(nameof(OpenTaskPermissionsAsync)); return Inner.OpenTaskPermissionsAsync(ct); }

    public Task<bool> ClaimTaskAsync(string id, FlowTaskPerson by, string at, CancellationToken ct = default) { Record(nameof(ClaimTaskAsync)); return Inner.ClaimTaskAsync(id, by, at, ct); }

    public Task<bool> ReleaseTaskAsync(string id, string? byId, CancellationToken ct = default) { Record(nameof(ReleaseTaskAsync)); return Inner.ReleaseTaskAsync(id, byId, ct); }

    public Task<bool> CompleteTaskAsync(string id, FlowTaskPerson by, FlowTaskAnswer done, string at, CancellationToken ct = default) { Record(nameof(CompleteTaskAsync)); return Inner.CompleteTaskAsync(id, by, done, at, ct); }

    public Task<bool> CloseTaskAsync(string id, string status, string at, CancellationToken ct = default) { Record(nameof(CloseTaskAsync)); return Inner.CloseTaskAsync(id, status, at, ct); }

    public Task<IReadOnlyList<FlowTaskRecord>> CloseTasksOfRunAsync(string runId, string at, CancellationToken ct = default) { Record(nameof(CloseTasksOfRunAsync)); return Inner.CloseTasksOfRunAsync(runId, at, ct); }

    public Task<bool> ReassignTaskAsync(string id, Qodalis.Server.Abstractions.Flows.FlowActors actors, CancellationToken ct = default) { Record(nameof(ReassignTaskAsync)); return Inner.ReassignTaskAsync(id, actors, ct); }

    public Task<IReadOnlyList<FlowTaskRecord>> DueTasksAsync(string now, int limit, CancellationToken ct = default) { Record(nameof(DueTasksAsync)); return Inner.DueTasksAsync(now, limit, ct); }

    public Task<IReadOnlyList<FlowTaskRecord>> RemindableTasksAsync(string now, int limit, CancellationToken ct = default) { Record(nameof(RemindableTasksAsync)); return Inner.RemindableTasksAsync(now, limit, ct); }

    public Task ClearRemindAsync(string id, CancellationToken ct = default) { Record(nameof(ClearRemindAsync)); return Inner.ClearRemindAsync(id, ct); }

    public Task<FlowPage<FlowActionRecord>> ListActionsAsync(string? q, FlowPageRequest paging, CancellationToken ct = default) { Record(nameof(ListActionsAsync)); return Inner.ListActionsAsync(q, paging, ct); }

    public Task<IReadOnlyList<FlowActionRecord>> AllActionsAsync(CancellationToken ct = default) { Record(nameof(AllActionsAsync)); return Inner.AllActionsAsync(ct); }

    public Task<FlowActionRecord?> GetActionAsync(string idOrName, CancellationToken ct = default) { Record(nameof(GetActionAsync)); return Inner.GetActionAsync(idOrName, ct); }

    public Task InsertActionAsync(FlowActionRecord action, CancellationToken ct = default) { Record(nameof(InsertActionAsync)); return Inner.InsertActionAsync(action, ct); }

    public Task<bool> UpdateActionAsync(FlowActionRecord action, int expectedRevision, CancellationToken ct = default) { Record(nameof(UpdateActionAsync)); return Inner.UpdateActionAsync(action, expectedRevision, ct); }

    public Task DeleteActionAsync(string id, CancellationToken ct = default) { Record(nameof(DeleteActionAsync)); return Inner.DeleteActionAsync(id, ct); }
    public Task<string?> FlowOfHookAsync(string token, CancellationToken ct = default) { Record(nameof(FlowOfHookAsync)); return Inner.FlowOfHookAsync(token, ct); }
    public Task<string?> HookOfFlowAsync(string flowId, CancellationToken ct = default) { Record(nameof(HookOfFlowAsync)); return Inner.HookOfFlowAsync(flowId, ct); }
    public Task<bool> SetHookAsync(string flowId, string token, string at, CancellationToken ct = default) { Record(nameof(SetHookAsync)); return Inner.SetHookAsync(flowId, token, at, ct); }
    public Task AddEventWaitAsync(FlowEventWaitRow wait, CancellationToken ct = default) { Record(nameof(AddEventWaitAsync)); return Inner.AddEventWaitAsync(wait, ct); }
    public Task<IReadOnlyList<FlowEventWaitRow>> ListEventWaitsAsync(IReadOnlyCollection<string> types, CancellationToken ct = default) { Record(nameof(ListEventWaitsAsync)); return Inner.ListEventWaitsAsync(types, ct); }
    public Task<int> DeleteEventWaitsAsync(IReadOnlyCollection<string> ids, CancellationToken ct = default) { Record(nameof(DeleteEventWaitsAsync)); return Inner.DeleteEventWaitsAsync(ids, ct); }
    public Task<int> DeleteEventWaitsOfRunAsync(string runId, string? stepId = null, CancellationToken ct = default, string? tokenId = null) { Record(nameof(DeleteEventWaitsOfRunAsync)); return Inner.DeleteEventWaitsOfRunAsync(runId, stepId, ct, tokenId); }
    public Task InsertEventWaitsAsync(IReadOnlyList<FlowEventWaitRow> waits, CancellationToken ct = default) { Record(nameof(InsertEventWaitsAsync)); return Inner.InsertEventWaitsAsync(waits, ct); }
    public Task<IReadOnlyList<FlowEventWaitCount>> EventWaitCountsAsync(int limit, CancellationToken ct = default) { Record(nameof(EventWaitCountsAsync)); return Inner.EventWaitCountsAsync(limit, ct); }
    public Task<int> CountEventWaitsAsync(string? runId = null, CancellationToken ct = default) { Record(nameof(CountEventWaitsAsync)); return Inner.CountEventWaitsAsync(runId, ct); }

    public Task<FlowChangeStamp> ActionStampAsync(CancellationToken ct = default) { Record(nameof(ActionStampAsync)); return Inner.ActionStampAsync(ct); }

    public Task<FlowChangeStamp> ChangeStampAsync(CancellationToken ct = default) { Record(nameof(ChangeStampAsync)); return Inner.ChangeStampAsync(ct); }

    public Task InsertVersionAsync(FlowVersionRecord version, CancellationToken ct = default) { Record(nameof(InsertVersionAsync)); return Inner.InsertVersionAsync(version, ct); }

    public async Task<FlowVersionRecord?> GetVersionAsync(string flowId, int version, CancellationToken ct = default) { Record(nameof(GetVersionAsync)); if (OnGetVersion is { } hook) await hook(); return await Inner.GetVersionAsync(flowId, version, ct); }

    public Task<FlowPage<FlowVersionListRow>> ListVersionsAsync(string flowId, FlowPageRequest paging, CancellationToken ct = default) { Record(nameof(ListVersionsAsync)); return Inner.ListVersionsAsync(flowId, paging, ct); }

    public Task<bool> InsertRunAsync(FlowRunRecord run, CancellationToken ct = default) { Record(nameof(InsertRunAsync)); return Inner.InsertRunAsync(run, ct); }

    public async Task<int> InsertRunsAsync(IReadOnlyList<FlowRunRecord> runs, CancellationToken ct = default)
    {
        Record(nameof(InsertRunsAsync));
        if (OnInsertRuns is { } hook) await hook(runs);
        return await Inner.InsertRunsAsync(runs, ct);
    }

    /// <summary>Runs after the inner claim took its runs and before the claim answers (hold it: a claim that completes late).</summary>
    public Func<Task>? AfterClaim { get; set; }

    public async Task<IReadOnlyList<FlowRunRecord>> ClaimRunsAsync(string now, int limit, FlowClaim claim, Func<string, int> maxConcurrent, CancellationToken ct = default)
    {
        Record(nameof(ClaimRunsAsync));
        var claimed = await Inner.ClaimRunsAsync(now, limit, claim, maxConcurrent, ct);
        if (AfterClaim != null) await AfterClaim();
        return claimed;
    }

    public Task<IReadOnlyDictionary<string, int>> ActiveRunCountsAsync(IReadOnlyCollection<string>? flowIds = null, CancellationToken ct = default) { Record(nameof(ActiveRunCountsAsync)); return Inner.ActiveRunCountsAsync(flowIds, ct); }

    public Task<IReadOnlyDictionary<string, FlowRunCounts>> RunCountsAsync(IReadOnlyCollection<string> flowIds, CancellationToken ct = default) { Record(nameof(RunCountsAsync)); return Inner.RunCountsAsync(flowIds, ct); }

    public Task<int> QueuedRunCountAsync(string flowId, CancellationToken ct = default) { Record(nameof(QueuedRunCountAsync)); return Inner.QueuedRunCountAsync(flowId, ct); }

    public Task<int> UnfinishedRunCountAsync(string flowId, CancellationToken ct = default) { Record(nameof(UnfinishedRunCountAsync)); return Inner.UnfinishedRunCountAsync(flowId, ct); }

    /// <summary>Awaited before every <see cref="SaveRunAsync"/> reaches the inner store: a test holds a write here to force an order (a signal before the park).</summary>
    public Func<FlowRunRecord, Task>? BeforeSaveRun { get; set; }

    public async Task<bool> SaveRunAsync(FlowRunRecord run, string claimToken, FlowStepWrites? steps = null, CancellationToken ct = default)
    {
        Record(nameof(SaveRunAsync));
        if (BeforeSaveRun is { } before) await before(run);
        if (FailSaves > 0)
        {
            FailSaves--;
            throw new InvalidOperationException("database went away");
        }
        if (FailSaveNumber > 0 && Count(nameof(SaveRunAsync)) == FailSaveNumber) throw new InvalidOperationException("database went away");
        return await Inner.SaveRunAsync(run, claimToken, steps, ct);
    }

    public Task<bool> RenewLeaseAsync(string runId, string claimToken, string leaseUntil, CancellationToken ct = default) { Record(nameof(RenewLeaseAsync)); return Inner.RenewLeaseAsync(runId, claimToken, leaseUntil, ct); }

    public Task<bool> ReleaseClaimAsync(string runId, string claimToken, CancellationToken ct = default) { Record(nameof(ReleaseClaimAsync)); return Inner.ReleaseClaimAsync(runId, claimToken, ct); }

    public Task<FlowRunRecord?> GetRunByDedupKeyAsync(string key, CancellationToken ct = default) { Record(nameof(GetRunByDedupKeyAsync)); return Inner.GetRunByDedupKeyAsync(key, ct); }
    public Task<IReadOnlyList<FlowRunStepRecord>> ListStepsByStatusAsync(string runId, IReadOnlyCollection<string> statuses, CancellationToken ct = default) { Record(nameof(ListStepsByStatusAsync)); return Inner.ListStepsByStatusAsync(runId, statuses, ct); }
    public Task<FlowRunRecord?> GetRunAsync(string id, CancellationToken ct = default) { Record(nameof(GetRunAsync)); return Inner.GetRunAsync(id, ct); }

    public Task<FlowPage<FlowRunListRow>> ListRunsAsync(FlowRunQuery query, CancellationToken ct = default) { Record(nameof(ListRunsAsync)); return Inner.ListRunsAsync(query, ct); }

    public Task<FlowStatsRows> RunStatsAsync(FlowStatsQuery query, CancellationToken ct = default) { Record(nameof(RunStatsAsync)); return Inner.RunStatsAsync(query, ct); }

    public Task<IReadOnlyDictionary<string, string?>> LastFailureCodesAsync(IReadOnlyCollection<string> flowIds, string from, string to, CancellationToken ct = default) { Record(nameof(LastFailureCodesAsync)); return Inner.LastFailureCodesAsync(flowIds, from, to, ct); }

    public Task<bool> RequestCancelAsync(string runId, CancellationToken ct = default) { Record(nameof(RequestCancelAsync)); return Inner.RequestCancelAsync(runId, ct); }

    public Task<bool> IsCancelRequestedAsync(string runId, CancellationToken ct = default) { Record(nameof(IsCancelRequestedAsync)); return Inner.IsCancelRequestedAsync(runId, ct); }

    public Task<FlowSignalOutcome> SignalRunAsync(string runId, string nodeId, int visit, Qodalis.Server.Abstractions.Flows.FlowSignalResult result, string wakeAt, CancellationToken ct = default) { Record(nameof(SignalRunAsync)); return Inner.SignalRunAsync(runId, nodeId, visit, result, wakeAt, ct); }
    public Task<FlowRunRecord?> RetryRunAsync(string runId, JsonObject state, CancellationToken ct = default) { Record(nameof(RetryRunAsync)); return Inner.RetryRunAsync(runId, state, ct); }

    public Task<FlowPage<FlowRunStepRecord>> ListStepsAsync(string runId, FlowPageRequest paging, CancellationToken ct = default) { Record(nameof(ListStepsAsync)); return Inner.ListStepsAsync(runId, paging, ct); }

    public Task<int> PruneRunsAsync(string before, int batchSize = FlowStoreLimits.PruneBatchSize, CancellationToken ct = default) { Record(nameof(PruneRunsAsync)); return Inner.PruneRunsAsync(before, batchSize, ct); }
}
