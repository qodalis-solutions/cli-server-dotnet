using System.Data.Common;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Abstractions.Connections;
using Qodalis.Server.Connections;
using Qodalis.Server.Plugins;
using Qodalis.Server.Secrets;

[assembly: Qodalis.Server.Plugins.QdPlugin(typeof(Qodalis.Server.Plugin.Databases.DatabasesPluginEntry), Id = "databases", Order = QdPluginOrder.Core)]

namespace Qodalis.Server.Plugin.Databases;

/// <summary>
/// The databases plugin from the Console (or <c>qd.AddPlugin&lt;DatabasesPluginEntry&gt;()</c>): the server's SQL connections, shown with their size, load, largest tables and
/// migrations on the Console, in the terminal (<c>databases</c>), over MCP and at <c>/api/v1/qd/databases</c>. Every SQL connection of the server (postgres, mysql, mssql,
/// sqlite) is a database: <see cref="QdDatabases.Database"/> opens it on first use with the ADO.NET driver of its dialect (the host's package, or the dialect's driver plugin:
/// database-postgres, database-mssql) and keeps it until the connection changes. The setting <c>connection</c> is the database the migrations folder and "apply on startup"
/// apply to (empty: the default <c>sql</c> connection). Databases added in code (<c>qd.AddDatabases</c>) are listed as opaque connections. Loads at order Core, before the plugins
/// that keep their data in it. The settings are kept in <c>plugin-settings.json</c> and read while the server starts. A host that adds databases in code and sets no connection
/// starts all the same.
/// <para>
/// An install that was not upgraded yet (the first start after updating the package) still has the old settings <c>name</c>, <c>dialect</c> and <c>connectionString</c> (stored,
/// or as code options): for that run the plugin opens the one database they describe, exactly as before (an empty connection string: the connection of the dialect's driver
/// plugin, else <c>needs-configuration</c>); the upgrade step then turns them into a connection and the <c>connection</c> setting.
/// </para>
/// </summary>
public sealed class DatabasesPluginEntry : IQdPluginEntry
{
    /// <summary>Its settings (code options of the same keys are their defaults).</summary>
    public static IReadOnlyList<QdConfigSettingDefinition> Settings =>
    [
        new()
        {
            Key = "connection", Label = "Database",
            Description = "The database the migrations folder and \"apply on startup\" apply to; empty: the default SQL connection",
            Type = QdConfigEntryTypes.Connection, RequiresRestart = true,
            Connection = new QdConfigConnectionDeclaration
            {
                Kind = "sql", Optional = true, NoneLabel = "None (no migration target)",
                Legacy = new QdConnectionLegacy { From = "connectionString", TypeFrom = "dialect", TypeDefault = "postgres", NameFrom = "name", NameDefault = "main" },
            },
        },
        new()
        {
            Key = "migrationsFolder", Label = "Migrations folder", Description = "NNNN_name.up.sql / .down.sql files (relative: the plugin data folder); empty: none",
            Type = QdConfigEntryTypes.String, Default = "", RequiresRestart = true, Validation = new QdConfigValidation { Max = 500 },
        },
        new()
        {
            Key = "applyOnStartup", Label = "Apply on startup", Description = "Pending migrations run when the server starts",
            Type = QdConfigEntryTypes.Boolean, Default = false, RequiresRestart = true,
        },
    ];

    private static readonly Dictionary<string, string> VersionQueries = new()
    {
        ["postgres"] = "SELECT version()", ["mysql"] = "SELECT VERSION()", ["mssql"] = "SELECT @@VERSION", ["sqlite"] = "SELECT sqlite_version()",
    };

    /// <summary>
    /// What tries a SQL connection of <paramref name="dialect"/>: a driver that is not installed is reported first ("the X package is not installed"), then it opens the connection, runs
    /// <c>SELECT 1</c> and the dialect's version query and closes it. A failure is described in a sentence ("connection refused (host:port)", "authentication failed for user X") and
    /// never carries the password or the connection string.
    /// </summary>
    /// <param name="dialect">postgres, mysql, mssql or sqlite.</param>
    /// <param name="create">How the driver's connection is made (default: <see cref="QdDbConnections.Create"/>); a test passes its own.</param>
    public static QdConnectionTester SqlConnectionTester(string dialect, Func<string, string, DbConnection>? create = null)
    {
        create ??= QdDbConnections.Create;
        return async resolved =>
        {
            var secrets = SecretValuesOf(resolved);
            string Scrub(string? text) => QdLogSafe.Scrub(QdConnectionTesting.ScrubMessage(text, secrets));
            DbConnection connection;
            try
            {
                connection = create(dialect, resolved.ConnectionString ?? "");
            }
            catch (QdDriverMissingException missing)
            {
                return new QdConnectionTestOutcome(false, $"the {missing.Package} package is not installed");
            }
            catch (Exception ex)
            {
                return new QdConnectionTestOutcome(false, Scrub(QdConnectionTesting.DescribeConnectionError(ex, QdConnectionTesting.TargetOf(resolved), 10)));
            }
            await using (connection)
            {
                if (string.IsNullOrEmpty(resolved.ConnectionString))
                    return new QdConnectionTestOutcome(false, "this connection has no connection string to open");
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                try
                {
                    await connection.OpenAsync(timeout.Token);
                    await Scalar(connection, "SELECT 1", timeout.Token);
                    var version = await Scalar(connection, VersionQueries[dialect], timeout.Token);
                    var line = version?.Split('\n')[0].Trim();
                    return new QdConnectionTestOutcome(true, ServerVersion: string.IsNullOrEmpty(line) ? null : line[..Math.Min(line.Length, 200)]);
                }
                catch (Exception ex)
                {
                    // The driver's own error can be empty (a refused connection to localhost): when the host does not answer, say that
                    var reason = await QdConnectionTesting.PreflightAsync(resolved)
                        ?? QdConnectionTesting.DescribeConnectionError(ex, QdConnectionTesting.TargetOf(resolved), 10);
                    return new QdConnectionTestOutcome(false, Scrub(reason));
                }
            }
        };
    }

    private static async Task<string?> Scalar(DbConnection connection, string sql, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        var value = await command.ExecuteScalarAsync(ct);
        return value == null || value is DBNull ? null : Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>The connection's own secrets: the connection string and the fields that hold a password, key or token.</summary>
    private static List<string> SecretValuesOf(QdResolvedConnection resolved)
    {
        var values = new List<string>();
        if (!string.IsNullOrEmpty(resolved.ConnectionString)) values.Add(resolved.ConnectionString);
        foreach (var (key, node) in resolved.Settings)
        {
            if (node is not JsonValue v || !v.TryGetValue<string>(out var text) || text.Length < 4) continue;
            if (System.Text.RegularExpressions.Regex.IsMatch(key, "pass|key|secret|token|connectionstring", System.Text.RegularExpressions.RegexOptions.IgnoreCase)) values.Add(text);
        }
        return values;
    }

    public void Register(QdPluginContext context)
    {
        var settings = context.BootSettings(new QdPluginSettingsOptions
        {
            Title = "Databases", Description = "The database the databases plugin migrates", Settings = [.. Settings],
        });
        foreach (var dialect in QdDbConnections.Dialects) context.Builder.AddConnectionTester(dialect, SqlConnectionTester(dialect));
        var state = QdDatabasesExtensions.StateOf(context.Builder);
        state.Connections = context.Connections;

        var folder = settings.Text("migrationsFolder");
        var apply = settings.Flag("applyOnStartup", false);
        var setting = settings.Text("connection");
        var explicitName = setting.Length > 0 && setting != "none" ? setting : "";

        // An install the upgrade step did not convert yet: its old settings (stored or code options) run the one database they describe, as before
        var oldName = context.OldSetting(settings, "name");
        var oldDialect = context.OldSetting(settings, "dialect");
        var oldConnection = context.OldSetting(settings, "connectionString");
        if (setting.Length == 0 && (oldName.Length > 0 || oldDialect.Length > 0 || oldConnection.Length > 0))
        {
            RegisterOldDatabase(context, folder, apply, oldName.Length > 0 ? oldName : "main", oldDialect.Length > 0 ? oldDialect : "postgres", oldConnection);
            return;
        }

        // The migrations folder and "apply on startup" apply to the connection the setting names (the default sql connection when it is empty)
        string? path = null;
        if (folder.Length > 0)
        {
            path = Path.IsPathRooted(folder) ? folder : Path.Combine(context.DataDir, folder);
            Directory.CreateDirectory(path);
        }
        state.Target = new QdDatabasesTarget(() => explicitName.Length > 0 ? explicitName : context.Connections.ForSetting("connection")?.Name, path, apply);
    }

    /// <summary>The single database of the old settings: its own connection string, else the one of the dialect's driver plugin (installed before it: <see cref="QdPluginOrder.Driver"/>).</summary>
    private static void RegisterOldDatabase(QdPluginContext context, string folder, bool apply, string name, string dialect, string connection)
    {
        if (connection.Length == 0) connection = context.Builder.DatabaseDrivers.ConnectionString(dialect) ?? "";
        if (connection.Length == 0)
        {
            context.NeedsConfiguration(QdDatabaseDrivers.MissingConnection(dialect));
            return;
        }
        if (dialect == "sqlite" && !connection.Contains('='))
            connection = $"Data Source={(Path.IsPathRooted(connection) || connection == ":memory:" ? connection : Path.Combine(context.DataDir, connection))}";
        context.Builder.AddDatabases(b =>
        {
            b.AddDatabase(name, db =>
            {
                db.UseConnection(_ => QdDbConnections.Create(dialect, connection));
                if (apply) db.ApplyMigrationsOnStartup();
            });
            // The upgrade turns it into a stored connection of this name: it is not listed as a connection of its own
            b.Hidden.Add(name);
            if (folder.Length > 0)
            {
                var path = Path.IsPathRooted(folder) ? folder : Path.Combine(context.DataDir, folder);
                Directory.CreateDirectory(path);
                b.AddSqlFolder(name, path);
            }
        });
    }
}
