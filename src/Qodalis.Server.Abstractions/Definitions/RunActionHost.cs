using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Security;

namespace Qodalis.Server.Definitions;

/// <summary>A step type of the flows registry as a job (or a custom action) may run it.</summary>
/// <param name="Group">The step type's group (<c>action</c>, <c>messaging</c>, ...).</param>
public sealed record RunActionCatalogEntry(string Type, string Title, string Group, IReadOnlyList<string> Ports, bool Available, IReadOnlyList<string> RequiredPermissions, JsonObject ConfigSchema, bool Secrets = false);

/// <summary>The secrets a template may read (<c>{{ secrets.x }}</c>) and the function that masks them in text.</summary>
public sealed record RunSecretScope(Func<string, string?> Resolve, Func<string, string> Mask);

/// <summary>How a flow run a job started ended.</summary>
/// <param name="Status">The run's status (<c>completed</c>, <c>failed</c>, <c>cancelled</c>, <c>timed_out</c>; another one when the wait was given up).</param>
/// <param name="ErrorMessage">The run's error message, when it has one.</param>
public sealed record RunFlowOutcome(string Status, string? ErrorMessage);

/// <summary>
/// What the jobs plugin needs of the flows plugin besides validation (<see cref="IRunActionRegistry"/>): start, follow and cancel a flow run, run one action
/// step type once, evaluate an event filter and read the secrets. The flows plugin implements it and puts it in the container; the jobs plugin
/// looks it up when it needs it, so it does not reference the flows plugin and, without flows, the kinds that need it are unavailable.
/// </summary>
public interface IRunActionHost : IRunActionRegistry
{
    /// <summary>Queues a run of a flow as <paramref name="caller"/> and answers its id. The flow's runners are not checked here: saving the job was.</summary>
    /// <param name="openRunnersOnly">The flow's name came from a template (it could not be checked when the job was saved): only a flow that limits nobody may be started.</param>
    Task<string> StartFlowRunAsync(string flow, JsonObject? input, QdPrincipal caller, CancellationToken cancellationToken, bool openRunnersOnly = false);

    /// <summary>Whether the caller may start the flow by hand; null when there is no such flow.</summary>
    Task<bool?> MayRunFlowAsync(QdPrincipal caller, string flow, CancellationToken cancellationToken);

    /// <summary>Waits until the run is finished (or <paramref name="cancellationToken"/> is cancelled) and answers its status.</summary>
    Task<RunFlowOutcome> WaitForFlowRunAsync(QdPrincipal caller, string runId, CancellationToken cancellationToken);

    /// <summary>Asks the run to cancel.</summary>
    Task CancelFlowRunAsync(QdPrincipal caller, string runId, CancellationToken cancellationToken);

    /// <summary>
    /// Runs one action step type once as <paramref name="caller"/>. A failing step throws <see cref="FlowStepException"/> (its code and message); the answer is the step's output.
    /// </summary>
    Task<JsonNode?> RunStepAsync(string type, JsonObject config, QdPrincipal caller, string label, string? runId, CancellationToken cancellationToken);

    /// <summary>Whether the expression of a filter is truthy for <paramref name="context"/>.</summary>
    bool Matches(string expression, JsonNode? context);

    /// <summary>Every step type of the registry (a job lists the actions among them).</summary>
    IReadOnlyList<RunActionCatalogEntry> Catalog();

    /// <summary>The secrets scope of a run; null when there are no secrets.</summary>
    RunSecretScope? SecretScope();
}
