using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Plugins;

namespace Qodalis.Server.Plugin.Databases.EfCore;

/// <summary>
/// The EF Core provider of a dialect, found at runtime (the host's package, the driver plugin's: database-postgres,
/// database-mssql, or one installed with the plugin): sqlite
/// (<c>Microsoft.EntityFrameworkCore.Sqlite</c>), postgres (<c>Npgsql.EntityFrameworkCore.PostgreSQL</c>) and mssql
/// (<c>Microsoft.EntityFrameworkCore.SqlServer</c>).
/// </summary>
public static class QdEfDialects
{
    /// <summary>The dialects an entry's <c>dialect</c> setting accepts.</summary>
    public static readonly IReadOnlyList<string> All = ["sqlite", "postgres", "mssql"];

    private static readonly Dictionary<string, (string Assembly, string Type, string Method)> Providers = new()
    {
        ["sqlite"] = ("Microsoft.EntityFrameworkCore.Sqlite", "Microsoft.EntityFrameworkCore.SqliteDbContextOptionsBuilderExtensions", "UseSqlite"),
        ["postgres"] = ("Npgsql.EntityFrameworkCore.PostgreSQL", "Microsoft.EntityFrameworkCore.NpgsqlDbContextOptionsBuilderExtensions", "UseNpgsql"),
        ["mssql"] = ("Microsoft.EntityFrameworkCore.SqlServer", "Microsoft.EntityFrameworkCore.SqlServerDbContextOptionsExtensions", "UseSqlServer"),
    };

    /// <summary>
    /// Points <paramref name="options"/> at <paramref name="connectionString"/> with the dialect's provider. Throws
    /// <see cref="InvalidOperationException"/> for an unknown dialect or a provider that is not installed.
    /// </summary>
    public static void Use(DbContextOptionsBuilder options, string dialect, string connectionString) =>
        UseMethod(dialect).Invoke(null, [options, connectionString, null]);

    /// <summary>
    /// Throws <see cref="InvalidOperationException"/> for an unknown dialect or a provider that is not installed. The
    /// entries check it while they register, so a missing provider fails the plugin instead of the server's start
    /// (the context's options are only built when a store is first resolved).
    /// </summary>
    public static void EnsureInstalled(string dialect) => UseMethod(dialect);

    private static MethodInfo UseMethod(string dialect)
    {
        if (!Providers.TryGetValue(dialect, out var p)) throw new InvalidOperationException($"unknown dialect: {dialect} ({string.Join(", ", All)})");
        // The copy this plugin's load context sees: another plugin's copy has other EF Core types
        var assembly = QdPluginLoadContext.FindAssembly(p.Assembly, typeof(QdEfDialects).Assembly);
        return assembly?.GetType(p.Type)?.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .FirstOrDefault(m => m.Name == p.Method && !m.IsGenericMethod && m.GetParameters() is var ps && ps.Length == 3
                && ps[0].ParameterType == typeof(DbContextOptionsBuilder) && ps[1].ParameterType == typeof(string))
            ?? throw new InvalidOperationException($"the {dialect} provider is not installed ({QdDatabaseDrivers.InstallHint(dialect, p.Assembly)})");
    }

}

/// <summary>The database settings of the EF Core stores' entries (users tokens, audit, jobs, files, public API usage, ...).</summary>
public static class QdEfPluginEntries
{
    /// <summary>
    /// <c>connection</c> (a SQL connection: postgres, mssql or sqlite; empty: the plugin's own SQLite file when it exists, else the default SQL connection, else the plugin needs configuration; <c>none</c>:
    /// the plugin's own SQLite file) and <c>tablePrefix</c>. The old <c>dialect</c> and <c>connectionString</c> (a secret; for SQLite a file, relative to the plugin's data
    /// directory; empty: the dialect's driver plugin's connection) are the <c>legacy</c> form of <c>connection</c>: the upgrade step turns them into a connection.
    /// </summary>
    public static List<QdConfigSettingDefinition> DatabaseSettings(string sqliteFile) =>
    [
        new()
        {
            Key = "connection", Label = "Database",
            Description = $"The SQL connection that keeps this plugin's data (SQLite, PostgreSQL or SQL Server). Empty: its own SQLite file when it already has one ({sqliteFile} in the plugin data folder), else the default SQL connection (the first database the host added in code, while no other default is set); None: its own file when it has one, else it needs a connection",
            Type = QdConfigEntryTypes.Connection, RequiresRestart = true,
            Connection = new QdConfigConnectionDeclaration
            {
                Kind = "sql", Optional = true, NoneLabel = "None (its own SQLite file, else needs a connection)",
                Legacy = new QdConnectionLegacy
                {
                    From = "connectionString", TypeFrom = "dialect", TypeDefault = "sqlite",
                    FieldDefaults = new Dictionary<string, string> { ["file"] = sqliteFile }, EmptyMeans = "default",
                    // An empty connection string of the old postgres or mssql dialect was the driver plugin's connection (.NET only)
                    EmptyMeansByType = new Dictionary<string, string> { ["postgres"] = "database-postgres", ["mssql"] = "database-mssql" },
                },
            },
        },
        new()
        {
            Key = "tablePrefix", Label = "Table prefix", Description = "Prepended to the tables' names", Type = QdConfigEntryTypes.String,
            Default = QdTableNames.DefaultPrefix, RequiresRestart = true, Validation = new QdConfigValidation { Max = 30 },
        },
    ];

    /// <summary>
    /// The settings of a store that is its own settings store (the config store: <c>dialect</c>, <c>connectionString</c> and <c>tablePrefix</c>, read from
    /// <c>plugin-settings.json</c> and never from the connections, which are kept in the settings store it sets up).
    /// </summary>
    public static List<QdConfigSettingDefinition> OwnDatabaseSettings(string sqliteFile) =>
    [
        new()
        {
            Key = "dialect", Label = "Dialect", Type = QdConfigEntryTypes.Enum, Default = "sqlite", RequiresRestart = true,
            Validation = new QdConfigValidation { Options = [.. QdEfDialects.All] },
        },
        new()
        {
            Key = "connectionString", Label = "Connection",
            Description = $"A connection string (postgres, mssql), or the SQLite file (relative: the plugin data folder, e.g. {sqliteFile}); kept as a secret. Empty: the connection of the dialect's driver plugin (database-postgres, database-mssql)",
            Type = QdConfigEntryTypes.Secret, RequiresRestart = true,
        },
        DatabaseSettings(sqliteFile)[1],
    ];

    private static Action<QdTableNameOptions> TablesOf(string prefix) => o =>
    {
        if (prefix.Length > 0) o.TablePrefix = prefix;
    };

    /// <summary>Why a store whose <c>connection</c> is <c>none</c> and that has no file of its own needs configuration.</summary>
    internal const string NoConnectionChosen = "settings.connection: no connection chosen";

    private static string SqliteConnectionString(QdPluginContext context, string connection)
    {
        if (connection.Contains('=')) return connection;
        var file = Path.IsPathRooted(connection) || connection == ":memory:" ? connection : Path.Combine(context.DataDir, connection);
        return $"Data Source={file}";
    }

    /// <summary>
    /// Registers an EF Core store's settings (kept in <c>plugin-settings.json</c>, read now: the store is set up while the services are registered) and returns how to configure
    /// its context, or null while the connection is missing (the plugin is then <c>needs-configuration</c>). The database is, in this order:
    /// <list type="number">
    /// <item>the connection the <c>connection</c> setting names (its type is the dialect; a type without an EF Core dialect needs configuration). A database the host added in code
    /// (<c>AddDatabases</c>) counts: it is declared before the plugins register and gives its live connection string once the services started;</item>
    /// <item>the old <c>dialect</c> and <c>connectionString</c> (stored, or code options) while the upgrade step has not turned them into a connection (an empty string: the dialect's driver plugin's connection);</item>
    /// <item><c>none</c>: what the plugin did with nothing configured: its own SQLite file (<paramref name="sqliteFile"/> in its data folder) when that already exists, else it needs configuration;</item>
    /// <item>that file when it already exists (an install keeps the storage it has, whatever the default connection is);</item>
    /// <item>the default SQL connection (the first database added in code is the default while no other default is set);</item>
    /// <item>otherwise the plugin needs configuration (<c>settings.connection</c>): the server has no database of its own.</item>
    /// </list>
    /// When the connections cannot be read while the plugin registers (a shared settings store), the connection is resolved when the context is first built.
    /// </summary>
    public static (QdStoredConfigProvider Settings, Action<DbContextOptionsBuilder>? Configure, Action<QdTableNameOptions> Tables) EfStore(
        this QdPluginContext context, string title, string description, string sqliteFile, IEnumerable<QdConfigSettingDefinition>? more = null)
    {
        var settings = context.BootSettings(new QdPluginSettingsOptions
        {
            Title = title, Description = description, Settings = [.. DatabaseSettings(sqliteFile), .. more ?? []],
        });
        var tables = TablesOf(settings.Text("tablePrefix"));
        var named = settings.Text("connection");
        var ownFile = $"Data Source={Path.Combine(context.DataDir, sqliteFile)}";
        (QdStoredConfigProvider, Action<DbContextOptionsBuilder>?, Action<QdTableNameOptions>) OwnFile()
        {
            QdEfDialects.EnsureInstalled("sqlite");
            return (settings, o => QdEfDialects.Use(o, "sqlite", ownFile), tables);
        }
        (QdStoredConfigProvider, Action<DbContextOptionsBuilder>?, Action<QdTableNameOptions>) Missing(string reason)
        {
            context.NeedsConfiguration(reason);
            return (settings, null, tables);
        }

        // 1. The connection the setting names
        if (named.Length > 0 && named != "none")
        {
            if (!context.Connections.CanRead) return (settings, UseOnce(context, named), tables);
            // A database the host added in code is listed once the services started: its type and connection string are known then
            if (!context.Connections.Ready && context.Connections.Get(named) is { Opaque: true }) return (settings, UseOnce(context, named), tables);
            var chosen = Describe(context, named);
            if (chosen.Problem != null) return Missing(chosen.Problem);
            QdEfDialects.EnsureInstalled(chosen.Dialect!);
            return (settings, o => QdEfDialects.Use(o, chosen.Dialect!, chosen.ConnectionString!), tables);
        }

        // 2. The old values of an install the upgrade step has not converted yet: what it used until now
        var oldDialect = context.OldSetting(settings, "dialect");
        var oldConnection = context.OldSetting(settings, "connectionString");
        if (named.Length == 0 && (oldDialect.Length > 0 || oldConnection.Length > 0))
        {
            var dialect = oldDialect.Length > 0 ? oldDialect : "sqlite";
            // Its own connection, else the one of the dialect's driver plugin (installed before it: QdPluginOrder.Driver)
            var connection = oldConnection.Length > 0 ? oldConnection : context.Builder.DatabaseDrivers.ConnectionString(dialect) ?? "";
            if (connection.Length == 0)
                return dialect == "sqlite" && File.Exists(Path.Combine(context.DataDir, sqliteFile)) ? OwnFile() : Missing(QdDatabaseDrivers.MissingConnection(dialect));
            // A missing provider fails this plugin now, not the server's start when the store is first resolved
            QdEfDialects.EnsureInstalled(dialect);
            if (dialect == "sqlite") connection = SqliteConnectionString(context, connection);
            return (settings, o => QdEfDialects.Use(o, dialect, connection), tables);
        }

        // 3. none: what the plugin did with nothing configured: its own file when it has one, else it needs configuration (never the default connection)
        if (named == "none") return File.Exists(Path.Combine(context.DataDir, sqliteFile)) ? OwnFile() : Missing(NoConnectionChosen);
        // 4. the file it has (an install keeps the storage it has, whatever the default connection is)
        if (File.Exists(Path.Combine(context.DataDir, sqliteFile))) return OwnFile();

        // 5. The default SQL connection
        if (!context.Connections.CanRead)
            return (settings, UseOnce(context, ""), tables);
        var fallback = context.Connections.ForSetting("connection");
        // 6. Nothing is configured: the plugin needs configuration (the server has no database of its own)
        if (fallback == null) return Missing("settings.connection");
        if (fallback.Opaque && !context.Connections.Ready) return (settings, UseOnce(context, ""), tables);
        var described = Describe(context, fallback.Name);
        if (described.Problem != null) return Missing(described.Problem);
        QdEfDialects.EnsureInstalled(described.Dialect!);
        return (settings, o => QdEfDialects.Use(o, described.Dialect!, described.ConnectionString!), tables);
    }

    /// <summary>The dialect and connection string of a connection, or why it cannot keep an EF Core store.</summary>
    private static (string? Dialect, string? ConnectionString, string? Problem) Describe(QdPluginContext context, string name)
    {
        if (!context.Connections.CanRead) return (null, null, $"settings.connection (the connections are not available yet: the connection {name} is used once the server started)");
        var record = context.Connections.Get(name);
        if (record == null) return (null, null, $"settings.connection (there is no connection {name})");
        if (record.Kind != "sql" || !QdEfDialects.All.Contains(record.Type))
            return (null, null, $"settings.connection (no driver installed for the {record.Type} type: the connection {name} cannot keep this store)");
        string? connectionString;
        try { connectionString = record.Opaque ? context.Connections.LiveConnectionString(name) : context.Connections.Resolve(name)?.ConnectionString; }
        catch (Exception e) { return (null, null, $"settings.connection (the connection {name} cannot be resolved: {Qodalis.Server.Secrets.QdLogSafe.Message(e)})"); }
        if (string.IsNullOrEmpty(connectionString))
            return (null, null, record.Opaque
                ? $"settings.connection (the connection {name} is held in code and gives no connection string)"
                : $"settings.connection (the connection {name} has no connection string)");
        return (record.Type, connectionString, null);
    }

    /// <summary>
    /// How to point a context at the connection once the server started: <paramref name="name"/>, or the default SQL one (empty). Chosen the first time a context is built and
    /// kept until the next start (the setting needs a restart; a store that builds its options on every use, the migrations, must not move to another database while it runs).
    /// A build that finds no connection yet is not remembered.
    /// </summary>
    private static Action<DbContextOptionsBuilder> UseOnce(QdPluginContext context, string name)
    {
        var chosen = new Lazy<(string Dialect, string ConnectionString)>(() =>
        {
            var target = name.Length > 0 ? name : context.Connections.ForSetting("connection")?.Name
                ?? throw new InvalidOperationException("settings.connection: no connection is chosen and there is no default SQL connection");
            var described = Describe(context, target);
            if (described.Problem != null) throw new InvalidOperationException(described.Problem);
            QdEfDialects.EnsureInstalled(described.Dialect!);
            return (described.Dialect!, described.ConnectionString!);
        }, LazyThreadSafetyMode.PublicationOnly);
        return options =>
        {
            var (dialect, connectionString) = chosen.Value;
            QdEfDialects.Use(options, dialect, connectionString);
        };
    }

    /// <summary>
    /// For a store that is its own settings store (the config store): its <c>dialect</c>, <c>connectionString</c> (a secret; empty: the dialect's driver plugin's connection) and
    /// <c>tablePrefix</c>, read from <c>plugin-settings.json</c>; never a connection, which would be kept in the store this one sets up.
    /// </summary>
    public static (QdStoredConfigProvider Settings, Action<DbContextOptionsBuilder>? Configure, Action<QdTableNameOptions> Tables) OwnEfStore(
        this QdPluginContext context, string title, string description, string sqliteFile, IEnumerable<QdConfigSettingDefinition>? more = null)
    {
        var settings = context.BootSettings(new QdPluginSettingsOptions
        {
            Title = title, Description = description, Settings = [.. OwnDatabaseSettings(sqliteFile), .. more ?? []],
        });
        var dialect = settings.Text("dialect") is { Length: > 0 } d ? d : "sqlite";
        // Its own connection, else the one of the dialect's driver plugin (installed before it: QdPluginOrder.Driver)
        var connection = settings.Text("connectionString") is { Length: > 0 } own ? own : context.Builder.DatabaseDrivers.ConnectionString(dialect) ?? "";
        var tables = TablesOf(settings.Text("tablePrefix"));
        if (connection.Length == 0)
        {
            context.NeedsConfiguration(QdDatabaseDrivers.MissingConnection(dialect));
            return (settings, null, tables);
        }
        QdEfDialects.EnsureInstalled(dialect);
        if (dialect == "sqlite" && !connection.Contains('='))
        {
            var file = Path.IsPathRooted(connection) || connection == ":memory:" ? connection : Path.Combine(context.DataDir, connection);
            connection = $"Data Source={file}";
        }
        return (settings, o => QdEfDialects.Use(o, dialect, connection), tables);
    }
}
