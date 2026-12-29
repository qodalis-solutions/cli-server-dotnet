using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Definitions;
using Qodalis.Server.Expressions;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Plugin.Flows.Yaml;
using Xunit.Abstractions;

namespace Qodalis.Server.Tests;

/// <summary>One read or write case of the YAML vector file: the theory row's display name is the case's name.</summary>
public sealed class FlowYamlVectorCase : IXunitSerializable
{
    private string _list = "";
    private int _index;

    public FlowYamlVectorCase() { }

    public FlowYamlVectorCase(string list, int index)
    {
        _list = list;
        _index = index;
    }

    public JsonObject Case => (JsonObject)((JsonArray)FlowYamlVectors.File[_list]!)[_index]!;

    public string Name => (string)Case["name"]!;

    public override string ToString() => Name;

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

public static class FlowYamlVectors
{
    public const string FileName = "2026-12-24-flows-yaml-vectors.json";

    public static JsonObject File => FlowVectors.Load(FileName);

    public static IEnumerable<object[]> Rows(string list, Func<JsonObject, bool>? where = null)
    {
        var cases = (JsonArray)File[list]!;
        for (var i = 0; i < cases.Count; i++)
            if (where == null || where((JsonObject)cases[i]!)) yield return [new FlowYamlVectorCase(list, i)];
    }

    /// <summary>The registry of the vectors: the built-in types and the extra ones the file lists.</summary>
    public static FlowStepRegistry Registry()
    {
        var registry = new FlowStepRegistry();
        FlowBuiltInSteps.Register(registry);
        foreach (var step in (JsonArray)File["steps"]!)
        {
            var s = (JsonObject)step!;
            registry.Register(new FlowStepType
            {
                Type = (string)s["type"]!,
                Title = (string)s["title"]!,
                Group = (string)s["group"]!,
                Ports = ((JsonArray)s["ports"]!).Select(p => (string)p!).ToList(),
                ConfigSchema = (JsonObject)s["configSchema"]!.DeepClone(),
                RequiredPermissions = (s["requiredPermissions"] as JsonArray)?.Select(p => (string)p!).ToList() ?? [],
            }, ((string)s["type"]!).Split('.')[0]);
        }
        return registry;
    }

    public static FlowValidationContext Context()
    {
        var permissions = ((JsonArray)File["permissions"]!).Select(p => (string)p!).ToHashSet();
        return new FlowValidationContext(permissions.Contains);
    }

    public static string TextOf(JsonObject c)
    {
        if (c["yamlRepeat"] is JsonObject r)
        {
            var sb = new StringBuilder((string)r["prefix"]!);
            var line = (string)r["line"]!;
            for (var i = (int)r["count"]!; i > 0; i--) sb.Append(line);
            return sb.ToString();
        }
        return (string)c["yaml"]!;
    }

    public static FlowYamlInput Input(JsonNode flow)
    {
        var o = (JsonObject)flow;
        return new FlowYamlInput((string)o["name"]!, (string)o["title"]!, (string?)o["description"], (bool?)o["enabled"], (JsonObject)o["definition"]!.DeepClone());
    }

    /// <summary>A read flow in the shape of the file: name, title, description?, enabled?, definition.</summary>
    public static JsonObject Shape(FlowYamlDocument f)
    {
        var o = new JsonObject { ["name"] = f.Name, ["title"] = f.Title };
        if (f.Description != null) o["description"] = f.Description;
        if (f.Enabled != null) o["enabled"] = f.Enabled;
        o["definition"] = f.Definition.DeepClone();
        return o;
    }
}

/// <summary>The YAML writer, reader and schema against the shared vectors (contract section 8), the examples and a seeded property.</summary>
public sealed class FlowYamlTests
{
    private static readonly Lazy<FlowStepRegistry> VectorRegistry = new(FlowYamlVectors.Registry);

    public static IEnumerable<object[]> WriteCases() => FlowYamlVectors.Rows("write");
    public static IEnumerable<object[]> ReadCases() => FlowYamlVectors.Rows("read");
    public static IEnumerable<object[]> WriteCasesWithReadBack() => FlowYamlVectors.Rows("write", c => c["noReadBack"] is not { } n || !(bool)n);

    private static string KeyOf(int? line, int? column, string code) => line == null ? code : $"{line}:{column} {code}";

    // ---------------------------------------------------------------------------------------------------- vectors

    [Theory]
    [MemberData(nameof(WriteCases))]
    public void YamlWriterVectors(FlowYamlVectorCase vector)
    {
        var c = vector.Case;
        var flows = c["flows"] is JsonArray list ? list.Select(f => FlowYamlVectors.Input(f!)).ToList() : [FlowYamlVectors.Input(c["flow"]!)];
        Assert.Equal((string)c["yaml"]!, FlowYamlWriter.Write(flows, VectorRegistry.Value));
    }

    [Theory]
    [MemberData(nameof(ReadCases))]
    public void YamlReaderVectors(FlowYamlVectorCase vector)
    {
        var c = vector.Case;
        var result = FlowYamlReader.Read(FlowYamlVectors.TextOf(c), VectorRegistry.Value, FlowYamlVectors.Context());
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
                Assert.True(FlowVectors.Same(expectedFlows[i], actual), $"expected {expectedFlows[i].ToJsonString()} got {actual.ToJsonString()}");
            }
        }
    }

    // ---------------------------------------------------------------------------------------------------- round trips

    [Theory]
    [MemberData(nameof(WriteCasesWithReadBack))]
    public void WriteCase_ReadsBackToTheSameFlow(FlowYamlVectorCase vector)
    {
        var c = vector.Case;
        var flows = c["flows"] is JsonArray list ? list.Select(f => (JsonObject)f!).ToList() : [(JsonObject)c["flow"]!];
        var back = FlowYamlReader.Read((string)c["yaml"]!, VectorRegistry.Value, FlowYamlVectors.Context());
        Assert.True(back.Errors.Count == 0, string.Join("; ", back.Errors.Select(e => $"{e.Line}:{e.Column} {e.Code} {e.Message}")));
        Assert.Equal(flows.Count, back.Flows.Count);
        for (var i = 0; i < flows.Count; i++)
        {
            var expected = (JsonObject)flows[i].DeepClone();
            if (expected["description"] is { } d && (string)d! == "") expected.Remove("description");
            var actual = FlowYamlVectors.Shape(back.Flows[i]);
            Assert.True(FlowVectors.Same(expected, actual), $"expected {expected.ToJsonString()} got {actual.ToJsonString()}");
        }
    }

    [Fact]
    public void ReadOfWrite_IsTheDefinition_AndWriteOfRead_IsTheText_ForTheDefinitionsOfTheEngineVectorsAndTheValidOnesOfTheValidationVectors()
    {
        var engine = FlowVectors.Load("2026-12-24-flows-engine-vectors.json");
        var validation = FlowVectors.Load(FlowVectors.Validation);
        var engineRegistry = new FlowStepRegistry();
        FlowBuiltInSteps.Register(engineRegistry);
        var validationRegistry = new FlowStepRegistry();
        FlowBuiltInSteps.Register(validationRegistry);
        foreach (var step in (JsonArray)validation["steps"]!)
        {
            var s = (JsonObject)step!;
            validationRegistry.Register(new FlowStepType
            {
                Type = (string)s["type"]!,
                Title = (string)s["title"]!,
                Group = (string)s["group"]!,
                Ports = ((JsonArray)s["ports"]!).Select(p => (string)p!).ToList(),
                ConfigSchema = (JsonObject)s["configSchema"]!.DeepClone(),
                RequiredPermissions = (s["requiredPermissions"] as JsonArray)?.Select(p => (string)p!).ToList() ?? [],
                Available = s["available"] is { } a ? (() => (bool)a) : null,
            }, ((string)s["type"]!).Split('.')[0]);
        }
        var sets = new List<(string Label, FlowStepRegistry Registry, List<JsonObject> Definitions)>
        {
            ("engine", engineRegistry, ((JsonArray)engine["cases"]!).Select(c => (JsonObject)c!["definition"]!).ToList()),
            ("validation", validationRegistry, ((JsonArray)validation["cases"]!).Select(c => (JsonObject)c!).Where(c => !((JsonArray)c["issues"]!).Any(i => ((string?)i!["severity"] ?? "error") == "error")).Select(c => (JsonObject)c["definition"]!).ToList()),
        };
        var allowAll = new FlowValidationContext(_ => true);
        var checkedCount = 0;
        foreach (var (label, registry, definitions) in sets)
        {
            foreach (var raw in definitions)
            {
                var definition = FlowModel.Canonicalize((JsonObject)raw.DeepClone(), registry);
                if (!FlowValidator.IsValid(FlowValidator.Validate(definition, registry, allowAll))) continue;
                var text = FlowYamlWriter.Write([new FlowYamlInput("rt", "rt", null, null, definition)], registry);
                var back = FlowYamlReader.Read(text, registry);
                Assert.True(back.Errors.Count == 0, $"{label}: {string.Join("; ", back.Errors.Select(e => $"{e.Line}:{e.Column} {e.Code} {e.Message}"))}\n{text}");
                Assert.True(FlowExpression.DeepEqual(definition, back.Flows[0].Definition), $"{label}: {definition.ToJsonString()} != {back.Flows[0].Definition.ToJsonString()}\n{text}");
                Assert.Equal(text, FlowYamlWriter.Write(back.Flows.Select(f => new FlowYamlInput(f.Name, f.Title, f.Description, f.Enabled, f.Definition)), registry));
                checkedCount++;
            }
        }
        Assert.True(checkedCount > 40, $"only {checkedCount} definitions were checked");
    }

    // ---------------------------------------------------------------------------------------------------- examples

    public static IEnumerable<object[]> Examples() => new[] { "hello", "weather-check", "welcome-user", "failed-job-alert", "roll-dice" }.Select(n => new object[] { n });

    private static string Example(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream($"flows-vectors.examples.{name}.flow.yaml") ?? throw new FileNotFoundException(name);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    [Theory]
    [MemberData(nameof(Examples))]
    public void ExampleFlow_ReadsWithoutErrors_AndWritesBackToWhatItReads(string file)
    {
        var registry = new FlowStepRegistry();
        FlowBuiltInSteps.Register(registry, () => true);
        registry.Register(new FlowStepType
        {
            Type = "demo.roll_dice",
            Title = "Roll dice",
            Group = "demo",
            Ports = ["out"],
            ConfigSchema = JsonNode.Parse("""{ "type": "object", "properties": { "sides": { "type": "integer", "default": 6 } } }""")!.AsObject(),
            OutputSchema = JsonNode.Parse("""{ "type": "object", "properties": { "value": { "type": "integer" } } }""")!.AsObject(),
        }, "demo");
        var result = FlowYamlReader.Read(Example(file), registry);
        Assert.True(result.Errors.Count == 0, string.Join("; ", result.Errors.Select(e => $"{e.Line}:{e.Column} {e.Code} {e.Message}")));
        Assert.Single(result.Flows);
        var again = FlowYamlReader.Read(FlowYamlWriter.Write(result.Flows.Select(f => new FlowYamlInput(f.Name, f.Title, f.Description, f.Enabled, f.Definition)), registry), registry);
        Assert.Empty(again.Errors);
        Assert.True(FlowExpression.DeepEqual(result.Flows[0].Definition, again.Flows[0].Definition));
    }

    // ---------------------------------------------------------------------------------------------------- schema

    [Fact]
    public void YamlSchema_ListsTheAvailableStepTypesWithTheirSettings_WithForPluginSteps_AndChangesWithTheRegistry()
    {
        var registry = new FlowStepRegistry();
        FlowBuiltInSteps.Register(registry, () => false);
        var (first, signature) = FlowYamlSchema.Get(registry);
        Assert.Equal("https://json-schema.org/draft/2020-12/schema", (string)first["$schema"]!);
        var steps = first["properties"]!["steps"]!["items"]!["oneOf"]!.AsArray();
        var stepTypes = steps.Select(s => (string)s!["properties"]!["type"]!["const"]!).ToList();
        foreach (var type in new[] { "set", "if", "switch", "wait", "command", "http", "publish_event", "notify", "end", "fail" }) Assert.Contains(type, stepTypes);
        var http = steps.Single(s => (string)s!["properties"]!["type"]!["const"]! == "http")!;
        var httpKeys = ((JsonObject)http["properties"]!).Select(p => p.Key).ToList();
        foreach (var key in new[] { "url", "method", "expect_status", "next", "on_error", "retry", "timeout" }) Assert.Contains(key, httpKeys);
        var httpRequired = ((JsonArray)http["required"]!).Select(r => (string)r!).ToList();
        foreach (var key in new[] { "id", "type", "url" }) Assert.Contains(key, httpRequired);
        // trigger.schedule is not available without the jobs plugin
        Assert.Equal(["event", "manual", "webhook"], first["properties"]!["trigger"]!["oneOf"]!.AsArray().Select(t => (string)t!["properties"]!["type"]!["const"]!).ToList());
        Assert.Same(first, FlowYamlSchema.Get(registry).Schema);
        registry.Register(new FlowStepType
        {
            Type = "demo.shout",
            Title = "Shout",
            Group = "demo",
            Ports = ["out"],
            ConfigSchema = JsonNode.Parse("""{ "type": "object", "properties": { "text": { "type": "string", "title": "Text", "description": "What to shout" } }, "required": ["text"] }""")!.AsObject(),
        }, "demo");
        var (second, secondSignature) = FlowYamlSchema.Get(registry);
        Assert.NotEqual(signature, secondSignature);
        Assert.NotSame(first, second);
        var shout = second["properties"]!["steps"]!["items"]!["oneOf"]!.AsArray().Single(s => (string)s!["properties"]!["type"]!["const"]! == "demo.shout")!;
        var text = shout["properties"]!["with"]!["properties"]!["text"]!;
        Assert.Equal("string", (string)text["type"]!);
        Assert.Equal("Text", (string)text["title"]!);
        Assert.Equal("What to shout", (string)text["description"]!);
        var shoutRequired = ((JsonArray)shout["required"]!).Select(r => (string)r!).ToList();
        foreach (var key in new[] { "id", "type", "with" }) Assert.Contains(key, shoutRequired);
    }

    // ---------------------------------------------------------------------------------------------------- the plain scalar rules

    [Theory]
    [InlineData("null", "null")]
    [InlineData("~", "null")]
    [InlineData("", "null")]
    [InlineData("True", "true")]
    [InlineData("010", "10")]
    [InlineData("0o17", "15")]
    [InlineData("0x1F", "31")]
    [InlineData("-.5", "-0.5")]
    [InlineData("5.", "5")]
    [InlineData("yes", "\"yes\"")]
    [InlineData("1_000", "\"1_000\"")]
    [InlineData("12:30:45", "\"12:30:45\"")]
    [InlineData("0b11", "\"0b11\"")]
    public void PlainScalar_ReadsByTheCoreSchemaRules(string text, string json)
    {
        var resolved = YamlScalars.ResolvePlain(text);
        Assert.NotEqual(PlainKind.Invalid, resolved.Kind);
        Assert.True(FlowExpression.DeepEqual(JsonNode.Parse(json), resolved.Value), $"{text} read as {resolved.Value?.ToJsonString()}");
    }

    [Theory]
    [InlineData(".inf")]
    [InlineData("-.Inf")]
    [InlineData(".NaN")]
    public void PlainScalar_InfAndNanAreInvalid(string text) => Assert.Equal(PlainKind.Invalid, YamlScalars.ResolvePlain(text).Kind);

    [Fact]
    public void PlainScalar_ANewlineAfterANumberIsNotANumber() => Assert.Equal(PlainKind.String, YamlScalars.ResolvePlain("12\n").Kind);

    [Fact]
    public void Positions_CountUtf16Units_AfterACharacterOutsideTheBasicPlane()
    {
        // The emoji is two UTF-16 units: the unknown key after it is on the second line, column 1; on the first line the column of a fault counts both units
        var text = "name: x\ntitle: \ud83d\ude00x\nfoo: 1\ntrigger:\n  type: manual\n";
        var result = FlowYamlReader.Read(text, VectorRegistry.Value);
        var error = Assert.Single(result.Errors);
        Assert.Equal((3, 1, "unknown_key"), (error.Line, error.Column, error.Code));
        var onTheLine = FlowYamlReader.Read("name: x\nvariables: [\ud83d\ude00, &x 1]\ntrigger:\n  type: manual\n", VectorRegistry.Value);
        var anchor = Assert.Single(onTheLine.Errors);
        Assert.Equal((2, 17, "yaml_unsupported"), (anchor.Line, anchor.Column, anchor.Code));
    }

    [Theory]
    [InlineData("")]
    [InlineData("# only a comment\n")]
    [InlineData("---\n---\n")]
    public void EmptyTextOrDocument_GivesNoFlowAndNoError(string text)
    {
        var result = FlowYamlReader.Read(text, VectorRegistry.Value);
        Assert.Empty(result.Flows);
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void LinesCountFromTheStartOfTheWholeText_WhicheverDocumentTheFaultIsIn()
    {
        var text = "name: first\ntrigger:\n  type: manual\n---\nname: second\nfoo: 1\ntrigger:\n  type: manual\n";
        var result = FlowYamlReader.Read(text, VectorRegistry.Value);
        Assert.Single(result.Flows);
        Assert.Equal("first", result.Flows[0].Name);
        var error = Assert.Single(result.Errors);
        Assert.Equal((6, 1, "unknown_key"), (error.Line, error.Column, error.Code));
    }

    [Fact]
    public void ATextOverTheLimit_IsTooLarge_AtLineOneColumnOne()
    {
        var result = FlowYamlReader.Read(new string('a', FlowYamlReader.MaxYamlBytes + 1), VectorRegistry.Value);
        var error = Assert.Single(result.Errors);
        Assert.Equal((1, 1, "too_large"), (error.Line, error.Column, error.Code));
    }

    // ---------------------------------------------------------------------------------------------------- property: random canonical definitions

    private static Func<double> Prng(uint seed)
    {
        var a = seed;
        return () =>
        {
            unchecked
            {
                a += 0x6d2b79f5u;
                var t = a;
                t = (uint)((int)(t ^ (t >> 15)) * (int)(t | 1));
                t ^= t + (uint)((int)(t ^ (t >> 7)) * (int)(t | 61));
                return (t ^ (t >> 14)) / 4294967296.0;
            }
        };
    }

    private static readonly string[] Words =
    [
        "plain", "yes", "No", "null", "~", "true", "007", "0x1F", "1e3", ".inf", "a: b", "x #y", "- dash", "[x]", "{y}", "", "  pad ", "line1\nline2", "tab\there",
        "quote\"d", "back\\slash", "\u00fcn\u00ef", "2026-12-24", "12:30:45", "a,b", "end:", "ends\n", "@at", "50%",
    ];

    private static readonly string[] Keys = ["a", "b c", "x:y", "1", "true", "k-1", "2", "Name", "\u00fc"];

    private static JsonObject Generate(uint seed)
    {
        var rnd = Prng(seed);
        T Pick<T>(IReadOnlyList<T> list) => list[(int)Math.Floor(rnd() * list.Count)];
        int Int(int lo, int hi) => lo + (int)Math.Floor(rnd() * (hi - lo + 1));
        JsonNode? Value(int depth = 0)
        {
            var kind = Int(0, depth > 1 ? 4 : 6);
            switch (kind)
            {
                case 0: return JsonValue.Create(Pick(Words));
                case 1: return JsonValue.Create(Int(-5, 100));
                case 2: return JsonValue.Create(rnd() < 0.5);
                case 3: return null;
                case 4: return JsonValue.Create(Pick(new[] { 1.5, 0.25, 1000000, 12345.678 }));
                case 5:
                {
                    var list = new JsonArray();
                    for (var i = Int(0, 3); i > 0; i--) list.Add(Value(depth + 1));
                    return list;
                }
                default:
                {
                    var o = new JsonObject();
                    for (var i = Int(0, 3); i > 0; i--) o[Pick(Keys)] = Value(depth + 1);
                    return o;
                }
            }
        }
        JsonObject Free()
        {
            var o = new JsonObject();
            for (var i = Int(1, 3); i > 0; i--) o[Pick(Keys)] = Value(1);
            return o;
        }
        var permissions = new List<string>();
        void Permit(string p) { if (!permissions.Contains(p)) permissions.Add(p); }

        JsonObject Trigger()
        {
            var which = Int(0, 2);
            var config = which switch
            {
                0 => rnd() < 0.5 ? new JsonObject() : new JsonObject { ["inputSchema"] = JsonNode.Parse("""{ "type": "object", "properties": { "n": { "type": "number" }, "label": { "type": "string", "enum": ["a", "b"] } } }""") },
                1 => rnd() < 0.5 ? new JsonObject { ["event"] = "store:order.created" } : new JsonObject { ["event"] = "store:*", ["filter"] = "data.total > 1" },
                _ => rnd() < 0.5 ? new JsonObject { ["cron"] = "0 * * * *" } : new JsonObject { ["cron"] = "*/5 1,2 * * *", ["timeZone"] = "Europe/Bucharest" },
            };
            return new JsonObject { ["id"] = "trigger", ["type"] = new[] { "trigger.manual", "trigger.event", "trigger.schedule" }[which], ["config"] = config };
        }

        var count = Int(1, 6);
        var ids = Enumerable.Range(1, count).Select(i => $"s{i}").ToList();
        var trigger = Trigger();
        var nodes = new JsonArray { trigger };
        if (rnd() < 0.4) trigger["name"] = Pick(Words.Where(w => w.Length > 0 && w.Length < 40 && !w.Contains('\n')).ToList());
        var kinds = new List<Func<JsonObject>>
        {
            () => new JsonObject { ["type"] = "control.set", ["config"] = new JsonObject { ["values"] = Free() } },
            () => new JsonObject { ["type"] = "control.if", ["config"] = new JsonObject { ["condition"] = "vars.n > 1" } },
            () => new JsonObject { ["type"] = "control.switch", ["config"] = new JsonObject { ["value"] = "trigger.data.kind", ["cases"] = new JsonArray([.. new[] { "a", "b", "c" }.Take(Int(1, 3)).Select(x => (JsonNode?)JsonValue.Create(x))]) } },
            () => new JsonObject { ["type"] = "control.wait", ["config"] = new JsonObject { ["duration"] = Pick(new[] { "5s", "1m", "1.5h" }) } },
            () =>
            {
                Permit("commands:execute");
                return new JsonObject { ["type"] = "action.command", ["config"] = new JsonObject { ["command"] = Pick(new[] { "echo hi", "echo {{ vars.x }}" }) } };
            },
            () =>
            {
                Permit("http:request");
                var config = new JsonObject { ["url"] = "https://example.com/x" };
                if (rnd() < 0.5)
                {
                    config["method"] = "POST";
                    config["headers"] = new JsonObject { ["X-A"] = "b" };
                    config["body"] = Pick(Words);
                    config["expectStatus"] = new JsonArray(200, "2xx");
                }
                return new JsonObject { ["type"] = "action.http", ["config"] = config };
            },
            () =>
            {
                Permit("events:publish");
                var config = new JsonObject { ["event"] = "app:thing" };
                if (rnd() < 0.5) config["data"] = Free();
                return new JsonObject { ["type"] = "action.publishEvent", ["config"] = config };
            },
            () =>
            {
                var config = new JsonObject { ["title"] = Pick(Words) is { Length: > 0 } t ? t : "t", ["message"] = "m" };
                if (rnd() < 0.5) { config["severity"] = "warning"; config["link"] = "/x"; }
                return new JsonObject { ["type"] = "action.notify", ["config"] = config };
            },
            () => new JsonObject { ["type"] = "control.end", ["config"] = rnd() < 0.5 ? new JsonObject() : new JsonObject { ["output"] = Free() } },
            () => new JsonObject { ["type"] = "control.fail", ["config"] = new JsonObject { ["message"] = Pick(Words) is { Length: > 0 } m ? m : "m" } },
        };
        var edges = new List<(string From, string To, string Port)>();
        if (rnd() < 0.85) edges.Add(("trigger", ids[0], "out"));
        for (var i = 0; i < ids.Count; i++)
        {
            var id = ids[i];
            var made = Pick(kinds)();
            var node = new JsonObject { ["id"] = id };
            foreach (var (k, v) in made.ToList()) { made.Remove(k); node[k] = v; }
            if (rnd() < 0.2) node["name"] = Pick(new[] { "Step", "\u00fc step", "a: b" });
            var later = ids.Skip(i + 1).ToList();
            string? Target() => rnd() < 0.8 && later.Count > 0 ? Pick(later) : null;
            var type = (string)node["type"]!;
            var cases = type == "control.switch" ? ((JsonArray)node["config"]!["cases"]!).Select(c => (string)c!).ToList() : [];
            var ports = type == "control.if" ? new List<string> { "true", "false" }
                : type == "control.switch" ? [.. cases.Select(c => $"case:{c}"), "default"]
                : type is "control.end" or "control.fail" ? new List<string>()
                : new List<string> { "out" };
            foreach (var port in ports)
                if (Target() is { } to) edges.Add((id, to, port));
            if (type is not ("control.end" or "control.fail"))
            {
                var roll = rnd();
                if (roll < 0.2 && later.Count > 0)
                {
                    edges.Add((id, Pick(later), "error"));
                    node["policy"] = new JsonObject { ["onError"] = "branch" };
                }
                else if (roll < 0.3) node["policy"] = new JsonObject { ["onError"] = Pick(new[] { "continue", "fail" }) };
                if (rnd() < 0.3)
                {
                    var policy = node["policy"] as JsonObject ?? new JsonObject();
                    policy["retries"] = Int(1, 3);
                    policy["retryDelay"] = Pick(new[] { "10s", "1m" });
                    policy["retryStrategy"] = Pick(new[] { "linear", "exponential" });
                    node["policy"] = policy;
                }
                if (rnd() < 0.2)
                {
                    var policy = node["policy"] as JsonObject ?? new JsonObject();
                    policy["timeout"] = Pick(new[] { "2m", "10s" });
                    node["policy"] = policy;
                }
            }
            if (rnd() < 0.3) node["position"] = new JsonObject { ["x"] = Int(0, 500), ["y"] = Int(0, 500) };
            nodes.Add(node);
        }
        if (rnd() < 0.3) trigger["position"] = new JsonObject { ["x"] = 0, ["y"] = 0 };
        var definition = new JsonObject
        {
            ["schema"] = 1,
            ["nodes"] = nodes,
            ["edges"] = new JsonArray([.. edges.Select((e, i) => (JsonNode?)new JsonObject { ["id"] = $"x{i}", ["from"] = e.From, ["to"] = e.To, ["port"] = e.Port })]),
        };
        if (permissions.Count > 0) definition["permissions"] = new JsonArray([.. permissions.Select(p => (JsonNode?)JsonValue.Create(p))]);
        if (rnd() < 0.3) definition["variables"] = Free();
        if (rnd() < 0.3)
        {
            var limits = new JsonObject { ["maxConcurrentRuns"] = Int(1, 5) };
            if (rnd() < 0.5) limits["overlap"] = "skip";
            if (rnd() < 0.5) limits["maxQueued"] = Int(1, 50);
            definition["limits"] = limits;
        }
        return definition;
    }

    [Fact]
    public void YamlRoundTrip_200RandomCanonicalDefinitions_ReadOfWriteEqualsTheDefinition_AndWriteOfReadOfWriteEqualsTheWrite()
    {
        var registry = new FlowStepRegistry();
        FlowBuiltInSteps.Register(registry, () => true);
        var allowAll = new FlowValidationContext(_ => true);
        var checkedCount = 0;
        for (uint seed = 1; seed <= 200; seed++)
        {
            var definition = FlowModel.Canonicalize(Generate(seed), registry);
            var issues = FlowValidator.Validate(definition, registry, allowAll).Where(i => i.Severity == "error").ToList();
            if (issues.Count > 0) throw new InvalidOperationException($"seed {seed} generated an invalid definition: {string.Join("; ", issues.Select(i => i.ToJson().ToJsonString()))}");
            var text = FlowYamlWriter.Write([new FlowYamlInput("gen", $"Generated {seed}", null, null, definition)], registry);
            var back = FlowYamlReader.Read(text, registry);
            if (back.Errors.Count > 0) throw new InvalidOperationException($"seed {seed}: {string.Join("; ", back.Errors.Select(e => $"{e.Line}:{e.Column} {e.Code} {e.Message}"))}\n{text}");
            Assert.True(FlowExpression.DeepEqual(definition, back.Flows[0].Definition), $"seed {seed}\n{text}\n{definition.ToJsonString()}\n{back.Flows[0].Definition.ToJsonString()}");
            Assert.Equal(text, FlowYamlWriter.Write(back.Flows.Select(f => new FlowYamlInput(f.Name, f.Title, f.Description, f.Enabled, f.Definition)), registry));
            checkedCount++;
        }
        Assert.Equal(200, checkedCount);
    }
}
