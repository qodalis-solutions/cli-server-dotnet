using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Plugin.Flows;

namespace Qodalis.Server.Tests;

/// <summary>The definition model: canonical form (contract section 4) and durations.</summary>
public sealed class FlowModelTests
{
    private static readonly FlowStepRegistry Registry = Build();

    private static FlowStepRegistry Build()
    {
        var r = new FlowStepRegistry();
        FlowBuiltInSteps.Register(r);
        return r;
    }

    private static JsonObject Obj(string json) => (JsonObject)JsonNode.Parse(json)!;

    [Fact]
    public void ParseDuration_ReadsANumberAndAUnit()
    {
        Assert.Equal(250d, FlowModel.ParseDuration("250ms"));
        Assert.Equal(90_000d, FlowModel.ParseDuration("90s"));
        Assert.Equal(300_000d, FlowModel.ParseDuration("5m"));
        Assert.Equal(5_400_000d, FlowModel.ParseDuration("1.5h"));
        Assert.Equal(172_800_000d, FlowModel.ParseDuration("2d"));
        Assert.Equal(500d, FlowModel.ParseDuration("0.5s"));
    }

    [Fact]
    public void ParseDuration_RefusesAnythingElse()
    {
        foreach (var text in new[] { "90", "5 m", "s", "-5s", "1e3s", ".5s", "5x", "", "1h30m", " 5m", "5m\n", "٥m" })
            Assert.Null(FlowModel.ParseDuration(text));
        Assert.Null(FlowModel.ParseDuration(JsonValue.Create(90)));
        Assert.Null(FlowModel.ParseDuration((JsonNode?)null));
    }

    private static JsonObject Messy() => Obj("""
    {
      "schema": 1,
      "nodes": [
        { "id": "a", "type": "control.set", "config": { "values": { "n": 1 } }, "policy": { "retries": 0, "retryDelay": "30s", "retryStrategy": "fixed", "timeout": "5m", "onError": "fail" } },
        { "id": "sw", "type": "control.switch", "config": { "value": "vars.n", "cases": ["x", "y"] }, "name": "Pick", "position": { "x": 1, "y": 2 } },
        { "id": "trigger", "type": "trigger.manual", "config": {} },
        { "id": "h", "type": "action.http", "config": { "url": "https://example.com" }, "policy": { "timeout": "30s", "retries": 2 } },
        { "id": "end", "type": "control.end", "config": {} }
      ],
      "edges": [
        { "id": "z9", "from": "sw", "port": "default", "to": "end" },
        { "id": "z8", "from": "sw", "port": "case:y", "to": "h" },
        { "id": "q", "from": "trigger", "port": "out", "to": "a" },
        { "id": "z7", "from": "h", "port": "error", "to": "end" },
        { "id": "r", "from": "a", "port": "out", "to": "sw" },
        { "id": "z6", "from": "sw", "port": "case:x", "to": "end" },
        { "id": "s", "from": "h", "port": "out", "to": "end" }
      ],
      "variables": {},
      "permissions": [],
      "limits": { "maxConcurrentRuns": 10, "overlap": "queue", "maxQueued": 1000 }
    }
    """);

    private static JsonArray Nodes(JsonObject d) => (JsonArray)d["nodes"]!;

    [Fact]
    public void Canonicalize_PutsTheTriggerNodeFirst_AndKeepsTheOthersInTheOrderGiven() =>
        Assert.Equal(["trigger", "a", "sw", "h", "end"], Nodes(FlowModel.Canonicalize(Messy(), Registry)).Select(n => (string)n!["id"]!));

    [Fact]
    public void Canonicalize_OrdersEdgesByFromNodeThenPortOrder_AndNumbersThem()
    {
        var edges = (JsonArray)FlowModel.Canonicalize(Messy(), Registry)["edges"]!;
        Assert.Equal(["e1 trigger.out", "e2 a.out", "e3 sw.case:x", "e4 sw.case:y", "e5 sw.default", "e6 h.out", "e7 h.error"], edges.Select(e => $"{(string)e!["id"]!} {(string)e["from"]!}.{(string)e["port"]!}"));
    }

    [Fact]
    public void Canonicalize_DoesNotWriteDefaults()
    {
        var o = FlowModel.Canonicalize(Messy(), Registry);
        Assert.False(o.ContainsKey("variables"));
        Assert.False(o.ContainsKey("permissions"));
        Assert.False(o.ContainsKey("limits"));
        Assert.Equal(Obj("""{"id":"a","type":"control.set","config":{"values":{"n":1}}}""").ToJsonString(), Nodes(o)[1]!.ToJsonString());
        // action.http: 30s is its default timeout, retries 2 is not
        Assert.Equal(Obj("""{"id":"h","type":"action.http","config":{"url":"https://example.com"},"policy":{"retries":2}}""").ToJsonString(), Nodes(o)[3]!.ToJsonString());
    }

    [Fact]
    public void Canonicalize_WritesOnlyWhatDiffersFromTheDefaults_AndKeepsANameAndAPosition()
    {
        var input = Messy();
        input["variables"] = Obj("""{"region":"eu"}""");
        input["permissions"] = JsonNode.Parse("""["http:request"]""");
        input["limits"] = Obj("""{"maxConcurrentRuns":3,"overlap":"queue","maxQueued":1000}""");
        Nodes(input)[3]!["policy"] = Obj("""{"timeout":"5m","onError":"branch"}""");
        var o = FlowModel.Canonicalize(input, Registry);
        Assert.Equal("""{"region":"eu"}""", o["variables"]!.ToJsonString());
        Assert.Equal("""["http:request"]""", o["permissions"]!.ToJsonString());
        Assert.Equal("""{"maxConcurrentRuns":3}""", o["limits"]!.ToJsonString());
        // 5m is not the http default (30s); onError branch is the default when an error edge exists
        Assert.Equal("""{"timeout":"5m"}""", Nodes(o)[3]!["policy"]!.ToJsonString());
        Assert.Equal("Pick", (string)Nodes(o)[2]!["name"]!);
        Assert.Equal("""{"x":1,"y":2}""", Nodes(o)[2]!["position"]!.ToJsonString());
    }

    [Fact]
    public void OnErrorFail_IsTheDefaultWithoutAnErrorEdge_AndIsWrittenWithOne()
    {
        var input = Messy();
        Nodes(input)[0]!["policy"] = Obj("""{"onError":"branch"}""");
        Assert.Equal("""{"onError":"branch"}""", Nodes(FlowModel.Canonicalize(input, Registry))[1]!["policy"]!.ToJsonString());
        Nodes(input)[3]!["policy"] = Obj("""{"onError":"fail"}""");
        Assert.Equal("""{"onError":"fail"}""", Nodes(FlowModel.Canonicalize(input, Registry))[3]!["policy"]!.ToJsonString());
    }

    [Fact]
    public void ConfigAndEdgesAreAlwaysThere_EmptyWhenEmpty() =>
        Assert.Equal("""{"schema":1,"nodes":[{"id":"trigger","type":"trigger.manual","config":{}}],"edges":[]}""",
            FlowModel.Canonicalize(Obj("""{"schema":1,"nodes":[{"id":"trigger","type":"trigger.manual"}]}"""), Registry).ToJsonString());

    [Fact]
    public void KeepsAConfigsOwnValuesAsWritten_DefaultsIncluded()
    {
        var d = Obj("""{"schema":1,"nodes":[{"id":"trigger","type":"trigger.manual","config":{}},{"id":"n","type":"action.notify","config":{"severity":"info","title":"T","message":"M"}}],"edges":[]}""");
        Assert.Equal("""{"severity":"info","title":"T","message":"M"}""", Nodes(FlowModel.Canonicalize(d, Registry))[1]!["config"]!.ToJsonString());
    }

    [Fact]
    public void IsIdempotent_AndDoesNotChangeItsInput()
    {
        var input = Messy();
        var copy = input.ToJsonString();
        var once = FlowModel.Canonicalize(input, Registry);
        Assert.Equal(copy, input.ToJsonString());
        Assert.Equal(once.ToJsonString(), FlowModel.Canonicalize(once, Registry).ToJsonString());
    }
}
