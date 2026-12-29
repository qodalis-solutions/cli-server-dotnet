using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Qodalis.Server.Plugin.Reports;

namespace Qodalis.Server.Tests;

public class ReportsExportersTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-19T10:30:00Z");

    private static ReportDefinition Def() => new()
    {
        Id = "ratebell.users",
        Title = "Users <report>",
        Description = "Who signs up",
        Origin = "code",
        Version = 1,
        Parameters = [new ReportParameter { Key = "range", Label = "Range", Type = "dateRange", Default = "last-7-days" }],
        Datasets =
        [
            new ReportDataset
            {
                Id = "signups",
                Source = new ReportDatasetSource { Provider = "code", Source = "h" },
                Columns = [new ReportColumn { Key = "day", Type = "datetime", Label = "Day" }, new ReportColumn { Key = "n", Type = "integer", Label = "Sign-ups" }, new ReportColumn { Key = "secret", Type = "string", Hidden = true }],
            },
            new ReportDataset { Id = "plans", Source = new ReportDatasetSource { Provider = "code", Source = "h" } },
        ],
        Blocks =
        [
            new ReportBlock { Id = "total", Type = "stat", Dataset = "signups", Value = "n", Aggregate = "sum", Title = "Total", Compare = "previous-period" },
            new ReportBlock { Id = "trend", Type = "chart", Dataset = "signups", Title = "Sign-ups", Width = 8, Chart = new ReportChart { Kind = "line", X = "day", Bucket = "day", Series = [new ReportChartSeries { Column = "n" }] } },
            new ReportBlock { Id = "plan", Type = "chart", Dataset = "plans", Chart = new ReportChart { Kind = "donut", X = "plan", Series = [new ReportChartSeries { Column = "count" }] } },
            new ReportBlock { Id = "table", Type = "table", Dataset = "plans", Totals = ["count"], Sort = new ReportSort { Column = "count", Desc = true } },
            new ReportBlock { Id = "note", Type = "text", Markdown = "# Notes\n\nSee [the docs](https://example.com/docs) for **bold** and *italic* with `code` <script>alert(1)</script>.\n\n- one\n- two" },
        ],
    };

    private static Task<ReportRun> Run(ReportDefinition? def = null, ExecuteDataset? execute = null) => ReportsRunEngine.Run(new RunReportOptions
    {
        Definition = def ?? Def(),
        Now = Now,
        MaxRows = 100,
        TimeoutMs = 5000,
        ExecuteDataset = execute ?? ((ds, _, _, _) => Task.FromResult(ds.Id == "signups"
            ? ExecutedDataset.Of(["day", "n", "secret"], ["2026-12-14T08:00:00Z", 3L, "x"], ["2026-12-16T08:00:00Z", 5L, "y"])
            : ExecutedDataset.Of(["plan", "count"], ["free", 10L], ["pro, \"plus\"", 4L], ["team", 2L]))),
    });

    private static readonly CsvReportExporter Csv = new();
    private static readonly HtmlReportExporter Html = new();
    private static readonly SvgReportExporter Svg = new();

    [Fact]
    public async Task FileNames_AreReportIdAndStampInTheRunTimeZone()
    {
        var r = await Run();
        Assert.Equal("ratebell.users-2026-12-19-1030.csv", ReportsExport.FileName(r, "csv"));
        r.TimeZone = "Europe/Chisinau";
        Assert.Equal("ratebell.users-2026-12-19-1230.html", ReportsExport.FileName(r, "html"));
        r.TimeZone = "UTC";
        Assert.Equal("ratebell.users-trend-2026-12-19-1030.svg", ReportsExport.FileName(r, "svg", "trend"));
        Assert.Equal("ratebell.users-2026-12-19-1030.zip", CsvReportExporter.FileName(r, new ReportExportOptions()));
        Assert.Equal("ratebell.users-plans-2026-12-19-1030.csv", CsvReportExporter.FileName(r, new ReportExportOptions { Dataset = "plans" }));
    }

    [Fact]
    public async Task Csv_OneDataset_BomHeaderOfLabelsQuotingAndHiddenColumnsSkipped()
    {
        var r = await Run();
        var text = Encoding.UTF8.GetString(await Csv.ExportAsync(r, Def(), new ReportExportOptions { Dataset = "plans" }));
        Assert.Equal("﻿plan,count\r\nfree,10\r\n\"pro, \"\"plus\"\"\",4\r\nteam,2\r\n", text);
        var signups = Encoding.UTF8.GetString(await Csv.ExportAsync(r, Def(), new ReportExportOptions { Dataset = "signups" }));
        Assert.Equal("﻿Day,Sign-ups\r\n2026-12-14T08:00:00Z,3\r\n2026-12-16T08:00:00Z,5\r\n", signups);
    }

    [Fact]
    public async Task Csv_SemicolonSeparator()
    {
        var r = await Run();
        var text = Encoding.UTF8.GetString(await Csv.ExportAsync(r, Def(), new ReportExportOptions { Dataset = "plans", Separator = "semicolon" }));
        Assert.Equal("﻿plan;count\r\nfree;10\r\n\"pro, \"\"plus\"\"\";4\r\nteam;2\r\n", text);
    }

    [Fact]
    public async Task Csv_EveryDataset_AZipWithOneCsvEach_WithoutTheFailedOnes()
    {
        var r = await Run();
        var files = ReportsZip.Unzip(await Csv.ExportAsync(r, Def(), new ReportExportOptions()));
        Assert.Equal(new[] { "signups.csv", "plans.csv" }, files.Select(f => f.Name).ToArray());
        Assert.Contains("team,2", Encoding.UTF8.GetString(files[1].Data));
        Assert.Equal("zip", Csv.Describe(r, new ReportExportOptions())!.Value.Extension);

        r.Datasets["plans"].Error = new ReportDatasetError { Code = "x", Message = "down" };
        Assert.Equal(new[] { "csv" }, new[] { Csv.Describe(r, new ReportExportOptions())!.Value.Extension });
        Assert.Contains("Day,Sign-ups", Encoding.UTF8.GetString(await Csv.ExportAsync(r, Def(), new ReportExportOptions())));
    }

    [Fact]
    public async Task Csv_RejectsAnUnknownDatasetAndABadSeparator()
    {
        var r = await Run();
        await Assert.ThrowsAsync<ReportException>(() => Csv.ExportAsync(r, Def(), new ReportExportOptions { Dataset = "nope" }));
        var e = await Assert.ThrowsAsync<ReportException>(() => Csv.ExportAsync(r, Def(), new ReportExportOptions { Dataset = "plans", Separator = "tab" }));
        Assert.Equal("invalid_parameter", e.Code);
    }

    [Fact]
    public async Task Csv_GuardsAgainstFormulaInjection_ButNotNumbers()
    {
        var def = Def();
        var r = await Run(def, (ds, _, _, _) => Task.FromResult(ds.Id == "signups"
            ? ExecutedDataset.Of(["day", "n", "secret"], ["2026-12-14T08:00:00Z", -3L, "=HYPERLINK(\"x\")"], ["2026-12-14T08:00:00Z", 5L, "+1"], ["2026-12-14T08:00:00Z", 5L, "@cmd"], ["2026-12-14T08:00:00Z", 5L, "-2+3"], ["2026-12-14T08:00:00Z", 5L, "safe"])
            : ExecutedDataset.Of(["plan", "count"], ["=1+1", 1L])));
        var text = Encoding.UTF8.GetString(await Csv.ExportAsync(r, def, new ReportExportOptions { Dataset = "plans" }));
        Assert.Contains("'=1+1", text);
        Assert.Equal("'=x", CsvReportExporter.GuardFormula("=x", "string"));
        Assert.Equal("=x", CsvReportExporter.GuardFormula("=x", "number"));
        Assert.Equal(-3L, CsvReportExporter.GuardFormula(-3L, "string"));
        Assert.Equal("'\tx", CsvReportExporter.GuardFormula("\tx", "string"));
    }

    [Fact]
    public void Zip_RoundTripsFilesWithTheRightCrcAndUtf8Names()
    {
        (string, byte[])[] files = [("a.txt", Encoding.UTF8.GetBytes("hello")), ("țară/日本.csv", Encoding.UTF8.GetBytes("x,y\r\n1,2")), ("empty", [])];
        var output = ReportsZip.Unzip(ReportsZip.Store(files));
        Assert.Equal(files.Select(f => (f.Item1, Convert.ToBase64String(f.Item2))), output.Select(f => (f.Name, Convert.ToBase64String(f.Data))));
        Assert.Equal(0xcbf43926u, ReportsZip.Crc32(Encoding.ASCII.GetBytes("123456789")));
    }

    [Fact]
    public void Zip_IsReadableByTheFrameworkReader()
    {
        var zip = ReportsZip.Store([("one.csv", Encoding.UTF8.GetBytes("a,b\r\n1,2\r\n")), ("two.csv", Encoding.UTF8.GetBytes("x\r\n"))], DateTimeOffset.Parse("2026-12-19T10:30:00Z"));
        using var archive = new System.IO.Compression.ZipArchive(new MemoryStream(zip));
        Assert.Equal(new[] { "one.csv", "two.csv" }, archive.Entries.Select(e => e.FullName).ToArray());
        using var reader = new StreamReader(archive.Entries[0].Open());
        Assert.Equal("a,b\r\n1,2\r\n", reader.ReadToEnd());
    }

    [Fact]
    public async Task Json_IsTheRun()
    {
        var r = await Run();
        var exported = JsonNode.Parse(Encoding.UTF8.GetString(await new JsonReportExporter().ExportAsync(r, Def(), new ReportExportOptions())));
        ReportsJsonAssert.Equal(JsonSerializer.SerializeToNode(r, ReportsJson.Options), exported);
    }

    private static async Task<string> HtmlOf(ReportRun r, ReportDefinition? def = null) => Encoding.UTF8.GetString(await Html.ExportAsync(r, def ?? Def(), new ReportExportOptions()));

    [Fact]
    public async Task Html_IsOneSelfContainedPage_NoExternalReferences()
    {
        var html = await HtmlOf(await Run());
        Assert.DoesNotMatch(new Regex(@"(?:src|href)\s*=\s*[""']?\s*(?:https?:)?//", RegexOptions.IgnoreCase), html);
        Assert.DoesNotMatch(new Regex(@"(?:src|href)\s*=", RegexOptions.IgnoreCase), html);
        Assert.DoesNotMatch(new Regex(@"<link\b|<script\b|@import|url\(", RegexOptions.IgnoreCase), html);
        Assert.DoesNotContain("xmlns", html);
        Assert.StartsWith("<!doctype html>", html);
    }

    [Fact]
    public async Task Html_ShowsTitleParametersRunTimeStatsTablesChartsAndText()
    {
        var html = await HtmlOf(await Run());
        Assert.Contains("<title>Users &lt;report&gt;</title>", html);
        Assert.Contains("<h1>Users &lt;report&gt;</h1>", html);
        Assert.Contains("<b>Range:</b>", html);
        Assert.Contains("2026-12-19 10:30 (UTC)", html);
        Assert.Contains("class=\"value\">8<", html);
        Assert.Equal(2, Regex.Matches(html, "<svg").Count);
        Assert.Contains("<table>", html);
        Assert.Contains("pro, &quot;plus&quot;", html);
        Assert.Contains("<tfoot>", html);
        Assert.Contains(">16<", html);
        Assert.Contains("@media print", html);
        Assert.Contains("grid-column:span 8", html);
        Assert.True(html.IndexOf(">free<", StringComparison.Ordinal) < html.IndexOf(">team<", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Html_HidesHiddenColumnsInTables()
    {
        var def = Def();
        def.Blocks = [new ReportBlock { Id = "all", Type = "table", Dataset = "signups" }];
        var html = await HtmlOf(await Run(), def);
        Assert.Contains("Sign-ups", html);
        Assert.DoesNotContain(">secret<", html);
        Assert.DoesNotContain(">x<", html);
    }

    [Fact]
    public async Task Html_RendersMarkdownSafely_EscapedHtmlLinksAsText()
    {
        var html = await HtmlOf(await Run());
        Assert.Contains("<h1>Notes</h1>", html);
        Assert.Contains("<strong>bold</strong>", html);
        Assert.Contains("<em>italic</em>", html);
        Assert.Contains("<code>code</code>", html);
        Assert.Contains("<li>one</li>", html);
        Assert.Contains("the docs (https://example.com/docs)", html);
        Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", html);
        Assert.DoesNotContain("<script", html);
    }

    [Fact]
    public async Task Html_ShowsDatasetErrors_AndStillRenders()
    {
        var r = await Run(null, (ds, _, _, _) => ds.Id == "plans" ? Task.FromException<ExecutedDataset>(new Exception("db down <x>")) : Task.FromResult(ExecutedDataset.Of(["day", "n", "secret"])));
        var html = await HtmlOf(r);
        Assert.Contains("db down &lt;x&gt;", html);
        Assert.Equal("partial", r.Status);
    }

    [Fact]
    public async Task Svg_ExportsOneChartBlock()
    {
        var r = await Run();
        var svg = Encoding.UTF8.GetString(await Svg.ExportAsync(r, Def(), new ReportExportOptions { Block = "trend" }));
        Assert.StartsWith("<?xml", svg);
        Assert.Contains("<svg xmlns=", svg);
        Assert.Contains(">Sign-ups</text>", svg);
    }

    [Fact]
    public async Task Svg_NeedsABlockWhenThereAreSeveralCharts_AndAChartBlock()
    {
        var r = await Run();
        Assert.Equal("invalid_parameter", (await Assert.ThrowsAsync<ReportException>(() => Svg.ExportAsync(r, Def(), new ReportExportOptions()))).Code);
        Assert.Equal("not_found", (await Assert.ThrowsAsync<ReportException>(() => Svg.ExportAsync(r, Def(), new ReportExportOptions { Block = "table" }))).Code);
        Assert.Equal("not_found", (await Assert.ThrowsAsync<ReportException>(() => Svg.ExportAsync(r, Def(), new ReportExportOptions { Block = "zzz" }))).Code);
    }

    [Fact]
    public void Builtin_AreCsvJsonHtmlSvg() =>
        Assert.Equal(new[] { "csv", "json", "html", "svg" }, ReportsExporters.Builtin().Select(e => e.Format).ToArray());

    // --- markdown ---

    [Fact]
    public void Markdown_HandlesParagraphsOrderedListsFencesAndHeadings() =>
        Assert.Equal("<p>a b</p>\n<ol><li>x</li><li>y</li></ol>\n<pre><code>&lt;b&gt;</code></pre>\n<h3>H</h3>", ReportsMarkdown.Render("a\nb\n\n1. x\n2. y\n\n```\n<b>\n```\n\n### H"));

    [Fact]
    public void Markdown_DoesNotTreatIntraWordUnderscoresAsEmphasis() =>
        Assert.Equal("<p>snake_case_name</p>", ReportsMarkdown.Render("snake_case_name"));
}
