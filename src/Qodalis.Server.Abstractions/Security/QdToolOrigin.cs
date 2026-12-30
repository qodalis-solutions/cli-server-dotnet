namespace Qodalis.Server.Security;

/// <summary>Where a tool call comes from when it is not a person's own request: the assistant passes <c>new("ai", conversationId)</c>.</summary>
/// <param name="Kind">What made the call (<c>ai</c>).</param>
/// <param name="Id">Which one (the conversation), when there is one.</param>
public sealed record QdToolOrigin(string Kind, string? Id = null);

/// <summary>
/// The origin of the tool call that is running: the ambient caller's (<see cref="QdPrincipal.Origin"/>), else the one set with
/// <see cref="Begin"/> for a call that runs with no caller at all (the assistant on a server nobody signs in to). The audit store
/// copies it into every entry written during the call as <c>metadata.via</c> and <c>metadata.viaId</c>.
/// </summary>
public static class QdToolOriginScope
{
    private static readonly AsyncLocal<QdToolOrigin?> Ambient = new();

    /// <summary>The origin of the running tool call, or null outside one.</summary>
    public static QdToolOrigin? Current => QdCallerScope.Current?.Origin ?? Ambient.Value;

    /// <summary>Makes <paramref name="origin"/> the origin of the running call until the result is disposed (scopes nest).</summary>
    public static IDisposable Begin(QdToolOrigin origin)
    {
        ArgumentNullException.ThrowIfNull(origin);
        var previous = Ambient.Value;
        Ambient.Value = origin;
        return new Scope(previous);
    }

    private sealed class Scope(QdToolOrigin? previous) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) Ambient.Value = previous;
        }
    }
}
