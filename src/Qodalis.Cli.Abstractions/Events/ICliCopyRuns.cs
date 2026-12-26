namespace Qodalis.Cli.Abstractions.Events;

/// <summary>
/// What this copy runs of a plugin's background work, for its heartbeat (contract 29.1). A plugin registers one in DI (<c>services.AddSingleton&lt;ICliCopyRuns&gt;(...)</c>); each
/// property is read on every heartbeat: <c>true</c> this copy runs it, <c>false</c> the plugin is mounted but does not run it here, <c>null</c> the plugin has nothing of that kind.
/// </summary>
public interface ICliCopyRuns
{
    /// <summary>The jobs scheduler.</summary>
    bool? Jobs => null;

    /// <summary>The flows worker.</summary>
    bool? Flows => null;

    /// <summary>The relay of the event outbox.</summary>
    bool? Outbox => null;
}

/// <summary>
/// A plugin that finishes starting after its hosted service returned says so with this: <c>GET /status/ready</c> answers 503 until every <see cref="Ready"/> completed, and
/// keeps answering 503 when one faulted.
/// </summary>
public interface ICliReadyProbe
{
    /// <summary>Completes when the plugin is started; faults when it could not.</summary>
    Task Ready { get; }
}
