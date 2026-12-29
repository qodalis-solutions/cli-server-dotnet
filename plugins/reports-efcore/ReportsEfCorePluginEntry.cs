using Qodalis.Cli.Plugin.Databases.EfCore;
using Qodalis.Cli.Plugins;

[assembly: CliPlugin(typeof(Qodalis.Cli.Plugin.Reports.EfCore.ReportsEfCorePluginEntry), Id = "reports-efcore")]

namespace Qodalis.Cli.Plugin.Reports.EfCore;

/// <summary>
/// The reports plugin's database storage from the Console (or <c>cli.AddPlugin&lt;ReportsEfCorePluginEntry&gt;(new { connection = "name of a connection" })</c>).
/// The connection (a SQL connection; empty: its own SQLite file when it exists, else the default SQL connection) and table prefix are settings kept in <c>plugin-settings.json</c> and read while the
/// server starts; a connection that does not exist, or has no EF Core dialect, makes it <c>needs-configuration</c> and the reports stay in memory.
/// </summary>
public sealed class ReportsEfCorePluginEntry : ICliPluginEntry
{
    public void Register(CliPluginContext context)
    {
        var (_, configure, tables) = context.EfStore("Reports storage", "The database the report definitions, runs, schedules and favorites are kept in", "reports.db");
        if (configure != null) context.Builder.AddReportsEfCore(configure, o => tables(o));
    }
}
