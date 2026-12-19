using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Cli.Mcp;

namespace Qodalis.Cli.Plugin.Reports;

/// <summary>
/// The reports MCP tools, all read-only: <c>reports_list</c>, <c>reports_get</c> (<c>reports:read</c>), <c>reports_run</c> (the summary and the
/// first 50 rows of each dataset) and <c>reports_export</c> (a signed download link) (<c>reports:run</c>). Every call goes through
/// <see cref="ReportsService"/>: its permissions and audit apply.
/// </summary>
public sealed class ReportsMcpToolProvider(ReportsService service) : IMcpToolProvider
{
    /// <summary>Rows of each dataset <c>reports_run</c> returns.</summary>
    public const int McpRows = 50;

    public string? Feature => "reports";

    private static McpToolResult Result(object value, string? text = null)
    {
        var structured = JsonSerializer.SerializeToNode(value, value.GetType(), ReportsJson.Options) as JsonObject ?? [];
        return McpToolResult.Ok(text ?? JsonSerializer.Serialize(value, value.GetType(), ReportsJson.Indented), structured);
    }

    private static Func<JsonObject, McpToolContext, CancellationToken, Task<McpToolResult>> Guarded(Func<JsonObject, ReportsCaller, CancellationToken, Task<McpToolResult>> fn) =>
        async (args, context, ct) =>
        {
            try
            {
                return await fn(args, ReportsCaller.Of(context.Principal), ct);
            }
            catch (Exception ex) when (ex is ReportException or ArgumentException or InvalidOperationException)
            {
                return McpToolResult.Error(ex.Message);
            }
        };

    private static Dictionary<string, object?> ParamsOf(JsonObject args) => ReportsService.ParamsOf(args["params"]);

    public Task<IReadOnlyList<McpToolDefinition>> GetToolsAsync(McpToolContext context, CancellationToken cancellationToken)
    {
        IReadOnlyList<McpToolDefinition> tools =
        [
            new()
            {
                Name = "reports_list",
                Description = "Lists reports: id, title, category, origin (code or ui). Filter by category or a text in the id, title or description",
                InputSchema = McpSchema.Object(new JsonObject
                {
                    ["q"] = McpSchema.Property("string", "Text to search"), ["category"] = McpSchema.Property("string"),
                    ["page"] = McpSchema.Property("integer", "Page (default 1)"), ["size"] = McpSchema.Property("integer", "Reports per page (1-100, default 25)"),
                }),
                RequiredPermissions = [ReportsPermissions.Read],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded(async (args, caller, ct) =>
                {
                    var (items, total) = await service.ListReportsAsync(McpSchema.GetString(args, "q"), McpSchema.GetString(args, "category"), null, false,
                        (int?)McpSchema.GetInt64(args, "page") ?? 1, (int?)McpSchema.GetInt64(args, "size") ?? 25, caller, ct);
                    return Result(new { items, total }, items.Count == 0 ? "No reports" : string.Join('\n', items.Select(i => $"{i.Id}: {i.Title}{(string.IsNullOrEmpty(i.Category) ? "" : $" [{i.Category}]")}")));
                }),
            },
            new()
            {
                Name = "reports_get",
                Description = "One report definition: parameters, datasets and blocks",
                InputSchema = McpSchema.Object(new JsonObject { ["id"] = McpSchema.Property("string", "The report id") }, "id"),
                RequiredPermissions = [ReportsPermissions.Read],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded(async (args, caller, ct) => Result(await service.GetReportAsync(McpSchema.GetString(args, "id") ?? "", caller, ct))),
            },
            new()
            {
                Name = "reports_run",
                Description = $"Runs a report: the status, stats, texts and the first {McpRows} rows of each dataset. params: an object of parameter values (a date range: a preset such as last-7-days or {{ from, to }}); timeZone: IANA, default UTC",
                InputSchema = McpSchema.Object(new JsonObject
                {
                    ["id"] = McpSchema.Property("string", "The report id"), ["params"] = McpSchema.Property("object", "Parameter values by key"),
                    ["timeZone"] = McpSchema.Property("string", "IANA time zone, default UTC"),
                }, "id"),
                RequiredPermissions = [ReportsPermissions.Run],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded(async (args, caller, ct) =>
                {
                    var run = await service.RunReportByIdAsync(McpSchema.GetString(args, "id") ?? "", ParamsOf(args), McpSchema.GetString(args, "timeZone") ?? "UTC", caller, ct);
                    var datasets = run.Datasets.ToDictionary(d => d.Key, d => new
                    {
                        columns = d.Value.Columns.Select(c => c.Key).ToList(), rowCount = d.Value.RowCount, truncated = d.Value.Truncated, rows = d.Value.Rows.Take(McpRows).ToList(), error = d.Value.Error,
                    });
                    return Result(new { id = run.Id, status = run.Status, startedAt = run.StartedAt, @params = run.Params, stats = run.Stats, texts = run.Texts, datasets });
                }),
            },
            new()
            {
                Name = "reports_export",
                Description = "Runs a report, exports it (csv, json, html, svg, xlsx, pdf or png) and returns a signed download link that works without signing in",
                InputSchema = McpSchema.Object(new JsonObject
                {
                    ["id"] = McpSchema.Property("string", "The report id"), ["format"] = McpSchema.Property("string", "csv, json, html, svg, xlsx, pdf or png"),
                    ["params"] = McpSchema.Property("object", "Parameter values by key"), ["timeZone"] = McpSchema.Property("string"),
                    ["dataset"] = McpSchema.Property("string", "csv: one dataset"), ["block"] = McpSchema.Property("string", "svg, png: one chart block"),
                }, "id", "format"),
                RequiredPermissions = [ReportsPermissions.Run],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded(async (args, caller, ct) =>
                {
                    var id = McpSchema.GetString(args, "id") ?? "";
                    var format = McpSchema.GetString(args, "format") ?? "";
                    var file = await service.ExportReportAsync(id, format, ParamsOf(args), McpSchema.GetString(args, "timeZone") ?? "UTC",
                        ReportsHttp.Options(McpSchema.GetString(args, "dataset"), McpSchema.GetString(args, "block"), null), caller, ct);
                    var link = await service.CreateLinkAsync(id, file.Run.Id, format, null, caller, ct);
                    return Result(new { name = file.Name, size = file.Bytes.Length, url = link.Url, expiresAt = link.ExpiresAt }, $"{file.Name}: {link.Url} (until {link.ExpiresAt})");
                }),
            },
        ];
        return Task.FromResult(tools);
    }
}
