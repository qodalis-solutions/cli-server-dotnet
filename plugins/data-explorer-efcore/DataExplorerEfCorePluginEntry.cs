using Qodalis.Cli.Plugin.Databases.EfCore;
using Qodalis.Cli.Plugins;

[assembly: CliPlugin(typeof(Qodalis.Cli.Plugin.DataExplorer.EfCore.DataExplorerEfCorePluginEntry), Id = "data-explorer-efcore")]

namespace Qodalis.Cli.Plugin.DataExplorer.EfCore;

/// <summary>
/// The data explorer's saved query storage from the Console (or <c>cli.AddPlugin&lt;DataExplorerEfCorePluginEntry&gt;(new { connection = "name of a connection" })</c>).
/// The connection (a SQL connection; empty: its own SQLite file when it exists, else the default SQL connection) and table prefix are settings kept in <c>plugin-settings.json</c> and read while the
/// server starts; a connection that does not exist, or has no EF Core dialect, makes it <c>needs-configuration</c> and the saved queries stay in the data explorer
/// plugin's JSON file.
/// </summary>
public sealed class DataExplorerEfCorePluginEntry : ICliPluginEntry
{
    public void Register(CliPluginContext context)
    {
        var (_, configure, tables) = context.EfStore("Data explorer storage", "The database the saved queries of the data explorer are kept in", "data-explorer.db");
        if (configure != null) context.Builder.AddDataExplorerEfCore(configure, o => tables(o));
    }
}
