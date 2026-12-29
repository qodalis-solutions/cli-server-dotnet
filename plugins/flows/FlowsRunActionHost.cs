using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Definitions;
using Qodalis.Server.Security;

namespace Qodalis.Server.Plugin.Flows;

/// <summary>
/// What the jobs plugin (and custom actions) use of this plugin, through the seam of the abstractions (<see cref="IRunActionHost"/>): the step registry for the
/// validation of a run, flow runs to start and follow, one action step to run once, event filters and secrets. The jobs plugin does not reference this one.
/// </summary>
internal sealed class FlowsRunActionHost(FlowsService flows, FlowStepRegistry registry, FlowSecretResolver secrets) : IRunActionHost
{
    /// <summary>A job that waits follows its run for at most as long as a run may last.</summary>
    private static readonly TimeSpan WaitLimit = TimeSpan.FromHours(24);

    public RunActionKind? Kind(string type) =>
        flows.StepKind(type) is { } k ? new RunActionKind(type, k.Title, k.Available, k.Ports, k.RequiredPermissions, k.ConfigSchema) : null;

    public IReadOnlyList<RunActionConfigIssue> CheckConfig(string type, JsonObject config) =>
        [.. flows.CheckStepConfig(type, config).Select(p => new RunActionConfigIssue(p.Field, p.Message))];

    public string? CheckExpression(string expression) => flows.CheckExpression(expression);

    public Task<string> StartFlowRunAsync(string flow, JsonObject? input, QdPrincipal caller, CancellationToken cancellationToken, bool openRunnersOnly = false) =>
        flows.StartRunAsync(flow, new FlowRunRequest { Input = input?.DeepClone() }, caller, checkedAtSave: true, ct: cancellationToken, openRunnersOnly: openRunnersOnly);

    public Task<bool?> MayRunFlowAsync(QdPrincipal caller, string flow, CancellationToken cancellationToken) => flows.MayRunAsync(caller, flow, cancellationToken);

    public async Task<RunFlowOutcome> WaitForFlowRunAsync(QdPrincipal caller, string runId, CancellationToken cancellationToken)
    {
        var run = await flows.WaitForRunAsync(caller, runId, new FlowWaitOptions { Timeout = WaitLimit, Poll = TimeSpan.FromMilliseconds(100) }, cancellationToken);
        return new RunFlowOutcome(run.Status, run.Error?["message"] is JsonValue m && m.TryGetValue<string>(out var text) ? text : null);
    }

    public Task CancelFlowRunAsync(QdPrincipal caller, string runId, CancellationToken cancellationToken) => flows.CancelAsync(caller, runId, cancellationToken);

    public Task<JsonNode?> RunStepAsync(string type, JsonObject config, QdPrincipal caller, string label, string? runId, CancellationToken cancellationToken) =>
        flows.RunStepAsync(type, config, caller, new FlowStepRunOptions { Label = label, RunId = runId }, cancellationToken);

    public bool Matches(string expression, JsonNode? context) => flows.Matches(expression, context);

    public IReadOnlyList<RunActionCatalogEntry> Catalog() =>
        [.. registry.Catalog().Select(e => new RunActionCatalogEntry(e.Type, e.Title, e.Group, e.Ports, e.Available, e.RequiredPermissions, e.ConfigSchema, e.Secrets == true))];

    public RunSecretScope? SecretScope()
    {
        var masker = new SecretMasker();
        var read = masker.Reader(secrets);
        return new RunSecretScope(read, masker.Text);
    }
}
