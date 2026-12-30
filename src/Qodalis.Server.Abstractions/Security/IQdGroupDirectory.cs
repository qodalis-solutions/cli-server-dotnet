using Qodalis.Server.Security;

namespace Qodalis.Server.Abstractions.Security;

/// <summary>A group of the accounts (the users plugin's), as a plugin that grants permissions to groups sees it.</summary>
public sealed record QdDirectoryGroup(string Name, string? Description, IReadOnlyList<string> Permissions, bool BuiltIn);

/// <summary>A refused change of a group; <see cref="Status"/> is the HTTP status the users plugin's rule maps to (403, 404, 409, ...).</summary>
public sealed class QdGroupDirectoryException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}

/// <summary>
/// The groups of the accounts as another plugin (the admin plugin's setup wizard) may use them: it lists them and adds permissions to one as the
/// signed-in caller, so the users plugin's own rules hold unchanged (the caller must hold what it grants, the <c>admin</c> group cannot be changed).
/// Registered by the users plugin; absent without it.
/// </summary>
public interface IQdGroupDirectory
{
    Task<IReadOnlyList<QdDirectoryGroup>> ListGroupsAsync();

    /// <summary>The group, or null when there is none.</summary>
    Task<QdDirectoryGroup?> GetGroupAsync(string name);

    /// <summary>
    /// Adds <paramref name="permissions"/> to the group's own list (never removes one) as <paramref name="caller"/>. Throws <see cref="QdGroupDirectoryException"/>
    /// when the users plugin refuses it.
    /// </summary>
    Task AddPermissionsAsync(string groupName, IReadOnlyList<string> permissions, QdPrincipal caller);
}
