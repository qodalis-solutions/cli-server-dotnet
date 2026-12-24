using Qodalis.Cli.Plugin.Databases.EfCore;
using Qodalis.Cli.Plugins;

[assembly: CliPlugin(typeof(Qodalis.Cli.Plugin.Flows.EfCore.FlowsEfCorePluginEntry), Id = "flows-efcore")]

namespace Qodalis.Cli.Plugin.Flows.EfCore;

/// <summary>
/// The flows plugin's database storage from the Console (or <c>cli.AddPlugin&lt;FlowsEfCorePluginEntry&gt;(new { dialect = "postgres", connectionString = "..." })</c>).
/// The dialect, connection (a secret) and table prefix are settings kept in <c>plugin-settings.json</c> and read while the server starts; without a
/// connection it is <c>needs-configuration</c> and the flows stay in memory.
/// </summary>
public sealed class FlowsEfCorePluginEntry : ICliPluginEntry
{
    public void Register(CliPluginContext context)
    {
        var (_, configure, tables) = context.EfStore("Flows storage", "The database the flows, their versions, runs and step rows are kept in", "flows.db");
        if (configure != null) context.Builder.AddFlowsEfCore(configure, o => tables(o));
    }
}
