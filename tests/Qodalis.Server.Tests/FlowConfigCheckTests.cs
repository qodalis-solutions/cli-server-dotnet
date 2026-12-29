using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Flows;

namespace Qodalis.Server.Tests;

/// <summary>The config schema check (the JSON Schema subset of contract section 7): codes, dotted fields, formats.</summary>
public sealed class FlowConfigCheckTests
{
    private static JsonObject Obj(string json) => (JsonObject)JsonNode.Parse(json)!;

    private static readonly JsonObject Schema = Obj("""
    {
      "type": "object",
      "required": ["name"],
      "properties": {
        "name": { "type": "string" },
        "n": { "type": "integer", "minimum": 1, "maximum": 5 },
        "x": { "type": "number" },
        "on": { "type": "boolean" },
        "mode": { "type": "string", "enum": ["a", "b"] },
        "list": { "type": "array", "items": { "type": "string" } },
        "free": { "type": "object" },
        "nested": { "type": "object", "properties": { "inner": { "type": "string" } }, "required": ["inner"] },
        "cond": { "type": "string", "format": "expression" },
        "any": {}
      }
    }
    """);

    private static List<string> Codes(string config) => FlowConfigCheck.Check(Schema, Obj(config)).Select(i => $"{i.Code}:{i.Field}").ToList();

    [Fact]
    public void AValidConfig_HasNoIssue() =>
        Assert.Empty(Codes("""{"name":"x","n":3,"x":1.5,"on":true,"mode":"a","list":["a"],"free":{"k":[1,{"z":"ok"}]},"nested":{"inner":"i"},"cond":"a > 1","any":[1,"two"]}"""));

    [Fact]
    public void MissingField_ARequiredFieldAbsentNullOrEmpty_AlsoNested()
    {
        Assert.Equal(["missing_field:name"], Codes("{}"));
        Assert.Equal(["missing_field:name"], Codes("""{"name":null}"""));
        Assert.Equal(["missing_field:name"], Codes("""{"name":""}"""));
        Assert.Equal(["missing_field:nested.inner"], Codes("""{"name":"x","nested":{}}"""));
    }

    [Fact]
    public void InvalidField_TypeEnumRangeAndUnknownKey_WithDottedPaths()
    {
        Assert.Equal(["invalid_field:name"], Codes("""{"name":5}"""));
        Assert.Equal(["invalid_field:mode", "invalid_field:n", "invalid_field:on", "invalid_field:x"], Codes("""{"name":"x","n":6,"x":"a","on":"true","mode":"c"}""").Order(StringComparer.Ordinal));
        Assert.Equal(["invalid_field:n"], Codes("""{"name":"x","n":1.5}"""));
        Assert.Empty(Codes("""{"name":"x","list":["a",2]}""")); // a number in a list of strings is accepted (section 7)
        Assert.Equal(["invalid_field:list.1"], Codes("""{"name":"x","list":["a",true]}"""));
        Assert.Equal(["invalid_field:free"], Codes("""{"name":"x","free":"no"}"""));
        Assert.Equal(["invalid_field:extra"], Codes("""{"name":"x","extra":1}"""));
        Assert.Equal(["invalid_field:nested.more"], Codes("""{"name":"x","nested":{"inner":"i","more":1}}"""));
        var open = (JsonObject)Schema.DeepClone();
        open["additionalProperties"] = true;
        Assert.Empty(FlowConfigCheck.Check(open, Obj("""{"name":"x","extra":1}""")));
    }

    [Fact]
    public void InvalidExpression_AnExpressionFieldAndATemplateInAnyString_WithTheDottedPath()
    {
        Assert.Equal(["invalid_expression:cond"], Codes("""{"name":"x","cond":"a >"}"""));
        Assert.Equal(["invalid_expression:free.deep.0", "invalid_expression:name"], Codes("""{"name":"a {{ b +","free":{"deep":["{{ ) }}"]}}""").Order(StringComparer.Ordinal));
        Assert.Empty(Codes("""{"name":"a {{ b }} c"}"""));
    }

    [Fact]
    public void CronTimeZoneAndDurationFormats()
    {
        var formats = Obj("""{"type":"object","properties":{"c":{"type":"string","format":"cron"},"z":{"type":"string","format":"time-zone"},"d":{"type":"string","format":"duration"}}}""");
        List<string?> Bad(string config) => FlowConfigCheck.Check(formats, Obj(config)).Select(i => i.Field).ToList();
        Assert.Empty(Bad("""{"c":"*/5 0-6 1,15 * 1-5","z":"Europe/Bucharest","d":"1.5h"}"""));
        Assert.Equal(["c", "z", "d"], Bad("""{"c":"* * * *","z":"Mars/Base","d":"5"}"""));
        // a placeholder is rendered later and checked then
        Assert.Empty(Bad("""{"c":"{{ vars.cron }}","z":"{{ vars.zone }}","d":"{{ vars.d }}"}"""));
    }

    [Fact]
    public void CronProblem_FiveFieldsOfDigitsAndStarSlashCommaDashWithinRange()
    {
        foreach (var ok in new[] { "* * * * *", "0 0 * * 0", "*/15 9-17 * * 1-5", "0,30 * 1 1 7", "5/10 * * * *" }) Assert.Null(FlowConfigCheck.CronProblem(ok));
        foreach (var bad in new[] { "* * * *", "* * * * * *", "60 * * * *", "* 24 * * *", "* * 0 * *", "* * * 13 *", "* * * * 8", "5-1 * * * *", "*/0 * * * *", "? * * * *", "@daily", "L * * * *", "* * * JAN *", "* * * * MON" })
            Assert.NotNull(FlowConfigCheck.CronProblem(bad));
    }

    [Fact]
    public void IsTimeZone_IanaNamesOnly()
    {
        Assert.True(FlowConfigCheck.IsTimeZone("UTC"));
        Assert.True(FlowConfigCheck.IsTimeZone("America/New_York"));
        Assert.False(FlowConfigCheck.IsTimeZone("Nowhere/City"));
        Assert.False(FlowConfigCheck.IsTimeZone(""));
    }

    [Fact]
    public void CheckRendered_TreatsValuesAsData_AndAnExpressionFieldHoldsAnyValue()
    {
        var schema = Obj("""{"type":"object","required":["cond","text"],"properties":{"cond":{"type":"string","format":"expression"},"text":{"type":"string"}}}""");
        Assert.Empty(FlowConfigCheck.CheckRendered(schema, Obj("""{"cond":true,"text":"has {{ in it"}""")));
        Assert.Equal(["missing_field"], FlowConfigCheck.CheckRendered(schema, Obj("""{"cond":true,"text":""}""")).Select(i => i.Code));
    }

    [Fact]
    public void CheckInput_TheFirstProblemWithItsDottedField()
    {
        var schema = Obj("""{"type":"object","required":["a"],"properties":{"a":{"type":"integer","minimum":1},"b":{"type":"array","items":{"type":"string"}}},"additionalProperties":false}""");
        Assert.Null(FlowConfigCheck.CheckInput(schema, JsonNode.Parse("""{"a":2,"b":["x"]}""")));
        Assert.Equal("a", FlowConfigCheck.CheckInput(schema, JsonNode.Parse("{}"))!.Value.Field);
        Assert.Equal("b.1", FlowConfigCheck.CheckInput(schema, JsonNode.Parse("""{"a":2,"b":["x",1]}"""))!.Value.Field);
        Assert.Equal("c", FlowConfigCheck.CheckInput(schema, JsonNode.Parse("""{"a":2,"c":1}"""))!.Value.Field);
    }
}
