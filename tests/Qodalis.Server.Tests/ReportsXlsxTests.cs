using ClosedXML.Excel;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Reports;
using Qodalis.Server.Plugin.Reports.Xlsx;
using Qodalis.Server.Plugins;

namespace Qodalis.Server.Tests;

public class ReportsXlsxTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-19T10:30:00Z");
    private static readonly XlsxReportExporter Xlsx = new();

    private static ReportDefinition Def() => new()
    {
        Id = "sales",
        Title = "Sales report",
        Description = "Per plan",
        Origin = "code",
        Version = 1,
        Parameters =
        [
            new ReportParameter { Key = "range", Label = "Range", Type = "dateRange" },
            new ReportParameter { Key = "plan", Label = "Plan", Type = "string" },
        ],
        Datasets = [new ReportDataset { Id = "orders", Source = new ReportDatasetSource { Provider = "code", Source = "h" } }],
        Blocks =
        [
            new ReportBlock { Id = "total", Type = "stat", Dataset = "orders", Value = "amount", Aggregate = "sum", Label = "Revenue" },
            new ReportBlock { Id = "trend", Type = "chart", Dataset = "orders", Title = "Revenue per day", Chart = new ReportChart { Kind = "line", X = "at", Series = [new ReportChartSeries { Column = "amount" }] } },
        ],
    };

    private static ReportColumn C(string key, string type, string? label = null, string? format = null, string? currency = null, string? currencyColumn = null, bool hidden = false) =>
        new() { Key = key, Type = type, Label = label, Format = format, Currency = currency, CurrencyColumn = currencyColumn, Hidden = hidden ? true : null };

    private static ExecutedDataset Orders() => new()
    {
        Columns =
        [
            C("id", "integer", "Id"), C("note", "string", "Note"), C("amount", "number", "Amount", "currency", "EUR"), C("fee", "number", "Fee", "currency", currencyColumn: "cur"),
            C("cur", "string", hidden: true), C("rate", "number", "Rate", "percent"), C("paid", "boolean", "Paid"), C("day", "date", "Day"), C("at", "datetime", "At"),
            C("took", "duration", "Took"), C("size", "integer", "Size", "bytes"),
        ],
        Rows =
        [
            [1L, "=1+1", 12.5, 3.0, "USD", 25.0, true, "2026-12-14", "2026-12-14T22:30:00Z", 3_723_000L, 2048L],
            [2L, null, null, 1.25, "SEK", null, false, null, null, null, null],
        ],
    };

    private static async Task<ReportRun> Run(ReportDefinition? def = null, Func<ReportDataset, ExecutedDataset>? execute = null)
    {
        var run = await ReportsRunEngine.Run(new RunReportOptions
        {
            Definition = def ?? Def(),
            Now = Now,
            TimeZone = "Europe/Chisinau",
            MaxRows = 100,
            TimeoutMs = 5000,
            Params = new Dictionary<string, object?> { ["range"] = new Dictionary<string, object?> { ["from"] = "2026-12-01T00:00:00Z", ["to"] = "2026-12-08T00:00:00Z" }, ["plan"] = "pro" },
            ExecuteDataset = (ds, _, _, _) => Task.FromResult((execute ?? (_ => Orders()))(ds)),
        });
        return run;
    }

    private static async Task<XLWorkbook> Open(ReportRun run, ReportDefinition def)
    {
        var bytes = await Xlsx.ExportAsync(run, def, new ReportExportOptions());
        return new XLWorkbook(new MemoryStream(bytes));
    }

    /// <summary>The run of the main fixture with the odd datasets added (a long name, a clash with Summary, a failed one).</summary>
    private static async Task<(ReportRun Run, ReportDefinition Def)> Fixture()
    {
        var def = Def();
        def.Datasets.Add(new ReportDataset { Id = "a/b:c*d?[e]\\f-this-name-is-far-too-long", Source = new ReportDatasetSource { Provider = "code", Source = "h" } });
        def.Datasets.Add(new ReportDataset { Id = "Summary", Source = new ReportDatasetSource { Provider = "code", Source = "h" } });
        def.Datasets.Add(new ReportDataset { Id = "broken", Source = new ReportDatasetSource { Provider = "code", Source = "h" } });
        var run = await Run(def, ds => ds.Id switch
        {
            "orders" => Orders(),
            "broken" => throw new InvalidOperationException("relation \"x\" does not exist"),
            "Summary" => new ExecutedDataset { Columns = [C("x", "string")], Rows = [] },
            _ => new ExecutedDataset { Columns = [C("x", "string")], Rows = [["v"]] },
        });
        run.Status = "partial";
        return (run, def);
    }

    [Fact]
    public async Task Describes_itself()
    {
        Assert.Equal("xlsx", Xlsx.Format);
        Assert.Equal("xlsx", Xlsx.Extension);
        Assert.Equal(XlsxReportExporter.XlsxContentType, Xlsx.ContentType);
        var (run, _) = await Fixture();
        Assert.Equal("sales-2026-12-19-1230.xlsx", ReportsExport.FileName(run, Xlsx.Extension));
    }

    [Fact]
    public async Task ASummarySheetFirst_ThenASheetPerDataset_WithSanitizedUniqueNames()
    {
        var (run, def) = await Fixture();
        using var wb = await Open(run, def);
        var names = wb.Worksheets.Select(s => s.Name).ToList();
        Assert.Equal("Summary", names[0]);
        Assert.Equal("orders", names[1]);
        Assert.Equal("a_b_c_d__e__f-this-name-is-far-", names[2]);
        Assert.True(names[2].Length <= 31);
        Assert.Equal("Summary_2", names[3]);
        Assert.Equal("broken", names[4]);
    }

    [Fact]
    public void SheetName_ReplacesInvalidCharacters_TrimsApostrophes_CutsTo31_AndDeduplicatesIgnoringCase()
    {
        var used = new HashSet<string>();
        Assert.Equal("x_1__y_z___", XlsxReportExporter.SheetName("'x[1]:y*z?/\\'", used));
        Assert.Equal("ABC", XlsxReportExporter.SheetName("ABC", used));
        Assert.Equal("abc_2", XlsxReportExporter.SheetName("abc", used));
        Assert.Equal("Sheet", XlsxReportExporter.SheetName("", used));
        Assert.Equal(31, XlsxReportExporter.SheetName(new string('x', 40), used).Length);
        Assert.Equal(31, XlsxReportExporter.SheetName(new string('x', 40), used).Length);
        Assert.Equal(6, used.Count);
    }

    [Fact]
    public async Task TheHeader_IsBoldFrozenAndFiltered_HiddenColumnsSkipped()
    {
        var (run, def) = await Fixture();
        using var wb = await Open(run, def);
        var ws = wb.Worksheet("orders");
        var header = Enumerable.Range(1, 10).Select(c => ws.Cell(1, c).GetString()).ToArray();
        Assert.Equal(new[] { "Id", "Note", "Amount", "Fee", "Rate", "Paid", "Day", "At", "Took", "Size" }, header);
        Assert.True(ws.Cell(1, 1).Style.Font.Bold);
        Assert.Equal(1, ws.SheetView.SplitRow);
        Assert.True(ws.AutoFilter.IsEnabled);
        Assert.Equal("A1:J1", ws.AutoFilter.Range.RangeAddress.ToStringRelative());
        Assert.Equal(10, ws.LastColumnUsed()!.ColumnNumber());
    }

    [Fact]
    public async Task TypedCells_NumbersTextThatLooksLikeAFormula_Booleans_DatesInTheRunZone_Durations()
    {
        var (run, def) = await Fixture();
        using var wb = await Open(run, def);
        var ws = wb.Worksheet("orders");
        Assert.Equal(XLDataType.Number, ws.Cell(2, 1).DataType);
        Assert.Equal(1, ws.Cell(2, 1).GetDouble());
        // the injection rule: text, never a formula
        Assert.Equal(XLDataType.Text, ws.Cell(2, 2).DataType);
        Assert.False(ws.Cell(2, 2).HasFormula);
        Assert.Equal("=1+1", ws.Cell(2, 2).GetString());
        Assert.Equal(12.5, ws.Cell(2, 3).GetDouble());
        Assert.Equal(25, ws.Cell(2, 5).GetDouble());
        Assert.Equal(XLDataType.Boolean, ws.Cell(2, 6).DataType);
        Assert.True(ws.Cell(2, 6).GetBoolean());
        // Date only: the day; datetime: the wall clock of Europe/Chisinau (UTC+2 in December)
        Assert.Equal(new DateTime(2026, 12, 14), ws.Cell(2, 7).GetDateTime());
        Assert.Equal(new DateTime(2026, 12, 15, 0, 30, 0), ws.Cell(2, 8).GetDateTime());
        // 1h 2m 3s as a fraction of a day
        Assert.Equal(TimeSpan.FromMilliseconds(3_723_000).TotalDays, ws.Cell(2, 9).Value.GetTimeSpan().TotalDays, 9);
        Assert.Equal(2048, ws.Cell(2, 10).GetDouble());
        Assert.True(ws.Cell(3, 3).IsEmpty());
        Assert.False(ws.Cell(3, 6).GetBoolean());
    }

    [Fact]
    public async Task NumberFormats_FollowTheColumnFormat()
    {
        var (run, def) = await Fixture();
        using var wb = await Open(run, def);
        var ws = wb.Worksheet("orders");
        string F(int row, int col) => ws.Cell(row, col).Style.NumberFormat.Format;
        Assert.Equal("#,##0", F(2, 1));
        Assert.Equal("#,##0.00 \"EUR\"", F(2, 3));
        Assert.Equal("#,##0.00 \"USD\"", F(2, 4));
        Assert.Equal("#,##0.00 \"SEK\"", F(3, 4));
        Assert.Equal("#,##0.0\"%\"", F(2, 5));
        Assert.Equal("yyyy-mm-dd", F(2, 7));
        Assert.Equal("yyyy-mm-dd hh:mm", F(2, 8));
        Assert.Equal("[h]:mm:ss", F(2, 9));
        Assert.Equal("#,##0", F(2, 10));
        Assert.Equal("#,##0.000", XlsxReportExporter.NumberFormat(C("a", "number") is var c ? new ReportColumn { Key = "a", Type = "number", Decimals = 3 } : c));
        Assert.Equal("General", XlsxReportExporter.NumberFormat(C("a", "number")));
        Assert.Null(XlsxReportExporter.NumberFormat(C("a", "string")));
    }

    [Fact]
    public async Task AFailedDataset_IsASheetWithItsError()
    {
        var (run, def) = await Fixture();
        using var wb = await Open(run, def);
        var ws = wb.Worksheet("broken");
        Assert.Equal("This dataset failed", ws.Cell("A1").GetString());
        Assert.Contains("relation \"x\" does not exist", ws.Cell("A2").GetString());
        Assert.Equal("dataset_failed", ws.Cell("B2").GetString());
    }

    [Fact]
    public async Task TheSummarySheet_HasTheTitleRunTimeParametersStatsAndTheChartsNote()
    {
        var (run, def) = await Fixture();
        using var wb = await Open(run, def);
        var ws = wb.Worksheet("Summary");
        var rows = new Dictionary<string, IXLRow>();
        foreach (var r in ws.RowsUsed()) rows[r.Cell(1).GetString()] = r;
        Assert.Equal("Sales report", ws.Cell("A1").GetString());
        Assert.Equal(new DateTime(2026, 12, 19, 12, 30, 0), rows["Run time"].Cell(2).GetDateTime());
        Assert.Equal("Europe/Chisinau", rows["Time zone"].Cell(2).GetString());
        Assert.Equal("partial", rows["Status"].Cell(2).GetString());
        Assert.Equal("2026-12-01 02:00 → 2026-12-08 02:00", rows["Range"].Cell(2).GetString());
        Assert.Equal("pro", rows["Plan"].Cell(2).GetString());
        Assert.Equal(12.5, rows["Revenue"].Cell(2).GetDouble());
        Assert.Equal(run.Stats["total"].Change, rows["Revenue"].Cell(3).IsEmpty() ? null : rows["Revenue"].Cell(3).GetDouble());
        var note = rows.Keys.First(k => k.StartsWith("The chart is not drawn"));
        Assert.Contains("Revenue per day", note);
    }

    [Fact]
    public async Task LargeIntegersSentAsText_StayText()
    {
        var def = Def();
        var run = await Run(def, _ => new ExecutedDataset { Columns = [C("n", "integer")], Rows = [["9007199254740993"], ["42"], [9007199254740993L]] });
        using var wb = await Open(run, def);
        var ws = wb.Worksheet("orders");
        Assert.Equal(XLDataType.Text, ws.Cell("A2").DataType);
        Assert.Equal("9007199254740993", ws.Cell("A2").GetString());
        Assert.Equal(42, ws.Cell("A3").GetDouble());
        Assert.Equal(XLDataType.Text, ws.Cell("A4").DataType);
    }

    [Theory]
    [InlineData("=1+1")]
    [InlineData("+1")]
    [InlineData("-2+3")]
    [InlineData("@SUM(A1)")]
    public async Task Strings_StartingWithAFormulaCharacter_StayText_NeverFormulas(string value)
    {
        var def = Def();
        var run = await Run(def, _ => new ExecutedDataset { Columns = [C("x", "string")], Rows = [[value]] });
        using var wb = await Open(run, def);
        var cell = wb.Worksheet("orders").Cell("A2");
        Assert.Equal(XLDataType.Text, cell.DataType);
        Assert.False(cell.HasFormula);
        Assert.Equal(value, cell.GetString());
    }

    [Fact]
    public async Task ADeduplicatedExporterIsRegisteredOnce_AndItsEntryRequiresReports()
    {
        var qd = new QdBuilder(new ServiceCollection());
        qd.AddReportsXlsx().AddReportsXlsx();
        Assert.Single(qd.Services.Where(d => d.ServiceType == typeof(IReportExporter)));
        var entry = new ReportsXlsxPluginEntry();
        Assert.Equal("*", entry.Requires!["reports"]);
        var attr = (QdPluginAttribute)Attribute.GetCustomAttribute(typeof(XlsxReportExporter).Assembly, typeof(QdPluginAttribute))!;
        Assert.Equal("reports-xlsx", attr.Id);
        Assert.Equal(71, attr.Order);
        await Task.CompletedTask;
    }
}
