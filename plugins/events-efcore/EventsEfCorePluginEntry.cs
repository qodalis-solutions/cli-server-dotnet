using Qodalis.Server.Plugin.Databases.EfCore;
using Qodalis.Server.Plugins;

[assembly: QdPlugin(typeof(Qodalis.Server.Plugin.Events.EfCore.EventsEfCorePluginEntry), Id = "events-efcore")]

namespace Qodalis.Server.Plugin.Events.EfCore;

/// <summary>
/// The database events transport from the Console (or <c>qd.AddPlugin&lt;EventsEfCorePluginEntry&gt;(new { connection = "name of a connection" })</c>).
/// The connection (a SQL connection; empty: its own SQLite file when it exists, else the default SQL connection) and table prefix are settings read while the server starts; a connection that does not exist, or has no EF Core dialect, makes it <c>needs-configuration</c>
/// and events stay in memory.
/// </summary>
public sealed class EventsEfCorePluginEntry : IQdPluginEntry
{
    public void Register(QdPluginContext context)
    {
        var (_, configure, tables) = context.EfStore("Events storage", "The database the server's events are carried through, so every copy of the server sees them and a group handler acts once", "events.db");
        if (configure != null) context.Builder.AddEventsEfCore(configure, o => tables(o));
    }
}
