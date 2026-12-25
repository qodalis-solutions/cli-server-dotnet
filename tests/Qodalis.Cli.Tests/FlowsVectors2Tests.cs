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
/// <c>vectors-2-validation</c> and <c>vectors-2-yaml</c>. Cases of the blocks of the later parts of the port (tasks, loops, event waits, webhooks, runners, lanes, subflows,
/// log and check) are listed by name in the <c>Pending*</c> tables, with the part that unlocks them; the theories skip exactly those.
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

    /// <summary>Validation cases that wait for a later part, by name: they fail today for want of the block they test.</summary>
    public static readonly IReadOnlyDictionary<string, string> PendingValidation = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["a cycle through wait_for_event is allowed"] = "3d: the blocks loop, event wait, run_flow, log, check and the webhook trigger",
        ["log: a level that does not exist"] = "3d: the blocks loop, event wait, run_flow, log, check and the webhook trigger",
        ["log: a message at a level"] = "3d: the blocks loop, event wait, run_flow, log, check and the webhook trigger",
        ["log: the message is required"] = "3d: the blocks loop, event wait, run_flow, log, check and the webhook trigger",
        ["loop: a back edge from the body to the loop is the one allowed cycle"] = "3d: the blocks loop, event wait, run_flow, log, check and the webhook trigger",
        ["loop: a cycle that does not go through the loop is still cycle_without_wait"] = "3d: the blocks loop, event wait, run_flow, log, check and the webhook trigger",
        ["loop: an unreachable body"] = "3d: the blocks loop, event wait, run_flow, log, check and the webhook trigger",
        ["loop: as is a valid variable name"] = "3d: the blocks loop, event wait, run_flow, log, check and the webhook trigger",
        ["loop: as must be a variable name"] = "3d: the blocks loop, event wait, run_flow, log, check and the webhook trigger",
        ["loop: both ports wired to different steps, no cycle"] = "3d: the blocks loop, event wait, run_flow, log, check and the webhook trigger",
        ["loop: items missing"] = "3d: the blocks loop, event wait, run_flow, log, check and the webhook trigger",
        ["loop: items that is not an expression text"] = "3d: the blocks loop, event wait, run_flow, log, check and the webhook trigger",
        ["loop: the port out does not exist"] = "3d: the blocks loop, event wait, run_flow, log, check and the webhook trigger",
        ["run_flow: a flow name and input"] = "3d: the blocks loop, event wait, run_flow, log, check and the webhook trigger",
        ["run_flow: the flow is required"] = "3d: the blocks loop, event wait, run_flow, log, check and the webhook trigger",
        ["run_flow: wait that is not a boolean"] = "3d: the blocks loop, event wait, run_flow, log, check and the webhook trigger",
        ["run_flow: without flows:run granted the flow is refused (missing_permission)"] = "3d: the blocks loop, event wait, run_flow, log, check and the webhook trigger",
        ["wait_for_event: a filter that does not parse"] = "3d: the blocks loop, event wait, run_flow, log, check and the webhook trigger",
        ["wait_for_event: a timeout longer than maxRunDays"] = "3d: the blocks loop, event wait, run_flow, log, check and the webhook trigger",
        ["wait_for_event: match is a map"] = "3d: the blocks loop, event wait, run_flow, log, check and the webhook trigger",
        ["wait_for_event: match that is a list"] = "3d: the blocks loop, event wait, run_flow, log, check and the webhook trigger",
        ["wait_for_event: match that is text"] = "3d: the blocks loop, event wait, run_flow, log, check and the webhook trigger",
        ["wait_for_event: the event is required"] = "3d: the blocks loop, event wait, run_flow, log, check and the webhook trigger",
        ["wait_for_event: the timeout is required"] = "3d: the blocks loop, event wait, run_flow, log, check and the webhook trigger",
        ["webhook trigger: a secret and a note"] = "3d: the blocks loop, event wait, run_flow, log, check and the webhook trigger",
        ["webhook trigger: a secret that is not text"] = "3d: the blocks loop, event wait, run_flow, log, check and the webhook trigger",
        ["webhook trigger: an unknown setting"] = "3d: the blocks loop, event wait, run_flow, log, check and the webhook trigger",
        ["webhook trigger: no settings is valid"] = "3d: the blocks loop, event wait, run_flow, log, check and the webhook trigger",
    };

    /// <summary>YAML read cases that wait for a later part, by name.</summary>
    public static readonly IReadOnlyDictionary<string, string> PendingYamlRead = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["err-loop-each-unknown-step"] = "3d: the blocks loop, event wait, run_flow, log, check and the webhook trigger",
        ["err-unknown-key-on-run_flow"] = "3d: the blocks loop, event wait, run_flow, log, check and the webhook trigger",
        ["err-wait-for-event-on-timeout-unknown-step"] = "3d: the blocks loop, event wait, run_flow, log, check and the webhook trigger",
        ["r-loop with each and done, a body that leads back"] = "3d: the blocks loop, event wait, run_flow, log, check and the webhook trigger",
        ["r-run_flow, log and check"] = "3d: the blocks loop, event wait, run_flow, log, check and the webhook trigger",
        ["r-wait_for_event with match, filter, timeout as a setting and on_timeout as the port"] = "3d: the blocks loop, event wait, run_flow, log, check and the webhook trigger",
        ["r-webhook trigger"] = "3d: the blocks loop, event wait, run_flow, log, check and the webhook trigger",
    };

    /// <summary>YAML write cases that wait for a later part, by name.</summary>
    public static readonly IReadOnlyDictionary<string, string> PendingYamlWrite = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["w-loop with each and done, a body that leads back"] = "3d: the blocks loop, event wait, run_flow, log, check and the webhook trigger",
        ["w-run_flow, log and check"] = "3d: the blocks loop, event wait, run_flow, log, check and the webhook trigger",
        ["w-wait_for_event with match, filter, timeout as a setting and on_timeout as the port"] = "3d: the blocks loop, event wait, run_flow, log, check and the webhook trigger",
        ["w-webhook trigger"] = "3d: the blocks loop, event wait, run_flow, log, check and the webhook trigger",
    };

    private static string? PartOf(IReadOnlyDictionary<string, string> table, string name) => table.GetValueOrDefault(name);

    /// <summary>The rows of the cases that run (<paramref name="part"/> null) or of those that wait for a part ("3b", "3c", "3d").</summary>
    private static IEnumerable<object[]> ValidationRows(string? part) =>
        FlowVectors.Rows(FlowsVectorSteps.Validation2).Where(r => Matches(PartOf(PendingValidation, ((FlowVectorCase)r[0]).Name), part));

    private static bool Matches(string? pending, string? part) => part == null ? pending == null : pending?.StartsWith(part, StringComparison.Ordinal) == true;

    private static IEnumerable<object[]> Yaml(string list, IReadOnlyDictionary<string, string> pending, string? part)
    {
        var cases = (JsonArray)FlowVectors.Load(FlowsVectorSteps.Yaml2)[list]!;
        for (var i = 0; i < cases.Count; i++)
            if (Matches(PartOf(pending, (string)cases[i]!["name"]!), part)) yield return [new FlowYaml2Case(list, i)];
    }

    public static IEnumerable<object[]> ValidationCases() => ValidationRows(null);
    public static IEnumerable<object[]> ValidationPending3d() => ValidationRows("3d");

    public static IEnumerable<object[]> YamlReadCases() => Yaml("read", PendingYamlRead, null);
    public static IEnumerable<object[]> YamlReadPending3d() => Yaml("read", PendingYamlRead, "3d");

    public static IEnumerable<object[]> YamlWriteCases() => Yaml("write", PendingYamlWrite, null);
    public static IEnumerable<object[]> YamlWritePending3d() => Yaml("write", PendingYamlWrite, "3d");

    [Fact]
    public void ThePendingTablesNameCasesOfTheFiles()
    {
        void Check(IReadOnlyDictionary<string, string> table, IEnumerable<string> names)
        {
            var all = names.ToList();
            foreach (var (prefix, reason) in table)
            {
                Assert.Contains(prefix, all);
                Assert.False(string.IsNullOrWhiteSpace(reason));
            }
        }
        Check(PendingValidation, ((JsonArray)FlowVectors.Load(FlowsVectorSteps.Validation2)["cases"]!).Select(c => (string)c!["name"]!));
        Check(PendingYamlRead, ((JsonArray)FlowVectors.Load(FlowsVectorSteps.Yaml2)["read"]!).Select(c => (string)c!["name"]!));
        Check(PendingYamlWrite, ((JsonArray)FlowVectors.Load(FlowsVectorSteps.Yaml2)["write"]!).Select(c => (string)c!["name"]!));
    }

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
    [MemberData(nameof(ValidationPending3d), Skip = "pending 3d: the blocks loop, event wait, run_flow, log, check, webhook")]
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
    [MemberData(nameof(YamlWritePending3d), Skip = "pending 3d: the blocks loop, event wait, run_flow, log, check, webhook")]
    public void YamlWriterVector(FlowYaml2Case vector)
    {
        var c = vector.Case;
        var flows = c["flows"] is JsonArray list ? list.Select(f => FlowYamlVectors.Input(f!)).ToList() : [FlowYamlVectors.Input(c["flow"]!)];
        Assert.Equal((string)c["yaml"]!, FlowYamlWriter.Write(flows, YamlRegistry.Value));
    }

    [Theory]
    [MemberData(nameof(YamlWriteCases))]
    [MemberData(nameof(YamlWritePending3d), Skip = "pending 3d: the blocks loop, event wait, run_flow, log, check, webhook")]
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
    [MemberData(nameof(YamlReadPending3d), Skip = "pending 3d: the blocks loop, event wait, run_flow, log, check, webhook")]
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
