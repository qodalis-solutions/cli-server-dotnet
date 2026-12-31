using System.Text.Json.Nodes;

namespace Qodalis.Server.Abstractions.Flows;

/// <summary>Who asks the flows plugin for something on a person's behalf: their id and name, and what they may do (the flows plugin checks its own permissions and those of a flow's steps against it).</summary>
public sealed class FlowsPortCaller
{
    public string? UserId { get; init; }
    public string? UserName { get; init; }
    public required Func<string, bool> Can { get; init; }

    /// <summary>The system: may do everything (what a plugin does on its own account, never for a person's request).</summary>
    public static FlowsPortCaller System { get; } = new() { UserId = "system", UserName = "system", Can = _ => true };
}

/// <summary>A refusal of the flows plugin (<c>name_taken</c>, <c>permission_escalation</c>, <c>forbidden</c>, <c>not_found</c>, <c>flow_busy</c>, <c>invalid_definition</c>, ...) as the status and code the API gives it.</summary>
public sealed class FlowsPortException(int status, string code, string message, JsonObject? details = null) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;

    /// <summary>The members besides <c>error</c> and <c>message</c> of the API's answer (for example <c>issues</c>).</summary>
    public JsonObject? Details { get; } = details;
}

/// <summary>
/// What a plugin that makes flows from recipes (the site plugin: "a button that starts a flow") asks of the flows plugin, without referencing it: resolve it from DI
/// (<c>GetService&lt;IFlowsRecipes&gt;()</c>, null without the flows plugin). Every flow is answered as the JSON the flows API gives (<c>id</c>, <c>name</c>, <c>title</c>, <c>enabled</c>,
/// <c>publishedVersion</c>, <c>hasDraftChanges</c>, <c>draftRevision</c>, <c>trigger</c>, <c>scope</c>, <c>recipe</c> while the draft is what the recipe made, <c>lastRun</c>). A refusal throws <see cref="FlowsPortException"/>.
/// </summary>
public interface IFlowsRecipes
{
    /// <summary>A flow by its id or name; needs <c>flows:read</c>. 404 <c>not_found</c> when there is none.</summary>
    Task<JsonObject> GetAsync(FlowsPortCaller caller, string idOrName, CancellationToken cancellationToken = default);

    /// <summary>The flows of a scope, a page of them as <c>{ items, total }</c>, as the system (the caller of the plugin decides what to show of them).</summary>
    Task<JsonObject> ListScopeRowsAsync(string plugin, string id, int page, int size, CancellationToken cancellationToken = default);

    /// <summary>The enabled flows, of any scope, that start on an event type, as rows (the flows of a thing that goes away: nothing enabled may be left pointing at it). Read as the system.</summary>
    Task<JsonObject> ListEnabledOnEventAsync(string eventType, CancellationToken cancellationToken = default);

    /// <summary>Makes a flow from a definition with the marker of the recipe it was made from; needs <c>flows:edit</c>. Answers the flow.</summary>
    Task<JsonObject> CreateAsync(FlowsPortCaller caller, string name, string title, string description, JsonObject definition, string recipe, JsonObject recipeParams, CancellationToken cancellationToken = default);

    /// <summary>Saves the draft of a flow with a new marker (the draft revision is the one the caller loaded); needs <c>flows:edit</c>.</summary>
    Task<JsonObject> SaveDraftAsync(FlowsPortCaller caller, string idOrName, string title, JsonObject definition, int expectedRevision, string recipe, JsonObject recipeParams, CancellationToken cancellationToken = default);

    /// <summary>Publishes the draft; needs <c>flows:publish</c> and every permission the definition declares.</summary>
    Task PublishAsync(FlowsPortCaller caller, string idOrName, CancellationToken cancellationToken = default);

    /// <summary>Switches a flow on or off; needs <c>flows:publish</c>.</summary>
    Task SetEnabledAsync(FlowsPortCaller caller, string idOrName, bool enabled, CancellationToken cancellationToken = default);

    /// <summary>Deletes a flow (with <paramref name="force"/>, also when it has unfinished runs); needs <c>flows:edit</c>.</summary>
    Task RemoveAsync(FlowsPortCaller caller, string idOrName, bool force, CancellationToken cancellationToken = default);

    /// <summary>Starts a test run of the published version: the input carries <c>test: true</c>, the overlap limit is not applied; needs <c>flows:run</c>. Answers the run's id.</summary>
    Task<string> StartTestRunAsync(FlowsPortCaller caller, string idOrName, JsonObject input, CancellationToken cancellationToken = default);

    /// <summary>How many runs the flow started since <paramref name="from"/> (an ISO time).</summary>
    Task<int> RunCountSinceAsync(string flowId, string from, CancellationToken cancellationToken = default);

    /// <summary>The error of a failed run as <c>{ code, message, nodeId? }</c> (null when it has none or is unknown), read as the system.</summary>
    Task<JsonObject?> RunErrorAsync(string runId, CancellationToken cancellationToken = default);

    /// <summary>Whether the HTTP step may call this address now: null, or why not (an <c>https</c> address whose host the plugin setting <c>httpAllowedHosts</c> lets through). The step checks again when it runs.</summary>
    string? CheckHttpTarget(string url);

    /// <summary>Whether a step type exists and is available on this server.</summary>
    bool StepAvailable(string type);
}
