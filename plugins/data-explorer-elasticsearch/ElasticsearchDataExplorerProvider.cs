using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.DataExplorer;
using static Qodalis.Server.Plugin.DataExplorer.Elasticsearch.ElasticsearchSupport;

namespace Qodalis.Server.Plugin.DataExplorer.Elasticsearch;

/// <summary>
/// Data explorer provider for Elasticsearch clusters over the REST API. Queries are <c>VERB /path</c> followed by an optional JSON
/// body; the workbench operations list the indices, describe them from their mapping, browse and count them, and explain a search.
/// Every request carries the caller's token (closing the connection makes the cluster stop the search) and the source's timeout; a
/// <c>_search</c> the user wrote gets the row cap as its <c>size</c> and the timeout as its <c>timeout</c>, so the cluster stops too.
/// Integers beyond 2^53 reach the client as text.
/// </summary>
public class ElasticsearchDataExplorerProvider : IDataExplorerProvider
{
    private const int DefaultPageSize = 50;
    private const int DefaultExportRows = 100000;

    /// <summary>Hits handed to the receiver at a time by an export.</summary>
    private const int ExportChunk = 500;

    /// <summary>The columns <c>_cat/indices</c> is asked for.</summary>
    private const string CatColumns = "index,health,status,docs.count,store.size,pri,rep";

    /// <summary>What a page past 10,000 documents says.</summary>
    internal const string WindowMessage = "Elasticsearch pages stop at 10,000 documents. Write a query with a filter or use search_after.";

    private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>The text of every answer, by the value parsed from it: the engine's own text is the <c>response</c> cell of an answer that is no table.</summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<JsonNode, string> AnswerText = new();

    private readonly HttpClient _httpClient;

    /// <summary>
    /// Initializes a new instance of the <see cref="ElasticsearchDataExplorerProvider"/> class.
    /// </summary>
    /// <param name="node">The Elasticsearch node URL (e.g., <c>http://localhost:9200</c>, or <c>https://user:password@host:9200</c>).</param>
    public ElasticsearchDataExplorerProvider(string node)
        : this(node, new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
    {
    }

    /// <summary>
    /// Initializes a new instance over a connection's fields: the node URL and, when set, the user name and password (HTTP Basic) or the API key (<c>ApiKey</c>); the API key wins.
    /// Credentials in the URL itself keep working.
    /// </summary>
    /// <param name="node">The Elasticsearch node URL.</param>
    /// <param name="username">The user name, or empty.</param>
    /// <param name="password">The password, or empty.</param>
    /// <param name="apiKey">The API key, or empty.</param>
    public ElasticsearchDataExplorerProvider(string node, string? username, string? password, string? apiKey)
        : this(node)
    {
        if (!string.IsNullOrEmpty(apiKey)) _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("ApiKey", apiKey);
        else if (!string.IsNullOrEmpty(username))
            _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}")));
    }

    /// <summary>Creates the provider over a given HTTP handler (a test double).</summary>
    internal ElasticsearchDataExplorerProvider(string node, HttpMessageHandler handler)
    {
        var uri = new Uri(node.TrimEnd('/') + "/");
        _httpClient = new HttpClient(handler)
        {
            BaseAddress = new UriBuilder(uri) { UserName = string.Empty, Password = string.Empty }.Uri,
            Timeout = Timeout.InfiniteTimeSpan,
            // An answer is read whole: more than 64 MiB is refused, not buffered
            MaxResponseContentBufferSize = 64L * 1024 * 1024,
        };
        _httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            var credentials = Uri.UnescapeDataString(uri.UserInfo);
            _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(credentials)));
        }
    }

    /// <inheritdoc />
    public DataExplorerCapabilityHints? Capabilities => new()
    {
        Browse = DataExplorerBrowseMode.Page,
        BrowseSort = true,
        Cancel = DataExplorerCancelMode.Request,
        Parameters = false,
    };

    // ── Requests ────────────────────────────────────────────────────

    /// <summary>
    /// One request to the cluster, bound by the caller's token and the source's timeout (after which the request is closed, which makes the
    /// cluster stop it). The answer is the parsed JSON (big integers as text), or <c>null</c> for an empty one.
    /// </summary>
    private async Task<JsonNode?> RequestAsync(
        string method,
        string path,
        JsonNode? body,
        IReadOnlyDictionary<string, string>? querystring,
        DataExplorerProviderOptions options,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var url = new StringBuilder("./" + (path.StartsWith('/') ? path[1..] : path));
        var first = !path.Contains('?');
        foreach (var (name, value) in querystring ?? new Dictionary<string, string>())
        {
            url.Append(first ? '?' : '&').Append(Uri.EscapeDataString(name)).Append('=').Append(Uri.EscapeDataString(value));
            first = false;
        }
        using var request = new HttpRequestMessage(new HttpMethod(method), new Uri(url.ToString(), UriKind.Relative));
        // A big integer of an earlier answer (a sort value sent back) carries its mark: it goes as the digits in a string, which the engine coerces
        if (body != null) request.Content = new StringContent(ElasticsearchSupport.AnyMarkEscaped.Replace(body.ToJsonString(), string.Empty), Encoding.UTF8, "application/json");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (options.Timeout > 0) timeout.CancelAfter(options.Timeout);
        string text;
        HttpStatusCode status;
        try
        {
            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token);
            status = response.StatusCode;
            text = await response.Content.ReadAsStringAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            throw new DataExplorerException($"Query timed out after {options.Timeout}ms", DataExplorerErrorCodes.Timeout);
        }

        JsonNode? answer = null;
        if (!string.IsNullOrWhiteSpace(text))
        {
            try
            {
                answer = ParseJsonKeepingBigIntegers(text, marked: true);
                if (answer != null) AnswerText.AddOrUpdate(answer, text);
            }
            catch (JsonException) when ((int)status >= 400)
            {
                throw new ElasticsearchEngineException((int)status, $"Elasticsearch answered {(int)status}: {text.Trim()}");
            }
        }
        if ((int)status >= 400) throw new ElasticsearchEngineException((int)status, EngineMessage((int)status, answer, "request failed"));
        return answer;
    }

    private static DataExplorerResult Failure(DataExplorerExecutionContext context, Stopwatch started, string error) => new()
    {
        Success = false,
        Source = context.Options.Name,
        Language = context.Options.Language,
        DefaultOutputFormat = context.Options.DefaultOutputFormat,
        ExecutionTime = started.ElapsedMilliseconds,
        Columns = null,
        Rows = [],
        RowCount = 0,
        Truncated = false,
        Error = DataExplorerSecrets.Scrub(error),
    };

    // ── Execute ─────────────────────────────────────────────────────

    /// <inheritdoc />
    public async Task<DataExplorerResult> ExecuteAsync(DataExplorerExecutionContext context, CancellationToken cancellationToken = default)
    {
        var started = Stopwatch.StartNew();
        try
        {
            return await ExecuteQueryAsync(context, started, cancellationToken);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or DataExplorerException))
        {
            return Failure(context, started, ex.Message);
        }
    }

    private async Task<DataExplorerResult> ExecuteQueryAsync(DataExplorerExecutionContext context, Stopwatch started, CancellationToken cancellationToken)
    {
        var parsed = ParseRequest(context.Query);
        var path = parsed.Path;
        var querystring = new Dictionary<string, string>(parsed.Querystring, StringComparer.Ordinal);
        var body = parsed.Body;
        var maxRows = context.MaxRows > 0 ? context.MaxRows : context.Options.MaxRows;

        if (IsCatPath(path)) querystring["format"] = "json";

        int? requested = null;
        if (IsPlainSearchPath(path) && (body == null || body is JsonObject))
        {
            var obj = body as JsonObject;
            var hasSize = obj?.ContainsKey("size") == true || querystring.ContainsKey("size");
            var hasTimeout = obj?.ContainsKey("timeout") == true || querystring.ContainsKey("timeout");
            var patch = new Dictionary<string, JsonNode>();
            if (!hasSize && maxRows > 0) patch["size"] = JsonValue.Create(Math.Min(maxRows + 1, MaxResultWindow))!;
            if (!hasTimeout && context.Options.Timeout > 0) patch["timeout"] = JsonValue.Create($"{context.Options.Timeout}ms")!;
            if (obj != null)
            {
                foreach (var (name, value) in patch) obj[name] = value;
            }
            else
            {
                foreach (var (name, value) in patch) querystring[name] = value.ToString();
            }
            var size = obj?["size"] is { } inBody ? inBody.ToString() : querystring.GetValueOrDefault("size");
            // Any number a client writes (5000, 5000.0, 5e3) counts, as in the Node provider (Number(size)); one that is not a number is the cluster's to refuse
            requested = size != null && double.TryParse(size, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var number) && double.IsFinite(number)
                ? (int)Math.Clamp(Math.Floor(number), int.MinValue, int.MaxValue)
                : null;
            // An explicit size above the row cap plus one is lowered to it: the cluster never builds more than the server keeps
            if (maxRows > 0 && requested is { } asked && asked > Math.Min(maxRows + 1, MaxResultWindow))
            {
                var lowered = Math.Min(maxRows + 1, MaxResultWindow);
                if (obj?["size"] != null) obj["size"] = JsonValue.Create(lowered);
                else querystring["size"] = lowered.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
        }

        var response = await RequestAsync(parsed.Method, path, body, querystring, context.Options, cancellationToken);
        return MapResponse(context, started, path, response, maxRows, requested);
    }

    private DataExplorerResult MapResponse(DataExplorerExecutionContext context, Stopwatch started, string path, JsonNode? response, int maxRows, int? requested)
    {
        DataExplorerResult Done(List<string>? columns, List<object> rows, bool truncated = false) => new()
        {
            Success = true,
            Source = context.Options.Name,
            Language = context.Options.Language,
            DefaultOutputFormat = context.Options.DefaultOutputFormat,
            ExecutionTime = started.ElapsedMilliseconds,
            Columns = columns,
            Rows = rows,
            RowCount = rows.Count,
            Truncated = truncated,
        };

        // _search responses: flatten hits.hits[]: _id, _index, _score, then the _source keys
        if (IsSearchPath(path))
        {
            var data = response as JsonObject;
            var hits = (data?["hits"]?["hits"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
            var aggregations = data?["aggregations"] is not null;

            // Aggregations without hits (size 0) have no rows: the whole response is the answer
            if (hits.Count == 0 && aggregations) return Generic(context, started, response);

            var total = data?["hits"]?["total"];
            long? totalValue = total is JsonObject t ? t["value"]?.GetValue<long>() : total is JsonValue v && v.TryGetValue<long>(out var n) ? n : null;
            var relation = (total as JsonObject)?["relation"]?.GetValue<string>();
            var truncated = requested != 0 && (relation == "gte" || (totalValue != null && hits.Count < totalValue));
            IReadOnlyList<JsonObject> kept = hits;
            if (maxRows > 0 && hits.Count > maxRows)
            {
                kept = hits.Take(maxRows).ToList();
                truncated = true;
            }
            var (columns, rows) = HitsToTable(kept);
            var result = Done(columns, rows.Select(r => (object)r).ToList(), truncated);
            if (!aggregations) return result;
            // Hits and aggregations are two result sets: the hits, then one row per top-level aggregation
            var entries = ((JsonObject)data!["aggregations"]!).Select(p => (object)new object?[] { p.Key, ToPlain(p.Value) }).ToList();
            result.Results =
            [
                new DataExplorerResultSet { Columns = columns, Rows = result.Rows!, RowCount = result.RowCount, Truncated = truncated, Statement = "hits" },
                new DataExplorerResultSet { Columns = ["aggregation", "value"], Rows = entries, RowCount = entries.Count, Statement = "aggregations" },
            ];
            return result;
        }

        // _cat responses: already forced to JSON, should be an array of objects
        if (IsCatPath(path))
        {
            if (response is not JsonArray records || records.Count == 0) return Done([], []);
            var columns = (records[0] as JsonObject)?.Select(p => p.Key).ToList() ?? [];
            var rows = records.OfType<JsonObject>().Select(record => (object)columns.Select(column => ToPlain(record[column])).ToArray()).ToList();
            return Done(columns, rows);
        }

        return Generic(context, started, response);
    }

    /// <summary>Any other response: the JSON as the one cell of a <c>response</c> column.</summary>
    private static DataExplorerResult Generic(DataExplorerExecutionContext context, Stopwatch started, JsonNode? response) => new()
    {
        Success = true,
        Source = context.Options.Name,
        Language = context.Options.Language,
        DefaultOutputFormat = context.Options.DefaultOutputFormat,
        ExecutionTime = started.ElapsedMilliseconds,
        Columns = ["response"],
        Rows = [new object?[] { response == null ? "null" : AnswerText.TryGetValue(response, out var engineText) ? engineText : response.ToJsonString(Pretty) }],
        RowCount = 1,
        Truncated = false,
    };

    // ── Schema ──────────────────────────────────────────────────────

    /// <inheritdoc />
    public async Task<DataExplorerSchemaResult?> GetSchemaAsync(DataExplorerProviderOptions options, CancellationToken cancellationToken = default)
    {
        var indices = await RequestAsync("GET", "/_cat/indices", null, new Dictionary<string, string> { ["format"] = "json" }, options, cancellationToken) as JsonArray ?? [];
        var tables = new List<DataExplorerSchemaTable>();
        foreach (var record in indices.OfType<JsonObject>())
        {
            var indexName = record["index"]?.GetValue<string>();
            if (string.IsNullOrEmpty(indexName) || indexName.StartsWith('.')) continue;
            var idColumn = new DataExplorerSchemaColumn { Name = "_id", Type = "keyword", Nullable = false, PrimaryKey = true };
            try
            {
                var mapping = await RequestAsync("GET", $"/{Uri.EscapeDataString(indexName)}/_mapping", null, null, options, cancellationToken);
                var columns = FlattenMapping(PropertiesOf(mapping, indexName)).Select(f => new DataExplorerSchemaColumn { Name = f.Name, Type = f.Type, Nullable = true, PrimaryKey = false });
                tables.Add(new DataExplorerSchemaTable { Name = indexName, Type = "index", Columns = [idColumn, .. columns] });
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                tables.Add(new DataExplorerSchemaTable { Name = indexName, Type = "index", Columns = [idColumn] });
            }
        }
        return new DataExplorerSchemaResult { Source = options.Name, Tables = tables };
    }

    // ── Access ──────────────────────────────────────────────────────

    /// <summary>
    /// The account: <c>GET /_security/_authenticate</c> (user, roles) and <c>POST /_security/user/_has_privileges</c> for the listed
    /// indices and a few cluster privileges, and the version from <c>GET /</c>. A cluster without security (the endpoint does not exist)
    /// is <c>(security disabled)</c> with every right. A call that fails becomes <c>unknown</c> and a note.
    /// </summary>
    public async Task<DataExplorerAccessResult?> DescribeAccessAsync(DataExplorerAccessRequest request, DataExplorerOperationContext context, CancellationToken cancellationToken = default)
    {
        var indices = (await request.Objects()).Select(o => o.Name).ToList();
        var notes = new List<string>();
        var securityDisabled = false;
        var user = await DataExplorerAccessHelpers.AttemptAccessAsync(notes, "the account", cancellationToken, async () =>
        {
            try
            {
                return await RequestAsync("GET", "/_security/_authenticate", null, null, context.Options, cancellationToken) as JsonObject;
            }
            catch (ElasticsearchEngineException ex) when (ElasticsearchAccess.SecurityDisabledStatus(ex.Status))
            {
                securityDisabled = true;
                return null;
            }
        });
        var root = await DataExplorerAccessHelpers.AttemptAccessAsync(notes, "the server version", cancellationToken, () => RequestAsync("GET", "/", null, null, context.Options, cancellationToken));
        var privileges = securityDisabled || user == null
            ? null
            : await DataExplorerAccessHelpers.AttemptAccessAsync(notes, "the privileges", cancellationToken, async () =>
            {
                var body = new JsonObject { ["cluster"] = new JsonArray(ElasticsearchAccess.ClusterPrivileges.Select(p => (JsonNode)JsonValue.Create(p)!).ToArray()) };
                if (indices.Count > 0)
                    body["index"] = new JsonArray(new JsonObject
                    {
                        ["names"] = new JsonArray(indices.Select(i => (JsonNode)JsonValue.Create(i)!).ToArray()),
                        ["privileges"] = new JsonArray(ElasticsearchAccess.IndexPrivileges.Select(p => (JsonNode)JsonValue.Create(p)!).ToArray()),
                    });
                return await RequestAsync("POST", "/_security/user/_has_privileges", body, null, context.Options, cancellationToken) as JsonObject;
            });
        var version = (root as JsonObject)?["version"]?["number"]?.GetValue<string>();
        return ElasticsearchAccess.AccessOf(user, securityDisabled, version, privileges, indices, notes);
    }

    // ── Workbench: objects ──────────────────────────────────────────

    private static Dictionary<string, string> CatQuery => new() { ["format"] = "json", ["h"] = CatColumns, ["expand_wildcards"] = "open" };

    /// <summary>
    /// Lists the indices from <c>_cat/indices</c> (open ones, without the dot-indices), filtered by <c>q</c> (case-insensitive substring), sorted
    /// by name and paged, with the total and the document count as <c>rows</c>.
    /// </summary>
    public async Task<DataExplorerObjectListing?> ListObjectsAsync(DataExplorerObjectsRequest request, DataExplorerOperationContext context, CancellationToken cancellationToken = default)
    {
        var records = await RequestAsync("GET", "/_cat/indices", null, CatQuery, context.Options, cancellationToken) as JsonArray ?? [];
        var q = request.Q?.Trim();
        var all = records.OfType<JsonObject>()
            .Where(r => r["index"] is JsonValue && r["index"]!.GetValue<string>() is { } name && !name.StartsWith('.') && (string.IsNullOrEmpty(q) || name.Contains(q, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(r => r["index"]!.GetValue<string>(), StringComparer.Ordinal)
            .ToList();
        var size = Math.Max(1, request.Size ?? DefaultPageSize);
        var page = Math.Max(1, request.Page ?? 1);
        return new DataExplorerObjectListing { Items = all.Skip((page - 1) * size).Take(size).Select(ObjectOf).ToList(), Total = all.Count };
    }

    /// <summary>Finds one index by exact name (<c>_cat/indices/&lt;name&gt;</c>); a dot-index, an alias or a pattern is not found.</summary>
    public async Task<DataExplorerObjectLookup?> ResolveObjectAsync(string name, DataExplorerOperationContext context, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(name) || name[0] is '.' or '_' || name.IndexOfAny(['/', '\\', ',', '*', '?', ' ']) >= 0) return new DataExplorerObjectLookup(null);
        JsonArray records;
        try
        {
            records = await RequestAsync("GET", $"/_cat/indices/{Uri.EscapeDataString(name)}", null, CatQuery, context.Options, cancellationToken) as JsonArray ?? [];
        }
        catch (ElasticsearchEngineException ex) when (ex.Status == 404)
        {
            return new DataExplorerObjectLookup(null);
        }
        var found = records.OfType<JsonObject>().FirstOrDefault(r => r["index"]?.GetValue<string>() == name);
        return new DataExplorerObjectLookup(found == null ? null : ObjectOf(found));
    }

    private static DataExplorerObject ObjectOf(JsonObject record)
    {
        var name = record["index"]!.GetValue<string>();
        var health = Cell(record["health"]);
        var docs = Cell(record["docs.count"]);
        return new DataExplorerObject
        {
            Name = name,
            Label = name,
            Type = "index",
            Subtype = health,
            Rows = docs != null && long.TryParse(docs, out var rows) ? rows : null,
        };
    }

    /// <summary>
    /// Describes an index: the flattened mapping (<c>_id</c> first as the primary key) and, from the cat, alias and settings calls, its
    /// documents, store size, shards, replicas, health, status, aliases and creation date. A call that fails leaves its properties out.
    /// </summary>
    public async Task<DataExplorerObjectDescription?> DescribeObjectAsync(DataExplorerObject obj, DataExplorerOperationContext context, CancellationToken cancellationToken = default)
    {
        var index = Uri.EscapeDataString(obj.Name);
        async Task<JsonNode?> Attempt(string path, Dictionary<string, string>? query = null)
        {
            try
            {
                return await RequestAsync("GET", path, null, query, context.Options, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return null;
            }
        }
        var mappingTask = Attempt($"/{index}/_mapping");
        var catTask = Attempt($"/_cat/indices/{index}", CatQuery);
        var aliasesTask = Attempt($"/{index}/_alias");
        var settingsTask = Attempt($"/{index}/_settings");
        await Task.WhenAll(mappingTask, catTask, aliasesTask, settingsTask);

        var fields = new List<DataExplorerField> { new() { Name = "_id", Type = "keyword", Nullable = false, Key = DataExplorerFieldKey.Primary } };
        fields.AddRange(FlattenMapping(PropertiesOf(await mappingTask, obj.Name)));

        var properties = new List<DataExplorerProperty>();
        void Add(string name, string? value)
        {
            if (value != null) properties.Add(new DataExplorerProperty { Name = name, Value = value });
        }
        var cat = (await catTask) as JsonArray;
        var record = cat?.OfType<JsonObject>().FirstOrDefault(r => r["index"]?.GetValue<string>() == obj.Name) ?? cat?.OfType<JsonObject>().FirstOrDefault();
        var settings = await settingsTask as JsonObject;
        var indexSettings = ((settings?[obj.Name] ?? settings?.Select(p => p.Value).FirstOrDefault()) as JsonObject)?["settings"]?["index"] as JsonObject;
        Add("documents", Cell(record?["docs.count"]));
        Add("store size", Cell(record?["store.size"]));
        Add("primary shards", Cell(record?["pri"]) ?? Cell(indexSettings?["number_of_shards"]));
        Add("replicas", Cell(record?["rep"]) ?? Cell(indexSettings?["number_of_replicas"]));
        Add("health", Cell(record?["health"]));
        Add("status", Cell(record?["status"]));
        if (await aliasesTask is JsonObject aliases)
        {
            var entry = (aliases[obj.Name] ?? aliases.Select(p => p.Value).FirstOrDefault()) as JsonObject;
            var names = (entry?["aliases"] as JsonObject)?.Select(p => p.Key).ToList() ?? [];
            if (names.Count > 0) Add("aliases", string.Join(", ", names));
        }
        if (long.TryParse(Cell(indexSettings?["creation_date"]), out var created) && created > 0)
            Add("created", DateTimeOffset.FromUnixTimeMilliseconds(created).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"));

        return new DataExplorerObjectDescription { Fields = fields, Indexes = [], References = [], Properties = properties };
    }

    // ── Browse, count, explain ──────────────────────────────────────

    /// <summary>
    /// Reads a page of an index with <c>POST /&lt;index&gt;/_search</c> (<c>from</c>, <c>size</c>, <c>track_total_hits</c>, <c>match_all</c>). A sort field
    /// is checked against the mapping: a <c>text</c> field sorts by its <c>.keyword</c> sub-field, and has no sort without one. Past 10,000
    /// documents (<c>from + size</c>) the page is refused.
    /// </summary>
    public async Task<DataExplorerBrowseResult?> BrowseObjectAsync(DataExplorerObject obj, DataExplorerBrowseRequest request, IReadOnlyList<string>? fields, DataExplorerOperationContext context, CancellationToken cancellationToken = default)
    {
        var started = Stopwatch.StartNew();
        var size = Math.Max(1, request.Size ?? DefaultPageSize);
        var page = Math.Max(1, request.Page ?? 1);
        var from = (page - 1) * size;
        if ((long)from + size > MaxResultWindow) throw new InvalidOperationException(WindowMessage);

        var index = Uri.EscapeDataString(obj.Name);
        var sort = new JsonArray();
        if (request.Sort != null)
        {
            var mapping = await RequestAsync("GET", $"/{index}/_mapping", null, null, context.Options, cancellationToken);
            sort.Add(SortClause(FlattenMapping(PropertiesOf(mapping, obj.Name)), request.Sort.Field, request.Sort.Descending == true));
        }
        else
        {
            sort.Add("_doc");
        }
        var sourceFields = fields?.Where(f => f != "_id").ToList();
        var body = new JsonObject
        {
            ["from"] = from,
            ["size"] = size,
            ["track_total_hits"] = true,
            ["sort"] = sort,
            ["_source"] = sourceFields == null ? true : sourceFields.Count > 0 ? new JsonArray(sourceFields.Select(f => (JsonNode)JsonValue.Create(f)!).ToArray()) : false,
            ["query"] = new JsonObject { ["match_all"] = new JsonObject() },
        };
        if (context.Options.Timeout > 0) body["timeout"] = $"{context.Options.Timeout}ms";
        var response = await RequestAsync("POST", $"/{index}/_search", body, null, context.Options, cancellationToken) as JsonObject;
        var hits = (response?["hits"]?["hits"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
        var keys = new List<string>();
        var seen = new HashSet<string>(["_id"], StringComparer.Ordinal);
        foreach (var hit in hits)
        {
            if (hit["_source"] is not JsonObject source) continue;
            foreach (var (key, _) in source)
            {
                if (seen.Add(key)) keys.Add(key);
            }
        }
        var rows = hits.Select(hit => (object)new object?[] { ToPlain(hit["_id"]) }.Concat(keys.Select(key => ToPlain((hit["_source"] as JsonObject)?[key]))).ToArray()).ToList();
        var total = response?["hits"]?["total"];
        long? totalValue = total is JsonObject t ? t["value"]?.GetValue<long>() : total is JsonValue v && v.TryGetValue<long>(out var n) ? n : null;
        return new DataExplorerBrowseResult
        {
            Columns = ["_id", .. keys],
            Rows = rows,
            RowCount = rows.Count,
            Truncated = false,
            ExecutionTime = started.ElapsedMilliseconds,
            Page = page,
            Size = size,
            Total = totalValue,
        };
    }

    /// <summary>The sort clause of a field the mapping has, or an error saying why it cannot sort.</summary>
    internal static JsonNode SortClause(IReadOnlyList<DataExplorerField> mapped, string field, bool descending)
    {
        var order = descending ? "desc" : "asc";
        if (field == "_id") throw new InvalidOperationException("Cannot sort by _id: Elasticsearch does not sort on it by default");
        var known = mapped.FirstOrDefault(f => f.Name == field) ?? throw new InvalidOperationException($"Cannot sort by \"{field}\": it is not a field of the index");
        if (known.Type == "text")
        {
            var keyword = mapped.FirstOrDefault(f => f.Name == $"{field}.keyword" && f.Type == "keyword")
                ?? throw new InvalidOperationException($"Cannot sort by \"{field}\": it is a text field without a keyword sub-field");
            return new JsonObject { [keyword.Name] = new JsonObject { ["order"] = order } };
        }
        return new JsonObject { [field] = new JsonObject { ["order"] = order } };
    }

    /// <summary>The document count from <c>GET /&lt;index&gt;/_count</c> (a count, not an estimate).</summary>
    public async Task<DataExplorerObjectCount?> CountObjectAsync(DataExplorerObject obj, DataExplorerOperationContext context, CancellationToken cancellationToken = default)
    {
        var answer = await RequestAsync("GET", $"/{Uri.EscapeDataString(obj.Name)}/_count", null, null, context.Options, cancellationToken) as JsonObject;
        if (answer?["count"] is not JsonValue count || !count.TryGetValue<long>(out var value)) throw new InvalidOperationException("Elasticsearch did not answer a count");
        return new DataExplorerObjectCount(value, false);
    }

    /// <summary>
    /// Explains a <c>_search</c> request: its <c>query</c> goes to <c>GET /&lt;index&gt;/_validate/query?explain=true&amp;rewrite=true</c>, and the answer is one
    /// text line per index. Another request has no explanation.
    /// </summary>
    public async Task<DataExplorerPlanResult?> ExplainAsync(DataExplorerExecutionContext context, CancellationToken cancellationToken = default)
    {
        var parsed = ParseRequest(context.Query);
        if (!IsPlainSearchPath(parsed.Path) || parsed.Method is not ("GET" or "POST")) throw new InvalidOperationException("Explain is not supported for this request: it explains a _search request");
        var query = parsed.Body is JsonObject body && body["query"] is { } given ? given.DeepClone() : new JsonObject { ["match_all"] = new JsonObject() };
        var raw = await RequestAsync(
            "GET",
            $"{IndexPartOf(parsed.Path)}/_validate/query",
            new JsonObject { ["query"] = query },
            new Dictionary<string, string> { ["explain"] = "true", ["rewrite"] = "true" },
            context.Options,
            cancellationToken) as JsonObject;
        var lines = ((raw?["explanations"] as JsonArray) ?? []).OfType<JsonObject>().Select(e =>
        {
            var index = e["index"]?.GetValue<string>() ?? string.Empty;
            if (e["valid"]?.GetValue<bool>() == false) return $"{index}: valid: false{(e["error"] != null ? ", " + e["error"] : string.Empty)}";
            return $"{index}: {e["explanation"]?.GetValue<string>() ?? "valid: true"}";
        }).ToList();
        if (lines.Count == 0) lines.Add(raw?["valid"]?.GetValue<bool>() == false ? $"valid: false{(raw["error"] != null ? ", " + raw["error"] : string.Empty)}" : "valid: true");
        return new DataExplorerPlanResult { Format = DataExplorerPlanFormat.Text, Text = string.Join('\n', lines), Raw = ToPlain(raw) };
    }

    // ── Export ──────────────────────────────────────────────────────

    /// <summary>
    /// Streams a <c>_search</c> request in chunks of 500 hits: <c>search_after</c> on a point in time (<c>_shard_doc</c> as the tiebreaker, closed at
    /// the end), or <c>from</c>/<c>size</c> up to 10,000 when the cluster gives no point in time (or the request has URL parameters a point in
    /// time does not take). Later chunks keep the columns of the first. Any other request is one execute.
    /// </summary>
    public async Task<bool> ExportRowsAsync(DataExplorerExecutionContext context, Func<List<string>?, List<object>, Task> onRows, CancellationToken cancellationToken = default)
    {
        var parsed = ParseRequest(context.Query);
        if (!IsPlainSearchPath(parsed.Path) || parsed.Method is not ("GET" or "POST") || (parsed.Body != null && parsed.Body is not JsonObject))
        {
            var result = await ExecuteAsync(context, cancellationToken);
            if (!result.Success) throw new InvalidOperationException(result.Error ?? "The request failed");
            await onRows(result.Columns, result.Rows ?? []);
            return true;
        }
        var limit = (long)(context.MaxRows > 0 ? context.MaxRows : DefaultExportRows) + 1;
        var baseBody = (JsonObject)(parsed.Body?.DeepClone() ?? new JsonObject());
        baseBody.Remove("size");
        baseBody.Remove("from");
        // An export reads the hits only: aggregations are not rows, and a scroll would open a context that nothing clears
        baseBody.Remove("aggs");
        baseBody.Remove("aggregations");
        var userSort = baseBody["sort"] switch { null => new List<JsonNode?>(), JsonArray array => array.Select(n => n?.DeepClone()).ToList(), var one => [one.DeepClone()] };
        var parameters = new Dictionary<string, string>(parsed.Querystring, StringComparer.Ordinal);
        parameters.Remove("size");
        parameters.Remove("from");
        parameters.Remove("scroll");

        List<string>? columns = null;
        long sent = 0;
        async Task Emit(List<JsonObject> hits)
        {
            var table = HitsToTable(hits, columns, userSort.Count > 0);
            columns = table.Columns;
            sent += hits.Count;
            await onRows(table.Columns, table.Rows.Select(r => (object)r).ToList());
        }

        var pit = parameters.Count == 0 ? await OpenPitAsync(IndexPartOf(parsed.Path), context.Options, cancellationToken) : null;
        if (pit != null)
        {
            var pitId = pit;
            try
            {
                JsonNode? after = null;
                while (sent < limit && !cancellationToken.IsCancellationRequested)
                {
                    var want = (int)Math.Min(ExportChunk, limit - sent);
                    var body = (JsonObject)baseBody.DeepClone();
                    body["size"] = want;
                    body["track_total_hits"] = false;
                    body["pit"] = new JsonObject { ["id"] = pitId, ["keep_alive"] = "1m" };
                    body["sort"] = new JsonArray([.. userSort.Select(n => n?.DeepClone()), new JsonObject { ["_shard_doc"] = "asc" }]);
                    if (after != null) body["search_after"] = after;
                    var response = await RequestAsync("POST", "/_search", body, null, context.Options, cancellationToken) as JsonObject;
                    pitId = response?["pit_id"]?.GetValue<string>() ?? pitId;
                    var hits = (response?["hits"]?["hits"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
                    if (hits.Count == 0) break;
                    await Emit(hits);
                    after = hits[^1]["sort"]?.DeepClone();
                    if (hits.Count < want || after == null) break;
                }
            }
            finally
            {
                try
                {
                    await RequestAsync("DELETE", "/_pit", new JsonObject { ["id"] = pitId }, null, context.Options, CancellationToken.None);
                }
                catch (Exception)
                {
                    // the point in time expires by itself
                }
            }
            return true;
        }

        for (var from = 0; from < MaxResultWindow && sent < limit && !cancellationToken.IsCancellationRequested;)
        {
            var want = (int)Math.Min(Math.Min(ExportChunk, MaxResultWindow - from), limit - sent);
            var body = (JsonObject)baseBody.DeepClone();
            body["from"] = from;
            body["size"] = want;
            var response = await RequestAsync(parsed.Method, parsed.Path, body, parameters, context.Options, cancellationToken) as JsonObject;
            var hits = (response?["hits"]?["hits"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
            if (hits.Count == 0) break;
            await Emit(hits);
            from += hits.Count;
            if (hits.Count < want) break;
        }
        return true;
    }

    /// <summary>Opens a point in time on the indices of a search path; <c>null</c> when the cluster does not give one.</summary>
    private async Task<string?> OpenPitAsync(string indexPart, DataExplorerProviderOptions options, CancellationToken cancellationToken)
    {
        if (indexPart.Length == 0) return null;
        try
        {
            var answer = await RequestAsync("POST", $"{indexPart}/_pit", null, new Dictionary<string, string> { ["keep_alive"] = "1m" }, options, cancellationToken) as JsonObject;
            return answer?["id"]?.GetValue<string>();
        }
        catch (Exception ex) when (ex is ElasticsearchEngineException or HttpRequestException)
        {
            return null;
        }
    }
}
