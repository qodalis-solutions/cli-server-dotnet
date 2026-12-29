namespace Qodalis.Server.Abstractions.Jobs;

/// <summary>
/// Records the details and outcome of a single job execution.
/// </summary>
public class JobExecution
{
    /// <summary>Gets or sets the unique execution identifier.</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];

    /// <summary>Gets or sets the identifier of the job that was executed.</summary>
    public required string JobId { get; set; }

    /// <summary>Gets or sets the display name of the job.</summary>
    public required string JobName { get; set; }

    /// <summary>Gets or sets the current status of this execution.</summary>
    public JobExecutionStatus Status { get; set; } = JobExecutionStatus.Running;

    /// <summary>Gets or sets when the execution started (UTC).</summary>
    public DateTime StartedAt { get; set; } = DateTime.UtcNow;

    /// <summary>Gets or sets when the execution completed (UTC), if finished.</summary>
    public DateTime? CompletedAt { get; set; }

    /// <summary>Gets or sets the execution duration in milliseconds.</summary>
    public long? Duration { get; set; }

    /// <summary>Gets or sets the error message if the execution failed.</summary>
    public string? Error { get; set; }

    /// <summary>
    /// Gets or sets the log entries recorded during execution. A store may leave them out of lists (see
    /// <see cref="JobExecutionQuery.IncludeLogs"/>); read one run with <c>GetExecutionAsync</c> for its logs.
    /// </summary>
    public List<JobLogEntry> Logs { get; set; } = [];

    /// <summary>
    /// How many log entries the execution has when a list left <see cref="Logs"/> out; <c>null</c> when
    /// <see cref="Logs"/> is complete. <see cref="LogEntryCount"/> reads either.
    /// </summary>
    public int? LogCount { get; set; }

    /// <summary>The number of log entries: <see cref="LogCount"/> when the logs were left out, else <see cref="Logs"/>' count.</summary>
    public int LogEntryCount => LogCount ?? Logs.Count;

    /// <summary>Gets or sets the retry attempt number (0 for the initial attempt).</summary>
    public int RetryAttempt { get; set; } = 0;

    /// <summary>
    /// The host's own values for this execution, e.g. <c>items</c> and <c>changed</c> counts or the record it worked
    /// on: set by the job (<see cref="IQdJobExecutionContext.Properties"/>), saved with the execution and returned by
    /// the jobs API. Values must serialize to JSON; a run whose values do not is saved without them. Read back from a
    /// database store, the values are <see cref="System.Text.Json.JsonElement"/>s (the in-memory store keeps the
    /// objects), so read them as JSON (<c>((JsonElement)value).GetInt32()</c>) or through the API.
    /// </summary>
    public Dictionary<string, object?> Properties { get; set; } = [];
}

/// <summary>How a run status is written on the wire (<c>running</c>, <c>completed</c>, <c>failed</c>, <c>cancelled</c>, <c>timed_out</c>) and read back.</summary>
public static class JobExecutionStatusNames
{
    /// <summary>The wire value of a status: its lower-cased name, <c>timed_out</c> for <see cref="JobExecutionStatus.TimedOut"/>.</summary>
    public static string ToWire(this JobExecutionStatus status) =>
        status == JobExecutionStatus.TimedOut ? "timed_out" : status.ToString().ToLowerInvariant();

    /// <summary>Reads a status given as the wire value or as the enum name, so <c>timed_out</c> and <c>timedout</c> both mean <see cref="JobExecutionStatus.TimedOut"/>.</summary>
    public static bool TryParse(string? value, out JobExecutionStatus status)
    {
        status = default;
        if (string.IsNullOrWhiteSpace(value)) return false;
        // by name only: Enum.TryParse would also read numbers and comma lists ("failed,completed")
        var wanted = value.Trim().Replace("_", "");
        foreach (var name in Enum.GetNames<JobExecutionStatus>())
            if (string.Equals(name, wanted, StringComparison.OrdinalIgnoreCase))
            {
                status = Enum.Parse<JobExecutionStatus>(name);
                return true;
            }
        return false;
    }
}

/// <summary>
/// The status of a job execution.
/// </summary>
public enum JobExecutionStatus
{
    /// <summary>The job is currently running.</summary>
    Running,
    /// <summary>The job completed successfully.</summary>
    Completed,
    /// <summary>The job failed with an error.</summary>
    Failed,
    /// <summary>The job was cancelled before completion.</summary>
    Cancelled,
    /// <summary>The job exceeded its timeout and was terminated.</summary>
    TimedOut,
}
