using Qodalis.Server.Plugin.Databases.EfCore;
using Qodalis.Server.Plugins;

[assembly: QdPlugin(typeof(Qodalis.Server.Plugin.Audit.EfCore.AuditEfCorePluginEntry), Id = "audit-efcore")]

namespace Qodalis.Server.Plugin.Audit.EfCore;

/// <summary>
/// The audit log in a database from the Console (or <c>qd.AddPlugin&lt;AuditEfCorePluginEntry&gt;(new { connection = "a connection, or none for its SQLite file" })</c>):
/// the store of the audit log only, kept through EF Core; the audit plugin (added in code, or installed from the
/// marketplace) serves it. The connection (a SQL connection; empty: its own SQLite file when it exists, else the default SQL connection) and table prefix are settings kept in
/// <c>plugin-settings.json</c> and read while the server starts; a connection that does not exist, or has no EF Core dialect, makes it <c>needs-configuration</c>.
/// </summary>
public sealed class AuditEfCorePluginEntry : IQdPluginEntry
{
    public void Register(QdPluginContext context)
    {
        var (_, configure, tables) = context.EfStore("Audit storage", "The database the audit log is kept in", "audit.db");
        if (configure != null) EfCoreAuditStoreExtensions.AddEfCoreAuditStorage(context.Builder, configure, o => tables(o));
    }
}
