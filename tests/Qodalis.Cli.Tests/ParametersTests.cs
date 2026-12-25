using System.Text.Json.Nodes;
using Qodalis.Cli.Expressions;
using Qodalis.Cli.Parameters;
using Xunit.Abstractions;
using Params = Qodalis.Cli.Parameters.Parameters;

namespace Qodalis.Cli.Tests;

/// <summary>One case of a list of a shared vector file with named lists (parameters, jobs): the theory row's display name is the case's name.</summary>
public sealed class ListVectorCase : IXunitSerializable
{
    private string _file = "";
    private string _list = "";
    private int _index;

    public ListVectorCase() { }

    public ListVectorCase(string file, string list, int index)
    {
        _file = file;
        _list = list;
        _index = index;
    }

    public JsonObject Case => (JsonObject)((JsonArray)FlowVectors.Load(_file)[_list]!)[_index]!;

    public string Name => (string)Case["name"]!;

    public override string ToString() => Name;

    public void Deserialize(IXunitSerializationInfo info)
    {
        _file = info.GetValue<string>("file");
        _list = info.GetValue<string>("list");
        _index = info.GetValue<int>("index");
    }

    public void Serialize(IXunitSerializationInfo info)
    {
        info.AddValue("file", _file);
        info.AddValue("list", _list);
        info.AddValue("index", _index);
    }

    public static IEnumerable<object[]> Rows(string file, string list)
    {
        var count = ((JsonArray)FlowVectors.Load(file)[list]!).Count;
        for (var i = 0; i < count; i++) yield return [new ListVectorCase(file, list, i)];
    }
}

/// <summary>The shared parameter model: validation, canonical form, schema and the check of values (the vectors, then the tests ported from Node).</summary>
public class ParametersTests
{
    private const string File = "2026-12-24-parameters-vectors.json";

    public static IEnumerable<object[]> Validate() => ListVectorCase.Rows(File, "validate");
    public static IEnumerable<object[]> Canonical() => ListVectorCase.Rows(File, "canonical");
    public static IEnumerable<object[]> Schema() => ListVectorCase.Rows(File, "schema");
    public static IEnumerable<object[]> Check() => ListVectorCase.Rows(File, "check");

    private static List<string> Sorted(IEnumerable<(string Code, string Field)> issues) => [.. issues.Select(i => $"{i.Code} {i.Field}").OrderBy(s => s, StringComparer.Ordinal)];

    [Theory]
    [MemberData(nameof(Validate))]
    public void Vector_Validate(ListVectorCase row)
    {
        var c = row.Case;
        var field = c["field"] is { } f ? (string)f! : "params";
        var issues = Params.Validate(c["params"], field);
        Assert.Equal(Sorted(((JsonArray)c["issues"]!).Select(i => ((string)i!["code"]!, (string)i["field"]!))), Sorted(issues.Select(i => (i.Code, i.Field))));
        Assert.All(issues, i => Assert.Equal("error", i.Severity));
    }

    [Theory]
    [MemberData(nameof(Canonical))]
    public void Vector_Canonical(ListVectorCase row)
    {
        var c = row.Case;
        var result = Params.Canonicalize((JsonArray)c["params"]!);
        Assert.True(FlowExpression.DeepEqual(c["result"], result), result.ToJsonString());
        // The member order is part of the form
        Assert.Equal(((JsonArray)c["result"]!).Select(o => string.Join(",", ((JsonObject)o!).Select(p => p.Key))), result.Select(o => string.Join(",", ((JsonObject)o!).Select(p => p.Key))));
    }

    [Theory]
    [MemberData(nameof(Schema))]
    public void Vector_Schema(ListVectorCase row)
    {
        var c = row.Case;
        var schema = Params.ToSchema(c["params"]);
        Assert.True(FlowExpression.DeepEqual(c["schema"], schema), schema.ToJsonString());
    }

    [Theory]
    [MemberData(nameof(Check))]
    public void Vector_Check(ListVectorCase row)
    {
        var c = row.Case;
        if (c["error"] is JsonObject error)
        {
            var thrown = Assert.Throws<ParameterValuesException>(() => Params.Check(c["params"], c["values"]));
            Assert.Equal((string)error["code"]!, thrown.Code);
            Assert.Equal((string)error["field"]!, thrown.Field);
        }
        else
        {
            var result = Params.Check(c["params"], c["values"]);
            Assert.True(FlowExpression.DeepEqual(c["result"], result), result.ToJsonString());
        }
    }

    // ------------------------------------------------------------------------------------------------ ported from parameters.test.ts

    private static JsonArray List() => (JsonArray)JsonNode.Parse("""
        [
          { "name": "name", "title": "Name", "type": "string", "required": true, "default": "world" },
          { "name": "count", "type": "number", "required": true },
          { "name": "level", "type": "select", "options": ["low", "high"], "default": "low", "description": "How loud" },
          { "name": "loud", "type": "boolean" },
          { "name": "note", "type": "text" },
          { "name": "extra", "type": "json" }
        ]
        """)!;

    private static List<string> F(string json, string field = "params") => [.. Params.Validate(JsonNode.Parse(json), field).Select(i => $"{i.Code} {i.Field}")];

    [Fact]
    public void ValidateParameters_AcceptsAGoodListAndAnAbsentOne()
    {
        Assert.Empty(Params.Validate(List()));
        Assert.Empty(Params.Validate(null));
    }

    [Fact]
    public void ValidateParameters_ReportsNamesTypesOptionsDefaultsDuplicatesAndTheLimitWithTheFieldPath()
    {
        Assert.Equal(["invalid_field params"], F("\"x\""));
        Assert.Equal(["invalid_field params.0.name"], F("""[{"name":"Bad","type":"string"}]"""));
        Assert.Equal(["invalid_field params.1.name"], F("""[{"name":"a","type":"string"},{"name":"a","type":"string"}]"""));
        Assert.Equal(["invalid_field inputs.0.type"], F("""[{"name":"a","type":"colour"}]""", "inputs"));
        Assert.Equal(["missing_field params.0.options"], F("""[{"name":"a","type":"select"}]"""));
        Assert.Equal(["missing_field params.0.options"], F("""[{"name":"a","type":"select","options":["x","x"]}]"""));
        Assert.Equal(["invalid_field params.0.options"], F("""[{"name":"a","type":"string","options":["x"]}]"""));
        Assert.Equal(["invalid_field params.0.default"], F("""[{"name":"a","type":"select","options":["x"],"default":"y"}]"""));
        Assert.Equal(["invalid_field params.0.default"], F("""[{"name":"a","type":"number","default":"1"}]"""));
        Assert.Equal(["invalid_field params.0.required"], F("""[{"name":"a","type":"string","required":"yes"}]"""));
        var many = new JsonArray([.. Enumerable.Range(0, 31).Select(i => (JsonNode?)new JsonObject { ["name"] = $"p{i}", ["type"] = "string" })]);
        Assert.Equal(["invalid_field params"], Params.Validate(many).Select(i => $"{i.Code} {i.Field}"));
        var custom = Params.Validate(JsonNode.Parse("""[{"name":"a","type":"string","default":"x"}]"""), "params", (v, at) => [new ParameterIssue("custom", at, v)]);
        Assert.Equal(["params.0.default"], custom.Select(i => i.Field));
    }

    [Fact]
    public void ParametersToSchema_TitlesDescriptionsDefaultsEnumMultilineAndRequired_OnlyWithoutADefault()
    {
        var expected = JsonNode.Parse("""
            {
              "type": "object",
              "properties": {
                "name": { "type": "string", "title": "Name", "default": "world" },
                "count": { "type": "number", "title": "count" },
                "level": { "type": "string", "enum": ["low", "high"], "title": "level", "description": "How loud", "default": "low" },
                "loud": { "type": "boolean", "title": "loud" },
                "note": { "type": "string", "format": "multiline", "title": "note" },
                "extra": { "title": "extra" }
              },
              "required": ["count"]
            }
            """);
        Assert.True(FlowExpression.DeepEqual(expected, Params.ToSchema(List())));
        Assert.True(FlowExpression.DeepEqual(JsonNode.Parse("""{"type":"object","properties":{}}"""), Params.ToSchema(null)));
    }

    private static JsonObject Ok(string values) => Params.Check(List(), JsonNode.Parse(values));

    private static string?[] Fail(string values)
    {
        try
        {
            Params.Check(List(), JsonNode.Parse(values));
        }
        catch (ParameterValuesException e)
        {
            return [e.Code, e.Field];
        }
        return [];
    }

    [Fact]
    public void CheckParameterValues_AppliesDefaults_KeepsTypedValuesAndLeavesOptionalOnesAbsent()
    {
        Assert.True(FlowExpression.DeepEqual(JsonNode.Parse("""{"name":"world","count":3,"level":"low","loud":true,"extra":{"a":1}}"""), Ok("""{"count":3,"loud":true,"extra":{"a":1}}""")));
        Assert.Equal("world", (string)Ok("""{"count":1,"name":""}""")["name"]!);
        Assert.Empty(Params.Check(null, null));
    }

    [Fact]
    public void CheckParameterValues_InvalidInputWithTheField_UnknownNameWrongTypeSelectOutsideOptionsMissingRequired()
    {
        Assert.Equal(["invalid_input", "count"], Fail("{}"));
        Assert.Equal(["invalid_input", "nope"], Fail("""{"count":1,"nope":1}"""));
        Assert.Equal(["invalid_input", "count"], Fail("""{"count":"1"}"""));
        Assert.Equal(["invalid_input", "level"], Fail("""{"count":1,"level":"mid"}"""));
        Assert.Equal(["invalid_input", "loud"], Fail("""{"count":1,"loud":"yes"}"""));
        Assert.Equal(["invalid_input", "extra"], Fail("""{"count":1,"extra":5}"""));
        Assert.Equal(["invalid_input", ""], Fail("[1]"));
    }

    [Fact]
    public void CanonicalizeParameters_DropsEmptyMembersAndKeepsRequiredOnlyWhenTrue()
    {
        var input = (JsonArray)JsonNode.Parse("""[{"name":"a","type":"select","options":["x"],"title":"","required":false,"default":null}]""")!;
        Assert.True(FlowExpression.DeepEqual(JsonNode.Parse("""[{"name":"a","type":"select","options":["x"]}]"""), Params.Canonicalize(input)));
    }
}
