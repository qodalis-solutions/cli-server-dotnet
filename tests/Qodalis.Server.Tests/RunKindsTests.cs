using System.Text.Json.Nodes;
using Qodalis.Server.Definitions;
using Qodalis.Server.Expressions;

namespace Qodalis.Server.Tests;

/// <summary>An action registry made of the step list of the jobs vector file (the flows plugin as the validator sees it).</summary>
internal sealed class VectorActionRegistry(JsonArray steps) : IRunActionRegistry
{
    public RunActionKind? Kind(string type)
    {
        var step = steps.OfType<JsonObject>().FirstOrDefault(s => (string)s["type"]! == type);
        if (step == null) return null;
        return new RunActionKind(
            type,
            (string)step["title"]!,
            (bool)step["available"]!,
            [.. ((JsonArray)step["ports"]!).Select(p => (string)p!)],
            [.. ((JsonArray)step["requiredPermissions"]!).Select(p => (string)p!)],
            step["configSchema"] as JsonObject);
    }

    // The flows plugin of the vectors answers no problems for a step's settings
    public IReadOnlyList<RunActionConfigIssue> CheckConfig(string type, JsonObject config) => [];

    public string? CheckExpression(string expression) => expression.Contains("((", StringComparison.Ordinal) ? "unexpected (" : null;
}

/// <summary>The shared validation of a run definition: the run-kind part of the jobs vectors, then the branches of the kinds.</summary>
public class RunKindsTests
{
    private const string File = "2026-12-24-jobs-definition-vectors.json";

    public static IEnumerable<object[]> Validate() => ListVectorCase.Rows(File, "validate");

    private static JsonObject CanonicalRun(JsonObject run)
    {
        var output = new JsonObject();
        foreach (var (key, value) in run)
        {
            if (value == null || (FlowExpression.IsString(value, out var s) && s.Length == 0)) continue;
            if (key == "expectStatus" && value is not JsonArray) output[key] = new JsonArray(value.DeepClone());
            else if (key is "with" or "headers" && value is JsonObject { Count: 0 }) continue;
            else output[key] = value.DeepClone();
        }
        return output;
    }

    private static List<string> Pairs(IEnumerable<(string Code, string Field)> issues) => [.. issues.Select(i => $"{i.Code} {i.Field}").Distinct().OrderBy(s => s, StringComparer.Ordinal)];

    // The cases where the whole expectation is about the run (and what it needs of the permissions): the rest is the jobs task's
    private static bool RunOnly(JsonObject c) =>
        ((JsonArray)c["issues"]!).All(i => ((string)i!["field"]!).StartsWith("run", StringComparison.Ordinal) || ((string)i["field"]! == "permissions" && (string)i["code"]! == "missing_field"))
        && !((string)c["name"]!).StartsWith("templates:", StringComparison.Ordinal);

    [Theory]
    [MemberData(nameof(Validate))]
    public void Vector_TheRunOfAJobDefinition(ListVectorCase row)
    {
        var c = row.Case;
        var definition = (JsonObject)c["definition"]!;
        // No run, or a run that is no object, is the job's own check
        if (definition["run"] is not JsonObject rawRun) return;
        var flows = FlowVectors.Load(File)["flows"]!;
        var context = (string?)c["context"] switch
        {
            "none" => new RunKindContext(),
            "deferred" => new RunKindContext(null, true),
            _ => new RunKindContext(new VectorActionRegistry((JsonArray)flows["steps"]!)),
        };
        var permissions = definition["permissions"] is JsonArray list ? list.Select(p => (string)p!).ToList() : [];
        var actual = RunKinds.ValidateRun(CanonicalRun(rawRun), context, permissions);
        var expected = ((JsonArray)c["issues"]!).Select(i => ((string)i!["code"]!, (string)i["field"]!)).ToList();
        var actualPairs = Pairs(actual.Select(i => (i.Code, i.Field)));
        var expectedPairs = Pairs(expected);
        Assert.All(actual, i => Assert.Equal("error", i.Severity));
        if (RunOnly(c)) Assert.Equal(expectedPairs, actualPairs);
        else Assert.All(actualPairs, p => Assert.Contains(p, expectedPairs));
    }

    private static List<string> V(string json, string field = "run") => [.. RunKinds.Validate((JsonObject)JsonNode.Parse(json)!, field).Select(i => $"{i.Code} {i.Field}")];

    [Fact]
    public void Command_NeedsAtLeastOneCommandLine()
    {
        Assert.Equal(["missing_field run.commands"], V("""{"type":"command"}"""));
        Assert.Equal(["missing_field run.commands"], V("""{"type":"command","commands":[]}"""));
        Assert.Equal(["invalid_field run.commands"], V("""{"type":"command","commands":["echo", " "]}"""));
        Assert.Equal(["invalid_field run.commands"], V("""{"type":"command","commands":[1]}"""));
        Assert.Empty(V("""{"type":"command","commands":["echo hi"]}"""));
    }

    [Fact]
    public void Command_AtMostFiftyLinesOfAtMost4000Characters()
    {
        var lines = (int n) => string.Join(",", Enumerable.Repeat("\"x\"", n));
        Assert.Empty(V($$"""{"type":"command","commands":[{{lines(50)}}]}"""));
        Assert.Equal(["invalid_field run.commands"], V($$"""{"type":"command","commands":[{{lines(51)}}]}"""));
        Assert.Equal(["invalid_field run.commands"], V($$"""{"type":"command","commands":["{{new string('x', 4001)}}"]}"""));
        Assert.Equal(["invalid_field run.continueOnError"], V("""{"type":"command","commands":["a"],"continueOnError":"yes"}"""));
    }

    [Fact]
    public void Http_UrlMethodHeadersAndExpectedStatuses()
    {
        Assert.Equal(["missing_field run.url"], V("""{"type":"http"}"""));
        Assert.Equal(["invalid_field run.url"], V("""{"type":"http","url":"ftp://x"}"""));
        Assert.Equal(["invalid_field run.url"], V("""{"type":"http","url":"nope"}"""));
        Assert.Empty(V("""{"type":"http","url":"https://{{ params.host }}/x"}"""));
        Assert.Equal(["invalid_field run.method"], V("""{"type":"http","url":"http://a","method":"FETCH"}"""));
        Assert.Empty(V("""{"type":"http","url":"http://a","method":"post"}"""));
        Assert.Empty(V("""{"type":"http","url":"http://a","method":"{{ params.m }}"}"""));
        Assert.Equal(["invalid_field run.headers"], V("""{"type":"http","url":"http://a","headers":{"a":1}}"""));
        Assert.Empty(V("""{"type":"http","url":"http://a","expectStatus":[200,"2xx","404"]}"""));
        Assert.Equal(["invalid_field run.expectStatus"], V("""{"type":"http","url":"http://a","expectStatus":[99]}"""));
        Assert.Equal(["invalid_field run.expectStatus"], V("""{"type":"http","url":"http://a","expectStatus":[200.5]}"""));
        Assert.Equal(["invalid_field run.expectStatus"], V("""{"type":"http","url":"http://a","expectStatus":"200"}"""));
        Assert.Equal(["invalid_field run.expectStatus"], V("""{"type":"http","url":"http://a","expectStatus":["6xx"]}"""));
    }

    [Fact]
    public void Flow_NeedsAFlowNameAnObjectInputAndABooleanWait()
    {
        Assert.Equal(["missing_field run.flow"], V("""{"type":"flow"}"""));
        Assert.Equal(["invalid_field run.input"], V("""{"type":"flow","flow":"a","input":[1]}"""));
        Assert.Equal(["invalid_field run.wait"], V("""{"type":"flow","flow":"a","wait":1}"""));
        Assert.Empty(V("""{"type":"flow","flow":"a","input":{"x":1},"wait":true}"""));
    }

    [Fact]
    public void TheFieldPrefixIsTheCallers_AndAnUnknownTypeHasNothingToCheckHere()
    {
        Assert.Equal(["missing_field action.commands"], V("""{"type":"command"}""", "action"));
        Assert.Empty(V("""{"type":"messaging.send"}"""));
    }

    [Theory]
    [InlineData("command", "type,commands,continueOnError")]
    [InlineData("http", "type,method,url,headers,body,expectStatus")]
    [InlineData("flow", "type,flow,input,wait")]
    [InlineData("messaging.send", "type,with")]
    public void KeysOf_TheKeysAKindReads(string type, string keys) => Assert.Equal(keys.Split(','), RunKinds.KeysOf(type));

    [Theory]
    [InlineData("action.notify", "out", true)]
    [InlineData("acme.both", "out,error", true)]
    [InlineData("acme.branchy", "yes,no", false)]
    [InlineData("acme.branchy", "out,other", false)]
    [InlineData("control.set", "out", false)]
    [InlineData("trigger.manual", "out", false)]
    [InlineData("action.command", "out,error", false)]
    [InlineData("action.http", "out,error", false)]
    [InlineData("acme.none", "error", false)]
    public void IsActionKind_AnActionWithOutAndAtMostError(string type, string ports, bool expected) => Assert.Equal(expected, RunKinds.IsActionKind(type, ports.Split(',')));

    [Fact]
    public void ValidateRun_AnActionNeedsThePermissionsOfItsStepAndChecksItsSettings()
    {
        var registry = new VectorActionRegistry((JsonArray)FlowVectors.Load(File)["flows"]!["steps"]!);
        var context = new RunKindContext(registry);
        var run = (JsonObject)JsonNode.Parse("""{"type":"messaging.send","with":{"to":"a"}}""")!;
        Assert.Equal(["missing_field permissions"], RunKinds.ValidateRun(run, context, []).Select(i => $"{i.Code} {i.Field}"));
        Assert.Empty(RunKinds.ValidateRun(run, context, ["messaging:send"]));
        Assert.Equal(["missing_field acl"], RunKinds.ValidateRun(run, context, [], permissionsField: "acl").Select(i => $"{i.Code} {i.Field}"));
    }

    [Fact]
    public void ValidateRun_TypeKeysAndTheUnknownKind()
    {
        var context = new RunKindContext();
        Assert.Equal(["missing_field run.type"], RunKinds.ValidateRun([], context, []).Select(i => $"{i.Code} {i.Field}"));
        Assert.Equal(["invalid_field run.type"], RunKinds.ValidateRun((JsonObject)JsonNode.Parse("""{"type":"sql"}""")!, context, []).Select(i => $"{i.Code} {i.Field}"));
        Assert.Equal(["invalid_field run.url"], RunKinds.ValidateRun((JsonObject)JsonNode.Parse("""{"type":"command","commands":["a"],"url":"x"}""")!, context, []).Select(i => $"{i.Code} {i.Field}"));
    }
}
