using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Extensions;

namespace Qodalis.Cli.Plugin.Events.RabbitMq;

/// <summary>Carries the server's events over RabbitMQ.</summary>
public static class RabbitEventsExtensions
{
    /// <summary>
    /// Sets the RabbitMQ events transport. <c>Url</c> defaults to <c>QCLI_RABBITMQ_URL</c> and <c>Secret</c> (at least 32 characters, the same on every copy) to
    /// <c>QCLI_EVENTS_SECRET</c>; the exchange is <c>qcli.events.&lt;id&gt;</c> (the deployment id, <c>QCLI_DEPLOYMENT_ID</c>, is <c>default</c> without the option).
    /// </summary>
    public static CliBuilder AddEventsRabbitMq(this CliBuilder builder, Action<RabbitEventTransportOptions>? configure = null)
    {
        var options = new RabbitEventTransportOptions();
        configure?.Invoke(options);
        if (string.IsNullOrWhiteSpace(options.Url)) options.Url = Environment.GetEnvironmentVariable("QCLI_RABBITMQ_URL") ?? "";
        if (string.IsNullOrEmpty(options.Secret)) options.Secret = Environment.GetEnvironmentVariable("QCLI_EVENTS_SECRET") ?? "";
        options.Exchange = Exchange(options.Exchange, builder.ServerOptions.ResolveDeploymentId());
        builder.Services.AddSingleton<ICliEventTransport>(sp =>
        {
            // Delayed events wait in a database of the databases plugin when one is named (RabbitMQ has no delay of its own)
            if (options.ScheduledEvents == null && !string.IsNullOrWhiteSpace(options.ScheduleDatabase))
            {
                options.ScheduledEvents = Qodalis.Cli.Plugin.Events.EfCore.EfCoreScheduledEvents.ForDatabase(sp, options.ScheduleDatabase.Trim(), out var problem);
                if (problem != null) sp.GetService<Microsoft.Extensions.Logging.ILoggerFactory>()?.CreateLogger("events-rabbitmq").LogWarning("events-rabbitmq: {Problem}: delayed events are refused", problem);
            }
            return new RabbitEventTransport(options);
        });
        return builder.AddInstalledPlugin(typeof(RabbitEventTransport).Assembly);
    }

    /// <summary>The exchange: the setting when given, else <c>qcli.events.&lt;id&gt;</c> (the deployment id is <c>default</c> without the option).</summary>
    public static string Exchange(string? setting, string? deploymentId)
    {
        if (!string.IsNullOrWhiteSpace(setting) && setting != "qcli.events") return setting;
        return $"qcli.events.{(string.IsNullOrEmpty(deploymentId) ? "default" : deploymentId)}";
    }
}
