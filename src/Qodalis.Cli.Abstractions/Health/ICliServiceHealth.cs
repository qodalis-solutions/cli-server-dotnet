namespace Qodalis.Cli.Abstractions.Health;

/// <summary>The states of an outside service (<see cref="CliServiceStatus.State"/>).</summary>
public static class CliServiceStates
{
    /// <summary>The last report was a success.</summary>
    public const string Ok = "ok";

    /// <summary>The last report was a failure.</summary>
    public const string Failing = "failing";

    /// <summary>Nothing was reported yet.</summary>
    public const string Unknown = "unknown";
}

/// <summary>
/// The state of one outside service (mail, Telegram, push, a store, ...) the host depends on
/// (<c>GET /api/v1/qcli/status/services</c>).
/// </summary>
public sealed class CliServiceStatus
{
    /// <summary>The service's id.</summary>
    public required string Id { get; init; }

    /// <summary>The service's display name.</summary>
    public required string Name { get; init; }

    /// <summary>What the service is used for.</summary>
    public string? Description { get; init; }

    /// <summary><see cref="CliServiceStates.Ok"/>, <see cref="CliServiceStates.Failing"/> or <see cref="CliServiceStates.Unknown"/>.</summary>
    public required string State { get; init; }

    /// <summary>When the entry entered its current state (UTC): its first report for <c>ok</c> or <c>failing</c>, the time it was registered for <c>unknown</c>; a repeated report of the same state does not move it.</summary>
    public DateTimeOffset? Since { get; init; }

    /// <summary>When the last success was reported (UTC).</summary>
    public DateTimeOffset? LastOkAt { get; init; }

    /// <summary>When the last failure was reported (UTC).</summary>
    public DateTimeOffset? LastFailureAt { get; init; }

    /// <summary>The last failure's error, cut to <see cref="ICliServiceHealth.MaxErrorLength"/> characters.</summary>
    public string? LastError { get; init; }

    /// <summary>The failures reported since the last success.</summary>
    public int FailuresInRow { get; init; }

    /// <summary>The reports (successes and failures) of the last 24 hours, counted in hourly buckets.</summary>
    public int Checks24h { get; init; }

    /// <summary>The failures of the last 24 hours, counted in hourly buckets.</summary>
    public int Failures24h { get; init; }
}

/// <summary>
/// The registry of the outside services the host depends on. In memory, per process, thread-safe. A failing service
/// shows on the Console's overview and in "needs attention".
/// </summary>
public interface ICliServiceHealth
{
    /// <summary>The longest <c>lastError</c> kept.</summary>
    const int MaxErrorLength = 500;

    /// <summary>
    /// Registers a service so it is listed (state <c>unknown</c>) before its first report; registering an id again
    /// updates its name and description and keeps its state. Reporting an unknown id registers it with name = id.
    /// </summary>
    void Register(string id, string name, string? description = null);

    /// <summary>
    /// Removes a service from the list: an entry does not outlive what it describes (contract 38). Late reports for the id are ignored until it is registered again.
    /// </summary>
    void Unregister(string id) { }

    /// <summary>Reports that the service worked.</summary>
    void ReportOk(string id);

    /// <summary>Reports that the service failed.</summary>
    /// <param name="id">The service's id.</param>
    /// <param name="error">What went wrong (cut to <see cref="MaxErrorLength"/> characters).</param>
    void ReportFailure(string id, string error);

    /// <summary>The state of every service: failing first, then by name.</summary>
    IReadOnlyList<CliServiceStatus> GetAll();
}
