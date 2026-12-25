namespace Qodalis.Cli.Abstractions.Events;

/// <summary>
/// The audience of an event. As an argument of <c>PublishAsync</c> it can only <b>narrow</b> what the event type's declaration
/// allows: an event reaches a person when the declaration admits them and, if the publisher gave an audience, that audience
/// admits them too (<see cref="UserId"/>, one of <see cref="UserIds"/>, or the holders of <see cref="Permission"/>; with users
/// and a permission, either). For a type declared <c>{ user: true }</c> the publisher's users name who receives it.
/// On an event the bus has stamped, it is the resolved audience: <see cref="Authenticated"/>, <see cref="Internal"/> and the
/// publisher's <see cref="Narrow"/>ing are set by the bus. A resolved audience that names nobody reaches nobody.
/// </summary>
/// <param name="Permission">A permission such as <c>jobs:read</c>.</param>
/// <param name="UserId">A user id.</param>
/// <param name="UserIds">More user ids.</param>
/// <param name="Authenticated">Every signed-in user (set by the bus from the declaration).</param>
/// <param name="Internal">Nobody outside the server's own code (set by the bus).</param>
/// <param name="Narrow">What the publisher narrowed the declaration to (set by the bus).</param>
public sealed record CliEventAudience(
    string? Permission = null,
    string? UserId = null,
    IReadOnlyList<string>? UserIds = null,
    bool Authenticated = false,
    bool Internal = false,
    CliEventNarrowing? Narrow = null)
{
    /// <summary>No narrowing: what a publish without an audience means.</summary>
    public static CliEventAudience Everyone { get; } = new();

    /// <summary>Narrows to the holders of <paramref name="permission"/>.</summary>
    public static CliEventAudience WithPermission(string permission) => new(permission);

    /// <summary>Narrows to (or, for <c>{ user: true }</c> types, names) the user <paramref name="userId"/>.</summary>
    public static CliEventAudience User(string userId) => new(UserId: userId);

    /// <summary>Narrows to (or names) these users.</summary>
    public static CliEventAudience Users(IEnumerable<string> userIds) => new(UserIds: [.. userIds]);

    /// <summary>True when the publisher narrows nothing.</summary>
    public bool IsEveryone => Permission == null && UserId == null && UserIds is not { Count: > 0 } && !Authenticated && !Internal && Narrow == null;

    /// <summary>Every user id named (<see cref="UserId"/> and <see cref="UserIds"/>).</summary>
    public IEnumerable<string> AllUserIds() => (UserId != null ? [UserId] : Enumerable.Empty<string>()).Concat(UserIds ?? []).Distinct(StringComparer.Ordinal);
}

/// <summary>What a publisher narrowed an event type's declaration to: the person must also be one of these users or hold the permission.</summary>
public sealed record CliEventNarrowing(IReadOnlyList<string>? UserIds = null, string? Permission = null);
