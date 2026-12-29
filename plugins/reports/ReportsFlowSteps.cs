using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Flows;

namespace Qodalis.Server.Plugin.Reports;

/// <summary>
/// The flow step <c>reports.generate</c>, shared with the flows plugin as an <see cref="IFlowStepProvider"/> (the reports plugin does not reference flows): runs a report
/// as the flow (its caller holds the permissions the flow lists, so the flow must grant <c>reports:run</c>) and, with a <c>format</c>, makes the file and a download
/// link. The run is stored like any run of the Console.
/// </summary>
public sealed class ReportsFlowSteps(Func<ReportsService> service) : IFlowStepProvider
{
    public string PluginId => "reports";

    public IEnumerable<FlowStepType> Steps => [Generate];

    private FlowStepType Generate => new()
    {
        Type = "reports.generate",
        Title = "Generate a report",
        Group = "Reports",
        Icon = "📊",
        Description = "Runs a report with these parameters. With a format the step also makes the file and answers a download link (valid for 24 hours); a format only a worker can make fails the step with format_unavailable (it names the formats that work).",
        Ports = ["out"],
        RequiredPermissions = [ReportsPermissions.Run],
        ConfigSchema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["report"] = new JsonObject { ["type"] = "string", ["title"] = "Report", ["description"] = "The report id", ["format"] = "report", ["choices"] = Qodalis.Server.Abstractions.Flows.FlowSchemaChoices.Of("reports") },
                ["parameters"] = new JsonObject { ["type"] = "object", ["title"] = "Parameters", ["description"] = "The report's parameters (a date range as { from, to } or a preset); templates are rendered" },
                ["format"] = new JsonObject { ["type"] = "string", ["title"] = "Format", ["description"] = "csv, xlsx or pdf, as the server offers; leave empty for the run only", ["choices"] = Qodalis.Server.Abstractions.Flows.FlowSchemaChoices.Of("reports.formats") },
                ["wait"] = new JsonObject
                {
                    ["type"] = "boolean", ["title"] = "Wait", ["default"] = true,
                    ["description"] = "Wait for the run (reports run to completion in the step); false is the same here and is kept for later",
                },
            },
            ["required"] = new JsonArray("report"),
        },
        OutputSchema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["runId"] = new JsonObject { ["type"] = "string" }, ["status"] = new JsonObject { ["type"] = "string" },
                ["fileId"] = new JsonObject { ["type"] = "string" }, ["url"] = new JsonObject { ["type"] = "string" },
            },
        },
        Execute = ExecuteAsync,
    };

    private static string Text(JsonNode? node) => node switch
    {
        null => "",
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        var other => other.ToJsonString(),
    };

    private async Task<FlowStepResult> ExecuteAsync(FlowStepContext ctx, CancellationToken ct)
    {
        var reports = service();
        var id = Text(ctx.Config["report"]);
        var caller = ReportsCaller.Of(ctx.Caller);
        var parameters = ReportsService.ParamsOf(ctx.Config["parameters"]);
        var format = Text(ctx.Config["format"]) is { Length: > 0 } f ? f : null;
        try
        {
            if (format == null)
            {
                var run = await reports.RunReportByIdAsync(id, parameters, "UTC", caller, ct);
                return FlowStepResult.Next("out", new JsonObject { ["runId"] = run.Id, ["status"] = run.Status });
            }
            // A format only a worker can make (pdf without a browser here) is not waited for: the report plugin hands such an export to a worker and tells by an
            // event, which a step cannot wait on without a hook into the flows plugin
            var here = reports.Exporters.Select(e => e.Format).ToList();
            if (!here.Contains(format)) throw new FlowStepException("format_unavailable", $"the format \"{format}\" is not available in a flow step; formats that work: {string.Join(", ", here)}");
            // The export is a stored run that keeps its rows and the file: the link is made from it
            var file = await reports.ExportReportAsync(id, format, parameters, "UTC", new ReportExportOptions(), caller, ct);
            var link = await reports.CreateLinkAsync(id, file.Run.Id, format, null, caller, ct);
            return FlowStepResult.Next("out", new JsonObject { ["runId"] = file.Run.Id, ["status"] = file.Run.Status, ["fileId"] = file.Name, ["url"] = link.Url });
        }
        catch (ReportException ex)
        {
            throw new FlowStepException(ex.Code == "not_found" ? "config_error" : ex.Code == "forbidden" ? "permission_denied" : "step_error", ex.Message);
        }
    }
}
