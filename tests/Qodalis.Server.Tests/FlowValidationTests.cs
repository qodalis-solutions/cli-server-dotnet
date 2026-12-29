using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Plugin.Flows;

namespace Qodalis.Server.Tests;

/// <summary>The shared validation vectors (contract section 4): every case, compared as a set of the members the file gives.</summary>
public sealed class FlowValidationVectorTests
{
    private static readonly Lazy<(FlowStepRegistry Registry, FlowValidationContext Context)> Setup = new(() =>
    {
        var file = FlowVectors.Load(FlowVectors.Validation);
        var registry = new FlowStepRegistry();
        FlowBuiltInSteps.Register(registry);
        // The vector file is JSON: its `available: false` is the contract's `available: () => false`
        foreach (var step in (JsonArray)file["steps"]!)
        {
            var s = (JsonObject)step!;
            var available = s["available"] is { } a ? (bool)a : (bool?)null;
            registry.Register(new FlowStepType
            {
                Type = (string)s["type"]!,
                Title = (string)s["title"]!,
                Group = (string)s["group"]!,
                Ports = ((JsonArray)s["ports"]!).Select(p => (string)p!).ToList(),
                ConfigSchema = (JsonObject)s["configSchema"]!.DeepClone(),
                RequiredPermissions = (s["requiredPermissions"] as JsonArray)?.Select(p => (string)p!).ToList() ?? [],
                Available = available == null ? null : () => available.Value,
            }, "demo");
        }
        var permissions = ((JsonArray)file["permissions"]!).Select(p => (string)p!).ToHashSet();
        var commandPermissions = (JsonObject)file["commandPermissions"]!;
        var context = new FlowValidationContext(
            permissions.Contains,
            command => commandPermissions[command.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? ""] is JsonArray list ? list.Select(p => (string)p!).ToList() : []);
        return (registry, context);
    });

    public static IEnumerable<object[]> Cases() => FlowVectors.Rows(FlowVectors.Validation);

    private static bool Matches(FlowIssue actual, JsonObject expected) =>
        (expected["code"] is not { } code || (string)code! == actual.Code)
        && (expected["nodeId"] is not { } n || (string)n! == actual.NodeId)
        && (expected["edgeId"] is not { } e || (string)e! == actual.EdgeId)
        && (expected["field"] is not { } f || (string)f! == actual.Field)
        && (expected["severity"] is not { } s || (string)s! == actual.Severity);

    [Theory]
    [MemberData(nameof(Cases))]
    public void Vector(FlowVectorCase vector)
    {
        var c = vector.Case;
        var (registry, context) = Setup.Value;
        var actual = FlowValidator.Validate((JsonObject)c["definition"]!.DeepClone(), registry, context);
        // A set: each expected issue matches one distinct actual issue and nothing else is reported
        var rest = actual.ToList();
        var unmatched = new List<string>();
        var expectedIssues = ((JsonArray)c["issues"]!).Select(i => (JsonObject)i!).ToList();
        foreach (var expected in expectedIssues)
        {
            var at = rest.FindIndex(a => Matches(a, expected));
            if (at >= 0) rest.RemoveAt(at);
            else unmatched.Add(expected.ToJsonString());
        }
        Assert.True(unmatched.Count == 0 && rest.Count == 0, $"unmatched: [{string.Join("; ", unmatched)}] extra: [{string.Join("; ", rest.Select(r => r.ToJson().ToJsonString()))}]");
        Assert.Equal(!expectedIssues.Any(i => ((string?)i["severity"] ?? "error") == "error"), FlowValidator.IsValid(actual));
    }
}
