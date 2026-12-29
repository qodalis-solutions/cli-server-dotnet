using Qodalis.Server.Plugin.Databases.EfCore;
using Qodalis.Server.Plugins;

[assembly: QdPlugin(typeof(Qodalis.Server.Plugin.Config.EfCore.ConfigEfCorePluginEntry), Id = "config-efcore", Order = QdPluginOrder.ConfigStore)]

namespace Qodalis.Server.Plugin.Config.EfCore;

/// <summary>
/// The server's config store in a database from the Console (or <c>qd.AddPlugin&lt;ConfigEfCorePluginEntry&gt;(...)</c>):
/// order <see cref="QdPluginOrder.ConfigStore"/>; the settings of every provider without a store of its own are kept
/// there. Its own settings (dialect, connection a secret, table prefix) are kept in <c>plugin-settings.json</c>, never in
/// the database they point at, and read while the server starts; without a connection it is <c>needs-configuration</c>.
/// </summary>
public sealed class ConfigEfCorePluginEntry : IQdPluginEntry
{
    public void Register(QdPluginContext context)
    {
        var (_, configure, tables) = context.OwnEfStore("Config in a database", "A database as the server's config store", "config.db");
        if (configure != null) context.Builder.AddEfCoreConfigStore(configure, tables);
    }
}
