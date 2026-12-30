using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Models;
using Qodalis.Server.Security;

namespace Qodalis.Server.Plugin.Databases;

/// <summary>
/// <c>databases</c> (alias <c>db</c>): <c>databases list</c>, <c>databases stats &lt;db&gt;</c>,
/// <c>databases migrations &lt;db&gt;</c>, <c>databases up &lt;db&gt; [--to] [--dry-run] [--force]</c>,
/// <c>databases down &lt;db&gt; --to &lt;id&gt; [--dry-run] [--yes]</c> (asks first), <c>databases runs [&lt;db&gt;] [-n N] [--json]</c>.
/// </summary>
public class CliDatabasesCommandProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <inheritdoc />
    public override bool? ReadOnly { get; set; } = true;
    private readonly IServiceProvider _services;

    public CliDatabasesCommandProcessor(IServiceProvider services)
    {
        _services = services;
        Processors =
        [
            new Sub(this, "list", "The databases: size, applied and pending migrations, last run", DatabasesPermissions.Read, ListAsync),
            new Sub(this, "stats", "A database's size, connections, load and largest tables", DatabasesPermissions.Read, StatsAsync),
            new Sub(this, "migrations", "A database's migrations and their status", DatabasesPermissions.Read, StatusAsync),
            new Sub(this, "up", "Apply pending migrations", DatabasesPermissions.Migrate, (c, o, ct) => RunAsync(c, "up", o, ct), Flags(false)),
            new Sub(this, "down", "Roll back migrations (asks first; --yes skips it)", DatabasesPermissions.Migrate, (c, o, ct) => RunAsync(c, "down", o, ct), Flags(true))
            {
                Examples = [new("databases down main --to 0003 --yes", "Roll back what came after 0003 (without --yes it asks)")],
            },
            new Sub(this, "runs", "Shows the migration run history of a database: time, direction, status, count, who ran it, error",
                DatabasesPermissions.Read, RunsAsync, RunsFlags())
            {
                Examples =
                [
                    new("databases runs main", "The last 20 runs of the database main"),
                    new("databases runs main -n 5 --json", "The last 5 runs as JSON"),
                ],
            },
        ];
    }

    public override string Command { get; set; } = "databases";
    public override IEnumerable<string>? Aliases { get; set; } = ["db"];
    public override string Description { get; set; } = "Databases: size, connections and load; migrations status, apply, roll back";
    public override string? Module { get; set; } = "databases";
    public override string? Icon { get; set; } = "🗄️";
    public override IEnumerable<string>? RequiredPermissions { get; set; } = [DatabasesPermissions.Read];

    public override IEnumerable<CliCommandExample>? Examples { get; set; } =
    [
        new("databases", "The databases with their size and applied and pending migrations"),
        new("databases stats main", "Size, connections, load and the largest tables of main"),
        new("databases migrations main", "The migrations of main and their status"),
        new("databases up main --dry-run", "The SQL the pending migrations would run"),
        new("databases down main --to 0003", "Roll back what was applied after 0003"),
        new("databases runs main", "The migration run history of main"),
    ];

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private QdDatabases Databases => _services.GetRequiredService<QdDatabases>();

    private string? Actor => _services.GetService<IHttpContextAccessor>().GetQdPrincipal()?.UserName;

    /// <summary><c>databases</c> alone: the list.</summary>
    public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken) =>
        ListAsync(command, output, cancellationToken);

    /// <summary>Tones of a migration's status.</summary>
    private static readonly Dictionary<string, string> MigrationTones = new()
    {
        ["applied"] = CliTones.Success, ["pending"] = CliTones.Warning, ["changed"] = CliTones.Error,
        ["missing"] = CliTones.Error, ["failed"] = CliTones.Error,
    };

    /// <summary>Tones of a run's status.</summary>
    private static readonly Dictionary<string, string> RunTones = new()
    {
        ["succeeded"] = CliTones.Success, ["running"] = CliTones.Info, ["failed"] = CliTones.Error,
    };

    /// <summary>An error as one error text (exit code 1).</summary>
    private static int Fail(ICliOutput output, string text)
    {
        output.Error(text);
        return 1;
    }

    /// <summary>
    /// Output v2: a table Name, Dialect, Size (bytes), Applied, Pending, Problems (numbers), Error; each row opens
    /// <c>databases stats &lt;name&gt;</c>; an action Apply &lt;name&gt; per database with pending migrations.
    /// </summary>
    private async Task<int> ListAsync(CliProcessCommand command, ICliOutput output, CancellationToken ct)
    {
        var databases = await Databases.OverviewAsync(ct);
        if (databases.Count == 0)
        {
            output.Info("No databases registered.");
            return 0;
        }
        output.Table(databases.Select(d => new object?[]
            {
                d.Name, d.Dialect, d.SizeBytes,
                d.Error != null ? null : d.Applied, d.Error != null ? null : d.Pending, d.Error != null ? null : d.Problems, d.Error ?? "",
            }),
            [Col.Text("Name"), Col.Text("Dialect"), Col.Bytes("Size"), Col.Number("Applied"), Col.Number("Pending"), Col.Number("Problems"), Col.Text("Error")],
            new CliTableOptions { RowCommand = row => $"databases stats {((object?[])row)[0]}" });
        var pending = databases.Where(d => d.Error == null && d.Pending > 0).ToList();
        if (pending.Count > 0)
            output.Actions(pending.Select(d => new CliAction { Label = $"Apply {d.Name}", Command = $"databases up {d.Name}" }));
        return 0;
    }

    /// <summary>
    /// Output v2: a heading (name, dialect, server version), a typed key-value Uptime (duration), Size, Data, Indexes,
    /// Log (bytes), Connections, Counters, Cache hits; a table Table, Size (bytes), Rows (number) under a heading
    /// Largest tables; a callout warning listing the metrics that were unavailable.
    /// </summary>
    private async Task<int> StatsAsync(CliProcessCommand command, ICliOutput output, CancellationToken ct)
    {
        var name = DatabaseOf(command);
        if (name == null) return Fail(output, "Error: name the database: databases stats <db>");
        QdDatabaseStats s;
        try
        {
            s = await Databases.StatsAsync(name, ct);
        }
        catch (QdMigrationException ex)
        {
            return Fail(output, $"Error: {ex.Message}");
        }
        output.Heading($"{s.Name} ({s.Dialect}){(s.Server?.Version != null ? $"  {s.Server.Version}" : "")}", icon: CliIcons.Db);
        var entries = new List<KeyValuePair<string, object?>>();
        if (s.Server?.UptimeSeconds is { } uptime) entries.Add(new("Uptime", CliTyped.Duration(Math.Floor((double)uptime) * 1000)));
        if (s.Size?.Bytes is { } size) entries.Add(new("Size", CliTyped.Bytes(size)));
        if (s.Size?.DataBytes is { } data) entries.Add(new("Data", CliTyped.Bytes(data)));
        if (s.Size?.IndexBytes is { } index) entries.Add(new("Indexes", CliTyped.Bytes(index)));
        if (s.Size?.LogBytes is { } log) entries.Add(new("Log", CliTyped.Bytes(log)));
        if (s.Connections is { } c)
        {
            entries.Add(new("Connections",
                $"{c.Active?.ToString(CultureInfo.InvariantCulture) ?? "?"} active, {c.Open?.ToString(CultureInfo.InvariantCulture) ?? "?"} open{(c.Max is { } max ? $" of {max.ToString(CultureInfo.InvariantCulture)}" : "")}"));
        }
        if (s.Counters is { } k)
        {
            var counters = new List<string>();
            // As the Node server: the counter's JSON name and value
            if (k.Queries is { } q) counters.Add($"queries {Count(q)}");
            if (k.Transactions is { } t) counters.Add($"transactions {Count(t)}");
            if (k.Commits is { } cm) counters.Add($"commits {Count(cm)}");
            if (k.Rollbacks is { } rb) counters.Add($"rollbacks {Count(rb)}");
            if (k.RowsRead is { } r) counters.Add($"rowsRead {Count(r)}");
            if (k.RowsWritten is { } w) counters.Add($"rowsWritten {Count(w)}");
            if (counters.Count > 0) entries.Add(new("Counters", $"{string.Join(", ", counters)}{(s.CountersScope == "server" ? " (server)" : "")}"));
        }
        if (s.CacheHitRatio is { } ratio) entries.Add(new("Cache hits", $"{(ratio * 100).ToString("0.0", CultureInfo.InvariantCulture)}%"));
        if (entries.Count > 0) output.KeyValue(entries);
        if (s.Tables is { Count: > 0 } tables)
        {
            output.Heading("Largest tables", level: 2);
            output.Table(tables.Select(t => new object?[] { t.Schema != null ? $"{t.Schema}.{t.Name}" : t.Name, t.Bytes, t.Rows }),
                [Col.Text("Table"), Col.Bytes("Size"), Col.Number("Rows")]);
        }
        if (s.Unavailable.Count > 0)
            output.Callout("warning", string.Join('\n', s.Unavailable.Select(u => $"{u.Metric}: {u.Error}")), title: "Unavailable");
        return 0;
    }

    private static string Count(long value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>The database named on the command, or the only one.</summary>
    private string? DatabaseOf(CliProcessCommand command)
    {
        var name = QdValueHelpers.GetPositionalText(command)?.Trim();
        if (!string.IsNullOrEmpty(name)) return name;
        return Databases.DefaultName();
    }

    private static string? Arg(CliProcessCommand command, string name) =>
        command.Args.TryGetValue(name, out var value) && value?.ToString() is { Length: > 0 } text && text != "True" ? text : null;

    private static bool Flag(CliProcessCommand command, string name) =>
        command.Args.TryGetValue(name, out var value) && value?.ToString() is "True" or "true" or "";

    /// <summary>
    /// Output v2: a heading (name, dialect), a table Status (status), Migration (code), Name, Applied (datetime);
    /// action Apply when some are pending.
    /// </summary>
    private async Task<int> StatusAsync(CliProcessCommand command, ICliOutput output, CancellationToken ct)
    {
        var name = DatabaseOf(command);
        if (name == null) return Fail(output, "Error: name the database: databases migrations <db>");
        try
        {
            var db = Databases.Require(name);
            var states = await db.StatusAsync(ct);
            if (states.Count == 0)
            {
                output.Info($"{db.Name}: no migrations");
                return 0;
            }
            output.Heading($"{db.Name} ({db.Dialect})", icon: CliIcons.Db);
            output.Table(states.Select(m => new object?[] { m.Status, $"{m.Source}:{m.Id}", m.Name, m.AppliedAt }),
                [Col.Status("Status", MigrationTones), Col.Code("Migration"), Col.Text("Name"), Col.DateTime("Applied")]);
            if (states.Any(m => m.Status == "pending"))
                output.Actions([new CliAction { Label = "Apply", Command = $"databases up {db.Name}" }]);
            return 0;
        }
        catch (QdMigrationException ex)
        {
            return Fail(output, $"Error: {ex.Message}");
        }
    }

    /// <summary>
    /// Output v2: <c>--dry-run</c> a code block (sql, title SQL); <c>down</c> first asks <c>Roll back &lt;db&gt; to
    /// &lt;to&gt;?</c> (flag <c>yes</c>); the run: a success (or error) text with the count and status, a table Migration
    /// (code), Name, Took (duration), a callout danger with the error.
    /// </summary>
    private async Task<int> RunAsync(CliProcessCommand command, string direction, ICliOutput output, CancellationToken ct)
    {
        var name = DatabaseOf(command);
        if (name == null) return Fail(output, $"Error: name the database: databases {direction} <db>");
        var to = Arg(command, "to");
        if (direction == "down" && to == null) return Fail(output, "Error: --to is required to roll back (an id, or base for everything)");
        try
        {
            if (Flag(command, "dry-run"))
            {
                var sql = await Databases.Require(name).ScriptAsync(direction, to, ct);
                if (string.IsNullOrEmpty(sql)) output.Info("Nothing to run.");
                else output.Code(sql, language: "sql", title: "SQL");
                return 0;
            }
            if (direction == "down" && !await output.ConfirmAsync($"Roll back {name} to {to}?", flag: "yes"))
            {
                output.Info("Nothing rolled back.");
                return 0;
            }
            var run = await Databases.RunAsync(name, direction, new QdMigrationRunOptions
            {
                To = to,
                Force = Flag(command, "force"),
                Actor = Actor,
                Trigger = "terminal",
            }, ct);
            var summary = $"{(direction == "up" ? "Applied" : "Rolled back")} {run.Applied.Count} migration(s) ({run.Status})";
            if (run.Status == "failed") output.Error(summary);
            else output.Success(summary);
            if (run.Applied.Count > 0)
            {
                output.Table(run.Applied.Select(a => new object?[] { $"{a.Source}:{a.Id}", a.Name, a.DurationMs }),
                    [Col.Code("Migration"), Col.Text("Name"), Col.Duration("Took")]);
            }
            if (run.Error != null) output.Callout("danger", run.Error, title: "Failed");
            return run.Status == "failed" ? 1 : 0;
        }
        catch (QdMigrationException ex)
        {
            return Fail(output, $"Error: {ex.Message}");
        }
    }

    /// <summary>
    /// Output v2: a heading (name, dialect, count), a table Started (datetime), Direction, Status (status), Count
    /// (number), Trigger, Target, Error.
    /// </summary>
    private async Task<int> RunsAsync(CliProcessCommand command, ICliOutput output, CancellationToken ct)
    {
        try
        {
            var limit = LimitOf(command, 20, 100);
            if (limit.Error != null) return Fail(output, limit.Error);
            var name = DatabaseOf(command);
            if (name == null) return Fail(output, $"Error: name the database: {string.Join(", ", Databases.SqlConnections().Select(d => d.Name))}");
            var db = Databases.Database(name);
            if (db == null) return Fail(output, $"Error: unknown database: {name}");
            var page = await db.RunsAsync(limit.Value, 0, ct);
            if (Flag(command, "json"))
            {
                output.Text(JsonSerializer.Serialize(new { database = db.Name, items = page.Items, total = page.Total }, Json));
                return 0;
            }
            if (page.Items.Count == 0)
            {
                output.Info($"{db.Name}: no migration runs yet");
                return 0;
            }
            output.Heading($"{db.Name} ({db.Dialect}): {page.Items.Count} of {page.Total} run(s)", icon: CliIcons.Db);
            output.Table(page.Items.Select(r => new object?[]
                {
                    r.StartedAt, r.Direction, r.Status, r.Applied.Count, r.Actor != null ? $"{r.Trigger} ({r.Actor})" : r.Trigger, r.Target ?? "", r.Error ?? "",
                }),
                [Col.DateTime("Started"), Col.Text("Direction"), Col.Status("Status", RunTones), Col.Number("Count"), Col.Text("Trigger"), Col.Text("Target"), Col.Text("Error")]);
            return 0;
        }
        catch (QdMigrationException ex)
        {
            return Fail(output, $"Error: {ex.Message}");
        }
    }

    /// <summary>
    /// <c>--limit</c> / <c>-n</c>: a whole number from 1 to <paramref name="max"/>; <paramref name="fallback"/> when not
    /// given; an error text when invalid.
    /// </summary>
    internal static (int Value, string? Error) LimitOf(CliProcessCommand command, int fallback, int max)
    {
        if (!command.Args.TryGetValue("limit", out var raw) && !command.Args.TryGetValue("n", out raw)) return (fallback, null);
        var text = raw?.ToString();
        if (raw == null || text is "True" or "true") return (fallback, null);
        return int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) && n >= 1 && n <= max
            ? (n, null)
            : (0, $"Error: --limit must be a whole number from 1 to {max}");
    }

    /// <summary><c>2026-11-25T10:04:05.123Z</c> -> <c>2026-11-25 10:04:05</c>.</summary>
    private static string ShortTime(string? iso) =>
        string.IsNullOrEmpty(iso) ? string.Empty : Regex.Replace(iso.Replace('T', ' '), @"\.\d+Z$|Z$", string.Empty);

    /// <summary>One run as a line of <c>databases runs</c>: time, direction, status, count, trigger/actor, target, error.</summary>
    public static string FormatRunLine(QdMigrationRun run)
    {
        var who = run.Actor != null ? $"{run.Trigger} ({run.Actor})" : run.Trigger;
        var columns = string.Join(' ', ShortTime(run.StartedAt).PadRight(19), run.Direction.PadRight(4), run.Status.PadRight(9),
            run.Applied.Count.ToString(CultureInfo.InvariantCulture).PadLeft(5), who);
        return string.Join("  ", new[] { columns, run.Target != null ? $"to {run.Target}" : "", run.Error ?? "" }.Where(s => s.Length > 0));
    }

    private static List<ICliCommandParameterDescriptor> RunsFlags() =>
    [
        new CliCommandParameterDescriptor
        {
            Name = "limit",
            Aliases = ["n"],
            Description = "How many runs to show (1-100, default 20)",
            Type = CommandParameterType.Number,
            DefaultValue = 20,
        },
        new CliCommandParameterDescriptor { Name = "json", Description = "Print the runs as JSON", Type = CommandParameterType.Boolean },
    ];

    private static List<ICliCommandParameterDescriptor> Flags(bool down) =>
    [
        new CliCommandParameterDescriptor
        {
            Name = "to",
            Description = down ? "Roll back to this migration, keeping it (id, source:id, or base)" : "Stop after this migration (id or source:id)",
            Type = CommandParameterType.String,
            Required = down,
        },
        new CliCommandParameterDescriptor { Name = "dry-run", Description = "Show the SQL without running it", Type = CommandParameterType.Boolean },
        new CliCommandParameterDescriptor { Name = "force", Description = "Run although a migration is changed or missing", Type = CommandParameterType.Boolean },
        .. (down ? new[] { new CliCommandParameterDescriptor { Name = "yes", Description = "Roll back without asking", Type = CommandParameterType.Boolean } } : []),
    ];

    private sealed class Sub : CliCommandProcessor, ICliOutputCommandProcessor
    {
        private readonly Func<CliProcessCommand, ICliOutput, CancellationToken, Task<int>> _handle;

        public Sub(CliDatabasesCommandProcessor parent, string command, string description, string permission,
            Func<CliProcessCommand, ICliOutput, CancellationToken, Task<int>> handle, List<ICliCommandParameterDescriptor>? parameters = null)
        {
            _handle = handle;
            Command = command;
            Description = description;
            // The databases command reads; applying and rolling back migrations change the data
            Destructive = command is "up" or "down" ? true : null;
            RequiredPermissions = [permission];
            Parameters = parameters;
            Module = parent.Module;
        }

        public override string Command { get; set; }
        public override string Description { get; set; }

        public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken) =>
            _handle(command, output, cancellationToken);
    }
}
