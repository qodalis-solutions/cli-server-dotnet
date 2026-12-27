using Qodalis.Cli.Plugin.Databases.EfCore;
using Qodalis.Cli.Plugins;

[assembly: CliPlugin(typeof(Qodalis.Cli.Plugin.DataExplorer.EfCore.DataExplorerEfCorePluginEntry), Id = "data-explorer-efcore")]

namespace Qodalis.Cli.Plugin.DataExplorer.EfCore;

/// <summary>
/// The data explorer's saved query storage from the Console (or <c>cli.AddPlugin&lt;DataExplorerEfCorePluginEntry&gt;(new { dialect = "postgres", connectionString = "..." })</c>).
/// The dialect, connection (a secret) and table prefix are settings kept in <c>plugin-settings.json</c> and read while the
/// server starts; without a connection it is <c>needs-configuration</c> and the saved queries stay in the data explorer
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
