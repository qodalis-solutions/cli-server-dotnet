using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Plugin.Reports;
using static Qodalis.Server.Tests.ReportsTestHost;

namespace Qodalis.Server.Tests;

/// <summary>Data providers (contract section 5a): the built-in <c>data-explorer</c> and <c>code</c>, and one a plugin registers.</summary>
public sealed class ReportsProvidersTests
{
    private sealed class FakeExplorer : IQdDataExplorerService
    {
        public List<QdDataExplorerRequest> Requests { get; } = [];
        public DataExplorerResult? Result { get; set; }

        public IReadOnlyList<QdDataExplorerSource> Sources() =>
        [
            new() { Name = "main", Language = DataExplorerLanguage.Sql, Dialect = DataExplorerDialect.Postgres, Description = "The main database" },
            new() { Name = "legacy", Language = DataExplorerLanguage.Sql },
            new() { Name = "docs", Language = DataExplorerLanguage.Json },
            new() { Name = "secret", Language = DataExplorerLanguage.Sql, Dialect = DataExplorerDialect.Sqlite },
        ];

        public Task<DataExplorerSchemaResult> SchemaAsync(string name, CancellationToken cancellationToken = default) => Task.FromResult(new DataExplorerSchemaResult
        {
            Source = name,
            Tables = [new DataExplorerSchemaTable { Name = "orders", Type = "table", Columns = [new() { Name = "id", Type = "integer" }, new() { Name = "placed_at", Type = "timestamptz" }, new() { Name = "total", Type = "numeric" }] }],
        });

        public Task<DataExplorerResult> ExecuteAsync(QdDataExplorerRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(Result ?? new DataExplorerResult
            {
                Success = true, Source = request.Source, Columns = ["id", "total"], Rows = [new object[] { 1, 10.5 }, new object[] { 2, 20 }], RowCount = 2,
            });
        }

        public bool CanQuery(DataExplorerCaller caller, string source) => source != "secret" && (caller.HasPermission == null || caller.HasPermission("data:query"));
    }

    private sealed class MetricsProvider : IReportDataProvider
    {
        public string Id => "metrics";
        public string Title => "Metrics";

        public Task<IReadOnlyList<ReportSourceInfo>> SourcesAsync(ReportsCaller? caller, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ReportSourceInfo>>([new ReportSourceInfo { Id = "cpu", Title = "CPU", Language = "promql", Capabilities = new ReportSourceCapabilities { Query = true, Builder = true, Schema = true } }]);

        public Task<SourceSchema?> SchemaAsync(string source, ReportsCaller? caller, CancellationToken cancellationToken) =>
            Task.FromResult<SourceSchema?>(new SourceSchema { Tables = [new SourceTable { Name = "cpu", Columns = [new SourceColumn { Name = "usage" }] }] });

        public Task<CompiledReportQuery?> CompileAsync(string source, ReportQueryModel model, IReadOnlyDictionary<string, object?> parameters, bool lenient, int maxRows, CancellationToken cancellationToken) =>
            Task.FromResult<CompiledReportQuery?>(new CompiledReportQuery { Query = $"avg({model.From.Table})", Language = "promql" });

        public bool CanUse(ReportsCaller caller, string source) => caller.Can("metrics:read");

        public Task<ExecutedDataset> ExecuteAsync(ReportDataRequest request) =>
            Task.FromResult(ExecutedDataset.Of(["t", "v"], new object?[] { "10:00", 0.5 }, new object?[] { "10:01", request.Query ?? request.Source }));
    }

    private static string Report(string id, string source, string provider = "data-explorer", string extra = "") => $$"""
    {"id":"{{id}}","title":"{{id}}","parameters":[{"key":"min","label":"Min","type":"number","default":1}],
     "datasets":[{"id":"d","source":{"provider":"{{provider}}","source":"{{source}}"{{extra}}},"columns":[{"key":"id","type":"integer"},{"key":"total","type":"number"}]}],
     "blocks":[{"id":"t","type":"table","dataset":"d"}]}
    """;

    /// <summary>The host with the fake explorer behind the <c>data-explorer</c> provider (the server's own service is the real one, with no source).</summary>
    private static async Task<ReportsTestHost> StartAsync(FakeExplorer explorer, bool metrics = false)
    {
        var h = await ReportsTestHost.StartAsync(qd: c =>
        {
            if (metrics) c.Services.AddSingleton<IReportDataProvider, MetricsProvider>();
        });
        h.Service.AddDataProvider(new DataExplorerReportProvider(() => explorer));
        return h;
    }

    private static readonly string Full = $"admin;{All},data:query,metrics:read";

    private const string Query = ",\"query\":\"SELECT id, total FROM orders WHERE total >= @min AND note <> '@ignored' -- @comment\"";

    [Fact]
    public async Task ProvidersAndSources_AreListedPerCaller()
    {
        await using var h = await StartAsync(new FakeExplorer(), metrics: true);
        var (_, providers) = await h.GetAsync($"{Api}/providers", Full);
        Assert.Equal(["code", "data-explorer", "metrics"], providers.EnumerateArray().Select(p => p.GetProperty("id").GetString()!).Order().ToArray());
        var (_, sources) = await h.GetAsync($"{Api}/sources", $"w;reports:write,data:query");
        var ids = sources.EnumerateArray().Select(s => $"{s.GetProperty("provider").GetString()}/{s.GetProperty("id").GetString()}").ToArray();
        // no reports:admin: no code sources; "secret" is hidden by the explorer's own rights; metrics needs its own permission only to use
        Assert.Contains("data-explorer/main", ids);
        Assert.DoesNotContain("data-explorer/secret", ids);
        Assert.DoesNotContain("code/app.stats", ids);
        Assert.Contains("code/app.stats", (await h.GetAsync($"{Api}/sources", Full)).Body.EnumerateArray().Select(s => $"{s.GetProperty("provider").GetString()}/{s.GetProperty("id").GetString()}"));
        var main = sources.EnumerateArray().First(s => s.GetProperty("id").GetString() == "main");
        Assert.Equal("postgres", main.GetProperty("dialect").GetString());
        Assert.True(main.GetProperty("capabilities").GetProperty("builder").GetBoolean());
        Assert.False(sources.EnumerateArray().First(s => s.GetProperty("id").GetString() == "legacy").GetProperty("capabilities").GetProperty("builder").GetBoolean());
        Assert.Equal(["metrics"], (await h.GetAsync($"{Api}/sources?provider=metrics", Full)).Body.EnumerateArray().Select(s => s.GetProperty("provider").GetString()!).Distinct().ToArray());
        Assert.Equal(HttpStatusCode.Forbidden, (await h.GetAsync($"{Api}/providers", "r;reports:read")).Status);
    }

    [Fact]
    public async Task TheSchema_AndCompile_ComeFromTheProvider()
    {
        await using var h = await StartAsync(new FakeExplorer());
        var (status, schema) = await h.GetAsync($"{Api}/sources/data-explorer/main/schema", Full);
        Assert.True(status == HttpStatusCode.OK, schema.ToString());
        Assert.Equal("orders", schema.GetProperty("tables")[0].GetProperty("name").GetString());
        Assert.Equal("unknown_source", Code((await h.GetAsync($"{Api}/sources/data-explorer/nope/schema", Full)).Body));
        Assert.Equal("unknown_source", Code((await h.GetAsync($"{Api}/sources/nope/main/schema", Full)).Body));
        Assert.Equal("source_forbidden", Code((await h.GetAsync($"{Api}/sources/data-explorer/secret/schema", Full)).Body));
        Assert.Equal("schema_unsupported", Code((await h.GetAsync($"{Api}/sources/code/app.stats/schema", Full)).Body));

        var model = new { from = new { table = "orders" }, columns = new[] { new { column = "id" }, new { column = "total" } }, where = new[] { new { column = "total", op = ">=", value = (object)new { param = "min" } } } };
        var (ok, compiled) = await h.PostAsync($"{Api}/compile", new { provider = "data-explorer", source = "main", model }, Full);
        Assert.True(ok == HttpStatusCode.OK, compiled.ToString());
        Assert.Equal("sql", compiled.GetProperty("language").GetString());
        Assert.Equal("SELECT \"orders\".\"id\" AS \"id\", \"orders\".\"total\" AS \"total\" FROM \"orders\" WHERE \"orders\".\"total\" >= @p0", compiled.GetProperty("query").GetString());
        Assert.True(compiled.GetProperty("parameters").TryGetProperty("p0", out _));
        // a source with no dialect has no builder
        var (bad, error) = await h.PostAsync($"{Api}/compile", new { provider = "data-explorer", source = "legacy", model }, Full);
        Assert.Equal(HttpStatusCode.BadRequest, bad);
        Assert.Equal("builder_unsupported", Code(error));
        Assert.Equal("builder_unsupported", Code((await h.PostAsync($"{Api}/compile", new { provider = "code", source = "app.stats", model }, Full)).Body));
        Assert.Equal(HttpStatusCode.NotFound, (await h.PostAsync($"{Api}/compile", new { provider = "data-explorer", source = "ghost", model }, Full)).Status);
    }

    [Fact]
    public async Task ADataExplorerQuery_BindsOnlyTheNamesItUses_WithTheReportsOrigin()
    {
        var explorer = new FakeExplorer();
        await using var h = await StartAsync(explorer);
        Assert.Equal(HttpStatusCode.Created, (await h.PostAsync(Api, Report("orders", "main", extra: Query), $"w;{All},data:query")).Status);
        var (status, run) = await h.PostAsync($"{Api}/orders/run", new { @params = new { min = 5 } }, Full);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(2, run.GetProperty("datasets").GetProperty("d").GetProperty("rowCount").GetInt32());
        var request = Assert.Single(explorer.Requests);
        Assert.Equal("main", request.Source);
        Assert.Equal(["min"], request.Parameters!.Keys.ToArray());
        Assert.Equal(5.0, Convert.ToDouble(request.Parameters["min"]));
        Assert.Equal("reports", request.Origin);
        Assert.Equal(50000, request.MaxRows);
        Assert.InRange(request.TimeoutMs!.Value, 1, 60000);
    }

    [Fact]
    public async Task ABuilderDataset_CompilesWithTheSourcesDialect_AndRuns()
    {
        var explorer = new FakeExplorer();
        await using var h = await StartAsync(explorer);
        var model = ",\"model\":{\"from\":{\"table\":\"orders\"},\"columns\":[{\"column\":\"id\"},{\"column\":\"total\"}],\"where\":[{\"column\":\"total\",\"op\":\">=\",\"value\":{\"param\":\"min\"}}]}";
        Assert.Equal(HttpStatusCode.Created, (await h.PostAsync(Api, Report("built", "main", extra: model), Full)).Status);
        Assert.Equal(HttpStatusCode.OK, (await h.PostAsync($"{Api}/built/run", new { @params = new { min = 3 } }, Full)).Status);
        var request = Assert.Single(explorer.Requests);
        Assert.Contains("\"orders\".\"total\" >= @p0", request.Query);
        Assert.Equal(3.0, Convert.ToDouble(request.Parameters!["p0"]));
        // on a source without a dialect the builder is refused when the report is saved
        var (status, error) = await h.PostAsync(Api, Report("nobuilder", "legacy", extra: model), Full);
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("builder_unsupported", Code(error));
    }

    [Fact]
    public async Task SavingAReport_ChecksTheProviderTheSourceAndWhatItOffers()
    {
        await using var h = await StartAsync(new FakeExplorer());
        Assert.Equal("unknown_source", Code((await h.PostAsync(Api, Report("a", "main", "nope"), Full)).Body));
        Assert.Equal("unknown_source", Code((await h.PostAsync(Api, Report("b", "ghost"), Full)).Body));
        Assert.Equal("source_forbidden", Code((await h.PostAsync(Api, Report("c", "secret", extra: Query), Full)).Body));
        Assert.Equal("source_forbidden", Code((await h.PostAsync(Api, Report("d", "main", extra: Query), $"w;reports:read,reports:write")).Body));
        Assert.Equal("query_unsupported", Code((await h.PostAsync(Api, Report("e", "app.stats", "code", ",\"query\":\"SELECT 1\""), Full)).Body));
        Assert.Equal("builder_unsupported", Code((await h.PostAsync(Api, Report("f", "app.stats", "code", ",\"model\":{\"from\":{\"table\":\"t\"},\"columns\":[{\"column\":\"c\"}]}"), Full)).Body));
        Assert.Equal(HttpStatusCode.BadRequest, (await h.PostAsync(Api, Report("g", "main", extra: ",\"query\":\"SELECT 1\",\"model\":{\"from\":{\"table\":\"t\"},\"columns\":[{\"column\":\"c\"}]}"), Full)).Status);
    }

    [Fact]
    public async Task AnExplorerRefusal_BecomesTheDatasetsError()
    {
        var explorer = new FakeExplorer { Result = new DataExplorerResult { Success = false, Source = "main", Error = "no such column", ErrorCode = "masked_column" } };
        await using var h = await StartAsync(explorer);
        await h.PostAsync(Api, Report("masked", "main", extra: Query), Full);
        var (_, run) = await h.PostAsync($"{Api}/masked/run", null, Full);
        Assert.Equal("failed", run.GetProperty("status").GetString());
        Assert.Equal("source_forbidden", run.GetProperty("datasets").GetProperty("d").GetProperty("error").GetProperty("code").GetString());
        explorer.Result = new DataExplorerResult { Success = false, Source = "main", Error = "boom" };
        var (_, again) = await h.PostAsync($"{Api}/masked/run", null, Full);
        Assert.Equal("dataset_failed", again.GetProperty("datasets").GetProperty("d").GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task AProviderAPluginRegistered_IsListedCompilesAndRuns()
    {
        await using var h = await StartAsync(new FakeExplorer(), metrics: true);
        Assert.Contains("metrics/cpu", (await h.GetAsync($"{Api}/sources", Full)).Body.EnumerateArray().Select(s => $"{s.GetProperty("provider").GetString()}/{s.GetProperty("id").GetString()}"));
        var (_, compiled) = await h.PostAsync($"{Api}/compile", new { provider = "metrics", source = "cpu", model = new { from = new { table = "cpu" }, columns = new[] { new { column = "usage" } } } }, Full);
        Assert.Equal("promql", compiled.GetProperty("language").GetString());
        Assert.Equal("avg(cpu)", compiled.GetProperty("query").GetString());
        Assert.Equal(HttpStatusCode.Created, (await h.PostAsync(Api, """
        {"id":"load","title":"Load","parameters":[],"datasets":[{"id":"d","source":{"provider":"metrics","source":"cpu","query":"rate(cpu[5m])"},"columns":[{"key":"t","type":"string"},{"key":"v","type":"string"}]}],"blocks":[{"id":"t","type":"table","dataset":"d"}]}
        """, $"w;{All},metrics:read")).Status);
        // CanUse is the provider's own
        Assert.Equal("source_forbidden", Code((await h.PostAsync(Api, """
        {"id":"load2","title":"Load","parameters":[],"datasets":[{"id":"d","source":{"provider":"metrics","source":"cpu"},"columns":[{"key":"t","type":"string"}]}],"blocks":[]}
        """, "w;reports:read,reports:write")).Body));
        var (_, run) = await h.PostAsync($"{Api}/load/run", null, Full);
        Assert.Equal("rate(cpu[5m])", run.GetProperty("datasets").GetProperty("d").GetProperty("rows")[1][1].GetString());
    }

    [Fact]
    public async Task ACodeReport_RunsHandlers_WithTheResolvedParameters()
    {
        ReportHandlerContext? seen = null;
        IReadOnlyDictionary<string, object?>? seenParams = null;
        await using var h = await StartAsync(new FakeExplorer());
        h.Service.AddDataSource("app.spy", (p, ctx) =>
        {
            seenParams = p;
            seen = ctx;
            return Task.FromResult(Stats(("2026-12-10", 1)));
        });
        h.Service.Add(Def(SalesJson.Replace("\"id\":\"sales\"", "\"id\":\"spy\"").Replace("app.stats", "app.spy")));
        await h.PostAsync($"{Api}/spy/run", new { @params = new { range = "last-7-days" }, timeZone = "Europe/Chisinau" }, Full);
        Assert.IsType<ReportRange>(seenParams!["range"]);
        Assert.Equal("Europe/Chisinau", seen!.TimeZone);
        Assert.Equal(50000, seen.MaxRows);
        Assert.Equal("admin", seen.User);
        Assert.NotNull(seen.Services);
    }
}
