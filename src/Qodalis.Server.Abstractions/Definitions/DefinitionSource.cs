using System.Text.RegularExpressions;

namespace Qodalis.Server.Definitions;

/// <summary>Who owns the definitions of a source (contract <c>2026-12-20-report-definition-sources-design.md</c>, section 4).</summary>
public enum DefinitionMode
{
    /// <summary>The source owns its definitions: they follow it, are read-only elsewhere and go away with it.</summary>
    Code,

    /// <summary>The definitions are imported once as ordinary ones; an existing key is never touched.</summary>
    Seed,
}

/// <summary>What a source gets to load with.</summary>
public sealed class DefinitionLoadContext
{
    /// <summary>A warning for the log (never null).</summary>
    public Action<string> Warn { get; init; } = static _ => { };

    public Action<string> Info { get; init; } = static _ => { };

    /// <summary>The plugin's own state folder, when the host has one.</summary>
    public string? StateDir { get; init; }
}

/// <summary>
/// A source of definitions that knows nothing about what a definition is: <see cref="LoadAsync"/> returns the whole set each time (text, an object,
/// ...) and <see cref="Watch"/> optionally signals a change. <typeparamref name="TItem"/> is what the plugin reads from it.
/// </summary>
public interface IDefinitionSource<TItem>
{
    /// <summary><c>^[a-z0-9][a-z0-9._-]{0,63}$</c>, unique per server.</summary>
    string Id { get; }

    string? Title => null;

    DefinitionMode Mode => DefinitionMode.Code;

    /// <summary><c>files</c>, <c>directory</c>, <c>embedded</c>, <c>custom</c>, ... (shown by the API).</summary>
    string Kind => "custom";

    /// <summary>Whether a failing load at startup stops the server.</summary>
    bool FailOnError => true;

    Task<IReadOnlyList<TItem>> LoadAsync(DefinitionLoadContext context, CancellationToken cancellationToken);

    /// <summary>Starts watching: <paramref name="onChange"/> is called (on any thread, any number of times) when the source may have changed. Dispose the result to stop. Null: no change signal.</summary>
    IDisposable? Watch(Action onChange) => null;
}

/// <summary>A source made of delegates: a code source, or a host's own.</summary>
public sealed class DelegateDefinitionSource<TItem>(
    string id,
    Func<DefinitionLoadContext, CancellationToken, Task<IReadOnlyList<TItem>>> load,
    Func<Action, IDisposable?>? watch = null,
    string? title = null,
    DefinitionMode mode = DefinitionMode.Code,
    string kind = "custom",
    bool failOnError = true) : IDefinitionSource<TItem>
{
    public string Id => id;
    public string? Title => title;
    public DefinitionMode Mode => mode;
    public string Kind => kind;
    public bool FailOnError => failOnError;
    public Task<IReadOnlyList<TItem>> LoadAsync(DefinitionLoadContext context, CancellationToken cancellationToken) => load(context, cancellationToken);
    public IDisposable? Watch(Action onChange) => watch?.Invoke(onChange);
}

/// <summary>A fault in a source's content: <see cref="Detail"/> names the file or key, <see cref="Path"/> is inside the definition.</summary>
public sealed class DefinitionSourceException : Exception
{
    public DefinitionSourceException(string? detail, string? path, string reason, Exception? inner = null)
        : base(string.Join(": ", new[] { detail, path, reason }.Where(p => !string.IsNullOrEmpty(p))), inner)
    {
        Detail = detail ?? "";
        Path = path ?? "";
        Reason = reason;
    }

    public string Detail { get; }
    public string Path { get; }
    public string Reason { get; }
}

/// <summary>A failed reload, answered by <see cref="DefinitionSourceSync{TItem, T}.ReloadAsync"/> (the previous set stays).</summary>
public sealed class DefinitionReloadException(string message, string source) : Exception(message)
{
    public new string Source { get; } = source;
}

public sealed class DefinitionSourceNotFoundException(string source) : Exception($"the definition source \"{source}\" does not exist")
{
    public new string Source { get; } = source;
}

/// <summary>What a source looks like from outside.</summary>
public sealed record DefinitionSourceState(string Id, string Title, string Kind, DefinitionMode Mode, int Count, DateTimeOffset? LastLoadedAt, string? Error)
{
    public bool Reloadable => true;
}

/// <summary>A failed source: its id, title, message and when it failed.</summary>
public sealed record DefinitionSourceFault(string Source, string Title, string Message, DateTimeOffset At);

/// <summary>A definition resolved from an item: <see cref="Key"/> is its identity (a flow name), <see cref="Hash"/> its content.</summary>
public sealed record ResolvedDefinition<T>(string Key, string Hash, T Value, string? Detail = null);

public sealed class DefinitionDiff<T>
{
    /// <summary>Every definition of the load.</summary>
    public required IReadOnlyList<ResolvedDefinition<T>> All { get; init; }

    public required IReadOnlyList<ResolvedDefinition<T>> Added { get; init; }
    public required IReadOnlyList<ResolvedDefinition<T>> Changed { get; init; }

    /// <summary>The ones of the previous load that are no longer there.</summary>
    public required IReadOnlyList<ResolvedDefinition<T>> Removed { get; init; }

    public required int Unchanged { get; init; }
}

public static partial class DefinitionSourceIds
{
    public const int DebounceMilliseconds = 500;

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]{0,63}$")]
    public static partial Regex Pattern();

    /// <summary><c>^[a-z0-9][a-z0-9._-]{0,63}$</c> out of any text (<c>@scope/pkg</c> is <c>scope-pkg</c>); <c>source</c> when nothing is left.</summary>
    public static string Sanitize(string text)
    {
        var id = Regex.Replace(text.ToLowerInvariant(), "[^a-z0-9._-]+", "-").TrimStart('-', '.', '_');
        if (id.Length > 64) id = id[..64];
        return Pattern().IsMatch(id) ? id : "source";
    }
}
