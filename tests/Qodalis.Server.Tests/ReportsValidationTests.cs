using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Reports;

namespace Qodalis.Server.Tests;

public class ReportsValidationTests
{
    private static JsonObject Base() => JsonNode.Parse("""
        {
          "id": "sales.weekly",
          "title": "Sales",
          "parameters": [{ "key": "range", "label": "Range", "type": "dateRange", "default": "last-7-days" }],
          "datasets": [{ "id": "daily", "source": { "provider": "data-explorer", "source": "main", "query": "select 1" }, "columns": [{ "key": "day", "type": "datetime" }, { "key": "amount", "type": "number" }] }],
          "blocks": [
            { "id": "total", "type": "stat", "dataset": "daily", "value": "amount", "aggregate": "sum", "compare": "previous-period" },
            { "id": "trend", "type": "chart", "dataset": "daily", "width": 6, "chart": { "kind": "line", "x": "day", "bucket": "day", "series": [{ "column": "amount" }] } }
          ]
        }
        """)!.AsObject();

    private static (string Path, string Message) Invalid(JsonNode? def)
    {
        var e = Assert.Throws<ReportException>(() => ReportsValidation.Validate(def));
        Assert.Equal("invalid_definition", e.Code);
        Assert.Equal(400, e.Status);
        return ((string)e.Extra["path"]!, e.Message);
    }

    private static JsonNode J(string json) => JsonNode.Parse(json)!;

    [Fact]
    public void AcceptsAValidDefinition_AndDefaultsOriginAndVersion()
    {
        var d = ReportsValidation.Validate(Base());
        Assert.Equal("ui", d.Origin);
        Assert.Equal(1, d.Version);
        Assert.Equal("sales.weekly", d.Id);
        Assert.Equal(2, d.Blocks.Count);
    }

    [Fact]
    public void ADefinitionBuiltInCode_GoesThroughTheSameChecks()
    {
        var def = new ReportDefinition
        {
            Id = "code.report",
            Title = "Code",
            Origin = "code",
            Version = 4,
            Datasets = [new ReportDataset { Id = "d", Source = new ReportDatasetSource { Provider = "code", Source = "h" } }],
            Blocks = [new ReportBlock { Id = "t", Type = "table", Dataset = "d" }],
        };
        var validated = ReportsValidation.Validate(def);
        Assert.Equal("code", validated.Origin);
        Assert.Equal(4, validated.Version);
        def.Blocks[0].Dataset = "nope";
        var e = Assert.Throws<ReportException>(() => ReportsValidation.Validate(def));
        Assert.Equal("blocks[0].dataset", e.Extra["path"]);
    }

    [Fact]
    public void ChecksTheIdPatternAndRequiredFields()
    {
        var a = Base();
        a["id"] = "Bad Id";
        Assert.Equal("id", Invalid(a).Path);
        var b = Base();
        b["title"] = "";
        Assert.Equal("title", Invalid(b).Path);
        Assert.Equal("", Invalid(null).Path);
        var c = Base();
        c["id"] = "preview";
        Assert.Equal("id", Invalid(c).Path);
    }

    [Fact]
    public void RequiresUniqueIds()
    {
        var d = Base();
        d["parameters"]!.AsArray().Add(d["parameters"]![0]!.DeepClone());
        Assert.Equal("parameters[1].key", Invalid(d).Path);
        var e = Base();
        e["datasets"]!.AsArray().Add(e["datasets"]![0]!.DeepClone());
        Assert.Equal("datasets[1].id", Invalid(e).Path);
        var f = Base();
        f["blocks"]![1]!["id"] = "total";
        Assert.Equal("blocks[1].id", Invalid(f).Path);
    }

    [Fact]
    public void ChecksKeyPatterns()
    {
        var d = Base();
        d["parameters"]![0]!["key"] = "1bad";
        Assert.Equal("parameters[0].key", Invalid(d).Path);
        var e = Base();
        e["datasets"]![0]!["id"] = "with space";
        Assert.Equal("datasets[0].id", Invalid(e).Path);
    }

    [Fact]
    public void BlocksReferenceExistingDatasetsAndColumns()
    {
        var d = Base();
        d["blocks"]![0]!["dataset"] = "nope";
        Assert.Equal("blocks[0].dataset", Invalid(d).Path);
        var e = Base();
        e["blocks"]![0]!["value"] = "missing";
        Assert.Equal("blocks[0].value", Invalid(e).Path);
        var f = Base();
        f["blocks"]![1]!["chart"]!["series"]![0]!["column"] = "missing";
        Assert.Equal("blocks[1].chart.series[0].column", Invalid(f).Path);
    }

    [Fact]
    public void DoesNotCheckColumnsOfADatasetWhoseColumnsAreUnknown()
    {
        var d = Base();
        d["datasets"]![0]!.AsObject().Remove("columns");
        d["blocks"]![0]!["value"] = "anything";
        ReportsValidation.Validate(d);
    }

    [Fact]
    public void KnowsTheOutputColumnsOfABuilderDataset()
    {
        var d = Base();
        d["datasets"] = J("""[{ "id": "b", "source": { "provider": "data-explorer", "source": "main", "model": { "from": { "table": "orders" }, "columns": [{ "column": "total", "aggregate": "sum" }] } } }]""");
        d["blocks"] = J("""[{ "id": "s", "type": "stat", "dataset": "b", "value": "sum_total" }]""");
        ReportsValidation.Validate(d);
        d["blocks"]![0]!["value"] = "total";
        Assert.Equal("blocks[0].value", Invalid(d).Path);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(13)]
    [InlineData(1.5)]
    public void LimitsTheWidthTo1To12(double width)
    {
        var d = Base();
        d["blocks"]![1]!["width"] = width;
        Assert.Equal("blocks[1].width", Invalid(d).Path);
    }

    [Fact]
    public void AWidthOf12IsFine()
    {
        var ok = Base();
        ok["blocks"]![1]!["width"] = 12;
        ReportsValidation.Validate(ok);
    }

    [Fact]
    public void ChecksChartOptions()
    {
        var donut = Base();
        donut["blocks"]![1]!["chart"] = J("""{ "kind": "donut", "x": "day", "series": [{ "column": "amount" }, { "column": "amount" }] }""");
        Assert.Equal("blocks[1].chart.series", Invalid(donut).Path);
        var combo = Base();
        combo["blocks"]![1]!["chart"] = J("""{ "kind": "combo", "x": "day", "series": [{ "column": "amount" }] }""");
        Assert.Equal("blocks[1].chart.series", Invalid(combo).Path);
        var kind = Base();
        kind["blocks"]![1]!["chart"]!["series"]![0]!["kind"] = "bar";
        Assert.Equal("blocks[1].chart.series[0]", Invalid(kind).Path);
        var horizontal = Base();
        horizontal["blocks"]![1]!["chart"]!["horizontal"] = true;
        Assert.Equal("blocks[1].chart.horizontal", Invalid(horizontal).Path);
        var empty = Base();
        empty["blocks"]![1]!["chart"]!["series"] = new JsonArray();
        Assert.Equal("blocks[1].chart.series", Invalid(empty).Path);
        var bucket = Base();
        bucket["blocks"]![1]!["chart"]!["bucket"] = "decade";
        Assert.Equal("blocks[1].chart.bucket", Invalid(bucket).Path);
    }

    [Fact]
    public void CompareNeedsExactlyOneDateRangeParameter()
    {
        var none = Base();
        none["parameters"] = new JsonArray();
        Assert.Equal("blocks[0].compare", Invalid(none).Path);
        var two = Base();
        two["parameters"]!.AsArray().Add(J("""{ "key": "other", "label": "Other", "type": "dateRange" }"""));
        Assert.Equal("blocks[0].compare", Invalid(two).Path);
    }

    [Fact]
    public void ChecksTheTextTemplateCompiles()
    {
        var d = Base();
        d["blocks"]!.AsArray().Add(J("""{ "id": "note", "type": "text", "markdown": "Rows: {{ datasets.daily.rowCount }}" }"""));
        ReportsValidation.Validate(d);
        d["blocks"]![2]!["markdown"] = "{{ unclosed";
        Assert.Equal("blocks[2].markdown", Invalid(d).Path);
    }

    [Fact]
    public void ChecksDatasetParameterMappings()
    {
        var d = Base();
        d["datasets"]![0]!["params"] = J("""{ "start": "range.from" }""");
        ReportsValidation.Validate(d);
        d["datasets"]![0]!["params"] = J("""{ "start": "range.middle" }""");
        Assert.Equal("datasets[0].params.start", Invalid(d).Path);
        d["datasets"]![0]!["params"] = J("""{ "start": "nope" }""");
        Assert.Equal("datasets[0].params.start", Invalid(d).Path);
    }

    [Fact]
    public void ChecksEnumOptions()
    {
        var d = Base();
        d["parameters"]!.AsArray().Add(J("""{ "key": "kind", "label": "Kind", "type": "enum" }"""));
        Assert.Equal("parameters[1].options", Invalid(d).Path);
        d["parameters"]![1]!["options"] = J("""{ "dataset": "nope", "value": "a", "label": "b" }""");
        Assert.Equal("parameters.kind.options.dataset", Invalid(d).Path);
        d["parameters"]![1]!["options"] = J("""[{ "value": "a", "label": "A" }]""");
        ReportsValidation.Validate(d);
    }

    [Fact]
    public void ChecksADefaultAgainstItsParameter()
    {
        var d = Base();
        d["parameters"]![0]!["default"] = "next-decade";
        Assert.Equal("parameters[0].default", Invalid(d).Path);
    }

    private static JsonObject Model(string extra)
    {
        var d = Base();
        var model = J("""{ "from": { "table": "orders" }, "columns": [{ "column": "id" }] }""").AsObject();
        foreach (var (k, v) in J(extra).AsObject()) model[k] = v!.DeepClone();
        d["datasets"] = new JsonArray(new JsonObject { ["id"] = "b", ["source"] = new JsonObject { ["provider"] = "data-explorer", ["source"] = "main", ["model"] = model } });
        d["blocks"] = new JsonArray();
        return d;
    }

    [Fact]
    public void Source_NeedsAProviderAndASource_AndAtMostOneOfQueryAndModel()
    {
        var d = Base();
        d["datasets"]![0]!["source"]!["provider"] = "Bad Provider";
        Assert.Equal("datasets[0].source.provider", Invalid(d).Path);
        var e = Base();
        e["datasets"]![0]!["source"]!.AsObject().Remove("provider");
        Assert.Equal("datasets[0].source.provider", Invalid(e).Path);
        var f = Base();
        f["datasets"]![0]!["source"]!["source"] = "";
        Assert.Equal("datasets[0].source.source", Invalid(f).Path);
        var g = Base();
        g["datasets"]![0]!["source"]!["model"] = J("""{ "from": { "table": "t" }, "columns": [{ "column": "id" }] }""");
        Assert.Equal("datasets[0].source", Invalid(g).Path);
        var h = Base();
        h["datasets"]![0]!["source"] = J("""{ "provider": "code", "source": "h", "options": { "x": 1 } }""");
        ReportsValidation.Validate(h);
    }

    [Fact]
    public void Builder_AcceptsAWellFormedModel() =>
        ReportsValidation.Validate(Model("""{ "where": [{ "column": "created_at", "op": "inRange", "value": { "param": "range" } }], "limit": 10 }"""));

    [Fact]
    public void Builder_RejectsUnknownOperatorsMissingColumnsParametersThatDoNotExistAndBadLimits()
    {
        Assert.Equal("datasets[0].source.model.where[0]", Invalid(Model("""{ "where": [{ "column": "id", "op": "like", "value": 1 }] }""")).Path);
        Assert.Equal("datasets[0].source.model.columns", Invalid(Model("""{ "columns": [] }""")).Path);
        Assert.Equal("datasets[0].source.model", Invalid(Model("""{ "where": [{ "column": "id", "op": "=", "value": { "param": "nope" } }] }""")).Path);
        Assert.Equal("datasets[0].source.model.limit", Invalid(Model("""{ "limit": 0 }""")).Path);
        Assert.Equal("datasets[0].source.model.where[0]", Invalid(Model("""{ "where": [{ "column": "id", "op": "between", "value": [1] }] }""")).Path);
    }

    [Fact]
    public void Builder_InRangeNeedsADateRangeParameter()
    {
        var d = Model("""{ "where": [{ "column": "created_at", "op": "inRange", "value": { "param": "range" } }] }""");
        d["parameters"]![0]!["type"] = "string";
        d["parameters"]![0]!.AsObject().Remove("default");
        Assert.Equal("datasets[0].source.model.where[0]", Invalid(d).Path);
    }

    // --- parameter values ---

    private static readonly long Now = ReportsTime.ParseInstant("2026-12-19T10:30:00Z", "UTC")!.Value;

    private static List<ReportParameter> Ps(string json) => JsonSerializer.Deserialize<List<ReportParameter>>(json, ReportsJson.Options)!;

    private static Dictionary<string, object?> Run(string parameters, string input, string tz = "UTC") =>
        ReportsParameters.Resolve(Ps(parameters), (Dictionary<string, object?>)Js.Plain(JsonNode.Parse(input))!, tz, Now);

    private static void Fails(string parameters, string input, string parameter)
    {
        var e = Assert.Throws<ReportException>(() => Run(parameters, input));
        Assert.Equal("invalid_parameter", e.Code);
        Assert.Equal(400, e.Status);
        Assert.Equal(parameter, e.Extra["parameter"]);
    }

    private static void AssertResolved(string expectedJson, Dictionary<string, object?> actual) =>
        ReportsJsonAssert.Equal(JsonNode.Parse(expectedJson), JsonSerializer.SerializeToNode(actual, ReportsJson.Options));

    [Fact]
    public void CoercesStringsFromAQueryStringOrParamOption()
    {
        var r = Run("""
            [{ "key": "n", "label": "n", "type": "number" }, { "key": "i", "label": "i", "type": "integer" }, { "key": "b", "label": "b", "type": "boolean" },
             { "key": "d", "label": "d", "type": "date" }, { "key": "dt", "label": "dt", "type": "datetime" },
             { "key": "m", "label": "m", "type": "multiEnum", "options": [{ "value": "a", "label": "A" }, { "value": "b", "label": "B" }] }]
            """, """{ "n": "1.5", "i": "7", "b": "true", "d": "2026-12-01", "dt": "2026-12-01T10:00:00+02:00", "m": "a,b" }""");
        AssertResolved("""{ "n": 1.5, "i": 7, "b": true, "d": "2026-12-01", "dt": "2026-12-01T08:00:00.000Z", "m": ["a", "b"] }""", r);
    }

    [Fact]
    public void AcceptsJsonArraysForMultiEnumAndObjectsForDateRange()
    {
        var r = Run("""
            [{ "key": "m", "label": "m", "type": "multiEnum", "options": [{ "value": "a", "label": "A" }] }, { "key": "r", "label": "r", "type": "dateRange" }]
            """, """{ "m": "[\"a\"]", "r": "{\"from\":\"2026-12-01\",\"to\":\"2026-12-08\"}" }""");
        AssertResolved("""{ "m": ["a"], "r": { "from": "2026-12-01T00:00:00.000Z", "to": "2026-12-08T00:00:00.000Z" } }""", r);
    }

    [Fact]
    public void ResolvesDateRangeDatesAndPresetsInTheTimeZone()
    {
        const string p = """[{ "key": "r", "label": "r", "type": "dateRange" }]""";
        AssertResolved("""{ "r": { "from": "2026-11-30T22:00:00.000Z", "to": "2026-12-01T22:00:00.000Z" } }""", Run(p, """{ "r": { "from": "2026-12-01", "to": "2026-12-02" } }""", "Europe/Chisinau"));
        AssertResolved("""{ "r": { "from": "2026-12-17T22:00:00.000Z", "to": "2026-12-18T22:00:00.000Z" } }""", Run(p, """{ "r": "yesterday" }""", "Europe/Chisinau"));
        AssertResolved("""{ "r": { "from": "2026-12-01T00:00:00.000Z", "to": "2026-12-06T00:00:00.000Z" } }""", Run(p, """{ "r": "2026-12-01..2026-12-05" }"""));
        AssertResolved("""{ "r": { "from": "2026-11-01T00:00:00.000Z", "to": "2026-12-01T00:00:00.000Z" } }""", Run("""[{ "key": "r", "label": "r", "type": "dateRange", "default": "last-month" }]""", "{}"));
    }

    [Fact]
    public void UsesDefaults_NullsOptionalParameters_AndRequiresRequiredOnes()
    {
        AssertResolved("""{ "a": "x", "b": null }""", Run("""[{ "key": "a", "label": "a", "type": "string", "default": "x" }, { "key": "b", "label": "b", "type": "number" }]""", "{}"));
        Fails("""[{ "key": "a", "label": "A", "type": "string", "required": true }]""", "{}", "a");
    }

    [Fact]
    public void RejectsWrongTypes()
    {
        Fails("""[{ "key": "n", "label": "n", "type": "number" }]""", """{ "n": "abc" }""", "n");
        Fails("""[{ "key": "i", "label": "i", "type": "integer" }]""", """{ "i": "1.5" }""", "i");
        Fails("""[{ "key": "b", "label": "b", "type": "boolean" }]""", """{ "b": "maybe" }""", "b");
        Fails("""[{ "key": "d", "label": "d", "type": "date" }]""", """{ "d": "2026-13-40" }""", "d");
        Fails("""[{ "key": "dt", "label": "dt", "type": "datetime" }]""", """{ "dt": "yesterday" }""", "dt");
        Fails("""[{ "key": "r", "label": "r", "type": "dateRange" }]""", """{ "r": "next-year" }""", "r");
        Fails("""[{ "key": "r", "label": "r", "type": "dateRange" }]""", """{ "r": { "from": "2026-12-09", "to": "2026-12-01" } }""", "r");
    }

    [Fact]
    public void ChecksMinMaxAndEnumMembership()
    {
        Fails("""[{ "key": "n", "label": "n", "type": "number", "min": 1 }]""", """{ "n": 0 }""", "n");
        Fails("""[{ "key": "n", "label": "n", "type": "integer", "max": 5 }]""", """{ "n": 6 }""", "n");
        Fails("""[{ "key": "s", "label": "s", "type": "string", "max": 2 }]""", """{ "s": "abc" }""", "s");
        Fails("""[{ "key": "s", "label": "s", "type": "string", "min": 2 }]""", """{ "s": "a" }""", "s");
        Fails("""[{ "key": "e", "label": "e", "type": "enum", "options": [{ "value": "a", "label": "A" }] }]""", """{ "e": "z" }""", "e");
        Fails("""[{ "key": "m", "label": "m", "type": "multiEnum", "options": [{ "value": "a", "label": "A" }] }]""", """{ "m": ["a", "z"] }""", "m");
        Run("""[{ "key": "n", "label": "n", "type": "number", "min": 1, "max": 5 }]""", """{ "n": 3 }""");
    }

    [Fact]
    public void DoesNotCheckMembershipAgainstOptionsTakenFromADataset() =>
        AssertResolved("""{ "e": "anything" }""", Run("""[{ "key": "e", "label": "e", "type": "enum", "options": { "dataset": "d", "value": "v", "label": "l" } }]""", """{ "e": "anything" }"""));

    [Fact]
    public void TheTextFormOfARange_TakesADateOnlyToAsTheLastDay_AndATimeToAsExclusive()
    {
        const string p = """[{ "key": "r", "label": "r", "type": "dateRange" }]""";
        AssertResolved("""{ "r": { "from": "2026-12-01T00:00:00.000Z", "to": "2026-12-05T12:00:00.000Z" } }""", Run(p, """{ "r": "2026-12-01..2026-12-05T12:00:00Z" }"""));
        Fails(p, """{ "r": "2026-12-05..2026-12-01" }""", "r");
    }

    [Fact]
    public void RejectsAnUnknownTimeZone()
    {
        var e = Assert.Throws<ReportException>(() => ReportsParameters.Resolve([], new Dictionary<string, object?>(), "Mars/Phobos", Now));
        Assert.Equal("invalid_parameter", e.Code);
        Assert.Equal("timeZone", e.Extra["parameter"]);
    }
}
