namespace Qodalis.Server.Abstractions;

/// <summary>
/// Marker interface for structured responses. Implemented by QdServerResponse
/// in the Qodalis.Server project to avoid circular dependency.
/// </summary>
public interface ICliStructuredResponse
{
    int ExitCode { get; set; }
}
