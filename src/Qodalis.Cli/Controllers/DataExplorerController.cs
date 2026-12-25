using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Qodalis.Cli.Abstractions.DataExplorer;
using Qodalis.Cli.Services;
using static Qodalis.Cli.Controllers.DataExplorerRequestReader;

namespace Qodalis.Cli.Controllers;

/// <summary>
/// Controller for the data explorer API, enabling query execution, schema introspection and the workbench operations
/// (objects, describe, browse, count, explain, cancel, export) across registered data sources.
/// </summary>
[ApiController]
[Route("api/qcli/data-explorer")]
public class DataExplorerController : ControllerBase
{
    private readonly IDataExplorerRegistry _registry;
    private readonly IDataExplorerExecutorService _executor;
    private readonly IDataExplorerWorkbench _workbench;
    private readonly DataExplorerSavedQueryHost? _savedQueries;
    private readonly ILogger<DataExplorerController> _logger;
    private readonly Qodalis.Cli.Abstractions.Cache.ICliCache? _cache;
    private readonly Qodalis.Cli.Cache.CliRefreshGate? _refresh;

    /// <summary>
    /// The constructor of the first release, kept so code compiled against it still runs: the executor is also the workbench (the
    /// service the server registers is both), and there are no saved queries.
    /// </summary>
    /// <param name="registry">The data explorer provider registry.</param>
    /// <param name="executor">The data explorer query executor service (it must also be an <see cref="IDataExplorerWorkbench"/>).</param>
    /// <param name="logger">The logger instance.</param>
    [Obsolete("Use the constructor that takes the workbench and the saved query host.")]
    public DataExplorerController(IDataExplorerRegistry registry, IDataExplorerExecutorService executor, ILogger<DataExplorerController> logger)
    {
        _registry = registry;
        _executor = executor;
        _workbench = executor as IDataExplorerWorkbench ?? throw new ArgumentException("The executor must also be an IDataExplorerWorkbench.", nameof(executor));
        _savedQueries = null;
        _logger = logger;
    }

    /// <summary>
    /// Initializes a new instance of <see cref="DataExplorerController"/>.
    /// </summary>
    /// <param name="registry">The data explorer provider registry.</param>
    /// <param name="executor">The data explorer query executor service.</param>
    /// <param name="workbench">The structured operations (objects, describe, browse, count, explain, export) and the running requests.</param>
    /// <param name="savedQueries">The saved query store, which the sources' capabilities report.</param>
    /// <param name="logger">The logger instance.</param>
    [ActivatorUtilitiesConstructor]
    public DataExplorerController(
        IDataExplorerRegistry registry,
        IDataExplorerExecutorService executor,
        IDataExplorerWorkbench workbench,
        DataExplorerSavedQueryHost savedQueries,
        ILogger<DataExplorerController> logger,
        Qodalis.Cli.Abstractions.Cache.ICliCache? cache = null,
        Qodalis.Cli.Cache.CliRefreshGate? refresh = null)
    {
        _cache = cache?.Namespace("data-explorer");
        _refresh = refresh;
        _registry = registry;
        _executor = executor;
        _workbench = workbench;
        _savedQueries = savedQueries;
        _logger = logger;
    }

    /// <summary>
    /// The status a refusal of the caller or of the request's target has; every other refusal has none of its own.
    /// <c>/execute</c> answers its own refusals with HTTP 200, <c>query_too_long</c> included.
    /// </summary>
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

    private static Dictionary<string, object?> ErrorBody(string error, string? errorCode)
    {
        var body = new Dictionary<string, object?> { ["error"] = error };
        if (errorCode != null) body["errorCode"] = errorCode;
        return body;
    }

    /// <summary>Answers a refusal of a GET route: the code's own status, else 400.</summary>
    private IActionResult Refusal<T>(DataExplorerOperationResult<T> failure) where T : class =>
        StatusCode(StatusOf(failure.ErrorCode) ?? StatusCodes.Status400BadRequest, ErrorBody(failure.Error ?? string.Empty, failure.ErrorCode));

    /// <summary>
    /// Answers the failure of a POST route: the code's own status when it has one (<c>{ error, errorCode }</c>), else 200 with
    /// <c>success: false</c> like <c>/execute</c>.
    /// </summary>
    private IActionResult PostFailure<T>(DataExplorerOperationResult<T> failure) where T : class
    {
        if (StatusOf(failure.ErrorCode) is { } status) return StatusCode(status, ErrorBody(failure.Error ?? string.Empty, failure.ErrorCode));
        var body = new Dictionary<string, object?> { ["success"] = false, ["source"] = failure.Source, ["error"] = failure.Error };
        if (failure.ErrorCode != null) body["errorCode"] = failure.ErrorCode;
        return Ok(body);
    }

    /// <summary>Runs a route: a bad input is 400 <c>{ error }</c>.</summary>
    private async Task<IActionResult> RouteAsync(Func<Task<IActionResult>> handler)
    {
        try
        {
            return await handler();
        }
        catch (DataExplorerBadRequest bad)
        {
            return BadRequest(new { error = bad.Message, errorCode = "invalid_argument" });
        }
        catch (DataExplorerBodyTooLarge)
        {
            return StatusCode(StatusCodes.Status413PayloadTooLarge, new { error = "request body too large", errorCode = DataExplorerErrorCodes.QueryTooLong });
        }
        catch (OperationCanceledException) when (HttpContext.RequestAborted.IsCancellationRequested)
        {
            // The client went away: nobody reads an answer
            return new EmptyResult();
        }
        catch (Exception ex)
        {
            return Unexpected(ex);
        }
    }

    /// <summary>
    /// An unexpected failure: 500 with <c>{ error }</c> (the message, without credentials, never a stack trace and never the
    /// framework's own error page). A download that already began breaks the connection instead.
    /// </summary>
    private IActionResult Unexpected(Exception ex)
    {
        _logger.LogError("Data explorer request failed unexpectedly: {Error}", DataExplorerSecrets.Scrub(ex.Message));
        _logger.LogDebug(ex, "Data explorer request failure details");
        if (Response.HasStarted)
        {
            HttpContext.Abort();
            return new EmptyResult();
        }
        return StatusCode(StatusCodes.Status500InternalServerError, new { error = DataExplorerSecrets.Scrub(string.IsNullOrEmpty(ex.Message) ? ex.GetType().Name : ex.Message), errorCode = "internal_error" });
    }

    /// <summary>
    /// The first release's <c>Execute</c> action, kept so code compiled against it still runs. Not an action: the route is served by
    /// <see cref="Execute(CancellationToken)"/>, which reads and validates the body itself.
    /// </summary>
    /// <param name="request">The query execution request.</param>
    /// <param name="ct">A token to cancel the operation.</param>
    [NonAction]
    [Obsolete("The route is served by Execute(CancellationToken).")]
    public async Task<IActionResult> Execute(DataExplorerExecuteRequest request, CancellationToken ct)
    {
        var result = await _executor.ExecuteAsync(request, DataExplorerCallers.From(HttpContext), ct);
        return ExecuteAnswer(result);
    }

    /// <summary>
    /// Returns the data explorer sources the caller may use, with their metadata (<c>readOnly</c>, <c>canExport</c>), kind,
    /// terms, capabilities and row limit.
    /// </summary>
    [HttpGet("sources")]
    public IActionResult GetSources()
    {
        var caller = DataExplorerCallers.From(HttpContext);
        return Ok(_registry.GetSources(caller, _savedQueries?.ExtrasFor(caller) ?? DataExplorerCapabilityExtras.None));
    }

    /// <summary>
    /// A page of a source's objects (tables, collections, keys, indices) the caller may see: <c>page</c> and <c>size</c>, or
    /// the <c>cursor</c> of the previous page.
    /// </summary>
    [HttpGet("objects")]
    public Task<IActionResult> GetObjects(CancellationToken ct) => RouteAsync(async () =>
    {
        var query = Request.Query;
        var source = RequireString(DataExplorerRequestReader.QueryValue(query, "source"), "source");
        var request = new DataExplorerObjectsRequest
        {
            Namespace = OptionalString(DataExplorerRequestReader.QueryValue(query, "namespace"), "namespace"),
            Q = OptionalString(DataExplorerRequestReader.QueryValue(query, "q"), "q"),
            Page = OptionalInteger(DataExplorerRequestReader.QueryValue(query, "page"), "page", 1, 1_000_000),
            Size = OptionalInteger(DataExplorerRequestReader.QueryValue(query, "size"), "size", 1, MaxObjectsPageSize),
            Cursor = OptionalString(DataExplorerRequestReader.QueryValue(query, "cursor"), "cursor", MaxCursorLength),
        };
        var result = await _workbench.ListObjectsAsync(source, request, DataExplorerCallers.From(HttpContext), null, ct);
        return result.Success ? Ok(result.Value) : Refusal(result);
    });

    /// <summary>One object of a source: fields, indexes, references, properties and a small sample.</summary>
    [HttpGet("objects/describe")]
    public Task<IActionResult> DescribeObject(CancellationToken ct) => RouteAsync(async () =>
    {
        var query = Request.Query;
        var source = RequireString(DataExplorerRequestReader.QueryValue(query, "source"), "source");
        var obj = RequireString(DataExplorerRequestReader.QueryValue(query, "object"), "object");
        var result = await _workbench.DescribeObjectAsync(source, obj, DataExplorerCallers.From(HttpContext), null, ct);
        return result.Success ? Ok(result.Value) : Refusal(result);
    });

    /// <summary>
    /// The objects of a source with their fields and the foreign keys among them, for a diagram: at most <c>limit</c> objects
    /// (default 200, at most 500), narrowed by <c>namespace</c> and <c>q</c>; <c>total</c> counts the objects that match.
    /// </summary>
    [HttpGet("relations")]
    public Task<IActionResult> GetRelations(CancellationToken ct) => RouteAsync(async () =>
    {
        var query = Request.Query;
        var source = RequireString(DataExplorerRequestReader.QueryValue(query, "source"), "source");
        var request = new DataExplorerRelationsCall
        {
            Namespace = OptionalString(DataExplorerRequestReader.QueryValue(query, "namespace"), "namespace"),
            Q = OptionalString(DataExplorerRequestReader.QueryValue(query, "q"), "q"),
            Limit = OptionalInteger(DataExplorerRequestReader.QueryValue(query, "limit"), "limit", 1, DataExplorerRelationLimits.MaxLimit),
        };
        var result = await _workbench.ListRelationsAsync(source, request, DataExplorerCallers.From(HttpContext), null, ct);
        return result.Success ? Ok(result.Value) : Refusal(result);
    });

    /// <summary>
    /// Who the source connects as and what that account may do. <c>grants</c> and <c>roles</c> need <c>data:manage</c>
    /// (<c>grantsHidden</c> says they exist); the answer is kept 60 seconds per source, <c>refresh=true</c> reads again.
    /// </summary>
    [HttpGet("access")]
    public Task<IActionResult> GetAccess(CancellationToken ct) => RouteAsync(async () =>
    {
        var query = Request.Query;
        var source = RequireString(DataExplorerRequestReader.QueryValue(query, "source"), "source");
        var refresh = DataExplorerRequestReader.QueryValue(query, "refresh");
        if (!string.IsNullOrEmpty(refresh) && refresh != "true" && refresh != "false") throw new DataExplorerBadRequest("\"refresh\" must be true or false.");
        var request = new DataExplorerAccessCall
        {
            Q = OptionalString(DataExplorerRequestReader.QueryValue(query, "q"), "q"),
            Page = OptionalInteger(DataExplorerRequestReader.QueryValue(query, "page"), "page", 1, 1_000_000),
            Size = OptionalInteger(DataExplorerRequestReader.QueryValue(query, "size"), "size", 1, MaxObjectsPageSize),
            Refresh = refresh == "true",
        };
        var result = await _workbench.DescribeAccessAsync(source, request, DataExplorerCallers.From(HttpContext), null, ct);
        return result.Success ? Ok(result.Value) : Refusal(result);
    });

    /// <summary>A page of an object's rows, sorted by a field <c>describe</c> lists.</summary>
    [HttpPost("objects/browse")]
    public Task<IActionResult> BrowseObject(CancellationToken ct) => RouteAsync(async () =>
    {
        var body = await BodyOfAsync(Request, ct);
        var source = RequireString(body["source"], "source");
        var obj = RequireString(body["object"], "object");
        DataExplorerBrowseSort? sort = null;
        if (body["sort"] is { } sortNode)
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
        var call = new DataExplorerBrowseCall
        {
            Object = obj,
            Page = OptionalInteger(body["page"], "page", 1, 1_000_000),
            Size = OptionalInteger(body["size"], "size", 1, MaxBrowsePageSize),
            Cursor = OptionalString(body["cursor"], "cursor", MaxCursorLength),
            Sort = sort,
            RequestId = OptionalRequestId(body["requestId"]),
        };
        var result = await _workbench.BrowseObjectAsync(source, call, DataExplorerCallers.From(HttpContext), null, ct);
        return result.Success ? Ok(result.Value) : PostFailure(result);
    });

    /// <summary>The number of rows of an object (exact, or an estimate the answer says).</summary>
    [HttpPost("objects/count")]
    public Task<IActionResult> CountObject(CancellationToken ct) => RouteAsync(async () =>
    {
        var body = await BodyOfAsync(Request, ct);
        var source = RequireString(body["source"], "source");
        var obj = RequireString(body["object"], "object");
        var result = await _workbench.CountObjectAsync(source, obj, DataExplorerCallers.From(HttpContext), null, ct);
        return result.Success ? Ok(result.Value) : PostFailure(result);
    });

    /// <summary>
    /// Executes a query (one statement or a script) against a registered data source: 403 without the source's permissions,
    /// 429 over its rate limit, 409 for a <c>requestId</c> that is still running; other refusals (read-only, allowed
    /// objects, confirmation) are failed results with <c>errorCode</c>.
    /// </summary>
    /// <param name="ct">A token to cancel the operation.</param>
    [HttpPost("execute")]
    public Task<IActionResult> Execute(CancellationToken ct) => RouteAsync(async () =>
    {
        var body = await BodyOfAsync(Request, ct);
        if (!HasText(body["source"]) || !HasText(body["query"]))
            return BadRequest(new { error = "Request body must include \"source\" and \"query\" fields.", errorCode = "invalid_argument" });
        if (body["source"] is not JsonValue sourceValue || !sourceValue.TryGetValue<string>(out var source)
            || body["query"] is not JsonValue queryValue || !queryValue.TryGetValue<string>(out var query))
            throw new DataExplorerBadRequest("\"source\" and \"query\" must be strings.");
        var parameters = OptionalParameters(body["parameters"]);
        var requestId = OptionalRequestId(body["requestId"]);
        object? statement = null;
        if (body["statement"] is { } statementNode)
        {
            statement = TryStatement(statementNode) ?? throw new DataExplorerBadRequest("\"statement\" must be \"all\" or the number of a statement.");
        }
        var flags = new Dictionary<string, bool?>();
        foreach (var flag in new[] { "confirmWrites", "confirmed" })
        {
            if (body[flag] is { } node)
            {
                if (node is not JsonValue v || !v.TryGetValue<bool>(out var value)) throw new DataExplorerBadRequest($"\"{flag}\" must be a boolean.");
                flags[flag] = value;
            }
        }

        string? confirmationToken = null;
        if (body["confirmationToken"] is { } tokenNode)
        {
            if (!(tokenNode is JsonValue tv && tv.TryGetValue<string>(out confirmationToken))) throw new DataExplorerBadRequest("\"confirmationToken\" must be a string.");
        }
        var parameterTypes = OptionalParameterTypes(body["parameterTypes"]);

        _logger.LogDebug("Executing data explorer query on source: {Source}", source);
        var request = new DataExplorerExecuteRequest
        {
            Source = source,
            Query = query,
            Parameters = parameters,
            RequestId = requestId,
            Statement = statement,
            ConfirmWrites = flags.GetValueOrDefault("confirmWrites"),
            Confirmed = flags.GetValueOrDefault("confirmed"),
            ConfirmationToken = string.IsNullOrEmpty(confirmationToken) ? null : confirmationToken,
            ParameterTypes = parameterTypes,
        };
        var result = await _executor.ExecuteAsync(request, DataExplorerCallers.From(HttpContext), ct);
        return ExecuteAnswer(result);
    });

    private IActionResult ExecuteAnswer(DataExplorerResult result) => result.ErrorCode switch
    {
        DataExplorerErrorCodes.Forbidden => StatusCode(StatusCodes.Status403Forbidden, new { error = result.Error, errorCode = DataExplorerErrorCodes.Forbidden }),
        DataExplorerErrorCodes.RateLimited => StatusCode(StatusCodes.Status429TooManyRequests, new { error = result.Error, errorCode = DataExplorerErrorCodes.RateLimited }),
        DataExplorerErrorCodes.DuplicateRequest => StatusCode(StatusCodes.Status409Conflict, ErrorBody(result.Error ?? string.Empty, result.ErrorCode)),
        _ => Ok(result),
    };

    private static bool HasText(JsonNode? node) => node is not null && !(node is JsonValue v && v.TryGetValue<string>(out var s) && s.Length == 0);

    /// <summary>The plan of one query, without running it.</summary>
    [HttpPost("explain")]
    public Task<IActionResult> Explain(CancellationToken ct) => RouteAsync(async () =>
    {
        var body = await BodyOfAsync(Request, ct);
        var call = new DataExplorerExplainRequest
        {
            Source = RequireString(body["source"], "source"),
            Query = RequireString(body["query"], "query", int.MaxValue),
            Parameters = OptionalParameters(body["parameters"]),
            ParameterTypes = OptionalParameterTypes(body["parameterTypes"]),
            RequestId = OptionalRequestId(body["requestId"]),
        };
        var result = await _workbench.ExplainAsync(call, DataExplorerCallers.From(HttpContext), null, ct);
        return result.Success ? Ok(result.Value) : PostFailure(result);
    });

    /// <summary>Stops a running request by its <c>requestId</c>: 204, or 404 when none of the caller's has that id.</summary>
    [HttpPost("cancel")]
    public Task<IActionResult> Cancel(CancellationToken ct) => RouteAsync(async () =>
    {
        var body = await BodyOfAsync(Request, ct);
        var requestId = RequireString(body["requestId"], "requestId", MaxRequestIdLength);
        if (!_workbench.Running.Cancel(requestId, DataExplorerCallers.From(HttpContext)))
            return NotFound(new { error = "No running request has that id.", errorCode = "not_found" });
        return NoContent();
    });

    /// <summary>
    /// Streams the rows of a query or an object as CSV, JSON or NDJSON, up to the source's <c>ExportMaxRows</c>
    /// (header <c>X-Qcli-Export-Max-Rows</c>). A refusal before any row is a JSON answer; a failure after rows were sent
    /// breaks the connection, so the download is never a short file.
    /// </summary>
    [HttpPost("export")]
    public Task<IActionResult> Export(CancellationToken ct) => RouteAsync(async () =>
    {
        var body = await BodyOfAsync(Request, ct);
        var source = RequireString(body["source"], "source");
        if (!(body["format"] is JsonValue formatValue && formatValue.TryGetValue<string>(out var formatName) && DataExplorerExportFormats.TryParse(formatName, out var format)))
            throw new DataExplorerBadRequest($"\"format\" must be one of {string.Join(", ", DataExplorerExportFormats.Names)}.");
        var query = body["query"] == null ? null : RequireString(body["query"], "query", int.MaxValue);
        var obj = body["object"] == null ? null : RequireString(body["object"], "object");
        if ((query == null) == (obj == null)) throw new DataExplorerBadRequest("Give either \"query\" or \"object\" to export.");
        var call = new DataExplorerExportRequest
        {
            Source = source,
            Query = query,
            Object = obj,
            Parameters = OptionalParameters(body["parameters"]),
            ParameterTypes = OptionalParameterTypes(body["parameterTypes"]),
            RequestId = OptionalRequestId(body["requestId"]),
        };

        DataExplorerExportWriter? writer = null;
        // The status line and headers go out with the first rows, so a refusal or an early failure is still a JSON error
        DataExplorerExportWriter Begin()
        {
            if (writer != null) return writer;
            var max = _registry.Get(source)?.Options.ExportMaxRows;
            Response.StatusCode = StatusCodes.Status200OK;
            Response.ContentType = DataExplorerExportFormats.ContentTypeOf(format);
            Response.Headers.ContentDisposition = $"attachment; filename=\"{ExportFileName(source, format)}\"";
            Response.Headers["X-Qcli-Export-Max-Rows"] = (max is > 0 ? max.Value : DataExplorerOperations.DefaultExportMaxRows).ToString(System.Globalization.CultureInfo.InvariantCulture);
            Response.Headers.CacheControl = "no-store";
            return writer = new DataExplorerExportWriter(format, Response.Body);
        }

        var result = await _workbench.ExportRowsAsync(call, DataExplorerCallers.From(HttpContext), null,
            (columns, rows) => Begin().OnRowsAsync(columns, rows, ct), ct);
        if (writer != null)
        {
            // Rows were sent: a failure now breaks the connection, so the download is not a short file
            if (result.Success) await writer.EndAsync(ct);
            else HttpContext.Abort();
            return new EmptyResult();
        }
        if (!result.Success) return PostFailure(result);
        await Begin().EndAsync(ct);
        return new EmptyResult();
    });

    /// <summary>The download's name: the source's letters, digits, <c>-</c> and <c>_</c> and a UTC timestamp.</summary>
    private static string ExportFileName(string source, DataExplorerExportFormat format)
    {
        var name = new string(source.Where(c => c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '-').ToArray());
        if (name.Length == 0) name = "export";
        return $"{name}-{DateTime.UtcNow:yyyyMMdd-HHmmss}.{DataExplorerExportFormats.ExtensionOf(format)}";
    }

    /// <summary>
    /// Returns the schema (tables, columns) for the specified data source: the allowed tables only, without dropped
    /// columns; 403 without the source's permissions.
    /// </summary>
    /// <param name="source">The data source name.</param>
    /// <param name="ct">A token to cancel the operation.</param>
    [HttpGet("schema")]
    public async Task<IActionResult> GetSchema(
        [FromQuery] string source,
        CancellationToken ct,
        [FromQuery] string? refresh = null)
    {
        if (string.IsNullOrEmpty(source))
        {
            return BadRequest(new { error = "\"source\" query parameter is required.", errorCode = "invalid_argument" });
        }

        var entry = _registry.Get(source);
        if (entry == null)
        {
            _logger.LogWarning("Data explorer source not found: {Source}", source);
            return NotFound(new { error = $"Unknown data source: '{source}'", errorCode = DataExplorerErrorCodes.UnknownSource });
        }

        var (provider, options) = entry.Value;
        var missing = DataExplorerPolicy.MissingPermissions(options.RequiredPermissions, DataExplorerCallers.From(HttpContext));
        if (missing.Count > 0)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { error = $"forbidden: missing permission {string.Join(", ", missing)}", errorCode = DataExplorerErrorCodes.Forbidden });
        }

        DataExplorerSchemaResult? filtered;
        try
        {
            filtered = await SchemaOfAsync(provider, options, refresh is "1" or "true", ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new EmptyResult();
        }
        catch (Exception ex)
        {
            return Unexpected(ex);
        }
        if (filtered == null)
        {
            return NotFound(new { error = "Schema introspection is not supported by this data source.", errorCode = DataExplorerErrorCodes.NotSupported });
        }

        var paged = CliListPage.TryRead(CliListPage.QueryOf(this), out var page, out var size, out var bad);
        if (bad != null) return bad;
        if (!paged) return Ok(filtered);
        // tables by name, filtered by `q` before paging; a table's columns come with it
        var tables = filtered.Tables.Where(t => CliListPage.Matches(CliListPage.QueryOf(this)["q"].ToString(), t.Name)).OrderBy(t => CliListPage.Key(t.Name), StringComparer.Ordinal).ToList();
        var result = CliListPage.Of(tables, page, size);
        return Ok(new { source = filtered.Source, items = result.Items, total = result.Total });
    }

    /// <summary>
    /// The schema as its callers see it (allowed tables, without dropped columns), from the cache when it holds one (key <c>data-explorer:schema:&lt;source&gt;:&lt;filter hash&gt;</c>,
    /// 600 seconds, one introspection at a time per source); <c>refresh</c> reads the source again, at most once every 10 seconds per source. A source that gives no schema
    /// is not kept (null).
    /// </summary>
    private async Task<DataExplorerSchemaResult?> SchemaOfAsync(IDataExplorerProvider provider, DataExplorerProviderOptions options, bool refresh, CancellationToken ct)
    {
        async Task<DataExplorerSchemaResult?> Read(CancellationToken token)
        {
            var schema = await provider.GetSchemaAsync(options, token);
            return schema == null ? null : DataExplorerPolicy.FilterSchema(schema, options);
        }
        if (_cache == null) return await Read(ct);
        // The key has a hash of what filters the schema: hiding a table changes the key, so a kept schema of the old options is never served
        var hash = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            System.Text.Json.JsonSerializer.Serialize(new[] { options.AllowedObjects, options.DropColumns })))).Replace('+', '-').Replace('/', '_')[..16];
        var prefix = $"schema:{Uri.EscapeDataString(options.Name)}:";
        if (refresh && (_refresh?.Allow("schema:" + options.Name) ?? true)) await _cache.DeleteByPrefixAsync(prefix);
        // A source that gives no schema (null: unsupported, or a failure) is not kept: the factory throws, so nothing is stored
        try
        {
            return await _cache.GetOrCreateAsync(prefix + hash, async () => await Read(CancellationToken.None) ?? throw new NoSchema(), new Qodalis.Cli.Abstractions.Cache.CliCacheOptions { Ttl = 600 }, ct);
        }
        catch (NoSchema)
        {
            return null;
        }
    }

    private sealed class NoSchema : Exception;
}
