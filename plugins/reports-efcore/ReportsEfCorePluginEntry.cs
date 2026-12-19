using Qodalis.Cli.Plugin.Databases.EfCore;
using Qodalis.Cli.Plugins;

[assembly: CliPlugin(typeof(Qodalis.Cli.Plugin.Reports.EfCore.ReportsEfCorePluginEntry), Id = "reports-efcore")]

namespace Qodalis.Cli.Plugin.Reports.EfCore;

/// <summary>
/// The reports plugin's database storage from the Console (or <c>cli.AddPlugin&lt;ReportsEfCorePluginEntry&gt;(new { dialect = "postgres", connectionString = "..." })</c>).
/// The dialect, connection (a secret) and table prefix are settings kept in <c>plugin-settings.json</c> and read while the
/// server starts; without a connection it is <c>needs-configuration</c> and the reports stay in memory.
/// </summary>
public sealed class ReportsEfCorePluginEntry : ICliPluginEntry
{
    public void Register(CliPluginContext context)
    {
        var (_, configure, tables) = context.EfStore("Reports storage", "The database the report definitions, runs, schedules and favorites are kept in", "reports.db");
        if (configure != null) context.Builder.AddReportsEfCore(configure, o => tables(o));
    }
}
