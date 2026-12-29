using System.Reflection;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Cache;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Cache;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Plugin.Flows.Yaml;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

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
        var kind = Enum.Parse<FlowStepCacheKind>((string)k["kind"]!, ignoreCase: true);
        var request = FlowStepCache.Request(kind, (JsonObject)Expand(k["config"])!);
        Assert.Equal((string)k["request"]!, request);
        Assert.Equal((string)k["requestDigest"]!, FlowStepCache.Sha256Hex(request));
        var secret = Convert.FromBase64String((string)k["secret"]!);
        Assert.Equal(32, secret.Length);
        var entryKey = FlowStepCache.EntryKey((string)k["flowId"]!, (int)k["version"]!, (string)k["nodeId"]!, (string)k["key"]!, request, secret);
        Assert.Equal((string)k["entryKey"]!, entryKey);
        Assert.EndsWith($":{(string)k["hash"]!}", entryKey);
        Assert.Equal((string)k["tag"]!, FlowStepCache.Tag((string)k["flowId"]!));
    }

    // What JSON.stringify and String() give in JavaScript (checked in Node for these inputs): the server sends a header value that is not text as JSON.stringify writes it
    // (the integer-like keys of an object first, in ascending order, then the others as they were written), and a url or command that is not text as String() does
    [Theory]
    [InlineData("""{"headers":{"X":{"b":1,"2":2,"1":1}}}""", """{"body":null,"headers":{"x":"{\"1\":1,\"2\":2,\"b\":1}"},"method":"GET","url":""}""")]
    [InlineData("""{"headers":{"X":{"b":1,"01":2,"4294967295":3,"4294967294":4,"0":5,"a":{"y":1,"3":2,"-1":3}}}}""", """{"body":null,"headers":{"x":"{\"0\":5,\"4294967294\":4,\"b\":1,\"01\":2,\"4294967295\":3,\"a\":{\"3\":2,\"y\":1,\"-1\":3}}"},"method":"GET","url":""}""")]
    [InlineData("""{"url":[1,2,[3,null],"a"]}""", """{"body":null,"headers":{},"method":"GET","url":"1,2,3,,a"}""")]
    [InlineData("""{"url":{"a":1}}""", """{"body":null,"headers":{},"method":"GET","url":"[object Object]"}""")]
    [InlineData("""{"url":true}""", """{"body":null,"headers":{},"method":"GET","url":"true"}""")]
    [InlineData("""{"url":12.5}""", """{"body":null,"headers":{},"method":"GET","url":"12.5"}""")]
    public void TheRequestTextOfAHeaderObjectAndOfANonTextUrl_IsWhatNodeWrites(string config, string expected) =>
        Assert.Equal(expected, FlowStepCache.Request(FlowStepCacheKind.Http, (JsonObject)JsonNode.Parse(config)!));

    [Fact]
    public void TheRequestTextOfANonTextCommand_IsWhatStringGivesInJavaScript()
    {
        Assert.Equal("""{"args":null,"command":"1,2,3","input":null}""", FlowStepCache.Request(FlowStepCacheKind.Command, (JsonObject)JsonNode.Parse("""{"command":[1,[2,3]]}""")!));
        Assert.Equal("""{"args":null,"command":"[object Object]","input":null}""", FlowStepCache.Request(FlowStepCacheKind.Command, (JsonObject)JsonNode.Parse("""{"command":{"a":1}}""")!));
        Assert.Equal("""{"args":null,"command":"","input":null}""", FlowStepCache.Request(FlowStepCacheKind.Command, (JsonObject)JsonNode.Parse("""{"command":null}""")!));
    }

    public static IEnumerable<object[]> BehaviourCases() => ((JsonArray)Vectors()["stepCache"]!["behaviour"]!).Select((c, i) => new object[] { i, (string)c!["name"]! });

    private static FlowStepContext Ctx(JsonObject config, string flowId, string nodeId, bool debug, int version = 1, IFlowStepLogger? logger = null) => new()
    {
        Config = config,
        Context = new FlowContext { Run = new FlowRunRef("r", "c"), Flow = new FlowRef(flowId, "x", version) },
        IdempotencyKey = "r:n:1",
        Caller = new Qodalis.Server.Security.QdPrincipal("flow:x", "flow:x", []),
        Flow = new FlowRef(flowId, "x", version),
        RunId = "r",
        NodeId = nodeId,
        Debug = debug,
        Logger = logger,
    };

    private static Task<byte[]?> TestKey() => Task.FromResult<byte[]?>(Enumerable.Range(0, 32).Select(i => (byte)i).ToArray());

    private static (QdCache Cache, IQdCache Steps, FakeTimeProvider Time) Rig()
    {
        var time = new FakeTimeProvider();
        var cache = new QdCache(new QdCacheInit { Store = new MemoryCacheStore(new MemoryCacheStoreOptions { Time = time }), Time = time });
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
        Func<FlowStepContext, CancellationToken, Task<FlowStepResult>> Wrapped(FlowStepCacheKind kind) => FlowStepCache.Wrap((_, _) =>
        {
            executed++;
            if (next["error"] is JsonObject error) throw new FlowStepException((string)error["code"]!, "failed");
            return Task.FromResult(FlowStepResult.Next("out", Expand(next["output"])));
        }, () => steps, kind, TestKey);
        foreach (var call in ((JsonArray)c["calls"]!).Cast<JsonObject>())
        {
            var op = (string)call["op"]!;
            if (op == "advance") { time.Advance(TimeSpan.FromSeconds((double)call["seconds"]!)); continue; }
            if (op == "invalidateFlow") { await steps.DeleteByTagAsync(FlowStepCache.Tag((string)call["flowId"]!)); continue; }
            if (op == "together")
            {
                // `count` calls start at once (each execution takes about 20 ms); the n-th execution gets results[min(n, len-1)]
                var executions = 0;
                var results = (JsonArray)call["results"]!;
                async Task<FlowStepResult> Slow(FlowStepContext _, CancellationToken __)
                {
                    var result = (JsonObject)results[Math.Min(Interlocked.Increment(ref executions) - 1, results.Count - 1)]!;
                    await Task.Delay(20);
                    if (result["error"] is JsonNode error) throw new FlowStepException((string)error!, "failed");
                    return FlowStepResult.Next("out", Expand(result["output"]));
                }
                var keys = call["keys"] is JsonArray list ? list.Select(k => (string)k!).ToList() : [(string)call["key"]!];
                var togetherKind = call["kind"] is JsonNode tk ? Enum.Parse<FlowStepCacheKind>((string)tk!, ignoreCase: true) : FlowStepCacheKind.Http;
                var together = FlowStepCache.Wrap(Slow, () => steps, togetherKind, TestKey);
                var togetherVersion = call["version"] is JsonNode tv ? (int)tv : 1;
                var count = (int)call["count"]!;
                var outcomes = await Task.WhenAll(Enumerable.Range(0, count).Select(async i =>
                {
                    var config = new JsonObject { ["cache"] = new JsonObject { ["key"] = keys[i % keys.Count], ["ttlSeconds"] = (int)call["ttlSeconds"]! } };
                    try { return (Result: (FlowStepResult?)await together(Ctx(config, (string)call["flowId"]!, (string)call["nodeId"]!, false, togetherVersion), CancellationToken.None), Error: (Exception?)null); }
                    catch (Exception ex) { return (null, ex); }
                }));
                var expectTogether = (JsonObject)call["expect"]!;
                Assert.Equal((int)expectTogether["executed"]!, executions);
                Assert.Equal((int)expectTogether["cached"]!, outcomes.Count(o => o.Result is FlowStepNext { Output: JsonObject { } o2 } && o2["cached"]?.GetValue<bool>() == true));
                Assert.Equal((int)expectTogether["failed"]!, outcomes.Count(o => o.Error != null));
                continue;
            }
            next = (JsonObject)call["result"]!;
            var before = executed;
            // A call may carry the rest of the node's config, the flow version (default 1) and the kind (http by default)
            var config = call["config"] is JsonObject rest ? (JsonObject)Expand(rest)! : new JsonObject();
            config["cache"] = new JsonObject { ["key"] = (string)call["key"]!, ["ttlSeconds"] = (int)call["ttlSeconds"]! };
            var kind = call["kind"] is JsonNode kn ? Enum.Parse<FlowStepCacheKind>((string)kn!, ignoreCase: true) : FlowStepCacheKind.Http;
            var wrapped = Wrapped(kind);
            var version = call["version"] is JsonNode vn ? (int)vn : 1;
            var expect = (JsonObject)call["expect"]!;
            FlowStepResult result;
            try
            {
                result = await wrapped(Ctx(config, (string)call["flowId"]!, (string)call["nodeId"]!, call["debug"]?.GetValue<bool>() == true, version), CancellationToken.None);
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
        var none = FlowStepCache.Wrap(execute, () => null, FlowStepCacheKind.Http, () => Task.FromResult<byte[]?>(null));
        Assert.Equal(1, (int)((FlowStepNext)await none(Ctx(config, "f", "n", false), CancellationToken.None)).Output!["n"]!);
        var broken = new FailingCache();
        var wrapped = FlowStepCache.Wrap(execute, () => broken, FlowStepCacheKind.Http, TestKey);
        Assert.Equal(2, (int)((FlowStepNext)await wrapped(Ctx(config, "f", "n", false), CancellationToken.None)).Output!["n"]!);
        Assert.Equal(3, (int)((FlowStepNext)await wrapped(Ctx(new JsonObject(), "f", "n", false), CancellationToken.None)).Output!["n"]!);
    }

    private sealed class Warnings : IFlowStepLogger
    {
        public readonly List<string> Lines = [];
        public void Log(string level, string message)
        {
            if (level == "warn") Lines.Add(message);
        }
    }

    [Fact]
    public async Task TheEntryKeyCarriesAHexHmac_NotTheSha256OfTheOldScheme()
    {
        var (_, steps, _) = Rig();
        var config = JsonNode.Parse("""{"url":"https://rates.example/eur","cache":{"key":"EUR","ttlSeconds":600}}""")!.AsObject();
        var wrapped = FlowStepCache.Wrap((_, _) => Task.FromResult(FlowStepResult.Next("out", new JsonObject { ["status"] = 200, ["n"] = 1 })), () => steps, FlowStepCacheKind.Http, TestKey);
        await wrapped(Ctx(config, "f1", "get", false), CancellationToken.None);
        var request = FlowStepCache.Request(FlowStepCacheKind.Http, config);
        var expected = FlowStepCache.EntryKey("f1", 1, "get", "EUR", request, (await TestKey())!);
        Assert.True((await steps.GetAsync<JsonNode>(expected)).Found);
        var old = $"f1:1:get:{FlowStepCache.Sha256Hex($"EUR\0{FlowStepCache.Sha256Hex(request)}")}";
        Assert.NotEqual(old, expected);
        Assert.False((await steps.GetAsync<JsonNode>(old)).Found);
    }

    [Fact]
    public async Task ALostKeyEntry_MakesANewKey_AndTheOldResultsAreNeverHit_ThenExpireByTheirTtl()
    {
        var (cache, steps, time) = Rig();
        var holder = new FlowStepCacheKey(() => cache.Namespace(FlowStepCacheKey.Namespace, new QdCacheNamespaceOptions { Private = true }));
        var runs = 0;
        var config = JsonNode.Parse("""{"url":"https://rates.example/eur","cache":{"key":"EUR","ttlSeconds":600}}""")!.AsObject();
        var wrapped = FlowStepCache.Wrap((_, _) => Task.FromResult(FlowStepResult.Next("out", new JsonObject { ["n"] = ++runs })), () => steps, FlowStepCacheKind.Http, holder.GetAsync);
        await wrapped(Ctx(config, "f1", "get", false), CancellationToken.None);
        Assert.True(((JsonObject)((FlowStepNext)await wrapped(Ctx(config, "f1", "get", false), CancellationToken.None)).Output!)["cached"]!.GetValue<bool>());
        var oldKey = (await holder.GetAsync())!;
        // the entry is lost (a clear everywhere, an eviction) and the event that says so reaches the process
        Assert.True(await cache.Namespace(FlowStepCacheKey.Namespace).DeleteAsync("key"));
        holder.Invalidated(new Dictionary<string, object?> { ["origin"] = "b", ["namespace"] = FlowStepCacheKey.Namespace, ["keys"] = new List<string> { "flows.steps-key:key" } });
        var again = (JsonObject)((FlowStepNext)await wrapped(Ctx(config, "f1", "get", false), CancellationToken.None)).Output!;
        Assert.Null(again["cached"]);
        Assert.Equal(2, runs);
        Assert.NotEqual(oldKey, await holder.GetAsync());
        // the old result is still stored, under the old key's name, and nothing reads it
        var oldName = FlowStepCache.EntryKey("f1", 1, "get", "EUR", FlowStepCache.Request(FlowStepCacheKind.Http, config), oldKey);
        Assert.True((await steps.GetAsync<JsonNode>(oldName)).Found);
        Assert.Equal(2, (int)((JsonObject)((FlowStepNext)await wrapped(Ctx(config, "f1", "get", false), CancellationToken.None)).Output!)["n"]!);
        time.Advance(TimeSpan.FromSeconds(601));
        Assert.False((await steps.GetAsync<JsonNode>(oldName)).Found);
    }

    [Fact]
    public async Task AKeyThatCannotBeHad_NeverFailsTheStep_NeverReachesTheLog_TheStepRunsUncached()
    {
        var warnings = new Warnings();
        var runs = 0;
        var wrapped = FlowStepCache.Wrap((_, _) => Task.FromResult(FlowStepResult.Next("out", new JsonObject { ["n"] = ++runs })), () => new FailingCache(), FlowStepCacheKind.Http,
            () => throw new InvalidOperationException("the cache is down"));
        var config = JsonNode.Parse("""{"url":"https://rates.example/eur","cache":{"key":"EUR","ttlSeconds":600}}""")!.AsObject();
        var ctx = Ctx(config, "f1", "get", false, logger: warnings);
        Assert.Equal(1, (int)((FlowStepNext)await wrapped(ctx, CancellationToken.None)).Output!["n"]!);
        Assert.Equal(2, (int)((FlowStepNext)await wrapped(ctx, CancellationToken.None)).Output!["n"]!);
        Assert.Equal(2, warnings.Lines.Count);
        Assert.All(warnings.Lines, line => Assert.Equal("flows: reading the key of the step cache failed: the cache is down", line));
    }

    private sealed class FailingCache : IQdCache
    {
        public Task<QdCacheResult<T>> GetAsync<T>(string key, CancellationToken cancellationToken = default) => throw new InvalidOperationException("down");
        public Task SetAsync(string key, object? value, QdCacheOptions? options = null, CancellationToken cancellationToken = default) => throw new InvalidOperationException("down");
        public Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default) => throw new InvalidOperationException("down");
        public Task<T> GetOrCreateAsync<T>(string key, Func<Task<T>> factory, QdCacheOptions? options = null, CancellationToken cancellationToken = default) => throw new InvalidOperationException("down");
        public Task<int> DeleteByTagAsync(string tag, CancellationToken cancellationToken = default) => throw new InvalidOperationException("down");
        public Task<int> DeleteByPrefixAsync(string prefix, CancellationToken cancellationToken = default) => throw new InvalidOperationException("down");
        public IQdCache Namespace(string name) => this;
        public IDisposable InvalidateOn(string pattern, Func<Qodalis.Server.Abstractions.Events.QdEvent, IEnumerable<string>> tags) => throw new NotSupportedException();
        public IDisposable InvalidatePrefixOn(string pattern, Func<Qodalis.Server.Abstractions.Events.QdEvent, IEnumerable<string>> prefixes) => throw new NotSupportedException();
        public IQdCache Local => this;
        public IDisposable RegisterLocal(QdLocalCacheRegistration registration) => throw new NotSupportedException();
    }

    // ------------------------------------------------------------------ canonical JSON (contract 36): what System.Text.Json does differently from JavaScript

    [Theory]
    [InlineData("1e21", "1e+21")]
    [InlineData("123456789012345680000", "123456789012345680000")]
    [InlineData("1234567890123456800000", "1.2345678901234568e+21")]
    [InlineData("0.1", "0.1")]
    [InlineData("0.000001", "0.000001")]
    [InlineData("1e-7", "1e-7")]
    [InlineData("123e-20", "1.23e-18")]
    [InlineData("-0", "0")]
    [InlineData("-0.0", "0")]
    [InlineData("100", "100")]
    [InlineData("1.0", "1")]
    [InlineData("4.35", "4.35")]
    [InlineData("1234.5678", "1234.5678")]
    [InlineData("9007199254740993", "9007199254740992")]
    [InlineData("5e-324", "5e-324")]
    [InlineData("1.7976931348623157e308", "1.7976931348623157e+308")]
    [InlineData("-12.5e3", "-12500")]
    public void NumbersAreWrittenAsJavaScriptWritesThem(string json, string expected) =>
        Assert.Equal(expected, FlowStepCache.CanonicalJson(JsonNode.Parse(json)));

    [Fact]
    public void StringsAreEscapedAsJsonStringifyDoes_NotAsSystemTextJsonDoesByDefault()
    {
        // <, >, &, +, ' and everything outside ASCII stay raw (System.Text.Json escapes them by default); U+2028 and DEL too
        Assert.Equal("\"<>&+'ü✓\u2028\u007f😀\"", FlowStepCache.CanonicalJson(JsonValue.Create("<>&+'ü✓\u2028\u007f😀")));
        // the escapes JSON.stringify writes: lower case hex for the other control characters, a lone surrogate escaped
        Assert.Equal("\"\\\"\\\\\\b\\f\\n\\r\\t\\u0001\\u001f\"", FlowStepCache.CanonicalJson(JsonValue.Create("\"\\\b\f\n\r\t\u0001\u001f")));
        // a low surrogate first and then a high one are two lone surrogates, not a pair
        Assert.Equal("\"\\udc00\\ud800\"", FlowStepCache.CanonicalJson(JsonValue.Create("\udc00\ud800")));
        Assert.Equal("\"\\ud83d\"", FlowStepCache.CanonicalJson(JsonValue.Create("\ud83d")));
        Assert.Equal("\"\ud83d\ude00\"", FlowStepCache.CanonicalJson(JsonValue.Create("\ud83d\ude00")));
    }

    [Fact]
    public void KeysAreSortedByTheirUtf8Bytes_NotByUtf16Units_AtEveryDepth()
    {
        // U+FF5E is EF BD 9E in UTF-8 and U+1F600 is F0 9F 98 80, so the emoji sorts last; in UTF-16 it is D83D DE00, which sorts before U+FF5E
        var node = JsonNode.Parse("{\"\ud83d\ude00\":1,\"\uff5e\":2,\"b\":{\"z\":1,\"a\":[{\"y\":1,\"x\":2}]},\"B\":3,\"a\":4}");
        Assert.Equal("{\"B\":3,\"a\":4,\"b\":{\"a\":[{\"x\":2,\"y\":1}],\"z\":1},\"\uff5e\":2,\"\ud83d\ude00\":1}", FlowStepCache.CanonicalJson(node));
    }

    [Fact]
    public void WhitespaceIsDropped_ArrayOrderIsKept_NullsStay()
    {
        Assert.Equal("{\"a\":[3,1,2,null,true,\"x y\"],\"b\":null}", FlowStepCache.CanonicalJson(JsonNode.Parse(" { \"b\" : null , \"a\" : [ 3, 1, 2, null, true, \"x y\" ] } ")));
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

    private static Task<FlowStepResult> RunInvalidate(JsonObject config, IQdCache cache, params string[] namespaces) =>
        FlowCacheInvalidateStep.Create(() => cache, () => namespaces)(Ctx(config, "f1", "n", false), CancellationToken.None);

    [Fact]
    public async Task Invalidate_DeletesByTagAndByKeyInTheNamespace_AndAnswersHowMany()
    {
        var (cache, steps, _) = Rig();
        await steps.SetAsync("f1:n:a", 1, new QdCacheOptions { Tags = ["flow:f1"] });
        await steps.SetAsync("f1:n:b", 2, new QdCacheOptions { Tags = ["flow:f1"] });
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
