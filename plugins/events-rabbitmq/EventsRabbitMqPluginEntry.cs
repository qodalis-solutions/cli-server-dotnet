using Qodalis.Cli.Abstractions.Config;
using Qodalis.Cli.Plugins;

[assembly: CliPlugin(typeof(Qodalis.Cli.Plugin.Events.RabbitMq.EventsRabbitMqPluginEntry), Id = "events-rabbitmq")]

namespace Qodalis.Cli.Plugin.Events.RabbitMq;

/// <summary>
/// The server's events over RabbitMQ from the Console (or <c>cli.AddPlugin&lt;EventsRabbitMqPluginEntry&gt;(new { url = "amqp://..." , secret = "..." })</c>). Without the url and a secret of 32
/// characters or more it is <c>needs-configuration</c> and the server stays on the memory transport.
/// </summary>
public sealed class EventsRabbitMqPluginEntry : ICliPluginEntry
{
    public static IReadOnlyList<CliConfigSettingDefinition> Settings =>
    [
        new()
        {
            Key = "url", Label = "Broker URL", Type = CliConfigEntryTypes.Secret, Required = true, RequiresRestart = true,
            Description = "amqp://user:password@host:5672 (amqps:// for TLS); kept as a secret, never returned. Default: the environment variable QCLI_RABBITMQ_URL",
        },
        new()
        {
            Key = "secret", Label = "Signing secret", Type = CliConfigEntryTypes.Secret, Required = true, RequiresRestart = true,
            Description = "Signs every event message (HMAC-SHA256) so a copy never acts on a message it did not get from a copy of this server; at least 32 characters, the same on every copy. Default: the environment variable QCLI_EVENTS_SECRET",
        },
        new()
        {
            Key = "exchange", Label = "Exchange", Type = CliConfigEntryTypes.String, Default = "qcli.events", RequiresRestart = true, Validation = new CliConfigValidation { Max = 100 },
            Description = "The topic exchange (and the prefix of the queues). Default qcli.events.<id> (the deployment id, QCLI_DEPLOYMENT_ID, is `default` when not set). Every deployment that shares this broker needs its own",
        },
        new()
        {
            Key = "scheduleDatabase", Label = "Database for delayed events", Type = CliConfigEntryTypes.String, Default = "", RequiresRestart = true, Validation = new CliConfigValidation { Max = 64 },
            Description = "The name of a database of the databases plugin where delayed events (publish with a delay) wait until they are due. Without one, a delayed publish is refused (409 delay_needs_database)",
        },
        new()
        {
            Key = "prefetch", Label = "Prefetch", Type = CliConfigEntryTypes.Number, Default = 10, RequiresRestart = true, Validation = new CliConfigValidation { Min = 1, Max = 200 },
            Description = "Deliveries of a group one copy handles at the same time when the group sets no limit of its own",
        },
    ];

    public void Register(CliPluginContext context)
    {
        var settings = context.BootSettings(new CliPluginSettingsOptions { Title = "Events on RabbitMQ", Description = "The broker the server's events travel over", Settings = [.. Settings] });
        var url = settings.Text("url") is { Length: > 0 } u ? u : Environment.GetEnvironmentVariable("QCLI_RABBITMQ_URL")?.Trim() ?? "";
        var secret = settings.Text("secret") is { Length: > 0 } s ? s : Environment.GetEnvironmentVariable("QCLI_EVENTS_SECRET")?.Trim() ?? "";
        if (url.Length == 0 || secret.Length < 32)
        {
            context.NeedsConfiguration(url.Length == 0 ? ["url"] : ["secret"]);
            return;
        }
        var prefetch = (int)settings.Number("prefetch", 10);
        var exchange = settings.Text("exchange");
        var scheduleDatabase = settings.Text("scheduleDatabase");
        context.Builder.AddEventsRabbitMq(o =>
        {
            o.Url = url;
            o.Secret = secret;
            if (exchange.Length > 0) o.Exchange = exchange;
            if (prefetch > 0) o.Prefetch = prefetch;
            if (scheduleDatabase.Length > 0) o.ScheduleDatabase = scheduleDatabase;
            // The paused groups live in the plugins' settings file, so a pause survives a restart (contract 28.2); in memory the answer of a pause says it does not
            if (context.SettingsStore is { } store) o.GroupStates = new ConfigStoreGroupStates(store, context.PluginId);
        });
    }
}
