using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.DataExplorer;

namespace Qodalis.Server.Plugin.Reports;

/// <summary>What a source offers a report builder.</summary>
public sealed class ReportSourceCapabilities
{
    public bool Query { get; set; }
    public bool Builder { get; set; }
    public bool Schema { get; set; }
    public bool Parameters { get; set; }
    /// <summary>A source (a code handler) may declare the parameters it understands, offered to the report in the builder.</summary>
    public List<ReportParameter>? Params { get; set; }
}

public sealed class ReportSourceInfo
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string? Description { get; set; }
    /// <summary>The query language for the editor: <c>sql</c>, <c>json</c>, <c>mongo</c>, <c>promql</c>, ...</summary>
    public string? Language { get; set; }
    /// <summary>For SQL: <c>postgres</c>, <c>mssql</c>, <c>mysql</c> or <c>sqlite</c>.</summary>
    public string? Dialect { get; set; }
    public ReportSourceCapabilities Capabilities { get; set; } = new();
}

/// <summary>A compiled builder model: the query text in the provider's language, its language and its named parameters.</summary>
public sealed class CompiledReportQuery
{
    public string Query { get; set; } = "";
    public string Language { get; set; } = "sql";
    public Dictionary<string, object?> Parameters { get; set; } = [];
}

public sealed class ReportDataRequest
{
    public string Source { get; init; } = "";
    public string? Query { get; init; }
    public ReportQueryModel? Model { get; init; }
    public JsonNode? Options { get; init; }

    /// <summary>Every report parameter (a dateRange as <c>key_from</c>/<c>key_to</c>) plus the dataset's <c>params</c> mappings.</summary>
    public IReadOnlyDictionary<string, object?> Parameters { get; init; } = new Dictionary<string, object?>();

    /// <summary>The resolved report parameters (<see cref="ReportRange"/> objects), for providers that prefer them.</summary>
    public IReadOnlyDictionary<string, object?> Resolved { get; init; } = new Dictionary<string, object?>();

    public int MaxRows { get; init; }
    public int TimeoutMs { get; init; }
    public CancellationToken Signal { get; init; }
    public string TimeZone { get; init; } = "UTC";
    public string? User { get; init; }
    public ReportsCaller? Caller { get; init; }
    public IServiceProvider? Services { get; init; }
    public string Origin => "reports";
}

/// <summary>Every dataset reads through a data provider (contract section 5a): the plugin knows no data source itself.</summary>
public interface IReportDataProvider
{
    /// <summary><c>^[a-z0-9][a-z0-9._-]{0,63}$</c>: <c>data-explorer</c>, <c>code</c>, <c>http</c>, ...</summary>
    string Id { get; }

    /// <summary>Shown in the Console's source picker.</summary>
    string Title { get; }

    /// <summary>The sources this caller may use (writing reports), or all of them (<paramref name="caller"/> null: the plugin's own access).</summary>
    Task<IReadOnlyList<ReportSourceInfo>> SourcesAsync(ReportsCaller? caller, CancellationToken cancellationToken);

    Task<SourceSchema?> SchemaAsync(string source, ReportsCaller? caller, CancellationToken cancellationToken) => Task.FromResult<SourceSchema?>(null);

    /// <summary>Compiles a builder model (null: the provider has no builder). <c>lenient</c>: a missing parameter binds null.</summary>
    Task<CompiledReportQuery?> CompileAsync(string source, ReportQueryModel model, IReadOnlyDictionary<string, object?> parameters, bool lenient, int maxRows, CancellationToken cancellationToken) => Task.FromResult<CompiledReportQuery?>(null);

    /// <summary>Provider-specific checks of a dataset's query and options; throws <see cref="ReportException"/>.</summary>
    void Validate(ReportDataset dataset, ReportsCaller? caller)
    {
    }

    /// <summary>Whether this caller may write a report on this source (<c>source_forbidden</c> otherwise).</summary>
    bool CanUse(ReportsCaller caller, string source);

    Task<ExecutedDataset> ExecuteAsync(ReportDataRequest request);
}

/// <summary>Reads data through the data explorer service (<c>origin: reports</c>, the plugin's own access): every data explorer source.</summary>
public sealed class DataExplorerReportProvider(Func<IQdDataExplorerService?> explorer) : IReportDataProvider
{
    public const string ProviderId = "data-explorer";

    public string Id => ProviderId;
    public string Title => "Data explorer";

    private IQdDataExplorerService Require() => explorer() ?? throw ReportException.Of("source_forbidden", "the data explorer is not available on this server");

    private static string LanguageOf(DataExplorerLanguage language) => language.ToString().ToLowerInvariant();
    private static string? DialectOf(DataExplorerDialect? dialect) => dialect?.ToString().ToLowerInvariant();

    public Task<IReadOnlyList<ReportSourceInfo>> SourcesAsync(ReportsCaller? caller, CancellationToken cancellationToken)
    {
        var de = explorer();
        if (de == null) return Task.FromResult<IReadOnlyList<ReportSourceInfo>>([]);
        var list = de.Sources().Where(s => caller == null || de.CanQuery(caller.Explorer, s.Name)).Select(s => new ReportSourceInfo
        {
            Id = s.Name,
            Title = s.Name,
            Description = string.IsNullOrEmpty(s.Description) ? null : s.Description,
            Language = LanguageOf(s.Language),
            Dialect = DialectOf(s.Dialect),
            Capabilities = new ReportSourceCapabilities { Query = true, Builder = s.Dialect != null, Schema = true, Parameters = s.Language == DataExplorerLanguage.Sql },
        }).ToList();
        return Task.FromResult<IReadOnlyList<ReportSourceInfo>>(list);
    }

    public async Task<SourceSchema?> SchemaAsync(string source, ReportsCaller? caller, CancellationToken cancellationToken)
    {
        var de = Require();
        if (!de.Sources().Any(s => s.Name == source)) throw new ReportException(404, "unknown_source", $"unknown source \"{source}\"");
        if (caller != null && !de.CanQuery(caller.Explorer, source)) throw ReportException.Of("source_forbidden", $"you may not query the source \"{source}\"", ("source", source));
        return ToSchema(await de.SchemaAsync(source, cancellationToken));
    }

    /// <summary>A data explorer schema as the compiler needs it.</summary>
    public static SourceSchema ToSchema(DataExplorerSchemaResult result) => new()
    {
        Tables = result.Tables.Select(t => new SourceTable { Name = t.Name, Columns = t.Columns.Select(c => new SourceColumn { Name = c.Name, Type = c.Type }).ToList() }).ToList(),
    };

    public async Task<CompiledReportQuery?> CompileAsync(string source, ReportQueryModel model, IReadOnlyDictionary<string, object?> parameters, bool lenient, int maxRows, CancellationToken cancellationToken)
    {
        var de = Require();
        var info = de.Sources().FirstOrDefault(s => s.Name == source) ?? throw new ReportException(404, "unknown_source", $"unknown source \"{source}\"");
        if (info.Dialect == null) return null;
        var schema = ToSchema(await de.SchemaAsync(source, cancellationToken));
        var compiled = ReportsQueryBuilder.Compile(model, DialectOf(info.Dialect)!, schema, parameters, new CompileOptions { MaxRows = maxRows, Lenient = lenient });
        return new CompiledReportQuery { Query = compiled.Sql, Language = "sql", Parameters = compiled.Parameters };
    }

    public bool CanUse(ReportsCaller caller, string source)
    {
        var de = explorer();
        return de != null && de.CanQuery(caller.Explorer, source);
    }

    /// <summary>Maps a data explorer refusal or failure to a report error (the dataset's <c>error.code</c>).</summary>
    public static ReportException ExplorerError(string? code, string message) => code switch
    {
        "forbidden" or "object_not_allowed" or "masked_column" => ReportException.Of("source_forbidden", message),
        "missing_parameter" => new ReportException(400, "missing_parameter", message),
        "unknown_source" => new ReportException(404, "unknown_source", message),
        "read_only" => new ReportException(400, "read_only", message),
        "rate_limited" => new ReportException(429, "rate_limited", message),
        _ => message.Contains("parameter", StringComparison.OrdinalIgnoreCase) && (message.Contains("support", StringComparison.OrdinalIgnoreCase) || message.Contains("bind", StringComparison.OrdinalIgnoreCase))
            ? ReportException.Of("parameters_unsupported", message)
            : ReportException.Of("dataset_failed", message),
    };

    public async Task<ExecutedDataset> ExecuteAsync(ReportDataRequest request)
    {
        var de = Require();
        string query;
        Dictionary<string, object?> parameters;
        if (request.Model != null)
        {
            var compiled = await CompileAsync(request.Source, request.Model, request.Resolved, false, request.MaxRows, request.Signal)
                ?? throw ReportException.Of("builder_unsupported", $"the source \"{request.Source}\" has no known SQL dialect, so it cannot be used with the visual builder");
            query = compiled.Query;
            parameters = compiled.Parameters;
        }
        else
        {
            query = request.Query ?? throw ReportException.Of("invalid_definition", "the dataset has no query", ("path", "source.query"));
            parameters = [];
            foreach (var name in SqlNames.ParameterNames(query))
                if (request.Parameters.TryGetValue(name, out var v)) parameters[name] = v;
        }
        var result = await de.ExecuteAsync(new QdDataExplorerRequest
        {
            Source = request.Source,
            Query = query,
            Parameters = parameters.Count > 0 ? parameters.ToDictionary(p => p.Key, p => p.Value!) : null,
            MaxRows = request.MaxRows,
            TimeoutMs = Math.Max(1, request.TimeoutMs),
            Origin = request.Origin,
        }, request.Signal);
        if (!result.Success) throw ExplorerError(result.ErrorCode, result.Error ?? "the query failed");
        return Rows(result);
    }

    private static ExecutedDataset Rows(DataExplorerResult result)
    {
        var columns = result.Columns?.Select(c => new ReportColumn { Key = c, Type = "" }).ToList();
        var rows = result.Rows ?? [];
        // SQL sources answer arrays of cells; others (documents) objects
        if (rows.Count > 0 && rows[0] is not object?[] && rows[0] is System.Collections.IDictionary or IReadOnlyDictionary<string, object?>)
        {
            return new ExecutedDataset
            {
                Columns = columns is { Count: > 0 } ? columns : null,
                ObjectRows = rows.Select(r => (IReadOnlyDictionary<string, object?>)(r is IReadOnlyDictionary<string, object?> d ? d : ((System.Collections.IDictionary)r).Cast<System.Collections.DictionaryEntry>().ToDictionary(e => e.Key.ToString()!, e => e.Value))).ToList(),
                Truncated = result.Truncated,
            };
        }
        return new ExecutedDataset { Columns = columns, Rows = rows.Select(r => r as object?[] ?? [r]).ToList(), Truncated = result.Truncated };
    }
}

/// <summary>The handlers registered with <c>AddDataSource(id, handler, info?)</c>: no query, no builder, <c>reports:admin</c> to use one in a report.</summary>
public sealed class CodeReportProvider : IReportDataProvider
{
    public const string ProviderId = "code";
    private readonly Dictionary<string, (ReportDataSourceHandler Handler, ReportSourceInfo Info)> _handlers = [];

    public string Id => ProviderId;
    public string Title => "Code";

    public void Add(string id, ReportDataSourceHandler handler, ReportSourceInfo? info = null)
    {
        if (string.IsNullOrEmpty(id)) throw new ArgumentException("a data source needs an id", nameof(id));
        var i = info ?? new ReportSourceInfo();
        i.Id = id;
        if (string.IsNullOrEmpty(i.Title)) i.Title = id;
        i.Capabilities.Parameters = true;
        lock (_handlers) _handlers[id] = (handler, i);
    }

    public Task<IReadOnlyList<ReportSourceInfo>> SourcesAsync(ReportsCaller? caller, CancellationToken cancellationToken)
    {
        if (caller != null && !caller.Can(ReportsPermissions.Admin)) return Task.FromResult<IReadOnlyList<ReportSourceInfo>>([]);
        lock (_handlers) return Task.FromResult<IReadOnlyList<ReportSourceInfo>>(_handlers.Values.Select(h => h.Info).ToList());
    }

    public bool CanUse(ReportsCaller caller, string source) => caller.Can(ReportsPermissions.Admin);

    public void Validate(ReportDataset dataset, ReportsCaller? caller)
    {
        if (dataset.Source.Query != null) throw ReportException.Of("query_unsupported", "a code source takes no query", ("dataset", dataset.Id));
        if (dataset.Source.Model != null) throw ReportException.Of("builder_unsupported", "a code source takes no visual builder model", ("dataset", dataset.Id));
    }

    public async Task<ExecutedDataset> ExecuteAsync(ReportDataRequest request)
    {
        (ReportDataSourceHandler Handler, ReportSourceInfo Info) found;
        lock (_handlers)
        {
            if (!_handlers.TryGetValue(request.Source, out found)) throw new ReportException(404, "unknown_source", $"the data source \"{request.Source}\" is not registered");
        }
        return await found.Handler(request.Resolved, new ReportHandlerContext
        {
            User = request.User, Signal = request.Signal, MaxRows = request.MaxRows, TimeZone = request.TimeZone, Services = request.Services,
        });
    }
}

/// <summary>The <c>@name</c> parameters a SQL text uses (outside quotes, quoted identifiers and comments; <c>@@</c> variables are not parameters).</summary>
public static class SqlNames
{
    public static List<string> ParameterNames(string sql)
    {
        var names = new List<string>();
        var n = sql.Length;
        var i = 0;
        static bool IsWord(char c) => char.IsAsciiLetterOrDigit(c) || c == '_';
        while (i < n)
        {
            var c = sql[i];
            var next = i + 1 < n ? sql[i + 1] : '\0';
            if (c == '-' && next == '-')
            {
                while (i < n && sql[i] != '\n') i++;
            }
            else if (c == '/' && next == '*')
            {
                var end = sql.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? n : end + 2;
            }
            else if (c is '\'' or '"' or '`')
            {
                i++;
                while (i < n)
                {
                    if (sql[i] == c)
                    {
                        if (i + 1 < n && sql[i + 1] == c) i += 2;
                        else break;
                    }
                    else if (sql[i] == '\\' && c != '"' && c != '`') i += 2;
                    else i++;
                }
                i++;
            }
            else if (c == '[')
            {
                var end = sql.IndexOf(']', i + 1);
                i = end < 0 ? n : end + 1;
            }
            else if (c == '$' && DollarTag(sql, i) is { } tag)
            {
                var end = sql.IndexOf(tag, i + tag.Length, StringComparison.Ordinal);
                i = end < 0 ? n : end + tag.Length;
            }
            else if (c == '@')
            {
                if (next == '@')
                {
                    i += 2;
                    while (i < n && IsWord(sql[i])) i++;
                }
                else
                {
                    var j = i + 1;
                    while (j < n && IsWord(sql[j])) j++;
                    if (j > i + 1 && (char.IsAsciiLetter(sql[i + 1]) || sql[i + 1] == '_') && !names.Contains(sql[(i + 1)..j])) names.Add(sql[(i + 1)..j]);
                    i = j;
                }
            }
            else i++;
        }
        return names;
    }

    private static string? DollarTag(string sql, int i)
    {
        var j = i + 1;
        while (j < sql.Length && j - i < 40 && (char.IsAsciiLetter(sql[j]) || sql[j] == '_')) j++;
        return j < sql.Length && sql[j] == '$' ? sql[i..(j + 1)] : null;
    }
}
