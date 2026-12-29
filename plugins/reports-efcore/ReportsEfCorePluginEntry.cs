using Qodalis.Server.Plugin.Databases.EfCore;
using Qodalis.Server.Plugins;

[assembly: QdPlugin(typeof(Qodalis.Server.Plugin.Reports.EfCore.ReportsEfCorePluginEntry), Id = "reports-efcore")]

namespace Qodalis.Server.Plugin.Reports.EfCore;

/// <summary>
/// The reports plugin's database storage from the Console (or <c>qd.AddPlugin&lt;ReportsEfCorePluginEntry&gt;(new { connection = "name of a connection" })</c>).
/// The connection (a SQL connection; empty: its own SQLite file when it exists, else the default SQL connection) and table prefix are settings kept in <c>plugin-settings.json</c> and read while the
/// server starts; a connection that does not exist, or has no EF Core dialect, makes it <c>needs-configuration</c> and the reports stay in memory.
/// </summary>
public sealed class ReportsEfCorePluginEntry : IQdPluginEntry
{
    public void Register(QdPluginContext context)
    {
        var (_, configure, tables) = context.EfStore("Reports storage", "The database the report definitions, runs, schedules and favorites are kept in", "reports.db");
        if (configure != null) context.Builder.AddReportsEfCore(configure, o => tables(o));
    }
}
