using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Reports;

namespace Qodalis.Server.Tests;

/// <summary>The shared vectors of the reports plugin (2026-12-19-reports-vectors.json): the same file runs on the three servers.</summary>
public class ReportsVectorTests
{
    private static readonly JsonObject Vectors = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "reports", "2026-12-19-reports-vectors.json")))!.AsObject();
    private static readonly long Now = ReportsTime.ParseInstant("2026-12-19T10:30:00Z", "UTC")!.Value;

    public static IEnumerable<object[]> Cases(string section) => Vectors[section]!.AsArray().Select((c, i) => new object[] { i, c!["name"]?.GetValue<string>() ?? $"{section}#{i}" });

    public static IEnumerable<object[]> Presets() => Cases("presets");
    public static IEnumerable<object[]> DateRanges() => Cases("dateRanges");
    public static IEnumerable<object[]> ChartData() => Cases("chartData");
    public static IEnumerable<object[]> Builder() => Cases("builder");
    public static IEnumerable<object[]> Csv() => Cases("csv");
    public static IEnumerable<object[]> NiceScale() => Cases("niceScale");
    public static IEnumerable<object[]> NiceRange() => Cases("niceRange");

    private static JsonObject Case(string section, int i) => Vectors[section]![i]!.AsObject();

    [Fact]
    public void TheVectorsFile_HasEveryCase()
    {
        string[] sections = ["presets", "dateRanges", "chartData", "builder", "csv", "niceScale", "niceRange"];
        Assert.True(sections.Sum(s => Vectors[s]!.AsArray().Count) >= 80);
        Assert.Equal(36, Vectors["presets"]!.AsArray().Count);
        Assert.Equal(9, Vectors["dateRanges"]!.AsArray().Count);
        Assert.Equal(27, Vectors["chartData"]!.AsArray().Count);
        Assert.Equal(157, Vectors["builder"]!.AsArray().Count);
        Assert.Equal(14, Vectors["csv"]!.AsArray().Count);
        Assert.Equal(25, Vectors["niceScale"]!.AsArray().Count);
        Assert.Equal(9, Vectors["niceRange"]!.AsArray().Count);
    }

    [Theory]
    [MemberData(nameof(Presets))]
    public void Preset(int i, string name)
    {
        var c = Case("presets", i);
        var range = ReportsTime.ResolvePreset(c["preset"]!.GetValue<string>(), ReportsTime.ParseInstant(c["now"]!.GetValue<string>(), "UTC")!.Value, c["timeZone"]!.GetValue<string>());
        ReportsJsonAssert.Equal(c["expected"], JsonSerializer.SerializeToNode(range, ReportsJson.Options));
    }

    [Theory]
    [MemberData(nameof(DateRanges))]
    public void DateRange(int i, string name)
    {
        var c = Case("dateRanges", i);
        var parameters = new List<ReportParameter> { new() { Key = "range", Label = "Range", Type = "dateRange" } };
        var resolved = ReportsParameters.Resolve(parameters, new Dictionary<string, object?> { ["range"] = Js.Plain(c["value"]) }, c["timeZone"]!.GetValue<string>(), Now);
        ReportsJsonAssert.Equal(c["expected"], JsonSerializer.SerializeToNode(resolved["range"], ReportsJson.Options));
    }

    internal static List<object?[]> Rows(JsonNode? rows) => rows!.AsArray().Select(r => r!.AsArray().Select(cell => Js.Plain(cell)).ToArray()).ToList();

    [Theory]
    [MemberData(nameof(ChartData))]
    public void Chart(int i, string name)
    {
        var c = Case("chartData", i);
        var chart = c["chart"].Deserialize<ReportChart>(ReportsJson.Options)!;
        var dataset = new ChartDataset { Columns = c["columns"].Deserialize<List<ReportColumn>>(ReportsJson.Options)!, Rows = Rows(c["rows"]) };
        var range = c["range"]?.Deserialize<ReportRange>(ReportsJson.Options);
        var data = ReportsChartData.Compute(chart, dataset, c["timeZone"]!.GetValue<string>(), range);
        ReportsJsonAssert.Equal(c["expected"], JsonSerializer.SerializeToNode(data, ReportsJson.Options));
    }

    [Theory]
    [MemberData(nameof(Builder))]
    public void BuilderSql(int i, string name)
    {
        var c = Case("builder", i);
        var schema = Vectors["schemas"]![c["schema"]!.GetValue<string>()].Deserialize<SourceSchema>(ReportsJson.Options)!;
        var model = c["model"].Deserialize<ReportQueryModel>(ReportsJson.Options)!;
        var parameters = (Js.Plain(c["params"] ?? new JsonObject()) as Dictionary<string, object?>)!;
        var options = new CompileOptions { MaxRows = c["maxRows"]?.GetValue<int>() };
        var expected = c["expected"]!;
        if (expected["error"] is JsonObject error)
        {
            var e = Assert.Throws<ReportException>(() => ReportsQueryBuilder.Compile(model, c["dialect"]!.GetValue<string>(), schema, parameters, options));
            Assert.Equal(error["code"]!.GetValue<string>(), e.Code);
            if (error["column"] != null) Assert.Equal(error["column"]!.GetValue<string>(), e.Extra["column"]);
            if (error["parameter"] != null) Assert.Equal(error["parameter"]!.GetValue<string>(), e.Extra["parameter"]);
            return;
        }
        var compiled = ReportsQueryBuilder.Compile(model, c["dialect"]!.GetValue<string>(), schema, parameters, options);
        ReportsJsonAssert.Equal(expected, JsonSerializer.SerializeToNode(compiled, ReportsJson.Options));
    }

    [Theory]
    [MemberData(nameof(Csv))]
    public void CsvText(int i, string name)
    {
        var c = Case("csv", i);
        var columns = c["columns"].Deserialize<List<ReportColumn>>(ReportsJson.Options)!;
        var text = CsvReportExporter.Text(columns, Rows(c["rows"]), c["separator"]?.GetValue<string>() == "semicolon" ? ";" : ",");
        Assert.Equal(c["expected"]!.GetValue<string>(), text);
    }

    [Theory]
    [MemberData(nameof(NiceScale))]
    public void NiceScaleCase(int i, string name)
    {
        var c = Case("niceScale", i);
        var (max, ticks) = ReportsScale.NiceScale(c["value"]!.GetValue<double>(), c["integer"]?.GetValue<bool>() ?? false);
        ReportsJsonAssert.Equal(c["expected"], new JsonObject { ["max"] = max, ["ticks"] = new JsonArray(ticks.Select(t => (JsonNode?)t).ToArray()) });
    }

    [Theory]
    [MemberData(nameof(NiceRange))]
    public void NiceRangeCase(int i, string name)
    {
        var c = Case("niceRange", i);
        var (min, max, ticks) = ReportsScale.NiceRange(c["min"]!.GetValue<double>(), c["max"]!.GetValue<double>(), c["integer"]?.GetValue<bool>() ?? false);
        ReportsJsonAssert.Equal(c["expected"], new JsonObject { ["min"] = min, ["max"] = max, ["ticks"] = new JsonArray(ticks.Select(t => (JsonNode?)t).ToArray()) });
    }
}
