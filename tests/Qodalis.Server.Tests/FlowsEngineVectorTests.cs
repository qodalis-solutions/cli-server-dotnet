using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Tests.Helpers;
using static Qodalis.Server.Tests.Helpers.FlowsTestKit;

namespace Qodalis.Server.Tests;

/// <summary>The shared engine vectors of the contract (2026-12-24-flows-engine-vectors.json): every case runs on the memory store with a fake clock.</summary>
public class FlowsEngineVectorTests
{
    public const string EngineVectors = "2026-12-24-flows-engine-vectors.json";

    public static IEnumerable<object[]> Cases() => FlowVectors.Rows(EngineVectors);

    [Fact]
    public void HasThe34CasesOfTheContract() => Assert.Equal(34, ((JsonArray)FlowVectors.Load(EngineVectors)["cases"]!).Count);

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Vector(FlowVectorCase vector)
    {
        var c = vector.Case;
        var e = new FlowsEnv(new FlowsEnvOptions { Start = DateTimeOffset.Parse(((string)c["clock"]!), System.Globalization.CultureInfo.InvariantCulture) });
        var calls = new Dictionary<string, int>();
        var completedScripted = 0;
        var runId = "";
        var cancelAfter = c["cancelAfterSteps"] is JsonNode ca ? (int?)ca.GetValue<int>() : null;
        foreach (var (nodeId, scriptNode) in (JsonObject?)c["script"] ?? new JsonObject())
        {
            var script = (JsonArray)scriptNode!;
            e.Executors[nodeId] = async (ctx, ct) =>
            {
                int n;
                lock (calls)
                {
                    n = calls.GetValueOrDefault(nodeId);
                    calls[nodeId] = n + 1;
                }
                var entry = (JsonObject)script[Math.Min(n, script.Count - 1)]!;
                if (entry["hang"] != null) return await Hang()(ctx, ct);
                if (entry["error"] is JsonObject error) throw new FlowStepException((string)error["code"]!, (string)error["message"]!);
                var done = Interlocked.Increment(ref completedScripted);
                if (cancelAfter != null && done == cancelAfter) await e.Raw.RequestCancelAsync(runId, ct);
                return FlowStepResult.Next("out", entry["output"]?.DeepClone());
            };
        }
        var flow = await e.AddFlowAsync((JsonObject)c["definition"]!);
        var trigger = c["trigger"]!;
        var run = await e.AddRunAsync(flow, r => r with { Trigger = trigger.DeepClone(), Input = trigger["input"]?.DeepClone() ?? new JsonObject() });
        runId = run.Id;
        var done2 = await e.RunToEndAsync(run.Id);

        var want = (JsonObject)c["expect"]!;
        Assert.Equal((string)want["status"]!, done2.Status);
        if (want["error"] is JsonObject wantError)
        {
            Assert.NotNull(done2.Error);
            foreach (var (key, value) in wantError) Assert.True(Same(value, done2.Error![key]), $"error.{key}: expected {Text(value)} but got {Text(done2.Error[key])}");
        }
        if (want.ContainsKey("output")) Assert.True(Same(want["output"], done2.Output), $"output: expected {Text(want["output"])} but got {Text(done2.Output)}");
        if (want.ContainsKey("vars")) Assert.True(Same(want["vars"], done2.State["vars"]), $"vars: expected {Text(want["vars"])} but got {Text(done2.State["vars"])}");
        var rows = await e.StepsAsync(run.Id);
        var expectedRows = ((JsonArray)want["steps"]!).Select(s => (JsonObject)s!).ToList();
        Assert.Equal(
            expectedRows.Select(s => $"{s["nodeId"]}|{s["status"]}|{s["attempt"]}|{s["port"]?.GetValue<string>()}"),
            rows.Select(r => $"{r.NodeId}|{r.Status}|{r.Attempt}|{r.Port}"));
        Assert.Equal(Enumerable.Range(1, rows.Count), rows.Select(r => r.Seq));
    }
}
