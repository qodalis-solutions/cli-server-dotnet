using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.DataExplorer.Sql;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Helpers;
using Xunit;

namespace Qodalis.Server.Tests;

/// <summary>The fake provider of the route tests: every optional member, and queries that pick a behaviour (port of Node's <c>fakeProvider</c>).</summary>
internal sealed class RoutesFakeProvider : IDataExplorerProvider
{
    public static readonly string[] Columns = ["id", "id", "name", "note", "empty", "data"];
    public static object?[][] FixtureRows => [
        [1, 10, "a,b", "say \"hi\"\nbye", null, new Dictionary<string, object?> { ["a"] = 1, ["b"] = new[] { 2 } }],
        [2, 20, "=1+1", "@x", null, new[] { 1, 2 }],
        [3, 30, "plain", "-12.5", null, new byte[] { 1, 2, 3 }],
    ];

    private readonly object _gate = new();
    public List<string> Ops { get; } = [];
    public DataExplorerBrowseRequest? LastBrowse { get; private set; }
    public int LastBrowseMax { get; private set; }
    public TaskCompletionSource<CancellationToken>? Slow { get; set; }

    public DataExplorerCapabilityHints? Capabilities => new() { Browse = DataExplorerBrowseMode.Page, BrowseSort = true, Cancel = DataExplorerCancelMode.Database };

    private void Log(string op) { lock (_gate) Ops.Add(op); }

    public int Count(params string[] ops) { lock (_gate) return Ops.Count(o => ops.Contains(o)); }

    private async Task SlowAsync(CancellationToken ct)
    {
        Slow?.TrySetResult(ct);
        await Task.Delay(Timeout.Infinite, ct);
    }

    public async Task<DataExplorerResult> ExecuteAsync(DataExplorerExecutionContext context, CancellationToken cancellationToken = default)
    {
        Log("execute");
        if (context.Query.Contains("slow")) await SlowAsync(cancellationToken);
        if (context.Query.Contains("boom")) throw new InvalidOperationException("boom");
        return new DataExplorerResult { Success = true, Source = context.Options.Name, Columns = ["n"], Rows = [new object?[] { 1 }!], RowCount = 1 };
    }

    public Task<DataExplorerSchemaResult?> GetSchemaAsync(DataExplorerProviderOptions options, CancellationToken cancellationToken = default) =>
        Task.FromResult<DataExplorerSchemaResult?>(new DataExplorerSchemaResult
        {
            Source = options.Name,
            Tables = FullDataExplorerProvider.All.Select(o => new DataExplorerSchemaTable { Name = o.Name, Type = o.Type, Columns = [new() { Name = "id", Type = "int", PrimaryKey = true }] }).ToList(),
        });

    public Task<DataExplorerObjectListing?> ListObjectsAsync(DataExplorerObjectsRequest request, DataExplorerOperationContext context, CancellationToken cancellationToken = default)
    {
        Log("list");
        var q = (request.Q ?? "").ToLowerInvariant();
        var all = FullDataExplorerProvider.All.Where(o => o.Name.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        var size = request.Size ?? 50;
        var page = request.Page ?? 1;
        return Task.FromResult<DataExplorerObjectListing?>(new() { Items = all.Skip((page - 1) * size).Take(size).ToList(), Total = all.Count });
    }

    public Task<DataExplorerObjectDescription?> DescribeObjectAsync(DataExplorerObject obj, DataExplorerOperationContext context, CancellationToken cancellationToken = default)
    {
        Log("describe");
        return Task.FromResult<DataExplorerObjectDescription?>(new()
        {
            Fields = [new() { Name = "id", Type = "int", Key = DataExplorerFieldKey.Primary, Nullable = false }, new() { Name = "email", Type = "text" }],
            Indexes = [new() { Name = "pk", Fields = ["id"], Unique = true, Primary = true }],
            Properties = [new() { Name = "engine", Value = "fake" }],
        });
    }

    public Task<DataExplorerBrowseResult?> BrowseObjectAsync(DataExplorerObject obj, DataExplorerBrowseRequest request, IReadOnlyList<string>? fields, DataExplorerOperationContext context, CancellationToken cancellationToken = default)
    {
        Log("browse");
        LastBrowse = request;
        LastBrowseMax = context.MaxRows;
        return Task.FromResult<DataExplorerBrowseResult?>(new DataExplorerBrowseResult
        {
            Columns = ["id", "email"], Rows = [new object?[] { 1, "a@x.test" }!, new object?[] { 2, "b@x.test" }!], RowCount = 2, Page = request.Page ?? 1, Size = request.Size ?? 50, Total = 2,
        });
    }

    public Task<DataExplorerObjectCount?> CountObjectAsync(DataExplorerObject obj, DataExplorerOperationContext context, CancellationToken cancellationToken = default)
    {
        Log("count");
        return Task.FromResult<DataExplorerObjectCount?>(new DataExplorerObjectCount(2, false));
    }

    public async Task<DataExplorerPlanResult?> ExplainAsync(DataExplorerExecutionContext context, CancellationToken cancellationToken = default)
    {
        Log("explain");
        if (context.Query.Contains("slow")) await SlowAsync(cancellationToken);
        return new DataExplorerPlanResult { Format = DataExplorerPlanFormat.Tree, Plan = new DataExplorerPlanNode { Label = "Seq Scan", Detail = "on users", Children = [] }, Raw = new Dictionary<string, object?> { ["node"] = "Seq Scan" } };
    }

    public async Task<bool> ExportRowsAsync(DataExplorerExecutionContext context, Func<List<string>?, List<object>, Task> onRows, CancellationToken cancellationToken = default)
    {
        Log("export");
        var q = context.Query;
        if (q.Contains("slow")) await SlowAsync(cancellationToken);
        if (q.Contains("earlyfail")) throw new InvalidOperationException("no cursor");
        if (q.Contains("empty")) return true;
        if (q.Contains("latefail"))
        {
            await onRows(["n"], [new object?[] { 1 }!]);
            throw new InvalidOperationException("disk on fire");
        }
        if (q.Contains("fixture"))
        {
            var rows = FixtureRows;
            await onRows(Columns.ToList(), [rows[0]!]);
            await onRows(Columns.ToList(), rows.Skip(1).Select(r => (object)r).ToList());
            return true;
        }
        if (q.Contains("many"))
        {
            for (var start = 1; start <= 10; start += 4)
                await onRows(["n"], Enumerable.Range(start, Math.Min(4, 11 - start)).Select(i => (object)new object?[] { i }).ToList());
            return true;
        }
        await onRows(["n"], [new object?[] { 1 }!, new object?[] { 2 }!]);
        return true;
    }
}

/// <summary>
/// The workbench routes and the MCP tools over a protected server (users plugin) with real sockets (so a dropped client
/// is a real disconnect): a fake provider that implements every optional member, and the real SQLite provider on a temp
/// file. Port of Node's <c>data-explorer-routes.test.ts</c>.
/// </summary>
[Collection(DataExplorerTimingCollection.Name)]
public sealed class DataExplorerWorkbenchRoutesTests : IAsyncLifetime
{
    private const string De = "/api/qd/data-explorer";
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"qd-dx-routes-{Guid.NewGuid():N}.db");
    private UsersTestHost _h = null!;
    private RoutesFakeProvider _full = null!;
    private readonly Dictionary<string, string> _tokens = [];

    public async Task InitializeAsync()
    {
        using (var connection = new SqliteConnection($"Data Source={_file}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = @"CREATE TABLE users (id INTEGER PRIMARY KEY, name TEXT, note TEXT);
                CREATE TABLE ""order items"" (id INTEGER PRIMARY KEY, sku TEXT);
                INSERT INTO users (name, note) VALUES ('ann', 'a,b'), ('bob', '=2+2'), ('cyd', NULL);";
            command.ExecuteNonQuery();
        }
        _full = new RoutesFakeProvider();
        _h = await UsersTestHost.StartAsync(kestrel: true, configureQd: qd =>
        {
            qd.AddMcp();
            qd.AddDataExplorerProvider(_full, o => { o.Name = "full"; o.Description = "Test db"; o.ExportPermissions = ["data:export"]; });
            qd.AddDataExplorerProvider(new RoutesFakeProvider(), o => { o.Name = "capped"; o.Description = "c"; o.ExportMaxRows = 5; });
            qd.AddDataExplorerProvider(new RoutesFakeProvider(), o => { o.Name = "we ird;x"; o.Description = "w"; });
            qd.AddDataExplorerProvider(new RoutesFakeProvider(), o => { o.Name = "restricted"; o.Description = "r"; o.AllowedObjects = ["users"]; });
            qd.AddDataExplorerProvider(new RoutesFakeProvider(), o => { o.Name = "billing"; o.Description = "b"; o.RequiredPermissions = ["data:billing"]; });
            qd.AddDataExplorerProvider(new RoutesFakeProvider(), o => { o.Name = "limited"; o.Description = "l"; o.RateLimit = new DataExplorerRateLimit { MaxQueries = 2, WindowSeconds = 60 }; });
            qd.AddDataExplorerSql($"Data Source={_file}", o => { o.Name = "lite"; o.Description = "SQLite"; });
        });
        var root = await _h.RootTokenAsync();
        _tokens["querier"] = await _h.UserWithPermissionsAsync(root, "querier", "data:query", "commands:execute");
        _tokens["bob"] = await _h.UserWithPermissionsAsync(root, "bob", "data:query", "commands:execute");
        _tokens["exporter"] = await _h.UserWithPermissionsAsync(root, "exporter", "data:query", "data:export", "commands:execute");
        _tokens["biller"] = await _h.UserWithPermissionsAsync(root, "biller", "data:query", "data:billing", "data:export", "commands:execute");
        _tokens["nodata"] = await _h.UserWithPermissionsAsync(root, "nodata", "data:billing", "commands:execute");
    }

    public async Task DisposeAsync()
    {
        await _h.DisposeAsync();
        SqliteConnection.ClearAllPools();
        File.Delete(_file);
    }

    // ── helpers ──────────────────────────────────────────────────────────

    private async Task<(HttpStatusCode Status, JsonElement Body, HttpResponseMessage Raw)> Send(HttpMethod method, string url, object? body, string who)
    {
        var req = new HttpRequestMessage(method, De + url);
        req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _tokens[who]);
        if (body != null) req.Content = new StringContent(body as string ?? JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        var res = await _h.Client.SendAsync(req);
        var text = await res.Content.ReadAsStringAsync();
        JsonElement json = default;
        if (text.Length > 0) { try { json = JsonSerializer.Deserialize<JsonElement>(text); } catch (JsonException) { } }
        return (res.StatusCode, json, res);
    }

    private Task<(HttpStatusCode Status, JsonElement Body, HttpResponseMessage Raw)> Get(string url, string who = "querier") => Send(HttpMethod.Get, url, null, who);
    private Task<(HttpStatusCode Status, JsonElement Body, HttpResponseMessage Raw)> Post(string url, object body, string who = "querier") => Send(HttpMethod.Post, url, body, who);

    private async Task<(HttpResponseMessage Res, byte[] Bytes)> Download(object body, string who = "exporter")
    {
        var res = await Send(HttpMethod.Post, "/export", body, who);
        return (res.Raw, await res.Raw.Content.ReadAsByteArrayAsync());
    }

    private static string Text(byte[] bytes) => Encoding.UTF8.GetString(bytes);

    private static JsonElement Prop(JsonElement e, string name) => e.GetProperty(name);

    private static IEnumerable<string?> Names(JsonElement items) => items.EnumerateArray().Select(o => o.GetProperty("name").GetString());

    private async Task<CancellationToken> ArmSlow(Func<Task> start)
    {
        _full.Slow = new TaskCompletionSource<CancellationToken>();
        _ = start();
        return await _full.Slow.Task;
    }

    // ── sources and schema ───────────────────────────────────────────────

    [Fact]
    public async Task Sources_ListKindTermsCapabilitiesAndTheRowLimit()
    {
        var (status, body, _) = await Get("/sources");
        Assert.Equal(HttpStatusCode.OK, status);
        var full = body.EnumerateArray().Single(s => s.GetProperty("name").GetString() == "full");
        Assert.Equal("relational", full.GetProperty("kind").GetString());
        Assert.Equal("table", full.GetProperty("terms").GetProperty("object").GetString());
        Assert.Equal("column", full.GetProperty("terms").GetProperty("field").GetString());
        Assert.Equal(1000, full.GetProperty("maxRows").GetInt32());
        Assert.True(full.GetProperty("readOnly").GetBoolean());
        var caps = full.GetProperty("capabilities");
        Assert.Equal("page", caps.GetProperty("browse").GetString());
        Assert.Equal("database", caps.GetProperty("cancel").GetString());
        foreach (var n in new[] { "objects", "describe", "browseSort", "count", "explain" }) Assert.True(caps.GetProperty(n).GetBoolean(), n);
        Assert.False(caps.GetProperty("export").GetBoolean());
        Assert.False(caps.GetProperty("savedQueries").GetBoolean());
        var lite = body.EnumerateArray().Single(s => s.GetProperty("name").GetString() == "lite").GetProperty("capabilities");
        foreach (var n in new[] { "objects", "describe", "browseSort", "count", "explain", "multipleResults", "parameters" }) Assert.True(lite.GetProperty(n).GetBoolean(), n);
        Assert.Equal("page", lite.GetProperty("browse").GetString());
        var exporter = (await Get("/sources", "exporter")).Body.EnumerateArray().Single(s => s.GetProperty("name").GetString() == "full");
        Assert.True(exporter.GetProperty("capabilities").GetProperty("export").GetBoolean());
    }

    [Fact]
    public async Task Schema_KeepsItsAnswersAndItsPaging()
    {
        var all = (await Get("/schema?source=lite")).Body;
        Assert.Equal(["order items", "users"], all.GetProperty("tables").EnumerateArray().Select(t => t.GetProperty("name").GetString()));
        var paged = (await Get("/schema?source=lite&page=1&size=1")).Body;
        Assert.Equal(2, paged.GetProperty("total").GetInt32());
        Assert.Equal("lite", paged.GetProperty("source").GetString());
        Assert.Single(paged.GetProperty("items").EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await Get("/schema?source=zzz")).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Get("/schema")).Status);
    }

    // ── permissions ──────────────────────────────────────────────────────

    [Fact]
    public async Task ACallerWithoutDataQuery_Gets403FromEveryRoute()
    {
        var routes = new (string Method, string Url, object? Body)[]
        {
            ("GET", "/sources", null), ("GET", "/schema?source=full", null), ("GET", "/objects?source=full", null),
            ("GET", "/objects/describe?source=full&object=users", null),
            ("POST", "/objects/browse", new { source = "full", @object = "users" }), ("POST", "/objects/count", new { source = "full", @object = "users" }),
            ("POST", "/execute", new { source = "full", query = "SELECT 1" }), ("POST", "/explain", new { source = "full", query = "SELECT 1" }),
            ("POST", "/cancel", new { requestId = "x" }), ("POST", "/export", new { source = "full", query = "SELECT 1", format = "csv" }),
        };
        foreach (var (method, url, body) in routes)
            Assert.Equal(HttpStatusCode.Forbidden, (await Send(new HttpMethod(method), url, body, "nodata")).Status);
    }

    [Fact]
    public async Task ACallerWithoutTheSourcesRequiredPermissions_Gets403FromEveryOperation()
    {
        var calls = new (string Method, string Url, object? Body)[]
        {
            ("GET", "/objects?source=billing", null), ("GET", "/objects/describe?source=billing&object=users", null),
            ("POST", "/objects/browse", new { source = "billing", @object = "users" }), ("POST", "/objects/count", new { source = "billing", @object = "users" }),
            ("POST", "/execute", new { source = "billing", query = "SELECT 1" }), ("POST", "/explain", new { source = "billing", query = "SELECT 1" }),
            ("POST", "/export", new { source = "billing", query = "SELECT 1", format = "csv" }),
        };
        foreach (var (method, url, body) in calls)
        {
            var res = await Send(new HttpMethod(method), url, body, method == "POST" && url == "/export" ? "exporter" : "querier");
            Assert.Equal(HttpStatusCode.Forbidden, res.Status);
            Assert.Contains("data:billing", res.Body.GetProperty("error").GetString());
        }
        Assert.Equal(HttpStatusCode.OK, (await Get("/objects?source=billing", "biller")).Status);
    }

    [Fact]
    public async Task OverTheRateLimit_Is429_CountingEveryOperationButTheListing()
    {
        Task<(HttpStatusCode Status, JsonElement Body, HttpResponseMessage Raw)> Browse() => Post("/objects/browse", new { source = "limited", @object = "users" });
        Assert.Equal(HttpStatusCode.OK, (await Browse()).Status);
        Assert.Equal(HttpStatusCode.OK, (await Get("/objects?source=limited")).Status);
        Assert.Equal(HttpStatusCode.OK, (await Post("/objects/count", new { source = "limited", @object = "users" })).Status);
        var limited = await Browse();
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.Status);
        Assert.Contains("Too many queries", limited.Body.GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Post("/execute", new { source = "limited", query = "SELECT 1" })).Status);
        Assert.Equal(HttpStatusCode.OK, (await Get("/objects?source=limited")).Status);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Get("/objects/describe?source=limited&object=users")).Status);
    }

    // ── objects ──────────────────────────────────────────────────────────

    [Fact]
    public async Task Objects_AnswersAPageOfTheListedObjects_AndOfASchemaOnlySource()
    {
        var res = (await Get("/objects?source=full&size=2&page=1")).Body;
        Assert.Equal("full", res.GetProperty("source").GetString());
        Assert.Equal(["users", "order items"], Names(res.GetProperty("items")));
        Assert.Equal(3, res.GetProperty("total").GetInt32());
        Assert.Equal("table", res.GetProperty("items")[0].GetProperty("type").GetString());
        Assert.Equal(["order items"], Names((await Get("/objects?source=full&q=ORDER")).Body.GetProperty("items")));
        var lite = (await Get("/objects?source=lite")).Body;
        Assert.Equal(["order items", "users"], Names(lite.GetProperty("items")));
        Assert.Equal(2, lite.GetProperty("total").GetInt32());
    }

    [Theory]
    [InlineData("/objects")]
    [InlineData("/objects?source=")]
    [InlineData("/objects?source=full&size=0")]
    [InlineData("/objects?source=full&size=101")]
    [InlineData("/objects?source=full&page=0")]
    [InlineData("/objects?source=full&page=abc")]
    [InlineData("/objects?source=a&source=b")]
    public async Task Objects_ValidatesItsInputWith400(string url)
    {
        var (status, body, _) = await Get(url);
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal(JsonValueKind.String, body.GetProperty("error").ValueKind);
    }

    [Fact]
    public async Task Objects_AcceptsTheLimits_Is404ForAnUnknownSource_AndHidesWhatAllowedObjectsHides()
    {
        Assert.Equal(HttpStatusCode.OK, (await Get("/objects?source=full&size=100")).Status);
        Assert.Equal(HttpStatusCode.OK, (await Get($"/objects?source=full&cursor={new string('c', 512)}")).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Get($"/objects?source=full&cursor={new string('c', 513)}")).Status);
        var unknown = await Get("/objects?source=zzz");
        Assert.Equal((HttpStatusCode.NotFound, "unknown_source"), (unknown.Status, unknown.Body.GetProperty("errorCode").GetString()));
        Assert.Equal(["users"], Names((await Get("/objects?source=restricted")).Body.GetProperty("items")));
    }

    [Fact]
    public async Task Describe_ADescribedObjectWithASample_And400_404()
    {
        var (status, body, _) = await Get("/objects/describe?source=full&object=users");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("full", body.GetProperty("source").GetString());
        Assert.Equal("users", body.GetProperty("object").GetProperty("name").GetString());
        Assert.Equal(["id", "email"], body.GetProperty("fields").EnumerateArray().Select(f => f.GetProperty("name").GetString()));
        Assert.Equal("primary", body.GetProperty("fields")[0].GetProperty("key").GetString());
        Assert.True(body.GetProperty("indexes")[0].GetProperty("primary").GetBoolean());
        Assert.Equal(("engine", "fake"), (body.GetProperty("properties")[0].GetProperty("name").GetString(), body.GetProperty("properties")[0].GetProperty("value").GetString()));
        Assert.True(body.TryGetProperty("sample", out _));
        Assert.Equal(["id", "name", "note"], (await Get("/objects/describe?source=lite&object=users")).Body.GetProperty("fields").EnumerateArray().Select(f => f.GetProperty("name").GetString()));
        Assert.Equal(HttpStatusCode.BadRequest, (await Get("/objects/describe?source=full")).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Get("/objects/describe?object=users")).Status);
        var unknown = await Get("/objects/describe?source=full&object=nope");
        Assert.Equal((HttpStatusCode.NotFound, "unknown_object"), (unknown.Status, unknown.Body.GetProperty("errorCode").GetString()));
        Assert.Equal(HttpStatusCode.NotFound, (await Get("/objects/describe?source=zzz&object=users")).Status);
    }

    private static readonly string[] Hostile = ["x\"; DROP TABLE y; --", "a b", "users'--", "users; DROP TABLE users", "../etc/passwd"];

    [Fact]
    public async Task ObjectNames_AreNeverSplicedIntoAnything_404WhenTheListDoesNotHoldThem()
    {
        var before = _full.Count("describe", "browse", "count", "execute", "export");
        foreach (var name in Hostile)
        {
            Assert.Equal(HttpStatusCode.NotFound, (await Get($"/objects/describe?source=full&object={Uri.EscapeDataString(name)}")).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await Post("/objects/browse", new { source = "full", @object = name })).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await Post("/objects/count", new { source = "full", @object = name })).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await Download(new { source = "full", @object = name, format = "csv" })).Res.StatusCode);
        }
        Assert.Equal(before, _full.Count("describe", "browse", "count", "execute", "export"));
    }

    [Fact]
    public async Task ObjectNames_OnTheRealSqliteSource_AreRefusedBeforeTheProvider_AndTheTablesSurvive()
    {
        foreach (var name in Hostile)
        {
            Assert.Equal(HttpStatusCode.NotFound, (await Get($"/objects/describe?source=lite&object={Uri.EscapeDataString(name)}")).Status);
            Assert.Equal("unknown_object", (await Post("/objects/browse", new { source = "lite", @object = name })).Body.GetProperty("errorCode").GetString());
            Assert.Equal("unknown_object", (await Post("/objects/count", new { source = "lite", @object = name })).Body.GetProperty("errorCode").GetString());
            Assert.Contains("unknown_object", Text((await Download(new { source = "lite", @object = name, format = "csv" })).Bytes));
        }
        var rows = (await Post("/execute", new { source = "lite", query = "SELECT count(*) AS n FROM users" })).Body.GetProperty("rows");
        Assert.Equal(3, rows[0][0].GetInt32());
    }

    [Fact]
    public async Task AllowedObjects_HidesAnObject_404ForDescribeBrowseAndCount_AndTheProviderIsNotAsked()
    {
        var before = _full.Count("describe", "browse", "count");
        Assert.Equal(HttpStatusCode.NotFound, (await Get("/objects/describe?source=restricted&object=audit")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Post("/objects/browse", new { source = "restricted", @object = "audit" })).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Post("/objects/count", new { source = "restricted", @object = "audit" })).Status);
        Assert.Equal(HttpStatusCode.OK, (await Get("/objects/describe?source=restricted&object=users")).Status);
        Assert.Equal(before, _full.Count("describe", "browse", "count"));
    }

    // ── browse and count ─────────────────────────────────────────────────

    [Fact]
    public async Task Browse_AnswersAPageWithSuccessSourceAndNullError()
    {
        var (status, body, _) = await Post("/objects/browse", new { source = "full", @object = "users", page = 2, size = 25, sort = new { field = "email", descending = true } });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(body.GetProperty("success").GetBoolean());
        Assert.Equal("full", body.GetProperty("source").GetString());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("error").ValueKind);
        Assert.Equal(["id", "email"], body.GetProperty("columns").EnumerateArray().Select(c => c.GetString()));
        Assert.Equal("[[1,\"a@x.test\"],[2,\"b@x.test\"]]", body.GetProperty("rows").GetRawText());
        Assert.Equal((2, 2, 25, 2), (body.GetProperty("rowCount").GetInt32(), body.GetProperty("page").GetInt32(), body.GetProperty("size").GetInt32(), body.GetProperty("total").GetInt32()));
        Assert.Equal(("email", true, 25, 2), (_full.LastBrowse!.Sort!.Field, _full.LastBrowse.Sort.Descending == true, _full.LastBrowse.Size ?? 0, _full.LastBrowse.Page ?? 0));
        Assert.Equal(1000, _full.LastBrowseMax);
    }

    [Fact]
    public async Task Browse_ValidatesItsInputWith400()
    {
        var bad = new object[]
        {
            new { @object = "users" }, new { source = "full" }, new { source = "full", @object = 5 },
            new { source = "full", @object = "users", size = 201 }, new { source = "full", @object = "users", size = 0 },
            new { source = "full", @object = "users", page = 0 }, new { source = "full", @object = "users", page = "x" },
            new { source = "full", @object = "users", cursor = new string('c', 513) },
            new { source = "full", @object = "users", sort = "email" }, new { source = "full", @object = "users", sort = new { descending = true } },
            new { source = "full", @object = "users", sort = new { field = "email", descending = "yes" } },
            new { source = "full", @object = "users", requestId = 7 },
        };
        foreach (var body in bad) Assert.Equal(HttpStatusCode.BadRequest, (await Post("/objects/browse", body)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post("/objects/browse", new[] { 1 })).Status);
        Assert.Equal(HttpStatusCode.OK, (await Post("/objects/browse", new { source = "full", @object = "users", size = 200 })).Status);
    }

    [Fact]
    public async Task Browse_ARefusedSortIs200WithSuccessFalse_AndTheRealSqliteSourceBrowses()
    {
        var sort = await Post("/objects/browse", new { source = "full", @object = "users", sort = new { field = "nope" } });
        Assert.Equal(HttpStatusCode.OK, sort.Status);
        Assert.False(sort.Body.GetProperty("success").GetBoolean());
        Assert.Equal("not_supported", sort.Body.GetProperty("errorCode").GetString());
        var lite = (await Post("/objects/browse", new { source = "lite", @object = "users" })).Body;
        Assert.True(lite.GetProperty("success").GetBoolean());
        Assert.Equal("lite", lite.GetProperty("source").GetString());
        Assert.Equal(["id", "name", "note"], lite.GetProperty("columns").EnumerateArray().Select(c => c.GetString()));
        Assert.Equal((3, 3, 1, 50), (lite.GetProperty("rowCount").GetInt32(), lite.GetProperty("total").GetInt32(), lite.GetProperty("page").GetInt32(), lite.GetProperty("size").GetInt32()));
        Assert.Equal(HttpStatusCode.NotFound, (await Post("/objects/browse", new { source = "full", @object = "nope" })).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Post("/objects/browse", new { source = "zzz", @object = "users" })).Status);
    }

    [Fact]
    public async Task Count_AnswersTheNumberAndWhetherItIsAnEstimate()
    {
        var res = (await Post("/objects/count", new { source = "full", @object = "users" })).Body;
        Assert.Equal("{\"source\":\"full\",\"object\":\"users\",\"count\":2,\"estimated\":false}", res.GetRawText().Replace(" ", ""));
        Assert.Equal(HttpStatusCode.BadRequest, (await Post("/objects/count", new { source = "full" })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post("/objects/count", new { @object = "users" })).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Post("/objects/count", new { source = "full", @object = "nope" })).Status);
        Assert.Equal("{\"source\":\"lite\",\"object\":\"users\",\"count\":3,\"estimated\":false}", (await Post("/objects/count", new { source = "lite", @object = "users" })).Body.GetRawText().Replace(" ", ""));
    }

    // ── execute ──────────────────────────────────────────────────────────

    [Fact]
    public async Task Execute_AnswersAnOlderClientsBodyWithTodaysFieldsPlusResultsAndMessages()
    {
        var (status, body, _) = await Post("/execute", new { source = "full", query = "SELECT 1" });
        Assert.Equal(HttpStatusCode.OK, status);
        var names = body.EnumerateObject().Select(p => p.Name).ToList();
        foreach (var n in new[] { "success", "source", "language", "defaultOutputFormat", "executionTime", "columns", "rows", "rowCount", "truncated", "error", "results", "messages" }) Assert.Contains(n, names);
        Assert.True(body.GetProperty("success").GetBoolean());
        Assert.Equal(("full", "sql"), (body.GetProperty("source").GetString(), body.GetProperty("language").GetString()));
        Assert.Equal("[\"n\"]", body.GetProperty("columns").GetRawText());
        Assert.Equal("[[1]]", body.GetProperty("rows").GetRawText());
        Assert.Equal((1, false), (body.GetProperty("rowCount").GetInt32(), body.GetProperty("truncated").GetBoolean()));
        Assert.Equal(JsonValueKind.Null, body.GetProperty("error").ValueKind);
        Assert.Single(body.GetProperty("results").EnumerateArray());
        Assert.Equal("[\"1 rows\"]", body.GetProperty("messages").GetRawText());
    }

    [Fact]
    public async Task Execute_KeepsItsOtherAnswers_400WithoutFields_403_200ForARefusalAndAnUnknownSource()
    {
        Assert.Equal(HttpStatusCode.BadRequest, (await Post("/execute", new { source = "full" })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post("/execute", new { query = "SELECT 1" })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post("/execute", new { source = "full", query = 5 })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post("/execute", new { source = "full", query = "SELECT 1", parameters = "x" })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post("/execute", new { source = "full", query = "SELECT 1", statement = -1 })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post("/execute", new { source = "full", query = "SELECT 1", confirmWrites = "yes" })).Status);
        Assert.Contains("data:billing", (await Post("/execute", new { source = "billing", query = "SELECT 1" })).Body.GetProperty("error").GetString());
        var readOnly = await Post("/execute", new { source = "full", query = "DELETE FROM users" });
        Assert.Equal(HttpStatusCode.OK, readOnly.Status);
        Assert.False(readOnly.Body.GetProperty("success").GetBoolean());
        Assert.Equal("read_only", readOnly.Body.GetProperty("errorCode").GetString());
        var unknown = (await Post("/execute", new { source = "zzz", query = "SELECT 1" })).Body;
        Assert.Equal(("unknown_source", false), (unknown.GetProperty("errorCode").GetString(), unknown.GetProperty("success").GetBoolean()));
    }

    [Fact]
    public async Task Execute_AFailedResultHasRowsAnEmptyArray_AndColumnsNull_AsNodeSendsIt()
    {
        var failed = (await Post("/execute", new { source = "full", query = "DELETE FROM users" })).Body;
        Assert.Equal("[]", failed.GetProperty("rows").GetRawText());
        Assert.Equal(JsonValueKind.Null, failed.GetProperty("columns").ValueKind);
        Assert.Equal((0, false), (failed.GetProperty("rowCount").GetInt32(), failed.GetProperty("truncated").GetBoolean()));
    }

    [Fact]
    public async Task Execute_ADuplicateRequestIdIs409_AnotherUsersIdIsItsOwn_AndCancelStopsTheOriginal()
    {
        var token = await ArmSlow(() => Post("/execute", new { source = "full", query = "SELECT slow", requestId = "dup-1" }));
        var firstTask = Post("/execute", new { source = "full", query = "SELECT slow", requestId = "dup-2" });
        _ = firstTask;
        var second = await Post("/execute", new { source = "full", query = "SELECT 2", requestId = "dup-1" });
        Assert.Equal(HttpStatusCode.Conflict, second.Status);
        Assert.Equal("duplicate_request", second.Body.GetProperty("errorCode").GetString());
        Assert.Equal(HttpStatusCode.OK, (await Post("/execute", new { source = "full", query = "SELECT 3", requestId = "dup-1" }, "bob")).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await Post("/cancel", new { requestId = "dup-1" })).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await Post("/cancel", new { requestId = "dup-2" })).Status);
        await Task.Delay(100);
        Assert.True(token.IsCancellationRequested);
    }

    [Fact]
    public async Task Execute_AProviderThatThrowsAnswersItsMessageOnly()
    {
        var res = await Post("/execute", new { source = "full", query = "SELECT boom" });
        Assert.Equal(HttpStatusCode.OK, res.Status);
        Assert.False(res.Body.GetProperty("success").GetBoolean());
        Assert.Equal("boom", res.Body.GetProperty("error").GetString());
        Assert.DoesNotContain("   at ", res.Body.GetRawText());
        Assert.DoesNotContain(".cs:line", res.Body.GetRawText());
    }

    // ── explain ──────────────────────────────────────────────────────────

    [Fact]
    public async Task Explain_AnswersThePlan()
    {
        var res = (await Post("/explain", new { source = "full", query = "SELECT 1" })).Body;
        Assert.True(System.Text.Json.Nodes.JsonNode.DeepEquals(
            System.Text.Json.Nodes.JsonNode.Parse("{\"source\":\"full\",\"format\":\"tree\",\"plan\":{\"label\":\"Seq Scan\",\"detail\":\"on users\",\"children\":[]},\"raw\":{\"node\":\"Seq Scan\"}}"),
            System.Text.Json.Nodes.JsonNode.Parse(res.GetRawText())), res.GetRawText());
    }

    [Fact]
    public async Task Explain_Validates400_Maps404_AndAnswers200SuccessFalseForWhatIsNotSupportedOrAllowed()
    {
        Assert.Equal(HttpStatusCode.BadRequest, (await Post("/explain", new { source = "full" })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post("/explain", new { query = "SELECT 1" })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post("/explain", new { source = "full", query = "SELECT 1", parameters = Array.Empty<int>() })).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Post("/explain", new { source = "zzz", query = "SELECT 1" })).Status);
        var lite = (await Post("/explain", new { source = "lite", query = "SELECT 1" })).Body;
        Assert.Equal(("lite", "tree", "Query plan"), (lite.GetProperty("source").GetString(), lite.GetProperty("format").GetString(), lite.GetProperty("plan").GetProperty("label").GetString()));
        var write = await Post("/explain", new { source = "full", query = "DELETE FROM users" });
        Assert.Equal((HttpStatusCode.OK, false, "read_only"), (write.Status, write.Body.GetProperty("success").GetBoolean(), write.Body.GetProperty("errorCode").GetString()));
        var several = await Post("/explain", new { source = "full", query = "SELECT 1; SELECT 2" });
        Assert.Equal((HttpStatusCode.OK, "single_statement"), (several.Status, several.Body.GetProperty("errorCode").GetString()));
    }

    // ── cancel and disconnect ────────────────────────────────────────────

    [Fact]
    public async Task Cancel_Is204ForTheOwnerAndTheRunAnswersCancelled_404ForAnotherUserAndAnUnknownId()
    {
        _full.Slow = new TaskCompletionSource<CancellationToken>();
        var pending = Post("/execute", new { source = "full", query = "SELECT slow", requestId = "cancel-1" });
        var token = await _full.Slow.Task;
        Assert.Equal(HttpStatusCode.NotFound, (await Post("/cancel", new { requestId = "cancel-1" }, "bob")).Status);
        Assert.False(token.IsCancellationRequested);
        Assert.Equal(HttpStatusCode.NotFound, (await Post("/cancel", new { requestId = "nope" })).Status);
        var cancel = await Post("/cancel", new { requestId = "cancel-1" });
        Assert.Equal(HttpStatusCode.NoContent, cancel.Status);
        Assert.Equal(string.Empty, await cancel.Raw.Content.ReadAsStringAsync());
        var result = await pending;
        Assert.Equal(HttpStatusCode.OK, result.Status);
        Assert.False(result.Body.GetProperty("success").GetBoolean());
        Assert.Equal("cancelled", result.Body.GetProperty("errorCode").GetString());
        Assert.True(token.IsCancellationRequested);
        Assert.Equal(HttpStatusCode.NotFound, (await Post("/cancel", new { requestId = "cancel-1" })).Status);
    }

    [Fact]
    public async Task Cancel_Answers400WithoutARequestId_AndStopsAnExplainToo()
    {
        Assert.Equal(HttpStatusCode.BadRequest, (await Post("/cancel", new { })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post("/cancel", new { requestId = 5 })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post("/cancel", Array.Empty<int>())).Status);
        _full.Slow = new TaskCompletionSource<CancellationToken>();
        var pending = Post("/explain", new { source = "full", query = "SELECT slow", requestId = "cancel-2" });
        await _full.Slow.Task;
        Assert.Equal(HttpStatusCode.NoContent, (await Post("/cancel", new { requestId = "cancel-2" })).Status);
        var done = await pending;
        Assert.False(done.Body.GetProperty("success").GetBoolean());
        Assert.Equal("cancelled", done.Body.GetProperty("errorCode").GetString());
    }

    [Theory]
    [InlineData("/execute", "execute", "querier")]
    [InlineData("/explain", "explain", "querier")]
    [InlineData("/export", "export", "exporter")]
    public async Task AClientThatDisconnects_AbortsTheProvidersToken_DuringASlowOperation(string url, string name, string who)
    {
        _ = name;
        _full.Slow = new TaskCompletionSource<CancellationToken>();
        var body = url == "/export" ? (object)new { source = "full", query = "SELECT slow", format = "csv" } : new { source = "full", query = "SELECT slow" };
        using var cts = new CancellationTokenSource();
        var req = new HttpRequestMessage(HttpMethod.Post, De + url) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
        req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _tokens[who]);
        var call = _h.Client.SendAsync(req, cts.Token);
        var token = await _full.Slow.Task;
        Assert.False(token.IsCancellationRequested);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
        for (var i = 0; i < 100 && !token.IsCancellationRequested; i++) await Task.Delay(50);
        Assert.True(token.IsCancellationRequested);
    }

    // ── export ───────────────────────────────────────────────────────────

    [Fact]
    public async Task Export_Is403JsonWithoutTheSourcesExportPermissions_BeforeAnyStream()
    {
        var res = await Post("/export", new { source = "full", query = "SELECT 1", format = "csv" });
        Assert.Equal(HttpStatusCode.Forbidden, res.Status);
        Assert.Contains("application/json", res.Raw.Content.Headers.ContentType!.ToString());
        Assert.Null(res.Raw.Content.Headers.ContentDisposition);
        Assert.Contains("data:export", res.Body.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Export_SetsTheHeaders_TypeAttachmentTheLimitAndNoStore()
    {
        var csv = (await Download(new { source = "full", query = "SELECT 1", format = "csv" })).Res;
        Assert.Equal(HttpStatusCode.OK, csv.StatusCode);
        Assert.Equal("text/csv; charset=utf-8", csv.Content.Headers.ContentType!.ToString());
        Assert.Matches(@"^attachment; filename=""?full-\d{8}-\d{6}\.csv""?$", csv.Content.Headers.ContentDisposition!.ToString());
        Assert.Equal("100000", csv.Headers.GetValues("X-Qd-Export-Max-Rows").Single());
        Assert.Equal("no-store", csv.Headers.CacheControl!.ToString());
        var json = (await Download(new { source = "full", query = "SELECT 1", format = "json" })).Res;
        Assert.StartsWith("application/json", json.Content.Headers.ContentType!.ToString());
        Assert.Matches(@"filename=""?full-\d{8}-\d{6}\.json""?$", json.Content.Headers.ContentDisposition!.ToString());
        var nd = (await Download(new { source = "full", query = "SELECT 1", format = "ndjson" })).Res;
        Assert.Equal("application/x-ndjson", nd.Content.Headers.ContentType!.ToString());
        Assert.EndsWith(".ndjson\"", nd.Content.Headers.ContentDisposition!.ToString().TrimEnd() + (nd.Content.Headers.ContentDisposition.ToString().EndsWith('"') ? "" : "\""));
        Assert.Equal("5", (await Download(new { source = "capped", query = "SELECT 1", format = "csv" })).Res.Headers.GetValues("X-Qd-Export-Max-Rows").Single());
        var odd = (await Download(new { source = "we ird;x", query = "SELECT 1", format = "csv" })).Res;
        Assert.Matches(@"filename=""?weirdx-\d{8}-\d{6}\.csv""?$", odd.Content.Headers.ContentDisposition!.ToString());
    }

    private const string FixtureCsv =
        "id,id,name,note,empty,data\r\n" +
        "1,10,\"a,b\",\"say \"\"hi\"\"\nbye\",,\"{\"\"a\"\":1,\"\"b\"\":[2]}\"\r\n" +
        "2,20,'=1+1,'@x,,\"[1,2]\"\r\n" +
        "3,30,plain,-12.5,,AQID\r\n";

    private static readonly string[] FixtureObjects =
    [
        "{\"id\":1,\"id_2\":10,\"name\":\"a,b\",\"note\":\"say \\\"hi\\\"\\nbye\",\"empty\":null,\"data\":{\"a\":1,\"b\":[2]}}",
        "{\"id\":2,\"id_2\":20,\"name\":\"=1+1\",\"note\":\"@x\",\"empty\":null,\"data\":[1,2]}",
        "{\"id\":3,\"id_2\":30,\"name\":\"plain\",\"note\":\"-12.5\",\"empty\":null,\"data\":{\"$binary\":\"AQID\",\"size\":3}}",
    ];

    [Fact]
    public async Task Export_WritesTheThreeFormatsByteForByteForAFixture()
    {
        var csv = await Download(new { source = "full", query = "SELECT fixture", format = "csv" });
        Assert.Equal("\uFEFF" + FixtureCsv, Text(csv.Bytes));
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, csv.Bytes.Take(3).ToArray());
        var json = Text((await Download(new { source = "full", query = "SELECT fixture", format = "json" })).Bytes);
        Assert.Equal("[\n" + string.Join(",\n", FixtureObjects) + "\n]\n", json);
        var nd = Text((await Download(new { source = "full", query = "SELECT fixture", format = "ndjson" })).Bytes);
        Assert.Equal(string.Concat(FixtureObjects.Select(o => o + "\n")), nd);
    }

    [Fact]
    public async Task Export_AnEmptyResultIsAValidFileOfEachFormat()
    {
        Assert.Equal("\uFEFF", Text((await Download(new { source = "full", query = "SELECT empty", format = "csv" })).Bytes));
        Assert.Equal("[]\n", Text((await Download(new { source = "full", query = "SELECT empty", format = "json" })).Bytes));
        Assert.Equal("", Text((await Download(new { source = "full", query = "SELECT empty", format = "ndjson" })).Bytes));
    }

    [Fact]
    public async Task Export_DeliversExactlyExportMaxRowsWhenMoreExist()
    {
        var nd = Text((await Download(new { source = "capped", query = "SELECT many", format = "ndjson" })).Bytes);
        Assert.Equal([1, 2, 3, 4, 5], nd.TrimEnd().Split('\n').Select(l => JsonSerializer.Deserialize<JsonElement>(l).GetProperty("n").GetInt32()));
        Assert.Equal(5, JsonSerializer.Deserialize<JsonElement>(Text((await Download(new { source = "capped", query = "SELECT many", format = "json" })).Bytes)).GetArrayLength());
        Assert.Equal(6, Text((await Download(new { source = "capped", query = "SELECT many", format = "csv" })).Bytes).Split("\r\n").Count(l => l.Length > 0));
        Assert.Equal(10, Text((await Download(new { source = "full", query = "SELECT many", format = "ndjson" })).Bytes).TrimEnd().Split('\n').Length);
    }

    [Fact]
    public async Task Export_AnObjectThroughBrowse_AndAQueryOfTheRealSqliteSource()
    {
        var obj = Text((await Download(new { source = "full", @object = "users", format = "ndjson" })).Bytes);
        Assert.Equal("{\"id\":1,\"email\":\"a@x.test\"}\n{\"id\":2,\"email\":\"b@x.test\"}\n", obj);
        var lite = Text((await Download(new { source = "lite", query = "SELECT id, name, note FROM users ORDER BY id", format = "csv" })).Bytes);
        Assert.Equal("\uFEFFid,name,note\r\n1,ann,\"a,b\"\r\n2,bob,'=2+2\r\n3,cyd,\r\n", lite);
    }

    [Fact]
    public async Task Export_ARefusalOrAnEarlyFailureIsJsonWithItsStatus_NeverADownload()
    {
        var cases = new (object Body, HttpStatusCode Status, string? Code)[]
        {
            (new { source = "zzz", query = "SELECT 1", format = "csv" }, HttpStatusCode.NotFound, "unknown_source"),
            (new { source = "full", @object = "nope", format = "csv" }, HttpStatusCode.NotFound, "unknown_object"),
            (new { source = "full", query = "DELETE FROM users", format = "csv" }, HttpStatusCode.OK, "read_only"),
            (new { source = "lite", @object = "nope", format = "csv" }, HttpStatusCode.NotFound, "unknown_object"),
            (new { source = "full", query = "SELECT earlyfail", format = "csv" }, HttpStatusCode.OK, null),
            (new { source = "full", query = "SELECT 1", format = "xml" }, HttpStatusCode.BadRequest, null),
            (new { source = "full", query = "SELECT 1" }, HttpStatusCode.BadRequest, null),
            (new { source = "full", format = "csv" }, HttpStatusCode.BadRequest, null),
            (new { source = "full", query = "SELECT 1", @object = "users", format = "csv" }, HttpStatusCode.BadRequest, null),
            (new { query = "SELECT 1", format = "csv" }, HttpStatusCode.BadRequest, null),
            (new { source = "full", query = "SELECT 1", format = "csv", parameters = 5 }, HttpStatusCode.BadRequest, null),
        };
        foreach (var (body, status, code) in cases)
        {
            var (res, bytes) = await Download(body);
            Assert.Equal(status, res.StatusCode);
            Assert.Contains("application/json", res.Content.Headers.ContentType!.ToString());
            Assert.Null(res.Content.Headers.ContentDisposition);
            var parsed = JsonSerializer.Deserialize<JsonElement>(Text(bytes));
            Assert.Equal(JsonValueKind.String, parsed.GetProperty("error").ValueKind);
            if (code != null) Assert.Equal(code, parsed.GetProperty("errorCode").GetString());
            if (status == HttpStatusCode.OK) Assert.False(parsed.GetProperty("success").GetBoolean());
        }
    }

    [Fact]
    public async Task Export_BreaksTheConnectionWhenTheFailureComesAfterTheFirstRows()
    {
        var req = new HttpRequestMessage(HttpMethod.Post, De + "/export") { Content = new StringContent(JsonSerializer.Serialize(new { source = "full", query = "SELECT latefail", format = "csv" }), Encoding.UTF8, "application/json") };
        req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _tokens["exporter"]);
        var received = "";
        var complete = true;
        try
        {
            using var res = await _h.Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
            received = await res.Content.ReadAsStringAsync();
        }
        catch (Exception e) when (e is HttpRequestException or IOException or HttpIOException)
        {
            complete = false;
        }
        Assert.False(complete);
        Assert.DoesNotContain("disk on fire", received);
    }

    // ── writeExport ──────────────────────────────────────────────────────

    private sealed class SlowStream : MemoryStream
    {
        public TaskCompletionSource Gate { get; } = new();
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await base.WriteAsync(buffer, cancellationToken);
            await Gate.Task;
        }
    }

    [Fact]
    public async Task WriteExport_WaitsForTheSocketWhenItIsFull()
    {
        var stream = new SlowStream();
        var writer = new DataExplorerExportWriter(DataExplorerExportFormat.Ndjson, stream);
        var first = writer.OnRowsAsync(["n"], [new object?[] { 1 }!]);
        await Task.Delay(50);
        Assert.Equal("{\"n\":1}\n", Encoding.UTF8.GetString(stream.ToArray()));
        Assert.False(first.IsCompleted);
        stream.Gate.SetResult();
        await first;
        Assert.True(first.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task WriteExport_RejectsWhenTheConnectionIsClosed()
    {
        var stream = new MemoryStream();
        stream.Dispose();
        await Assert.ThrowsAnyAsync<Exception>(() => new DataExplorerExportWriter(DataExplorerExportFormat.Csv, stream).OnRowsAsync(["n"], [new object?[] { 1 }!]));
    }

    [Fact]
    public async Task WriteExport_NamesRepeatedColumnsIdId2Id3_AndKeepsObjectRowsAsTheyAre()
    {
        var stream = new MemoryStream();
        var writer = new DataExplorerExportWriter(DataExplorerExportFormat.Ndjson, stream);
        await writer.OnRowsAsync(["id", "id", "id"], [new object?[] { 1, 2, 3 }!]);
        await writer.OnRowsAsync(null, [new Dictionary<string, object?> { ["a"] = 1 }]);
        Assert.Equal("{\"id\":1,\"id_2\":2,\"id_3\":3}\n{\"a\":1}\n", Encoding.UTF8.GetString(stream.ToArray()));
    }

    // ── MCP ──────────────────────────────────────────────────────────────

    private static readonly string[] Workbench = ["data_objects", "data_describe", "data_browse", "data_count", "data_explain"];

    private async Task<List<JsonElement>> ToolList(string who) => await Mcp.ToolsAsync(_h.Client, _tokens[who]);

    [Fact]
    public async Task Mcp_ListsTheWorkbenchToolsNextToTheOldOnes_AndHidesThemFromACallerWithoutDataQuery()
    {
        var names = (await ToolList("querier")).Select(t => t.GetProperty("name").GetString()).ToList();
        foreach (var n in new[] { "data_sources", "data_schema", "data_query" }.Concat(Workbench)) Assert.Contains(n, names);
        var bare = (await ToolList("nodata")).Select(t => t.GetProperty("name").GetString()!).Where(n => n.StartsWith("data_"));
        Assert.Empty(bare);
        foreach (var name in Workbench)
        {
            var (code, _) = await Mcp.ErrorAsync(_h.Client, "tools/call", new { name, arguments = new { source = "full", @object = "users", query = "SELECT 1" } }, _tokens["nodata"]);
            Assert.Equal(-32602, code);
        }
    }

    [Fact]
    public async Task Mcp_DescribesEachToolWithItsInputSchema()
    {
        var tools = await ToolList("querier");
        JsonElement By(string n) => tools.Single(t => t.GetProperty("name").GetString() == n);
        Assert.True(By("data_objects").GetProperty("inputSchema").GetProperty("properties").TryGetProperty("namespace", out _));
        Assert.Equal(["source"], By("data_objects").GetProperty("inputSchema").GetProperty("required").EnumerateArray().Select(r => r.GetString()));
        Assert.Equal(["source", "object"], By("data_browse").GetProperty("inputSchema").GetProperty("required").EnumerateArray().Select(r => r.GetString()));
        Assert.True(By("data_browse").GetProperty("inputSchema").GetProperty("properties").TryGetProperty("sort", out _));
        Assert.Equal(["source", "query"], By("data_explain").GetProperty("inputSchema").GetProperty("required").EnumerateArray().Select(r => r.GetString()));
        foreach (var name in Workbench) Assert.True(By(name).GetProperty("description").GetString()!.Length > 40, name);
    }

    private async Task<JsonElement> Tool(string name, object args, string who = "querier") => await Mcp.CallAsync(_h.Client, name, args, _tokens[who]);

    [Fact]
    public async Task Mcp_RunsThemThroughTheExecutor()
    {
        var objects = await Tool("data_objects", new { source = "full", size = 2 });
        Assert.False(objects.GetProperty("isError").GetBoolean());
        var s = objects.GetProperty("structuredContent");
        Assert.Equal(("full", 3), (s.GetProperty("source").GetString(), s.GetProperty("total").GetInt32()));
        Assert.Equal(2, s.GetProperty("items").GetArrayLength());
        Assert.Equal(2, (await Tool("data_describe", new { source = "full", @object = "users" })).GetProperty("structuredContent").GetProperty("fields").GetArrayLength());
        var browse = (await Tool("data_browse", new { source = "full", @object = "users" })).GetProperty("structuredContent");
        Assert.Equal(2, browse.GetProperty("rowCount").GetInt32());
        Assert.Equal(["id", "email"], browse.GetProperty("columns").EnumerateArray().Select(c => c.GetString()));
        Assert.Equal("{\"source\":\"full\",\"object\":\"users\",\"count\":2,\"estimated\":false}", (await Tool("data_count", new { source = "full", @object = "users" })).GetProperty("structuredContent").GetRawText().Replace(" ", ""));
        var explain = (await Tool("data_explain", new { source = "full", query = "SELECT 1" })).GetProperty("structuredContent");
        Assert.Equal(("tree", "Seq Scan"), (explain.GetProperty("format").GetString(), explain.GetProperty("plan").GetProperty("label").GetString()));
        var schema = (await Tool("data_schema", new { source = "restricted" })).GetProperty("structuredContent");
        Assert.Equal(["users"], schema.GetProperty("tables").EnumerateArray().Select(t => t.GetProperty("name").GetString()));
    }

    [Fact]
    public async Task Mcp_AppliesTheSameChecks_UnknownAndHiddenObjectsPermissionsReadOnlyUnsupported()
    {
        var calls = new (string Name, object Args)[]
        {
            ("data_describe", new { source = "full", @object = "x\"; DROP TABLE y; --" }), ("data_browse", new { source = "restricted", @object = "audit" }),
            ("data_count", new { source = "full", @object = "a b" }), ("data_objects", new { source = "billing" }),
            ("data_explain", new { source = "full", query = "DELETE FROM users" }), ("data_browse", new { source = "lite", @object = "nope" }),
            ("data_objects", new { source = "zzz" }),
        };
        foreach (var (name, args) in calls)
        {
            var res = await Tool(name, args);
            Assert.True(res.GetProperty("isError").GetBoolean(), name + JsonSerializer.Serialize(args));
            Assert.Equal(JsonValueKind.String, res.GetProperty("content")[0].GetProperty("text").ValueKind);
        }
    }
}
