using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Security;

namespace Qodalis.Server.Plugin.Flows;

/// <summary>
/// The guards other plugins register (<see cref="IFlowGuards"/> in the container). Guards ask questions flows cannot answer: may this caller read what the runs of a flow hold, may
/// this caller put a new version live. A caller that is the system (no account, or the account <c>system</c>) is never refused.
/// </summary>
public sealed class FlowGuardSet(Func<IEnumerable<IFlowGuards>> source, ILogger? logger = null)
{
    /// <summary>What a hidden answer holds in place of data.</summary>
    public const string Hidden = "[hidden]";

    private static bool IsSystem(QdPrincipal caller) => string.IsNullOrEmpty(caller.UserId) || caller.UserId == "system";

    /// <summary>True when some guard says the caller may not read the data of the flow's runs. A guard that throws says no.</summary>
    public async Task<bool> HiddenAsync(QdPrincipal caller, FlowIdentity flow, CancellationToken ct = default)
    {
        if (IsSystem(caller)) return false;
        foreach (var guard in source())
        {
            try
            {
                if (!await guard.CanSeeRunDataAsync(caller, flow, ct)) return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger?.LogWarning("flows: a run data guard failed for {Flow}, its runs stay hidden: {Message}", flow.Name, ex.Message);
                return true;
            }
        }
        return false;
    }

    /// <summary>True when the data of the flow's runs may be hidden from someone (so the events of its runs carry no error texts).</summary>
    public async Task<bool> RestrictsAsync(FlowIdentity flow, CancellationToken ct = default)
    {
        foreach (var guard in source())
        {
            try
            {
                if (await guard.RestrictsRunDataAsync(flow, ct)) return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>The first refusal of a guard for putting a definition granting <paramref name="permissions"/> live as <paramref name="caller"/>; a guard that throws refuses.</summary>
    public async Task<FlowGuardRefusal?> PublishRefusalAsync(QdPrincipal caller, FlowIdentity flow, IReadOnlyList<string> permissions, CancellationToken ct = default)
    {
        if (IsSystem(caller)) return null;
        foreach (var guard in source())
        {
            try
            {
                if (await guard.CanPublishAsync(caller, flow, permissions, ct) is { } refusal) return refusal;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger?.LogWarning("flows: a publish guard failed for {Flow}: {Message}", flow.Name, ex.Message);
                return new FlowGuardRefusal("the flow cannot be put live now");
            }
        }
        return null;
    }

    /// <summary>Warnings of the guards for a definition.</summary>
    public async Task<List<FlowIssue>> IssuesAsync(FlowIdentity? flow, JsonObject definition, CancellationToken ct = default)
    {
        var output = new List<FlowIssue>();
        var nodes = (definition["nodes"] as JsonArray)?.OfType<JsonObject>().Select(n => new FlowGuardNode(FlowModel.Text(n, "id") ?? "", FlowModel.Text(n, "type") ?? "", n["config"] as JsonObject ?? new JsonObject())).ToList() ?? [];
        var permissions = (definition["permissions"] as JsonArray)?.Select(p => p is JsonValue v && v.TryGetValue<string>(out var s) ? s : null).OfType<string>().ToList() ?? [];
        var guarded = new FlowGuardDefinition(nodes, permissions);
        foreach (var guard in source())
        {
            try
            {
                foreach (var issue in await guard.ValidateAsync(flow, guarded, ct))
                    output.Add(new FlowIssue(issue.Code, issue.Message, "warning", issue.NodeId, null, issue.Field));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger?.LogWarning("flows: a validation guard failed: {Message}", ex.Message);
            }
        }
        return output;
    }

    // ------------------------------------------------------------------ what a hidden answer leaves out (the shape stays: status, times, step names and error codes remain)

    private static JsonObject? HiddenError(JsonObject? error)
    {
        if (error == null) return null;
        var copy = (JsonObject)error.DeepClone();
        copy["message"] = Hidden;
        return copy;
    }

    private static FlowWaitingFor? HiddenWaiting(FlowWaitingFor? waiting) => waiting == null ? null : waiting with { Ref = null, Detail = null, Data = null };

    /// <summary>A row of the run list without what it says about the run's data.</summary>
    public static FlowRunItem HideRow(FlowRunItem row) => row with { Error = HiddenError(row.Error), WaitRef = null, WaitDetail = null, WaitData = null, WaitingFor = HiddenWaiting(row.WaitingFor), DataHidden = true };

    /// <summary>A run without its input, trigger payload, step outputs, variables, output and error texts.</summary>
    public static FlowRunView HideRun(FlowRunView run)
    {
        var steps = new JsonObject();
        if (run.State["steps"] is JsonObject known)
            foreach (var (id, step) in known)
                steps[id] = step is JsonObject s && s["error"] is JsonObject error ? new JsonObject { ["error"] = HiddenError(error) } : new JsonObject();
        var state = new JsonObject();
        foreach (var (key, value) in run.State)
        {
            if (key is "lastError" or "debug" or "vars" or "steps") continue;
            state[key] = value?.DeepClone();
        }
        state["vars"] = new JsonObject();
        state["steps"] = steps;
        if (run.State["lastError"] is JsonObject last) state["lastError"] = HiddenError(last);
        return run with
        {
            Error = HiddenError(run.Error), WaitRef = null, WaitDetail = null, WaitData = null, WaitingFor = HiddenWaiting(run.WaitingFor), DataHidden = true,
            Trigger = null, Input = null, Output = null, State = state,
        };
    }

    /// <summary>A step row without input, output, error text and trace.</summary>
    public static FlowRunStepRecord HideStep(FlowRunStepRecord row) => row with { Input = null, Output = null, Error = HiddenError(row.Error), Trace = null, DataHidden = true };
}

/// <summary>The pure rules of the guards (shared vectors <c>runNeedsPublishGuard</c>).</summary>
public static class FlowGuardRules
{
    /// <summary>The last trigger error of a flow whose event needs a permission the flow does not declare (checked before admission).</summary>
    public static FlowTriggerRefusal EventPermissionRefusal(string permission) => new("forbidden", $"the flow is not granted {permission}");

    /// <summary>
    /// Whether starting a run needs the <c>canPublish</c> guard (spec 19.2): a run of anything that is not the published version as it is. A debug run, the draft and a numbered
    /// version other than the published one do; no version (the published one) and the published number named explicitly do not.
    /// </summary>
    /// <param name="version">Null (the published version), <c>"draft"</c> or a version number.</param>
    public static bool RunNeedsPublishGuard(JsonNode? version, int? publishedVersion, bool debug)
    {
        if (debug) return true;
        if (version == null) return false;
        if (version is JsonValue v && v.TryGetValue<string>(out var text)) return text == "draft";
        return !(version is JsonValue n && n.TryGetValue<double>(out var d) && publishedVersion != null && d == publishedVersion.Value);
    }
}
