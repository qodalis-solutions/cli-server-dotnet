using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Qodalis.Cli.Abstractions.Audit;
using Qodalis.Cli.Abstractions.Connections;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Connections;
using Qodalis.Cli.Secrets;

namespace Qodalis.Cli.Plugin.Databases;

/// <summary>The last run of a database, in the overview.</summary>
public sealed class CliMigrationLastRun
{
    public required string Id { get; init; }
    public required string Direction { get; init; }
    public required string Status { get; init; }
    public required string StartedAt { get; init; }
    public required string Trigger { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FinishedAt { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Actor { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Error { get; init; }
}

/// <summary>A database in the list (<c>GET /api/v1/qcli/databases</c>).</summary>
public sealed class CliDatabaseSummary
{
    public required string Name { get; init; }
    public required string Dialect { get; init; }
    public required IReadOnlyList<string> Sources { get; init; }
    public int Applied { get; init; }
    public int Pending { get; init; }

    /// <summary>Migrations <c>changed</c>, <c>missing</c> or <c>failed</c>.</summary>
    public int Problems { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CliMigrationLastRun? LastRun { get; init; }

    /// <summary>Size in bytes (best effort: left out when it cannot be read).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? SizeBytes { get; init; }

    /// <summary>Set when the database could not be read (down, wrong credentials).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Error { get; init; }

    /// <summary>False for a SQL connection nobody looked into yet: it is listed by name, its migration counts are not read (it is opened when someone opens it); left out once it is open.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Opened { get; init; }
}

/// <summary>A SQL connection as the list shows it (<see cref="CliDatabases.SqlConnections"/>).</summary>
/// <param name="Name">The connection's name.</param>
/// <param name="Dialect">Its dialect (<c>postgres</c>, <c>mysql</c>, <c>mssql</c>, <c>sqlite</c>).</param>
/// <param name="Opaque">Registered as a live object in code (no fields to show).</param>
/// <param name="Opened">A runner exists (registered in code, or opened by a first call).</param>
/// <param name="IsDefault">The default of the <c>sql</c> kind.</param>
public sealed record CliSqlConnectionListing(string Name, string Dialect, bool Opaque, bool Opened, bool IsDefault);

/// <summary>
/// The databases: the ones added in code (<see cref="CliDatabasesExtensions.AddDatabases"/>) and the SQL connections of the server (stored, or declared in code), opened on first use
/// (<see cref="Database"/>) with the ADO.NET driver of their dialect and kept until the connection changes or goes away. Their stats, and what happens around a migration run: the
/// <c>databases:migration-run</c> event (audience <c>databases:read</c>) and the audit entry (<c>migrations.up</c> / <c>migrations.down</c>).
/// </summary>
public sealed class CliDatabases : IDisposable
{
    /// <summary>The event published after every migration run.</summary>
    public const string RunEvent = "databases:migration-run";

    private readonly object _lock = new();
    private readonly OrderedDictionary<string, CliMigrationRunner> _runners;
    private readonly HashSet<string> _opened = [];
    private readonly HashSet<string> _announced = [];
    private readonly HashSet<string> _hidden;
    private readonly Dictionary<string, List<ICliMigrationSource>> _pendingSources = [];
    private readonly IServiceProvider _services;
    private readonly CliPluginConnections _connections;
    private readonly ILogger<CliDatabases>? _logger;
    private IDisposable? _subscription;

    /// <param name="runners">The databases added in code.</param>
    /// <param name="services">The server's services.</param>
    /// <param name="connections">The server's connections (without: only the databases in <paramref name="runners"/> exist).</param>
    /// <param name="hidden">Databases of <paramref name="runners"/> that are not listed as connections (the old single database of the plugin's old settings: the upgrade turns it into a stored connection of the same name).</param>
    public CliDatabases(IEnumerable<CliMigrationRunner> runners, IServiceProvider services, CliPluginConnections? connections = null, IEnumerable<string>? hidden = null)
    {
        _runners = new OrderedDictionary<string, CliMigrationRunner>();
        foreach (var runner in runners) _runners[runner.Name] = runner;
        _services = services;
        _connections = connections ?? new CliPluginConnections(() => null, () => []);
        _hidden = [.. hidden ?? []];
        _logger = services.GetService<ILogger<CliDatabases>>();
        ListInHealth();
        Announce();
    }

    private static readonly Dictionary<string, string> DialectLabels = new() { ["postgres"] = "PostgreSQL", ["mysql"] = "MySQL", ["mssql"] = "SQL Server", ["sqlite"] = "SQLite" };

    private List<CliMigrationRunner> Snapshot()
    {
        lock (_lock) return [.. _runners.Values];
    }

    /// <summary>
    /// Lists every database as <c>databases:&lt;name&gt;</c> in the health list (contract 37): <c>unknown</c> until a session was opened on it (the start-up probe, a migration run,
    /// stats, the overview, the flow step), <c>ok</c> after one opened, <c>failing</c> when opening one failed. The stores of other plugins that keep their own tables in the database
    /// (Entity Framework contexts on its connection string) do not go through these sessions and are not seen here: that is why the plugin probes each database once at start
    /// (<see cref="ProbeAsync"/>), so a database the server's own stores use is <c>ok</c> (or <c>failing</c>) right after the start, as in the Node server, whose stores share the connection.
    /// </summary>
    private void ListInHealth()
    {
        foreach (var runner in Snapshot()) RegisterHealth(runner);
    }

    private void RegisterHealth(CliMigrationRunner runner)
    {
        var health = _services.GetService<Qodalis.Cli.Abstractions.Health.ICliServiceHealth>();
        string? label = null;
        try
        {
            label = DialectLabels.GetValueOrDefault(runner.Dialect, runner.Dialect);
        }
        catch (Exception)
        {
            // a missing driver: the entry is listed without it and fails on its first use
        }
        runner.Health = Qodalis.Cli.Abstractions.Health.CliPluginHealth.Register(health, $"databases:{runner.Name}", $"Database: {runner.Name}", label);
    }

    /// <summary>
    /// Lists the databases added in code as opaque <c>sql</c> connections of their dialect (a live object: no fields) once the connections service started, and starts listening to its
    /// changes. A database whose name is a stored connection's is not listed (a warning says so, the connection keeps its name). Run again by the server when the service starts.
    /// </summary>
    internal void Announce()
    {
        if (!_connections.Ready) return;
        EnsureSubscribed();
        foreach (var runner in Snapshot())
        {
            lock (_lock)
            {
                if (_opened.Contains(runner.Name) || _hidden.Contains(runner.Name) || _announced.Contains(runner.Name)) continue;
            }
            if (_connections.Get(runner.Name) != null)
            {
                _logger?.LogWarning("databases: the database {Name} added in code has the name of a connection: it is not listed as a connection of its own", runner.Name);
                lock (_lock) _announced.Add(runner.Name);
                continue;
            }
            string dialect;
            try
            {
                dialect = runner.Dialect;
            }
            catch (Exception ex)
            {
                _logger?.LogDebug("databases: the database {Name} added in code is not listed as a connection: {Error}", runner.Name, CliLogSafe.Message(ex));
                continue;
            }
            try
            {
                _connections.RegisterExternal(runner.Name, dialect, "sql", CliConnectionOrigins.Code, opaque: true);
                lock (_lock) _announced.Add(runner.Name);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning("databases: the database {Name} could not be listed as a connection: {Error}", runner.Name, CliLogSafe.Message(ex));
            }
        }
    }

    /// <summary>Starts listening to the connections' changes (once, as soon as the service started: a plugin reads its connection before that).</summary>
    private void EnsureSubscribed()
    {
        if (_subscription != null || !_connections.Ready) return;
        lock (_lock)
        {
            if (_subscription != null) return;
            _subscription = _connections.OnChange((name, change) =>
            {
                if (change is CliConnectionChanges.Updated or CliConnectionChanges.Deleted) CloseOpened(name);
            });
        }
    }

    /// <summary>Drops the runner opened for a stored connection that changed or went away: the next call opens it again (or finds nothing).</summary>
    private void CloseOpened(string name)
    {
        CliMigrationRunner? runner;
        lock (_lock)
        {
            if (!_opened.Remove(name)) return;
            _runners.Remove(name, out runner);
        }
        runner?.Health?.Unregister();
    }

    /// <summary>The migration sources a stored connection's runner gets whenever it is opened, and now when it is open (a database added in code gets them now).</summary>
    internal void SetSources(string name, IReadOnlyList<ICliMigrationSource> sources)
    {
        lock (_lock)
        {
            _pendingSources[name] = [.. sources];
            if (_runners.TryGetValue(name, out var runner))
                foreach (var source in sources) runner.AddSource(source);
        }
    }

    /// <summary>Whether the connections service started (a stored connection can be resolved by name).</summary>
    internal bool ConnectionsReady => _connections.Ready;

    /// <summary>
    /// Opens one session on every database, so each health entry says whether it can be reached; the failure is on the entry, never thrown. Run in the
    /// background at start, so a database that does not answer never delays the server.
    /// </summary>
    public async Task ProbeAsync(CancellationToken ct = default)
    {
        await Task.WhenAll(Snapshot().Select(async runner =>
        {
            try
            {
                await runner.WithSessionAsync(_ => Task.FromResult(0), ct);
            }
            catch (Exception ex)
            {
                // The entry carries the failure (a connection that did not open); a probe that was cancelled says nothing
                _logger?.LogDebug("databases: the start-up probe of {Database} did not open a session: {Type}: {Error}", runner.Name, ex.GetType().Name, CliLogSafe.Message(ex));
            }
        }));
    }

    /// <summary>Takes the entries out of the health list (the plugin stops).</summary>
    internal void ClearHealth()
    {
        foreach (var runner in Snapshot()) runner.Health?.Unregister();
    }

    /// <summary>Stops listening to the connections.</summary>
    public void Dispose()
    {
        _subscription?.Dispose();
        _subscription = null;
    }

    /// <summary>The runners there are now: the databases added in code and the stored connections opened so far (see <see cref="SqlConnections"/> for all of them).</summary>
    public IReadOnlyList<CliMigrationRunner> Databases => Snapshot();

    /// <summary>The name of the default <c>sql</c> connection; without one, the only database there is.</summary>
    public string? DefaultName()
    {
        if (_connections.DefaultOf("sql")?.Name is { Length: > 0 } fromConnections) return fromConnections;
        var all = SqlConnections();
        return all.Count == 1 ? all[0].Name : null;
    }

    /// <summary>
    /// Every SQL connection by name, without opening any: the databases added in code (first, in the order they were added), then the stored ones by name.
    /// </summary>
    public IReadOnlyList<CliSqlConnectionListing> SqlConnections()
    {
        EnsureSubscribed();
        var records = _connections.Ready ? _connections.List(kind: "sql").Items.ToDictionary(r => r.Name) : [];
        var output = new OrderedDictionary<string, CliSqlConnectionListing>();
        List<(CliMigrationRunner Runner, bool Opened)> runners;
        lock (_lock) runners = [.. _runners.Values.Select(r => (r, _opened.Contains(r.Name)))];
        foreach (var (runner, opened) in runners)
        {
            if (opened) continue;
            string dialect;
            try
            {
                dialect = runner.Dialect;
            }
            catch (Exception)
            {
                dialect = "unknown";
            }
            records.TryGetValue(runner.Name, out var record);
            output[runner.Name] = new CliSqlConnectionListing(runner.Name, dialect, record == null || record.Opaque, true, record?.IsDefault == true);
        }
        foreach (var record in records.Values)
            if (!output.ContainsKey(record.Name))
                output[record.Name] = new CliSqlConnectionListing(record.Name, record.Type, record.Opaque, runners.Any(r => r.Runner.Name == record.Name), record.IsDefault);
        return [.. output.Values];
    }

    /// <summary>
    /// The migration runner of a database: one added in code, or a stored <c>sql</c> connection opened now (on the first call, then kept). No name: the default <c>sql</c> connection.
    /// Null for an unknown name (or a connection that is not a SQL one).
    /// </summary>
    /// <exception cref="InvalidOperationException">The connection's driver is not installed (the message names the package).</exception>
    /// <exception cref="CliMigrationException">The connection cannot be opened (500).</exception>
    public CliMigrationRunner? Database(string? name = null)
    {
        EnsureSubscribed();
        var target = name ?? DefaultName();
        if (target == null) return null;
        lock (_lock)
        {
            if (_runners.TryGetValue(target, out var known)) return known;
            return Open(target);
        }
    }

    private CliMigrationRunner? Open(string name)
    {
        var resolved = _connections.Resolve(name, "sql");
        if (resolved == null || resolved.Opaque) return null;
        if (string.IsNullOrEmpty(resolved.ConnectionString)) throw new CliMigrationException($"the connection {name} has no connection string to open", 500);
        var dialect = resolved.Type;
        var connectionString = resolved.ConnectionString;
        // A driver that is not installed says so as it is (it names the package); anything else the driver says may quote the connection
        var options = new CliMigrationDatabaseOptions().UseConnection(_ =>
        {
            try
            {
                return CliDbConnections.Create(dialect, connectionString);
            }
            catch (Exception ex) when (ex is not InvalidOperationException)
            {
                throw new CliMigrationException($"could not open the database {name}: {CliLogSafe.Message(ex)}", 500);
            }
        });
        if (_pendingSources.TryGetValue(name, out var sources)) foreach (var source in sources) options.WithSource(source);
        var runner = new CliMigrationRunner(name, options, _services);
        _runners[name] = runner;
        _opened.Add(name);
        RegisterHealth(runner);
        return runner;
    }

    /// <summary>The database, or a 404 <see cref="CliMigrationException"/>.</summary>
    public CliMigrationRunner Require(string name) =>
        Database(name) ?? throw new CliMigrationException($"unknown database: {name}", 404);

    /// <summary>Every SQL connection: the opened ones with their migration counts, last run and size, the others by name only (<c>Opened</c> false); a database that cannot be read carries its error.</summary>
    public async Task<List<CliDatabaseSummary>> OverviewAsync(CancellationToken ct = default)
    {
        var listing = SqlConnections();
        return (await Task.WhenAll(listing.Select(async c =>
        {
            CliMigrationRunner? runner;
            lock (_lock) runner = _runners.GetValueOrDefault(c.Name);
            return runner != null
                ? await SummarizeAsync(runner, ct)
                : new CliDatabaseSummary { Name = c.Name, Dialect = c.Dialect, Sources = [], Opened = false };
        }))).ToList();
    }

    /// <summary>One database's counts, last run and size, or its error.</summary>
    public Task<CliDatabaseSummary> SummaryAsync(string name, CancellationToken ct = default) => SummarizeAsync(Require(name), ct);

    /// <summary>A database's stats: size, connections, load counters, largest tables.</summary>
    public Task<CliDatabaseStats> StatsAsync(string name, CancellationToken ct = default) => Require(name).StatsAsync(ct);

    private static async Task<CliDatabaseSummary> SummarizeAsync(CliMigrationRunner db, CancellationToken ct)
    {
        try
        {
            var states = await db.StatusAsync(ct);
            var last = (await db.RunsAsync(1, 0, ct)).Items.FirstOrDefault();
            long? size;
            try
            {
                size = await db.SizeAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                size = null;
            }
            return new CliDatabaseSummary
            {
                Name = db.Name,
                Dialect = db.Dialect,
                Sources = db.SourceNames,
                Applied = states.Count(s => s.Status == CliMigrationStatus.Applied),
                Pending = states.Count(s => s.Status is CliMigrationStatus.Pending or CliMigrationStatus.Failed),
                Problems = states.Count(s => s.Status is CliMigrationStatus.Changed or CliMigrationStatus.Missing or CliMigrationStatus.Failed),
                LastRun = last == null
                    ? null
                    : new CliMigrationLastRun
                    {
                        Id = last.Id,
                        Direction = last.Direction,
                        Status = last.Status,
                        StartedAt = last.StartedAt,
                        Trigger = last.Trigger,
                        FinishedAt = last.FinishedAt,
                        Actor = last.Actor,
                        Error = last.Error,
                    },
                SizeBytes = size,
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            string dialect;
            try
            {
                dialect = db.Dialect;
            }
            catch (Exception)
            {
                dialect = "unknown";
            }
            return new CliDatabaseSummary
            {
                Name = db.Name,
                Dialect = dialect,
                Sources = db.SourceNames,
                Error = ex.Message,
            };
        }
    }

    /// <summary>Runs up or down on a database, then publishes the event and writes the audit entry.</summary>
    public async Task<CliMigrationRun> RunAsync(string name, string direction, CliMigrationRunOptions options, CancellationToken ct = default)
    {
        var db = Require(name);
        var run = direction == "down" ? await db.DownAsync(options, ct) : await db.UpAsync(options, ct);
        var summary = run.Applied.Count == 0 ? "nothing to do" : string.Join(", ", run.Applied.Select(a => $"{a.Source}:{a.Id}"));

        var events = _services.GetService<ICliEventBus>().ForSource(DatabasesEvents.Source);
        if (events != null)
        {
            var data = new Dictionary<string, object?>
            {
                ["database"] = name,
                ["run"] = run.Id,
                ["direction"] = direction,
                ["status"] = run.Status,
                ["count"] = run.Applied.Count,
            };
            if (run.Error != null) data["error"] = run.Error;
            await events.PublishAsync(RunEvent, data, CliEventAudience.WithPermission(DatabasesPermissions.Read));
        }

        var audit = _services.GetService<IAuditStore>();
        if (audit != null)
        {
            try
            {
                await audit.LogAsync(new AuditEntry
                {
                    Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    Event = $"migrations.{direction}",
                    Username = run.Actor ?? run.Trigger,
                    Actor = run.Actor,
                    Target = $"database:{name}",
                    Details = run.Status == "failed" ? $"{summary}; failed: {run.Error}" : summary,
                    Properties = new()
                    {
                        ["run"] = run.Id,
                        ["status"] = run.Status,
                        ["trigger"] = run.Trigger,
                        ["applied"] = run.Applied.Count,
                    },
                });
            }
            catch (Exception ex)
            {
                _logger?.LogWarning("Could not write the audit entry of migration run {Run}: {Type}: {Error}", run.Id, ex.GetType().Name, CliLogSafe.Message(ex));
            }
        }
        return run;
    }

    /// <summary>
    /// Applies the pending migrations of the databases marked <c>ApplyOnStartup</c>, one after another, waiting for
    /// another process's run.
    /// </summary>
    /// <exception cref="InvalidOperationException">A run failed (the first failure).</exception>
    public async Task<List<CliMigrationRun>> ApplyOnStartupAsync(CancellationToken ct = default)
    {
        var runs = new List<CliMigrationRun>();
        foreach (var db in Snapshot().Where(r => r.ApplyOnStartup))
        {
            var run = await RunAsync(db.Name, "up", new CliMigrationRunOptions { Trigger = "startup", Wait = true }, ct);
            runs.Add(run);
            if (run.Status == "failed") throw new InvalidOperationException($"migrations of {db.Name} failed: {run.Error}");
        }
        return runs;
    }
}

/// <summary>Permissions of the databases plugin.</summary>
public static class DatabasesPermissions
{
    /// <summary>See databases, their stats, migrations, runs and the SQL a run would execute.</summary>
    public const string Read = "databases:read";

    /// <summary>Apply and roll back migrations.</summary>
    public const string Migrate = "databases:migrate";

    /// <summary>Run read-only queries on a connection (the flow step <c>databases.query</c>).</summary>
    public const string Query = "databases:query";
}
