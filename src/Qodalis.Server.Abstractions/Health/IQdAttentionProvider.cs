namespace Qodalis.Server.Abstractions.Health;

/// <summary>The levels of an attention item.</summary>
public static class QdAttentionLevels
{
    /// <summary>Something is broken.</summary>
    public const string Error = "error";

    /// <summary>Something needs a look.</summary>
    public const string Warning = "warning";
}

/// <summary>One entry of "needs attention" (<c>GET /api/v1/qd/attention</c>, the <c>attention</c> command).</summary>
public sealed class QdAttentionItem
{
    /// <summary>A stable id (the same thing keeps the same id between calls).</summary>
    public required string Id { get; init; }

    /// <summary><see cref="QdAttentionLevels.Error"/> or <see cref="QdAttentionLevels.Warning"/>.</summary>
    public required string Level { get; init; }

    /// <summary>What needs attention.</summary>
    public required string Title { get; init; }

    /// <summary>More about it.</summary>
    public string? Detail { get; init; }

    /// <summary>How many (failed runs, ...).</summary>
    public int? Count { get; init; }

    /// <summary>When it happened (UTC).</summary>
    public DateTimeOffset? Time { get; init; }

    /// <summary>A link the client may open: a Console path starting with <c>/</c> or an absolute URL.</summary>
    public string? Path { get; init; }

    /// <summary>The contributor's name; the aggregator fills it with the provider's <see cref="IQdAttentionProvider.Source"/> when empty.</summary>
    public string? Source { get; init; }
}

/// <summary>
/// A contributor to "needs attention". Register any number in DI (<c>services.AddSingleton&lt;IQdAttentionProvider, T&gt;()</c>).
/// A provider that throws or takes over 5 seconds is skipped and listed as one warning.
/// </summary>
public interface IQdAttentionProvider
{
    /// <summary>The contributor's name (the items' <c>source</c>); the type's name by default.</summary>
    string Source => GetType().Name;

    /// <summary>The items now.</summary>
    Task<IReadOnlyList<QdAttentionItem>> GetAsync(CancellationToken cancellationToken);
}
