using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Controllers;
using Qodalis.Server.Security;
using Qodalis.Server.Services;
using Qodalis.Server.Tools;

namespace Qodalis.Server.Mcp;

/// <summary>
/// The <c>data_*</c> MCP tools (only when at least one data source is registered): every operation of the data explorer API as a
/// tool, exactly the 18 tools of the shared definitions (<see cref="DataExplorerMcpToolDefinitions"/>): <c>data_sources</c>,
/// <c>data_schema</c>, <c>data_query</c>, <c>data_objects</c>, <c>data_describe</c>, <c>data_browse</c>, <c>data_count</c>,
/// <c>data_explain</c>, <c>data_relations</c>, <c>data_access</c>, <c>data_cancel</c>, <c>data_export</c> and, only when the server
/// keeps saved queries, <c>data_saved_list</c>, <c>data_saved_get</c>, <c>data_saved_create</c>, <c>data_saved_update</c>,
/// <c>data_saved_delete</c> and <c>data_saved_run</c>.
/// <para>
/// A tool calls the same executor and saved query service as the HTTP routes, as the same caller, so the source's permissions, rate
/// limit, read-only rules, allowed objects, masked columns, timeouts, row limits and audit entries apply unchanged. Each tool needs
/// <c>data:query</c>; what the routes ask on top of it (<c>data:manage</c> for shared saved queries and for the grants and roles of
/// <c>data_access</c>, a source's export permissions) is asked here too. Answers are the REST answers as structured JSON (a big
/// integer stays a string). A failure is a tool error whose structured content has <c>error</c> and, when the failure has one,
/// <c>errorCode</c>. A statement that changes data never runs without the <c>confirmationToken</c> of its own preview: the first call
/// answers with what it would change and a token, and runs nothing; <c>confirmed</c> is ignored. A client that goes away cancels the call.
/// </para>
/// </summary>
public sealed class DataExplorerMcpToolProvider : IMcpToolProvider
{
    /// <summary>Rows an export tool returns as text unless the call asks for fewer or more (the source's own export limit still applies).</summary>
    public const int ExportDefaultRows = 1000;

    /// <summary>The most rows one export call may return as text.</summary>
    public const int ExportMaxRows = 10_000;

    private static readonly string[] SavedScopes = ["mine", "shared", "all"];

    private readonly IDataExplorerRegistry _registry;
    private readonly IDataExplorerWorkbench? _workbench;
    private readonly DataExplorerSavedQueryHost? _savedQueries;
    private readonly DataExplorerFacade _facade;

    /// <summary>Initializes the provider.</summary>
    /// <param name="registry">The registered data sources.</param>
    /// <param name="executor">Runs queries.</param>
    /// <param name="workbench">The structured operations; without it only the first three tools exist.</param>
    /// <param name="savedQueries">The saved query store and service; without a store the saved query tools are not listed.</param>
    public DataExplorerMcpToolProvider(IDataExplorerRegistry registry, IDataExplorerExecutorService executor, IDataExplorerWorkbench? workbench, DataExplorerSavedQueryHost? savedQueries)
        : this(registry, executor, workbench, savedQueries, null)
    {
    }

    /// <summary>Initializes the provider with the schema cache the <c>/schema</c> route and the <c>data schema</c> command share.</summary>
    /// <param name="registry">The registered data sources.</param>
    /// <param name="executor">Runs queries.</param>
    /// <param name="workbench">The structured operations; without it only the first three tools exist.</param>
    /// <param name="savedQueries">The saved query store and service; without a store the saved query tools are not listed.</param>
    /// <param name="schemas">The schema cache (the schema is read from the source every time without it).</param>
    public DataExplorerMcpToolProvider(IDataExplorerRegistry registry, IDataExplorerExecutorService executor, IDataExplorerWorkbench? workbench, DataExplorerSavedQueryHost? savedQueries, DataExplorerSchemaCache? schemas)
    {
        _registry = registry;
        _workbench = workbench;
        _savedQueries = savedQueries;
        // The same operations the `data` server command calls: the tools only translate their answers
        _facade = new DataExplorerFacade(registry, executor, workbench, savedQueries, null, schemas);
    }

    /// <summary>
    /// The constructor of the first release, kept so code compiled against it still runs: only the first three tools (<c>data_sources</c>,
    /// <c>data_schema</c> and <c>data_query</c>) exist.
    /// </summary>
    /// <param name="registry">The registered data sources.</param>
    /// <param name="executor">Runs queries.</param>
    public DataExplorerMcpToolProvider(IDataExplorerRegistry registry, IDataExplorerExecutorService executor)
        : this(registry, executor, null, null)
    {
    }

    /// <inheritdoc />
    public string? Feature => "data-explorer";

    private IDataExplorerSavedQueryStore? Store()
    {
        try
        {
            return _savedQueries?.Store;
        }
        catch (InvalidOperationException)
        {
            // A saved query setting that cannot work stops the server at start; here it only means no tools
            return null;
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<McpToolDefinition>> GetToolsAsync(McpToolContext context, CancellationToken cancellationToken)
    {
        if (_registry.GetSources().Count == 0) return Task.FromResult<IReadOnlyList<McpToolDefinition>>([]);
        var handlers = new List<(string Name, Func<JsonObject, McpToolContext, CancellationToken, Task<McpToolResult>> Handler)>
        {
            ("data_sources", SourcesAsync),
            ("data_schema", SchemaAsync),
            ("data_query", QueryAsync),
        };
        if (_workbench != null)
        {
            handlers.AddRange(
            [
                ("data_objects", ObjectsAsync),
                ("data_describe", DescribeAsync),
                ("data_browse", BrowseAsync),
                ("data_count", CountAsync),
                ("data_explain", ExplainAsync),
                ("data_relations", RelationsAsync),
                ("data_access", AccessAsync),
                ("data_cancel", CancelAsync),
                ("data_export", ExportAsync),
            ]);
            if (Store() != null)
            {
                handlers.AddRange(
                [
                    ("data_saved_list", SavedListAsync),
                    ("data_saved_get", SavedGetAsync),
                    ("data_saved_create", SavedCreateAsync),
                    ("data_saved_update", SavedUpdateAsync),
                    ("data_saved_delete", SavedDeleteAsync),
                    ("data_saved_run", SavedRunAsync),
                ]);
            }
        }
        var order = DataExplorerMcpToolDefinitions.All.Keys.ToList();
        IReadOnlyList<McpToolDefinition> tools = handlers
            .OrderBy(h => order.IndexOf(h.Name))
            .Select(h => Define(h.Name, h.Handler, ClassifierOf(h.Name)))
            .ToList();
        return Task.FromResult(tools);
    }

    // The class of a call follows the statement it would run; the annotation stays the worst case for clients that read only that
    private Func<JsonObject, McpToolContext, CancellationToken, Task<QdToolClass>>? ClassifierOf(string name) => name switch
    {
        "data_query" => (args, _, _) => Task.FromResult(ClassifyStatement(McpSchema.GetString(args, "source"), args["query"] is JsonValue q && q.TryGetValue<string>(out var text) ? text : null)),
        "data_saved_run" => ClassifySavedRunAsync,
        _ => null,
    };

    /// <summary>
    /// The class of running <paramref name="query"/> on <paramref name="source"/>, from the statement (spec 5.1), read by the data explorer's own lexer and policy
    /// with the source's dialect: <c>read</c> when the source itself only reads (it refuses a write whatever the text) or the read-only guard says the text only
    /// reads; <c>change</c> for one statement that inserts, updates, deletes or changes the schema; <c>destructive</c> for everything else: no source or text, an
    /// unknown source, several statements (a script), a text the policy cannot read, a routine call, what cannot be undone (<c>drop</c>, <c>truncate</c>,
    /// <c>alter ... drop</c>, a <c>delete</c> or <c>update</c> with no condition, a Mongo <c>deleteMany</c> / <c>updateMany</c> with an empty filter) and every other
    /// write. It never answers <c>read</c> for a statement it could not check.
    /// </summary>
    internal QdToolClass ClassifyStatement(string? source, string? query)
    {
        if (string.IsNullOrEmpty(source) || query is null || query.Trim().Length == 0) return QdToolClass.Destructive;
        if (_registry.Get(source) is not { } entry) return QdToolClass.Destructive;
        var options = entry.Options;
        if (DataExplorerPolicy.IsReadOnly(options)) return QdToolClass.Read;
        var refusal = entry.Provider.ReadOnlyQueries
            ? DataExplorerPolicy.OutsideAccessError(options.Language, query, options.Dialect)
            : DataExplorerPolicy.ReadOnlyError(options.Language, query, options.Dialect);
        var parseError = DataExplorerPolicy.QueryParseError(options.Language, query);
        if (refusal is null && parseError is null) return QdToolClass.Read;
        // A script: one of its statements may be a write whatever the others are
        if (options.Language == DataExplorerLanguage.Sql && DataExplorerPolicy.SplitSqlStatements(query, options.Dialect).Count != 1) return QdToolClass.Destructive;
        // Text the reader cannot parse is never less than the worst
        if (parseError is not null) return QdToolClass.Destructive;
        if (DataExplorerPolicy.StatementKind(options.Language, query, options.Dialect) is DataExplorerStatementKind.Insert or DataExplorerStatementKind.Update
            or DataExplorerStatementKind.Delete or DataExplorerStatementKind.Ddl)
            // What cannot be undone, or cannot be told to, is destructive
            return DataExplorerPolicy.StatementIrreversible(options.Language, query, options.Dialect) ? QdToolClass.Destructive : QdToolClass.Change;
        // Including a text the kind calls a read that the read-only guard refuses: it cannot be understood
        return QdToolClass.Destructive;
    }

    /// <summary>From the saved statement, found as the run finds it; a query that cannot be found or is not tied to a source is the worst case.</summary>
    private async Task<QdToolClass> ClassifySavedRunAsync(JsonObject args, McpToolContext context, CancellationToken ct) =>
        await _facade.SavedStatementAsync(args, CallOf(context, ct)) is { } saved ? ClassifyStatement(saved.Source, saved.Query) : QdToolClass.Destructive;

    private static McpToolDefinition Define(string name, Func<JsonObject, McpToolContext, CancellationToken, Task<McpToolResult>> handler,
        Func<JsonObject, McpToolContext, CancellationToken, Task<QdToolClass>>? classify = null)
    {
        var definition = DataExplorerMcpToolDefinitions.All[name];
        var annotations = definition["annotations"] as JsonObject;
        return new McpToolDefinition
        {
            Name = name,
            Description = definition["description"]!.GetValue<string>(),
            InputSchema = (JsonObject)definition["inputSchema"]!.DeepClone(),
            RequiredPermissions = [QdRoutePolicy.DataQuery],
            Annotations = annotations == null ? null : new McpToolAnnotations
            {
                ReadOnlyHint = annotations["readOnlyHint"]?.GetValue<bool>(),
                DestructiveHint = annotations["destructiveHint"]?.GetValue<bool>(),
            },
            ClassifyAsync = classify,
            // Refusals and unexpected errors are answers of the facade (tool errors with the message), never a protocol error
            CallAsync = handler,
        };
    }

    private static DataCall CallOf(McpToolContext context, CancellationToken ct) =>
        new(DataExplorerCallers.From(context.HttpContext, context.Principal, context.Services), ct);

    /// <summary>A failed operation as a tool error: the message as text and <c>{ error, errorCode?, ... }</c> as structured content.</summary>
    private static McpToolResult Failed(DataAnswer answer) =>
        new() { Text = answer.Error ?? "The operation failed", Structured = answer.Data, IsError = true };

    /// <summary>An operation's answer as the tool's: its JSON as text (or <paramref name="text"/> of it) and structured content, or its failure.</summary>
    private static McpToolResult Json(DataAnswer answer, Func<JsonObject, string>? text = null) =>
        !answer.Ok ? Failed(answer) : McpToolResult.Ok(text?.Invoke(answer.Data) ?? McpJson.Pretty(answer.Data), answer.Data);

    private Func<JsonObject, McpToolContext, CancellationToken, Task<McpToolResult>> Tool(Func<JsonObject, DataCall, Task<DataAnswer>> operation, Func<DataAnswer, McpToolResult>? map = null) =>
        async (args, context, ct) =>
        {
            var answer = await operation(args, CallOf(context, ct));
            return map != null ? map(answer) : Json(answer);
        };

    private Task<McpToolResult> SourcesAsync(JsonObject args, McpToolContext context, CancellationToken ct) =>
        Tool((_, call) => _facade.SourcesAsync(call), answer =>
        {
            if (!answer.Ok) return Failed(answer);
            var sources = answer.Data["sources"] as JsonArray ?? [];
            var text = string.Join('\n', sources.Select(s => $"{s?["name"]} ({s?["language"]}): {s?["description"]}"));
            return McpToolResult.Ok(text, answer.Data);
        })(args, context, ct);

    private Task<McpToolResult> SchemaAsync(JsonObject args, McpToolContext context, CancellationToken ct) =>
        Tool((a, call) => _facade.SchemaAsync(a, call), answer =>
        {
            if (!answer.Ok) return Failed(answer);
            var tables = answer.Data["tables"] as JsonArray ?? [];
            var text = string.Join('\n', tables.Select(t =>
                $"{t?["name"]} ({t?["type"]}): {string.Join(", ", (t?["columns"] as JsonArray ?? []).Select(c => $"{c?["name"]} {c?["type"]}{(c?["primaryKey"]?.GetValue<bool>() == true ? " PK" : "")}"))}"));
            return McpToolResult.Ok(text.Length == 0 ? "(no tables)" : text, answer.Data);
        })(args, context, ct);

    // ── Running queries ─────────────────────────────────────────────

    private static string ConfirmationText(DataAnswer answer)
    {
        var lines = new List<string>
        {
            "NOT EXECUTED: this request changes data. Show it to the person, and run it only if they agree, by calling this tool again with the same arguments and \"confirmationToken\": \"" + (answer.Confirmation?.Token ?? string.Empty) + "\" (single use, valid for 5 minutes).",
        };
        foreach (var item in answer.Confirmation?.Statements ?? [])
        {
            var parts = new List<string> { item.Statement.Trim() };
            if (!string.IsNullOrEmpty(item.Object)) parts.Add($"object: {item.Object}");
            if (item.EstimatedRows != null) parts.Add($"about {item.EstimatedRows} rows");
            lines.Add("- " + string.Join(" | ", parts.Where(p => p.Length > 0)));
        }
        return string.Join('\n', lines);
    }

    /// <summary>The tool result of a query: the table as text, the confirmation to ask, or its failure.</summary>
    private static McpToolResult QueryResult(DataAnswer answer)
    {
        var result = answer.Result;
        if (result == null) return Failed(answer);
        if (result.ErrorCode == DataExplorerErrorCodes.ConfirmationRequired) return McpToolResult.Ok(ConfirmationText(answer), answer.Data);
        // The structured content is the REST answer: it holds error and, when the failure has one, errorCode
        if (!result.Success) return new McpToolResult { Text = result.Error ?? "Query failed", Structured = answer.Data, IsError = true };
        return McpToolResult.Ok(RenderRows(result, answer.Data), answer.Data);
    }

    private Task<McpToolResult> QueryAsync(JsonObject args, McpToolContext context, CancellationToken ct) =>
        Tool((a, call) => _facade.ExecuteAsync(a, call), QueryResult)(args, context, ct);

    private Task<McpToolResult> CancelAsync(JsonObject args, McpToolContext context, CancellationToken ct) =>
        Tool((a, call) => _facade.CancelAsync(a, call), answer =>
            answer.Ok ? McpToolResult.Ok($"Cancelled request {answer.Data["requestId"]}.", answer.Data) : Failed(answer))(args, context, ct);

    private Task<McpToolResult> ExportAsync(JsonObject args, McpToolContext context, CancellationToken ct) =>
        Tool((a, call) => _facade.ExportTextAsync(a, call), answer =>
            answer.Ok ? McpToolResult.Ok(answer.Data["content"]!.GetValue<string>(), answer.Data) : Failed(answer))(args, context, ct);

    // ── Structured reads ────────────────────────────────────────────

    private Task<McpToolResult> ObjectsAsync(JsonObject args, McpToolContext context, CancellationToken ct) => Tool((a, call) => _facade.ObjectsAsync(a, call))(args, context, ct);

    private Task<McpToolResult> DescribeAsync(JsonObject args, McpToolContext context, CancellationToken ct) => Tool((a, call) => _facade.DescribeAsync(a, call))(args, context, ct);

    private Task<McpToolResult> BrowseAsync(JsonObject args, McpToolContext context, CancellationToken ct) => Tool((a, call) => _facade.BrowseAsync(a, call))(args, context, ct);

    private Task<McpToolResult> CountAsync(JsonObject args, McpToolContext context, CancellationToken ct) => Tool((a, call) => _facade.CountAsync(a, call))(args, context, ct);

    private Task<McpToolResult> ExplainAsync(JsonObject args, McpToolContext context, CancellationToken ct) => Tool((a, call) => _facade.ExplainAsync(a, call))(args, context, ct);

    private Task<McpToolResult> RelationsAsync(JsonObject args, McpToolContext context, CancellationToken ct) => Tool((a, call) => _facade.RelationsAsync(a, call))(args, context, ct);

    private Task<McpToolResult> AccessAsync(JsonObject args, McpToolContext context, CancellationToken ct) => Tool((a, call) => _facade.AccessAsync(a, call))(args, context, ct);

    // ── Saved queries ───────────────────────────────────────────────

    private Task<McpToolResult> SavedListAsync(JsonObject args, McpToolContext context, CancellationToken ct) =>
        Tool((a, call) => _facade.SavedListAsync(a, call), answer =>
        {
            if (!answer.Ok) return Failed(answer);
            var items = answer.Data["items"] as JsonArray ?? [];
            var text = items.Count == 0
                ? "(no saved queries)"
                : string.Join('\n', items.Select(q => $"{q?["id"]}: {q?["name"]} ({q?["source"] ?? q?["language"]}{(q?["shared"]?.GetValue<bool>() == true ? ", shared" : string.Empty)})"));
            return McpToolResult.Ok(text, answer.Data);
        })(args, context, ct);

    private Task<McpToolResult> SavedGetAsync(JsonObject args, McpToolContext context, CancellationToken ct) => Tool((a, call) => _facade.SavedGetAsync(a, call))(args, context, ct);

    private Task<McpToolResult> SavedCreateAsync(JsonObject args, McpToolContext context, CancellationToken ct) => Tool((a, call) => _facade.SavedCreateAsync(a, call))(args, context, ct);

    private Task<McpToolResult> SavedUpdateAsync(JsonObject args, McpToolContext context, CancellationToken ct) => Tool((a, call) => _facade.SavedUpdateAsync(a, call))(args, context, ct);

    private Task<McpToolResult> SavedDeleteAsync(JsonObject args, McpToolContext context, CancellationToken ct) =>
        Tool((a, call) => _facade.SavedDeleteAsync(a, call), answer =>
            answer.Ok ? McpToolResult.Ok($"Deleted saved query {answer.Data["id"]}.", answer.Data) : Failed(answer))(args, context, ct);

    private Task<McpToolResult> SavedRunAsync(JsonObject args, McpToolContext context, CancellationToken ct) =>
        Tool((a, call) => _facade.SavedRunAsync(a, call), QueryResult)(args, context, ct);

    // ── Rendering ───────────────────────────────────────────────────

    /// <summary>Columns + rows separated by <c> | </c> (rows as arrays or objects), then the row count.</summary>
    private static string RenderRows(DataExplorerResult result, JsonObject structured)
    {
        var lines = new List<string>();
        var columns = result.Columns ?? [];
        if (columns.Count > 0) lines.Add(string.Join(" | ", columns));
        foreach (var row in structured["rows"] as JsonArray ?? [])
        {
            lines.Add(row switch
            {
                JsonArray cells => string.Join(" | ", cells.Select(Cell)),
                JsonObject obj when columns.Count > 0 => string.Join(" | ", columns.Select(c => Cell(obj[c]))),
                JsonObject obj => obj.ToJsonString(),
                _ => Cell(row),
            });
        }
        lines.Add($"({result.RowCount} row{(result.RowCount == 1 ? "" : "s")}{(result.Truncated ? ", truncated" : "")})");
        return string.Join('\n', lines);
    }

    private static string Cell(JsonNode? node) => node switch
    {
        null => "null",
        JsonValue v when v.GetValueKind() == JsonValueKind.String => v.GetValue<string>(),
        _ => node.ToJsonString(),
    };
}
