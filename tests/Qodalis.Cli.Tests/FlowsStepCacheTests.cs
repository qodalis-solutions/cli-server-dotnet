using System.Reflection;
using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Cache;
using Qodalis.Cli.Abstractions.Flows;
using Qodalis.Cli.Cache;
using Qodalis.Cli.Plugin.Flows;
using Qodalis.Cli.Plugin.Flows.Yaml;
using Qodalis.Cli.Tests.Helpers;

namespace Qodalis.Cli.Tests;

/// <summary>The step result cache and the <c>cache.invalidate</c> step (contract 35.6, vectors 35.8): key derivation, what is stored, validation.</summary>
public sealed class FlowsStepCacheTests
{
    private static JsonObject Vectors()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("events-vectors.2026-12-26-cache-one-mechanism-vectors.json")
            ?? throw new FileNotFoundException("2026-12-26-cache-one-mechanism-vectors.json");
        return JsonNode.Parse(stream)!.AsObject();
    }

    /// <summary><c>{ "$repeat": { text, count } }</c> in a vector stands for the text repeated.</summary>
    private static JsonNode? Expand(JsonNode? value) => value switch
    {
        JsonArray a => new JsonArray([.. a.Select(Expand)]),
        JsonObject o when o["$repeat"] is JsonObject r => JsonValue.Create(string.Concat(Enumerable.Repeat((string)r["text"]!, (int)r["count"]!))),
        JsonObject o => new JsonObject(o.Select(p => KeyValuePair.Create(p.Key, Expand(p.Value)))),
        _ => value?.DeepClone(),
    };

    public static IEnumerable<object[]> KeyCases() => ((JsonArray)Vectors()["stepCache"]!["keys"]!).Select((_, i) => new object[] { i });

    [Theory]
    [MemberData(nameof(KeyCases))]
    public void TheEntryKeyAndTheTagOfAStepResult(int index)
    {
        var k = (JsonObject)((JsonArray)Vectors()["stepCache"]!["keys"]!)[index]!;
        Assert.Equal((string)k["entryKey"]!, FlowStepCache.EntryKey((string)k["flowId"]!, (string)k["nodeId"]!, (string)k["key"]!));
        Assert.Equal((string)k["tag"]!, FlowStepCache.Tag((string)k["flowId"]!));
    }

    public static IEnumerable<object[]> BehaviourCases() => ((JsonArray)Vectors()["stepCache"]!["behaviour"]!).Select((c, i) => new object[] { i, (string)c!["name"]! });

    private static FlowStepContext Ctx(JsonObject config, string flowId, string nodeId, bool debug) => new()
    {
        Config = config,
        Context = new FlowContext { Run = new FlowRunRef("r", "c"), Flow = new FlowRef(flowId, "x", 1) },
        IdempotencyKey = "r:n:1",
        Caller = new Qodalis.Cli.Security.CliPrincipal("flow:x", "flow:x", []),
        Flow = new FlowRef(flowId, "x", 1),
        RunId = "r",
        NodeId = nodeId,
        Debug = debug,
    };

    private static (CliCache Cache, ICliCache Steps, FakeTimeProvider Time) Rig()
    {
        var time = new FakeTimeProvider();
        var cache = new CliCache(new CliCacheInit { Store = new MemoryCacheStore(new MemoryCacheStoreOptions { Time = time }), Time = time });
        return (cache, cache.Namespace(FlowStepCache.Namespace), time);
    }

    [Theory]
    [MemberData(nameof(BehaviourCases))]
    public async Task WhatAStepStoresAndWhenItAnswersFromTheCache(int index, string name)
    {
        var (_, steps, time) = Rig();
        var c = (JsonObject)((JsonArray)Vectors()["stepCache"]!["behaviour"]!)[index]!;
        var executed = 0;
        JsonObject next = new();
        var wrapped = FlowStepCache.Wrap((_, _) =>
        {
            executed++;
            if (next["error"] is JsonObject error) throw new FlowStepException((string)error["code"]!, "failed");
            return Task.FromResult(FlowStepResult.Next("out", Expand(next["output"])));
        }, () => steps);
        foreach (var call in ((JsonArray)c["calls"]!).Cast<JsonObject>())
        {
            var op = (string)call["op"]!;
            if (op == "advance") { time.Advance(TimeSpan.FromSeconds((double)call["seconds"]!)); continue; }
            if (op == "invalidateFlow") { await steps.DeleteByTagAsync(FlowStepCache.Tag((string)call["flowId"]!)); continue; }
            next = (JsonObject)call["result"]!;
            var before = executed;
            var config = new JsonObject { ["cache"] = new JsonObject { ["key"] = (string)call["key"]!, ["ttlSeconds"] = (int)call["ttlSeconds"]! } };
            var expect = (JsonObject)call["expect"]!;
            FlowStepResult result;
            try
            {
                result = await wrapped(Ctx(config, (string)call["flowId"]!, (string)call["nodeId"]!, call["debug"]?.GetValue<bool>() == true), CancellationToken.None);
            }
            catch (FlowStepException)
            {
                Assert.True((bool)expect["executed"]!, name);
                continue;
            }
            Assert.Equal((bool)expect["executed"]!, executed - before == 1);
            var output = Assert.IsType<FlowStepNext>(result);
            Assert.Equal("out", output.Port);
            Assert.Equal((bool)expect["cached"]!, output.Output is JsonObject o && o["cached"]?.GetValue<bool>() == true);
            if ((bool)expect["cached"]!) Assert.Equal(200, (int)output.Output!["status"]!);
        }
    }

    [Fact]
    public async Task WithoutACacheTheStepJustRuns_ACacheThatFailsDoesNotFailTheStep_AndAStepWithoutTheOptionIsUntouched()
    {
        var runs = 0;
        var execute = new Func<FlowStepContext, CancellationToken, Task<FlowStepResult>>((_, _) => Task.FromResult(FlowStepResult.Next("out", new JsonObject { ["n"] = ++runs })));
        var config = new JsonObject { ["cache"] = new JsonObject { ["key"] = "k", ["ttlSeconds"] = 10 } };
        var none = FlowStepCache.Wrap(execute, () => null);
        Assert.Equal(1, (int)((FlowStepNext)await none(Ctx(config, "f", "n", false), CancellationToken.None)).Output!["n"]!);
        var broken = new FailingCache();
        var wrapped = FlowStepCache.Wrap(execute, () => broken);
        Assert.Equal(2, (int)((FlowStepNext)await wrapped(Ctx(config, "f", "n", false), CancellationToken.None)).Output!["n"]!);
        Assert.Equal(3, (int)((FlowStepNext)await wrapped(Ctx(new JsonObject(), "f", "n", false), CancellationToken.None)).Output!["n"]!);
    }

    private sealed class FailingCache : ICliCache
    {
        public Task<CliCacheResult<T>> GetAsync<T>(string key, CancellationToken cancellationToken = default) => throw new InvalidOperationException("down");
        public Task SetAsync(string key, object? value, CliCacheOptions? options = null, CancellationToken cancellationToken = default) => throw new InvalidOperationException("down");
        public Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default) => throw new InvalidOperationException("down");
        public Task<T> GetOrCreateAsync<T>(string key, Func<Task<T>> factory, CliCacheOptions? options = null, CancellationToken cancellationToken = default) => throw new InvalidOperationException("down");
        public Task<int> DeleteByTagAsync(string tag, CancellationToken cancellationToken = default) => throw new InvalidOperationException("down");
        public Task<int> DeleteByPrefixAsync(string prefix, CancellationToken cancellationToken = default) => throw new InvalidOperationException("down");
        public ICliCache Namespace(string name) => this;
        public IDisposable InvalidateOn(string pattern, Func<Qodalis.Cli.Abstractions.Events.CliEvent, IEnumerable<string>> tags) => throw new NotSupportedException();
        public IDisposable InvalidatePrefixOn(string pattern, Func<Qodalis.Cli.Abstractions.Events.CliEvent, IEnumerable<string>> prefixes) => throw new NotSupportedException();
        public ICliCache Local => this;
        public IDisposable RegisterLocal(CliLocalCacheRegistration registration) => throw new NotSupportedException();
    }

    // ------------------------------------------------------------------ validation vectors

    private static FlowStepRegistry Registry()
    {
        var registry = new FlowStepRegistry();
        FlowBuiltInSteps.Register(registry);
        return registry;
    }

    private static List<(string Code, string Field)> IssuesOf(JsonObject c)
    {
        var definition = new JsonObject
        {
            ["schema"] = 1,
            ["nodes"] = new JsonArray(
                new JsonObject { ["id"] = "trigger", ["type"] = "trigger.manual", ["config"] = new JsonObject() },
                new JsonObject { ["id"] = "step", ["type"] = (string)c["type"]!, ["config"] = Expand(c["config"]) },
                new JsonObject { ["id"] = "done", ["type"] = "control.end", ["config"] = new JsonObject() }),
            ["edges"] = new JsonArray(
                new JsonObject { ["id"] = "e1", ["from"] = "trigger", ["to"] = "step", ["port"] = "out" },
                new JsonObject { ["id"] = "e2", ["from"] = "step", ["to"] = "done", ["port"] = "out" }),
            ["permissions"] = Expand(c["permissions"] ?? new JsonArray()),
        };
        var namespaces = c["cacheNamespaces"] is JsonArray n ? n.Select(x => (string)x!).ToList() : [];
        var context = new FlowValidationContext(_ => true, cacheNamespaces: namespaces);
        return [.. FlowValidator.Validate(definition, Registry(), context).Where(i => i.NodeId == "step" && i.Severity == "error").Select(i => (i.Code, i.Field ?? ""))];
    }

    public static IEnumerable<object[]> ValidationCases()
    {
        var v = Vectors();
        foreach (var group in new[] { "stepCache", "cacheInvalidate" })
        {
            var cases = (JsonArray)v[group]!["validation"]!;
            for (var i = 0; i < cases.Count; i++) yield return [group, i, (string)cases[i]!["name"]!];
        }
    }

    [Theory]
    [MemberData(nameof(ValidationCases))]
    public void ValidationVectors(string group, int index, string name)
    {
        var c = (JsonObject)((JsonArray)Vectors()[group]!["validation"]!)[index]!;
        var expected = ((JsonArray)c["issues"]!).Select(i => ((string)i!["code"]!, (string)i["field"]!)).OrderBy(x => x.Item1 + x.Item2, StringComparer.Ordinal).ToList();
        Assert.Equal(expected, IssuesOf(c).OrderBy(x => x.Code + x.Field, StringComparer.Ordinal).ToList());
        _ = name;
    }

    // ------------------------------------------------------------------ the step at run time

    private static Task<FlowStepResult> RunInvalidate(JsonObject config, ICliCache cache, params string[] namespaces) =>
        FlowCacheInvalidateStep.Create(() => cache, () => namespaces)(Ctx(config, "f1", "n", false), CancellationToken.None);

    [Fact]
    public async Task Invalidate_DeletesByTagAndByKeyInTheNamespace_AndAnswersHowMany()
    {
        var (cache, steps, _) = Rig();
        await steps.SetAsync("f1:n:a", 1, new CliCacheOptions { Tags = ["flow:f1"] });
        await steps.SetAsync("f1:n:b", 2, new CliCacheOptions { Tags = ["flow:f1"] });
        await steps.SetAsync("f2:n:x", 3);
        await steps.SetAsync("f3:n:y", 4);
        var config = new JsonObject { ["namespace"] = "flows.steps", ["tags"] = new JsonArray("flow:f1"), ["keys"] = new JsonArray("f2:n:x") };
        var result = Assert.IsType<FlowStepNext>(await FlowCacheInvalidateStep.Create(() => cache, () => [])(Ctx(config, "f1", "n", false), CancellationToken.None));
        Assert.Equal("""{"namespace":"flows.steps","deleted":3}""", result.Output!.ToJsonString());
        Assert.True((await steps.GetAsync<int>("f3:n:y")).Found);
        Assert.False((await steps.GetAsync<int>("f1:n:a")).Found);
    }

    [Fact]
    public async Task Invalidate_RefusesANamespaceThatIsNotFlowsStepsOrInTheOption_EvenWhenTheDefinitionPredatesIt()
    {
        var (cache, _, _) = Rig();
        var config = new JsonObject { ["namespace"] = "content", ["tags"] = new JsonArray("a") };
        var error = await Assert.ThrowsAsync<FlowStepException>(() => RunInvalidate(config, cache));
        Assert.Equal("namespace_not_allowed", error.Code);
    }

    [Fact]
    public async Task Invalidate_RunTimeChecks_TooManyAndNothingGiven_AreConfigErrors()
    {
        var (cache, _, _) = Rig();
        var many = new JsonObject { ["namespace"] = "flows.steps", ["tags"] = new JsonArray([.. Enumerable.Range(0, 51).Select(i => (JsonNode?)$"t{i}")]) };
        Assert.Equal("config_error", (await Assert.ThrowsAsync<FlowStepException>(() => RunInvalidate(many, cache))).Code);
        var none = new JsonObject { ["namespace"] = "flows.steps" };
        Assert.Equal("config_error", (await Assert.ThrowsAsync<FlowStepException>(() => RunInvalidate(none, cache))).Code);
    }

    [Fact]
    public async Task Invalidate_IsUnavailableWithoutACacheService_AndTheTypeIsRegisteredWithItsPermission()
    {
        var registry = new FlowStepRegistry();
        FlowBuiltInSteps.Register(registry, deps: new FlowStepDeps { CacheService = () => null });
        Assert.False(registry.IsAvailable("cache.invalidate"));
        var withCache = new FlowStepRegistry();
        var (cache, _, _) = Rig();
        FlowBuiltInSteps.Register(withCache, deps: new FlowStepDeps { CacheService = () => cache });
        Assert.True(withCache.IsAvailable("cache.invalidate"));
        var step = withCache.Get("cache.invalidate")!;
        Assert.Equal(["flows:cache"], step.RequiredPermissions);
        Assert.Equal("action", step.Group);
        await Task.CompletedTask;
    }

    [Fact]
    public void TheNamePrefixCacheIsReservedForTheFlowsPlugin()
    {
        Assert.NotNull(FlowPluginSteps.StepNameProblem("cache.mine"));
    }

    // ------------------------------------------------------------------ the schema the Console draws

    [Fact]
    public void TheCatalogShowsTheCacheOptionAsAnObjectWithNamedMembers_TheOutputHasCached()
    {
        foreach (var type in new[] { "action.http", "action.command" })
        {
            var step = Registry().Get(type)!;
            var cache = (JsonObject)step.ConfigSchema["properties"]!["cache"]!;
            Assert.Equal("object", (string)cache["type"]!);
            Assert.Equal("Cache the result", (string)cache["title"]!);
            Assert.Equal("""["key","ttlSeconds"]""", cache["required"]!.ToJsonString());
            var props = (JsonObject)cache["properties"]!;
            Assert.Equal(["key", "ttlSeconds"], props.Select(p => p.Key));
            Assert.Equal(("string", "Key"), ((string)props["key"]!["type"]!, (string)props["key"]!["title"]!));
            Assert.Equal(("integer", "Lifetime (seconds)", 1, 86400), ((string)props["ttlSeconds"]!["type"]!, (string)props["ttlSeconds"]!["title"]!, (int)props["ttlSeconds"]!["minimum"]!, (int)props["ttlSeconds"]!["maximum"]!));
            Assert.Equal("boolean", (string)step.OutputSchema!["properties"]!["cached"]!["type"]!);
        }
        var invalidate = Registry().Get("cache.invalidate")!;
        Assert.True((bool)invalidate.ConfigSchema["properties"]!["namespace"]!["verbatim"]!);
        Assert.Equal("""["namespace"]""", invalidate.ConfigSchema["required"]!.ToJsonString());
        Assert.Equal(["tags", "keys"], ((JsonObject)invalidate.ConfigSchema["properties"]!).Select(p => p.Key).Where(k => k != "namespace"));
    }

    // ------------------------------------------------------------------ YAML

    private const string Yaml = """
        name: rates
        title: Rates
        permissions: [http:request, flows:cache]
        trigger:
          type: manual
        steps:
          - id: get_rate
            type: http
            url: https://example.com/rate
            cache:
              key: "{{ trigger.input.code }}"
              ttl_seconds: 60
          - id: forget
            type: invalidate_cache
            namespace: flows.steps
            tags:
              - flow:f1
          - id: done
            type: end
        """;

    [Fact]
    public void YamlReadsAndWritesTheCacheOption_AndTheShortNameOfTheStep()
    {
        var registry = Registry();
        var read = FlowYamlReader.Read(Yaml, registry);
        Assert.True(read.Errors.Count == 0, string.Join("; ", read.Errors.Select(e => $"{e.Line}:{e.Column} {e.Code} {e.Message}")));
        var flow = Assert.Single(read.Flows);
        var nodes = ((JsonArray)flow.Definition["nodes"]!).Cast<JsonObject>().ToDictionary(n => (string)n["id"]!);
        Assert.Equal("""{"key":"{{ trigger.input.code }}","ttlSeconds":60}""", nodes["get_rate"]["config"]!["cache"]!.ToJsonString());
        Assert.Equal("cache.invalidate", (string)nodes["forget"]["type"]!);
        var written = FlowYamlWriter.Write([new FlowYamlInput("rates", "Rates", null, null, flow.Definition)], registry);
        Assert.Contains("    cache:\n      key: \"{{ trigger.input.code }}\"\n      ttl_seconds: 60\n", written.Replace("\r", ""));
        Assert.Contains("type: invalidate_cache", written);
        Assert.DoesNotContain("ttlSeconds", written);
        // the round trip is the same definition
        var again = Assert.Single(FlowYamlReader.Read(written, registry).Flows);
        Assert.Equal(flow.Definition.ToJsonString(), again.Definition.ToJsonString());
    }

    [Fact]
    public void YamlAlsoReadsTtlSecondsInCamelCase_AndAnUnknownMemberIsAnIssue()
    {
        var registry = Registry();
        var camel = Yaml.Replace("ttl_seconds", "ttlSeconds");
        var camelRead = FlowYamlReader.Read(camel, registry);
        Assert.True(camelRead.Errors.Count == 0, string.Join("; ", camelRead.Errors.Select(e => $"{e.Line}:{e.Column} {e.Code} {e.Message}")));
        var unknown = FlowYamlReader.Read(Yaml.Replace("ttl_seconds: 60", "ttl_seconds: 60\n      tags: [x]"), registry);
        Assert.Contains(unknown.Errors, e => e.Code == "invalid_field" && e.Field == "cache.tags");
    }
}
