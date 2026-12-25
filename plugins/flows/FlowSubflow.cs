using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Qodalis.Cli.Abstractions.Flows;
using Qodalis.Cli.Expressions;
using Qodalis.Cli.Security;

namespace Qodalis.Cli.Plugin.Flows;

/// <summary>What starts a run from a <c>control.subflow</c> step: the step of the parent run that waits for it (or not), and the chain it belongs to.</summary>
/// <param name="RunId">The parent run.</param>
/// <param name="NodeId">The parent's step.</param>
/// <param name="Visit">The visit of that step the signal addresses.</param>
/// <param name="Wait">The parent waits for the result (a signal), else it went on at once.</param>
/// <param name="Hops">How deep the flows start each other.</param>
/// <param name="CorrelationId">The correlation id the child shares with its parent.</param>
public sealed record FlowSubflowOrigin(string RunId, string NodeId, int Visit, bool Wait, int Hops, string CorrelationId);

/// <summary><c>control.subflow</c> (contract section 7d): starts another flow and, by default, waits for it through the signal of a step (no worker is held while it runs).</summary>
public sealed class FlowSubflowService : IAsyncDisposable
{
    private readonly Func<FlowsService> _service;
    private readonly IFlowsStore _store;
    private readonly ILogger? _logger;
    private readonly TimeProvider _time;
    private readonly IReadOnlyList<TimeSpan> _retries;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<Task, byte> _background = new();
    private int _disposed;

    public FlowSubflowService(Func<FlowsService> service, IFlowsStore store, TimeProvider? time = null, ILogger? logger = null, IReadOnlyList<TimeSpan>? retries = null)
    {
        _service = service;
        _store = store;
        _time = time ?? TimeProvider.System;
        _logger = logger;
        _retries = retries ?? [TimeSpan.Zero, TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30)];
    }

    /// <summary>Notifications of ended runs still in flight (tests wait for it).</summary>
    public int Pending => _background.Count;

    /// <summary>The executor of the step type.</summary>
    public Func<FlowStepContext, CancellationToken, Task<FlowStepResult>> Execute => ExecuteAsync;

    private async Task<FlowStepResult> ExecuteAsync(FlowStepContext ctx, CancellationToken ct)
    {
        var c = ctx.Config;
        var flow = FlowExpression.IsString(c["flow"], out var name) ? name : "";
        var hops = ctx.Context.Run.Hops + 1;
        if (hops >= FlowTriggers.MaxTriggerHops) throw new FlowStepException("too_deep", $"flows start each other {hops} levels deep (at most {FlowTriggers.MaxTriggerHops - 1})");
        var wait = !(FlowExpression.IsBool(c["wait"], out var w) && !w);
        string runId;
        try
        {
            var input = c["input"] ?? new JsonObject();
            runId = await _service().StartRunAsync(flow, new FlowRunRequest { Input = input.DeepClone() }, ctx.Caller,
                subflow: new FlowSubflowOrigin(ctx.RunId, ctx.NodeId, Math.Max(ctx.Visit, 1), wait, hops, ctx.Context.Run.CorrelationId), ct: ct);
        }
        catch (FlowsException ex)
        {
            throw new FlowStepException(ex.Code, ex.Message);
        }
        if (!wait) return FlowStepResult.Next("out", new JsonObject { ["runId"] = runId });
        return FlowStepResult.WaitForSignal(note: new JsonObject { ["runId"] = runId });
    }

    /// <summary>A run ended: tell the run that waits for it, and cancel the runs it was still waiting for. The engine calls it without waiting; <see cref="DisposeAsync"/> waits for it.</summary>
    public void RunEnded(FlowRunRecord run, FlowRunEndFlags flags) => Track(Task.Run(async () =>
    {
        try
        {
            var trigger = run.Trigger as JsonObject;
            if (FlowModel.Text(trigger, "kind") == "flow" && trigger?["parent"] is JsonObject parent && !(FlowExpression.IsBool(trigger["wait"], out var wait) && !wait))
                await TellParentAsync(run, parent);
            if (flags.Subflow) await CancelChildrenAsync(run.Id);
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger?.LogWarning("flows: after the run {Run} ended: {Message}", run.Id, ex.Message);
        }
    }));

    private async Task TellParentAsync(FlowRunRecord child, JsonObject parent)
    {
        var parentRun = FlowModel.Text(parent, "runId") ?? "";
        var node = FlowModel.Text(parent, "nodeId") ?? "";
        var visit = FlowExpression.IsNumber(parent["visit"], out var v) ? (int)v : 1;
        var result = child.Status == FlowRunStatuses.Completed
            ? new FlowSignalResult("out", child.Output?.DeepClone())
            : new FlowSignalResult(Error: new FlowStepErrorInfo("subflow_failed",
                $"the flow {child.FlowName} {(child.Status == FlowRunStatuses.TimedOut ? "timed out" : child.Status)}{(child.Error != null ? $" ({FlowModel.Text(child.Error, "code")}: {FlowModel.Text(child.Error, "message")})" : "")}"));
        // The parent may still be parking its step when a quick child ends: try again a few times
        foreach (var delay in _retries)
        {
            if (delay > TimeSpan.Zero) await Task.Delay(delay, _time, _cts.Token);
            if (await _service().SignalAsync(parentRun, node, visit, result, _cts.Token)) return;
            var run = await _store.GetRunAsync(parentRun, _cts.Token);
            if (run == null || FlowRunStatuses.Finished.Contains(run.Status)) return;
        }
        _logger?.LogWarning("flows: the run {Run} did not take the result of its subflow {Child}", parentRun, child.Id);
    }

    /// <summary>The child a step of this run waits for (its row is <c>waiting</c>, or closed with the run: <c>cancelled</c> or <c>timed_out</c>).</summary>
    private async Task CancelChildrenAsync(string runId)
    {
        var steps = await _store.ListStepsAsync(runId, new FlowPageRequest(1, 100), _cts.Token);
        foreach (var row in steps.Items)
        {
            if (row.Type != "control.subflow" || row.Status is not (FlowRunStepStatuses.Waiting or FlowRunStepStatuses.Cancelled or FlowRunStepStatuses.TimedOut)) continue;
            if (row.Output is JsonObject output && FlowExpression.IsString(output["runId"], out var child))
            {
                try
                {
                    await _service().CancelAsync(FlowsService.SystemCaller, child, _cts.Token);
                }
                catch (FlowsException)
                {
                }
            }
        }
    }

    private void Track(Task task)
    {
        _background[task] = 0;
        task.ContinueWith(t => _background.TryRemove(t, out _), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        await _cts.CancelAsync();
        await Task.WhenAll(_background.Keys.ToArray());
        _cts.Dispose();
    }
}
