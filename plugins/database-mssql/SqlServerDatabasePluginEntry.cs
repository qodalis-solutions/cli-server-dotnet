using Qodalis.Server.Plugins;

[assembly: QdPlugin(typeof(Qodalis.Server.Plugin.Database.SqlServer.SqlServerDatabasePluginEntry), Id = "database-mssql", Order = QdPluginOrder.Driver)]

namespace Qodalis.Server.Plugin.Database.SqlServer;

/// <summary>
/// The SQL Server driver from the Console (or <c>qd.AddPlugin&lt;SqlServerDatabasePluginEntry&gt;(new { connection = "name of a connection" })</c>):
/// shares its assemblies (Microsoft.Data.SqlClient, Microsoft.EntityFrameworkCore.SqlServer) with the plugins installed from the marketplace, so the databases plugin
/// and the EF Core stores can use the <c>mssql</c> dialect, and keeps the connection they use unless they set
/// their own (a secret in <c>plugin-settings.json</c>, read while the server starts; without it the plugin is
/// <c>needs-configuration</c>). Loads first (order Driver).
/// </summary>
public sealed class SqlServerDatabasePluginEntry() : QdDatabaseDriverPluginEntry("mssql", "SQL Server", "Microsoft.Data.SqlClient", "Microsoft.EntityFrameworkCore.SqlServer");
