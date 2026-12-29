namespace Qodalis.Server.Abstractions.Flows;

/// <summary>
/// What the flows plugin asks the users of a server for the tasks for people (contract section 7c), without referencing the users plugin: that plugin
/// registers an implementation in DI (<c>services.AddSingleton&lt;IFlowTaskDirectory, ...&gt;()</c>). Without one only a <c>permission</c> actor can match, and a task's
/// notification goes by the permission <c>flows:tasks</c>.
/// </summary>
public interface IFlowTaskDirectory
{
    /// <summary>The groups (roles) of an account, by id or name; none for an account that is not there.</summary>
    Task<IReadOnlyList<string>> GroupsOfAsync(string userIdOrName, CancellationToken cancellationToken = default);

    /// <summary>The ids of the enabled accounts named in <paramref name="users"/> (ids or names) or members of <paramref name="groups"/>, as of now.</summary>
    Task<IReadOnlyList<string>> ResolvePeopleAsync(IReadOnlyList<string> users, IReadOnlyList<string> groups, CancellationToken cancellationToken = default);
}
