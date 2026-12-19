using System.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Qodalis.Cli.Abstractions.Audit;
using Qodalis.Cli.Abstractions.DataExplorer;
using Qodalis.Cli.Security;

namespace Qodalis.Cli.Services;

/// <summary>
/// What a trusted caller (a plugin, through <c>ICliDataExplorerService</c>) adds to a request: it can only make the run
/// stricter than the source's own rules, never looser. Kept apart from the request, which the API takes from a client.
/// </summary>
public sealed class DataExplorerRunOptions
{
    /// <summary>Refuse writes whatever the source's own <c>ReadOnly</c> (the source's read-only transaction applies too).</summary>
    public bool ReadOnly { get; init; }

    /// <summary>At most this many rows (lowers the source's <c>MaxRows</c>).</summary>
    public int? MaxRows { get; init; }

    /// <summary>Gives up after this many milliseconds (lowers the source's <c>Timeout</c>).</summary>
    public int? TimeoutMs { get; init; }

    /// <summary>
    /// Trusted code with no caller (a plugin's own access): not rate-limited, so it neither shares the anonymous bucket
    /// with API callers nor starves on it. Set by the data explorer service only, never from an API request.
    /// </summary>
    public bool Trusted { get; init; }

    /// <summary>Who runs it: <c>origin</c> in the audit entry's properties.</summary>
    public string? Origin { get; init; }
}

/// <summary>
/// Service for executing data explorer queries against registered providers: the source's permissions, rate limit,
/// read-only rules, allowed objects and masked columns first, then the provider with a timeout, then the row limit,
/// the masked-columns check of the result, column masking and the audit entry (event <c>data_query</c>).
/// </summary>
public class DataExplorerExecutorService : IDataExplorerExecutorService
{
    /// <summary>The audit event of a data explorer execute.</summary>
    public const string AuditEvent = "data_query";

    /// <summary>Longest query text kept in an audit entry.</summary>
    public const int AuditQueryMaxLength = 2000;

    /// <summary>Most names whose case a query has fixed before it runs again (<see cref="DataExplorerProviderOptions.FixNameCase"/>).</summary>
    public const int MaxNameFixes = 5;

    private readonly IDataExplorerRegistry _registry;
    private readonly ILogger<DataExplorerExecutorService> _logger;
    private readonly IServiceProvider? _services;
    private readonly DataExplorerRateLimiter _rateLimiter;
    private readonly TimeProvider _time;

    /// <summary>
    /// Initializes a new instance of <see cref="DataExplorerExecutorService"/>.
    /// </summary>
    /// <param name="registry">The data explorer provider registry.</param>
    /// <param name="logger">The logger instance.</param>
    /// <param name="services">Where the audit log (<see cref="IAuditStore"/>) is resolved, on every query.</param>
    /// <param name="rateLimiter">The rate limiter (a new one when <c>null</c>).</param>
    /// <param name="time">The clock of audit entries.</param>
    public DataExplorerExecutorService(
        IDataExplorerRegistry registry,
        ILogger<DataExplorerExecutorService> logger,
        IServiceProvider? services = null,
        DataExplorerRateLimiter? rateLimiter = null,
        TimeProvider? time = null)
    {
        _registry = registry;
        _logger = logger;
        _services = services;
        _rateLimiter = rateLimiter ?? new DataExplorerRateLimiter(time);
        _time = time ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public Task<DataExplorerResult> ExecuteAsync(
        DataExplorerExecuteRequest request,
        CancellationToken cancellationToken = default) =>
        ExecuteAsync(request, null, cancellationToken);

    /// <inheritdoc />
    public Task<DataExplorerResult> ExecuteAsync(
        DataExplorerExecuteRequest request,
        DataExplorerCaller? caller,
        CancellationToken cancellationToken = default) =>
        ExecuteAsync(request, caller, new DataExplorerRunOptions(), cancellationToken);

    /// <inheritdoc />
    public async Task<DataExplorerResult> ExecuteAsync(
        DataExplorerExecuteRequest request,
        DataExplorerCaller? caller,
        DataExplorerRunOptions run,
        CancellationToken cancellationToken = default)
    {
        var entry = _registry.Get(request.Source);

        if (entry is null)
        {
            return new DataExplorerResult
            {
                Success = false,
                Source = request.Source,
                Error = $"Unknown data source: {request.Source}",
                ErrorCode = DataExplorerErrorCodes.UnknownSource,
            };
        }

        var (provider, options) = entry.Value;
        // A trusted caller's limits only tighten the source's own
        if (run.ReadOnly && !options.ReadOnly)
        {
            options = options.Clone();
            options.ReadOnly = true;
        }
        if (run.MaxRows is > 0 and var maxRows && (options.MaxRows <= 0 || maxRows < options.MaxRows))
        {
            options = ReferenceEquals(options, entry.Value.Options) ? options.Clone() : options;
            options.MaxRows = maxRows;
        }
        var timeout = options.Timeout;
        if (run.TimeoutMs is > 0 and var runTimeout && runTimeout < timeout) timeout = runTimeout;
        var origin = run.Origin;

        var missing = DataExplorerPolicy.MissingPermissions(options.RequiredPermissions, caller);
        if (missing.Count > 0)
        {
            return await RefuseAsync(request, options, caller,
                $"forbidden: missing permission {string.Join(", ", missing)}", DataExplorerErrorCodes.Forbidden, origin);
        }
        if (!run.Trusted && !_rateLimiter.TryAcquire(options, caller))
        {
            var limit = options.RateLimit!;
            return await RefuseAsync(request, options, caller,
                $"Too many queries: at most {limit.MaxQueries} per {limit.WindowSeconds} s", DataExplorerErrorCodes.RateLimited, origin);
        }
        var query = request.Query;
        var sw = Stopwatch.StartNew();
        DataExplorerResult result;
        for (var fixes = 0; ; fixes++)
        {
            if (options.ReadOnly && !provider.ReadOnlyQueries &&
                DataExplorerPolicy.ReadOnlyError(options.Language, query) is { } readOnlyError)
            {
                return await RefuseAsync(request, options, caller, readOnlyError, DataExplorerErrorCodes.ReadOnly, origin);
            }
            if (DataExplorerPolicy.ObjectsError(options, query) is { } objectsError)
            {
                return await RefuseAsync(request, options, caller, objectsError, DataExplorerErrorCodes.ObjectNotAllowed, origin);
            }
            if (DataExplorerPolicy.MaskedColumnError(options, query) is { } maskedError)
            {
                return await RefuseAsync(request, options, caller, maskedError, DataExplorerErrorCodes.MaskedColumn, origin);
            }

            var context = new DataExplorerExecutionContext
            {
                Query = query,
                Parameters = request.Parameters ?? [],
                Options = options
            };

            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(timeout);

                _logger.LogInformation("Executing data explorer query on source '{Source}': {Query}", request.Source, query);

                // Most drivers ignore the token: the run is given up on when it fires
                result = await RaceAsync(provider.ExecuteAsync(context, timeoutCts.Token), timeoutCts.Token);

                sw.Stop();
                result.ExecutionTime = sw.ElapsedMilliseconds;
                result.Source = request.Source;
                result.Language = options.Language;
                result.DefaultOutputFormat = options.DefaultOutputFormat;
                if (query != request.Query) result.ExecutedQuery = query;

                // Enforce maxRows
                if (result.Rows != null && result.Rows.Count > options.MaxRows)
                {
                    result.Rows = result.Rows.Take(options.MaxRows).ToList();
                    result.Truncated = true;
                }

                if (result.Success &&
                    DataExplorerPolicy.MaskedResultError(options, query, result.Columns) is { } maskedResult)
                {
                    // A masked column came back under another name: withhold the rows
                    _logger.LogWarning("Data explorer result withheld on source '{Source}': {Error}", request.Source, maskedResult);
                    result = Failure(request.Source, options, maskedResult, sw.ElapsedMilliseconds, DataExplorerErrorCodes.MaskedColumn);
                }

                if (result.Success)
                {
                    DataExplorerPolicy.FilterListing(result, options, query);
                    DataExplorerPolicy.ApplyColumnPolicy(result, options);
                }

                result.RowCount = result.Rows?.Count ?? 0;

                _logger.LogInformation(
                    "Data explorer query completed on source '{Source}' in {ElapsedMs}ms, {RowCount} rows",
                    request.Source, result.ExecutionTime, result.RowCount);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                sw.Stop();
                _logger.LogWarning("Data explorer query timed out on source '{Source}' after {Timeout}ms", request.Source, timeout);
                result = Failure(request.Source, options, $"Query timed out after {timeout}ms", sw.ElapsedMilliseconds);
            }
            catch (OperationCanceledException)
            {
                sw.Stop();
                result = Failure(request.Source, options, "Query cancelled", sw.ElapsedMilliseconds);
            }
            catch (DataExplorerException ex)
            {
                sw.Stop();
                result = Failure(request.Source, options, ex.Message, sw.ElapsedMilliseconds, ex.Code);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Data explorer query failed on source '{Source}'", request.Source);
                var schema = options.Language == DataExplorerLanguage.Sql
                    ? await VisibleSchemaAsync(provider, options, cancellationToken)
                    : null;
                // A read-only query changed nothing, so it runs again with the name's case fixed (one name per run)
                if (options.ReadOnly && options.FixNameCase && fixes < MaxNameFixes &&
                    DataExplorerPolicy.FixNameCase(query, ex.Message, schema, provider.QuoteName) is { } fixedQuery)
                {
                    _logger.LogInformation("Data explorer query on source '{Source}' runs again as: {Query}", request.Source, fixedQuery);
                    query = fixedQuery;
                    continue;
                }
                sw.Stop();
                var hint = DataExplorerPolicy.NameCaseHint(ex.Message, schema);
                result = Failure(request.Source, options, hint == null ? ex.Message : $"{ex.Message.TrimEnd()}\n{hint}", sw.ElapsedMilliseconds);
            }
            break;
        }

        await AuditAsync(request, options, caller, result, sw.ElapsedMilliseconds, origin);
        return result;
    }

    /// <summary>Waits for <paramref name="task"/> or for <paramref name="token"/>, whichever comes first (the abandoned task's outcome is observed and dropped).</summary>
    private static async Task<T> RaceAsync<T>(Task<T> task, CancellationToken token)
    {
        if (task.IsCompleted) return await task;
        var cancelled = new TaskCompletionSource();
        await using (token.Register(() => cancelled.TrySetResult()))
        {
            if (await Task.WhenAny(task, cancelled.Task) == task) return await task;
        }
        _ = task.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        token.ThrowIfCancellationRequested();
        return await task;
    }

    /// <summary>The source's schema as its callers see it, or null when the provider cannot give one.</summary>
    private async Task<DataExplorerSchemaResult?> VisibleSchemaAsync(
        IDataExplorerProvider provider,
        DataExplorerProviderOptions options,
        CancellationToken cancellationToken)
    {
        try
        {
            return await provider.GetSchemaAsync(options, cancellationToken) is { } schema
                ? DataExplorerPolicy.FilterSchema(schema, options)
                : null;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "No schema for the name hint on source '{Source}'", options.Name);
            return null;
        }
    }

    private async Task<DataExplorerResult> RefuseAsync(
    DataExplorerExecuteRequest request,
    DataExplorerProviderOptions options,
    DataExplorerCaller? caller,
    string error,
    string errorCode,
    string? origin = null)
    {
        _logger.LogWarning("Data explorer query refused on source '{Source}' ({Code}): {Error}", request.Source, errorCode, error);
        var result = Failure(request.Source, options, error, 0, errorCode);
        await AuditAsync(request, options, caller, result, 0, origin);
        return result;
    }

    private static DataExplorerResult Failure(
        string source,
        DataExplorerProviderOptions options,
        string error,
        long executionTime,
        string? errorCode = null) => new()
        {
            Success = false,
            Source = source,
            Language = options.Language,
            DefaultOutputFormat = options.DefaultOutputFormat,
            ExecutionTime = executionTime,
            Error = error,
            ErrorCode = errorCode,
        };

    /// <summary>
    /// Writes the <c>data_query</c> audit entry when the source audits and the server keeps an audit log
    /// (<see cref="IAuditStore"/>, e.g. the users plugin). A failing audit log does not fail the query.
    /// </summary>
    private async Task AuditAsync(
        DataExplorerExecuteRequest request,
        DataExplorerProviderOptions options,
        DataExplorerCaller? caller,
        DataExplorerResult result,
        long durationMs,
        string? origin = null)
    {
        if (!options.Audit) return;
        try
        {
            var store = _services?.GetService<IAuditStore>();
            if (store == null) return;

            static string Truncate(string text) =>
                text.Length > AuditQueryMaxLength ? text[..AuditQueryMaxLength] + "…" : text;
            var query = Truncate(request.Query);
            var properties = new Dictionary<string, object?>
            {
                ["source"] = options.Name,
                ["query"] = query,
                ["success"] = result.Success,
                ["rowCount"] = result.RowCount,
                ["durationMs"] = durationMs,
            };
            if (origin != null) properties["origin"] = origin;
            if (result.Error != null) properties["error"] = result.Error;
            if (result.ExecutedQuery != null) properties["executedQuery"] = Truncate(result.ExecutedQuery);

            await store.LogAsync(new AuditEntry
            {
                Id = Guid.NewGuid().ToString(),
                Timestamp = _time.GetUtcNow().ToUnixTimeMilliseconds(),
                Event = AuditEvent,
                Username = caller?.UserName ?? "anonymous",
                UserId = caller?.UserId,
                Details = options.Name,
                Target = options.Name,
                Properties = properties,
                Metadata = new AuditMetadata
                {
                    RemoteAddress = caller?.RemoteAddress,
                    SessionId = caller?.SessionId,
                    DurationMs = durationMs,
                },
            });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not write the data explorer audit entry for source '{Source}'", options.Name);
        }
    }
}

/// <summary>Builds the <see cref="DataExplorerCaller"/> of a request from the server's authentication.</summary>
public static class DataExplorerCallers
{
    /// <summary>
    /// The caller of an HTTP request (or an MCP call): the signed-in user, the client address, and the permission
    /// check only when the server is protected (<see cref="CliServerOptions.RequireAuthentication"/>).
    /// </summary>
    /// <param name="http">The request, when there is one.</param>
    /// <param name="principal">The signed-in user (read from <paramref name="http"/> when <c>null</c>).</param>
    /// <param name="services">Where <see cref="CliServerOptions"/> is resolved (the request's services when <c>null</c>).</param>
    public static DataExplorerCaller From(HttpContext? http, CliPrincipal? principal = null, IServiceProvider? services = null)
    {
        principal ??= http?.GetCliPrincipal();
        services ??= http?.RequestServices;
        var protectedServer = services?.GetService<CliServerOptions>()?.RequireAuthentication == true;
        return new DataExplorerCaller
        {
            UserId = principal?.UserId,
            UserName = principal?.UserName,
            SessionId = principal?.SessionId,
            RemoteAddress = http?.Connection.RemoteIpAddress?.ToString(),
            HasPermission = protectedServer
                ? principal != null ? principal.Can : _ => false
                : null,
        };
    }
}
