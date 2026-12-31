using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Output;
using Qodalis.Server.Mcp;
using Qodalis.Server.Models;
using Qodalis.Server.Tools;

namespace Qodalis.Server.Plugin.Reports;

/// <summary>
/// The reports MCP tools. Read-only (<c>readOnlyHint</c>): <c>reports_list</c>, <c>reports_get</c> (<c>reports:read</c>), <c>reports_run</c> (the summary and the
/// first 50 rows of each dataset), <c>reports_export</c> (a signed download link, or <c>{ status: "queued", runId }</c> for a format only a worker makes) (<c>reports:run</c>), <c>reports_run_status</c> (<c>reports:read</c>), <c>reports_providers</c>, <c>reports_sources</c>
/// and <c>reports_schema</c> (<c>reports:write</c>, as the service asks), <c>reports_origins</c> (the definition sources, <c>reports:admin</c>). They change data, so no read-only hint and a read-only MCP endpoint leaves them
/// out: <c>reports_create</c>, <c>reports_update</c>, <c>reports_delete</c>, <c>reports_preview</c> (an unsaved run)
/// (<c>reports:write</c>; <c>reports_compile</c> only turns a builder model into a query, so it is read-only too) and <c>reports_schedule_create/update/delete</c> (<c>reports:schedule</c>). Every call goes through
/// <see cref="ReportsService"/>: its permissions (code sources need <c>reports:admin</c>) and audit apply. A failure is an error result with the
/// <c>code</c>, the <c>path</c> and the message, as text and as structured content, so the client can fix its definition.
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
            catch (ReportException ex)
            {
                var body = JsonSerializer.SerializeToNode(ex.ToBody(), ReportsJson.Options) as JsonObject ?? [];
                return new McpToolResult { Text = ReportsProcessor.ErrorOf(ex), Structured = body, IsError = true };
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return McpToolResult.Error(ex.Message);
            }
        };

    /// <summary>The run as a tool answers: the status, stats, texts and the first <see cref="McpRows"/> rows of each dataset.</summary>
    private static McpToolResult RunResult(ReportRun run)
    {
        var datasets = run.Datasets.ToDictionary(d => d.Key, d => new
        {
            columns = d.Value.Columns.Select(c => c.Key).ToList(), rowCount = d.Value.RowCount, truncated = d.Value.Truncated, rows = d.Value.Rows.Take(McpRows).ToList(), error = d.Value.Error,
        });
        return Result(new { id = run.Id, status = run.Status, startedAt = run.StartedAt, @params = run.Params, stats = run.Stats, texts = run.Texts, datasets });
    }

    // -- previews: the check of the save and the definition as it would be saved; no dataset is run, nothing is saved ---------------------------------------

    private static readonly string[] Stamps = ["version", "createdAt", "updatedAt", "updatedBy", "origin", "originSource", "originTitle", "originDetail"];

    /// <summary>A definition as the text the diffs compare: its JSON without what the server stamps.</summary>
    private static string DefinitionText(ReportDefinition def)
    {
        var node = JsonSerializer.SerializeToNode(def, ReportsJson.Options) as JsonObject ?? [];
        foreach (var key in Stamps) node.Remove(key);
        return node.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    private static CalloutOutput Valid(ReportDefinition def) =>
        new() { Tone = "success", Value = $"The definition of \"{def.Id}\" is valid: {def.Parameters.Count} parameter(s), {def.Datasets.Count} dataset(s), {def.Blocks.Count} block(s)" };

    private static Func<JsonObject, McpToolContext, CancellationToken, Task<QdToolPreview>> Previewed(Func<JsonObject, ReportsCaller, CancellationToken, Task<List<CliServerOutput>>> fn) =>
        async (args, context, ct) =>
        {
            try
            {
                return new QdToolPreview(await fn(args, ReportsCaller.Of(context.Principal), ct));
            }
            catch (ReportException ex)
            {
                return new QdToolPreview([new CalloutOutput { Tone = "danger", Value = ReportsProcessor.ErrorOf(ex) }]);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return new QdToolPreview([new CalloutOutput { Tone = "danger", Value = ex.Message }]);
            }
        };

    /// <summary>A copy of the arguments without the keys the tool took for itself.</summary>
    private static JsonObject Body(JsonObject args, params string[] without)
    {
        var copy = (JsonObject)args.DeepClone();
        foreach (var key in without) copy.Remove(key);
        return copy;
    }

    private static Dictionary<string, object?> ParamsOf(JsonObject args) => ReportsService.ParamsOf(args["params"]);


    private const string AuthoringGuide =
        "Definition: id (lowercase letters, digits, . _ -, up to 64), title, optional description/category/icon/requiredPermission; " +
        "parameters[] {key, label, type: string|number|integer|boolean|date|datetime|dateRange|enum|multiEnum, default, required, min, max, options: [{value,label}] or {dataset,value,label}} " +
        "(a dateRange default is a preset: today, yesterday, last-7-days, last-30-days, last-90-days, this-week, last-week, ... or {from,to}); " +
        "datasets[] {id, source: {provider, source, query | model}, params: {queryParam: 'reportParam' or 'range.from'/'range.to'}, columns[] {key, label, type: string|number|integer|boolean|date|datetime|duration, format: number|currency|percent|date|datetime|duration|badge|link|bytes, decimals, currency, hidden}}; " +
        "a query refers to report parameters as @key (SQL); a model is the visual builder (see reports_schema and reports_compile); " +
        "blocks[] {id, type: stat|table|chart|text, width (1-12), title, dataset, ...}: " +
        "stat {value: column, aggregate: sum|avg|count|min|max|first|last, label, format, compare: 'previous-period' (needs one dateRange parameter), sparkline: {x, bucket}}; " +
        "table {columns[], sort: {column, desc}, totals[], pageSize}; " +
        "chart {chart: {kind: line|area|bar|donut|scatter|combo, x: column, series: [{column, label, aggregate: sum|avg|count|min|max, kind: bar|line and axis: left|right for combo}], splitBy, bucket: hour|day|week|month|quarter|year, stacked, horizontal, percent, yFormat, limit}} (a donut has one series and no splitBy); " +
        "text {markdown} (a template). Check a draft with reports_preview.";

    private static JsonNode Json(string json) => JsonNode.Parse(json)!;

    /// <summary>The visual query model schema (a fresh node each call: a node has one parent).</summary>
    private static JsonObject QueryModelSchema() => (JsonObject)Json("""
    {
      "type": "object",
      "description": "The visual query builder: from, joins, columns, where, orderBy, limit. Compiled to the source's language with the parameters bound. A column is plain, aggregated (aggregate) or bucketed (bucket), not both.",
      "properties": {
        "from": { "type": "object", "description": "{ table, schema?, alias? }", "properties": { "table": { "type": "string" }, "schema": { "type": "string" }, "alias": { "type": "string" } }, "required": ["table"] },
        "joins": { "type": "array", "items": { "type": "object", "description": "{ table, schema?, alias, type: inner|left, on: [{ left, right }] }" } },
        "columns": { "type": "array", "items": { "type": "object", "description": "{ column ('*' only with count), as?, aggregate?: count|countDistinct|sum|avg|min|max, bucket?: hour|day|week|month|quarter|year }" } },
        "where": { "type": "array", "items": { "type": "object", "description": "{ column, op: = != < <= > >= in notIn contains startsWith endsWith isNull isNotNull between inRange, value }: value is a literal or { param: 'key' }; in/notIn: an array or a multiEnum param; between: [low, high]; inRange: { param: 'range' } (a dateRange parameter); isNull/isNotNull: no value" } },
        "orderBy": { "type": "array", "items": { "type": "object", "description": "{ column, desc? }" } },
        "limit": { "type": "integer" }
      },
      "required": ["from", "columns"]
    }
    """);

    private static JsonObject DefinitionProperties() => (JsonObject)Json("""
    {
      "id": { "type": "string", "description": "Lowercase letters, digits, . _ - (up to 64)" },
      "title": { "type": "string" },
      "description": { "type": "string" },
      "category": { "type": "string" },
      "icon": { "type": "string" },
      "requiredPermission": { "type": "string", "description": "A permission the caller also needs to see and run the report" },
      "parameters": { "type": "array", "description": "The values the user gives a run", "items": { "type": "object", "properties": {
        "key": { "type": "string" }, "label": { "type": "string" }, "description": { "type": "string" },
        "type": { "type": "string", "enum": ["string", "number", "integer", "boolean", "date", "datetime", "dateRange", "enum", "multiEnum"] },
        "required": { "type": "boolean" }, "default": {}, "min": { "type": "number" }, "max": { "type": "number" },
        "options": { "description": "enum/multiEnum: [{ value, label }] or { dataset, value, label } (the values of a dataset)" } },
        "required": ["key", "label", "type"] } },
      "datasets": { "type": "array", "description": "The data of the report", "items": { "type": "object", "properties": {
        "id": { "type": "string" },
        "source": { "type": "object", "description": "{ provider, source, query? | model? }: a free query (when capabilities.query) or a visual model (when capabilities.builder), see reports_sources", "properties": {
          "provider": { "type": "string" }, "source": { "type": "string" }, "query": { "type": "string" }, "model": { "type": "object" }, "options": { "type": "object" } },
          "required": ["provider", "source"] },
        "params": { "type": "object", "description": "Query parameter name -> report parameter key (or range.from / range.to)" },
        "columns": { "type": "array", "items": { "type": "object", "properties": {
          "key": { "type": "string" }, "label": { "type": "string" },
          "type": { "type": "string", "enum": ["string", "number", "integer", "boolean", "date", "datetime", "duration"] },
          "format": { "type": "string", "enum": ["number", "currency", "percent", "date", "datetime", "duration", "badge", "link", "bytes"] },
          "decimals": { "type": "integer" }, "currency": { "type": "string" }, "currencyColumn": { "type": "string" }, "hidden": { "type": "boolean" } },
          "required": ["key"] } } },
        "required": ["id", "source"] } },
      "blocks": { "type": "array", "description": "What the report shows, in order", "items": { "type": "object", "properties": {
        "id": { "type": "string" }, "type": { "type": "string", "enum": ["stat", "table", "chart", "text"] }, "width": { "type": "integer" }, "title": { "type": "string" },
        "dataset": { "type": "string" }, "value": { "type": "string" },
        "aggregate": { "type": "string", "enum": ["sum", "avg", "count", "min", "max", "first", "last"] }, "label": { "type": "string" }, "format": { "type": "string" },
        "compare": { "type": "string", "enum": ["previous-period"] }, "sparkline": { "type": "object" },
        "columns": { "type": "array", "items": { "type": "string" } }, "sort": { "type": "object" }, "totals": { "type": "array", "items": { "type": "string" } }, "pageSize": { "type": "integer" },
        "chart": { "type": "object", "description": "{ kind: line|area|bar|donut|scatter|combo, x, series: [{ column, label?, aggregate?, kind?, axis? }], splitBy?, bucket?, stacked?, horizontal?, percent?, yFormat?, y2Format?, limit? }" },
        "markdown": { "type": "string" } },
        "required": ["id", "type"] } }
    }
    """);

    private static JsonObject DefinitionObject() =>
        new() { ["type"] = "object", ["description"] = "A report definition, as reports_create takes it. " + AuthoringGuide, ["properties"] = DefinitionProperties(), ["required"] = new JsonArray("id", "title", "datasets", "blocks") };

    private static JsonObject DefinitionSchema(bool update)
    {
        var properties = DefinitionProperties();
        if (update) properties["version"] = new JsonObject { ["type"] = "integer", ["description"] = "The version of the report you read (reports_get): a stale one is refused" };
        var required = update ? new[] { "id", "version", "title", "datasets", "blocks" } : ["id", "title", "datasets", "blocks"];
        return new JsonObject { ["type"] = "object", ["properties"] = properties, ["required"] = new JsonArray(required.Select(r => (JsonNode)r).ToArray()), ["additionalProperties"] = false };
    }

    private static JsonObject ScheduleSchema(bool update)
    {
        var properties = (JsonObject)Json("""
        {
          "reportId": { "type": "string", "description": "The report id" },
          "name": { "type": "string", "description": "Up to 200 characters" },
          "cron": { "type": "string", "description": "Five fields: minute hour day month weekday, e.g. 0 8 * * 1" },
          "timeZone": { "type": "string", "description": "IANA time zone, default UTC; the cron and the date presets of params follow it" },
          "params": { "type": "object", "description": "Parameter values of each run (a dateRange preset such as last-7-days is resolved at run time)" },
          "formats": { "type": "array", "items": { "type": "string" }, "description": "csv, json, html, svg, xlsx, pdf or png (default html)" },
          "delivery": { "type": "object", "description": "{ kind: 'messaging', channel: email|sms|push|chat, to: [address or user:<id>] (1-100), attach?: boolean } or { kind: 'hook' } (the host's own delivery)" },
          "enabled": { "type": "boolean" }
        }
        """);
        if (update) properties["scheduleId"] = new JsonObject { ["type"] = "string", ["description"] = "The schedule id" };
        var required = update ? new[] { "reportId", "scheduleId" } : ["reportId", "name", "cron"];
        return new JsonObject { ["type"] = "object", ["properties"] = properties, ["required"] = new JsonArray(required.Select(r => (JsonNode)r).ToArray()), ["additionalProperties"] = false };
    }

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
                    ["origin"] = McpSchema.Property("string", "Only reports of this origin: code, ui or a definition source id"),
                    ["page"] = McpSchema.Property("integer", "Page (default 1)"), ["size"] = McpSchema.Property("integer", "Reports per page (1-100, default 25)"),
                }),
                RequiredPermissions = [ReportsPermissions.Read],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded(async (args, caller, ct) =>
                {
                    var (items, total) = await service.ListReportsAsync(McpSchema.GetString(args, "q"), McpSchema.GetString(args, "category"), McpSchema.GetString(args, "origin"), false,
                        (int?)McpSchema.GetInt64(args, "page") ?? 1, (int?)McpSchema.GetInt64(args, "size") ?? 25, caller, ct);
                    return Result(new { items, total }, items.Count == 0 ? "No reports" : string.Join('\n', items.Select(i => $"{i.Id}: {i.Title}{(string.IsNullOrEmpty(i.Category) ? "" : $" [{i.Category}]")}")));
                }),
            },
            new()
            {
                Name = "reports_origins",
                Description = "Where reports come from: the definition sources (code, plugins, configuration, files, folders, packages, URLs) with their mode, report count, last load and last error",
                InputSchema = McpSchema.Object(new JsonObject()),
                RequiredPermissions = [ReportsPermissions.Admin],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded(async (args, caller, ct) =>
                {
                    var sources = await service.DefinitionSourcesAsync(caller, ct);
                    return Result(new { sources },
                        string.Join('\n', sources.Select(x => $"{x.Id} ({x.Kind}, {x.Mode}): {x.Reports} report(s){(x.Error == null ? "" : $" - ERROR {x.Error}")}")));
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
                // Runs the report and keeps the result in its history: a change for the assistant, although it only reads for an MCP client
                ClassifyAsync = (_, _, _) => Task.FromResult(QdToolClass.Change),
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded(async (args, caller, ct) =>
                {
                    var run = await service.RunReportByIdAsync(McpSchema.GetString(args, "id") ?? "", ParamsOf(args), McpSchema.GetString(args, "timeZone") ?? "UTC", caller, ct);
                    return RunResult(run);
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
                // Runs the report and keeps the result in its history: a change for the assistant, although it only reads for an MCP client
                ClassifyAsync = (_, _, _) => Task.FromResult(QdToolClass.Change),
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded(async (args, caller, ct) =>
                {
                    var id = McpSchema.GetString(args, "id") ?? "";
                    var format = McpSchema.GetString(args, "format") ?? "";
                    var outcome = await service.ExportReportOrQueueAsync(id, format, ParamsOf(args), McpSchema.GetString(args, "timeZone") ?? "UTC",
                        ReportsHttp.Options(McpSchema.GetString(args, "dataset"), McpSchema.GetString(args, "block"), null), caller, ct);
                    if (outcome.Queued is { } queued)
                        return Result(new { status = "queued", runId = queued.RunId }, $"Queued: a worker makes the {format} file (run {queued.RunId}). Ask reports_run_status for it");
                    var file = outcome.File!;
                    var link = await service.CreateLinkAsync(id, file.Run.Id, format, null, caller, ct);
                    return Result(new { name = file.Name, size = file.Bytes.Length, url = link.Url, expiresAt = link.ExpiresAt }, $"{file.Name}: {link.Url} (until {link.ExpiresAt})");
                }),
            },
            new()
            {
                Name = "reports_run_status",
                Description = "How a run handed to a worker is going (an export in a format only the worker makes): queued, running, done (with the signed download link) or failed (with the error)",
                InputSchema = McpSchema.Object(new JsonObject { ["runId"] = McpSchema.Property("string", "The runId reports_export answered") }, "runId"),
                RequiredPermissions = [ReportsPermissions.Read],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded(async (args, caller, ct) =>
                {
                    var view = await service.RunStatusAsync(McpSchema.GetString(args, "runId") ?? "", caller, ct);
                    return Result(view, view.Status == "done" && view.File != null ? $"{view.File.Name}: {view.File.Url} (until {view.File.ExpiresAt})" : $"Run {view.RunId}: {view.Status}{(view.Error != null ? $" ({view.Error.Message})" : "")}");
                }),
            },
            new()
            {
                Name = "reports_providers",
                Description = "The data providers a report dataset can use (id and title): data-explorer (SQL/Mongo/... sources of the server), code (handlers a developer registered; they need reports:admin) and any a plugin adds",
                InputSchema = McpSchema.Object(),
                RequiredPermissions = [ReportsPermissions.Write],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded(async (_, caller, _) => Result(new { items = await service.ProvidersAsync(caller) })),
            },
            new()
            {
                Name = "reports_sources",
                Description = "The data sources the caller may use in a dataset, each with its provider, id, language (sql, json, ...), dialect and capabilities (query: takes a free query, builder: takes a visual model, schema: has a schema). Use reports_schema for the tables and columns",
                InputSchema = McpSchema.Object(new JsonObject { ["provider"] = McpSchema.Property("string", "Only the sources of this provider (see reports_providers)") }),
                RequiredPermissions = [ReportsPermissions.Write],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded(async (args, caller, ct) => Result(new { items = await service.SourcesAsync(McpSchema.GetString(args, "provider"), caller, ct) })),
            },
            new()
            {
                Name = "reports_schema",
                Description = "The tables and columns of a source, for the visual query model (dataset source.model) or a query",
                InputSchema = McpSchema.Object(new JsonObject
                {
                    ["provider"] = McpSchema.Property("string", "The provider id, e.g. data-explorer"), ["source"] = McpSchema.Property("string", "The source id (see reports_sources)"),
                }, "provider", "source"),
                RequiredPermissions = [ReportsPermissions.Write],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded(async (args, caller, ct) =>
                    Result(await service.SourceSchemaAsync(McpSchema.GetString(args, "provider") ?? "", McpSchema.GetString(args, "source") ?? "", caller, ct))),
            },
            new()
            {
                Name = "reports_create",
                Description = "Creates a report from a full definition (id, title, parameters, datasets, blocks). The definition is validated: an error names the path of the fault and a code. Needs reports:write; a dataset on a code source needs reports:admin. Read the guide topic reports and the columns of the data source (data tools) before you write the definition. " + AuthoringGuide,
                InputSchema = DefinitionSchema(false),
                RequiredPermissions = [ReportsPermissions.Write],
                PreviewAsync = Previewed(async (args, caller, ct) =>
                {
                    // The checks of the save (permission, definition, sources, free id); the datasets are not run
                    var def = await service.CheckCreateAsync(Body(args), caller, ct);
                    return [Valid(def), DiffBlock.Of("", DefinitionText(def), "json")];
                }),
                CallAsync = Guarded(async (args, caller, ct) => Result(await service.CreateReportAsync(Body(args), caller, ct))),
            },
            new()
            {
                Name = "reports_update",
                Description = "Replaces the definition of a saved report (not a code report). Send the full definition and the version you read with reports_get: a stale version is refused (code stale_version), read the report again and apply the change again. " + AuthoringGuide,
                InputSchema = DefinitionSchema(true),
                RequiredPermissions = [ReportsPermissions.Write],
                PreviewAsync = Previewed(async (args, caller, ct) =>
                {
                    var (def, current) = await service.CheckUpdateAsync(McpSchema.GetString(args, "id") ?? "", Body(args), caller, ct);
                    return [Valid(def), DiffBlock.Of(DefinitionText(current), DefinitionText(def), "json")];
                }),
                CallAsync = Guarded(async (args, caller, ct) => Result(await service.UpdateReportAsync(McpSchema.GetString(args, "id") ?? "", Body(args), caller, ct))),
            },
            new()
            {
                Name = "reports_delete",
                Description = "Deletes a saved report with its schedules, runs and favorites (not a code report)",
                InputSchema = McpSchema.Object(new JsonObject { ["id"] = McpSchema.Property("string", "The report id") }, "id"),
                RequiredPermissions = [ReportsPermissions.Write],
                Annotations = McpToolAnnotations.Destructive,
                CallAsync = Guarded(async (args, caller, ct) =>
                {
                    var id = McpSchema.GetString(args, "id") ?? "";
                    await service.DeleteReportAsync(id, caller, ct);
                    return Result(new { deleted = id }, $"Deleted {id}");
                }),
            },
            new()
            {
                Name = "reports_preview",
                Description = $"Runs a definition without saving it (check a report before reports_create): the status, stats, texts and the first {McpRows} rows of each dataset. definition: the same object as reports_create; params: parameter values; timeZone: IANA, default UTC",
                InputSchema = McpSchema.Object(new JsonObject
                {
                    ["definition"] = DefinitionObject(), ["params"] = McpSchema.Property("object", "Parameter values by key"), ["timeZone"] = McpSchema.Property("string", "IANA time zone, default UTC"),
                }, "definition"),
                RequiredPermissions = [ReportsPermissions.Write],
                // Writes nothing: only a dry run
                ClassifyAsync = (_, _, _) => Task.FromResult(QdToolClass.Read),
                CallAsync = Guarded(async (args, caller, ct) =>
                    RunResult(await service.PreviewAsync(new JsonObject { ["definition"] = args["definition"]?.DeepClone(), ["params"] = args["params"]?.DeepClone(), ["timeZone"] = args["timeZone"]?.DeepClone() }, caller, ct))),
            },
            new()
            {
                Name = "reports_compile",
                Description = "Turns a visual query model into the query of the source: { query, language, parameters }. Use it to see what a model runs, or to take the query as text",
                InputSchema = McpSchema.Object(new JsonObject
                {
                    ["provider"] = McpSchema.Property("string", "The provider id (default data-explorer)"), ["source"] = McpSchema.Property("string", "The source id (see reports_sources: capabilities.builder)"),
                    ["model"] = QueryModelSchema(),
                }, "source", "model"),
                RequiredPermissions = [ReportsPermissions.Write],
                // Only turns the model into the query text: nothing runs, nothing is written, no address is contacted
                Annotations = McpToolAnnotations.ReadOnly,
                ClassifyAsync = (_, _, _) => Task.FromResult(QdToolClass.Read),
                CallAsync = Guarded(async (args, caller, ct) => Result(await service.CompileAsync(Body(args), caller, ct))),
            },
            new()
            {
                Name = "reports_schedule_create",
                Description = "Schedules a report: it runs on a cron (five fields) in a time zone, makes the files in formats and delivers them (messaging: email, sms, push or chat to recipients, or the host's hook). Needs the jobs plugin and reports:schedule",
                InputSchema = ScheduleSchema(false),
                RequiredPermissions = [ReportsPermissions.Schedule],
                CallAsync = Guarded(async (args, caller, ct) =>
                    Result(await service.CreateScheduleAsync(McpSchema.GetString(args, "reportId") ?? "", Body(args, "reportId"), caller, ct))),
            },
            new()
            {
                Name = "reports_schedule_update",
                Description = "Changes a schedule: send only the fields to change (name, cron, timeZone, params, formats, delivery, enabled)",
                InputSchema = ScheduleSchema(true),
                RequiredPermissions = [ReportsPermissions.Schedule],
                CallAsync = Guarded(async (args, caller, ct) =>
                    Result(await service.UpdateScheduleAsync(McpSchema.GetString(args, "reportId") ?? "", McpSchema.GetString(args, "scheduleId") ?? "", Body(args, "reportId", "scheduleId"), caller, ct))),
            },
            new()
            {
                Name = "reports_schedule_delete",
                Description = "Deletes a schedule of a report",
                InputSchema = McpSchema.Object(new JsonObject
                {
                    ["reportId"] = McpSchema.Property("string", "The report id"), ["scheduleId"] = McpSchema.Property("string", "The schedule id"),
                }, "reportId", "scheduleId"),
                RequiredPermissions = [ReportsPermissions.Schedule],
                Annotations = McpToolAnnotations.Destructive,
                CallAsync = Guarded(async (args, caller, ct) =>
                {
                    var scheduleId = McpSchema.GetString(args, "scheduleId") ?? "";
                    await service.DeleteScheduleAsync(McpSchema.GetString(args, "reportId") ?? "", scheduleId, caller, ct);
                    return Result(new { deleted = scheduleId }, $"Deleted {scheduleId}");
                }),
            },
        ];
        return Task.FromResult(tools);
    }
}
