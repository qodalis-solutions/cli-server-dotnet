using System.Text.RegularExpressions;
using Qodalis.Server.Plugin.Reports;

namespace Qodalis.Server.Tests;

public class ReportsSvgTests
{
    private static ReportChartData Data(string kind = "bar", List<object>? categories = null, List<ReportChartSeriesData>? series = null, double? total = null) => new()
    {
        Kind = kind,
        Categories = categories ?? ["a", "b", "c"],
        XType = "category",
        Series = series ?? [new ReportChartSeriesData { Key = "s", Label = "Sales", Values = [3, 7, 5] }],
        Total = total,
    };

    private static ReportChartSeriesData S(string key, string label, params double?[] values) => new() { Key = key, Label = label, Values = values.ToList() };

    private static ChartSvgOptions Opts(string? title = null, string? format = null, bool stacked = false, bool horizontal = false, string tz = "UTC") => new() { Width = 600, Height = 300, Title = title, Format = format, Stacked = stacked, Horizontal = horizontal, TimeZone = tz };

    [Theory]
    [InlineData("line")]
    [InlineData("area")]
    [InlineData("bar")]
    [InlineData("donut")]
    [InlineData("scatter")]
    [InlineData("combo")]
    public void DrawsEachKindAsWellFormedStandaloneSvg(string kind)
    {
        var d = Data(kind,
            kind == "scatter" ? [1.0, 2.0, 3.0] : ["a", "b", "c"],
            kind == "combo"
                ? [new ReportChartSeriesData { Key = "a", Label = "A", Values = [1, 2, 3], Kind = "bar", Axis = "left" }, new ReportChartSeriesData { Key = "b", Label = "B", Values = [10, 20, 15], Kind = "line", Axis = "right" }]
                : null);
        var svg = ReportsSvg.Render(d, Opts("T"));
        Assert.StartsWith("<svg xmlns=\"http://www.w3.org/2000/svg\"", svg);
        Assert.EndsWith("</svg>", svg);
        Assert.Contains(">T</text>", svg);
        // only the xmlns carries a URL
        Assert.DoesNotMatch(new Regex(@"https?:|url\(|xlink|href="), svg.Replace(" xmlns=\"http://www.w3.org/2000/svg\"", ""));
    }

    [Fact]
    public void AxesUseNiceTicks_Max7BecomesZeroToEightInStepsOfTwo()
    {
        var svg = ReportsSvg.Render(Data(), Opts());
        foreach (var t in new[] { ">0<", ">2<", ">4<", ">6<", ">8<" }) Assert.Contains(t, svg);
        Assert.DoesNotContain(">10<", svg);
    }

    [Fact]
    public void DrawsOneBarPerValue_InPaletteColors_WithALegendForSeveralSeries()
    {
        var svg = ReportsSvg.Render(Data(series: [S("a", "A", 1, 2, 3), S("b", "B", 3, 2, 1)]), Opts());
        Assert.True(Regex.Matches(svg, "<rect[^>]*fill=\"#(?!ffffff)").Count >= 6 + 2); // bars + legend swatches
        Assert.Contains(ReportsSvg.Palette[0], svg);
        Assert.Contains(ReportsSvg.Palette[1], svg);
        Assert.Contains(">A<", svg);
        Assert.Contains(">B<", svg);
    }

    [Fact]
    public void StackedBarsSumUpOnTheAxis() =>
        Assert.Contains(">8<", ReportsSvg.Render(Data(series: [S("a", "A", 4, 4, 4), S("b", "B", 4, 4, 4)]), Opts(stacked: true)));

    [Fact]
    public void HorizontalBarsPutTheCategoryLabelsOnTheLeft() =>
        Assert.Matches(new Regex("text-anchor=\"end\"[^>]*>alpha<|>alpha</text>"), ReportsSvg.Render(Data(categories: ["alpha", "beta", "gamma"]), Opts(horizontal: true)));

    [Fact]
    public void ALineBreaksAtNullValues()
    {
        var svg = ReportsSvg.Render(Data("line", ["a", "b", "c", "d", "e"], [S("s", "S", 1, 2, null, 3, 4)]), Opts());
        Assert.Equal(2, Regex.Matches(svg, "<polyline").Count);
    }

    [Fact]
    public void EscapesTitlesLabelsAndCategories()
    {
        var svg = ReportsSvg.Render(Data(categories: ["<b>&\"x\"</b>", "b", "c"], series: [S("s", "</text><script>", 1, 2, 3), S("t", "T", 1, 2, 3)]), Opts("<img src=x onerror=alert(1)>"));
        Assert.DoesNotContain("<script>", svg);
        Assert.DoesNotContain("<img", svg);
        Assert.Contains("&lt;img src=x", svg);
        Assert.Contains("&lt;b&gt;&amp;&quot;x&quot;&lt;/b&gt;", svg);
    }

    [Fact]
    public void DonutDrawsASlicePerPositiveValueAndTheTotalInTheMiddle()
    {
        var svg = ReportsSvg.Render(Data("donut", series: [S("s", "S", 1, 0, 3)], total: 4), Opts());
        Assert.Equal(2, Regex.Matches(svg, "<path").Count);
        Assert.Contains(">4<", svg);
    }

    [Fact]
    public void ASingleFullSliceIsARing() =>
        Assert.Contains("fill-rule=\"evenodd\"", ReportsSvg.Render(Data("donut", ["only"], [S("s", "S", 5)], 5), Opts()));

    [Fact]
    public void DrawsNoDataForAnEmptyChart() =>
        Assert.Contains("No data", ReportsSvg.Render(Data(categories: [], series: [S("s", "S")]), Opts()));

    [Fact]
    public void LabelsDateBucketsInTheZone()
    {
        var d = ReportsChartData.Compute(
            new ReportChart { Kind = "bar", X = "d", Bucket = "day", Series = [new ReportChartSeries { Column = "v" }] },
            new ChartDataset { Columns = [new ReportColumn { Key = "d", Type = "datetime" }, new ReportColumn { Key = "v", Type = "number" }], Rows = [["2026-12-01T21:30:00Z", 1.0]] },
            "Europe/Chisinau");
        Assert.Contains(">2026-12-01<", ReportsSvg.Render(d, Opts(tz: "Europe/Chisinau")));
        Assert.Contains(">11-30 22:00<", ReportsSvg.Render(d, Opts()));
    }

    [Fact]
    public void FormatsTheLeftAxis() =>
        Assert.Contains("%", ReportsSvg.Render(Data(series: [S("s", "S", 10, 20, 30)]), Opts(format: "percent")));

    [Fact]
    public void NegativeValuesExtendTheAxisBelowZero() =>
        Assert.Contains(">-6<", ReportsSvg.Render(Data(series: [S("s", "S", -5, 3, 5)]), Opts()));

    // --- the number text the SVG relies on ---

    [Theory]
    [InlineData(0.1, "0.1")]
    [InlineData(100.0, "100")]
    [InlineData(-0.0, "0")]
    [InlineData(1e21, "1e+21")]
    [InlineData(1.5e-7, "1.5e-7")]
    [InlineData(123456789.125, "123456789.125")]
    [InlineData(0.000001, "0.000001")]
    [InlineData(1e20, "100000000000000000000")]
    public void NumbersPrintLikeJavaScript(double value, string expected) => Assert.Equal(expected, Js.Num(value));

    [Theory]
    [InlineData(1234.5, null, "1,234.5")]
    [InlineData(1.005, 2, "1.01")]
    [InlineData(0.0, null, "0")]
    [InlineData(8.0, null, "8")]
    [InlineData(-6.0, null, "-6")]
    [InlineData(2.345, null, "2.35")]
    public void FormatsNumbersLikeIntlEnUs(double value, int? decimals, string expected) => Assert.Equal(expected, ReportsFormat.Number(value, decimals));
}
