using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Mcp;
using Qodalis.Server.Plugin.Reports;
using Qodalis.Server.Security;
using static Qodalis.Server.Tests.ReportsTestHost;

namespace Qodalis.Server.Tests;

/// <summary>The reports MCP tools: the read tools, the authoring tools (create, update, delete, preview, compile, sources, schema) and the schedule tools.</summary>
public sealed class ReportsMcpTests
{
    private static readonly string[] ReadTools = ["reports_compile", "reports_export", "reports_get", "reports_list", "reports_origins", "reports_providers", "reports_run", "reports_run_status", "reports_schema", "reports_sources"];
    private static readonly string[] WriteTools = ["reports_create", "reports_delete", "reports_preview", "reports_schedule_create", "reports_schedule_delete", "reports_schedule_update", "reports_update"];

    private sealed class FakeExplorer : IQdDataExplorerService
    {
        public IReadOnlyList<QdDataExplorerSource> Sources() =>
        [
            new() { Name = "main", Language = DataExplorerLanguage.Sql, Dialect = DataExplorerDialect.Postgres, Description = "The main database" },
            new() { Name = "legacy", Language = DataExplorerLanguage.Sql },
        ];

        public Task<DataExplorerSchemaResult> SchemaAsync(string name, CancellationToken cancellationToken = default) => Task.FromResult(new DataExplorerSchemaResult
        {
            Source = name,
            Tables = [new DataExplorerSchemaTable { Name = "orders", Type = "table", Columns = [new() { Name = "id", Type = "integer" }, new() { Name = "total", Type = "numeric" }] }],
        });

        public Task<DataExplorerResult> ExecuteAsync(QdDataExplorerRequest request, CancellationToken cancellationToken = default) => Task.FromResult(new DataExplorerResult
        {
            Success = true, Source = request.Source, Columns = ["id", "total"], Rows = [new object[] { 1, 10.5 }, new object[] { 2, 20 }], RowCount = 2,
        });

        public bool CanQuery(DataExplorerCaller caller, string source) => caller.HasPermission == null || caller.HasPermission("data:query");
    }

    private static async Task<ReportsTestHost> StartAsync(bool mcp = false, bool readOnly = false)
    {
        var h = await ReportsTestHost.StartAsync(qd: c =>
        {
            if (mcp) c.AddMcp(o => o.ReadOnly = readOnly);
        });
        h.Service.AddDataProvider(new DataExplorerReportProvider(() => new FakeExplorer()));
        return h;
    }

    private const string Writer = "reports:read,reports:run,reports:write,data:query";
    private const string Everything = $"{Writer},reports:schedule,reports:admin";

    private static McpToolContext Context(ReportsTestHost h, string permissions) =>
        new(new QdPrincipal("u", "mcp-user", permissions.Split(',')), h.Inner.Host.Services);

    private static async Task<McpToolResult> CallAsync(ReportsTestHost h, string tool, JsonObject args, string permissions = Everything)
    {
        var provider = h.Inner.Host.Services.GetServices<IMcpToolProvider>().OfType<ReportsMcpToolProvider>().Single();
        var context = Context(h, permissions);
        var definition = (await provider.GetToolsAsync(context, CancellationToken.None)).Single(t => t.Name == tool);
        Assert.Null(McpSchema.Validate(definition.InputSchema, args));
        return await definition.CallAsync(args, context, CancellationToken.None);
    }

    private static JsonObject Definition(string id = "orders", string source = "main", string columnsJson = """[{"key":"id","type":"integer"},{"key":"total","type":"number"}]""") =>
        JsonNode.Parse($$"""
        {"id":"{{id}}","title":"Orders","category":"Sales","parameters":[{"key":"min","label":"Min","type":"number","default":1}],
         "datasets":[{"id":"d","source":{"provider":"data-explorer","source":"{{source}}","query":"SELECT id, total FROM orders WHERE total >= @min"},"columns":{{columnsJson}}}],
         "blocks":[{"id":"total","type":"stat","dataset":"d","value":"total","aggregate":"sum","label":"Total"},{"id":"t","type":"table","dataset":"d"}]}
        """)!.AsObject();

    private static async Task<JsonElement> RpcAsync(ReportsTestHost h, string method, object? @params, string user)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, Mcp.Path) { Content = new StringContent(Mcp.Request(method, @params), Encoding.UTF8, "application/json") };
        request.Headers.Add("X-Test-User", user);
        var response = await h.Client.SendAsync(request);
        Assert.Equal(200, (int)response.StatusCode);
        return JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync());
    }

    private static async Task<string[]> ListedAsync(ReportsTestHost h, string permissions) =>
        (await RpcAsync(h, "tools/list", null, $"u;{permissions}")).GetProperty("result").GetProperty("tools").EnumerateArray()
            .Select(t => t.GetProperty("name").GetString()!).Where(n => n.StartsWith("reports_")).Order().ToArray();

    [Fact]
    public async Task TheToolList_FollowsThePermissions()
    {
        await using var h = await StartAsync(mcp: true);
        Assert.Equal(["reports_get", "reports_list", "reports_run_status"], await ListedAsync(h, "reports:read"));
        Assert.Equal(["reports_export", "reports_get", "reports_list", "reports_run", "reports_run_status"], await ListedAsync(h, "reports:read,reports:run"));
        // reports_origins needs reports:admin, like the definition sources API
        Assert.Equal(ReadTools.Where(t => t != "reports_origins").Concat(WriteTools.Where(t => !t.StartsWith("reports_schedule"))).Order().ToArray(), await ListedAsync(h, Writer));
        Assert.Equal(ReadTools.Concat(WriteTools).Order().ToArray(), await ListedAsync(h, Everything));
        Assert.Equal(["reports_schedule_create", "reports_schedule_delete", "reports_schedule_update"], await ListedAsync(h, "reports:schedule"));
    }

    [Fact]
    public async Task AReadOnlyEndpoint_HidesAndRefusesTheWriteTools()
    {
        await using var h = await StartAsync(mcp: true, readOnly: true);
        Assert.Equal(ReadTools, await ListedAsync(h, Everything));
        var call = await RpcAsync(h, "tools/call", new { name = "reports_create", arguments = Definition() }, $"u;{Everything}");
        Assert.Contains("read-only", call.GetProperty("error").GetProperty("message").GetString());
        Assert.Null(await h.Store.GetDefinitionAsync("orders"));
    }

    [Fact]
    public async Task TheWriteTools_HaveNoReadOnlyHint_TheReadTools_Do_ReportsCompileOnlyConvertsAModel()
    {
        await using var h = await StartAsync();
        var provider = h.Inner.Host.Services.GetServices<IMcpToolProvider>().OfType<ReportsMcpToolProvider>().Single();
        var tools = await provider.GetToolsAsync(Context(h, Everything), CancellationToken.None);
        Assert.Equal(ReadTools.Concat(WriteTools).Order().ToArray(), tools.Select(t => t.Name).Order().ToArray());
        Assert.All(tools.Where(t => ReadTools.Contains(t.Name)), t => Assert.True(t.Annotations?.ReadOnlyHint));
        Assert.All(tools.Where(t => WriteTools.Contains(t.Name)), t => Assert.NotEqual(true, t.Annotations?.ReadOnlyHint));
        Assert.All(tools, t => Assert.Equal("object", t.InputSchema["type"]!.GetValue<string>()));
    }

    [Fact]
    public async Task Create_Get_Update_Delete_RoundTrip_WithAStaleVersionRefused()
    {
        await using var h = await StartAsync();
        var created = await CallAsync(h, "reports_create", Definition());
        Assert.False(created.IsError, created.Text);
        Assert.Equal(1, created.Structured!["version"]!.GetValue<int>());
        Assert.Equal("ui", created.Structured["origin"]!.GetValue<string>());
        Assert.NotNull(await h.Store.GetDefinitionAsync("orders"));

        var taken = await CallAsync(h, "reports_create", Definition());
        Assert.True(taken.IsError);
        Assert.Equal("id_taken", taken.Structured!["code"]!.GetValue<string>());

        var changed = Definition();
        changed["title"] = "Orders 2";
        changed["version"] = 1;
        var updated = await CallAsync(h, "reports_update", changed);
        Assert.False(updated.IsError, updated.Text);
        Assert.Equal(2, updated.Structured!["version"]!.GetValue<int>());
        Assert.Equal("Orders 2", (await CallAsync(h, "reports_get", new JsonObject { ["id"] = "orders" })).Structured!["title"]!.GetValue<string>());

        var stale = await CallAsync(h, "reports_update", changed);
        Assert.True(stale.IsError);
        Assert.Equal("stale_version", stale.Structured!["code"]!.GetValue<string>());
        Assert.Equal(2, stale.Structured["version"]!.GetValue<int>());
        Assert.Equal(stale.Structured["error"]!.GetValue<string>(), stale.Text); // no path: just the message

        var code = await CallAsync(h, "reports_delete", new JsonObject { ["id"] = "sales" });
        Assert.Equal("code_report", code.Structured!["code"]!.GetValue<string>());
        var deleted = await CallAsync(h, "reports_delete", new JsonObject { ["id"] = "orders" });
        Assert.False(deleted.IsError, deleted.Text);
        Assert.Equal("orders", deleted.Structured!["deleted"]!.GetValue<string>());
        Assert.Null(await h.Store.GetDefinitionAsync("orders"));
        Assert.Equal("not_found", (await CallAsync(h, "reports_delete", new JsonObject { ["id"] = "orders" })).Structured!["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task ADefinitionError_CarriesTheCodeThePathAndTheMessage()
    {
        await using var h = await StartAsync();
        var bad = Definition();
        bad["blocks"]!.AsArray()[0]!["value"] = "nope";
        var result = await CallAsync(h, "reports_create", bad);
        Assert.True(result.IsError);
        Assert.Equal("invalid_definition", result.Structured!["code"]!.GetValue<string>());
        Assert.Equal("blocks[0].value", result.Structured["path"]!.GetValue<string>());
        Assert.Contains("nope", result.Structured["error"]!.GetValue<string>());
        // the text is `<path>: <message>`, nothing else; the structured content is { error, code, path }
        Assert.Equal($"blocks[0].value: {result.Structured["error"]!.GetValue<string>()}", result.Text);
        Assert.DoesNotContain("code:", result.Text);
        Assert.Contains("nope", result.Text);
        Assert.Equal(["code", "error", "path"], result.Structured.Select(p => p.Key).Order().ToArray());
        Assert.Null(await h.Store.GetDefinitionAsync("orders"));

        var preview = await CallAsync(h, "reports_preview", new JsonObject { ["definition"] = bad });
        Assert.Equal("blocks[0].value", preview.Structured!["path"]!.GetValue<string>());
    }

    [Fact]
    public async Task Preview_RunsAnUnsavedDefinition_WithItsParams()
    {
        await using var h = await StartAsync();
        var result = await CallAsync(h, "reports_preview", new JsonObject { ["definition"] = Definition(), ["params"] = new JsonObject { ["min"] = 5 } });
        Assert.False(result.IsError, result.Text);
        Assert.Equal("completed", result.Structured!["status"]!.GetValue<string>());
        Assert.Equal(2, result.Structured["datasets"]!["d"]!["rowCount"]!.GetValue<int>());
        Assert.Equal(2, result.Structured["datasets"]!["d"]!["rows"]!.AsArray().Count);
        Assert.Equal(30.5, result.Structured["stats"]!["total"]!["value"]!.GetValue<double>());
        Assert.Null(await h.Store.GetDefinitionAsync("orders"));
    }

    [Fact]
    public async Task Preview_ReturnsAtMostFiftyRowsOfEachDataset()
    {
        await using var h = await ReportsTestHost.StartAsync(o => o.AddDataSource("app.many", (p, ctx) =>
            Task.FromResult(ExecutedDataset.Of(["n"], Enumerable.Range(1, 120).Select(i => new object?[] { i }).ToArray()))));
        var definition = JsonNode.Parse("""
        {"id":"many","title":"Many","datasets":[{"id":"d","source":{"provider":"code","source":"app.many"},"columns":[{"key":"n","type":"integer"}]}],"blocks":[{"id":"t","type":"table","dataset":"d"}]}
        """)!.AsObject();
        var result = await CallAsync(h, "reports_preview", new JsonObject { ["definition"] = definition });
        Assert.False(result.IsError, result.Text);
        Assert.Equal(120, result.Structured!["datasets"]!["d"]!["rowCount"]!.GetValue<int>());
        Assert.Equal(ReportsMcpToolProvider.McpRows, result.Structured["datasets"]!["d"]!["rows"]!.AsArray().Count);
    }

    [Fact]
    public async Task Providers_Sources_AndSchema_ComeFromTheProviders()
    {
        await using var h = await StartAsync();
        var providers = await CallAsync(h, "reports_providers", []);
        Assert.Equal(["code", "data-explorer"], providers.Structured!["items"]!.AsArray().Select(p => p!["id"]!.GetValue<string>()).Order().ToArray());

        var sources = await CallAsync(h, "reports_sources", new JsonObject { ["provider"] = "data-explorer" });
        var ids = sources.Structured!["items"]!.AsArray().Select(s => s!["id"]!.GetValue<string>()).Order().ToArray();
        Assert.Equal(["legacy", "main"], ids);
        Assert.True(sources.Structured["items"]!.AsArray().First(s => s!["id"]!.GetValue<string>() == "main")!["capabilities"]!["builder"]!.GetValue<bool>());
        // without reports:admin the code sources are not listed
        var all = await CallAsync(h, "reports_sources", [], Writer);
        Assert.DoesNotContain("app.stats", all.Structured!["items"]!.AsArray().Select(s => s!["id"]!.GetValue<string>()));
        Assert.Contains("app.stats", (await CallAsync(h, "reports_sources", [])).Structured!["items"]!.AsArray().Select(s => s!["id"]!.GetValue<string>()));

        var schema = await CallAsync(h, "reports_schema", new JsonObject { ["provider"] = "data-explorer", ["source"] = "main" });
        Assert.Equal("orders", schema.Structured!["tables"]![0]!["name"]!.GetValue<string>());
        var ghost = await CallAsync(h, "reports_schema", new JsonObject { ["provider"] = "data-explorer", ["source"] = "ghost" });
        Assert.Equal("unknown_source", ghost.Structured!["code"]!.GetValue<string>());
        // the error names the sources the caller may use, and the providers when the provider is unknown
        Assert.Contains("unknown source \"ghost\" of the provider \"data-explorer\"; sources: ", ghost.Text);
        Assert.Contains("main", ghost.Text);
        Assert.DoesNotContain("app.stats", (await CallAsync(h, "reports_schema", new JsonObject { ["provider"] = "data-explorer", ["source"] = "ghost" }, Writer)).Text);
        var noProvider = await CallAsync(h, "reports_schema", new JsonObject { ["provider"] = "nope", ["source"] = "x" });
        Assert.Contains("unknown data provider \"nope\"; providers: ", noProvider.Text);
        Assert.Contains("data-explorer", noProvider.Text);
        Assert.Equal("", ReportsService.ValidList("x", []));
        Assert.Equal("; x: a, b", ReportsService.ValidList("x", ["b", "a"]));
        Assert.EndsWith(", …", ReportsService.ValidList("x", [.. Enumerable.Range(0, 25).Select(i => $"v{i:00}")]));
    }

    [Fact]
    public async Task Compile_TurnsAModelIntoAQuery_AndRefusesASourceWithoutABuilder()
    {
        await using var h = await StartAsync();
        var model = JsonNode.Parse("""{"from":{"table":"orders"},"columns":[{"column":"id"},{"column":"total"}],"where":[{"column":"total","op":">=","value":{"param":"min"}}]}""")!;
        var compiled = await CallAsync(h, "reports_compile", new JsonObject { ["provider"] = "data-explorer", ["source"] = "main", ["model"] = model.DeepClone() });
        Assert.False(compiled.IsError, compiled.Text);
        Assert.Equal("sql", compiled.Structured!["language"]!.GetValue<string>());
        Assert.StartsWith("SELECT \"orders\".\"id\" AS \"id\"", compiled.Structured["query"]!.GetValue<string>());
        Assert.NotNull(compiled.Structured["parameters"]);
        var legacy = await CallAsync(h, "reports_compile", new JsonObject { ["source"] = "legacy", ["model"] = model.DeepClone() });
        Assert.Equal("builder_unsupported", legacy.Structured!["code"]!.GetValue<string>());
        var broken = await CallAsync(h, "reports_compile", new JsonObject { ["source"] = "main", ["model"] = new JsonObject { ["from"] = new JsonObject { ["table"] = "orders" }, ["columns"] = new JsonArray() } });
        Assert.True(broken.IsError);
        Assert.NotNull(broken.Structured!["code"]);
    }

    [Fact]
    public async Task ASchedule_IsCreatedUpdatedAndDeleted()
    {
        await using var h = await StartAsync();
        var created = await CallAsync(h, "reports_schedule_create", new JsonObject { ["reportId"] = "sales", ["name"] = "Daily", ["cron"] = "0 8 * * *", ["formats"] = new JsonArray("csv") });
        Assert.False(created.IsError, created.Text);
        var id = created.Structured!["id"]!.GetValue<string>();
        Assert.Equal("Daily", created.Structured["name"]!.GetValue<string>());
        Assert.Single(await h.Store.ListSchedulesAsync("sales"));

        var updated = await CallAsync(h, "reports_schedule_update", new JsonObject { ["reportId"] = "sales", ["scheduleId"] = id, ["cron"] = "30 9 * * 1", ["enabled"] = false });
        Assert.False(updated.IsError, updated.Text);
        Assert.Equal("30 9 * * 1", updated.Structured!["cron"]!.GetValue<string>());
        Assert.False(updated.Structured["enabled"]!.GetValue<bool>());
        Assert.Equal("Daily", updated.Structured["name"]!.GetValue<string>());

        var bad = await CallAsync(h, "reports_schedule_create", new JsonObject { ["reportId"] = "sales", ["name"] = "Bad", ["cron"] = "nope" });
        Assert.Equal("cron", bad.Structured!["path"]!.GetValue<string>());

        var deleted = await CallAsync(h, "reports_schedule_delete", new JsonObject { ["reportId"] = "sales", ["scheduleId"] = id });
        Assert.False(deleted.IsError, deleted.Text);
        Assert.Empty(await h.Store.ListSchedulesAsync("sales"));
        Assert.True((await CallAsync(h, "reports_schedule_delete", new JsonObject { ["reportId"] = "sales", ["scheduleId"] = id })).IsError);
    }

    [Fact]
    public async Task WithoutThePermission_TheToolsAreRefused()
    {
        await using var h = await StartAsync();
        foreach (var (tool, args) in new (string, JsonObject)[]
                 {
                     ("reports_create", Definition()), ("reports_preview", new JsonObject { ["definition"] = Definition() }), ("reports_providers", []),
                     ("reports_sources", []), ("reports_delete", new JsonObject { ["id"] = "sales" }),
                 })
        {
            var denied = await CallAsync(h, tool, args, "reports:read,reports:run,reports:schedule");
            Assert.True(denied.IsError, tool);
            Assert.Contains("reports:write", denied.Text);
        }
        var schedule = await CallAsync(h, "reports_schedule_create", new JsonObject { ["reportId"] = "sales", ["name"] = "x", ["cron"] = "0 8 * * *" }, Writer);
        Assert.True(schedule.IsError);
        Assert.Contains("reports:schedule", schedule.Text);
        Assert.Null(await h.Store.GetDefinitionAsync("orders"));
    }

    [Fact]
    public async Task ACodeSource_NeedsReportsAdmin()
    {
        await using var h = await StartAsync();
        var onCode = JsonNode.Parse("""
        {"id":"codey","title":"Codey","datasets":[{"id":"d","source":{"provider":"code","source":"app.stats"},"columns":[{"key":"day","type":"date"},{"key":"n","type":"integer"}]}],"blocks":[{"id":"t","type":"table","dataset":"d"}]}
        """)!.AsObject();
        var denied = await CallAsync(h, "reports_create", onCode.DeepClone().AsObject(), Writer);
        Assert.True(denied.IsError);
        Assert.Equal("source_forbidden", denied.Structured!["code"]!.GetValue<string>());
        Assert.Contains("reports:admin", denied.Text);
        Assert.True((await CallAsync(h, "reports_preview", new JsonObject { ["definition"] = onCode.DeepClone() }, Writer)).IsError);
        Assert.False((await CallAsync(h, "reports_create", onCode, $"{Writer},reports:admin")).IsError);
    }

    [Fact]
    public async Task TheAuditLog_KeepsTheChangesOfTheTools()
    {
        await using var h = await StartAsync();
        Assert.False((await CallAsync(h, "reports_create", Definition())).IsError);
        Assert.False((await CallAsync(h, "reports_delete", new JsonObject { ["id"] = "orders" })).IsError);
        var audit = h.Inner.Host.Services.GetRequiredService<Qodalis.Server.Abstractions.Audit.IAuditStore>();
        var events = (await audit.GetEntriesAsync()).Select(e => e.Event).ToList();
        Assert.Contains("reports.report.create", events);
        Assert.Contains("reports.report.delete", events);
    }
}
