using System.Text.Json;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace Qodalis.Server.Tests;

/// <summary>
/// Splits a run of this assembly over parallel CI jobs. With <c>QD_TEST_SHARD=i/n</c> (for example <c>2/4</c>) only the test classes that fall in shard i of n run; without it
/// every test runs. Classes, not single tests, are assigned (a class keeps its fixtures and its collection order), balanced by cost: greedy, heaviest class first, to the lightest
/// shard, with the seconds of <c>shard-weights.json</c> (a class it does not list weighs <see cref="DefaultSecondsPerTest"/> a test). The plan depends only on the set of classes that
/// reach the runner (after <c>--filter</c>) and the weights file, so every job computes the same plan, no test is left out and none runs twice; a new class lands in a shard by itself.
/// <c>QD_TEST_SHARD_PLAN=&lt;file&gt;</c> writes the plan of every shard (classes, tests, estimated seconds) as JSON and runs nothing.
/// </summary>
public static class TestSharding
{
    /// <summary>The estimated seconds of a test of a class the weights file does not list (the average of the classes it does not list, measured on CI).</summary>
    public const double DefaultSecondsPerTest = 0.14;

    /// <summary>A class of the run: its name, its number of test cases and its weight in seconds.</summary>
    public sealed record ClassCost(string Name, int Tests, double Seconds);

    /// <summary>The classes of every shard (index 0 is shard 1).</summary>
    public static List<List<ClassCost>> Plan(IEnumerable<ClassCost> classes, int shards)
    {
        var plan = Enumerable.Range(0, shards).Select(_ => new List<ClassCost>()).ToList();
        var load = new double[shards];
        foreach (var c in classes.OrderByDescending(c => c.Seconds).ThenBy(c => c.Name, StringComparer.Ordinal))
        {
            var lightest = 0;
            for (var i = 1; i < shards; i++)
                if (load[i] < load[lightest]) lightest = i;
            plan[lightest].Add(c);
            load[lightest] += c.Seconds;
        }
        return plan;
    }

    /// <summary>Reads <c>i/n</c>; null when unset.</summary>
    public static (int Index, int Total)? ParseShard(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var parts = text.Split('/');
        if (parts.Length != 2 || !int.TryParse(parts[0], out var index) || !int.TryParse(parts[1], out var total) || total < 1 || index < 1 || index > total)
            throw new InvalidOperationException($"QD_TEST_SHARD must be i/n with 1 <= i <= n (for example 2/4), not '{text}'");
        return (index, total);
    }

    public static Dictionary<string, double> LoadWeights()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "shard-weights.json");
        if (!File.Exists(path)) return new();
        var doc = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip });
        var result = new Dictionary<string, double>();
        foreach (var p in doc.RootElement.GetProperty("seconds").EnumerateObject()) result[p.Name] = p.Value.GetDouble();
        return result;
    }

    /// <summary>The weights file names classes without the namespace <c>Qodalis.Server.Tests.</c>.</summary>
    public static double WeightOf(Dictionary<string, double> weights, string className, int tests)
    {
        const string prefix = "Qodalis.Server.Tests.";
        var key = className.StartsWith(prefix, StringComparison.Ordinal) ? className[prefix.Length..] : className;
        return weights.TryGetValue(key, out var seconds) ? seconds : Math.Max(0.1, tests * DefaultSecondsPerTest);
    }

    /// <summary>The test cases of this run's shard (all of them when <c>QD_TEST_SHARD</c> is unset; none when only a plan is written).</summary>
    public static List<IXunitTestCase> Select(IEnumerable<IXunitTestCase> testCases, IMessageSink diagnosticMessageSink)
    {
        var all = testCases.ToList();
        var shard = ParseShard(Environment.GetEnvironmentVariable("QD_TEST_SHARD"));
        var planFile = Environment.GetEnvironmentVariable("QD_TEST_SHARD_PLAN");
        if (shard == null && string.IsNullOrEmpty(planFile)) return all;

        var weights = LoadWeights();
        var byClass = all.GroupBy(t => t.TestMethod.TestClass.Class.Name).ToList();
        var costs = byClass.Select(g => new ClassCost(g.Key, g.Count(), WeightOf(weights, g.Key, g.Count()))).ToList();
        var total = shard?.Total ?? int.Parse(Environment.GetEnvironmentVariable("QD_TEST_SHARD_PLAN_SHARDS") ?? "4");
        var plan = Plan(costs, total);

        if (!string.IsNullOrEmpty(planFile))
        {
            var json = JsonSerializer.Serialize(plan.Select((classes, i) => new
            {
                shard = i + 1,
                classes = classes.Count,
                tests = classes.Sum(c => c.Tests),
                seconds = Math.Round(classes.Sum(c => c.Seconds)),
                names = classes.Select(c => c.Name).OrderBy(n => n, StringComparer.Ordinal),
            }), new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(planFile, json);
            return [];
        }

        var mine = plan[shard!.Value.Index - 1].Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
        diagnosticMessageSink.OnMessage(new DiagnosticMessage($"QD_TEST_SHARD {shard.Value.Index}/{shard.Value.Total}: {mine.Count} of {costs.Count} classes, {plan[shard.Value.Index - 1].Sum(c => c.Tests)} of {all.Count} tests"));
        return all.Where(t => mine.Contains(t.TestMethod.TestClass.Class.Name)).ToList();
    }
}
