using System.Reflection;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Config;

namespace Qodalis.Server.Plugins;

/// <summary>A database driver plugin registered on the server (<see cref="QdDatabaseDrivers"/>).</summary>
public sealed class QdDatabaseDriver
{
    /// <summary>The dialect it serves (<c>postgres</c>, <c>mssql</c>), as the databases plugin and the EF Core stores name it.</summary>
    public required string Dialect { get; init; }

    /// <summary>The plugin that registered it (<c>database-postgres</c>).</summary>
    public required string Plugin { get; init; }

    /// <summary>
    /// Its connection string, used by the databases plugin and the EF Core stores of this dialect that set none of their
    /// own; null while it has none.
    /// </summary>
    public string? ConnectionString { get; init; }
}

/// <summary>
/// The database drivers installed on the server (<c>QdBuilder.DatabaseDrivers</c>): a driver plugin
/// (<see cref="QdDatabaseDriverPluginEntry"/>) registers its dialect and connection here at
/// <see cref="QdPluginOrder.Driver"/>, then the databases plugin and the EF Core stores read it while they register.
/// </summary>
public sealed class QdDatabaseDrivers
{
    private readonly Dictionary<string, QdDatabaseDriver> _drivers = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The plugin that brings each dialect's driver from the marketplace.</summary>
    public static readonly IReadOnlyDictionary<string, string> Plugins = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["postgres"] = "database-postgres",
        ["mssql"] = "database-mssql",
    };

    /// <summary>The drivers registered so far.</summary>
    public IReadOnlyList<QdDatabaseDriver> All
    {
        get
        {
            lock (_drivers) return [.. _drivers.Values];
        }
    }

    /// <summary>Registers (or replaces) the driver of its dialect.</summary>
    public void Add(QdDatabaseDriver driver)
    {
        ArgumentNullException.ThrowIfNull(driver);
        ArgumentException.ThrowIfNullOrWhiteSpace(driver.Dialect);
        lock (_drivers) _drivers[driver.Dialect] = driver;
    }

    /// <summary>The driver of <paramref name="dialect"/>; null when none is registered.</summary>
    public QdDatabaseDriver? Find(string dialect)
    {
        lock (_drivers) return _drivers.GetValueOrDefault(dialect);
    }

    /// <summary>The connection string of <paramref name="dialect"/>'s driver; null when there is no driver or it has none.</summary>
    public string? ConnectionString(string dialect) => Find(dialect)?.ConnectionString is { Length: > 0 } c ? c : null;

    /// <summary>
    /// What a plugin of <paramref name="dialect"/> without a connection of its own needs: its <c>settings.connectionString</c>,
    /// or for a dialect that has a driver plugin, that plugin's connection.
    /// </summary>
    public static string MissingConnection(string dialect) =>
        Plugins.TryGetValue(dialect, out var plugin) ? $"settings.connectionString or the {plugin} plugin's connection" : "settings.connectionString";

    /// <summary>How to get <paramref name="dialect"/>'s driver: its plugin from the marketplace, or <paramref name="package"/> in the host.</summary>
    public static string InstallHint(string dialect, string package) =>
        Plugins.TryGetValue(dialect, out var plugin)
            ? $"{package}: install the {plugin} plugin, or add the package to the host"
            : $"{package}: add it to the host, or install it with the plugin";
}

/// <summary>
/// The entry of a database driver plugin (<c>Qodalis.Server.Plugin.Database.Postgres</c>, <c>.SqlServer</c>): a package that
/// brings a dialect's ADO.NET driver and EF Core provider, so the databases plugin and the EF Core stores installed from
/// the marketplace can use that database. It shares its folder's assemblies with the other plugins
/// (<see cref="QdPluginContext.ShareAssemblies"/>), registers the dialect on <c>QdBuilder.DatabaseDrivers</c> and
/// keeps one setting, the connection the databases plugin and the stores of that dialect use unless they set their
/// own (a <c>connection</c> setting of the dialect's type: without one the plugin is <c>needs-configuration</c>, its driver still usable with the stores'
/// own connections). Declare it with <c>Order = QdPluginOrder.Driver</c>.
/// </summary>
public abstract class QdDatabaseDriverPluginEntry : IQdPluginEntry
{
    /// <param name="dialect">The dialect (<c>postgres</c>, <c>mssql</c>).</param>
    /// <param name="title">The database's name (<c>PostgreSQL</c>).</param>
    /// <param name="assemblies">The driver's assemblies (<c>Npgsql</c>, <c>Npgsql.EntityFrameworkCore.PostgreSQL</c>), checked while it registers.</param>
    protected QdDatabaseDriverPluginEntry(string dialect, string title, params string[] assemblies)
    {
        Dialect = dialect;
        Title = title;
        Assemblies = assemblies;
    }

    /// <summary>The dialect it serves.</summary>
    public string Dialect { get; }

    /// <summary>The database's name.</summary>
    public string Title { get; }

    /// <summary>The driver's assemblies.</summary>
    public IReadOnlyList<string> Assemblies { get; }

    /// <summary>
    /// Its settings: the shared connection, a <c>connection</c> of this dialect's type (empty: the default SQL connection when it is of this type; the old <c>connectionString</c>
    /// is its <c>legacy</c> form). Not required: the plugin reports <c>needs-configuration</c> itself when no connection resolves, so a default connection satisfies it.
    /// </summary>
    public IReadOnlyList<QdConfigSettingDefinition> Settings =>
    [
        new()
        {
            Key = "connection", Label = "Connection",
            Description = $"The {Title} connection of the databases plugin and the EF Core stores that use the {Dialect} dialect without a connection of their own. Empty: the default SQL connection when it is a {Title} one",
            Type = QdConfigEntryTypes.Connection, RequiresRestart = true,
            Connection = new QdConfigConnectionDeclaration
            {
                Kind = "sql", Types = [Dialect], Optional = true, NoneLabel = "None (needs a connection)", Legacy = new QdConnectionLegacy { From = "connectionString", Type = Dialect },
            },
        },
    ];

    public void Register(QdPluginContext context)
    {
        context.ShareAssemblies();
        // A broken install fails the plugin now, with the assembly it lacks, not the stores later
        var own = GetType().Assembly;
        foreach (var name in Assemblies)
        {
            if (!QdPluginLoadContext.HostHas(name) && !InFolder(own, name))
                throw new InvalidOperationException($"the {Dialect} driver is incomplete: {name} is missing (reinstall the {context.PluginId} plugin)");
        }
        var settings = context.BootSettings(new QdPluginSettingsOptions
        {
            Title = $"{Title} driver", Description = $"The {Title} driver of the databases plugin and the EF Core stores", Settings = [.. Settings],
        });
        // The connection the setting names, else the old connection string while the upgrade step has not converted it, else the default SQL connection of this type
        var named = settings.Text("connection");
        string? connection = null;
        if (named.Length > 0 && named != "none") connection = ConnectionStringOf(context, named);
        else if (named.Length == 0)
        {
            connection = context.OldSetting(settings, "connectionString") is { Length: > 0 } old ? old : null;
            connection ??= context.Connections.ForSetting("connection")?.ConnectionString;
        }
        context.Builder.DatabaseDrivers.Add(new QdDatabaseDriver
        {
            Dialect = Dialect, Plugin = context.PluginId, ConnectionString = string.IsNullOrEmpty(connection) ? null : connection,
        });
        if (string.IsNullOrEmpty(connection)) context.NeedsConfiguration(named == "none" ? "settings.connection: no connection chosen" : "settings.connection");
    }

    private static string? ConnectionStringOf(QdPluginContext context, string name)
    {
        try { return context.Connections.Resolve(name)?.ConnectionString; }
        catch (Exception e) { context.Logger.LogWarning("the connection {Name} cannot be resolved: {Error}", name, Qodalis.Server.Secrets.QdLogSafe.Message(e)); return null; }
    }

    private static bool InFolder(Assembly own, string name) =>
        System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(own) is QdPluginLoadContext context
        && context.ResolveManaged(new AssemblyName(name)) != null;
}
