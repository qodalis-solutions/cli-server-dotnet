namespace Qodalis.Cli.Security;

/// <summary>
/// The ambient caller of code that runs outside an HTTP request: a flow or a runtime job that runs commands <em>as</em>
/// a user. <see cref="Begin"/> sets it for the code that runs inside the scope (it flows across <c>await</c>s and into
/// the tasks that code starts, and never into another logical flow); <c>GetCliPrincipal()</c> falls back to it when
/// there is no <c>HttpContext</c>, so commands see the caller they would see in a request. A request's own principal
/// always wins over an outer scope.
/// </summary>
public static class CliCallerScope
{
    private static readonly AsyncLocal<CliPrincipal?> Ambient = new();

    /// <summary>The caller of the enclosing <see cref="Begin"/> scope, or null outside one.</summary>
    public static CliPrincipal? Current => Ambient.Value;

    /// <summary>
    /// Makes <paramref name="principal"/> the ambient caller until the result is disposed, which restores the previous
    /// one (scopes nest).
    /// </summary>
    public static IDisposable Begin(CliPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(principal);
        var previous = Ambient.Value;
        Ambient.Value = principal;
        return new Scope(previous);
    }

    private sealed class Scope(CliPrincipal? previous) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) Ambient.Value = previous;
        }
    }
}
