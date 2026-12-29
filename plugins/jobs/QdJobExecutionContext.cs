using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Jobs;

namespace Qodalis.Server.Plugin.Jobs;

/// <summary>
/// Default execution context provided to a job during execution.
/// </summary>
internal class QdJobExecutionContext : IQdJobExecutionContext
{
    public QdJobExecutionContext(QdJobLogger logger, IServiceProvider services, string? executionId = null, int retryAttempt = 0, JsonObject? paramValues = null)
    {
        Params = paramValues;
        Logger = logger;
        Services = services;
        ExecutionId = executionId;
        RetryAttempt = retryAttempt;
    }

    /// <inheritdoc />
    public string? ExecutionId { get; }

    /// <inheritdoc />
    public JsonObject? Params { get; }

    /// <inheritdoc />
    public int RetryAttempt { get; }

    /// <inheritdoc />
    public IQdJobLogger Logger { get; }

    /// <inheritdoc />
    public IServiceProvider Services { get; }

    /// <inheritdoc />
    public IDictionary<string, object?> Properties { get; } = new Dictionary<string, object?>();

    /// <summary>Whether the job asked to leave this run out of the history.</summary>
    public bool Discarded { get; private set; }

    /// <inheritdoc />
    public void Discard() => Discarded = true;
}
