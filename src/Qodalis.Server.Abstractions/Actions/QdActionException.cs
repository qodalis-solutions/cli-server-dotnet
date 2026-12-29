namespace Qodalis.Server.Abstractions.Actions;

/// <summary>
/// An action failed. <see cref="Code"/> is stable (<c>http_blocked</c>, <c>http_status</c>, <c>http_error</c>);
/// <see cref="Output"/> is what the action had so far (the HTTP answer of an <c>http_status</c>).
/// </summary>
public sealed class QdActionException(string code, string message, object? output = null) : Exception(message)
{
    /// <summary>The stable error code.</summary>
    public string Code { get; } = code;

    /// <summary>What the action had so far, or null.</summary>
    public object? Output { get; } = output;
}
