using System.Diagnostics;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Plugin.Flows;
using Xunit.Abstractions;

namespace Qodalis.Server.Tests;

/// <summary>A fact that runs only when <c>QD_FLOWS_SMOKE=1</c> is set (a measurement of a minute or more, not part of the default run).</summary>
public sealed class FlowsSmokeFactAttribute : FactAttribute
{
    public const string Variable = "QD_FLOWS_SMOKE";

    public FlowsSmokeFactAttribute()
    {
        if (Environment.GetEnvironmentVariable(Variable) != "1") Skip = $"a measurement: set {Variable}=1 to run it";
    }
}

/// <summary>
/// The two measurements of the spec (9a, last paragraph; Node's <c>npm run smoke:flows</c>) on a SQLite file, with the real worker, the real triggers and the real clock.
/// Outside the default run: it is skipped unless <c>QD_FLOWS_SMOKE=1</c>. Run it with
/// <c>QD_FLOWS_SMOKE=1 dotnet test tests/Qodalis.Server.Tests --filter "Category=Smoke" --logger "console;verbosity=detailed"</c>.
/// <c>QD_FLOWS_SMOKE_FLOWS</c>, <c>_EVENTS</c>, <c>_UNMATCHED</c>, <c>_STEPS</c> and <c>_RUNS</c> change the sizes (200, 100, 10000, 50 and 500 by default).
/// </summary>
[Trait("Category", "Smoke")]
public class FlowsSmokeTests(ITestOutputHelper output)
{
    private static int Setting(string name, int fallback) => int.TryParse(Environment.GetEnvironmentVariable($"{FlowsSmokeFactAttribute.Variable}_{name}"), out var value) ? value : fallback;

    private static double Mb(long bytes) => bytes / 1048576.0;

    private static long Heap()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        return GC.GetTotalMemory(true);
    }

    private void Say(string line)
    {
        output.WriteLine(line);
        Console.WriteLine(line);
    }

    private static string Verbs(PerfRig rig) => string.Join(", ", rig.Recorder.Verbs.OrderByDescending(v => v.Value).Select(v => $"{v.Key} {v.Value}"));

    [FlowsSmokeFact]
    public async Task Scenario1_ManyEventFlows_ManyEvents_MatchedAndUnmatched()
    {
        var flows = Setting("FLOWS", 200);
        var matched = Setting("EVENTS", 100);
        var unmatched = Setting("UNMATCHED", 10_000);
        await using var rig = new PerfRig(workerIntervalMs: 1000, maxParallelRuns: 20, triggers: true, keepStatements: false);
        await rig.StartAsync();
        for (var i = 0; i < flows; i++)
        {
            var definition = new JsonObject
            {
                ["schema"] = 1,
                ["limits"] = new JsonObject { ["maxQueued"] = 100_000 },
                ["nodes"] = new JsonArray(
                    new JsonObject { ["id"] = "trigger", ["type"] = "trigger.event", ["config"] = new JsonObject { ["event"] = "smoke:ping" } },
                    new JsonObject { ["id"] = "set", ["type"] = "control.set", ["config"] = new JsonObject { ["values"] = new JsonObject { ["n"] = i, ["v"] = "{{ trigger.data.i }}" } } },
                    new JsonObject { ["id"] = "done", ["type"] = "control.end", ["config"] = new JsonObject() }),
                ["edges"] = new JsonArray(
                    new JsonObject { ["id"] = "e1", ["from"] = "trigger", ["to"] = "set", ["port"] = "out" },
                    new JsonObject { ["id"] = "e2", ["from"] = "set", ["to"] = "done", ["port"] = "out" }),
            };
            var flow = await rig.PublishAsync($"smoke-{i}", definition);
            await rig.Service.SetEnabledAsync(FlowsService.SystemCaller, flow.Id, true);
        }
        var watch = Stopwatch.StartNew();
        while (rig.Triggers!.Index.Size < flows)
        {
            Assert.True(watch.ElapsedMilliseconds < 30_000, "the trigger index did not pick up the flows");
            await Task.Delay(20);
        }

        // Events no flow wants: the cost when nothing matches
        rig.Recorder.Reset();
        var other = Stopwatch.StartNew();
        for (var i = 0; i < unmatched; i++) await rig.Bus.PublishAsync("smoke:other", new Dictionary<string, object?> { ["i"] = i });
        other.Stop();
        Say($"Scenario 1a: {flows} enabled event flows, {unmatched} events that match none");
        Say($"  {other.ElapsedMilliseconds} ms, {unmatched / Math.Max(0.001, other.Elapsed.TotalSeconds):F0} events/s, {rig.Recorder.Total} statements");

        // Events every flow wants: {flows} runs each, paced so the start queue (10,000) never drops
        var heapBefore = Heap();
        rig.Recorder.Reset();
        var total = Stopwatch.StartNew();
        var peak = 0;
        for (var i = 0; i < matched; i++)
        {
            while (rig.Triggers.QueuedStarts > 5000) await Task.Delay(2);
            await rig.Bus.PublishAsync("smoke:ping", new Dictionary<string, object?> { ["i"] = i });
            peak = Math.Max(peak, rig.Triggers.QueuedStarts);
        }
        var published = total.ElapsedMilliseconds;
        await rig.Bus.IdleAsync();
        await rig.Triggers.FlushAsync();
        await rig.IdleAsync(600_000);
        total.Stop();
        var completed = await rig.CountAsync(FlowRunStatuses.Completed);
        var created = await rig.CountAsync();
        var heapAfter = Heap();
        Say($"Scenario 1b: {flows} flows on one event type, {matched} events -> {flows * matched} runs expected");
        Say($"  publish loop (paced, incl. waits): {published} ms for {matched} events ({matched / Math.Max(0.001, published / 1000.0):F1} events/s, {flows * matched / Math.Max(0.001, published / 1000.0):F0} starts/s)");
        Say($"  all runs finished:                 {total.ElapsedMilliseconds} ms, {created} runs created, {completed} completed, dropped {rig.Triggers.Dropped}, peak start queue {peak}");
        Say($"  throughput:                        {completed / Math.Max(0.001, total.Elapsed.TotalSeconds):F0} runs/s");
        Say($"  statements:                        {rig.Recorder.Total} total, {rig.Recorder.Total / (double)Math.Max(1, completed):F2} per run; {Verbs(rig)}");
        Say($"  managed heap:                      {Mb(heapBefore):F1} MB -> {Mb(heapAfter):F1} MB");
        Assert.Equal(0, rig.Triggers.Dropped);
        Assert.Equal(flows * matched, created);
        Assert.Equal(created, completed);
    }

    [FlowsSmokeFact]
    public async Task Scenario2_OneFlowOfInlineSteps_ManyRuns_ThroughTheRealWorker()
    {
        var steps = Setting("STEPS", 50);
        var runs = Setting("RUNS", 500);
        await using var rig = new PerfRig(workerIntervalMs: 1000, maxParallelRuns: 20, keepStatements: false);
        await rig.StartAsync();
        var nodes = new JsonArray(new JsonObject { ["id"] = "trigger", ["type"] = "trigger.manual", ["config"] = new JsonObject() });
        var edges = new JsonArray();
        var previous = "trigger";
        for (var i = 0; i < steps; i++)
        {
            nodes.Add(new JsonObject { ["id"] = $"s{i}", ["type"] = "control.set", ["config"] = new JsonObject { ["values"] = new JsonObject { [$"k{i}"] = $"{{{{ {i} + 1 }}}}" } } });
            edges.Add(new JsonObject { ["id"] = $"e{i}", ["from"] = previous, ["to"] = $"s{i}", ["port"] = "out" });
            previous = $"s{i}";
        }
        nodes.Add(new JsonObject { ["id"] = "done", ["type"] = "control.end", ["config"] = new JsonObject() });
        edges.Add(new JsonObject { ["id"] = "last", ["from"] = previous, ["to"] = "done", ["port"] = "out" });
        var flow = await rig.PublishAsync("inline-chain", new JsonObject { ["schema"] = 1, ["nodes"] = nodes, ["edges"] = edges });
        var heapBefore = Heap();
        rig.Recorder.Reset();
        var watch = Stopwatch.StartNew();
        for (var i = 0; i < runs; i++) await rig.Service.StartRunAsync(flow.Id, new FlowRunRequest(), FlowsService.SystemCaller);
        await rig.IdleAsync(600_000);
        watch.Stop();
        var completed = await rig.CountAsync(FlowRunStatuses.Completed);
        var heapAfter = Heap();
        var transactions = rig.Recorder.Verbs.GetValueOrDefault("BEGIN");
        Say($"Scenario 2: 1 flow of {steps} inline steps, {runs} runs");
        Say($"  all runs finished:                 {watch.ElapsedMilliseconds} ms, {completed} completed ({completed / Math.Max(0.001, watch.Elapsed.TotalSeconds):F0} runs/s, {watch.ElapsedMilliseconds / (double)runs:F2} ms per run)");
        Say($"  statements:                        {rig.Recorder.Total} total, {rig.Recorder.Total / (double)Math.Max(1, completed):F2} per run, {transactions / (double)Math.Max(1, completed):F2} transactions per run; {Verbs(rig)}");
        Say($"  managed heap:                      {Mb(heapBefore):F1} MB -> {Mb(heapAfter):F1} MB");
        Assert.Equal(runs, completed);
    }
}
