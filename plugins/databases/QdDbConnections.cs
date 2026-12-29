using System.Data.Common;
using Qodalis.Server.Plugins;

namespace Qodalis.Server.Plugin.Databases;

/// <summary>
/// An ADO.NET connection of a dialect, its driver found at runtime (the host's package, the driver plugin's:
/// database-postgres, database-mssql, or one installed with the plugin): sqlite (<c>Microsoft.Data.Sqlite</c>), postgres (<c>Npgsql</c>), mysql (<c>MySqlConnector</c>) and mssql
/// (<c>Microsoft.Data.SqlClient</c>).
/// </summary>
public static class QdDbConnections
{
    /// <summary>The dialects.</summary>
    public static readonly IReadOnlyList<string> Dialects = ["postgres", "mysql", "mssql", "sqlite"];

    private static readonly Dictionary<string, (string Assembly, string Type)> Drivers = new()
    {
        ["sqlite"] = ("Microsoft.Data.Sqlite", "Microsoft.Data.Sqlite.SqliteConnection"),
        ["postgres"] = ("Npgsql", "Npgsql.NpgsqlConnection"),
        ["mysql"] = ("MySqlConnector", "MySqlConnector.MySqlConnection"),
        ["mssql"] = ("Microsoft.Data.SqlClient", "Microsoft.Data.SqlClient.SqlConnection"),
    };

    /// <summary>A new connection (not opened). Throws <see cref="InvalidOperationException"/> for an unknown dialect or a missing driver.</summary>
    public static DbConnection Create(string dialect, string connectionString)
    {
        if (!Drivers.TryGetValue(dialect, out var d)) throw new InvalidOperationException($"unknown dialect: {dialect} ({string.Join(", ", Dialects)})");
        // The copy this plugin's load context sees, never another plugin's
        var assembly = Qodalis.Server.Plugins.QdPluginLoadContext.FindAssembly(d.Assembly, typeof(QdDbConnections).Assembly);
        var type = assembly?.GetType(d.Type) ?? throw new QdDriverMissingException(dialect, d.Assembly);
        return (DbConnection)Activator.CreateInstance(type, connectionString)!;
    }
}

/// <summary>
/// The ADO.NET driver of a dialect is not installed: the message names the package and how to get it (the dialect's driver plugin, or the package in the host). An
/// <see cref="InvalidOperationException"/>, as before.
/// </summary>
public sealed class QdDriverMissingException(string dialect, string package)
    : InvalidOperationException($"the {dialect} driver is not installed ({QdDatabaseDrivers.InstallHint(dialect, package)})")
{
    /// <summary>The dialect whose driver is missing.</summary>
    public string Dialect { get; } = dialect;

    /// <summary>The driver package (<c>Npgsql</c>, <c>MySqlConnector</c>, <c>Microsoft.Data.SqlClient</c>, <c>Microsoft.Data.Sqlite</c>).</summary>
    public string Package { get; } = package;
}
