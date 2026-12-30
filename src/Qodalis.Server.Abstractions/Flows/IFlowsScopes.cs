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
}
