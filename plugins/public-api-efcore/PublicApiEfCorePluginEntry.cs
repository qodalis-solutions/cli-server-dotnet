using Qodalis.Server.Plugin.Databases.EfCore;
using Qodalis.Server.Plugins;

[assembly: QdPlugin(typeof(Qodalis.Server.Plugin.PublicApi.EfCore.PublicApiEfCorePluginEntry), Id = "public-api-efcore")]

namespace Qodalis.Server.Plugin.PublicApi.EfCore;

/// <summary>
/// The public API's usage in a database from the Console (or <c>qd.AddPlugin&lt;PublicApiEfCorePluginEntry&gt;(...)</c>).
/// The connection (a SQL connection; empty: its own SQLite file when it exists, else the default SQL connection) and table prefix are settings kept in <c>plugin-settings.json</c> and read while
/// the server starts; a connection that does not exist, or has no EF Core dialect, makes it <c>needs-configuration</c>.
/// </summary>
public sealed class PublicApiEfCorePluginEntry : IQdPluginEntry
{
    public void Register(QdPluginContext context)
    {
        var (_, configure, tables) = context.EfStore("Public API usage storage", "The database the public API's usage is kept in", "public-api.db");
        if (configure != null) context.Builder.AddEfCorePublicApiUsageStore(configure, o => tables(o));
    }
}
