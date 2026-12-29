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
        if (string.IsNullOrWhiteSpace(options.Url) && options.UrlFactory == null) options.Url = Environment.GetEnvironmentVariable("QCLI_RABBITMQ_URL") ?? "";
        if (string.IsNullOrEmpty(options.Secret)) options.Secret = Environment.GetEnvironmentVariable("QCLI_EVENTS_SECRET") ?? "";
        options.Exchange = Exchange(options.Exchange, builder.ServerOptions.ResolveDeploymentId());
        builder.Services.AddSingleton<ICliEventTransport>(sp =>
        {
            // Delayed events wait in a database of the databases plugin when one is named (RabbitMQ has no delay of its own), else in the default SQL connection's when the plugin says so
            var named = options.ScheduleDatabase?.Trim() ?? "";
            if (options.ScheduledEvents == null && (named.Length > 0 || options.ScheduleOnDefaultDatabase))
            {
                try
                {
                    options.ScheduledEvents = Qodalis.Cli.Plugin.Events.EfCore.EfCoreScheduledEvents.ForDatabase(sp, named.Length > 0 ? named : null, out var problem);
                    // The default one is a convenience: its absence (no databases plugin, no default SQL connection) is not worth a warning
                    if (problem != null && named.Length > 0) sp.GetService<Microsoft.Extensions.Logging.ILoggerFactory>()?.CreateLogger("events-rabbitmq").LogWarning("events-rabbitmq: {Problem}: delayed events are refused", problem);
                }
                catch (Exception e)
                {
                    // A database whose driver is missing or that cannot be opened: delayed events are refused, the events themselves go on
                    sp.GetService<Microsoft.Extensions.Logging.ILoggerFactory>()?.CreateLogger("events-rabbitmq").LogWarning("events-rabbitmq: the database for delayed events cannot be used ({Error}): delayed events are refused", Qodalis.Cli.Secrets.CliLogSafe.Message(e));
                }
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
