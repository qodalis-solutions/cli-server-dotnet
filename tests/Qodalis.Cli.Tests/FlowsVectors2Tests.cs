using System.Reflection;
using System.Text.Json.Nodes;
using Qodalis.Cli.Expressions;
using Qodalis.Cli.Plugin.Flows;
using Qodalis.Cli.Plugin.Flows.Yaml;
using Xunit.Abstractions;

namespace Qodalis.Cli.Tests;

/// <summary>One read or write case of the second YAML vector file.</summary>
public sealed class FlowYaml2Case : IXunitSerializable
{
    private string _list = "";
    private int _index;

    public FlowYaml2Case() { }

    public FlowYaml2Case(string list, int index)
    {
        _list = list;
        _index = index;
    }

    public JsonObject Case => (JsonObject)((JsonArray)FlowVectors.Load(FlowsVectorSteps.Yaml2)[_list]!)[_index]!;

    public override string ToString() => (string)Case["name"]!;

    public void Deserialize(IXunitSerializationInfo info)
    {
        _list = info.GetValue<string>("list");
        _index = info.GetValue<int>("index");
    }

    public void Serialize(IXunitSerializationInfo info)
    {
        info.AddValue("list", _list);
        info.AddValue("index", _index);
    }
}

/// <summary>
/// The second sets of shared vectors for validation and YAML (<c>flows-validation-vectors-2.json</c>, <c>flows-yaml-vectors-2.json</c>), ports of Node's
/// <c>vectors-2-validation</c> and <c>vectors-2-yaml</c>. Every case runs (tasks, loops, event waits, webhooks, runners, lanes, subflows,
/// log and check).
/// </summary>
public sealed class FlowsVectors2Tests
{
    private static readonly Lazy<(FlowStepRegistry Registry, FlowValidationContext Context)> ValidationSetup = new(() =>
    {
        var first = FlowVectors.Validation;
        var registry = FlowsVectorSteps.Registry(first, FlowsVectorSteps.Validation2);
        var permissions = FlowsVectorSteps.Permissions(first, FlowsVectorSteps.Validation2);
        var commandPermissions = (JsonObject)FlowVectors.Load(first)["commandPermissions"]!;
        var context = new FlowValidationContext(permissions.Contains,
            command => commandPermissions[command.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? ""] is JsonArray list ? list.Select(p => (string)p!).ToList() : [],
            (int?)FlowVectors.Load(FlowsVectorSteps.Validation2)["maxRunDays"]);
        return (registry, context);
    });

    private static readonly Lazy<FlowStepRegistry> YamlRegistry = new(() => FlowsVectorSteps.Registry(FlowYamlVectors.FileName, FlowsVectorSteps.Yaml2));

    private static FlowValidationContext YamlContext() => new(FlowsVectorSteps.Permissions(FlowYamlVectors.FileName, FlowsVectorSteps.Yaml2).Contains);

    public static IEnumerable<object[]> ValidationCases() => FlowVectors.Rows(FlowsVectorSteps.Validation2);

    private static IEnumerable<object[]> Yaml(string list)
    {
        var count = ((JsonArray)FlowVectors.Load(FlowsVectorSteps.Yaml2)[list]!).Count;
        for (var i = 0; i < count; i++) yield return [new FlowYaml2Case(list, i)];
    }

    public static IEnumerable<object[]> YamlReadCases() => Yaml("read");

    public static IEnumerable<object[]> YamlWriteCases() => Yaml("write");

    [Fact]
    public void TheFilesHaveTheirCases()
    {
        Assert.Equal(90, ((JsonArray)FlowVectors.Load(FlowsVectorSteps.Validation2)["cases"]!).Count);
        Assert.Equal(28, ((JsonArray)FlowVectors.Load(FlowsVectorSteps.Yaml2)["read"]!).Count);
        Assert.Equal(12, ((JsonArray)FlowVectors.Load(FlowsVectorSteps.Yaml2)["write"]!).Count);
    }

    // ---------------------------------------------------------------------------------------------------- validation

    private static bool IssueMatches(FlowIssue actual, JsonObject expected) =>
        (expected["code"] is not { } code || (string)code! == actual.Code)
        && (expected["nodeId"] is not { } n || (string)n! == actual.NodeId)
        && (expected["edgeId"] is not { } e || (string)e! == actual.EdgeId)
        && (expected["field"] is not { } f || (string)f! == actual.Field)
        && (expected["severity"] is not { } s || (string)s! == actual.Severity);

    [Theory]
    [MemberData(nameof(ValidationCases))]
    public void ValidationVector(FlowVectorCase vector)
    {
        var c = vector.Case;
        var (registry, context) = ValidationSetup.Value;
        var actual = FlowValidator.Validate((JsonObject)c["definition"]!.DeepClone(), registry, context);
        var rest = actual.ToList();
        var unmatched = new List<string>();
        var expectedIssues = ((JsonArray)c["issues"]!).Select(i => (JsonObject)i!).ToList();
        foreach (var expected in expectedIssues)
        {
            var at = rest.FindIndex(a => IssueMatches(a, expected));
            if (at >= 0) rest.RemoveAt(at);
            else unmatched.Add(expected.ToJsonString());
        }
        Assert.True(unmatched.Count == 0 && rest.Count == 0, $"unmatched: [{string.Join("; ", unmatched)}] extra: [{string.Join("; ", rest.Select(r => r.ToJson().ToJsonString()))}]");
        Assert.Equal(!expectedIssues.Any(i => ((string?)i["severity"] ?? "error") == "error"), FlowValidator.IsValid(actual));
    }

    // ---------------------------------------------------------------------------------------------------- YAML

    private static string KeyOf(int? line, int? column, string code) => line == null ? code : $"{line}:{column} {code}";

    [Theory]
    [MemberData(nameof(YamlWriteCases))]
    public void YamlWriterVector(FlowYaml2Case vector)
    {
        var c = vector.Case;
        var flows = c["flows"] is JsonArray list ? list.Select(f => FlowYamlVectors.Input(f!)).ToList() : [FlowYamlVectors.Input(c["flow"]!)];
        Assert.Equal((string)c["yaml"]!, FlowYamlWriter.Write(flows, YamlRegistry.Value));
    }

    [Theory]
    [MemberData(nameof(YamlWriteCases))]
    public void YamlWriteCase_ReadsBackToTheSameFlow(FlowYaml2Case vector)
    {
        var c = vector.Case;
        if (c["noReadBack"] is { } n && (bool)n) return;
        var flows = c["flows"] is JsonArray list ? list.Select(f => (JsonObject)f!).ToList() : [(JsonObject)c["flow"]!];
        var back = FlowYamlReader.Read((string)c["yaml"]!, YamlRegistry.Value, YamlContext());
        Assert.True(back.Errors.Count == 0, string.Join("; ", back.Errors.Select(e => $"{e.Line}:{e.Column} {e.Code} {e.Message}")));
        Assert.Equal(flows.Count, back.Flows.Count);
        for (var i = 0; i < flows.Count; i++)
        {
            var expected = (JsonObject)flows[i].DeepClone();
            if (expected["description"] is { } d && (string)d! == "") expected.Remove("description");
            var actual = FlowYamlVectors.Shape(back.Flows[i]);
            Assert.True(FlowExpression.DeepEqual(expected, actual), $"expected {expected.ToJsonString()} got {actual.ToJsonString()}");
        }
    }

    [Theory]
    [MemberData(nameof(YamlReadCases))]
    public void YamlReaderVector(FlowYaml2Case vector)
    {
        var c = vector.Case;
        var result = FlowYamlReader.Read(FlowYamlVectors.TextOf(c), YamlRegistry.Value, YamlContext());
        if (c["errors"] is JsonArray errors)
        {
            var expected = errors.Select(e => (JsonObject)e!).ToList();
            var actual = result.Errors.Select(e => (Line: (int?)e.Line, Column: (int?)e.Column, e.Code)).ToList();
            var describe = string.Join("; ", result.Errors.Select(e => $"{e.Line}:{e.Column} {e.Code} {e.Message}"));
            if (c["firstOnly"] is { } f && (bool)f)
            {
                Assert.True(actual.Count > 0, "no error");
                Assert.Equal(KeyOf((int?)expected[0]["line"], (int?)expected[0]["column"], (string)expected[0]["code"]!), KeyOf(actual[0].Line, actual[0].Column, actual[0].Code));
            }
            else
            {
                var expectedKeys = expected.Select(e => KeyOf((int?)e["line"], (int?)e["column"], (string)e["code"]!)).OrderBy(x => x, StringComparer.Ordinal).ToList();
                var actualKeys = actual.Select(a => expected.Any(x => x["line"] == null && (string)x["code"]! == a.Code) ? a.Code : KeyOf(a.Line, a.Column, a.Code)).OrderBy(x => x, StringComparer.Ordinal).ToList();
                Assert.True(expectedKeys.SequenceEqual(actualKeys), $"expected [{string.Join(", ", expectedKeys)}] got [{string.Join(", ", actualKeys)}]: {describe}");
            }
            Assert.Empty(result.Flows);
        }
        else
        {
            Assert.True(result.Errors.Count == 0, string.Join("; ", result.Errors.Select(e => $"{e.Line}:{e.Column} {e.Code} {e.Message}")));
            var expectedFlows = ((JsonArray)c["flows"]!).Select(x => (JsonObject)x!).ToList();
            Assert.Equal(expectedFlows.Count, result.Flows.Count);
            for (var i = 0; i < expectedFlows.Count; i++)
            {
                var actual = FlowYamlVectors.Shape(result.Flows[i]);
                Assert.True(FlowExpression.DeepEqual(expectedFlows[i], actual), $"expected {expectedFlows[i].ToJsonString()} got {actual.ToJsonString()}");
            }
        }
    }
}
