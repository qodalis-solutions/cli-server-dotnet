using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Plugins;
using Qodalis.Server.Secrets;

[assembly: QdPlugin(typeof(Qodalis.Server.Plugin.Events.RabbitMq.EventsRabbitMqPluginEntry), Id = "events-rabbitmq", Order = 40)]

namespace Qodalis.Server.Plugin.Events.RabbitMq;

/// <summary>
/// The server's events over RabbitMQ from the Console (or <c>qd.AddPlugin&lt;EventsRabbitMqPluginEntry&gt;(new { secret = "..." })</c>). The broker is a connection of kind <c>rabbitmq</c> (the setting
/// <c>connection</c>); without one, or without a signing secret of 32 characters or more, it is <c>needs-configuration</c> and the server stays on the memory transport.
/// <para>
/// The broker is, in this order: the connection the setting names; the old setting <c>url</c> (stored, or the code option <c>url</c>) while the upgrade step has not turned it into a
/// connection (the first start after updating the package: it works as it did); the environment variable <c>QD_RABBITMQ_URL</c>; the default RabbitMQ connection. A connection is opened
/// with an <c>amqp(s)://user:password@host:port/vhost</c> URI composed from its fields with every part percent-encoded (<see cref="RabbitMqConnections.UriOf"/>). When the records cannot be
/// read while the server registers its plugins (a shared settings store), the connection is read when the transport connects.
/// </para>
/// <para>
/// <c>scheduleDatabase</c> is a connection of kind <c>sql</c> too (its name was already the name of a database of the databases plugin, which a SQL connection is): a name picks it, empty
/// is the default SQL connection (when there is one), <c>none</c> refuses delayed events. An install that still has the old <c>url</c> keeps delayed events refused while its
/// <c>scheduleDatabase</c> is empty, as the upgrade step makes of that empty value.
/// </para>
/// </summary>
public sealed class EventsRabbitMqPluginEntry : IQdPluginEntry
{
    /// <summary>
    /// Settings the setup wizard (the package's <c>qodalis.json</c>) treats as required although the plugin runs without them: an empty connection falls back to the
    /// environment variable or the default connection, so the setting is not <c>Required</c> at run time (the plugin would be <c>needs-configuration</c>), but the person
    /// installing it is asked to choose one, as on the Node server.
    /// </summary>
    public static IReadOnlyList<string> SetupRequired => ["connection"];

    public static IReadOnlyList<QdConfigSettingDefinition> Settings =>
    [
        new()
        {
            Key = "connection", Label = "Broker", Type = QdConfigEntryTypes.Connection, RequiresRestart = true,
            Description = "The RabbitMQ connection (kind rabbitmq). Empty: the environment variable QD_RABBITMQ_URL, else the default RabbitMQ connection",
            Connection = new QdConfigConnectionDeclaration { Kind = "rabbitmq", Optional = true, NoneLabel = "None (the events stay in memory)", Legacy = new QdConnectionLegacy { From = "url", Type = "rabbitmq" } },
        },
        new()
        {
            Key = "secret", Label = "Signing secret", Type = QdConfigEntryTypes.Secret, Required = true, RequiresRestart = true,
            Description = "Signs every event message (HMAC-SHA256) so a copy never acts on a message it did not get from a copy of this server; at least 32 characters, the same on every copy. Default: the environment variable QD_EVENTS_SECRET",
        },
        new()
        {
            Key = "exchange", Label = "Exchange", Type = QdConfigEntryTypes.String, Default = "qd.events", RequiresRestart = true, Validation = new QdConfigValidation { Max = 100 },
            Description = "The topic exchange (and the prefix of the queues). Default qd.events.<id> (the deployment id, QD_DEPLOYMENT_ID, is `default` when not set). Every deployment that shares this broker needs its own",
        },
        new()
        {
            Key = "scheduleDatabase", Label = "Database for delayed events", Type = QdConfigEntryTypes.Connection, RequiresRestart = true,
            Description = "The database where delayed events (publish with a delay) wait until they are due; empty: the default SQL connection; None: a delayed publish is refused (409 delay_needs_database)",
            Connection = new QdConfigConnectionDeclaration { Kind = "sql", Optional = true, NoneLabel = "None (delayed events refused)", Legacy = new QdConnectionLegacy { EmptyMeans = "none" } },
        },
        new()
        {
            Key = "prefetch", Label = "Prefetch", Type = QdConfigEntryTypes.Number, Default = 10, RequiresRestart = true, Validation = new QdConfigValidation { Min = 1, Max = 200 },
            Description = "Deliveries of a group one copy handles at the same time when the group sets no limit of its own",
        },
    ];

    public void Register(QdPluginContext context)
    {
        var settings = context.BootSettings(new QdPluginSettingsOptions { Title = "Events on RabbitMQ", Description = "The broker the server's events travel over", Settings = [.. Settings] });
        context.Builder.AddConnectionTester("rabbitmq", RabbitMqConnections.Tester());
        var secret = settings.Text("secret") is { Length: > 0 } s ? s : Environment.GetEnvironmentVariable("QD_EVENTS_SECRET")?.Trim() ?? "";
        var prefetch = (int)settings.Number("prefetch", 10);
        var exchange = settings.Text("exchange");
        var scheduleSetting = settings.Text("scheduleDatabase");

        var setting = settings.Text("connection");
        var named = setting.Length > 0 && setting != "none" ? setting : "";
        var old = named.Length > 0 ? "" : context.OldSetting(settings, "url");
        var env = named.Length > 0 || old.Length > 0 ? "" : Environment.GetEnvironmentVariable("QD_RABBITMQ_URL")?.Trim() ?? "";

        // What the broker is: a URL known now, or a function that reads the connection once the connections started (null: the plugin needs the connection setting)
        string? url = null;
        Func<string>? lazy = null;
        string? problem = null;
        if (named.Length > 0)
        {
            if (!context.Connections.CanRead) lazy = () => Lazy(context, named);
            else if (context.Connections.ForSetting("connection") is { } chosen) (url, problem) = UriOf(chosen);
            else problem = $"connection (there is no connection {named})";
        }
        else if (old.Length > 0) url = old;
        else if (env.Length > 0) url = env;
        else if (setting != "none")
        {
            if (!context.Connections.CanRead) lazy = () => Lazy(context, "");
            else if (context.Connections.ForSetting("connection") is { } fallback) (url, problem) = UriOf(fallback);
        }
        if (problem != null || (url == null && lazy == null) || secret.Length < 32)
        {
            context.NeedsConfiguration(problem != null ? problem : url == null && lazy == null ? (setting == "none" ? "settings.connection: no connection chosen" : "connection") : "secret");
            return;
        }

        // The database of the delayed events: a name picks it; empty is the default SQL connection, except for an install whose old url the upgrade has not converted (its empty value meant
        // "refused", and the step writes none); none refuses them
        var scheduleDatabase = scheduleSetting == "none" ? "" : scheduleSetting;
        var scheduleOnDefault = scheduleSetting.Length == 0 && old.Length == 0;
        context.Builder.AddEventsRabbitMq(o =>
        {
            if (url != null) o.Url = url;
            o.UrlFactory = lazy;
            o.Secret = secret;
            if (exchange.Length > 0) o.Exchange = exchange;
            if (prefetch > 0) o.Prefetch = prefetch;
            if (scheduleDatabase.Length > 0) o.ScheduleDatabase = scheduleDatabase;
            o.ScheduleOnDefaultDatabase = scheduleOnDefault;
        });
    }

    /// <summary>The URI of a resolved connection, or why it cannot be used.</summary>
    private static (string? Url, string? Problem) UriOf(Qodalis.Server.Abstractions.Connections.QdResolvedConnection connection)
    {
        try
        {
            return (RabbitMqConnections.UriOf(connection), null);
        }
        catch (InvalidOperationException e)
        {
            return (null, $"connection ({QdLogSafe.Scrub(e.Message)})");
        }
    }

    /// <summary>The URI of the connection the setting names (empty: the default one), read when the transport connects (after the connections started).</summary>
    private static string Lazy(QdPluginContext context, string named) =>
        RabbitMqConnections.UriOf(context.Connections.ForSetting("connection")
            ?? throw new InvalidOperationException(named.Length > 0
                ? $"events-rabbitmq: there is no connection {named}"
                : "events-rabbitmq: there is no RabbitMQ connection (set the setting connection, QD_RABBITMQ_URL or a default RabbitMQ connection)"));
}
