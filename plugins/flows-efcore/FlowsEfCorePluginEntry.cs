using Qodalis.Server.Plugin.Databases.EfCore;
using Qodalis.Server.Plugins;

[assembly: QdPlugin(typeof(Qodalis.Server.Plugin.Flows.EfCore.FlowsEfCorePluginEntry), Id = "flows-efcore")]

namespace Qodalis.Server.Plugin.Flows.EfCore;

/// <summary>
/// The flows plugin's database storage from the Console (or <c>qd.AddPlugin&lt;FlowsEfCorePluginEntry&gt;(new { connection = "name of a connection" })</c>).
/// The connection (a SQL connection; empty: its own SQLite file when it exists, else the default SQL connection) and table prefix are settings kept in <c>plugin-settings.json</c> and read while the server starts; a
/// connection that does not exist makes it <c>needs-configuration</c> and the flows stay in memory.
/// </summary>
public sealed class FlowsEfCorePluginEntry : IQdPluginEntry
{
    public void Register(QdPluginContext context)
    {
        var (_, configure, tables) = context.EfStore("Flows storage", "The database the flows, their versions, runs and step rows are kept in", "flows.db");
        if (configure != null) context.Builder.AddFlowsEfCore(configure, o => tables(o));
    }
}
