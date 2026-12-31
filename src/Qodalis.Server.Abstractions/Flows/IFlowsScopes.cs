namespace Qodalis.Server.Abstractions.Flows;

/// <summary>
/// What a plugin asks of the flows plugin about the flows that belong to its things (a flow's <c>scope</c> is <c>{ plugin, id }</c>), without referencing it: resolve it
/// from DI (<c>GetService&lt;IFlowsScopes&gt;()</c>, null without the flows plugin).
/// </summary>
public interface IFlowsScopes
{
    /// <summary>
    /// Disables every enabled flow of the scope (what a plugin does when the thing the flows belong to is deleted); the flows stay, so they can be read, moved or enabled again by
    /// hand. A flow a definition source switches by its file is left alone. <paramref name="by"/> names who asked. Answers how many flows were disabled.
    /// </summary>
    Task<int> DisableScopeAsync(string plugin, string id, string by, CancellationToken cancellationToken = default);

    /// <summary>
    /// The flows of a scope as <c>{ items: [{ name, title, enabled, publishedVersion }], total }</c>, one page (<paramref name="page"/> from 1, <paramref name="size"/> 1 to 100), for the caller
    /// <paramref name="can"/> (a caller without <c>flows:read</c> is refused with the flows plugin's 403 error). The default answers null: this flows plugin cannot list.
    /// </summary>
    Task<System.Text.Json.Nodes.JsonObject?> ListScopeAsync(string plugin, string id, string? userId, string? userName, Func<string, bool> can, int page, int size, CancellationToken cancellationToken = default) =>
        Task.FromResult<System.Text.Json.Nodes.JsonObject?>(null);

    /// <summary>
    /// What a flow belongs to, as <c>(plugin, id)</c>: a step of a plugin keeps a flow scoped to its thing inside it. With <paramref name="version"/> above 0 the scope is the one that published
    /// version declares (the draft may have been changed since), else the flow's own. Null: the flow has no scope, is unknown, or this flows plugin cannot say (the default).
    /// </summary>
    Task<(string Plugin, string Id)?> ScopeOfAsync(string flowIdOrName, int version = 0, CancellationToken cancellationToken = default) =>
        Task.FromResult<(string Plugin, string Id)?>(null);
}
