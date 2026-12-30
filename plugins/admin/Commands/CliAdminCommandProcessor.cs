using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Abstractions.Logs;
using Qodalis.Server.Models;
using Qodalis.Server.Plugin.Admin.Services;
using Qodalis.Server.Security;
using Qodalis.Server.Services;

namespace Qodalis.Server.Plugin.Admin.Commands;

/// <summary>
/// <c>admin</c>: <c>status [--history]</c>, <c>plugins [list|show|enable|disable &lt;id&gt;|deps|search|info|installed|install|update|remove]</c>,
/// <c>clients</c>, <c>logs [...]</c>, <c>restart [--yes] [--reason] | restart status</c>, <c>updates [check]</c>,
/// <c>console [list|search|info|config|install|update|remove]</c>, <c>maintenance [status|on|off]</c>, <c>error-pages [show|set|reset]</c>.
/// Needs <c>admin:access</c> on a protected server; <c>logs</c> also <c>logs:read</c>, <c>restart</c> (not <c>restart
/// status</c>) also <c>server:restart</c>, <c>plugins install|update|remove</c> also <c>plugins:install</c>, <c>updates</c>
/// <c>updates:read</c> or <c>plugins:install</c>, <c>console install|update|remove</c> also <c>console:install</c>.
/// Server settings are the core <c>config</c> command. Reads the services the admin routes use.
/// </summary>
public sealed partial class CliAdminCommandProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <summary>The module of the <c>admin</c> command (<c>admin plugins disable</c> refuses it: that would disable this command).</summary>
    public const string ModuleName = "admin";

    private readonly StatusProcessor _status;

    public CliAdminCommandProcessor(IServiceProvider services)
    {
        _status = new StatusProcessor(services);
        Processors =
        [
            _status,
            new PluginsProcessor(services),
            new ClientsProcessor(services),
            new LogsProcessor(services),
        ];
        // Restart (core's restart service)
        if (services.GetService<Qodalis.Server.Abstractions.Restart.IQdServerRestart>() is { } restart)
            Processors = [.. Processors, new RestartProcessor(restart, services)];
        // Updates (the update checker: plugin store on and a fetch available)
        if (services.GetService<UpdateChecker>() is { } checker)
            Processors = [.. Processors, new UpdatesProcessor(checker, services)];
        // Console plugins from the marketplace, unless it is turned off
        if (services.GetService<ConsoleMarketplace>() is { Enabled: true } marketplace)
            Processors = [.. Processors, new ConsoleProcessor(marketplace, services)];
        // The server's own pages and maintenance (the settings console / errorPages), when the server has the pages and the config service
        if (services.GetService<Qodalis.Server.ErrorPages.QdErrorPages>() != null && services.GetService<Qodalis.Server.Abstractions.Config.IQdConfigService>() != null)
            Processors = [.. Processors, new MaintenanceProcessor(services), new ErrorPagesProcessor(services)];
    }

    public override string Command { get; set; } = "admin";
    public override string Description { get; set; } = "Server administration: status, plugins and command modules, WebSocket clients, logs, restart, updates, Console plugins";
    public override string? Module { get; set; } = ModuleName;
    public override string? Icon { get; set; } = "🛠️";
    public override IEnumerable<string>? RequiredPermissions { get; set; } = [QdRoutePolicy.AdminAccess];

    /// <summary><c>admin</c> alone: the status.</summary>
    public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken) =>
        _status.HandleOutputAsync(command, output, cancellationToken);

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly CliCommandParameterDescriptor JsonParam =
        new() { Name = "json", Description = "Print the result as JSON", Type = CommandParameterType.Boolean };

    private static string ToJson(object? value) => JsonSerializer.Serialize(value, Json);

    private static bool Has(CliProcessCommand command, string name) => command.Args.TryGetValue(name, out var value) && value != null;

    private static bool Flag(CliProcessCommand command, string name) =>
        command.Args.TryGetValue(name, out var value) && value?.ToString() is "True" or "true" or "";

    private static string Number(double value) => value.ToString(CultureInfo.InvariantCulture);

    private static KeyValuePair<string, object?> Entry(string key, object? value) => new(key, value);

    /// <summary>Status tones of the command modules.</summary>
    private static readonly Dictionary<string, string> ModuleTones = new() { ["enabled"] = CliTones.Success, ["disabled"] = CliTones.Muted };

    /// <summary>A whole number flag from 1 to <paramref name="max"/>: <paramref name="fallback"/> when absent, an error text when invalid.</summary>
    private static (int Value, string? Error) IntArg(CliProcessCommand command, string[] names, int fallback, int max, string label)
    {
        foreach (var name in names)
        {
            if (!command.Args.TryGetValue(name, out var raw) || raw == null) continue;
            return int.TryParse(raw.ToString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) && n >= 1 && n <= max
                ? (n, null)
                : (0, $"Error: {label} must be a whole number from 1 to {max}");
        }
        return (fallback, null);
    }

    private sealed class StatusProcessor(IServiceProvider services) : CliCommandProcessor, ICliOutputCommandProcessor
    {
        /// <inheritdoc />
        public override bool? ReadOnly { get; set; } = true;
        public override string Command { get; set; } = "status";
        public override string Description { get; set; } =
            "Shows the server status: version, uptime, platform, memory, CPU, connections; --history summarizes the recent samples";
        public override string? Module { get; set; } = ModuleName;

        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
        [
            new CliCommandParameterDescriptor
            {
                Name = "history",
                Description = "Summarize the samples of the last minutes instead (count, min/avg/max memory and CPU)",
                Type = CommandParameterType.Boolean,
            },
            new CliCommandParameterDescriptor
            {
                Name = "minutes",
                Description = $"With --history: how many minutes back (1-{StatusHistory.MaxHistoryMinutes}, default {StatusHistory.DefaultHistoryMinutes})",
                Type = CommandParameterType.Number,
            },
            JsonParam,
        ];

        public override IEnumerable<CliCommandExample>? Examples { get; set; } =
        [
            new("admin status", "The status now"),
            new("admin status --history --minutes 15", "Memory and CPU over the last 15 minutes"),
        ];

        /// <summary>
        /// Output v2: one typed key-value (uptime as a duration, start as a datetime, commands and jobs as numbers,
        /// features as tags) and the actions History and Logs; <c>--history</c> a heading and a typed key-value.
        /// </summary>
        public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
        {
            if (Flag(command, "history")) return History(command, output);
            if (Has(command, "minutes"))
            {
                output.Error("Error: --minutes goes with --history");
                return 1;
            }
            var status = await services.GetRequiredService<ServerStatus>().SnapshotAsync(cancellationToken);
            var plugins = services.GetService<QdInstalledPlugins>()?.All ?? [];
            var server = plugins.FirstOrDefault(p => p.Id == "Qodalis.Server") ?? plugins.FirstOrDefault();
            if (Flag(command, "json"))
            {
                var body = new JsonObject
                {
                    ["server"] = server == null ? null : new JsonObject { ["id"] = server.Id, ["version"] = server.Version },
                };
                foreach (var (key, value) in JsonSerializer.SerializeToNode(status, Json)!.AsObject().ToList())
                    body[key] = value?.DeepClone();
                foreach (var key in new[] { "cpuUsagePercent", "systemMemoryTotalMb", "systemMemoryUsedMb", "memoryLimited" })
                {
                    if (!body.ContainsKey(key)) body[key] = null;
                }
                output.Text(body.ToJsonString(Json));
                return 0;
            }
            var entries = new List<KeyValuePair<string, object?>>();
            if (status.App.Name != null || status.App.Version != null)
            {
                entries.Add(Entry("App", $"{status.App.Name ?? "app"}{(status.App.Version != null ? $" {status.App.Version}" : "")}"));
                if (status.App.BuiltAt != null) entries.Add(Entry("Built", new CliTyped(status.App.BuiltAt, CliColumnTypes.DateTime)));
            }
            entries.AddRange(
            [
                Entry("Server", server == null ? "unknown" : $"{server.Id}{(server.Version != null ? $" {server.Version}" : "")}"),
                Entry("Platform", $"{status.Platform} {status.PlatformVersion} ({status.Os})"),
                Entry("Uptime", CliTyped.Duration(Math.Max(0, status.UptimeSeconds) * 1000d)),
                Entry("Started", new CliTyped(status.StartedAt, CliColumnTypes.DateTime)),
                Entry("Memory", AdminFormat.MemoryLine(status)),
                Entry("CPU", status.CpuUsagePercent is { } cpu ? $"{Number(cpu)}%" : "n/a"),
                Entry("Connections", $"{status.ActiveWsConnections} WebSocket, {status.ActiveShellSessions} shell"),
                Entry("Commands", CliTyped.Number(status.RegisteredCommands)),
                Entry("Jobs", CliTyped.Number(status.RegisteredJobs)),
                Entry("Features", CliTyped.Tags(status.EnabledFeatures)),
            ]);
            output.KeyValue(entries);
            output.Actions(
            [
                new CliAction { Label = "History", Command = "admin status --history" },
                new CliAction { Label = "Logs", Command = "admin logs" },
            ]);
            return 0;
        }

        private int History(CliProcessCommand command, ICliOutput output)
        {
            var (minutes, error) = IntArg(command, ["minutes"], StatusHistory.DefaultHistoryMinutes, StatusHistory.MaxHistoryMinutes, "--minutes");
            if (error != null)
            {
                output.Error(error);
                return 1;
            }
            var samples = services.GetService<StatusHistory>()?.GetSamples(minutes) ?? [];
            var summary = StatusHistorySummary.Of(samples);
            var interval = (int)StatusHistory.Interval.TotalSeconds;
            if (Flag(command, "json"))
            {
                var body = new JsonObject { ["minutes"] = minutes, ["intervalSeconds"] = interval };
                foreach (var (key, value) in JsonSerializer.SerializeToNode(summary, Json)!.AsObject().ToList())
                    body[key] = value?.DeepClone();
                output.Text(body.ToJsonString(Json));
                return 0;
            }
            if (summary.Count == 0)
            {
                output.Info($"No status samples in the last {minutes} min.");
                return 0;
            }
            static string Range(StatusRange r, string unit) =>
                $"min {Number(r.Min)}{unit}  avg {Number(r.Avg)}{unit}  max {Number(r.Max)}{unit}";
            output.Heading($"Last {minutes} min", level: 2, icon: CliIcons.Clock);
            output.KeyValue(
            [
                Entry("Samples", CliTyped.Number(summary.Count)),
                Entry("Interval", CliTyped.Duration(interval * 1000d)),
                Entry("From", new CliTyped(summary.From, CliColumnTypes.DateTime)),
                Entry("To", new CliTyped(summary.To, CliColumnTypes.DateTime)),
                Entry("Memory", Range(summary.MemoryMb!, " MB")),
                Entry("CPU", summary.CpuPercent is { } cpu ? Range(cpu, "%") : "n/a"),
                Entry("Peak", $"{summary.MaxWsConnections} WebSocket, {summary.MaxShellSessions} shell"),
            ]);
            return 0;
        }
    }

    private sealed class PluginsProcessor : CliCommandProcessor, ICliOutputCommandProcessor
    {
        private readonly PluginsListProcessor _list;

        public PluginsProcessor(IServiceProvider services)
        {
            _list = new PluginsListProcessor(services);
            Processors = [_list, new PluginsShowProcessor(services), new PluginsSwitchProcessor(services, true), new PluginsSwitchProcessor(services, false)];
            // The plugins' dependencies (this start's)
            if (services.GetService<Qodalis.Server.Plugins.QdServerPlugins>() is { } plugins)
            {
                Processors = [.. Processors, new PluginsDepsProcessor(() => PluginDependencyGraph.Of(plugins.States(),
                    services.GetService<QdInstalledPlugins>()?.All ?? []))];
            }
            // Server plugins from the marketplace, unless it is turned off
            if (services.GetService<ServerPluginMarketplace>() is { } marketplace)
                Processors = [.. Processors, .. ServerPluginProcessors(marketplace, services)];
        }

        public override string Command { get; set; } = "plugins";
        public override IEnumerable<string>? Aliases { get; set; } = ["modules"];
        public override string Description { get; set; } =
            "Plugins and command modules: list them, show one, enable or disable one; plugin dependencies (deps); server plugins from the plugin store: search, info, installed, install, update, remove";
        public override string? Module { get; set; } = ModuleName;
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } = [JsonParam];

        public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken) =>
            _list.HandleOutputAsync(command, output, cancellationToken);
    }

    private sealed class PluginsListProcessor(IServiceProvider services) : CliCommandProcessor, ICliOutputCommandProcessor
    {
        /// <inheritdoc />
        public override bool? ReadOnly { get; set; } = true;
        public override string Command { get; set; } = "list";
        public override IEnumerable<string>? Aliases { get; set; } = ["ls"];
        public override string Description { get; set; } = "Lists the command modules: id, name, version, enabled or disabled, commands";
        public override string? Module { get; set; } = ModuleName;
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } = [JsonParam];

        /// <summary>Output v2: a table ID, Name, Version, Status (enabled/disabled), Commands (number); each row opens <c>admin plugins show &lt;id&gt;</c>.</summary>
        public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
        {
            var modules = services.GetRequiredService<ModuleRegistry>().List();
            if (Flag(command, "json")) output.Text(ToJson(modules));
            else if (modules.Count == 0) output.Info("No command modules registered.");
            else
            {
                output.Table(modules.Select(m => new object?[]
                {
                    m.Id, m.Name, string.IsNullOrEmpty(m.Version) ? "-" : m.Version, m.Enabled ? "enabled" : "disabled", m.ProcessorCount,
                }), [Col.Text("ID"), Col.Text("Name"), Col.Text("Version"), Col.Status("Status", ModuleTones), Col.Number("Commands")],
                new CliTableOptions { RowCommand = row => $"admin plugins show {((object?[])row)[0]}" });
            }
            return Task.FromResult(0);
        }
    }

    private sealed class PluginsSwitchProcessor : CliCommandProcessor, ICliOutputCommandProcessor
    {
        private readonly IServiceProvider _services;
        private readonly bool _enable;

        public PluginsSwitchProcessor(IServiceProvider services, bool enable)
        {
            _services = services;
            _enable = enable;
            Command = enable ? "enable" : "disable";
            Description = enable
                ? "Enables a command module (its commands run again)"
                : "Disables a command module after a confirm (--yes skips it): its commands are refused until it is enabled";
            Examples = [new($"admin plugins {Command} weather", $"{(enable ? "Enable" : "Disable")} the weather module")];
            Parameters = enable ? [JsonParam] : [YesParam("Disable"), JsonParam];
        }

        public override string Command { get; set; }
        public override string Description { get; set; }
        public override bool? ValueRequired { get; set; } = true;
        public override string? Module { get; set; } = ModuleName;
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; }

        /// <summary>
        /// Output v2: success <c>Enabled|Disabled &lt;id&gt; (&lt;n&gt; command(s)).</c>, or info <c>&lt;id&gt; is already
        /// enabled|disabled.</c>; disable asks <c>Disable &lt;id&gt;? Its &lt;n&gt; command(s) is|are refused until it is
        /// enabled again.</c> (flag <c>yes</c>, also <c>-y</c>). <c>--json</c>: the module after the change with <c>changed</c>.
        /// </summary>
        public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
        {
            var words = QdValueHelpers.GetPositionals(command);
            if (words.Count != 1)
            {
                output.Error($"Error: name one module: admin plugins {Command} <id> (admin plugins lists them)");
                return 1;
            }
            var registry = _services.GetRequiredService<ModuleRegistry>();
            var id = words[0];
            if (registry.GetById(id) is not { } target)
            {
                output.Error($"Error: unknown module: {id} (admin plugins lists them)");
                return 1;
            }
            if (!_enable && string.Equals(target.Id, ModuleName, StringComparison.OrdinalIgnoreCase))
            {
                output.Error("Error: the admin module cannot be disabled from the terminal: it would disable this command");
                return 1;
            }
            var n = target.ProcessorCount;
            var commands = $"{n} command{(n == 1 ? "" : "s")}";
            if (!_enable && target.Enabled
                && !await Confirmed(output, command, $"Disable {target.Id}? Its {commands} {(n == 1 ? "is" : "are")} refused until it is enabled again."))
            {
                output.Info("Not disabled.");
                return 0;
            }
            var (module, changed) = registry.SetEnabled(id, _enable)!.Value;
            if (Flag(command, "json"))
            {
                var body = JsonSerializer.SerializeToNode(module, Json)!.AsObject();
                body["changed"] = changed;
                output.Text(body.ToJsonString(RouteJson));
                return 0;
            }
            if (!changed) output.Info($"{module.Id} is already {(_enable ? "enabled" : "disabled")}.");
            else output.Success($"{(_enable ? "Enabled" : "Disabled")} {module.Id} ({commands}).");
            return 0;
        }
    }

    private sealed class ClientsProcessor(IServiceProvider services) : CliCommandProcessor, ICliOutputCommandProcessor
    {
        /// <inheritdoc />
        public override bool? ReadOnly { get; set; } = true;
        public override string Command { get; set; } = "clients";
        public override string Description { get; set; } = "Lists the connected WebSocket clients: id, type, connected since, address";
        public override string? Module { get; set; } = ModuleName;
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } = [JsonParam];

        /// <summary>Output v2: an info line <c>&lt;n&gt; client(s)</c>, a table ID, Type, Connected (datetime), Address.</summary>
        public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
        {
            var clients = services.GetRequiredService<IQdEventSocketManager>().GetClients();
            if (Flag(command, "json")) output.Text(ToJson(clients));
            else if (clients.Count == 0) output.Info("No WebSocket clients connected.");
            else
            {
                output.Info($"{clients.Count} client(s)");
                output.Table(clients.Select(c => new object?[] { c.Id, c.Type, IsoTime(c.ConnectedAt), string.IsNullOrEmpty(c.RemoteAddress) ? "-" : c.RemoteAddress }),
                    [Col.Text("ID"), Col.Text("Type"), Col.DateTime("Connected"), Col.Text("Address")]);
            }
            return Task.FromResult(0);
        }
    }

    private sealed class LogsProcessor(IServiceProvider services) : CliCommandProcessor, ICliOutputCommandProcessor
    {
        /// <inheritdoc />
        public override bool? ReadOnly { get; set; } = true;
        /// <summary>Tones of the log levels.</summary>
        private static readonly Dictionary<string, string> LevelTones = new()
        {
            ["DEBUG"] = CliTones.Muted, ["INFO"] = CliTones.Info, ["WARN"] = CliTones.Warning, ["ERROR"] = CliTones.Error,
        };

        private const int MaxLines = 1000;
        private static readonly HashSet<string> LevelNames = ["DEBUG", "INFO", "WARN", "ERROR"];

        public override string Command { get; set; } = "logs";
        public override string Description { get; set; } =
            "Shows the latest server log entries (oldest first), filtered by level, text, service and time";
        public override string? Module { get; set; } = ModuleName;
        public override IEnumerable<string>? RequiredPermissions { get; set; } = [QdRoutePolicy.LogsRead];

        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
        [
            new CliCommandParameterDescriptor { Name = "level", Description = "Only these levels, comma-separated: debug, info, warn, error", Type = CommandParameterType.String },
            new CliCommandParameterDescriptor { Name = "search", Description = "Only entries with this text in the message or the source (case-insensitive)", Type = CommandParameterType.String },
            new CliCommandParameterDescriptor { Name = "service", Description = "Only entries of this service (a persistent log store such as Seq)", Type = CommandParameterType.String },
            new CliCommandParameterDescriptor { Name = "since", Description = "Only entries since a duration ago (30s, 5m, 1h, 7d) or an ISO 8601 date", Type = CommandParameterType.String },
            new CliCommandParameterDescriptor
            {
                Name = "limit",
                Aliases = ["n"],
                Description = $"How many entries (1-{MaxLines}, default 50)",
                Type = CommandParameterType.Number,
                DefaultValue = 50,
            },
            JsonParam,
        ];

        public override IEnumerable<CliCommandExample>? Examples { get; set; } =
        [
            new("admin logs", "The last 50 entries"),
            new("admin logs --level warn,error --since 1h", "Warnings and errors of the last hour"),
            new("admin logs --search timeout -n 200", "The last 200 entries mentioning timeout"),
        ];

        /// <summary>
        /// Output v2: <c>Last &lt;n&gt; of &lt;total&gt; entries</c> (info) when there are more, then a table Time
        /// (datetime), Level (status), Source, Message, oldest first. Exit 1 for a bad argument.
        /// </summary>
        public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
        {
            var (text, entries, count) = await QueryAsync(command, cancellationToken);
            if (text != null)
            {
                output.Error(text);
                return 1;
            }
            if (Flag(command, "json"))
            {
                output.Text(ToJson(new { entries = entries!.Select(AdminLogView.Of), total = count }));
                return 0;
            }
            if (entries!.Count == 0)
            {
                output.Info("No log entries match.");
                return 0;
            }
            if (count > entries.Count) output.Info($"Last {entries.Count} of {count} entries");
            output.Table(entries.Select(e => new object?[] { e.Timestamp, e.Level, string.IsNullOrEmpty(e.Source) ? "-" : e.Source, e.Message }),
                [Col.DateTime("Time"), Col.Status("Level", LevelTones), Col.Text("Source"), Col.Text("Message")]);
            return 0;
        }

        /// <summary>The newest matching entries (oldest first) and how many match, or the error text of a bad argument.</summary>
        private async Task<(string? Error, List<LogRecord>? Entries, int Count)> QueryAsync(CliProcessCommand command, CancellationToken cancellationToken)
        {
            var (limit, limitError) = IntArg(command, ["limit", "n"], 50, MaxLines, "--limit");
            if (limitError != null) return (limitError, null, 0);
            var texts = new Dictionary<string, string?>();
            foreach (var name in new[] { "level", "search", "service", "since" })
            {
                if (!command.Args.TryGetValue(name, out var raw) || raw == null) continue;
                var text = raw.ToString();
                if (text is null or "True" or "true" || text.Trim().Length == 0) return ($"Error: --{name} needs a value", null, 0);
                texts[name] = text.Trim();
            }
            var levels = new List<string>();
            if (texts.GetValueOrDefault("level") is { } level)
            {
                var names = level.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                    .Select(l => l.ToUpperInvariant() == "WARNING" ? "WARN" : l.ToUpperInvariant()).ToList();
                var bad = names.Where(l => !LevelNames.Contains(l)).ToList();
                if (bad.Count > 0) return ($"Error: unknown level {string.Join(", ", bad.Select(b => b.ToLowerInvariant()))} (debug, info, warn, error)", null, 0);
                levels = names.Distinct().ToList();
            }
            DateTimeOffset? since = null;
            if (texts.GetValueOrDefault("since") is { } sinceText)
            {
                try
                {
                    since = AdminQueryTime.ParseSince(sinceText, "--since", (services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow());
                }
                catch (AdminQueryException ex)
                {
                    return ($"Error: {ex.Message}", null, 0);
                }
            }

            var store = services.GetRequiredService<ILogStore>();
            // The newest `limit` entries (the store answers newest first, at most MaxLimit a page), printed oldest first like tail
            var entries = new List<LogRecord>();
            int? total = null;
            try
            {
                while (entries.Count < limit)
                {
                    var page = await store.QueryAsync(new LogQueryOptions
                    {
                        Levels = levels,
                        Search = texts.GetValueOrDefault("search"),
                        Service = texts.GetValueOrDefault("service"),
                        From = since,
                        Limit = Math.Min(LogQueryOptions.MaxLimit, limit - entries.Count),
                        Offset = entries.Count,
                    }, cancellationToken);
                    total ??= page.Total;
                    entries.AddRange(page.Entries);
                    if (page.Entries.Count == 0 || !page.HasMore) break;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TimeoutException
                || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
            {
                return ($"Error: the log store ({store.Name}) is unavailable: {ex.Message}", null, 0);
            }
            entries.Reverse();
            return (null, entries, total ?? entries.Count);
        }
    }
}

/// <summary>A log entry as <c>GET /api/v1/qd/logs</c> and <c>admin logs --json</c> write it.</summary>
public sealed record AdminLogView(string Timestamp, string Level, string Message, string Source, string? Service, string? Exception)
{
    public static AdminLogView Of(LogRecord e) =>
        new(e.Timestamp.UtcDateTime.ToString("o"), e.Level, e.Message, e.Source, e.Service, e.Exception);
}

/// <summary>Text helpers of the <c>admin</c> command.</summary>
public static partial class AdminFormat
{
    [GeneratedRegex(@"(\.\d+)?Z$")]
    private static partial Regex FractionRegex();

    /// <summary><c>2026-11-25T10:04:05.123Z</c> -> <c>2026-11-25 10:04:05</c> (any ISO 8601 time, shown in UTC).</summary>
    public static string ShortTime(string iso) =>
        DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time)
            ? ShortTime(time)
            : FractionRegex().Replace(iso.Replace('T', ' '), string.Empty);

    /// <inheritdoc cref="ShortTime(string)"/>
    public static string ShortTime(DateTimeOffset time) => time.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    /// <summary>7384 -> <c>2 h 3 min</c>; under a minute <c>42 s</c>; from a day <c>3 d 4 h</c>.</summary>
    public static string Duration(long seconds)
    {
        var s = Math.Max(0, seconds);
        if (s < 60) return $"{s} s";
        var d = s / 86_400;
        var h = s % 86_400 / 3600;
        var m = s % 3600 / 60;
        if (d > 0) return $"{d} d {h} h";
        return h > 0 ? $"{h} h {m} min" : $"{m} min";
    }

    /// <summary>Aligned columns: every column but the last padded to its widest cell.</summary>
    public static string Table(IReadOnlyList<string> headers, IReadOnlyList<string[]> rows)
    {
        var widths = headers.Select((h, i) => rows.Select(r => i < r.Length ? r[i].Length : 0).Append(h.Length).Max()).ToArray();
        string Line(IReadOnlyList<string> cells) =>
            string.Join("  ", cells.Select((c, i) => i == cells.Count - 1 ? c : c.PadRight(widths[i]))).TrimEnd();
        return string.Join('\n', new[] { Line(headers) }.Concat(rows.Select(r => Line(r))));
    }

    /// <summary>512 -> <c>512 MB</c>; from 1024 MB in GB with one decimal: 16384 -> <c>16 GB</c>, 10035 -> <c>9.8 GB</c>.</summary>
    public static string MemorySize(double megabytes) =>
        megabytes < 1024
            ? $"{Math.Round(megabytes, MidpointRounding.AwayFromZero).ToString(CultureInfo.InvariantCulture)} MB"
            : $"{(Math.Round(megabytes / 1024 * 10, MidpointRounding.AwayFromZero) / 10).ToString(CultureInfo.InvariantCulture)} GB";

    /// <summary>
    /// The Memory line of <c>admin status</c>: the process, then the machine's (or the container's) use of the RAM the
    /// server can use: <c>146 MB (process) · machine 9.8 GB of 16 GB used (61%)</c>,
    /// <c>... · container 300 MB of 512 MB used (59%)</c>. Only the process memory when the total is unknown; the total
    /// alone when the use is.
    /// </summary>
    public static string MemoryLine(StatusSnapshot status)
    {
        var process = $"{status.MemoryUsageMb.ToString(CultureInfo.InvariantCulture)} MB";
        if (status.SystemMemoryTotalMb is not { } total || total <= 0) return process;
        var limited = status.MemoryLimited == true;
        var scope = limited ? "container" : "machine";
        var system = status.SystemMemoryUsedMb is { } used
            ? $"{scope} {MemorySize(used)} of {MemorySize(total)} used ({Math.Round(used * 100.0 / total, MidpointRounding.AwayFromZero).ToString(CultureInfo.InvariantCulture)}%)"
            : $"{scope}{(limited ? " limit" : "")} {MemorySize(total)}";
        return $"{process} (process) · {system}";
    }

    /// <summary>One entry as a line of <c>admin logs</c>: time, level, [source], message.</summary>
    public static string LogLine(LogRecord entry) =>
        $"{ShortTime(entry.Timestamp)} {entry.Level,-5} {(string.IsNullOrEmpty(entry.Source) ? "" : $"[{entry.Source}] ")}{entry.Message}";
}
