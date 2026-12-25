using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Security;

namespace Qodalis.Cli.Events;

/// <summary>This server process: its <see cref="InstanceId"/> (the option, <c>QCLI_INSTANCE_ID</c>, or a random UUID made at start).</summary>
public sealed class CliServerInstance(string instanceId)
{
    public string InstanceId { get; } = instanceId;

    /// <summary>The id of a server with these options.</summary>
    public static CliServerInstance From(CliServerOptions options) =>
        new(!string.IsNullOrWhiteSpace(options.InstanceId) ? options.InstanceId : Environment.GetEnvironmentVariable("QCLI_INSTANCE_ID") is { Length: > 0 } fromEnvironment ? fromEnvironment : Guid.NewGuid().ToString());
}

/// <summary>Picks the transport of the bus (contract 4.4).</summary>
internal static class CliEventTransports
{
    public static ICliEventTransport? Resolve(IEnumerable<ICliEventTransport> mounted, CliServerOptions options)
    {
        var plugins = mounted.ToList();
        var wanted = !string.IsNullOrWhiteSpace(options.EventsTransport) ? options.EventsTransport : Environment.GetEnvironmentVariable("QCLI_EVENTS_TRANSPORT");
        // memory ignores transport plugins
        if (string.Equals(wanted, "memory", StringComparison.OrdinalIgnoreCase)) return null;
        if (plugins.Count > 1) throw new InvalidOperationException($"two plugins set an event transport: {string.Join(" and ", plugins.Select(p => $"{p.GetType().Name} ({p.Name})"))}");
        if (!string.IsNullOrWhiteSpace(wanted))
        {
            var found = plugins.FirstOrDefault(p => string.Equals(p.Name, wanted, StringComparison.OrdinalIgnoreCase));
            return found ?? throw new InvalidOperationException($"the events transport {wanted} is configured but its plugin is not mounted");
        }
        return plugins.FirstOrDefault();
    }
}
