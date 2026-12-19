using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Abstractions;
using Qodalis.Cli.Abstractions.Helpers;
using Qodalis.Cli.Models;

namespace Qodalis.Cli.Plugin.Reports;

/// <summary>Resolves a host name to its addresses (DI: a host registers its own; the default asks DNS).</summary>
internal interface IReportsHostResolver
{
    Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct);
}

/// <summary>The limits of <c>reports import --url</c> (DI: tests register shorter ones).</summary>
internal sealed record ReportsImportLimits(TimeSpan Timeout, int MaxBytes)
{
    public static readonly ReportsImportLimits Default = new(TimeSpan.FromSeconds(15), 1_000_000);
}

internal sealed class ImportReport : ReportsAuthoringProcessor
{
    /// <summary>The name of the client <c>--url</c> is fetched with (an <see cref="IHttpClientFactory"/> in DI answers it; tests register their own).</summary>
    public const string ClientName = "qodalis-reports-import";

    public ImportReport(ReportsService service, IServiceProvider services) : base(service, services, "import", "Imports a report definition from JSON, a file of the file storage or an https URL")
    {
        Parameters = [Flag("json", "The definition as JSON"), Flag("url", "An https URL of a definition (public hosts only, up to 1 MB, 15 seconds)"), Flag("file", "A file with the definition, read through the server's file storage"), Switch("overwrite", "Replace a report of the same id")];
        Examples = [new("reports import --json '{\"id\":\"sales\",\"title\":\"Sales\",\"datasets\":[],\"blocks\":[]}'"), new("reports import --url https://example.com/sales.json --overwrite")];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ReportsCaller caller, CancellationToken ct)
    {
        var w = Start(command, output, caller, ct);
        string json;
        if (w.F.Get("json") is { } given) json = given;
        else if (w.F.Get("url") is { } url) json = await FetchAsync(url, ct);
        else if (w.F.Get("file") is { } file) json = await w.ReadFileAsync(file, "file");
        else if (w.Interactive) json = await ReadLinesAsync(output);
        else throw ReportException.Of("invalid_parameter", "--json (a definition), --url (an https URL) or --file is required");
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(json);
        }
        catch (JsonException e)
        {
            throw ReportException.Of("invalid_definition", $"the definition is not valid JSON: {e.Message}", ("path", ""));
        }
        var saved = await Service.ImportReportAsync(new JsonObject { ["definition"] = node, ["overwrite"] = Flag(command, "overwrite") }, caller, ct);
        Saved(output, "Imported", saved);
        output.Text($"Run it with: reports run {saved.Id}");
        return 0;
    }

    /// <summary>Lines until an empty one (a multi-line value in a terminal that has only one-line inputs).</summary>
    private static async Task<string> ReadLinesAsync(ICliOutput output)
    {
        var lines = new List<string>();
        while (true)
        {
            var line = await output.InputAsync(lines.Count == 0 ? "Definition JSON" : "Definition JSON (an empty line ends it)", null) ?? throw new WizardCancelled();
            if (line == "") break;
            lines.Add(line);
        }
        return string.Join('\n', lines);
    }

    /// <summary>Downloads a definition: https only, no local or private address (the host is resolved and every address checked; a redirect is refused), 15 seconds, 1 MB.</summary>
    private async Task<string> FetchAsync(string url, CancellationToken ct)
    {
        var limits = Services.GetService<ReportsImportLimits>() ?? ReportsImportLimits.Default;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) throw ReportException.Of("invalid_parameter", $"--url is not a URL: {url}");
        if (uri.Scheme != Uri.UriSchemeHttps) throw ReportException.Of("invalid_parameter", "--url must be an https URL");
        const string refused = "--url may not point to a local or private address";
        var host = uri.Host.Trim('[', ']');
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase))
            throw ReportException.Of("invalid_parameter", refused);
        IPAddress[] addresses;
        try
        {
            var resolver = Services.GetService<IReportsHostResolver>();
            addresses = resolver != null ? await resolver.ResolveAsync(host, ct) : IPAddress.TryParse(host, out var literal) ? [literal] : await Dns.GetHostAddressesAsync(host, ct);
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException)
        {
            throw ReportException.Of("invalid_parameter", $"--url: the host \"{host}\" cannot be resolved");
        }
        if (addresses.Length == 0) throw ReportException.Of("invalid_parameter", $"--url: the host \"{host}\" cannot be resolved");
        if (addresses.Any(IsPrivate)) throw ReportException.Of("invalid_parameter", refused);

        var factory = Services.GetService<IHttpClientFactory>();
        using var owned = factory == null ? new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan } : null;
        var client = owned ?? factory!.CreateClient(ClientName);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(limits.Timeout);
        try
        {
            using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            var status = (int)response.StatusCode;
            if (status is >= 300 and < 400 || response.RequestMessage?.RequestUri is { } final && final != uri) throw ReportException.Of("invalid_parameter", "--url answered a redirect, which is refused: give the final address");
            if (!response.IsSuccessStatusCode) throw ReportException.Of("invalid_parameter", $"--url answered {status}");
            if (response.Content.Headers.ContentLength > limits.MaxBytes) throw ReportException.Of("invalid_parameter", "the definition is larger than 1 MB");
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            using var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            int read;
            while ((read = await stream.ReadAsync(chunk, deadline.Token)) > 0)
            {
                buffer.Write(chunk, 0, read);
                if (buffer.Length > limits.MaxBytes) throw ReportException.Of("invalid_parameter", "the definition is larger than 1 MB");
            }
            return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw ReportException.Of("invalid_parameter", $"--url did not answer within {(int)Math.Ceiling(limits.Timeout.TotalSeconds)} seconds");
        }
        catch (HttpRequestException ex)
        {
            throw ReportException.Of("invalid_parameter", $"--url could not be fetched: {ex.Message}");
        }
    }

    internal static bool IsPrivate(IPAddress address)
    {
        var ip = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any)) return true;
        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            var v6 = ip.GetAddressBytes();
            return ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast || (v6[0] & 0xFE) == 0xFC;
        }
        var b = ip.GetAddressBytes();
        return b[0] is 0 or 10 or 127 || b[0] == 172 && b[1] is >= 16 and <= 31 || b[0] == 192 && b[1] == 168 || b[0] == 169 && b[1] == 254 || b[0] == 100 && b[1] is >= 64 and <= 127 || b[0] >= 224;
    }
}

internal sealed class DefinitionReport : ReportsProcessor
{
    public DefinitionReport(ReportsService service, IServiceProvider services) : base(service, services, "definition", "Prints the definition of a report as JSON, to copy or save (reports import takes it)")
    {
        TakesValue();
        RequiredPermissions = [ReportsPermissions.Read];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ReportsCaller caller, CancellationToken ct) =>
        Json(output, await Service.DefinitionJsonAsync(Id(command, "name the report: reports definition <id>"), caller, ct));
}

internal sealed class DuplicateReport : ReportsAuthoringProcessor
{
    public DuplicateReport(ReportsService service, IServiceProvider services) : base(service, services, "duplicate", "Copies a report under a new id")
    {
        TakesValue();
        Parameters = [Flag("id", "The id of the copy (default: <id>-copy)"), Flag("title", "The title of the copy (default: <title> (copy))")];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ReportsCaller caller, CancellationToken ct)
    {
        var id = Id(command, "usage: reports duplicate <id> [--id new-id] [--title \"New title\"]");
        var f = Flags.From(command);
        var body = new JsonObject();
        if (f.Get("id") is { } newId) body["id"] = newId;
        if (f.Get("title") is { } title) body["title"] = title;
        Saved(output, "Created", await Service.DuplicateReportAsync(id, body, caller, ct));
        return 0;
    }
}

internal sealed class RemoveReport : ReportsAuthoringProcessor
{
    public RemoveReport(ReportsService service, IServiceProvider services) : base(service, services, "rm", "Deletes a report with its runs, files and schedules")
    {
        TakesValue();
        Parameters = [YesFlag];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ReportsCaller caller, CancellationToken ct)
    {
        var id = Id(command, "usage: reports rm <id> [--yes]");
        var w = Start(command, output, caller, ct);
        var def = await Service.GetReportAsync(id, caller, ct);
        if (!await w.YesAsync($"Delete the report {def.Title} ({def.Id}) with its runs and schedules?"))
        {
            output.Info("Not deleted.");
            return 1;
        }
        await Service.DeleteReportAsync(id, caller, ct);
        output.Success($"Deleted the report {id}.");
        return 0;
    }
}

internal sealed class PreviewReport : ReportsAuthoringProcessor
{
    public PreviewReport(ReportsService service, IServiceProvider services) : base(service, services, "preview", "Runs the current definition without storing a run")
    {
        TakesValue();
        Parameters = [ParamFlag, TzFlag, Switch("json", "Print the run as JSON")];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ReportsCaller caller, CancellationToken ct)
    {
        var id = Id(command, "usage: reports preview <id> [--param key=value]... [--tz zone]");
        var (parameters, tz) = RunArgs(command);
        var def = await Service.GetReportAsync(id, caller, ct);
        var run = await Service.PreviewAsync(new JsonObject
        {
            ["definition"] = Wizard.Node(def), ["timeZone"] = tz,
            ["params"] = new JsonObject(parameters.Select(p => KeyValuePair.Create(p.Key, JsonValue.Create(p.Value?.ToString()) as JsonNode))),
        }, caller, ct);
        if (Flag(command, "json"))
        {
            Json(output, run);
            return run.Status == "failed" ? 1 : 0;
        }
        RunReport.WriteRun(output, run, def);
        return run.Status == "failed" ? 1 : 0;
    }
}

// ------------------------------------------------------------------ schedules

internal abstract class ScheduleProcessor : ReportsAuthoringProcessor
{
    protected ScheduleProcessor(ReportsService service, IServiceProvider services, string command, string description) : base(service, services, command, description)
    {
        TakesValue();
        RequiredPermissions = [ReportsPermissions.Schedule];
    }

    /// <summary><c>&lt;schedule-id&gt;</c>, or <c>&lt;report-id&gt; &lt;schedule-id&gt;</c>.</summary>
    protected async Task<(string ReportId, string ScheduleId)> ResolveAsync(CliProcessCommand command, string usage, CancellationToken ct)
    {
        var words = CliValueHelpers.GetPositionals(command);
        if (words.Count == 0) throw new ArgumentException(usage);
        if (words.Count > 1) return (words[0], words[1]);
        var schedule = await Services.GetRequiredService<IReportsStore>().GetScheduleAsync(words[0], ct) ?? throw ReportException.Of("not_found", $"the schedule \"{words[0]}\" does not exist");
        return (schedule.ReportId, schedule.Id);
    }
}

internal sealed class ScheduleAdd : ScheduleProcessor
{
    public ScheduleAdd(ReportsService service, IServiceProvider services) : base(service, services, "add", "Schedules a report: a wizard in the web terminal, flags in scripts")
    {
        Parameters =
        [
            Flag("name", "The name of the schedule"), Flag("cron", "Five fields: minute hour day month weekday"), Flag("tz", "IANA time zone (default UTC)"),
            ParamFlag, Flag("format", "csv, json, html, xlsx, pdf, ... (separated by commas; the server's exporters)"),
            Flag("delivery", "none, hook or messaging"), Flag("channel", "messaging: email, sms, push or chat"), Flag("to", "messaging: addresses or user:<id>, separated by commas"), Switch("attach", "messaging: attach the files"),
        ];
        Examples = [new("reports schedules add sales --name Daily --cron \"0 8 * * *\" --tz Europe/Chisinau --format csv,pdf --delivery messaging --channel email --to ana@example.com --attach")];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ReportsCaller caller, CancellationToken ct)
    {
        var id = Id(command, "usage: reports schedules add <id> --name n --cron \"0 8 * * *\" [--tz zone] [--format csv] [--delivery none|hook|messaging]");
        var w = Start(command, output, caller, ct);
        if (w.F.Get("time-zone") is { } alias && !w.F.Has("tz")) w.F.Add("tz", alias);
        var def = await Service.GetReportAsync(id, caller, ct);
        var body = new JsonObject();
        body["name"] = await w.TextAsync("name", "Name of the schedule", $"{def.Title} schedule", required: true);

        var cron = w.F.Get("cron");
        if (cron == null && w.Interactive)
        {
            var preset = await w.SelectAsync("cron", "When should it run?", Wizard.CronOptions());
            cron = preset == Wizard.NewValue ? await w.TextAsync("cron", "Cron expression (minute hour day month weekday)", required: true, placeholder: "0 8 * * *") : preset;
        }
        body["cron"] = cron ?? throw new CliPromptUnavailableException("When should it run? (a cron expression)", "cron");
        body["timeZone"] = await w.SelectAsync("tz", "Time zone", Wizard.TimeZoneOptions(), "UTC");

        var (parameters, _) = RunArgs(command);
        var values = new JsonObject(parameters.Select(p => KeyValuePair.Create(p.Key, JsonValue.Create(p.Value?.ToString()) as JsonNode)));
        if (parameters.Count == 0 && w.Interactive) await AskParamsAsync(w, def, values);
        if (values.Count > 0) body["params"] = values;

        var exporters = Service.Exporters.Select(e => new CliPromptOption($"{e.Title} ({e.Format})", e.Format)).ToList();
        var formats = await w.MultiAsync("format", "Formats of the files", exporters, exporters.Any(e => e.Value == "html") ? ["html"] : null, required: false);
        if (formats is { Count: > 0 }) body["formats"] = new JsonArray(formats.Select(f => (JsonNode)JsonValue.Create(f)!).ToArray());

        var kind = await w.SelectAsync("delivery", "Where should the files go?", [new("Nowhere: keep the run in the report's history", "none"), new("The host's delivery hook", "hook"), new("Send a message", "messaging")], "none");
        if (kind == "hook") body["delivery"] = new JsonObject { ["kind"] = "hook" };
        else if (kind == "messaging")
        {
            var channel = await w.SelectAsync("channel", "Channel", Wizard.Options(["email", "sms", "push", "chat"]), "email");
            var to = await w.TextAsync("to", "Recipients (addresses or user:<id>, separated by commas)", required: true);
            var attach = await w.ConfirmAsync("Attach the files?", "attach", false);
            body["delivery"] = new JsonObject
            {
                ["kind"] = "messaging", ["channel"] = channel, ["to"] = new JsonArray(to!.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(t => (JsonNode)JsonValue.Create(t)!).ToArray()), ["attach"] = attach,
            };
        }
        else if (kind is not (null or "none")) throw new ArgumentException("--delivery is none, hook or messaging");

        var s = await Service.CreateScheduleAsync(id, body, caller, ct);
        output.Success($"Scheduled \"{s.Name}\" ({s.Id}): {s.Cron} in {s.TimeZone}, {string.Join(", ", s.Formats)}.");
        output.Actions([new CliAction { Label = "Run it now", Command = $"reports schedules run {s.Id}" }, new CliAction { Label = "List the schedules", Command = $"reports schedules {id}" }]);
        return 0;
    }

    /// <summary>The values of the report's parameters for this schedule: one prompt each, an empty answer leaves the report's default.</summary>
    private static async Task AskParamsAsync(Wizard w, ReportDefinition def, JsonObject values)
    {
        foreach (var p in def.Parameters)
        {
            var label = string.IsNullOrEmpty(p.Label) ? p.Key : p.Label;
            switch (p.Type)
            {
                case "dateRange":
                {
                    var v = await w.Out.SelectAsync($"{label}", [new("The report's default", Wizard.NoneValue), .. Wizard.Options(ReportsTime.DateRangePresets)], Wizard.NoneValue) ?? throw new WizardCancelled();
                    if (v != Wizard.NoneValue) values[p.Key] = v;
                    break;
                }
                case "boolean":
                {
                    var v = await w.Out.SelectAsync($"{label}", [new("The report's default", Wizard.NoneValue), new("Yes", "true"), new("No", "false")], Wizard.NoneValue) ?? throw new WizardCancelled();
                    if (v != Wizard.NoneValue) values[p.Key] = v == "true" ? "true" : "false";
                    break;
                }
                case "enum" when p.StaticOptions is { Count: > 0 } options:
                {
                    var v = await w.Out.SelectAsync($"{label}", [new("The report's default", Wizard.NoneValue), .. options.Select(o => new CliPromptOption(o.Label, o.Value))], Wizard.NoneValue) ?? throw new WizardCancelled();
                    if (v != Wizard.NoneValue) values[p.Key] = v;
                    break;
                }
                case "multiEnum" when p.StaticOptions is { Count: > 0 } options:
                {
                    var v = await w.Out.MultiSelectAsync($"{label} (none: the report's default)", options.Select(o => new CliPromptOption(o.Label, o.Value)).ToList()) ?? throw new WizardCancelled();
                    if (v.Length > 0) values[p.Key] = string.Join(',', v);
                    break;
                }
                default:
                {
                    var v = (await w.Out.InputAsync($"{label} (empty: the report's default)") ?? throw new WizardCancelled()).Trim();
                    if (v != "") values[p.Key] = v;
                    break;
                }
            }
        }
    }
}

internal sealed class ScheduleRemove : ScheduleProcessor
{
    public ScheduleRemove(ReportsService service, IServiceProvider services) : base(service, services, "rm", "Deletes a schedule")
    {
        Parameters = [YesFlag];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ReportsCaller caller, CancellationToken ct)
    {
        var (reportId, sid) = await ResolveAsync(command, "usage: reports schedules rm <schedule-id> [--yes]", ct);
        var w = Start(command, output, caller, ct);
        if (!await w.YesAsync($"Delete the schedule {sid}?"))
        {
            output.Info("Not deleted.");
            return 1;
        }
        await Service.DeleteScheduleAsync(reportId, sid, caller, ct);
        output.Success($"Deleted the schedule {sid}.");
        return 0;
    }
}

internal sealed class ScheduleEnable : ScheduleProcessor
{
    private readonly bool _enabled;

    public ScheduleEnable(ReportsService service, IServiceProvider services, bool enabled) : base(service, services, enabled ? "enable" : "disable", enabled ? "Turns a schedule on" : "Turns a schedule off")
    {
        _enabled = enabled;
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ReportsCaller caller, CancellationToken ct)
    {
        var (reportId, sid) = await ResolveAsync(command, $"usage: reports schedules {Command} <schedule-id>", ct);
        var s = await Service.UpdateScheduleAsync(reportId, sid, new JsonObject { ["enabled"] = _enabled }, caller, ct);
        output.Success($"The schedule \"{s.Name}\" is {(s.Enabled ? "on" : "off")}.");
        return 0;
    }
}

internal sealed class ScheduleRunNow : ScheduleProcessor
{
    public ScheduleRunNow(ReportsService service, IServiceProvider services) : base(service, services, "run", "Runs a schedule now: the report, its files and the delivery")
    {
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ReportsCaller caller, CancellationToken ct)
    {
        var (reportId, sid) = await ResolveAsync(command, "usage: reports schedules run <schedule-id>", ct);
        var run = await Service.RunScheduleNowAsync(reportId, sid, caller, ct);
        output.Success($"Ran {run.ReportTitle}: {run.Status} (run {run.Id}).");
        return 0;
    }
}
