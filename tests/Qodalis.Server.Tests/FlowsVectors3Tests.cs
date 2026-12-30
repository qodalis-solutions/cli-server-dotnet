using System.Text.Json.Nodes;
using Qodalis.Server.Expressions;
using Qodalis.Server.Plugin.Databases;
using Qodalis.Server.Plugin.Flows;

namespace Qodalis.Server.Tests;

/// <summary>
/// The third set of shared vectors (code review of 2026-12-25, contract section 22): engine, validation, expression, custom actions and the read-only SQL guard, ports of
/// Node's <c>vectors-3-*</c> tests. Every case runs.
/// </summary>
public sealed class FlowsVectors3Tests
{
    public const string Engine = "flows-engine-vectors-3.json";
    public const string Validation = "flows-validation-vectors-3.json";
    public const string Expression = "flows-expression-vectors-3.json";
    public const string Actions = "flows-actions-vectors-3.json";
    public const string SqlGuard = "flows-sql-guard-vectors-3.json";

    public static IEnumerable<object[]> EngineCases() => FlowVectors.Rows(Engine);
    public static IEnumerable<object[]> ValidationCases() => FlowVectors.Rows(Validation);
    public static IEnumerable<object[]> ExpressionCases() => FlowVectors.Rows(Expression);
    public static IEnumerable<object[]> ActionCases() => FlowVectors.Rows(Actions);
    public static IEnumerable<object[]> SqlCases() => FlowVectors.Rows(SqlGuard);

    [Fact]
    public void TheFilesHaveTheirCases()
    {
        Assert.Equal(22, ((JsonArray)FlowVectors.Load(Engine)["cases"]!).Count);
        Assert.Equal(30, ((JsonArray)FlowVectors.Load(Validation)["cases"]!).Count);
        Assert.Equal(24, ((JsonArray)FlowVectors.Load(Expression)["cases"]!).Count);
        Assert.Equal(9, ((JsonArray)FlowVectors.Load(Actions)["cases"]!).Count);
        Assert.Equal(56, ((JsonArray)FlowVectors.Load(SqlGuard)["cases"]!).Count);
    }

    // ------------------------------------------------------------------ engine

    [Theory]
    [MemberData(nameof(EngineCases))]
    public async Task EngineVector(FlowVectorCase vector) => await FlowsEngineVectors2Tests.RunAndCompareAsync(vector.Case);

    // ------------------------------------------------------------------ validation

    private static readonly Lazy<(FlowStepRegistry Registry, FlowValidationContext Context)> ValidationSetup = new(() =>
    {
        var first = FlowVectors.Validation;
        var registry = FlowsVectorSteps.Registry(first, Validation);
        var permissions = FlowsVectorSteps.Permissions(first, Validation);
        var commandPermissions = (JsonObject)FlowVectors.Load(first)["commandPermissions"]!;
        var file = FlowVectors.Load(Validation);
        var reserved = ((JsonArray)file["reservedEvents"]!).Select(e => (string)e!).ToHashSet();
        var context = new FlowValidationContext(permissions.Contains,
            command => commandPermissions[command.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? ""] is JsonArray list ? list.Select(p => (string)p!).ToList() : [],
            (int?)file["maxRunDays"], reserved.Contains);
        return (registry, context);
    });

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

    // ------------------------------------------------------------------ expression

    [Theory]
    [MemberData(nameof(ExpressionCases))]
    public void ExpressionVector(FlowVectorCase vector)
    {
        var c = vector.Case;
        var context = c["context"]!.DeepClone();
        Func<JsonNode?> run = c["command"] != null ? () => JsonValue.Create(FlowExpression.RenderCommandTemplate((string)c["command"]!, context))
            : c["template"] != null ? () => FlowExpression.RenderTemplate((string)c["template"]!, context)
            : () => FlowExpression.Evaluate((string)c["expression"]!, context);
        if (c["refused"] is { } refused && (bool)refused)
        {
            var error = Assert.ThrowsAny<Exception>(run);
            Assert.Contains((string?)c["message"] ?? "secrets can only be read", error.Message);
        }
        else Assert.True(FlowVectors.Same(c["result"], run()), $"expected {FlowExpression.CompactJson(c["result"])} but got {FlowExpression.CompactJson(run())}");
    }

    // ------------------------------------------------------------------ custom actions

    [Theory]
    [MemberData(nameof(ActionCases))]
    public void ActionVector(FlowVectorCase vector)
    {
        var c = vector.Case;
        var parsed = FlowActionText.Parse((string)c["text"]!);
        var issues = FlowActionModel.Validate(parsed).Select(i => (i.Code, i.Field)).OrderBy(i => i.Field, StringComparer.Ordinal).ToList();
        var expected = ((JsonArray)c["issues"]!).Select(i => ((string)i!["code"]!, (string)i["field"]!)).OrderBy(i => i.Item2, StringComparer.Ordinal).ToList();
        Assert.Equal(expected, issues);
        if (expected.Count == 0) Assert.True(FlowVectors.Same(c["canonical"], FlowActionModel.Canonicalize(parsed)), $"expected {FlowExpression.CompactJson(c["canonical"])} but got {FlowExpression.CompactJson(FlowActionModel.Canonicalize(parsed))}");
    }

    // ------------------------------------------------------------------ the read-only SQL guard

    [Theory]
    [MemberData(nameof(SqlCases))]
    public void SqlGuardVector(FlowVectorCase vector)
    {
        var c = vector.Case;
        var problem = DatabasesFlowSteps.NotReadOnly((string)c["sql"]!, (string)c["dialect"]!);
        Assert.Equal((bool)c["refused"]!, problem != null);
        if (c["why"] is { } why) Assert.Contains((string)why!, problem!, StringComparison.OrdinalIgnoreCase);
    }
}
