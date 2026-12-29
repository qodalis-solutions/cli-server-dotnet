using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Reports;

namespace Qodalis.Server.Tests;

public class ReportsRunEngineTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-19T10:30:00Z");

    private static ReportDefinition Def() => new()
    {
        Id = "sales",
        Title = "Sales",
        Origin = "code",
        Version = 3,
        Parameters =
        [
            new ReportParameter { Key = "range", Label = "Range", Type = "dateRange", Default = "last-7-days" },
            new ReportParameter { Key = "channel", Label = "Channel", Type = "string" },
        ],
        Datasets =
        [
            new ReportDataset { Id = "daily", Source = new ReportDatasetSource { Provider = "code", Source = "h" } },
            new ReportDataset { Id = "top", Source = new ReportDatasetSource { Provider = "data-explorer", Source = "main", Query = "select ..." }, Params = new() { ["start"] = "range.from", ["end"] = "range.to" } },
        ],
        Blocks =
        [
            new ReportBlock { Id = "total", Type = "stat", Dataset = "daily", Value = "amount", Aggregate = "sum", Compare = "previous-period", Sparkline = new ReportSparkline { X = "day" } },
            new ReportBlock { Id = "trend", Type = "chart", Dataset = "daily", Chart = new ReportChart { Kind = "bar", X = "day", Bucket = "day", Series = [new ReportChartSeries { Column = "amount" }] } },
            new ReportBlock { Id = "note", Type = "text", Markdown = "Rows: {{ datasets.daily.rowCount }} on {{ run.startedAt | date:'yyyy-MM-dd' }} from {{ params.range.from | date:'yyyy-MM-dd' }}" },
        ],
    };

    private static object?[][] RowsFor(string from)
    {
        var t = DateTimeOffset.Parse(from).ToUnixTimeMilliseconds();
        return [[Js.IsoDate(t + 3_600_000), 10L], [Js.IsoDate(t + 86_400_000 + 3_600_000), 5L]];
    }

    private static RunReportOptions Options(ReportDefinition def, ExecuteDataset execute, int maxRows = 100, int timeoutMs = 5000, IReadOnlyDictionary<string, object?>? parameters = null) => new()
    {
        Definition = def,
        Params = parameters,
        Now = Now,
        MaxRows = maxRows,
        TimeoutMs = timeoutMs,
        ExecuteDataset = execute,
    };

    private static JsonNode? Json(object? v) => JsonSerializer.SerializeToNode(v, ReportsJson.Options);

    [Fact]
    public async Task RunsDatasets_ComputesStatsWithPreviousPeriod_Sparklines_ChartsAndTexts()
    {
        var calls = new ConcurrentBag<(string Id, IReadOnlyDictionary<string, object?> Bound)>();
        ExecuteDataset execute = (ds, bound, _, _) =>
        {
            calls.Add((ds.Id, bound));
            if (ds.Id == "top") return Task.FromResult(ExecutedDataset.Of(["k", "v"], ["a", 1L]));
            var halve = string.CompareOrdinal((string)bound["range_from"]!, "2026-12-13") < 0;
            var rows = RowsFor((string)bound["range_from"]!).Select(r => new object?[] { r[0], halve ? (long)r[1]! / 2.0 : r[1] }).ToArray();
            return Task.FromResult(ExecutedDataset.Of(["day", "amount"], rows));
        };
        var options = new RunReportOptions { Definition = Def(), Params = new Dictionary<string, object?>(), TimeZone = "UTC", User = "ann", Trigger = "api", Now = Now, MaxRows = 100, TimeoutMs = 5000, ExecuteDataset = execute };
        var run = await ReportsRunEngine.Run(options);

        Assert.Equal("completed", run.Status);
        Assert.Equal("sales", run.ReportId);
        Assert.Equal(3, run.ReportVersion);
        Assert.Equal("ann", run.User);
        Assert.Equal("api", run.Trigger);
        Assert.Equal("2026-12-19T10:30:00.000Z", run.StartedAt);
        ReportsJsonAssert.Equal(JsonNode.Parse("""{ "range": { "from": "2026-12-13T00:00:00.000Z", "to": "2026-12-20T00:00:00.000Z" }, "channel": null }"""), Json(run.Params));
        ReportsJsonAssert.Equal(JsonNode.Parse("""[{ "key": "day", "type": "datetime" }, { "key": "amount", "type": "integer" }]"""), Json(run.Datasets["daily"].Columns));
        var total = run.Stats["total"];
        Assert.Equal(15, total.Value);
        Assert.Equal(7.5, total.Previous);
        Assert.Equal(1, total.Change);
        Assert.Equal(new double[] { 10, 5, 0, 0, 0, 0, 0 }, total.Sparkline);
        Assert.Equal(7, run.Charts["trend"].Categories.Count);
        Assert.Equal(new double?[] { 10, 5, 0, 0, 0, 0, 0 }, run.Charts["trend"].Series[0].Values);
        Assert.Equal("Rows: 2 on 2026-12-19 from 2026-12-13", run.Texts["note"]);

        // the dateRange is bound as range_from/range_to, mapped names are added, the compare run uses the shifted range
        var top = calls.Single(c => c.Id == "top").Bound;
        Assert.Equal("2026-12-13T00:00:00.000Z", top["range_from"]);
        Assert.Equal("2026-12-20T00:00:00.000Z", top["range_to"]);
        Assert.Equal("2026-12-13T00:00:00.000Z", top["start"]);
        Assert.Equal("2026-12-20T00:00:00.000Z", top["end"]);
        Assert.Null(top["channel"]);
        var daily = calls.Where(c => c.Id == "daily").Select(c => c.Bound).OrderBy(b => (string)b["range_from"]!, StringComparer.Ordinal).ToList();
        Assert.Equal(2, daily.Count);
        Assert.Equal("2026-12-06T00:00:00.000Z", daily[0]["range_from"]);
        Assert.Equal("2026-12-13T00:00:00.000Z", daily[0]["range_to"]);
    }

    [Fact]
    public async Task AFailingDatasetMakesTheRunPartial_AllFailingMakesItFailed()
    {
        var partial = await ReportsRunEngine.Run(Options(Def(), (ds, _, _, _) =>
        {
            if (ds.Id == "top") throw new ReportException(400, "unknown_column", "no such column");
            return Task.FromResult(ExecutedDataset.Of(["day", "amount"]));
        }, 10));
        Assert.Equal("partial", partial.Status);
        Assert.Equal("unknown_column", partial.Datasets["top"].Error!.Code);
        Assert.Equal("no such column", partial.Datasets["top"].Error!.Message);
        Assert.Null(partial.Datasets["daily"].Error);

        var failed = await ReportsRunEngine.Run(Options(Def(), (_, _, _, _) => Task.FromException<ExecutedDataset>(new Exception("boom")), 10));
        Assert.Equal("failed", failed.Status);
        Assert.Equal("dataset_failed", failed.Datasets["daily"].Error!.Code);
        Assert.Equal("boom", failed.Datasets["daily"].Error!.Message);
        Assert.Null(failed.Stats["total"].Value);
        Assert.False(failed.Stats["total"].Compared);
        Assert.False(failed.Charts.ContainsKey("trend"));
        Assert.Equal("""{"value":null}""", JsonSerializer.Serialize(failed.Stats["total"], ReportsJson.Options));
    }

    [Fact]
    public async Task RunsAtMost4DatasetsAtOnce()
    {
        var d = Def();
        d.Datasets = Enumerable.Range(0, 10).Select(i => new ReportDataset { Id = $"d{i}", Source = new ReportDatasetSource { Provider = "code", Source = "h" } }).ToList();
        d.Blocks = [];
        var active = 0;
        var peak = 0;
        await ReportsRunEngine.Run(Options(d, async (_, _, _, _) =>
        {
            var now = Interlocked.Increment(ref active);
            int seen;
            while (now > (seen = Volatile.Read(ref peak))) Interlocked.CompareExchange(ref peak, now, seen);
            await Task.Delay(10);
            Interlocked.Decrement(ref active);
            return ExecutedDataset.Of(["a"], [1L]);
        }, 10));
        Assert.Equal(4, peak);
    }

    [Fact]
    public async Task TheOverallTimeoutAbortsTheDatasetsThatDidNotFinish()
    {
        var d = Def();
        d.Blocks = [];
        var aborted = 0;
        var run = await ReportsRunEngine.Run(Options(d, (_, _, signal, _) =>
        {
            signal.Register(() => Interlocked.Exchange(ref aborted, 1));
            return Task.Delay(2000).ContinueWith(_ => ExecutedDataset.Of(["a"]));
        }, 10, 40));
        Assert.Equal(1, Volatile.Read(ref aborted));
        Assert.Equal("failed", run.Status);
        Assert.Equal("timeout", run.Datasets["daily"].Error!.Code);
        Assert.Equal("timeout", run.Datasets["top"].Error!.Code);
    }

    [Fact]
    public async Task CapsRowsAtMaxRows_AndMarksTheDatasetTruncated()
    {
        var d = Def();
        d.Blocks = [];
        var run = await ReportsRunEngine.Run(Options(d, (_, _, _, _) => Task.FromResult(ExecutedDataset.Of(["n"], [1L], [2L], [3L], [4L], [5L])), 3));
        Assert.Equal(3, run.Datasets["daily"].Rows.Count);
        Assert.Equal(3, run.Datasets["daily"].RowCount);
        Assert.True(run.Datasets["daily"].Truncated);
    }

    [Fact]
    public async Task RejectsAnInvalidParameterBeforeRunningAnything()
    {
        var ran = false;
        var e = await Assert.ThrowsAsync<ReportException>(() => ReportsRunEngine.Run(Options(Def(), (_, _, _, _) =>
        {
            ran = true;
            return Task.FromResult(new ExecutedDataset());
        }, 10, 1000, new Dictionary<string, object?> { ["range"] = "someday" })));
        Assert.Equal("invalid_parameter", e.Code);
        Assert.False(ran);
    }

    [Fact]
    public async Task ATemplateErrorInATextBlock_DoesNotFailTheRun()
    {
        var d = Def();
        d.Blocks = [new ReportBlock { Id = "note", Type = "text", Markdown = "{{ broken" }];
        var run = await ReportsRunEngine.Run(Options(d, (_, _, _, _) => Task.FromResult(ExecutedDataset.Of(["a"])), 10, 1000));
        Assert.Equal("completed", run.Status);
        Assert.StartsWith("[template error", run.Texts["note"]);
    }

    [Fact]
    public async Task TheDatasetsAreInTheOrderOfTheDefinition_WhateverFinishesFirst()
    {
        var d = Def();
        d.Blocks = [];
        var run = await ReportsRunEngine.Run(Options(d, async (ds, _, _, _) =>
        {
            await Task.Delay(ds.Id == "daily" ? 60 : 1);
            return ExecutedDataset.Of(["a"], [1L]);
        }, 10));
        Assert.Equal(new[] { "daily", "top" }, run.Datasets.Keys.ToArray());
    }

    // --- helpers ---

    [Fact]
    public void BindParams_FlattensRangesAndAppliesMappings()
    {
        var resolved = new Dictionary<string, object?> { ["range"] = new ReportRange("A", "B"), ["channel"] = "web" };
        var bound = ReportsRunEngine.BindParams(Def().Parameters, new ReportDataset { Params = new() { ["s"] = "range.from", ["c"] = "channel" } }, resolved);
        ReportsJsonAssert.Equal(JsonNode.Parse("""{ "range_from": "A", "range_to": "B", "channel": "web", "s": "A", "c": "web" }"""), Json(bound));
    }

    [Fact]
    public void PreviousRange_ShiftsBackByItsOwnLength()
    {
        var r = ReportsRunEngine.PreviousRange(new ReportRange("2026-12-08T00:00:00.000Z", "2026-12-10T00:00:00.000Z"));
        Assert.Equal(new ReportRange("2026-12-06T00:00:00.000Z", "2026-12-08T00:00:00.000Z"), r);
    }

    [Fact]
    public void InfersColumnTypesFromTheFirstValues()
    {
        Assert.Equal("integer", ReportsRunEngine.InferColumnType([1L, 2L, null]));
        Assert.Equal("number", ReportsRunEngine.InferColumnType([1L, 2.5]));
        Assert.Equal("boolean", ReportsRunEngine.InferColumnType([true, false]));
        Assert.Equal("date", ReportsRunEngine.InferColumnType(["2026-12-01", "2026-12-02"]));
        Assert.Equal("datetime", ReportsRunEngine.InferColumnType(["2026-12-01T10:00:00Z"]));
        Assert.Equal("string", ReportsRunEngine.InferColumnType(["2026-12-01", "x"]));
        Assert.Equal("string", ReportsRunEngine.InferColumnType(["1", "2"]));
        Assert.Equal("string", ReportsRunEngine.InferColumnType([null, null]));
    }

    [Fact]
    public void NormalizesObjectRows_DeclaredTypesWin_WireValues()
    {
        var ds = new ReportDataset { Id = "d", Source = new ReportDatasetSource { Provider = "code", Source = "h" }, Columns = [new ReportColumn { Key = "n", Type = "number", Label = "N", Format = "currency" }] };
        var executed = new ExecutedDataset
        {
            ObjectRows = [new Dictionary<string, object?> { ["n"] = 1, ["when"] = DateTimeOffset.Parse("2026-12-01T00:00:00Z"), ["big"] = 1L << 60, ["none"] = null }],
        };
        var r = ReportsRunEngine.NormalizeDataset(ds, executed, 10);
        ReportsJsonAssert.Equal(JsonNode.Parse("""[{ "key": "n", "type": "number", "label": "N", "format": "currency" }, { "key": "when", "type": "datetime" }, { "key": "big", "type": "string" }, { "key": "none", "type": "string" }]"""), Json(r.Columns));
        ReportsJsonAssert.Equal(JsonNode.Parse("""[[1, "2026-12-01T00:00:00.000Z", "1152921504606846976", null]]"""), Json(r.Rows));
        Assert.Equal(5L, ReportsRunEngine.WireValue(5L));
        Assert.Null(ReportsRunEngine.WireValue(double.NaN));
    }
}
