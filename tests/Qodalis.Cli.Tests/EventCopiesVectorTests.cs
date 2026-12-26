using System.Reflection;
using System.Text.Json.Nodes;
using Qodalis.Cli.Events;

namespace Qodalis.Cli.Tests;

/// <summary>The shared vectors of "every copy is visible" (contract 29.1): <c>2026-12-26-copies-vectors.json</c>, every case compared as a whole JSON value.</summary>
public sealed class EventCopiesVectorTests
{
    private static readonly Lazy<JsonObject> File = new(() =>
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("events-vectors.2026-12-26-copies-vectors.json")!;
        return JsonNode.Parse(stream)!.AsObject();
    });

    /// <summary>A heartbeat of a vector: the fields it names over the defaults of a copy with nothing to say.</summary>
    private static CliHeartbeat Heartbeat(JsonObject fields, string id)
    {
        var raw = new JsonObject
        {
            ["instanceId"] = id, ["role"] = "all", ["startedAt"] = "2026-12-26T10:00:00.000Z", ["host"] = "", ["plugins"] = new JsonArray(),
            ["runs"] = new JsonObject { ["jobs"] = null, ["flows"] = null, ["outbox"] = null, ["groups"] = new JsonArray() }, ["health"] = new JsonArray(),
            ["status"] = new JsonObject { ["cpu"] = null, ["memory"] = null }, ["events"] = new JsonObject { ["published"] = 0, ["delivered"] = 0, ["failed"] = 0, ["groups"] = new JsonArray(), ["types"] = new JsonArray() },
        };
        foreach (var (key, value) in fields) raw[key] = value?.DeepClone();
        var (hb, reason) = CliCopyHeartbeats.Validate(raw, CliCopyHeartbeats.SizeOf(raw));
        return hb ?? throw new InvalidOperationException($"vector heartbeat is {reason}");
    }

    [Fact]
    public void HeartbeatValidation_EveryCase()
    {
        foreach (var node in (JsonArray)File.Value["heartbeatValidation"]!)
        {
            var c = (JsonObject)node!;
            var (hb, reason) = CliCopyHeartbeats.Validate(c["input"]!.DeepClone(), (int)c["bytes"]!);
            var actual = hb != null ? new JsonObject { ["ok"] = true, ["heartbeat"] = hb.ToJson() } : new JsonObject { ["ok"] = false, ["reason"] = reason };
            Assert.True(FlowVectors.Same(c["expected"], actual), $"{c["name"]}: {actual.ToJsonString()}");
        }
    }

    [Fact]
    public void SumOverCopies_EveryCase()
    {
        foreach (var node in (JsonArray)File.Value["sumEvents"]!["cases"]!)
        {
            var c = (JsonObject)node!;
            var sum = CliCopyProblems.Sum(((JsonArray)c["heartbeats"]!).Select((h, i) => Heartbeat((JsonObject)h!, $"c{i}")));
            var actual = new JsonObject
            {
                ["published"] = sum.Published, ["delivered"] = sum.Delivered, ["failed"] = sum.Failed,
                ["groups"] = new JsonArray([.. sum.Groups.Values.OrderBy(g => g.Group, StringComparer.Ordinal).Select(g => (JsonNode?)new JsonObject
                    { ["group"] = g.Group, ["delivered"] = g.Delivered, ["failed"] = g.Failed, ["retried"] = g.Retried, ["dead"] = g.Dead })]),
                ["types"] = new JsonArray([.. sum.Types.OrderBy(t => t.Key, StringComparer.Ordinal).Select(t => (JsonNode?)new JsonObject { ["type"] = t.Key, ["published"] = t.Value })]),
            };
            Assert.True(FlowVectors.Same(c["expected"], actual), $"{c["name"]}: {actual.ToJsonString()}");
        }
    }

    [Fact]
    public void Consumers_EveryCase()
    {
        foreach (var node in (JsonArray)File.Value["sumEvents"]!["consumers"]!)
        {
            var c = (JsonObject)node!;
            var heartbeats = ((JsonArray)c["heartbeats"]!).Select((h, i) => Heartbeat((JsonObject)h!, $"c{i}")).ToList();
            Assert.Equal((int)c["expected"]!, CliCopyProblems.ConsumersOf(heartbeats, (string)c["group"]!));
        }
    }

    [Fact]
    public void Problems_EveryTimeline()
    {
        var section = (JsonObject)File.Value["problems"]!;
        foreach (var node in (JsonArray)section["cases"]!)
        {
            var c = (JsonObject)node!;
            var tracker = new CliProblemTracker((long)section["graceMs"]!);
            long startedAt = 0;
            foreach (var stepNode in (JsonArray)c["steps"]!)
            {
                var step = (JsonObject)stepNode!;
                if (step["startedAt"] != null) startedAt = (long)step["startedAt"]!;
                var copies = ((JsonArray)step["copies"]!).Select((x, i) => Heartbeat((JsonObject)x!, $"c{i}")).ToList();
                var got = tracker.Observe((long)step["at"]!, startedAt, step["suppressed"]?.GetValue<bool>() == true, copies, ((JsonArray)step["backlog"]!).Select(b => (string)b!));
                var actual = new JsonArray([.. got.Select(p => (JsonNode?)p.Key)]);
                Assert.True(FlowVectors.Same(step["expect"], actual), $"{c["name"]} at {step["at"]}: {actual.ToJsonString()}");
            }
        }
    }
}
