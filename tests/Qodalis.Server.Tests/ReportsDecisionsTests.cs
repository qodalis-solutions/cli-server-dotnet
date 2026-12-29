using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Plugin.Reports;
using static Qodalis.Server.Tests.ReportsTestHost;

namespace Qodalis.Server.Tests;

/// <summary>Contract section 15, decisions 27-29: schema_unsupported, the old definition shape, one stat-format rule.</summary>
public sealed class ReportsDecisionsTests
{
    private sealed class NoSchemaProvider : IReportDataProvider
    {
        public string Id => "bare";
        public string Title => "Bare";
        public Task<IReadOnlyList<ReportSourceInfo>> SourcesAsync(ReportsCaller? caller, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ReportSourceInfo>>([new ReportSourceInfo { Id = "x", Title = "X", Capabilities = new ReportSourceCapabilities { Query = true } }]);
        public bool CanUse(ReportsCaller caller, string source) => true;
        public Task<ExecutedDataset> ExecuteAsync(ReportDataRequest request) => Task.FromResult(Stats(("2026-12-10", 1)));
    }

    [Fact]
    public async Task ASourceWithoutASchema_AnswersSchemaUnsupported()
    {
        await using var h = await StartAsync(qd: c => c.Services.AddSingleton<IReportDataProvider, NoSchemaProvider>());
        var (status, error) = await h.GetAsync($"{Api}/sources/bare/x/schema", Admin);
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("schema_unsupported", Code(error));
    }

    [Fact]
    public async Task TheFirstSourceShape_IsUpgradedWhenImportedOrSaved()
    {
        await using var h = await StartAsync();
        var old = JsonNode.Parse(SalesJson.Replace("\"id\":\"sales\"", "\"id\":\"old\"").Replace("{\"provider\":\"code\",\"source\":\"app.stats\"}", "{\"kind\":\"handler\",\"handler\":\"app.stats\"}"))!;
        var (status, saved) = await h.PostAsync($"{Api}/import", new { definition = old }, Admin);
        Assert.Equal(HttpStatusCode.Created, status);
        var source = saved.GetProperty("datasets")[0].GetProperty("source");
        Assert.Equal("code", source.GetProperty("provider").GetString());
        Assert.Equal("app.stats", source.GetProperty("source").GetString());
        Assert.False(source.TryGetProperty("kind", out _));
        var query = JsonNode.Parse(SalesJson.Replace("\"id\":\"sales\"", "\"id\":\"oldq\"").Replace("{\"provider\":\"code\",\"source\":\"app.stats\"}", "{\"kind\":\"query\",\"source\":\"main\",\"query\":\"SELECT 1\"}"))!;
        var upgraded = ReportsValidation.Validate(query);
        Assert.Equal("data-explorer", upgraded.Datasets[0].Source.Provider);
        Assert.Equal("SELECT 1", upgraded.Datasets[0].Source.Query);
    }

    [Fact]
    public void AStat_BlockFormatWins_ColumnGivesDecimalsAndCurrency_CurrencyColumnTakesTheFirstRow()
    {
        var column = new ReportColumn { Key = "n", Type = "number", Format = "number", Currency = "USD", Decimals = 1 };
        var result = new ReportDatasetResult { Columns = [column], Rows = [[5]] };
        Assert.Equal("5.0", ReportsFormat.Stat(5.0, new ReportBlock(), result, column));
        Assert.Equal("5.0 USD", ReportsFormat.Stat(5.0, new ReportBlock { Format = "currency" }, result, column));
        var multi = new ReportColumn { Key = "n", Type = "number", Format = "currency", CurrencyColumn = "cur", Decimals = 2 };
        var rows = new ReportDatasetResult { Columns = [multi, new ReportColumn { Key = "cur", Type = "string" }], Rows = [[1.5, "SEK"], [2.5, "NOK"]] };
        Assert.Equal("4.00 SEK", ReportsFormat.Stat(4.0, new ReportBlock(), rows, multi));
        Assert.Equal("–", ReportsFormat.Stat(null, new ReportBlock(), rows, multi));
    }
}
