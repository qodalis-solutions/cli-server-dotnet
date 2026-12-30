using Qodalis.Server.Plugin.Databases.EfCore;
using Qodalis.Server.Plugins;

[assembly: QdPlugin(typeof(Qodalis.Server.Plugin.Site.EfCore.SiteEfCorePluginEntry), Id = "site-efcore")]

namespace Qodalis.Server.Plugin.Site.EfCore;

/// <summary>
/// The site plugin's database storage from the Console (or <c>qd.AddPlugin&lt;SiteEfCorePluginEntry&gt;(new { connection = "name of a connection" })</c>).
/// The connection (a SQL connection; empty: its own SQLite file when it exists, else the default SQL connection) and table prefix are settings kept in <c>plugin-settings.json</c> and read while the
/// server starts; without a connection it is <c>needs-configuration</c> and the sites stay in memory.
/// </summary>
public sealed class SiteEfCorePluginEntry : IQdPluginEntry
{
    public void Register(QdPluginContext context)
    {
        var (_, configure, tables) = context.EfStore("Site storage", "The database the sites, pages, forms and uploads' records are kept in", "site.db");
        if (configure != null) context.Builder.AddSiteEfCore(configure, o => tables(o));
    }
}
