using Qodalis.Server.Plugin.Databases.EfCore;
using Qodalis.Server.Plugins;

[assembly: QdPlugin(typeof(Qodalis.Server.Plugin.Content.EfCore.ContentEfCorePluginEntry), Id = "content-efcore")]

namespace Qodalis.Server.Plugin.Content.EfCore;

/// <summary>
/// The content plugin's database storage from the Console (or <c>qd.AddPlugin&lt;ContentEfCorePluginEntry&gt;(new { connection = "name of a connection" })</c>).
/// The connection (a SQL connection; empty: its own SQLite file when it exists, else the default SQL connection) and table prefix are settings kept in <c>plugin-settings.json</c> and read while the
/// server starts; a connection that does not exist, or has no EF Core dialect, makes it <c>needs-configuration</c> and the content stays in memory.
/// </summary>
public sealed class ContentEfCorePluginEntry : IQdPluginEntry
{

    public void Register(QdPluginContext context)
    {
        var (_, configure, tables) = context.EfStore("Content storage", "The database the articles, comments and sources are kept in", "content.db");
        if (configure != null) context.Builder.AddContentEfCore(configure, o => tables(o));
    }
}
