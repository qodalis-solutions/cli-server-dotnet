using Qodalis.Cli.Plugin.Databases.EfCore;
using Qodalis.Cli.Plugins;

[assembly: CliPlugin(typeof(Qodalis.Cli.Plugin.Messaging.EfCore.MessagingEfCorePluginEntry), Id = "messaging-efcore", Order = 54)]

namespace Qodalis.Cli.Plugin.Messaging.EfCore;

/// <summary>
/// The messaging plugin's database storage from the Console (or <c>cli.AddPlugin&lt;MessagingEfCorePluginEntry&gt;(new { connection = "name of a connection" })</c>).
/// The connection (a SQL connection; empty: its own SQLite file when it exists, else the default SQL connection) and table prefix are settings kept in <c>plugin-settings.json</c> and read while the
/// server starts; a connection that does not exist, or has no EF Core dialect, makes it <c>needs-configuration</c> and the messaging stays in memory.
/// </summary>
public sealed class MessagingEfCorePluginEntry : ICliPluginEntry
{

    public void Register(CliPluginContext context)
    {
        var (_, configure, tables) = context.EfStore("Messaging storage", "The database the messages, templates, providers and suppressions are kept in", "messaging.db");
        if (configure != null) context.Builder.AddMessagingEfCore(configure, o => tables(o));
    }
}
