namespace Qodalis.Server.Abstractions.Tasks;

/// <summary>One entry of a person's My work.</summary>
public sealed record MyWorkItem(string Kind, string Id, string Title, string Subtitle, string Url, string? DueAt, string? Priority, string State, string Source, string CreatedAt);

/// <summary>Who a My work provider answers for.</summary>
public sealed class MyWorkUser
{
    public string? UserId { get; init; }
    public string? UserName { get; init; }
    public IReadOnlyList<string>? Permissions { get; init; }

    /// <summary>Whether the person holds a permission.</summary>
    public Func<string, bool> Can { get; init; } = _ => false;
}

/// <summary>
/// What another plugin registers with <see cref="ITasksMyWork"/> (the flows plugin: kind <c>approval</c>). <see cref="ListAsync"/> answers at most <c>limit</c> items of the asked
/// kinds, most urgent first; <see cref="CountAsync"/> the number of items per kind. A provider that fails or takes more than 2 seconds is left out of the answer and named in
/// <c>unavailable</c>.
/// </summary>
public interface IMyWorkProvider
{
    string Source { get; }

    IReadOnlyList<string> Kinds { get; }

    /// <summary>Event types that change the provider's counts: the tasks plugin drops its cached My work counts when one is published.</summary>
    IReadOnlyList<string> InvalidateOn => [];

    Task<IReadOnlyList<MyWorkItem>> ListAsync(MyWorkUser user, IReadOnlyList<string> kinds, int limit);

    Task<IReadOnlyDictionary<string, int>> CountAsync(MyWorkUser user);
}

/// <summary>The part of the tasks plugin that other plugins use (the tasks plugin registers it in DI): the My work registry.</summary>
public interface ITasksMyWork
{
    /// <summary>Registers a provider; the result removes it. A source or a kind in use, or a kind of the tasks plugin, throws.</summary>
    IDisposable Register(IMyWorkProvider provider);
}
