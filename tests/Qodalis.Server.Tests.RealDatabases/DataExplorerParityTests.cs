using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MongoDB.Bson;
using MongoDB.Driver;
using MySqlConnector;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Plugin.DataExplorer.Elasticsearch;
using Qodalis.Server.Plugin.DataExplorer.Mongo;
using Qodalis.Server.Plugin.DataExplorer.Mysql;
using Qodalis.Server.Plugin.DataExplorer.Postgres;
using Qodalis.Server.Plugin.DataExplorer.Redis;
using StackExchange.Redis;

namespace Qodalis.Server.Tests.RealDatabases;

/// <summary>
/// The parity run of the data explorer: the request list <c>2026-12-26-data-explorer-parity.json</c> (spec folder of the web-cli worktree, or
/// the file named by <c>DX_PARITY_LIST</c>) is run against every real database whose <c>DX_IT_*</c> variable is set, through the routes, with
/// the three standard sources (<c>ro</c>, <c>rw</c>, <c>restricted</c>). The Node and Python servers run the same list;
/// <c>2026-12-26-data-explorer-parity-diff.js</c> compares what each wrote. Without <c>DX_PARITY_OUT</c> the test only asserts that every request
/// succeeds or fails as the list says; with it, the normalised answers are written to that file.
/// </summary>
[Collection("DataExplorerRealDatabases")]
public sealed class DataExplorerParityTests
{
    private static readonly object Gate = new();
    private static readonly SortedDictionary<string, JsonNode?> Answers = new(StringComparer.Ordinal);

    private static string ListPath()
    {
        var env = Environment.GetEnvironmentVariable("DX_PARITY_LIST");
        if (!string.IsNullOrEmpty(env)) return env;
        // .../Personal/wt-dx-dotnet/tests/Qodalis.Server.Tests.RealDatabases/<this file> -> .../Personal/wt-dx-web-cli/docs/superpowers/specs/...
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "wt-dx-web-cli"))) dir = dir.Parent;
        return dir == null ? "" : Path.Combine(dir.FullName, "wt-dx-web-cli", "docs", "superpowers", "specs", "2026-12-26-data-explorer-parity.json");
    }

    private static bool Available(string variable) => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(variable)) && File.Exists(ListPath());

    private static string Canon(JsonNode? node) => node switch
    {
        null => "null",
        JsonObject o => "{" + string.Join(",", o.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => JsonSerializer.Serialize(p.Key) + ":" + Canon(p.Value))) + "}",
        JsonArray a => "[" + string.Join(",", a.Select(Canon)) + "]",
        _ => node.ToJsonString(),
    };

    /// <summary>The answer as the parity files hold it: volatile parts dropped, rows sorted when the database gives no order.</summary>
    private static JsonNode Normalise(int status, JsonNode? body, JsonNode request)
    {
        var dropped = new HashSet<string>(["executionTime"]);
        if (request["ignoreKeys"] is JsonArray keys) foreach (var key in keys) dropped.Add(key!.GetValue<string>());
        var sortRows = request["sortRows"]?.GetValue<bool>() == true;

        JsonNode? Walk(JsonNode? value, string? key)
        {
            switch (value)
            {
                case JsonArray array:
                    var items = array.Select(v => Walk(v, null)).ToList();
                    if (sortRows && key is "rows" or "items") items = items.OrderBy(Canon, StringComparer.Ordinal).ToList();
                    return new JsonArray(items.ToArray());
                case JsonObject obj:
                    var copy = new JsonObject();
                    foreach (var (k, v) in obj) if (!dropped.Contains(k)) copy[k] = Walk(v, k);
                    return copy;
                default:
                    // Elasticsearch's own text of an answer holds the time it took
                    return value is JsonValue text && text.TryGetValue<string>(out var s) ? System.Text.RegularExpressions.Regex.Replace(s, "\"took\":\\d+", "\"took\":0") : value?.DeepClone();
            }
        }

        var result = Walk(body, null);
        if (result is JsonObject o)
        {
            if (request["ignoreError"]?.GetValue<bool>() == true && o.ContainsKey("error")) o["error"] = "<error>";
            if (o["estimated"] is JsonValue e && e.TryGetValue<bool>(out var est) && est)
            {
                o.Remove("count");
                o.Remove("total");
            }
            if (request["pick"] is JsonArray pick)
            {
                var kept = new JsonObject();
                foreach (var name in pick.Select(p => p!.GetValue<string>())) if (o.ContainsKey(name)) kept[name] = o[name]?.DeepClone();
                result = kept;
            }
        }
        return new JsonObject { ["status"] = status, ["body"] = result };
    }

    private static async Task<(int Status, JsonNode? Body)> Send(RealExplorer s, JsonNode r)
    {
        DxResponse res;
        if (r["method"]!.GetValue<string>() == "GET")
        {
            var query = string.Join("&", ((JsonObject?)r["query"] ?? []).Select(p => $"{Uri.EscapeDataString(p.Key)}={Uri.EscapeDataString(p.Value is JsonValue v && v.TryGetValue<string>(out var text) ? text : p.Value!.ToJsonString())}"));
            res = await s.Get($"{r["route"]!.GetValue<string>()}?{query}");
        }
        else
        {
            res = await s.Post(r["route"]!.GetValue<string>(), (r["body"] ?? new JsonObject()).ToJsonString());
        }
        JsonNode? body = Parse(res);
        // A write is asked about first: the person's agreement is the second call with the token of the first answer
        if (r["method"]!.GetValue<string>() != "GET" && r["route"]!.GetValue<string>() == "/execute" && r["body"]?["confirmationToken"] == null
            && body?["errorCode"]?.GetValue<string>() == "confirmation_required" && body["confirmation"]?["token"]?.GetValue<string>() is { } token)
        {
            var second = (JsonObject)(r["body"] ?? new JsonObject()).DeepClone();
            second["confirmationToken"] = token;
            res = await s.Post(r["route"]!.GetValue<string>(), second.ToJsonString());
            body = Parse(res);
        }
        return (res.StatusCode, body);
    }

    private static JsonNode? Parse(DxResponse res)
    {
        if (res.Bytes.Length > 0 && (res.Raw.Content.Headers.ContentType?.MediaType ?? "").Contains("json"))
        {
            try { return JsonNode.Parse(res.Bytes); } catch (JsonException) { }
        }
        return null;
    }

    private static bool Ok(int status, JsonNode? body) => body is JsonObject o && o["success"] is JsonValue v && v.TryGetValue<bool>(out var ok) ? ok : status < 400;

    private static async Task Run(string database, RealExplorer.Setup setup, Func<JsonNode?, Task<Func<Task>>>? seed = null)
    {
        var spec = JsonNode.Parse(await File.ReadAllTextAsync(ListPath()))!["databases"]![database]!;
        var problems = new List<string>();
        await using var s = await RealExplorer.StartAsync(setup);
        Func<Task>? cleanup = null;
        try
        {
            if (seed != null) cleanup = await seed(spec["seed"]);
            foreach (var r in spec["setup"]!.AsArray())
            {
                var (status, body) = await Send(s, r!);
                if (r!["expectAny"]?.GetValue<bool>() != true) Assert.True(Ok(status, body), $"{database} setup: {body}");
            }
            foreach (var r in spec["requests"]!.AsArray())
            {
                var (status, body) = await Send(s, r!);
                var where = $"{database}/{r!["id"]!.GetValue<string>()}";
                var shown = (body?.ToJsonString() ?? "").Length > 300 ? body!.ToJsonString()[..300] : body?.ToJsonString();
                if (r["setup"]?.GetValue<bool>() == true)
                {
                    if (r["expectAny"]?.GetValue<bool>() != true) Assert.True(Ok(status, body), $"{where}: {shown}");
                    continue;
                }
                // The answer is recorded before it is judged, so the parity files hold it even when the list's expectation fails
                lock (Gate) Answers[where] = Normalise(status, body, r);
                if (status != (r["expectStatus"]?.GetValue<int>() ?? 200)) problems.Add($"{where}: status {status} {shown}");
                var expectSuccess = r["expectSuccess"]?.GetValue<bool>();
                if (r["route"]!.GetValue<string>() == "/execute" && (body?["success"]?.GetValue<bool>() ?? false) != (expectSuccess ?? true)) problems.Add($"{where}: {shown}");
                else if (r["route"]!.GetValue<string>() != "/execute" && expectSuccess != null && body?["success"] != null && body["success"]!.GetValue<bool>() != expectSuccess) problems.Add(where);
            }
        }
        finally
        {
            foreach (var r in spec["teardown"]!.AsArray()) { try { await Send(s, r!); } catch (Exception) { } }
            if (cleanup != null) { try { await cleanup(); } catch (Exception) { } }
            Write();
        }
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    private static void Write()
    {
        var path = Environment.GetEnvironmentVariable("DX_PARITY_OUT");
        if (string.IsNullOrEmpty(path)) return;
        lock (Gate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var root = new JsonObject();
            foreach (var (key, value) in Answers) root[key] = value?.DeepClone();
            File.WriteAllText(path, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        }
    }

    [Fact]
    public async Task Postgres()
    {
        if (!Available("DX_IT_POSTGRES")) return;
        var (host, port, user, password, database) = RealExplorer.ParseUrl(Environment.GetEnvironmentVariable("DX_IT_POSTGRES")!);
        var connection = new Npgsql.NpgsqlConnectionStringBuilder { Host = host, Port = port, Username = user, Password = password, Database = database }.ToString();
        try
        {
            await Run("postgres", new RealExplorer.Setup
            {
                Language = DataExplorerLanguage.Sql,
                Dialect = DataExplorerDialect.Postgres,
                Make = () => new PostgresDataExplorerProvider(connection),
                Restricted = o => { o.AllowedObjects = ["it_par_items"]; o.MaskColumns = ["label"]; },
            });
        }
        finally { Npgsql.NpgsqlConnection.ClearAllPools(); }
    }

    [Fact]
    public async Task Mysql()
    {
        if (!Available("DX_IT_MYSQL")) return;
        var (host, port, user, password, database) = RealExplorer.ParseUrl(Environment.GetEnvironmentVariable("DX_IT_MYSQL")!);
        var connection = new MySqlConnectionStringBuilder { Server = host, Port = (uint)port, UserID = user, Password = password, Database = database }.ConnectionString;
        await Run("mysql", new RealExplorer.Setup
        {
            Language = DataExplorerLanguage.Sql,
            Dialect = DataExplorerDialect.Mysql,
            Make = () => new MysqlDataExplorerProvider(connection),
            Restricted = o => { o.AllowedObjects = ["it_par_items"]; o.MaskColumns = ["label"]; },
        });
    }

    [Fact]
    public async Task Mongo()
    {
        if (!Available("DX_IT_MONGO")) return;
        var url = Environment.GetEnvironmentVariable("DX_IT_MONGO")!;
        await Run("mongo", new RealExplorer.Setup
        {
            Language = DataExplorerLanguage.Json,
            Make = () => new MongoDataExplorerProvider(url, "demo"),
            Restricted = o => { o.AllowedObjects = ["it_par_docs"]; o.MaskColumns = ["name"]; },
        }, async seed =>
        {
            var client = new MongoClient(url);
            var db = client.GetDatabase("demo");
            var name = seed!["collection"]!.GetValue<string>();
            await db.DropCollectionAsync(name);
            var collection = db.GetCollection<BsonDocument>(name);
            await collection.InsertManyAsync(seed["documents"]!.AsArray().Select(d => BsonDocument.Parse(d!.ToJsonString())));
            return async () =>
            {
                await db.DropCollectionAsync(name);
                client.Dispose();
            };
        });
    }

    [Fact]
    public async Task Redis()
    {
        if (!Available("DX_IT_REDIS")) return;
        var url = Environment.GetEnvironmentVariable("DX_IT_REDIS")!;
        await Run("redis", new RealExplorer.Setup
        {
            Language = DataExplorerLanguage.Redis,
            Make = () => new RedisDataExplorerProvider(url),
            Restricted = o => { o.AllowedObjects = ["it_par_*"]; o.MaskColumns = ["score"]; },
        }, async seed =>
        {
            var uri = new Uri(url);
            var mux = await ConnectionMultiplexer.ConnectAsync($"{uri.Host}:{uri.Port},allowAdmin=true");
            var db = mux.GetDatabase();
            async Task Wipe()
            {
                foreach (var key in mux.GetServer(uri.Host, uri.Port).Keys(pattern: "it_par_*").ToArray()) await db.KeyDeleteAsync(key);
            }
            await Wipe();
            foreach (var command in seed!.AsArray())
            {
                var args = command!.AsArray().Skip(1).Select(a => a is JsonObject o ? (object)Convert.FromHexString(o["$hex"]!.GetValue<string>()) : a!.GetValue<string>()).ToArray();
                await db.ExecuteAsync(command![0]!.GetValue<string>(), args);
            }
            return async () =>
            {
                await Wipe();
                await mux.DisposeAsync();
            };
        });
    }

    [Fact]
    public async Task Elasticsearch()
    {
        if (!Available("DX_IT_ELASTICSEARCH")) return;
        var url = Environment.GetEnvironmentVariable("DX_IT_ELASTICSEARCH")!.TrimEnd('/');
        await Run("elasticsearch", new RealExplorer.Setup
        {
            Language = DataExplorerLanguage.Elasticsearch,
            Make = () => new ElasticsearchDataExplorerProvider(url),
            Restricted = o => { o.AllowedObjects = ["it_par_*"]; o.MaskColumns = ["name"]; },
        }, async seed =>
        {
            // Plain HTTP with the exact body text (the explorer parses and prints a body, which would change `1.0`)
            using var http = new HttpClient();
            async Task Call(JsonNode request)
            {
                using var message = new HttpRequestMessage(new HttpMethod(request["method"]!.GetValue<string>()), url + request["path"]!.GetValue<string>());
                if (request["body"] != null) message.Content = new StringContent(request["body"]!.GetValue<string>(), Encoding.UTF8, "application/json");
                using var response = await http.SendAsync(message);
                if (!response.IsSuccessStatusCode && request["ignoreFailure"]?.GetValue<bool>() != true) throw new InvalidOperationException($"{request["method"]} {request["path"]}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
            }
            foreach (var request in seed!.AsArray()) await Call(request!);
            return async () => await Call(new JsonObject { ["method"] = "DELETE", ["path"] = "/it_par_idx", ["ignoreFailure"] = true });
        });
    }
}
