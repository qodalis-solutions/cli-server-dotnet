using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Controllers;
using Qodalis.Server.Mcp;
using static Qodalis.Server.Controllers.DataExplorerRequestReader;

namespace Qodalis.Server.Services;

/// <summary>What an operation of the <see cref="DataExplorerFacade"/> answers.</summary>
public sealed class DataAnswer
{
    /// <summary>The operation succeeded (a request that needs confirmation is not a success).</summary>
    public bool Ok { get; init; }

    /// <summary>The HTTP status the REST route answers with (200, 201, 204, 400, 403, 404, 409, 413, 429, 500).</summary>
    public int Status { get; init; } = 200;

    /// <summary>
    /// The structured answer (what the MCP tools return as structured content): the REST answer without its <c>success</c> flag,
    /// or <c>{ error, errorCode?, ... }</c>.
    /// </summary>
    public JsonObject Data { get; init; } = [];

    /// <summary>
    /// The JSON the REST route sends for the same request (serialized with the server's MVC JSON options); for <c>cancel</c>,
    /// <c>export</c> and <c>saved delete</c>, whose routes send no JSON of this shape, the shape of <see cref="Data"/>.
    /// </summary>
    public JsonNode? Body { get; init; }

    /// <summary>The failure's message (scrubbed of credentials), when <see cref="Ok"/> is false.</summary>
    public string? Error { get; init; }

    /// <summary>The failure's code, when it has one.</summary>
    public string? ErrorCode { get; init; }

    /// <summary>The executor's result of a query (also when it failed or needs confirmation).</summary>
    public DataExplorerResult? Result { get; init; }

    /// <summary>Set when the request changes data and was not run: the statements and the token that confirms exactly this request.</summary>
    public DataExplorerConfirmation? Confirmation { get; init; }
}

/// <summary>Who calls and how the call stops.</summary>
/// <param name="Caller">The calling user as the data explorer knows them (<c>null</c>: trusted code, never set by the command or the MCP tools).</param>
/// <param name="Cancellation">Cancelled when the client goes away.</param>
public readonly record struct DataCall(DataExplorerCaller? Caller, CancellationToken Cancellation = default);

/// <summary>
/// The data explorer's operations as one set of functions over raw arguments: what the <c>data_*</c> MCP tools and the <c>data</c> server
/// command call (the REST routes share its input rules, <see cref="DataExplorerRequestReader"/>, and refusal statuses). Each function
/// takes the arguments as a JSON object (the tool's input; the command builds the same object from its flags), checks them with the
/// one set of rules, runs the executor as the given caller (its permissions, rate limit, allowed objects, masking, read-only rule, row
/// cap and audit apply) and answers a <see cref="DataAnswer"/>.
/// <para>
/// It never throws for a refusal or a failure (<see cref="DataAnswer.Ok"/> is false and <see cref="DataAnswer.Data"/> holds
/// <c>{ error, errorCode?, ... }</c>); only a cancelled call throws <see cref="OperationCanceledException"/>. A statement that
/// changes data runs only with the <c>confirmationToken</c> of the answer that listed it (<c>confirmation_required</c>,
/// <see cref="DataAnswer.Confirmation"/> set): there is no other way.
/// </para>
/// </summary>
public sealed class DataExplorerFacade
{
    /// <summary>The name the facade is shared under as a plugin service.</summary>
    public const string ServiceName = "data-explorer.facade";

    /// <summary>Rows an export returns as text unless the call asks for fewer or more (the source's own export limit still applies).</summary>
    public const int ExportDefaultRows = 1000;

    /// <summary>The most rows one export call may return as text.</summary>
    public const int ExportMaxRows = 10_000;

    private static readonly string[] SavedScopes = ["mine", "shared", "all"];

    private readonly IDataExplorerRegistry _registry;
    private readonly IDataExplorerExecutorService _executor;
    private readonly IDataExplorerWorkbench? _workbench;
    private readonly DataExplorerSavedQueryHost? _savedQueries;
    private readonly IServiceProvider? _services;
    private readonly DataExplorerSchemaCache _schemas;

    /// <summary>Initializes the facade.</summary>
    /// <param name="registry">The registered data sources.</param>
    /// <param name="executor">Runs queries.</param>
    /// <param name="workbench">The structured operations; without it only sources, schema and query exist.</param>
    /// <param name="savedQueries">The saved query store and service; without a store the saved query operations answer <c>not_supported</c>.</param>
    /// <param name="services">Where the server's JSON options and the caller of the current request are read.</param>
    /// <param name="schemas">The schema cache the <c>/schema</c> route shares (the schema is read from the source every time without it); the one of <paramref name="services"/> when <c>null</c>.</param>
    public DataExplorerFacade(IDataExplorerRegistry registry, IDataExplorerExecutorService executor, IDataExplorerWorkbench? workbench = null,
        DataExplorerSavedQueryHost? savedQueries = null, IServiceProvider? services = null, DataExplorerSchemaCache? schemas = null)
    {
        _schemas = schemas ?? services?.GetService<DataExplorerSchemaCache>() ?? DataExplorerSchemaCache.None;
        _registry = registry;
        _executor = executor;
        _workbench = workbench;
        _savedQueries = savedQueries;
        _services = services;
    }

    /// <summary>
    /// The caller of the command in flight, as the server knows it (the request's signed-in user): on a protected server a request
    /// without one holds no permission; on an open server there is nothing to check.
    /// </summary>
    public DataExplorerCaller CurrentCaller() =>
        DataExplorerCallers.From(_services?.GetService<IHttpContextAccessor>()?.HttpContext, null, _services);

    /// <summary>A refused argument: the readers throw <see cref="DataExplorerBadRequest"/>, the facade's own rules this.</summary>
    private sealed class Invalid(string message, string code = "invalid_argument") : Exception(message)
    {
        public string Code { get; } = code;
    }

    // ── Answers ─────────────────────────────────────────────────────

    /// <summary>The status a refusal of the caller or of the request's target has; every other refusal has none of its own.</summary>
    private static int? StatusOf(string? errorCode) => errorCode switch
    {
        DataExplorerErrorCodes.Forbidden => StatusCodes.Status403Forbidden,
        DataExplorerErrorCodes.UnknownSource => StatusCodes.Status404NotFound,
        DataExplorerErrorCodes.UnknownObject => StatusCodes.Status404NotFound,
        DataExplorerErrorCodes.DuplicateRequest => StatusCodes.Status409Conflict,
        DataExplorerErrorCodes.RateLimited => StatusCodes.Status429TooManyRequests,
        DataExplorerErrorCodes.QueryTooLong => StatusCodes.Status413PayloadTooLarge,
        _ => null,
    };

    private static JsonObject ErrorBody(string error, string? errorCode)
    {
        var body = new JsonObject { ["error"] = error };
        if (errorCode != null) body["errorCode"] = errorCode;
        return body;
    }

    private JsonSerializerOptions RestOptions() =>
        _services?.GetService<IOptions<Microsoft.AspNetCore.Mvc.JsonOptions>>()?.Value.JsonSerializerOptions ?? new JsonSerializerOptions(JsonSerializerDefaults.Web);

    /// <summary>A value as the REST routes serialize it.</summary>
    private JsonNode? Rest(object? value) => value == null ? null : JsonSerializer.SerializeToNode(value, value.GetType(), RestOptions());

    private static JsonObject Structured(object? value) => McpJson.ToObject(value) ?? [];

    /// <summary>The <c>errorCode</c> a failure carries when its route names none: what its HTTP status stands for. The REST routes answer the same codes.</summary>
    public static string ErrorCodeOfStatus(int status) => status switch
    {
        400 => "invalid_argument",
        401 => "unauthorized",
        403 => DataExplorerErrorCodes.Forbidden,
        404 => "not_found",
        409 => "conflict",
        413 => DataExplorerErrorCodes.QueryTooLong,
        429 => DataExplorerErrorCodes.RateLimited,
        >= 500 => "internal_error",
        _ => "failed",
    };

    private static DataAnswer Fail(int status, string raw, string? given = null, JsonObject? extra = null, JsonNode? body = null)
    {
        // The one place every failure is made: never a credential of a connection string, and always a code (the route's own, else the one its status stands for)
        var error = DataExplorerSecrets.Scrub(raw);
        var code = string.IsNullOrEmpty(given) ? ErrorCodeOfStatus(status) : given;
        var data = ErrorBody(error, code);
        if (extra != null) foreach (var (key, value) in extra) data[key] = value?.DeepClone();
        return new DataAnswer { Ok = false, Status = status, Error = error, ErrorCode = code, Data = data, Body = body ?? ErrorBody(error, code) };
    }

    private static DataAnswer Success(JsonObject data, int status = 200, JsonNode? body = null) =>
        new() { Ok = true, Status = status, Data = data, Body = body ?? data.DeepClone() };

    /// <summary>The refusal of an operation: a GET route answers it with the code's status or 400, a POST route with the status or <c>success: false</c>.</summary>
    private static DataAnswer Refusal<T>(DataExplorerOperationResult<T> failure, bool get) where T : class
    {
        var raw = failure.Error ?? string.Empty;
        var status = StatusOf(failure.ErrorCode);
        JsonNode body;
        if (get || status != null) body = ErrorBody(raw, failure.ErrorCode);
        else
        {
            var post = new JsonObject { ["success"] = false, ["source"] = failure.Source, ["error"] = failure.Error };
            if (failure.ErrorCode != null) post["errorCode"] = failure.ErrorCode;
            body = post;
        }
        // A failure without a code is the database's own error (query_failed); the REST body of it carries the message only
        return Fail(status ?? (get ? StatusCodes.Status400BadRequest : StatusCodes.Status200OK), string.IsNullOrEmpty(raw) ? "The operation failed" : raw, failure.ErrorCode ?? "query_failed", null, body);
    }

    private DataAnswer Operation<T>(DataExplorerOperationResult<T> result, bool get) where T : class
    {
        if (!result.Success) return Refusal(result, get);
        var data = Structured(result.Value);
        // The answer of an operation has no success flag of its own in the structured content: the tool call's isError says it
        data.Remove("success");
        return new DataAnswer { Ok = true, Status = 200, Data = data, Body = Rest(result.Value) };
    }

    /// <summary>Runs an operation: a refused argument and an unexpected error are answers (never thrown); a cancelled call is thrown.</summary>
    private static async Task<DataAnswer> GuardAsync(Func<Task<DataAnswer>> work)
    {
        try
        {
            return await work();
        }
        catch (Invalid invalid)
        {
            return Fail(StatusCodes.Status400BadRequest, invalid.Message, invalid.Code, null, new JsonObject { ["error"] = DataExplorerSecrets.Scrub(invalid.Message), ["errorCode"] = invalid.Code });
        }
        catch (DataExplorerBadRequest bad)
        {
            return Fail(StatusCodes.Status400BadRequest, bad.Message, "invalid_argument", null, new JsonObject { ["error"] = DataExplorerSecrets.Scrub(bad.Message), ["errorCode"] = "invalid_argument" });
        }
        catch (DataExplorerSavedQueryException saved)
        {
            var extra = new JsonObject { ["status"] = saved.Status };
            var body = new JsonObject { ["error"] = DataExplorerSecrets.Scrub(saved.Message) };
            if (saved.ErrorCode != null) body["errorCode"] = saved.ErrorCode;
            if (saved.Current != null)
            {
                extra["current"] = McpJson.ToObject(saved.Current);
                body["current"] = McpJson.ToObject(saved.Current);
            }
            return Fail(saved.Status, saved.Message, saved.ErrorCode, extra, body);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Fail(StatusCodes.Status500InternalServerError, string.IsNullOrEmpty(ex.Message) ? ex.GetType().Name : ex.Message, (ex as DataExplorerException)?.Code ?? "internal_error");
        }
    }

    private static DataAnswer NoWorkbench() => Fail(StatusCodes.Status404NotFound, "This operation is not available on this server.", DataExplorerErrorCodes.NotSupported);

    // ── Reading the arguments (the REST routes' rules) ──────────────

    private static string Source(JsonObject args) => RequireString(args["source"], "source");

    private static string? RequestIdOf(JsonObject args) => OptionalRequestId(args["requestId"]);

    private static int? Whole(JsonObject args, string name, int min, int max) => OptionalInteger(args[name], name, min, max);

    private static Dictionary<string, string>? TypesOf(JsonObject args) => OptionalParameterTypes(args["parameterTypes"]);

    private static Dictionary<string, object>? ParametersOf(JsonObject args) => OptionalParameters(args["parameters"]);

    private static object? StatementOf(JsonObject args)
    {
        var node = args["statement"];
        if (node == null) return null;
        return TryStatement(node) ?? throw new Invalid("\"statement\" must be \"all\" or the number of a statement, from 0.");
    }

    // ── Sources and schema ──────────────────────────────────────────

    /// <summary><c>GET /sources</c>: the sources the caller may use (<c>data</c> is <c>{ sources }</c>, <c>body</c> the array the route sends).</summary>
    public Task<DataAnswer> SourcesAsync(DataCall call) => GuardAsync(() =>
    {
        var extras = _savedQueries?.ExtrasFor(call.Caller) ?? DataExplorerCapabilityExtras.None;
        var sources = _registry.GetSources(call.Caller, extras);
        return Task.FromResult(new DataAnswer
        {
            Ok = true,
            Status = 200,
            Data = new JsonObject { ["sources"] = JsonSerializer.SerializeToNode(sources, McpJson.Options) },
            Body = Rest(sources),
        });
    });

    /// <summary><c>GET /schema</c> without paging: the allowed tables and their columns.</summary>
    public Task<DataAnswer> SchemaAsync(JsonObject args, DataCall call) => GuardAsync(async () =>
    {
        var name = Source(args);
        var entry = _registry.Get(name);
        if (entry == null) return Fail(StatusCodes.Status404NotFound, $"Unknown data source: '{name}'", DataExplorerErrorCodes.UnknownSource, null, new JsonObject { ["error"] = $"Unknown data source: '{name}'", ["errorCode"] = DataExplorerErrorCodes.UnknownSource });
        var (provider, options) = entry.Value;
        var missing = DataExplorerPolicy.MissingPermissions(options.RequiredPermissions, call.Caller);
        if (missing.Count > 0)
        {
            var text = $"forbidden: missing permission {string.Join(", ", missing)}";
            return Fail(StatusCodes.Status403Forbidden, text, DataExplorerErrorCodes.Forbidden, null, new JsonObject { ["error"] = text, ["errorCode"] = DataExplorerErrorCodes.Forbidden });
        }
        // The cached read the /schema route makes too: command and tool do not read the source every time
        var schema = await _schemas.SchemaOfAsync(provider, options, false, call.Cancellation);
        if (schema == null)
        {
            const string text = "Schema introspection is not supported by this data source.";
            return Fail(StatusCodes.Status404NotFound, text, DataExplorerErrorCodes.NotSupported, null, new JsonObject { ["error"] = text, ["errorCode"] = DataExplorerErrorCodes.NotSupported });
        }
        return new DataAnswer { Ok = true, Status = 200, Data = Structured(schema), Body = Rest(schema) };
    });

    // ── Objects ─────────────────────────────────────────────────────

    /// <summary><c>GET /objects</c>.</summary>
    public Task<DataAnswer> ObjectsAsync(JsonObject args, DataCall call) => GuardAsync(async () =>
    {
        var source = Source(args);
        var request = new DataExplorerObjectsRequest
        {
            Namespace = OptionalString(args["namespace"], "namespace"),
            Q = OptionalString(args["q"], "q"),
            Page = Whole(args, "page", 1, 1_000_000),
            Size = Whole(args, "size", 1, MaxObjectsPageSize),
            Cursor = OptionalString(args["cursor"], "cursor", MaxCursorLength),
        };
        if (_workbench == null) return NoWorkbench();
        return Operation(await _workbench.ListObjectsAsync(source, request, call.Caller, null, call.Cancellation), true);
    });

    /// <summary><c>GET /objects/describe</c>.</summary>
    public Task<DataAnswer> DescribeAsync(JsonObject args, DataCall call) => GuardAsync(async () =>
    {
        var source = Source(args);
        var obj = RequireString(args["object"], "object");
        if (_workbench == null) return NoWorkbench();
        return Operation(await _workbench.DescribeObjectAsync(source, obj, call.Caller, null, call.Cancellation), true);
    });

    /// <summary><c>POST /objects/browse</c>.</summary>
    public Task<DataAnswer> BrowseAsync(JsonObject args, DataCall call) => GuardAsync(async () =>
    {
        var source = Source(args);
        var obj = RequireString(args["object"], "object");
        DataExplorerBrowseSort? sort = null;
        if (args["sort"] is { } sortNode)
        {
            if (sortNode is not JsonObject sortObject) throw new DataExplorerBadRequest("\"sort\" must be an object with a \"field\".");
            bool? descending = null;
            if (sortObject["descending"] is { } d)
            {
                if (d is not JsonValue dv || !dv.TryGetValue<bool>(out var flag)) throw new DataExplorerBadRequest("\"sort.descending\" must be a boolean.");
                descending = flag;
            }
            sort = new DataExplorerBrowseSort { Field = RequireString(sortObject["field"], "sort.field"), Descending = descending };
        }
        var request = new DataExplorerBrowseCall
        {
            Object = obj,
            Page = Whole(args, "page", 1, 1_000_000),
            Size = Whole(args, "size", 1, MaxBrowsePageSize),
            Cursor = OptionalString(args["cursor"], "cursor", MaxCursorLength),
            Sort = sort,
            RequestId = RequestIdOf(args),
        };
        if (_workbench == null) return NoWorkbench();
        return Operation(await _workbench.BrowseObjectAsync(source, request, call.Caller, null, call.Cancellation), false);
    });

    /// <summary><c>POST /objects/count</c>.</summary>
    public Task<DataAnswer> CountAsync(JsonObject args, DataCall call) => GuardAsync(async () =>
    {
        var source = Source(args);
        var obj = RequireString(args["object"], "object");
        if (_workbench == null) return NoWorkbench();
        return Operation(await _workbench.CountObjectAsync(source, obj, call.Caller, null, call.Cancellation), false);
    });

    /// <summary><c>GET /relations</c>.</summary>
    public Task<DataAnswer> RelationsAsync(JsonObject args, DataCall call) => GuardAsync(async () =>
    {
        var source = Source(args);
        var request = new DataExplorerRelationsCall
        {
            Namespace = OptionalString(args["namespace"], "namespace"),
            Q = OptionalString(args["q"], "q"),
            Limit = Whole(args, "limit", 1, DataExplorerRelationLimits.MaxLimit),
        };
        if (_workbench == null) return NoWorkbench();
        return Operation(await _workbench.ListRelationsAsync(source, request, call.Caller, null, call.Cancellation), true);
    });

    /// <summary><c>GET /access</c> (<c>grants</c> and <c>roles</c> only for a caller with <c>data:manage</c>: the operation decides).</summary>
    public Task<DataAnswer> AccessAsync(JsonObject args, DataCall call) => GuardAsync(async () =>
    {
        var source = Source(args);
        var refresh = args["refresh"];
        var refreshText = refresh switch
        {
            null => null,
            JsonValue v when v.TryGetValue<bool>(out var flag) => flag ? "true" : "false",
            JsonValue v when v.TryGetValue<string>(out var text) => text,
            _ => "?",
        };
        if (!string.IsNullOrEmpty(refreshText) && refreshText != "true" && refreshText != "false") throw new DataExplorerBadRequest("\"refresh\" must be true or false.");
        var request = new DataExplorerAccessCall
        {
            Q = OptionalString(args["q"], "q"),
            Page = Whole(args, "page", 1, 1_000_000),
            Size = Whole(args, "size", 1, MaxObjectsPageSize),
            Refresh = refreshText == "true",
        };
        if (_workbench == null) return NoWorkbench();
        return Operation(await _workbench.DescribeAccessAsync(source, request, call.Caller, null, call.Cancellation), true);
    });

    // ── Queries ─────────────────────────────────────────────────────

    /// <summary>
    /// <c>POST /execute</c>: runs a query or a script. A statement that changes data is asked about first (<see cref="DataAnswer.Ok"/>
    /// false, <c>confirmation_required</c>, <see cref="DataAnswer.Confirmation"/>) and runs only with the <c>confirmationToken</c> of
    /// that answer (the deprecated <c>confirmed</c> flag is ignored). <c>maxRows</c> (1 to 1,000,000; not an MCP tool argument) lowers
    /// the source's row cap for this run.
    /// </summary>
    public Task<DataAnswer> ExecuteAsync(JsonObject args, DataCall call) => GuardAsync(async () =>
    {
        var source = Source(args);
        var query = RequireString(args["query"], "query", int.MaxValue);
        // "confirmed" is deprecated and ignored; it must still be a boolean when given
        if (args["confirmed"] is { } node && !(node is JsonValue v && v.TryGetValue<bool>(out _))) throw new Invalid("\"confirmed\" must be true or false.");
        string? token = null;
        if (args["confirmationToken"] is { } tokenNode && !(tokenNode is JsonValue tv && tv.TryGetValue<string>(out token))) throw new Invalid("\"confirmationToken\" must be a string.");
        var request = new DataExplorerExecuteRequest
        {
            Source = source,
            Query = query,
            Parameters = ParametersOf(args),
            ParameterTypes = TypesOf(args),
            RequestId = RequestIdOf(args),
            Statement = StatementOf(args),
            // A tool never runs a write without the token of its own preview (confirmed is ignored)
            ConfirmationToken = string.IsNullOrEmpty(token) ? null : token,
        };
        var maxRows = Whole(args, "maxRows", 1, 1_000_000);
        var result = await _executor.ExecuteAsync(request, call.Caller, new DataExplorerRunOptions { MaxRows = maxRows }, call.Cancellation);

        var data = Structured(result);
        var status = result.ErrorCode switch
        {
            DataExplorerErrorCodes.Forbidden => StatusCodes.Status403Forbidden,
            DataExplorerErrorCodes.RateLimited => StatusCodes.Status429TooManyRequests,
            DataExplorerErrorCodes.DuplicateRequest => StatusCodes.Status409Conflict,
            _ => StatusCodes.Status200OK,
        };
        JsonNode? body = result.ErrorCode switch
        {
            DataExplorerErrorCodes.Forbidden or DataExplorerErrorCodes.RateLimited => ErrorBody(result.Error ?? string.Empty, result.ErrorCode),
            DataExplorerErrorCodes.DuplicateRequest => ErrorBody(result.Error ?? string.Empty, result.ErrorCode),
            _ => Rest(result),
        };
        return new DataAnswer
        {
            Ok = result.Success,
            Status = status,
            Data = data,
            Body = body,
            Result = result,
            Error = result.Success ? null : DataExplorerSecrets.Scrub(result.Error ?? "Query failed"),
            ErrorCode = result.Success ? null : result.ErrorCode ?? "query_failed",
            Confirmation = result.ErrorCode == DataExplorerErrorCodes.ConfirmationRequired ? result.Confirmation : null,
        };
    });

    /// <summary><c>POST /explain</c>: the plan of one query, without running it.</summary>
    public Task<DataAnswer> ExplainAsync(JsonObject args, DataCall call) => GuardAsync(async () =>
    {
        var request = new DataExplorerExplainRequest
        {
            Source = Source(args),
            Query = RequireString(args["query"], "query", int.MaxValue),
            Parameters = ParametersOf(args),
            ParameterTypes = TypesOf(args),
            RequestId = RequestIdOf(args),
        };
        if (_workbench == null) return NoWorkbench();
        return Operation(await _workbench.ExplainAsync(request, call.Caller, null, call.Cancellation), false);
    });

    /// <summary><c>POST /cancel</c>: stops a running request of the caller by its <c>requestId</c>.</summary>
    public Task<DataAnswer> CancelAsync(JsonObject args, DataCall call) => GuardAsync(() =>
    {
        var requestId = RequireString(args["requestId"], "requestId", MaxRequestIdLength);
        if (_workbench == null) return Task.FromResult(NoWorkbench());
        if (!_workbench.Running.Cancel(requestId, call.Caller)) return Task.FromResult(Fail(StatusCodes.Status404NotFound, "No running request has that id.", "not_found"));
        return Task.FromResult(Success(new JsonObject { ["cancelled"] = true, ["requestId"] = requestId }, StatusCodes.Status204NoContent));
    });

    /// <summary>
    /// An export as text: the rows of one query that only reads, or of a whole object, as CSV, JSON or NDJSON, at most <c>maxRows</c>
    /// (1 to 10,000, default 1,000; the source's own export limit and export permission still apply), then the run is stopped and the
    /// answer says it was cut. Large exports belong to <c>POST /export</c>, which streams.
    /// </summary>
    public Task<DataAnswer> ExportTextAsync(JsonObject args, DataCall call) => GuardAsync(async () =>
    {
        var formatName = args["format"] switch
        {
            null => "csv",
            JsonValue v when v.TryGetValue<string>(out var text) => text,
            _ => "",
        };
        if (!DataExplorerExportFormats.TryParse(formatName, out var format)) throw new Invalid($"\"format\" must be one of {string.Join(", ", DataExplorerExportFormats.Names)}.");
        var query = args["query"] == null ? null : RequireString(args["query"], "query", int.MaxValue);
        var obj = args["object"] == null ? null : RequireString(args["object"], "object");
        if ((query == null) == (obj == null)) throw new Invalid("Give either \"query\" or \"object\" to export.");
        var cap = Whole(args, "maxRows", 1, ExportMaxRows) ?? ExportDefaultRows;
        var source = Source(args);
        var request = new DataExplorerExportRequest { Source = source, Query = query, Object = obj, Parameters = ParametersOf(args), ParameterTypes = TypesOf(args), RequestId = RequestIdOf(args) };
        if (_workbench == null) return NoWorkbench();

        using var buffer = new MemoryStream();
        var writer = new DataExplorerExportWriter(format, buffer);
        // The export stops at the cap: cancelling the run is how the provider is told to stop reading
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(call.Cancellation);
        var rows = 0;
        var truncated = false;
        var result = await _workbench.ExportRowsAsync(request, call.Caller, null, async (columns, chunk) =>
        {
            if (chunk.Count == 0) return;
            var room = cap - rows;
            if (room <= 0)
            {
                truncated = true;
                await stop.CancelAsync();
                return;
            }
            if (chunk.Count > room) truncated = true;
            await writer.OnRowsAsync(columns, chunk.Take(room).ToList(), call.Cancellation);
            rows += Math.Min(chunk.Count, room);
            if (truncated) await stop.CancelAsync();
        }, stop.Token);
        // The run stopped by the cap is not a failure
        if (!result.Success && !truncated)
        {
            // The caller going away is not an export failure either
            call.Cancellation.ThrowIfCancellationRequested();
            return Refusal(result, false);
        }
        await writer.EndAsync(call.Cancellation);
        var content = System.Text.Encoding.UTF8.GetString(buffer.ToArray()).TrimStart('﻿');
        truncated |= result.Value?.Truncated == true;
        return Success(new JsonObject
        {
            ["source"] = source,
            ["format"] = formatName,
            ["rows"] = rows,
            ["truncated"] = truncated,
            ["maxRows"] = cap,
            ["content"] = content,
        });
    });

    // ── Saved queries ───────────────────────────────────────────────

    private DataExplorerSavedQueryService SavedService()
    {
        try
        {
            return _savedQueries?.Service ?? throw new Invalid("Saved queries are not available on this server.", DataExplorerErrorCodes.NotSupported);
        }
        catch (InvalidOperationException)
        {
            // A saved query setting that cannot work stops the server at start; here it only means no saved queries
            throw new Invalid("Saved queries are not available on this server.", DataExplorerErrorCodes.NotSupported);
        }
    }

    /// <summary>Whether the server keeps saved queries.</summary>
    public bool HasSavedQueries
    {
        get
        {
            try
            {
                return _savedQueries?.Store != null;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }
    }

    private DataAnswer SavedAnswer(DataExplorerSavedQuery query, int status = 200) =>
        new() { Ok = true, Status = status, Data = Structured(query), Body = Rest(query) };

    /// <summary><c>GET /saved-queries</c>.</summary>
    public Task<DataAnswer> SavedListAsync(JsonObject args, DataCall call) => GuardAsync(async () =>
    {
        var service = SavedService();
        var scopeText = args["scope"] switch
        {
            null => "all",
            JsonValue v when v.TryGetValue<string>(out var text) => text,
            _ => "",
        };
        if (!SavedScopes.Contains(scopeText)) throw new Invalid($"\"scope\" must be one of {string.Join(", ", SavedScopes)}.");
        var scope = scopeText switch
        {
            "mine" => DataExplorerSavedQueryScope.Mine,
            "shared" => DataExplorerSavedQueryScope.Shared,
            _ => DataExplorerSavedQueryScope.All,
        };
        var request = new DataExplorerSavedQueryListRequest(
            OptionalString(args["source"], "source", 200),
            OptionalString(args["q"], "q", 200),
            scope,
            Whole(args, "page", 1, 1_000_000) ?? 1,
            Whole(args, "size", 1, 100) ?? 20);
        var page = await service.ListAsync(call.Caller, request, call.Cancellation);
        var data = new JsonObject
        {
            ["items"] = JsonSerializer.SerializeToNode(page.Items, McpJson.Options),
            ["total"] = page.Total,
        };
        return new DataAnswer { Ok = true, Status = 200, Data = data, Body = Rest(new { items = page.Items, total = page.Total }) };
    });

    /// <summary><c>GET /saved-queries/{id}</c>.</summary>
    public Task<DataAnswer> SavedGetAsync(JsonObject args, DataCall call) => GuardAsync(async () =>
        SavedAnswer(await SavedService().GetAsync(call.Caller, RequireString(args["id"], "id", 200), call.Cancellation)));

    /// <summary>The fields of a create or an update: the id is the path, not the body (an explicit null source stays).</summary>
    private static JsonObject BodyOf(JsonObject args)
    {
        var body = new JsonObject();
        foreach (var (key, value) in args)
        {
            if (key == "id") continue;
            if (value != null || key == "source") body[key] = value?.DeepClone();
        }
        return body;
    }

    /// <summary><c>POST /saved-queries</c>.</summary>
    public Task<DataAnswer> SavedCreateAsync(JsonObject args, DataCall call) => GuardAsync(async () =>
        SavedAnswer(await SavedService().CreateAsync(call.Caller, BodyOf(args), call.Cancellation), StatusCodes.Status201Created));

    /// <summary><c>PUT /saved-queries/{id}</c> (<c>version</c> is the one the caller read).</summary>
    public Task<DataAnswer> SavedUpdateAsync(JsonObject args, DataCall call) => GuardAsync(async () =>
        SavedAnswer(await SavedService().UpdateAsync(call.Caller, RequireString(args["id"], "id", 200), BodyOf(args), call.Cancellation)));

    /// <summary><c>DELETE /saved-queries/{id}</c>.</summary>
    public Task<DataAnswer> SavedDeleteAsync(JsonObject args, DataCall call) => GuardAsync(async () =>
    {
        var id = RequireString(args["id"], "id", 200);
        await SavedService().RemoveAsync(call.Caller, id, call.Cancellation);
        return Success(new JsonObject { ["deleted"] = true, ["id"] = id }, StatusCodes.Status204NoContent);
    });

    /// <summary>
    /// The saved query a <c>saved_run</c> with these arguments runs, found the way the run finds it (by <c>id</c>, or by <c>name</c> among those the caller sees),
    /// and the source it runs on (its own, else the one given). Throws what refuses the run.
    /// </summary>
    private async Task<(DataExplorerSavedQuery Saved, string SourceName)> SavedToRunAsync(JsonObject args, DataCall call)
    {
        var id = args["id"] == null ? null : RequireString(args["id"], "id", 200);
        var name = args["name"] == null ? null : RequireString(args["name"], "name", 200);
        if ((id == null) == (name == null)) throw new Invalid("Give either \"id\" or \"name\" of the saved query.");
        var service = SavedService();
        DataExplorerSavedQuery saved;
        if (id != null) saved = await service.GetAsync(call.Caller, id, call.Cancellation);
        else
        {
            var wanted = name!.Trim().ToLowerInvariant();
            var found = await service.ListAsync(call.Caller, new DataExplorerSavedQueryListRequest(null, name, DataExplorerSavedQueryScope.All, 1, 100), call.Cancellation);
            var matches = found.Items.Where(q => q.Name.Trim().ToLowerInvariant() == wanted).ToList();
            var mine = matches.Where(q => q.OwnerId == (call.Caller?.UserId ?? DataExplorerSavedQueryService.AnonymousOwner)).ToList();
            if (mine.Count > 0) matches = mine;
            if (matches.Count == 0) throw new DataExplorerSavedQueryException(404, "Unknown saved query.");
            if (matches.Count > 1) throw new DataExplorerSavedQueryException(400, $"More than one saved query is called \"{name}\": run it by \"id\".", "ambiguous_name");
            saved = matches[0];
        }
        var given = args["source"] == null ? null : OptionalString(args["source"], "source");
        var sourceName = saved.Source ?? given;
        if (string.IsNullOrEmpty(sourceName)) throw new Invalid("This saved query is not tied to a source: give \"source\".");
        if (_registry.Get(sourceName) is { } target && !string.IsNullOrEmpty(saved.Language) && !string.Equals(target.Options.Language.ToString(), saved.Language, StringComparison.OrdinalIgnoreCase))
            throw new Invalid($"This saved query is written in {saved.Language}, and the source \"{sourceName}\" speaks {JsonNamingPolicy.CamelCase.ConvertName(target.Options.Language.ToString())}.");
        return (saved, sourceName);
    }

    /// <summary>
    /// The <c>(source, query)</c> a <c>saved_run</c> with these arguments would run, found the way the run finds it; null when it cannot be told (no such query,
    /// not visible to the caller, not tied to a source, no saved queries). It runs nothing.
    /// </summary>
    public async Task<(string Source, string Query)?> SavedStatementAsync(JsonObject args, DataCall call)
    {
        try
        {
            var (saved, source) = await SavedToRunAsync(args, call);
            return (source, saved.Query);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // whatever refuses the run makes the statement unknown
            return null;
        }
    }

    /// <summary>Runs a saved query by <c>id</c> or <c>name</c>, as <see cref="ExecuteAsync"/> does (the same confirmation rule).</summary>
    public Task<DataAnswer> SavedRunAsync(JsonObject args, DataCall call) => GuardAsync(async () =>
    {
        var (saved, sourceName) = await SavedToRunAsync(args, call);
        if (args["parameters"] != null && args["parameters"] is not JsonObject) throw new Invalid("\"parameters\" must be an object.");
        var merged = new JsonObject();
        if (saved.Parameters != null) foreach (var (key, value) in saved.Parameters) merged[key] = value?.DeepClone();
        if (args["parameters"] is JsonObject over) foreach (var (key, value) in over) merged[key] = value?.DeepClone();
        var run = (JsonObject)args.DeepClone();
        run.Remove("id");
        run.Remove("name");
        run["source"] = sourceName;
        run["query"] = saved.Query;
        run["parameters"] = merged;
        return await ExecuteAsync(run, call);
    });
}
