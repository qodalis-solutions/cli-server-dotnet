using Qodalis.Server.Plugin.Databases.EfCore;
using Qodalis.Server.Plugins;

[assembly: QdPlugin(typeof(Qodalis.Server.Plugin.Messaging.EfCore.MessagingEfCorePluginEntry), Id = "messaging-efcore", Order = 54)]

namespace Qodalis.Server.Plugin.Messaging.EfCore;

/// <summary>
/// The messaging plugin's database storage from the Console (or <c>qd.AddPlugin&lt;MessagingEfCorePluginEntry&gt;(new { connection = "name of a connection" })</c>).
/// The connection (a SQL connection; empty: its own SQLite file when it exists, else the default SQL connection) and table prefix are settings kept in <c>plugin-settings.json</c> and read while the
/// server starts; a connection that does not exist, or has no EF Core dialect, makes it <c>needs-configuration</c> and the messaging stays in memory.
/// </summary>
public sealed class MessagingEfCorePluginEntry : IQdPluginEntry
{

    public void Register(QdPluginContext context)
    {
        var (_, configure, tables) = context.EfStore("Messaging storage", "The database the messages, templates, providers and suppressions are kept in", "messaging.db");
        if (configure != null) context.Builder.AddMessagingEfCore(configure, o => tables(o));
    }
}
