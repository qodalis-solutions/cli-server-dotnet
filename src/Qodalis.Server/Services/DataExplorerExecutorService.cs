using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Security;
using Qodalis.Server.Services.DataExplorerPolicyParts;
using Qodalis.Server.Secrets;

namespace Qodalis.Server.Services;

/// <summary>
/// What a trusted caller (a plugin, through <c>IQdDataExplorerService</c>) adds to a request: it can only make the run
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
/// the masked-columns check of the result, column masking and the audit entry (event <c>data_query</c>). The text is
/// split into statements (SQL) and every statement passes the checks on its own before anything runs. One statement
/// goes to the provider's <c>ExecuteAsync</c>; several go to <c>ExecuteBatchAsync</c> (at most 20). It is also the one
/// entry of the structured operations (<see cref="IDataExplorerWorkbench"/>) and keeps the running requests that
/// <c>POST /cancel</c> stops.
/// </summary>
public class DataExplorerExecutorService : IDataExplorerExecutorService, IDataExplorerWorkbench
{
    /// <summary>The audit event of a data explorer execute.</summary>
    public const string AuditEvent = "data_query";

    /// <summary>Longest query text kept in an audit entry.</summary>
    public const int AuditQueryMaxLength = DataExplorerAuditor.TextMaxLength;

    /// <summary>Most names whose case a query has fixed before it runs again (<see cref="DataExplorerProviderOptions.FixNameCase"/>).</summary>
    public const int MaxNameFixes = 5;

    /// <summary>Most statements one request may hold.</summary>
    public const int MaxStatements = DataExplorerStatementChecks.MaxStatements;

    private readonly IDataExplorerRegistry _registry;
    private readonly ILogger<DataExplorerExecutorService> _logger;
    private readonly DataExplorerRateLimiter _rateLimiter;
    private readonly DataExplorerAuditor _auditor;
    private readonly DataExplorerOperations _operations;
    private readonly DataExplorerConfirmationTokens _tokens;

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
        _rateLimiter = rateLimiter ?? new DataExplorerRateLimiter(time);
        _auditor = new DataExplorerAuditor(services, time ?? TimeProvider.System, logger);
        // The shared secret is read on every use: the data explorer plugin's settings may load after this service exists
        _tokens = new DataExplorerConfirmationTokens(() => services?.GetService<DataExplorerConfirmationSecret>()?.Secret(), time);
        Running = new DataExplorerRunningRequests();
        _operations = new DataExplorerOperations(registry, Running, _rateLimiter, _auditor, logger, time ?? TimeProvider.System);
    }

    /// <inheritdoc />
    public DataExplorerRunningRequests Running { get; }

    // ── Structured operations (see DataExplorerOperations) ──────────

    /// <inheritdoc />
    public Task<DataExplorerOperationResult<DataExplorerObjectsPage>> ListObjectsAsync(string source, DataExplorerObjectsRequest request, DataExplorerCaller? caller = null, DataExplorerRunOptions? run = null, CancellationToken cancellationToken = default) =>
        _operations.ListObjectsAsync(source, request, caller, run, cancellationToken);

    /// <inheritdoc />
    public Task<DataExplorerOperationResult<DataExplorerObjectDetails>> DescribeObjectAsync(string source, string objectName, DataExplorerCaller? caller = null, DataExplorerRunOptions? run = null, CancellationToken cancellationToken = default) =>
        _operations.DescribeObjectAsync(source, objectName, caller, run, cancellationToken);

    /// <inheritdoc />
    public Task<DataExplorerOperationResult<DataExplorerBrowseAnswer>> BrowseObjectAsync(string source, DataExplorerBrowseCall request, DataExplorerCaller? caller = null, DataExplorerRunOptions? run = null, CancellationToken cancellationToken = default) =>
        _operations.BrowseObjectAsync(source, request, caller, run, cancellationToken);

    /// <inheritdoc />
    public Task<DataExplorerOperationResult<DataExplorerCountResult>> CountObjectAsync(string source, string objectName, DataExplorerCaller? caller = null, DataExplorerRunOptions? run = null, CancellationToken cancellationToken = default) =>
        _operations.CountObjectAsync(source, objectName, caller, run, cancellationToken);

    /// <inheritdoc />
    public Task<DataExplorerOperationResult<DataExplorerPlan>> ExplainAsync(DataExplorerExplainRequest request, DataExplorerCaller? caller = null, DataExplorerRunOptions? run = null, CancellationToken cancellationToken = default) =>
        _operations.ExplainAsync(request, caller, run, cancellationToken);

    /// <inheritdoc />
    public Task<DataExplorerOperationResult<DataExplorerRelations>> ListRelationsAsync(string source, DataExplorerRelationsCall request, DataExplorerCaller? caller = null, DataExplorerRunOptions? run = null, CancellationToken cancellationToken = default) =>
        _operations.ListRelationsAsync(source, request, caller, run, cancellationToken);

    /// <inheritdoc />
    public Task<DataExplorerOperationResult<DataExplorerAccess>> DescribeAccessAsync(string source, DataExplorerAccessCall request, DataExplorerCaller? caller = null, DataExplorerRunOptions? run = null, CancellationToken cancellationToken = default) =>
        _operations.DescribeAccessAsync(source, request, caller, run, cancellationToken);

    /// <inheritdoc />
    public Task<DataExplorerOperationResult<DataExplorerExportResult>> ExportRowsAsync(DataExplorerExportRequest request, DataExplorerCaller? caller, DataExplorerRunOptions? run, DataExplorerExportSink sink, CancellationToken cancellationToken = default) =>
        _operations.ExportRowsAsync(request, caller, run, sink, cancellationToken);

    // ── Execute ─────────────────────────────────────────────────────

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
                Error = $"Unknown data source: '{request.Source}'",
                ErrorCode = DataExplorerErrorCodes.UnknownSource,
                Rows = [],
            };
        }

        var (provider, sourceOptions) = entry.Value;
        // A trusted caller's limits only tighten the source's own
        var options = DataExplorerStatementChecks.EffectiveOptions(sourceOptions, run);
        var started = System.Diagnostics.Stopwatch.StartNew();
        var origin = run.Origin;

        var missing = DataExplorerPolicy.MissingPermissions(options.RequiredPermissions, caller);
        if (missing.Count > 0)
        {
            return await RefuseAsync(request, options, caller, $"forbidden: missing permission {string.Join(", ", missing)}", DataExplorerErrorCodes.Forbidden, origin);
        }
        if (!run.Trusted && !_rateLimiter.TryAcquire(options, caller))
        {
            var limit = options.RateLimit!;
            return await RefuseAsync(request, options, caller,
                $"Too many queries: at most {limit.MaxQueries} per {limit.WindowSeconds} s", DataExplorerErrorCodes.RateLimited, origin);
        }
        using var ticket = Running.Start(request.RequestId, caller, cancellationToken, options.Name);
        if (ticket.Error != null) return await RefuseAsync(request, options, caller, ticket.Error, DataExplorerErrorCodes.DuplicateRequest, origin);
        return await ExecuteStatementsAsync(request, provider, options, caller, run, ticket.Token, started);
    }

    /// <summary>Everything after the permission, rate limit and running registry steps.</summary>
    private async Task<DataExplorerResult> ExecuteStatementsAsync(
        DataExplorerExecuteRequest request,
        IDataExplorerProvider provider,
        DataExplorerProviderOptions options,
        DataExplorerCaller? caller,
        DataExplorerRunOptions run,
        CancellationToken token,
        System.Diagnostics.Stopwatch started)
    {
        var readOnly = DataExplorerPolicy.IsReadOnly(options);
        var origin = run.Origin;
        // Before the text is split or read in any other way
        if (DataExplorerPolicy.QueryLengthError(request.Query) is { } tooLong)
            return await RefuseAsync(request, options, caller, tooLong, DataExplorerErrorCodes.QueryTooLong, origin);
        // The numeric parameters a client sent as strings (a number a double cannot hold) become exact numerics of the database
        Dictionary<string, object> typed;
        try
        {
            typed = DataExplorerParameterTypes.ExactNumericParameters(request.Parameters, request.ParameterTypes, options.Dialect);
        }
        catch (InvalidParameterException invalid)
        {
            return await RefuseAsync(request, options, caller, invalid.Message, invalid.Code, origin);
        }
        var parts = DataExplorerStatementChecks.StatementsOf(options, request.Query);
        if (parts.Count > MaxStatements)
            return await RefuseAsync(request, options, caller, $"A script holds at most {MaxStatements} statements (this one has {parts.Count})", DataExplorerErrorCodes.NotSupported, origin);
        // A request that holds one statement runs the text as it was written; otherwise each piece runs as split
        List<string> texts;
        if (SelectedStatement(request.Statement) is { } selected)
        {
            if (selected < 0 || selected >= parts.Count)
                return await RefuseAsync(request, options, caller, $"Statement {StatementText(request.Statement)} does not exist: the script has {parts.Count}", DataExplorerErrorCodes.NotSupported, origin);
            texts = [parts.Count == 1 ? request.Query : parts[selected]];
        }
        else if (StatementText(request.Statement) is { } other)
        {
            return await RefuseAsync(request, options, caller, $"Statement {other} does not exist: the script has {parts.Count}", DataExplorerErrorCodes.NotSupported, origin);
        }
        else
        {
            texts = parts.Count == 1 ? [request.Query] : parts;
        }
        if (texts.Count > 1 && !DataExplorerProviderMembers.ExecuteBatch(provider))
            return await RefuseAsync(request, options, caller, "This source runs one statement at a time", DataExplorerErrorCodes.SingleStatement, origin);
        // Every statement passes on its own before any of them runs
        foreach (var text in texts)
        {
            if (DataExplorerStatementChecks.Refusal(options, text, readOnly, provider.ReadOnlyQueries, DataExplorerStatementChecks.ParameterNamesOf(request.Parameters?.Keys)) is { } refusal)
                return await RefuseAsync(request, options, caller, refusal.Error, refusal.ErrorCode, origin);
        }
        var timeoutMs = DataExplorerStatementChecks.TimeoutOf(options, run);
        // A statement that changes data runs only with the token of its own preview (ConfirmWrites and Confirmed no longer count). A
        // trusted in-process call is never asked: the service it goes through only reads.
        if (!run.Trusted && !readOnly)
        {
            var binding = new DataExplorerConfirmationBinding(
                DataExplorerConfirmationTokens.CallerOf(caller), options.Name, texts, request.Parameters ?? [], request.ParameterTypes);
            var asked = await AskConfirmationAsync(request, provider, options, caller, texts, binding, typed, token, timeoutMs, started, origin);
            if (asked != null) return asked;
        }
        return texts.Count == 1
            ? await RunOneAsync(request, provider, options, caller, run, token, timeoutMs, texts[0], started, typed)
            : await RunBatchAsync(request, provider, options, caller, run, token, timeoutMs, texts, started, typed);
    }

    /// <summary>The 0-based statement a request selects; <c>null</c> for <c>"all"</c> or no selection. -1 for an index that is not a whole number from 0 (or is beyond what a script can hold).</summary>
    private static int? SelectedStatement(object? statement)
    {
        switch (statement)
        {
            case null: return null;
            case JsonElement { ValueKind: JsonValueKind.Number } number:
                return number.TryGetDouble(out var d) && double.IsFinite(d) && d >= 0 && d == Math.Floor(d) && d <= int.MaxValue ? (int)d : -1;
            case JsonElement: return null;
            case int i: return i;
            case long l: return l is >= 0 and <= int.MaxValue ? (int)l : -1;
            default: return null;
        }
    }

    /// <summary>The text of a selection that is neither <c>"all"</c> nor a number: <c>null</c> when it is acceptable.</summary>
    private static string? StatementText(object? statement) => statement switch
    {
        null => null,
        JsonElement { ValueKind: JsonValueKind.String } text => text.GetString() == "all" ? null : text.GetString(),
        JsonElement { ValueKind: JsonValueKind.Number } number => number.GetRawText(),
        JsonElement element => element.GetRawText(),
        string text => text == "all" ? null : text,
        _ => statement.ToString(),
    };

    /// <summary>One statement through the provider's <c>ExecuteAsync</c>, with the case fix of a missing name on a read-only source.</summary>
    private async Task<DataExplorerResult> RunOneAsync(
        DataExplorerExecuteRequest request,
        IDataExplorerProvider provider,
        DataExplorerProviderOptions options,
        DataExplorerCaller? caller,
        DataExplorerRunOptions run,
        CancellationToken token,
        int timeoutMs,
        string text,
        System.Diagnostics.Stopwatch started,
        Dictionary<string, object> parameters)
    {
        var readOnly = DataExplorerPolicy.IsReadOnly(options);
        var limit = DataExplorerSets.RowLimitOf(options, run.Trusted);
        // Providers read the limit from the options too
        if (options.MaxRows != limit)
        {
            options = options.Clone();
            options.MaxRows = limit;
        }
        var query = text;
        DataExplorerResult result;
        for (var fixes = 0; ; fixes++)
        {
            if (fixes > 0 && DataExplorerStatementChecks.Refusal(options, query, readOnly, provider.ReadOnlyQueries, DataExplorerStatementChecks.ParameterNamesOf(parameters.Keys)) is { } refusal)
            {
                // The query with a name's case fixed is checked like any other
                return await RefuseAsync(request, options, caller, refusal.Error, refusal.ErrorCode, run.Origin);
            }
            using var guard = new DataExplorerOperationGuard(token, timeoutMs);
            try
            {
                var context = new DataExplorerExecutionContext { Query = query, Parameters = parameters, Options = options, MaxRows = limit };
                // The text can hold personal data and the parameters always do: Information says how big it is, Debug shows the text, nothing shows a value
                _logger.LogInformation("Executing data explorer query on source '{Source}': {Kind}, {Length} characters", request.Source, DataExplorerPolicy.StatementKind(options.Language, query, options.Dialect).ToWireName(), query.Length);
                _logger.LogDebug("Data explorer query text on source '{Source}': {Query}", request.Source, query);
                // Most drivers ignore the token: the run is given up on when it fires
                result = await guard.RaceAsync(provider.ExecuteAsync(context, guard.Token));
                // A provider may answer a failure with the driver's own text
                if (!result.Success && result.Error != null) result.Error = DataExplorerSecrets.Scrub(result.Error);
                result.ExecutionTime = started.ElapsedMilliseconds;
                result.Source = request.Source;
                result.Language = options.Language;
                result.DefaultOutputFormat = options.DefaultOutputFormat;
                if (query != text) result.ExecutedQuery = query;
                if (result.Success)
                {
                    var withheld = FinishResult(result, options, limit, query, DataExplorerStatementChecks.ParameterNamesOf(parameters.Keys));
                    if (withheld != null)
                    {
                        // A masked column came back under another name: withhold the rows
                        _logger.LogWarning("Data explorer result withheld on source '{Source}': {Error}", request.Source, withheld);
                        result = Failure(request.Source, options, withheld, started.ElapsedMilliseconds, DataExplorerErrorCodes.MaskedColumn);
                    }
                    else
                    {
                        result.Messages = [.. result.Messages ?? [], .. DataExplorerSets.MessagesOf(result.Results!, result.ExecutedQuery), .. DataExplorerSets.UnusedParameterMessages(options, query, request.Parameters)];
                        _logger.LogInformation("Data explorer query completed on source '{Source}' in {ElapsedMs}ms, {RowCount} rows", request.Source, result.ExecutionTime, result.RowCount);
                    }
                }
            }
            catch (Exception ex)
            {
                if (guard.Reason is { } reason)
                {
                    if (reason == DataExplorerErrorCodes.Timeout) _logger.LogWarning("Data explorer query timed out on source '{Source}' after {Timeout}ms", request.Source, timeoutMs);
                    result = Failure(request.Source, options, guard.ReasonMessage, started.ElapsedMilliseconds, reason);
                }
                else if (ex is DataExplorerException coded)
                {
                    result = Failure(request.Source, options, coded.Message, started.ElapsedMilliseconds, coded.Code);
                }
                else
                {
                    _logger.LogError("Data explorer query failed on source '{Source}': {Error}", request.Source, DataExplorerSecrets.Scrub(ex.Message));
                    _logger.LogDebug("Data explorer query failure details on source '{Source}': {Failure}", request.Source, QdLogSafe.Failure(ex));
                    result = Failure(request.Source, options, ex.Message, started.ElapsedMilliseconds);
                }
            }
            if (guard.Reason != null) break;
            // A missing table or column that the shown schema has with capitals (providers answer failures in the
            // result or throw them)
            if (result.Success || result.ErrorCode != null || result.Error == null || options.Language != DataExplorerLanguage.Sql) break;
            var schema = await VisibleSchemaAsync(provider, options, token);
            // A read-only query changed nothing, so it runs again with the name's case fixed (one name per run)
            var fixedQuery = readOnly && options.FixNameCase && fixes < MaxNameFixes
                ? DataExplorerPolicy.FixNameCase(query, result.Error, schema, provider.QuoteName)
                : null;
            if (fixedQuery != null)
            {
                _logger.LogDebug("Data explorer query on source '{Source}' runs again as: {Query}", request.Source, fixedQuery);
                query = fixedQuery;
                continue;
            }
            if (DataExplorerPolicy.NameCaseHint(result.Error, schema) is { } hint) result.Error = $"{result.Error.TrimEnd()}\n{hint}";
            break;
        }

        await AuditAsync(request, options, caller, result, started.ElapsedMilliseconds, run.Origin);
        return result;
    }

    /// <summary>
    /// Finishes the sets of one statement's answer in place and fills <c>Results</c>. A provider may answer several sets
    /// from one statement (<c>Results</c> with at least one set: several recordsets of a SQL Server batch, hits and
    /// aggregations of Elasticsearch): those are the sets, each finished like a single one, and the top-level fields
    /// mirror the first. Otherwise the top-level fields are the one set.
    /// </summary>
    /// <returns>The reason the answer is withheld (a masked column came back under another name), or <c>null</c>.</returns>
    private static string? FinishResult(DataExplorerResult result, DataExplorerProviderOptions options, int limit, string query, IReadOnlySet<string>? parameterNames = null)
    {
        if (result.Results is not { Count: > 0 } given)
        {
            var set = DataExplorerSets.SetOfResult(result);
            if (DataExplorerSets.FinishSet(set, options, new DataExplorerSets.FinishOptions(limit, query, true, parameterNames)) is { } withheld) return withheld;
            Mirror(result, set);
            result.Results = [DataExplorerSets.SetOfResult(result)];
            return null;
        }
        for (var i = 0; i < given.Count; i++)
        {
            if (DataExplorerSets.FinishSet(given[i], options, new DataExplorerSets.FinishOptions(limit, query, i == 0, parameterNames)) is { } withheld) return withheld;
        }
        Mirror(result, given[0]);
        result.Results = given;
        return null;
    }

    /// <summary>Makes the top-level fields of a result the fields of a set.</summary>
    private static void Mirror(DataExplorerResult result, DataExplorerResultSet set)
    {
        result.Columns = set.Columns;
        result.Rows = set.Rows;
        result.RowCount = set.RowCount;
        result.Truncated = set.Truncated;
        result.ColumnTypes = set.ColumnTypes;
        if (set.AffectedRows != null) result.AffectedRows = set.AffectedRows;
    }

    /// <summary>
    /// Several statements through the provider's <c>ExecuteBatchAsync</c>, on one connection, stopping at the first failure.
    /// A provider reports a failure by throwing a <see cref="DataExplorerBatchException"/> holding the sets that completed;
    /// the answer then has <c>Success</c> false, the error and those sets. The top-level fields mirror the first set.
    /// </summary>
    private async Task<DataExplorerResult> RunBatchAsync(
        DataExplorerExecuteRequest request,
        IDataExplorerProvider provider,
        DataExplorerProviderOptions options,
        DataExplorerCaller? caller,
        DataExplorerRunOptions run,
        CancellationToken token,
        int timeoutMs,
        List<string> texts,
        System.Diagnostics.Stopwatch started,
        Dictionary<string, object> parameters)
    {
        var limit = DataExplorerSets.RowLimitOf(options, run.Trusted);
        if (options.MaxRows != limit)
        {
            options = options.Clone();
            options.MaxRows = limit;
        }
        using var guard = new DataExplorerOperationGuard(token, timeoutMs);
        DataExplorerResult result;
        try
        {
            List<DataExplorerResultSet> sets;
            string? error = null;
            string? errorCode = null;
            try
            {
                var context = new DataExplorerExecutionContext { Query = request.Query, Parameters = parameters, Options = options, MaxRows = limit };
                _logger.LogInformation("Executing data explorer script on source '{Source}': {Count} statements, {Length} characters", request.Source, texts.Count, request.Query.Length);
                sets = await guard.RaceAsync(provider.ExecuteBatchAsync(context, texts, guard.Token)) ?? [];
            }
            catch (Exception ex)
            {
                if (guard.Reason != null) throw;
                sets = ex is DataExplorerBatchException batch ? batch.Results : [];
                error = DataExplorerSecrets.Scrub(ex.Message);
                if (ex is DataExplorerException { Code: DataExplorerErrorCodes.MissingParameter }) errorCode = DataExplorerErrorCodes.MissingParameter;
            }
            result = Failure(request.Source, options, error ?? string.Empty, started.ElapsedMilliseconds, errorCode);
            for (var i = 0; i < sets.Count; i++)
            {
                var set = sets[i];
                set.Statement ??= i < texts.Count ? texts[i] : null;
                if (DataExplorerSets.FinishSet(set, options, new DataExplorerSets.FinishOptions(limit, i < texts.Count ? texts[i] : null, false, DataExplorerStatementChecks.ParameterNamesOf(parameters.Keys))) is { } withheld)
                {
                    result = Failure(request.Source, options, withheld, started.ElapsedMilliseconds, DataExplorerErrorCodes.MaskedColumn);
                    sets = [];
                    break;
                }
            }
            if (result.ErrorCode != DataExplorerErrorCodes.MaskedColumn)
            {
                // A statement the provider did not report ran no result: it is listed as not run, and the request has not succeeded
                if (guard.Reason == null)
                {
                    var (notRun, firstNotRun) = NotRunSets(texts, sets, error);
                    if (notRun.Count > 0)
                    {
                        error ??= $"Statement {firstNotRun + 1} did not run: the source stopped before it";
                        sets = [.. sets, .. notRun];
                    }
                }
                result.Success = error == null;
                result.Error = error;
                if (sets.Count > 0) Mirror(result, sets[0]);
                result.Results = sets;
                result.Messages = [.. DataExplorerSets.MessagesOf(sets), .. DataExplorerSets.UnusedParameterMessages(options, request.Query, request.Parameters)];
            }
        }
        catch (Exception ex)
        {
            result = guard.Reason is { } reason
                ? Failure(request.Source, options, guard.ReasonMessage, started.ElapsedMilliseconds, reason)
                : Failure(request.Source, options, ex.Message, started.ElapsedMilliseconds);
        }
        await AuditAsync(request, options, caller, result, started.ElapsedMilliseconds, run.Origin);
        return result;
    }

    /// <summary>
    /// The statements of a script that no result set reports (matched by the statement text, as many times as the script holds it):
    /// a result set each, empty, with <c>Error</c>: the first of them carries the provider's failure when there was one (it is the
    /// statement that failed), the others say an earlier statement stopped the script.
    /// </summary>
    private static (List<DataExplorerResultSet> Sets, int First) NotRunSets(List<string> texts, List<DataExplorerResultSet> sets, string? failure)
    {
        var reported = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var set in sets)
        {
            if (set.Statement != null) reported[set.Statement] = reported.GetValueOrDefault(set.Statement) + 1;
        }
        var output = new List<DataExplorerResultSet>();
        var first = -1;
        for (var i = 0; i < texts.Count; i++)
        {
            var left = reported.GetValueOrDefault(texts[i]);
            if (left > 0)
            {
                reported[texts[i]] = left - 1;
                continue;
            }
            var why = failure != null
                ? output.Count == 0 ? failure : "Not run: an earlier statement failed"
                : "Not run: the source stopped before this statement";
            if (first < 0) first = i;
            output.Add(new DataExplorerResultSet { Columns = [], Rows = [], RowCount = 0, Truncated = false, ExecutionTime = 0, Statement = texts[i], Error = why });
        }
        return (output, first);
    }

    // ── Write confirmation ──────────────────────────────────────────

    /// <summary>
    /// When one of the statements changes data: answers <c>confirmation_required</c> with an entry per such statement and
    /// runs nothing but the estimates; <c>null</c> when every statement is a read. An estimate is a count query that passes
    /// the same checks, runs read-only with one row at most, and is left out on any failure. Estimates are not counted
    /// against the rate limit.
    /// </summary>
    private async Task<DataExplorerResult?> AskConfirmationAsync(
        DataExplorerExecuteRequest request,
        IDataExplorerProvider provider,
        DataExplorerProviderOptions options,
        DataExplorerCaller? caller,
        List<string> texts,
        DataExplorerConfirmationBinding binding,
        Dictionary<string, object> parameters,
        CancellationToken token,
        int timeoutMs,
        System.Diagnostics.Stopwatch started,
        string? origin)
    {
        // A text that parses to no write runs nothing (the provider answers its parse error), so nothing is asked about it
        var kinds = texts.Select(t =>
        {
            var kind = DataExplorerPolicy.StatementKind(options.Language, t, options.Dialect);
            return kind != DataExplorerStatementKind.Read && !ChangesData(options.Language, t) ? DataExplorerStatementKind.Read : kind;
        }).ToList();
        if (kinds.All(k => k == DataExplorerStatementKind.Read)) return null;
        // The token of an earlier answer for exactly these statements, parameters, source and caller (spent here)
        if (_tokens.Consume(request.ConfirmationToken, binding)) return null;
        using var guard = new DataExplorerOperationGuard(token, timeoutMs);
        var statements = new List<DataExplorerConfirmationStatement>();
        for (var i = 0; i < texts.Count && guard.Reason == null; i++)
        {
            if (kinds[i] == DataExplorerStatementKind.Read) continue;
            var (obj, estimated) = await EstimateAsync(parameters, provider, options, texts[i], guard);
            statements.Add(new DataExplorerConfirmationStatement { Statement = texts[i], Kind = kinds[i].ToWireName(), Object = obj, EstimatedRows = estimated });
        }
        var result = guard.Reason is { } reason
            ? Failure(request.Source, options, guard.ReasonMessage, started.ElapsedMilliseconds, reason)
            : Failure(request.Source, options, "This request changes data and needs confirmation", started.ElapsedMilliseconds, DataExplorerErrorCodes.ConfirmationRequired);
        if (guard.Reason == null) result.Confirmation = new DataExplorerConfirmation { Statements = statements, Token = _tokens.Issue(binding) };
        await AuditAsync(request, options, caller, result, started.ElapsedMilliseconds, origin);
        return result;
    }

    /// <summary>The object a write names and how many rows it would touch, as far as they can be told (never throws).</summary>
    private async Task<(string? Object, long? EstimatedRows)> EstimateAsync(
        Dictionary<string, object> parameters,
        IDataExplorerProvider provider,
        DataExplorerProviderOptions options,
        string text,
        DataExplorerOperationGuard guard)
    {
        var estimate = DataExplorerPolicy.WriteEstimateQuery(options.Language, text, options.Dialect);
        var named = DataExplorerPolicy.QueryObjects(options.Language, text);
        var obj = estimate?.Object ?? (named is { Count: 1 } ? named[0] : null);
        if (estimate == null) return (obj, null);
        // The count is a query like any other: it must fit the length limit and pass the read-only, object and masked column checks itself
        if (DataExplorerPolicy.QueryLengthError(estimate.CountQuery) != null) return (obj, null);
        if (DataExplorerStatementChecks.Refusal(options, estimate.CountQuery, readOnly: true, parameterNames: DataExplorerStatementChecks.ParameterNamesOf(parameters.Keys)) != null) return (obj, null);
        try
        {
            var countOptions = options.Clone();
            countOptions.ReadOnly = true;
            countOptions.MaxRows = 1;
            var context = new DataExplorerExecutionContext { Query = estimate.CountQuery, Parameters = parameters, Options = countOptions, MaxRows = 1 };
            var counted = await guard.RaceAsync(provider.ExecuteAsync(context, guard.Token));
            if (!counted.Success) return (obj, null);
            var row = counted.Rows is { Count: > 0 } ? counted.Rows[0] : null;
            object? cell = row switch
            {
                System.Collections.IList { Count: > 0 } cells and not byte[] => cells[0],
                System.Collections.IDictionary { Count: > 0 } dictionary => dictionary.Values.Cast<object?>().First(),
                JsonObject { Count: > 0 } node => node.First().Value,
                _ => row,
            };
            var value = DataExplorerValues.Normalize(cell).Value;
            double count = value switch
            {
                long l => l,
                double d => d,
                string s when s.Length > 0 && s.All(char.IsAsciiDigit) && double.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, out var parsed) => parsed,
                _ => double.NaN,
            };
            if (!double.IsFinite(count) || count < 0) return (obj, null);
            // One document at most, whatever the filter matches
            var one = options.Language != DataExplorerLanguage.Sql && TouchesOneDocument(text);
            return (obj, one ? Math.Min((long)Math.Floor(count), 1) : (long)Math.Floor(count));
        }
        catch
        {
            // No estimate: the confirmation is asked without a count
            return (obj, null);
        }
    }

    /// <summary>
    /// Whether a statement that is not a plain read can change data, as far as its language says: a Mongo text that does not parse, a
    /// Redis command no writable source runs and an Elasticsearch request without a write verb run nothing, because the provider
    /// answers their parse or refusal error before it sends anything. Any other language, and every SQL text, is asked about (SQL goes
    /// to the database as written).
    /// </summary>
    private static bool ChangesData(DataExplorerLanguage language, string text)
    {
        switch (language)
        {
            case DataExplorerLanguage.Shell:
            case DataExplorerLanguage.Json:
                return !MongoQueryParser.Parse(text).IsError;
            case DataExplorerLanguage.Redis:
            {
                var words = RedisWords.Of(text);
                return words.Count > 0 && RedisPolicy.Write.Contains(JsText.ToUpper(words[0]));
            }
            case DataExplorerLanguage.Elasticsearch:
            {
                var words = text.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                return words.Length >= 2 && JsText.ToUpper(words[0]) is "POST" or "PUT" or "DELETE" or "PATCH";
            }
            default:
                return true;
        }
    }

    private static bool TouchesOneDocument(string text) =>
        MongoQueryParser.Parse(text).Query is MongoCallQuery { Operation: "updateOne" or "deleteOne" or "replaceOne" };

    // ── Helpers ─────────────────────────────────────────────────────

    /// <summary>The source's schema as its callers see it, or <c>null</c> when the provider cannot give one.</summary>
    private async Task<DataExplorerSchemaResult?> VisibleSchemaAsync(IDataExplorerProvider provider, DataExplorerProviderOptions options, CancellationToken cancellationToken)
    {
        try
        {
            return await DataExplorerStatementChecks.SchemaOfAsync(provider, options, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogDebug("No schema for the name hint on source '{Source}': {Failure}", options.Name, QdLogSafe.Failure(ex));
            return null;
        }
    }

    private async Task<DataExplorerResult> RefuseAsync(
        DataExplorerExecuteRequest request,
        DataExplorerProviderOptions options,
        DataExplorerCaller? caller,
        string error,
        string? errorCode,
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
            Rows = [],
            Error = DataExplorerSecrets.Scrub(error),
            ErrorCode = errorCode,
        };

    /// <summary>Writes the <c>data_query</c> audit entry when the source audits and the server keeps an audit log.</summary>
    private Task AuditAsync(
        DataExplorerExecuteRequest request,
        DataExplorerProviderOptions options,
        DataExplorerCaller? caller,
        DataExplorerResult result,
        long durationMs,
        string? origin = null)
    {
        var properties = new Dictionary<string, object?>
        {
            ["source"] = options.Name,
            ["query"] = DataExplorerAuditor.Truncate(request.Query),
            ["success"] = result.Success,
            ["rowCount"] = result.RowCount,
        };
        if (result.Error != null) properties["error"] = result.Error;
        if (result.ExecutedQuery != null) properties["executedQuery"] = DataExplorerAuditor.Truncate(result.ExecutedQuery);
        return _auditor.LogAsync(AuditEvent, options, caller, properties, durationMs, origin);
    }
}

/// <summary>Builds the <see cref="DataExplorerCaller"/> of a request from the server's authentication.</summary>
public static class DataExplorerCallers
{
    /// <summary>
    /// The caller of an HTTP request (or an MCP call): the signed-in user, the client address, and the permission
    /// check only when the server is protected (<see cref="QdServerOptions.RequireAuthentication"/>).
    /// </summary>
    /// <param name="http">The request, when there is one.</param>
    /// <param name="principal">The signed-in user (read from <paramref name="http"/> when <c>null</c>).</param>
    /// <param name="services">Where <see cref="QdServerOptions"/> is resolved (the request's services when <c>null</c>).</param>
    public static DataExplorerCaller From(HttpContext? http, QdPrincipal? principal = null, IServiceProvider? services = null)
    {
        principal ??= http.GetQdPrincipal();
        services ??= http?.RequestServices;
        var protectedServer = services?.GetService<QdServerOptions>()?.RequireAuthentication == true;
        return new DataExplorerCaller
        {
            UserId = principal?.UserId,
            UserName = principal?.UserName,
            SessionId = principal?.SessionId,
            TokenId = principal?.TokenId,
            RemoteAddress = http?.Connection.RemoteIpAddress?.ToString(),
            HasPermission = protectedServer
                ? principal != null ? principal.Can : _ => false
                : null,
        };
    }
}
