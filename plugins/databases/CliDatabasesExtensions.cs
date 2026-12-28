using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Qodalis.Cli.Connections;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Mcp;

namespace Qodalis.Cli.Plugin.Databases;

/// <summary>Registers databases and their migration sources (<see cref="CliDatabasesExtensions.AddDatabases"/>).</summary>
public sealed partial class CliDatabasesBuilder
{
    internal List<(string Name, CliMigrationDatabaseOptions Options)> Databases { get; } = [];

    /// <summary>Databases that are not listed as connections (the old single database of the plugin's old settings).</summary>
    internal HashSet<string> Hidden { get; } = [];

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_-]{0,63}$")]
    private static partial Regex DatabaseName();

    /// <summary>
    /// Registers a database (its name is used in the API, the terminal and the Console), or configures one already
    /// registered.
    /// </summary>
    /// <example><c>d.AddDatabase("main", db =&gt; db.UseConnection(_ =&gt; new NpgsqlConnection(cs)).ApplyMigrationsOnStartup())</c></example>
    public CliDatabasesBuilder AddDatabase(string name, Action<CliMigrationDatabaseOptions> configure)
    {
        if (!DatabaseName().IsMatch(name)) throw new ArgumentException($"invalid database name: {name}", nameof(name));
        var existing = Databases.FirstOrDefault(d => d.Name == name).Options;
        if (existing == null)
        {
            existing = new CliMigrationDatabaseOptions();
            Databases.Add((name, existing));
        }
        configure(existing);
        return this;
    }

    private CliMigrationDatabaseOptions Database(string name) =>
        Databases.FirstOrDefault(d => d.Name == name).Options ?? throw new ArgumentException($"unknown database: {name}");

    /// <summary>Adds a source of migrations to a database; sources apply in the order they were added.</summary>
    public CliDatabasesBuilder AddSource(string database, ICliMigrationSource source) => AddSource(database, _ => source);

    /// <summary>Adds a source created from the application's services (e.g. a store's schema).</summary>
    public CliDatabasesBuilder AddSource(string database, Func<IServiceProvider, ICliMigrationSource> source)
    {
        Database(database).Sources.Add(source);
        return this;
    }

    /// <summary>Migrations from <c>NNNN_name.up.sql</c> / <c>.down.sql</c> files in <paramref name="directory"/> (source <c>app</c> unless named).</summary>
    public CliDatabasesBuilder AddSqlFolder(string database, string directory, string sourceName = "app") =>
        AddSource(database, new CliSqlFolderMigrationSource(directory, sourceName));

    /// <summary>Migrations given in code, as source <paramref name="sourceName"/> (how plugins ship their schema).</summary>
    public CliDatabasesBuilder AddMigrations(string database, string sourceName, IReadOnlyList<CliMigration> migrations) =>
        AddSource(database, new CliCodeMigrationSource(sourceName, migrations));
}

/// <summary>Adds the databases plugin to the CLI server.</summary>
public static class CliDatabasesExtensions
{
    /// <summary>What the databases of a server share: the builder, the connections the plugin reads and what it applies at start.</summary>
    internal sealed class State
    {
        public CliDatabasesBuilder Builder { get; } = new();

        /// <summary>The plugin's view of the connections (it reads them while it registers); null: the started service only.</summary>
        public CliPluginConnections? Connections { get; set; }

        /// <summary>The connection the migrations folder and "apply on startup" apply to.</summary>
        public CliDatabasesTarget? Target { get; set; }

        /// <summary>The service, once the container built it.</summary>
        public CliDatabases? Instance { get; set; }
    }

    internal static State StateOf(CliBuilder builder)
    {
        var state = builder.Services.FirstOrDefault(d => d.ServiceType == typeof(State))?.ImplementationInstance as State;
        if (state == null)
        {
            state = new State();
            builder.Services.AddSingleton(state);
            Register(builder, state);
        }
        return state;
    }

    /// <summary>
    /// The databases plugin: the server's relational databases (PostgreSQL, MySQL, SQL Server, SQLite) with their size,
    /// connections, load and largest tables, and their migrations, applied under a lock, recorded in
    /// <c>QcliMigrations</c> / <c>QcliMigrationRuns</c>, and shown, run and rolled back from the Console, the terminal
    /// (<c>databases</c>), MCP and the API at <c>/api/v1/qcli/databases</c>. Call it several times to add databases and
    /// sources (plugins add their schema this way).
    /// </summary>
    /// <example>
    /// <code>
    /// cli.AddDatabases(d =&gt; d
    ///     .AddDatabase("main", db =&gt; db.UseConnection(_ =&gt; new NpgsqlConnection(cs)).ApplyMigrationsOnStartup())
    ///     .AddSqlFolder("main", "./migrations"));
    /// </code>
    /// </example>
    public static CliBuilder AddDatabases(this CliBuilder builder, Action<CliDatabasesBuilder> configure)
    {
        configure(StateOf(builder).Builder);
        return builder;
    }

    private static void Register(CliBuilder builder, State state)
    {
        builder.AddInstalledPlugin(typeof(CliDatabases).Assembly);
        builder.AddEventsOnce(DatabasesEvents.Source, DatabasesEvents.Declare);
        builder.AddApplicationPart(typeof(CliDatabasesController).Assembly);
        builder.AddPermissionsOnce("databases", p => p.Group("Databases")
            .Add(DatabasesPermissions.Read, "See databases, their stats and migrations")
            .Add(DatabasesPermissions.Migrate, "Apply and roll back database migrations")
            .Add(DatabasesPermissions.Query, "Run read-only queries on a connection"));
        builder.AddRoutePermission(CliDatabasesController.Prefix, DatabasesPermissions.Read, DatabasesPermissions.Migrate);

        builder.Services.AddHttpContextAccessor();
        builder.Services.AddSingleton(sp =>
        {
            var databases = new CliDatabases(
                state.Builder.Databases.Select(d => new CliMigrationRunner(d.Name, d.Options, sp)).ToList(), sp,
                state.Connections ?? new CliPluginConnections(() => builder.Connections, () => []), state.Builder.Hidden);
            state.Instance = databases;
            return databases;
        });
        // The databases added in code are listed as opaque connections once the connections service can take them
        builder.OnConnectionsStarted(_ => state.Instance?.Announce());
        builder.AddProcessor<CliDatabasesCommandProcessor>();
        builder.Services.AddMcpToolProvider<DatabasesMcpToolProvider>();
        builder.Services.AddHostedService(sp => new MigrationsStartupService(sp.GetRequiredService<CliDatabases>(), state.Target, sp.GetService<ILoggerFactory>()?.CreateLogger<CliDatabases>()));
        // The flow step databases.query, collected by the flows plugin when it is mounted (this plugin does not reference it)
        builder.Services.AddSingleton<Qodalis.Cli.Abstractions.Flows.IFlowStepProvider>(sp => new DatabasesFlowSteps(() => sp.GetRequiredService<CliDatabases>()));

        // The Console's Databases page, when the package carries its build
        builder.AddConsoleModule(DatabasesConsolePage.Module, typeof(DatabasesConsolePage).Assembly);
    }
}

/// <summary>
/// What the databases plugin applies to the connection its <c>connection</c> setting names: the migrations folder (<see cref="Folder"/>, a source <c>app</c>) and, with <see cref="Apply"/>,
/// the pending migrations at start.
/// </summary>
/// <param name="Name">The connection's name: the setting's value, else the default <c>sql</c> connection; null while there is none.</param>
/// <param name="Folder">The folder of <c>NNNN_name.up.sql</c> files, or null.</param>
/// <param name="Apply">Apply the pending migrations when the server starts.</param>
internal sealed record CliDatabasesTarget(Func<string?> Name, string? Folder, bool Apply);

/// <summary>Applies the pending migrations of the databases marked <c>ApplyOnStartup</c> before the server takes requests.</summary>
internal sealed class MigrationsStartupService(CliDatabases databases, CliDatabasesTarget? target = null, ILogger? logger = null) : IHostedService
{
    private readonly CancellationTokenSource _stopping = new();
    private readonly CancellationTokenSource _shutdown = new();
    private Task _probe = Task.CompletedTask;
    private Task _deferred = Task.CompletedTask;

    /// <summary>How long the start-up probe waits for a database to open a session.</summary>
    internal static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(15);

    /// <summary>How long the migrations of a connection that cannot be read yet (a shared settings store) wait for the connections service.</summary>
    internal static readonly TimeSpan ConnectionsTimeout = TimeSpan.FromSeconds(60);

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await databases.ApplyOnStartupAsync(cancellationToken);
        if (target != null && (target.Folder != null || target.Apply)) await ApplyToTargetAsync(mayDefer: true, cancellationToken);
        // The stores of other plugins reach their database through their own connections, which the health entries do not see: one session per database says whether it answers
        _stopping.CancelAfter(ProbeTimeout);
        _probe = Task.Run(() => databases.ProbeAsync(_stopping.Token));
    }

    /// <summary>The migrations folder and "apply on startup" go to the chosen connection only.</summary>
    private async Task ApplyToTargetAsync(bool mayDefer, CancellationToken ct)
    {
        var name = target!.Name();
        var runner = name == null ? null : databases.Database(name);
        if (name == null || runner == null)
        {
            // The records of a shared settings store cannot be read while the server registers its services: wait for the service, without holding the start up
            if (!databases.ConnectionsReady && mayDefer)
            {
                _deferred = Task.Run(() => ApplyWhenConnectionsAsync(_shutdown.Token));
                return;
            }
            logger?.LogWarning("databases: the migrations folder or apply on startup is set but the connection it applies to ({Name}) does not exist: nothing was applied", name ?? "none");
            return;
        }
        if (target.Folder != null) databases.SetSources(name, [new CliSqlFolderMigrationSource(target.Folder, "app")]);
        if (!target.Apply) return;
        var run = await databases.RunAsync(name, "up", new CliMigrationRunOptions { Trigger = "startup", Wait = true }, ct);
        if (run.Status == "failed") throw new InvalidOperationException($"migrations of {name} failed: {run.Error}");
    }

    private async Task ApplyWhenConnectionsAsync(CancellationToken ct)
    {
        try
        {
            var limit = DateTime.UtcNow + ConnectionsTimeout;
            while (!databases.ConnectionsReady && DateTime.UtcNow < limit) await Task.Delay(100, ct);
            await ApplyToTargetAsync(mayDefer: false, ct);
        }
        catch (OperationCanceledException)
        {
            // the server is stopping
        }
        catch (Exception ex)
        {
            logger?.LogError("databases: the migrations of the chosen connection were not applied: {Error}", Qodalis.Cli.Secrets.CliLogSafe.Message(ex));
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _stopping.Cancel();
        _shutdown.Cancel();
        try
        {
            await Task.WhenAll(_probe, _deferred).WaitAsync(cancellationToken);
        }
        catch (Exception)
        {
            // stopping: nothing more to say about a probe
        }
        // The databases leave the health list with the plugin (contract 38)
        databases.ClearHealth();
    }
}
