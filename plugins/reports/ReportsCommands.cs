using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Models;
using Qodalis.Server.Security;

namespace Qodalis.Server.Plugin.Reports;

/// <summary>The <c>reports</c> terminal commands (output v2): <c>list</c>, <c>show</c>, <c>run</c>, <c>export</c>, <c>runs</c>, <c>schedules</c> (<c>add</c>, <c>rm</c>, <c>enable</c>, <c>disable</c>, <c>run</c>), <c>schedule run</c>, and the authoring ones (<c>create</c>, <c>edit</c>, <c>set</c>, <c>params</c>, <c>datasets</c>, <c>blocks</c>, <c>import</c>, <c>definition</c>, <c>duplicate</c>, <c>rm</c>, <c>preview</c>). They call <see cref="ReportsService"/>: the API's permissions and audit apply.</summary>
public sealed class ReportsCommands : ReportsProcessor
{
    public ReportsCommands(ReportsService service, IServiceProvider services) : base(service, services, "reports", "Reports: run, export and schedule reports")
    {
        Module = "reports";
        Icon = "📊";
        RequiredPermissions = [ReportsPermissions.Read];
        Documentation = "Runs, exports and schedules reports from the terminal; the same permissions as the API: reports:read, run, write, schedule, admin.";
        Processors = [new ListReports(service, services), new ShowReport(service, services), new RunReport(service, services), new ExportReport(service, services), new RunStatus(service, services),
            new ListRuns(service, services), new ListSchedules(service, services), new ScheduleGroup(service, services),
            new CreateReport(service, services), new EditReport(service, services), new SetReport(service, services),
            new ReportsGroup(service, services, "params", "Parameters of a report: add, rm", "Usage: reports params add <id> --param-def key:type[:default] | reports params rm <id> <key>", new ParamsAdd(service, services), new ParamsRemove(service, services)),
            new ReportsGroup(service, services, "datasets", "Datasets of a report: add, edit, rm", "Usage: reports datasets add|edit|rm <id> ...", new DatasetsAdd(service, services), new DatasetsEdit(service, services), new DatasetsRemove(service, services)),
            new ReportsGroup(service, services, "blocks", "Blocks of a report: add, edit, rm, move", "Usage: reports blocks add|edit|rm|move <id> ...", new BlocksAdd(service, services), new BlocksEdit(service, services), new BlocksRemove(service, services), new BlocksMove(service, services)),
            new OriginsGroup(service, services), new ImportReport(service, services), new DefinitionReport(service, services), new DuplicateReport(service, services), new RemoveReport(service, services), new PreviewReport(service, services)];
    }

    protected override Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ReportsCaller caller, CancellationToken ct) =>
        new ListReports(Service, Services).HandleOutputAsync(command, output, ct);
}

public abstract class ReportsProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    protected ReportsProcessor(ReportsService service, IServiceProvider services, string command, string description)
    {
        Service = service;
        Services = services;
        Command = command;
        Description = description;
    }

    protected ReportsService Service { get; }
    protected IServiceProvider Services { get; }

    public override string Command { get; set; }
    public override string Description { get; set; }

    protected abstract Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ReportsCaller caller, CancellationToken ct);

    public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        try
        {
            var principal = Services.GetService<IHttpContextAccessor>().GetQdPrincipal();
            return await RunAsync(command, output, ReportsCaller.Of(principal), cancellationToken);
        }
        catch (Exception ex) when (ex is ReportException or ArgumentException or InvalidOperationException)
        {
            output.Error($"Error: {ErrorOf(ex)}");
            return 1;
        }
        catch (WizardCancelled)
        {
            output.Info("Cancelled.");
            return 1;
        }
    }

    /// <summary>The message of a failed command; a definition error leads with its path (<c>blocks[0].value: the column does not exist</c>).</summary>
    internal static string ErrorOf(Exception ex) =>
        ex is ReportException { Extra: var extra } && extra.TryGetValue("path", out var path) && path?.ToString() is { Length: > 0 } where ? $"{where}: {ex.Message}" : ex.Message;

    protected static bool Flag(CliProcessCommand command, string name) =>
        command.Args.TryGetValue(name, out var v) && v switch { bool b => b, string s => s == "true", JsonElement { ValueKind: JsonValueKind.True } => true, _ => false };

    protected static string? Text(CliProcessCommand command, string name) =>
        command.Args.TryGetValue(name, out var v) ? v switch { string s => s, JsonElement { ValueKind: JsonValueKind.String } e => e.GetString(), _ => null } : null;

    protected static CliCommandParameterDescriptor Param(string name, string description, CommandParameterType type = CommandParameterType.String) =>
        new() { Name = name, Description = description, Type = type };

    protected static readonly CliCommandParameterDescriptor ParamFlag = Param("param", "A report parameter, key=value (repeat the flag for several; a date range: last-7-days or 2026-12-01..2026-12-08)");
    protected static readonly CliCommandParameterDescriptor TzFlag = Param("tz", "IANA time zone of the run (default UTC)");

    protected static int Json(ICliOutput output, object value)
    {
        output.Text(JsonSerializer.Serialize(value, ReportsJson.Indented));
        return 0;
    }

    protected void TakesValue()
    {
        AcceptsRawInput = true;
        ValueRequired = true;
    }

    protected static string Id(CliProcessCommand command, string usage) =>
        QdValueHelpers.GetPositionals(command).FirstOrDefault() ?? throw new ArgumentException(usage);

    /// <summary>Every <c>--param key=value</c> of the line (the flag may repeat) and <c>--tz</c>.</summary>
    internal static (Dictionary<string, object?> Params, string TimeZone) RunArgs(CliProcessCommand command)
    {
        var parameters = new Dictionary<string, object?>();
        void Add(string pair)
        {
            var i = pair.IndexOf('=');
            if (i <= 0) throw ReportException.Of("invalid_parameter", $"--param needs key=value, got \"{pair}\"", ("parameter", pair));
            parameters[pair[..i]] = pair[(i + 1)..];
        }
        var words = SplitWords(command.RawCommand ?? "");
        for (var i = 0; i < words.Count; i++)
        {
            if (words[i] == "--param" && i + 1 < words.Count) Add(words[++i]);
            else if (words[i].StartsWith("--param=", StringComparison.Ordinal)) Add(words[i][8..]);
        }
        if (parameters.Count == 0 && Text(command, "param") is { } one) Add(one);
        return (parameters, Text(command, "tz") ?? "UTC");
    }

    internal static List<string> SplitWords(string line)
    {
        var words = new List<string>();
        var current = new System.Text.StringBuilder();
        char? quote = null;
        var any = false;
        foreach (var c in line)
        {
            if (quote != null)
            {
                if (c == quote) quote = null;
                else current.Append(c);
            }
            else if (c is '"' or '\'')
            {
                quote = c;
                any = true;
            }
            else if (char.IsWhiteSpace(c))
            {
                if (any || current.Length > 0) words.Add(current.ToString());
                current.Clear();
                any = false;
            }
            else current.Append(c);
        }
        if (any || current.Length > 0) words.Add(current.ToString());
        return words;
    }

    internal static string Cell(object? v) => v switch { null => "", string s => s, _ => JsonSerializer.Serialize(v, ReportsJson.Options) };
}

internal sealed class ListReports : ReportsProcessor
{
    public ListReports(ReportsService service, IServiceProvider services) : base(service, services, "list", "Lists reports: id, title, category, origin")
    {
        RequiredPermissions = [ReportsPermissions.Read];
        Parameters = [Param("category", "Only this category"), Param("q", "Text in the id, title or description"), Param("json", "Print the result as JSON", CommandParameterType.Boolean), .. QdPaging.Parameters()];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ReportsCaller caller, CancellationToken ct)
    {
        var page = QdPaging.From(command);
        var (items, total) = await Service.ListReportsAsync(Text(command, "q"), Text(command, "category"), null, false, page.Skip / Math.Max(page.Take, 1) + 1, Math.Min(100, page.Take), caller, ct);
        if (Flag(command, "json")) return Json(output, new { items, total });
        if (items.Count == 0)
        {
            output.Info("No reports.");
            return 0;
        }
        output.Table(items.Select(r => new object?[] { r.Id, r.Title, r.Category ?? "", r.Origin, r.Favorite ? "★" : "" }).ToList(),
            [Col.Code("Id"), Col.Text("Title"), Col.Text("Category"), Col.Text("Origin"), Col.Text("Fav")],
            new CliTableOptions { Total = total, Page = page, RowCommand = row => $"reports show {((object?[])row)[0]}" });
        return 0;
    }
}

internal sealed class ShowReport : ReportsProcessor
{
    /// <inheritdoc />
    public override bool? ReadOnly { get; set; } = true;
    public ShowReport(ReportsService service, IServiceProvider services) : base(service, services, "show", "Shows a report: parameters, datasets and blocks")
    {
        TakesValue();
        RequiredPermissions = [ReportsPermissions.Read];
        Parameters = [Param("json", "Print the definition as JSON", CommandParameterType.Boolean)];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ReportsCaller caller, CancellationToken ct)
    {
        var def = await Service.GetReportAsync(Id(command, "name the report: reports show <id>"), caller, ct);
        if (Flag(command, "json")) return Json(output, def);
        output.Heading(def.Title, icon: "file");
        output.KeyValue(new List<KeyValuePair<string, object?>> { new("Id", def.Id), new("Origin", def.Origin), new("Category", def.Category ?? ""), new("Version", def.Version), new("Description", def.Description ?? "") });
        if (def.Parameters.Count > 0)
        {
            output.Heading("Parameters", level: 2);
            output.Table(def.Parameters.Select(p => new object?[] { p.Key, p.Type, p.Required == true ? "yes" : "", p.Label, Cell(p.Default) }).ToList(),
                [Col.Code("Key"), Col.Text("Type"), Col.Text("Required"), Col.Text("Label"), Col.Text("Default")]);
        }
        output.Heading("Datasets", level: 2);
        output.Table(def.Datasets.Select(d => new object?[] { d.Id, d.Source.Provider, d.Source.Source, d.Source.Query != null ? "query" : d.Source.Model != null ? "builder" : "" }).ToList(),
            [Col.Code("Id"), Col.Text("Provider"), Col.Text("Source"), Col.Text("Kind")]);
        output.Heading("Blocks", level: 2);
        output.Table(def.Blocks.Select(b => new object?[] { b.Id, b.Type, b.Dataset ?? "", b.Title ?? "" }).ToList(), [Col.Code("Id"), Col.Text("Type"), Col.Text("Dataset"), Col.Text("Title")]);
        output.Actions([new CliAction { Label = "Run it", Command = $"reports run {def.Id}" }]);
        return 0;
    }
}

internal sealed class RunReport : ReportsProcessor
{
    public RunReport(ReportsService service, IServiceProvider services) : base(service, services, "run", "Runs a report and shows its stats, tables and charts")
    {
        TakesValue();
        RequiredPermissions = [ReportsPermissions.Run];
        Parameters = [ParamFlag, TzFlag, Param("json", "Print the run as JSON", CommandParameterType.Boolean)];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ReportsCaller caller, CancellationToken ct)
    {
        var id = Id(command, "name the report: reports run <id> [--param key=value]...");
        var (parameters, tz) = RunArgs(command);
        var def = await Service.GetReportAsync(id, caller, ct);
        var run = await Service.RunReportByIdAsync(id, parameters, tz, caller, ct);
        if (Flag(command, "json"))
        {
            Json(output, run);
            return run.Status == "failed" ? 1 : 0;
        }
        WriteRun(output, run, def);
        return run.Status == "failed" ? 1 : 0;
    }

    /// <summary>Writes a run to the terminal: stats, tables and charts in block order.</summary>
    internal static void WriteRun(ICliOutput output, ReportRun run, ReportDefinition def, int maxRows = 50)
    {
        output.Heading(run.ReportTitle, icon: "file");
        var kv = new List<KeyValuePair<string, object?>> { new("Run", run.Id), new("Started", run.StartedAt), new("Status", run.Status), new("Duration", $"{run.Duration} ms") };
        kv.AddRange(def.Parameters.Select(p => new KeyValuePair<string, object?>(string.IsNullOrEmpty(p.Label) ? p.Key : p.Label, run.Params.TryGetValue(p.Key, out var v) ? Cell(v) : "")));
        output.KeyValue(kv);
        foreach (var (id, d) in run.Datasets)
            if (d.Error != null) output.Error($"{id}: {d.Error.Message}");
        foreach (var b in def.Blocks)
        {
            switch (b.Type)
            {
                case "stat":
                    run.Stats.TryGetValue(b.Id, out var s);
                    var column = b.Dataset != null && run.Datasets.TryGetValue(b.Dataset, out var ds) ? ds.Columns.FirstOrDefault(c => c.Key == b.Value) : null;
                    var value = ReportsFormat.Stat(s?.Value, b, b.Dataset != null ? run.Datasets.GetValueOrDefault(b.Dataset) : null, column, run.TimeZone);
                    var change = s?.Change is { } ch ? $" ({(ch >= 0 ? "+" : "")}{Math.Round(ch * 1000) / 10}% vs previous period)" : "";
                    output.KeyValue(new List<KeyValuePair<string, object?>> { new(b.Label ?? b.Title ?? b.Value ?? b.Id, value + change) });
                    if (s?.Sparkline is { Count: > 0 } sp) output.Sparkline(sp);
                    break;
                case "table":
                    if (b.Dataset == null || !run.Datasets.TryGetValue(b.Dataset, out var d) || d.Error != null) break;
                    if (!string.IsNullOrEmpty(b.Title)) output.Heading(b.Title, level: 2);
                    var shown = b.Columns is { Count: > 0 }
                        ? b.Columns.Select(k => d.Columns.FindIndex(c => c.Key == k)).Where(i => i >= 0).ToList()
                        : Enumerable.Range(0, d.Columns.Count).Where(i => d.Columns[i].Hidden != true).ToList();
                    output.Table(d.Rows.Take(maxRows).Select(r => shown.Select(i => (object?)ReportsFormat.Value(r[i], null, d.Columns[i], run.TimeZone)).ToArray()).ToList(),
                        shown.Select(i => Col.Text(d.Columns[i].Label ?? d.Columns[i].Key)).ToList());
                    if (d.RowCount > maxRows) output.Info($"Showing {maxRows} of {d.RowCount} rows; export the report for all of them.");
                    break;
                case "chart":
                    if (run.Charts.TryGetValue(b.Id, out var data) && data.Series.Count > 0) WriteChart(output, b.Title, data);
                    break;
                case "text":
                    if (run.Texts.TryGetValue(b.Id, out var t) && t.Length > 0) output.Text(t);
                    break;
            }
        }
    }

    private static void WriteChart(ICliOutput output, string? title, ReportChartData data)
    {
        var first = data.Series[0];
        if (data.Kind is "line" or "area" or "scatter")
        {
            output.Sparkline(first.Values.Select(v => v ?? 0), title ?? first.Label);
            return;
        }
        string Label(object c) => data.XType == "date" ? Convert.ToString(c)![..Math.Min(10, Convert.ToString(c)!.Length)] : Convert.ToString(c) ?? "";
        output.Bar(data.Categories.Select((c, i) => new CliChartItem { Label = Label(c), Value = first.Values.ElementAtOrDefault(i) ?? 0 }), title ?? first.Label);
    }
}

internal sealed class ExportReport : ReportsProcessor
{
    public ExportReport(ReportsService service, IServiceProvider services) : base(service, services, "export", "Exports a report (csv, json, html, svg, and xlsx, pdf, png with their plugins) and answers a download link")
    {
        TakesValue();
        RequiredPermissions = [ReportsPermissions.Run];
        Parameters = [Param("format", "csv, json, html, svg, xlsx, pdf or png"), Param("dataset", "csv: one dataset"), Param("block", "svg, png: one chart block"), ParamFlag, TzFlag];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ReportsCaller caller, CancellationToken ct)
    {
        var id = Id(command, "usage: reports export <id> --format csv|json|html|svg|xlsx|pdf|png [--param key=value]... [--dataset id] [--block id]");
        var format = Text(command, "format") ?? throw new ArgumentException("usage: reports export <id> --format csv|json|html|svg|xlsx|pdf|png [--param key=value]...");
        var (parameters, tz) = RunArgs(command);
        var outcome = await Service.ExportReportOrQueueAsync(id, format, parameters, tz, ReportsHttp.Options(Text(command, "dataset"), Text(command, "block"), null), caller, ct);
        if (outcome.Queued is { } queued)
        {
            // This process cannot make the format: a worker does, and the file is waited for here
            var progress = output.Progress($"Waiting for the worker to make the {format} file");
            var view = await Service.WaitForRunAsync(queued.RunId, caller, Service.HandoffWait, null, ct);
            if (view.Status == "failed")
            {
                progress.Fail("The export failed");
                output.Error($"Error: {view.Error?.Message ?? "the export failed"}");
                return 1;
            }
            if (view.Status != "done" || view.File == null)
            {
                progress.Fail("The worker did not finish in time");
                output.Info($"The export keeps running; its run id is {queued.RunId} (reports run-status {queued.RunId}).");
                return 1;
            }
            progress.Done("The worker made the file");
            output.Success($"Exported {view.File.Name} ({view.File.Size} bytes).");
            output.Link(view.File.Url, view.File.Name);
            output.Info($"The link works without signing in until {view.File.ExpiresAt}.");
            return 0;
        }
        var file = outcome.File!;
        var link = await Service.CreateLinkAsync(id, file.Run.Id, format, null, caller, ct);
        output.Success($"Exported {file.Name} ({file.Bytes.Length} bytes).");
        output.Link(link.Url, file.Name);
        output.Info($"The link works without signing in until {link.ExpiresAt}.");
        return 0;
    }
}

internal sealed class RunStatus : ReportsProcessor
{
    /// <inheritdoc />
    public override bool? ReadOnly { get; set; } = true;
    public RunStatus(ReportsService service, IServiceProvider services) : base(service, services, "run-status", "How a run handed to a worker is going (queued, running, done with its link, failed)")
    {
        TakesValue();
        RequiredPermissions = [ReportsPermissions.Read];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ReportsCaller caller, CancellationToken ct)
    {
        var view = await Service.RunStatusAsync(Id(command, "usage: reports run-status <run-id>"), caller, ct);
        if (view.Status == "failed")
        {
            output.Error($"Error: {view.Error?.Message ?? "the run failed"}");
            return 1;
        }
        output.Info($"Run {view.RunId}: {view.Status}.");
        if (view.File != null) output.Link(view.File.Url, view.File.Name);
        return 0;
    }
}

internal sealed class ListRuns : ReportsProcessor
{
    /// <inheritdoc />
    public override bool? ReadOnly { get; set; } = true;
    public ListRuns(ReportsService service, IServiceProvider services) : base(service, services, "runs", "The stored runs of a report, newest first")
    {
        TakesValue();
        RequiredPermissions = [ReportsPermissions.Read];
        Parameters = [Param("json", "Print the result as JSON", CommandParameterType.Boolean), .. QdPaging.Parameters()];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ReportsCaller caller, CancellationToken ct)
    {
        var page = QdPaging.From(command);
        var (items, total) = await Service.ListRunsAsync(Id(command, "name the report: reports runs <id>"), page.Skip / Math.Max(page.Take, 1) + 1, Math.Min(100, page.Take), caller, ct);
        if (Flag(command, "json")) return Json(output, new { items, total });
        if (items.Count == 0)
        {
            output.Info("No runs.");
            return 0;
        }
        output.Table(items.Select(r => new object?[] { r.Id, r.StartedAt, r.Status, r.Trigger, r.User ?? "", r.Duration }).ToList(),
            [Col.Code("Id"), Col.DateTime("Started"), Col.Text("Status"), Col.Text("Trigger"), Col.Text("User"), Col.Number("ms")], new CliTableOptions { Page = page, Total = total });
        return 0;
    }
}

internal sealed class ListSchedules : ReportsProcessor
{
    public ListSchedules(ReportsService service, IServiceProvider services) : base(service, services, "schedules", "The schedules of a report")
    {
        TakesValue();
        RequiredPermissions = [ReportsPermissions.Schedule];
        Parameters = [Param("json", "Print the result as JSON", CommandParameterType.Boolean)];
        Processors = [new ScheduleAdd(service, services), new ScheduleRemove(service, services), new ScheduleEnable(service, services, true), new ScheduleEnable(service, services, false), new ScheduleRunNow(service, services)];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ReportsCaller caller, CancellationToken ct)
    {
        var items = await Service.ListSchedulesAsync(Id(command, "name the report: reports schedules <id>"), caller, ct);
        if (Flag(command, "json")) return Json(output, items);
        if (items.Count == 0)
        {
            output.Info("No schedules.");
            return 0;
        }
        output.Table(items.Select(s => new object?[] { s.Id, s.Name, s.Cron, s.TimeZone, string.Join(",", s.Formats), s.Enabled ? "yes" : "no", s.LastRunAt ?? "", s.LastStatus ?? "" }).ToList(),
            [Col.Code("Id"), Col.Text("Name"), Col.Code("Cron"), Col.Text("Time zone"), Col.Text("Formats"), Col.Text("Enabled"), Col.DateTime("Last run"), Col.Text("Last status")]);
        return 0;
    }
}

internal sealed class ScheduleGroup : ReportsProcessor
{
    public ScheduleGroup(ReportsService service, IServiceProvider services) : base(service, services, "schedule", "Schedule actions: run <report-id> <schedule-id>")
    {
        Processors = [new ScheduleRun(service, services)];
    }

    protected override Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ReportsCaller caller, CancellationToken ct)
    {
        output.Info("Usage: reports schedule run <report-id> <schedule-id>");
        return Task.FromResult(0);
    }
}

internal sealed class ScheduleRun : ReportsProcessor
{
    /// <inheritdoc />
    public override bool? Destructive { get; set; } = true;
    public ScheduleRun(ReportsService service, IServiceProvider services) : base(service, services, "run", "Runs a schedule now: the report, its files and the delivery")
    {
        TakesValue();
        RequiredPermissions = [ReportsPermissions.Schedule];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ReportsCaller caller, CancellationToken ct)
    {
        var words = QdValueHelpers.GetPositionals(command);
        if (words.Count < 2) throw new ArgumentException("usage: reports schedule run <report-id> <schedule-id>");
        var outcome = await Service.RunScheduleNowAsync(words[0], words[1], caller, ct);
        if (outcome.Queued is { } queued)
        {
            output.Success($"Queued: runs in the worker (run {queued.RunId}).");
            return 0;
        }
        var run = outcome.Run!;
        output.Success($"Ran {run.ReportTitle}: {run.Status} (run {run.Id}).");
        return 0;
    }
}
