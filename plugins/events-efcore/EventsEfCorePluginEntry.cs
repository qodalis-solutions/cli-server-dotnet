using Qodalis.Cli.Plugin.Databases.EfCore;
using Qodalis.Cli.Plugins;

[assembly: CliPlugin(typeof(Qodalis.Cli.Plugin.Events.EfCore.EventsEfCorePluginEntry), Id = "events-efcore")]

namespace Qodalis.Cli.Plugin.Events.EfCore;

/// <summary>
/// The database events transport from the Console (or <c>cli.AddPlugin&lt;EventsEfCorePluginEntry&gt;(new { connection = "name of a connection" })</c>).
/// The connection (a SQL connection; empty: its own SQLite file when it exists, else the default SQL connection) and table prefix are settings read while the server starts; a connection that does not exist, or has no EF Core dialect, makes it <c>needs-configuration</c>
/// and events stay in memory.
/// </summary>
public sealed class EventsEfCorePluginEntry : ICliPluginEntry
{
    public void Register(CliPluginContext context)
    {
        var (_, configure, tables) = context.EfStore("Events storage", "The database the server's events are carried through, so every copy of the server sees them and a group handler acts once", "events.db");
        if (configure != null) context.Builder.AddEventsEfCore(configure, o => tables(o));
    }
}
