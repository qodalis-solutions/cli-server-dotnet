using System.Text.Json.Nodes;
using Qodalis.Server.Security;

namespace Qodalis.Server.Abstractions.Flows;

/// <summary>A refusal of a guard: <see cref="Message"/> is what the caller reads (403 <c>forbidden</c>).</summary>
public sealed record FlowGuardRefusal(string Message);

/// <summary>A problem a guard finds in a flow when it is validated (a warning: the flow still saves).</summary>
public sealed record FlowGuardIssue(string Code, string Message, string? NodeId = null, string? Field = null);

/// <summary>One node of a definition, as a guard reads it.</summary>
public sealed record FlowGuardNode(string Id, string Type, JsonObject Config);

/// <summary>A definition, as a guard reads it: its nodes and the permissions it grants.</summary>
public sealed record FlowGuardDefinition(IReadOnlyList<FlowGuardNode> Nodes, IReadOnlyList<string> Permissions);

/// <summary>
/// What a plugin may check about flows that the flows plugin cannot know: register an implementation in DI (<c>services.AddSingleton&lt;IFlowGuards, MyGuards&gt;()</c>); the
/// flows plugin asks every one. The tasks plugin uses it so a flow that is a member of a private project does not hand that project's tasks to whoever may read runs, or
/// put new behaviour live under a membership someone else granted. A caller that is the system (no account, or the account <c>system</c>) is never guarded.
/// </summary>
public interface IFlowGuards
{
    /// <summary>
    /// Whether <paramref name="caller"/> may read what the runs of <paramref name="flow"/> hold: input, step inputs and outputs, variables, the messages of errors, traces. False
    /// hides all of it in every answer (routes, tools, commands) and the answer says <c>dataHidden: true</c>; status, times, step names and error codes stay. One guard saying
    /// no is enough, a guard that throws hides too, and <c>flows:admin</c> does not bypass it.
    /// </summary>
    Task<bool> CanSeeRunDataAsync(QdPrincipal caller, FlowIdentity flow, CancellationToken cancellationToken = default) => Task.FromResult(true);

    /// <summary>True when what the runs of <paramref name="flow"/> hold may be hidden from someone (the events of its runs then carry no error messages).</summary>
    Task<bool> RestrictsRunDataAsync(FlowIdentity flow, CancellationToken cancellationToken = default) => Task.FromResult(false);

    /// <summary>
    /// Whether <paramref name="caller"/> may put a new version of <paramref name="flow"/> live: publish it, enable it, run its draft. A refusal answers 403 <c>forbidden</c>:
    /// the flow acts with memberships someone else granted, so a person who cannot do what the flow does there may not change it. A guard that throws refuses.
    /// </summary>
    Task<FlowGuardRefusal?> CanPublishAsync(QdPrincipal caller, FlowIdentity flow, IReadOnlyList<string> permissions, CancellationToken cancellationToken = default) => Task.FromResult<FlowGuardRefusal?>(null);

    /// <summary>Warnings for a definition: <paramref name="flow"/> is null while it is being created, and its id is null for a flow that is not saved yet.</summary>
    Task<IReadOnlyList<FlowGuardIssue>> ValidateAsync(FlowIdentity? flow, FlowGuardDefinition definition, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<FlowGuardIssue>>([]);
}

/// <summary>What a wait says of itself (<c>waitingFor.data</c>): the awaited event type and its <c>match</c>.</summary>
public sealed record FlowWaitInfo(string? Type, JsonObject? Match);

/// <summary>
/// The part of the flows plugin that the tasks plugin uses (the flows plugin registers it in DI): the names of flows, for the members of a project and for who did what, and the end
/// of the waits of a flow that lost its place in a project.
/// </summary>
public interface IFlowsNames
{
    /// <summary>The names of the flows with these ids (a flow that does not exist is left out).</summary>
    Task<IReadOnlyDictionary<string, string>> NamesAsync(IReadOnlyCollection<string> ids, CancellationToken cancellationToken = default);

    /// <summary>
    /// Ends the parked event waits of steps of <paramref name="stepType"/> in runs of the flow (the flow lost its place in a project): each such run's step fails with
    /// <paramref name="error"/>. <paramref name="filter"/> judges a wait by what it says of itself; without it all of the flow's waits end. Answers how many ended.
    /// </summary>
    Task<int> FailEventWaitsAsync(string flowId, string stepType, FlowStepErrorInfo error, Func<FlowWaitInfo, bool>? filter = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Completes when the flows plugin can answer <see cref="NamesAsync"/> truthfully: its store is opened and migrated. Throws when the store cannot be opened, and may never
    /// complete while it is not ready: a caller that must not act on a missing answer (the tasks plugin pruning memberships of flows that no longer exist) waits for it, with a limit,
    /// before it asks which ids exist.
    /// </summary>
    Task WhenReadyAsync(CancellationToken cancellationToken = default);
}
