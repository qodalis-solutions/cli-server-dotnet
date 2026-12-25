using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Qodalis.Cli.Abstractions.DataExplorer;
using Qodalis.Cli.Services;

namespace Qodalis.Cli.Controllers;

/// <summary>
/// Controller for the data explorer API, enabling query execution and schema introspection across registered data sources.
/// </summary>
[ApiController]
[Route("api/qcli/data-explorer")]
public class DataExplorerController : ControllerBase
{
    private readonly IDataExplorerRegistry _registry;
    private readonly IDataExplorerExecutorService _executor;
    private readonly ILogger<DataExplorerController> _logger;
    private readonly Qodalis.Cli.Abstractions.Cache.ICliCache? _cache;
    private readonly Qodalis.Cli.Cache.CliRefreshGate? _refresh;

    /// <summary>
    /// Initializes a new instance of <see cref="DataExplorerController"/>.
    /// </summary>
    /// <param name="registry">The data explorer provider registry.</param>
    /// <param name="executor">The data explorer query executor service.</param>
    /// <param name="logger">The logger instance.</param>
    public DataExplorerController(IDataExplorerRegistry registry, IDataExplorerExecutorService executor, ILogger<DataExplorerController> logger,
        Qodalis.Cli.Abstractions.Cache.ICliCache? cache = null, Qodalis.Cli.Cache.CliRefreshGate? refresh = null)
    {
        _cache = cache?.Namespace("data-explorer");
        _refresh = refresh;
        _registry = registry;
        _executor = executor;
        _logger = logger;
    }

    /// <summary>
    /// Returns the data explorer sources the caller may use, with their metadata (<c>readOnly</c>, <c>canExport</c>).
    /// </summary>
    [HttpGet("sources")]
    public IActionResult GetSources()
    {
        var sources = _registry.GetSources(DataExplorerCallers.From(HttpContext));
        return Ok(sources);
    }

    /// <summary>
    /// Executes a query against a registered data source: 403 without the source's permissions, 429 over its rate
    /// limit; other refusals (read-only, allowed objects) are failed results with <c>errorCode</c>.
    /// </summary>
    /// <param name="request">The query execution request.</param>
    /// <param name="ct">A token to cancel the operation.</param>
    [HttpPost("execute")]
    public async Task<IActionResult> Execute(
        [FromBody] DataExplorerExecuteRequest request,
        CancellationToken ct)
    {
        _logger.LogDebug("Executing data explorer query on source: {Source}", request.Source);
        var result = await _executor.ExecuteAsync(request, DataExplorerCallers.From(HttpContext), ct);
        return result.ErrorCode switch
        {
            DataExplorerErrorCodes.Forbidden => StatusCode(StatusCodes.Status403Forbidden, new { error = result.Error }),
            DataExplorerErrorCodes.RateLimited => StatusCode(StatusCodes.Status429TooManyRequests, new { error = result.Error }),
            _ => Ok(result),
        };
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
            return BadRequest(new { error = "\"source\" query parameter is required." });
        }

        var entry = _registry.Get(source);
        if (entry == null)
        {
            _logger.LogWarning("Data explorer source not found: {Source}", source);
            return NotFound(new { error = $"Unknown data source: '{source}'" });
        }

        var (provider, options) = entry.Value;
        var missing = DataExplorerPolicy.MissingPermissions(options.RequiredPermissions, DataExplorerCallers.From(HttpContext));
        if (missing.Count > 0)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new { error = $"forbidden: missing permission {string.Join(", ", missing)}" });
        }

        var filtered = await SchemaOfAsync(provider, options, refresh is "1" or "true", ct);
        if (filtered == null)
        {
            return NotFound(new { error = "Schema introspection is not supported by this data source." });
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
