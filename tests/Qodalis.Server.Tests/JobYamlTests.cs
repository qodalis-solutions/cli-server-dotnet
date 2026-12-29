using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using Qodalis.Server.Definitions;
using Qodalis.Server.Expressions;
using Qodalis.Server.Plugin.Jobs.Definitions;

namespace Qodalis.Server.Tests;

/// <summary>The jobs YAML reader and writer: the shared vectors (read, write, the example files), then the tests ported from Node's jobs-definitions-yaml and jobs-params.</summary>
public class JobYamlTests
{
    private const string File = JobDefinitionModelTests.File;

    public static IEnumerable<object[]> Reads() => ListVectorCase.Rows(File, "read");

    public static IEnumerable<object[]> Writes() => ListVectorCase.Rows(File, "write");

    public static IEnumerable<object[]> ExampleFiles() => ((JsonArray)FlowVectors.Load(File)["examples"]!).Select(e => new object[] { (string)e!["file"]! });

    private static RunKindContext Flows => JobDefinitionModelTests.Context("flows");

    private static string Err(YamlProblem e) => $"{e.Line}:{e.Column} {e.Code}";

    private static bool Same(JsonNode? expected, JsonNode? actual) => FlowExpression.DeepEqual(expected, actual);

    [Theory]
    [MemberData(nameof(Reads))]
    public void Vector_Read(ListVectorCase row)
    {
        var c = row.Case;
        var result = JobYaml.Read((string)c["yaml"]!, JobDefinitionModelTests.Context((string?)c["context"]));
        if (c["errors"] is JsonArray errors)
        {
            Assert.Equal(errors.Select(e => $"{(int)e!["line"]!}:{(int)e["column"]!} {(string)e["code"]!}").OrderBy(s => s, StringComparer.Ordinal), result.Errors.Select(Err).OrderBy(s => s, StringComparer.Ordinal));
            Assert.Empty(result.Jobs);
        }
        else
        {
            Assert.Empty(result.Errors);
            var expected = (JsonArray)c["definitions"]!;
            Assert.Equal(expected.Count, result.Jobs.Count);
            for (var i = 0; i < expected.Count; i++)
                Assert.True(Same(expected[i], result.Jobs[i].Definition), $"expected {FlowExpression.CompactJson(expected[i])} but got {FlowExpression.CompactJson(result.Jobs[i].Definition)}");
        }
    }

    [Theory]
    [MemberData(nameof(Writes))]
    public void Vector_WriteByteForByte_AndReadBack(ListVectorCase row)
    {
        var c = row.Case;
        var definitions = ((JsonArray)c["definitions"]!).Select(d => (JsonObject)d!.DeepClone()).ToList();
        Assert.Equal((string)c["yaml"]!, JobYaml.Write(definitions));
        var back = JobYaml.Read((string)c["yaml"]!, Flows);
        Assert.Empty(back.Errors);
        Assert.Equal(definitions.Count, back.Jobs.Count);
        for (var i = 0; i < definitions.Count; i++) Assert.True(Same(definitions[i], back.Jobs[i].Definition));
    }

    [Theory]
    [MemberData(nameof(ExampleFiles))]
    public void Vector_Example(string file)
    {
        var c = ((JsonArray)FlowVectors.Load(File)["examples"]!).OfType<JsonObject>().Single(e => (string)e["file"]! == file);
        var result = JobYaml.Read((string)c["yaml"]!, JobDefinitionModelTests.Context((string?)c["context"]));
        Assert.Empty(result.Errors);
        Assert.True(Same(c["definition"], result.Jobs[0].Definition));
        Assert.Equal((string)c["writes"]!, JobYaml.Write([result.Jobs[0].Definition]));
        Assert.True(Same(c["definition"], JobYaml.Read((string)c["writes"]!, Flows).Jobs[0].Definition));
        // The file of the examples folder is the one in the vectors, byte for byte
        Assert.Equal((string)c["yaml"]!, ExampleText(file));
    }

    // ------------------------------------------------------------------ ported: jobs-definitions-yaml.test.ts

    private static string ExampleText(string file)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream($"flows-vectors.examples.{file}") ?? throw new FileNotFoundException(file);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static readonly string[] Files = ["daily-hello.job.yaml", "greet.job.yaml", "pack-order.job.yaml", "ping-site.job.yaml", "prune-flow-runs.job.yaml"];

    public static IEnumerable<object[]> FileNames() => Files.Select(f => new object[] { f });

    [Fact]
    public void TheExampleJobFiles_ThereAreFive()
    {
        var embedded = Assembly.GetExecutingAssembly().GetManifestResourceNames().Where(n => n.StartsWith("flows-vectors.examples.") && n.EndsWith(".job.yaml")).Select(n => n["flows-vectors.examples.".Length..]);
        Assert.Equal(Files, embedded.OrderBy(n => n, StringComparer.Ordinal));
    }

    [Theory]
    [MemberData(nameof(FileNames))]
    public void TheExampleJobFiles_ReadWithoutProblemsAndItsWriteIsStable_ReadWriteReadWrite(string file)
    {
        var first = JobYaml.Read(ExampleText(file), Flows);
        Assert.Empty(first.Errors);
        Assert.Single(first.Jobs);
        var written = JobYaml.Write([first.Jobs[0].Definition]);
        var second = JobYaml.Read(written, Flows);
        Assert.Empty(second.Errors);
        Assert.True(Same(first.Jobs[0].Definition, second.Jobs[0].Definition));
        Assert.Equal(written, JobYaml.Write([second.Jobs[0].Definition]));
    }

    private static JsonObject Obj(string json) => (JsonObject)JsonNode.Parse(json)!;

    [Fact]
    public void TheExampleJobFiles_PruneFlowRunsReadsIntoTheDefinitionOfSection17()
    {
        var job = JobYaml.Read(ExampleText("prune-flow-runs.job.yaml")).Jobs[0].Definition;
        Assert.True(Same(Obj("""
            {"name":"prune-flow-runs","title":"Prune old flow runs","description":"Keeps a month of flow runs.","schedule":"0 3 * * *","timeZone":"Europe/Bucharest",
             "permissions":["commands:execute","flows:admin"],"run":{"type":"command","commands":["flows runs prune --older 30d --yes"]},
             "retry":{"times":2,"delay":"1m","strategy":"exponential"},"timeout":"10m","notifyOnFailure":true,"group":"maintenance","tags":["flows"]}
            """), job), FlowExpression.CompactJson(job));
    }

    [Fact]
    public void TheExampleJobFiles_PingSiteAndDailyHelloReadTheirKinds()
    {
        var ping = JobYaml.Read(ExampleText("ping-site.job.yaml")).Jobs[0].Definition;
        Assert.Equal("15m", (string)ping["interval"]!);
        Assert.Equal("""["http:request"]""", FlowExpression.CompactJson(ping["permissions"]));
        Assert.Equal("""{"type":"http","url":"https://cli.qodalis.com/","expectStatus":["2xx"]}""", FlowExpression.CompactJson(ping["run"]));
        Assert.Equal(("30s", true), ((string)ping["timeout"]!, (bool)ping["notifyOnFailure"]!));
        var hello = JobYaml.Read(ExampleText("daily-hello.job.yaml"), Flows).Jobs[0].Definition;
        Assert.Equal("0 9 * * *", (string)hello["schedule"]!);
        Assert.Equal("""["flows:run"]""", FlowExpression.CompactJson(hello["permissions"]));
        Assert.Equal("""{"type":"flow","flow":"hello","input":{"name":"the daily job"}}""", FlowExpression.CompactJson(hello["run"]));
        Assert.Equal("demo", (string)hello["group"]!);
    }

    [Fact]
    public void TheWriter_WritesTheKeysInTheOrderOfSection17_InSnakeCase_ByteForByte()
    {
        var yaml = JobYaml.Write([Obj("""
            {"tags":["a"],"group":"g","notifyOnFailure":true,"overlap":"queue","timeout":"10m","retry":{"strategy":"fixed","times":1,"delay":"5s"},
             "run":{"continueOnError":true,"commands":["echo a","echo b"],"type":"command"},"permissions":["commands:execute"],"timeZone":"Europe/Bucharest",
             "schedule":"0 3 * * *","enabled":false,"description":"D","title":"T","name":"x"}
            """)]);
        Assert.Equal("""
            name: x
            title: T
            description: D
            enabled: false
            schedule: 0 3 * * *
            time_zone: Europe/Bucharest
            permissions: [commands:execute]
            run:
              type: command
              commands: [echo a, echo b]
              continue_on_error: true
            retry:
              times: 1
              delay: 5s
              strategy: fixed
            timeout: 10m
            overlap: queue
            notify_on_failure: true
            group: g
            tags: [a]

            """.Replace("\r\n", "\n"), yaml);
    }

    [Fact]
    public void TheWriter_AnHttpJobKeepsHeadersAndBodyKeysAsWritten_AStepTypeKeepsItsSettingsUnderWith()
    {
        var yaml = JobYaml.Write([
            Obj("""{"name":"h","permissions":["http:request"],"run":{"type":"http","url":"https://example.com/x","method":"POST","headers":{"X-Api-Key":"k","accept":"a/b"},"body":"{\"a\":1}","expectStatus":[200,"3xx"]}}"""),
            Obj("""{"name":"m","permissions":["messaging:send"],"run":{"type":"messaging.send","with":{"channel":"email","to":"a@b.c","replyTo":"x@y.z"}}}"""),
        ]);
        Assert.Equal("""
            name: h
            permissions: [http:request]
            run:
              type: http
              method: POST
              url: https://example.com/x
              headers:
                X-Api-Key: k
                accept: a/b
              body: "{\"a\":1}"
              expect_status: [200, 3xx]
            ---
            name: m
            permissions: [messaging:send]
            run:
              type: messaging.send
              with:
                channel: email
                to: a@b.c
                replyTo: x@y.z

            """.Replace("\r\n", "\n"), yaml);
        var back = JobYaml.Read(yaml, Flows);
        Assert.Empty(back.Errors);
        Assert.Equal(["http", "messaging.send"], back.Jobs.Select(j => (string)j.Definition["run"]!["type"]!));
        Assert.Equal("""{"channel":"email","to":"a@b.c","replyTo":"x@y.z"}""", FlowExpression.CompactJson(back.Jobs[1].Definition["run"]!["with"]));
        Assert.Equal("""[200,"3xx"]""", FlowExpression.CompactJson(back.Jobs[0].Definition["run"]!["expectStatus"]));
    }

    [Fact]
    public void TheWriter_MultiLineTextBecomesALiteralBlockAndReadsBack()
    {
        var yaml = JobYaml.Write([Obj("""{"name":"b","permissions":["http:request"],"run":{"type":"http","url":"https://example.com","method":"POST","body":"line one\nline two"}}""")]);
        Assert.Contains("body: |-\n    line one\n    line two", yaml);
        Assert.Equal("line one\nline two", (string)JobYaml.Read(yaml).Jobs[0].Definition["run"]!["body"]!);
    }

    [Fact]
    public void TheWriter_JsonTextIsReadLikeYaml_AJobJsonFile()
    {
        var read = JobYaml.Read("""{"name":"j","interval":"30s","run":{"type":"command","commands":["echo x"]},"notify_on_failure":true}""");
        Assert.Empty(read.Errors);
        Assert.True(Same(Obj("""{"name":"j","interval":"30s","run":{"type":"command","commands":["echo x"]},"notifyOnFailure":true}"""), read.Jobs[0].Definition));
    }

    // The reader's errors with line and column

    private static List<string> Errors(string text, RunKindContext? context = null) => [.. JobYaml.Read(text, context).Errors.Select(Err)];

    [Fact]
    public void TheReader_AnUnknownKeyIsUnknownKeyAtTheKey()
    {
        Assert.Equal(["5:1 unknown_key"], Errors("name: a\nrun:\n  type: command\n  commands: [echo]\nschedlue: \"* * * * *\"\n"));
        Assert.Equal(["5:3 unknown_key"], Errors("name: a\nrun:\n  type: command\n  commands: [echo]\n  url: x\n"));
        Assert.Equal(["6:3 unknown_key"], Errors("name: a\nrun:\n  type: command\n  commands: [echo]\nretry:\n  count: 2\n"));
    }

    [Fact]
    public void TheReader_ABadCronIntervalAndTimeZonePointAtTheirValues()
    {
        string Base(string when) => $"name: a\n{when}\nrun:\n  type: command\n  commands: [echo]\n";
        Assert.Equal(["2:11 invalid_field"], Errors(Base("schedule: \"61 * * * *\"")));
        Assert.Equal(["2:11 invalid_field"], Errors(Base("interval: 5s")));
        Assert.Equal(["3:12 invalid_field"], Errors(Base("schedule: \"* * * * *\"\ntime_zone: Mars/Base")));
        Assert.Equal(["3:11 invalid_field"], Errors(Base("schedule: \"* * * * *\"\ninterval: 1m")));
    }

    [Fact]
    public void TheReader_AWrongTypeAMissingRunABadName()
    {
        Assert.Equal(["2:10 invalid_field"], Errors("name: a\nenabled: yes\nrun:\n  type: command\n  commands: [echo]\n"));
        Assert.Equal(["1:1 missing_field"], Errors("name: a\n"));
        Assert.Equal(["1:7 invalid_field"], Errors("name: Not Valid\nrun:\n  type: command\n  commands: [echo]\n"));
        Assert.Equal(["1:1 missing_field"], Errors("run:\n  type: command\n  commands: [echo]\n"));
    }

    [Fact]
    public void TheReader_HttpAndFlowKindsNeedTheirPermission_AStepTypeNeedsFlowsAndItsPermissions()
    {
        Assert.Equal(["1:1 missing_field"], Errors("name: a\nrun:\n  type: http\n  url: https://x.test\n"));
        Assert.Equal(["1:1 missing_field"], Errors("name: a\nrun:\n  type: flow\n  flow: hello\n", Flows));
        Assert.Equal(["1:1 missing_field"], Errors("name: a\nrun:\n  type: messaging.send\n", Flows));
        var noFlows = JobYaml.Read("name: a\npermissions: [flows:run]\nrun:\n  type: flow\n  flow: hello\n");
        var error = Assert.Single(noFlows.Errors);
        Assert.Equal(("flows_required", 4, 9), (error.Code, error.Line, error.Column));
        Assert.Equal(["4:9 invalid_field"], Errors("name: a\npermissions: [x]\nrun:\n  type: control.if\n", Flows));
    }

    [Fact]
    public void TheReader_SyntaxFaults_ATabAnAliasAnAnchorADuplicateKeyATextThatIsNotAMap()
    {
        Assert.Equal("yaml_syntax", JobYaml.Read("name: a\nrun: [\n").Errors[0].Code);
        Assert.Equal(["2:1 yaml_duplicate_key"], Errors("name: a\nname: b\nrun: {type: command, commands: [x]}\n"));
        Assert.Equal(["1:7 yaml_unsupported"], Errors("name: &x a\nrun: {type: command, commands: [x]}\n"));
        Assert.Contains(Errors("name: a\nrun: *x\n"), e => e.Contains("yaml_"));
        Assert.Equal(["1:1 invalid_type"], Errors("- a\n- b\n"));
    }

    [Fact]
    public void TheReader_SeveralJobsInOneText_AFaultInOneLeavesTheOthersRead()
    {
        var read = JobYaml.Read("name: ok\nrun: {type: command, commands: [echo]}\n---\nname: bad\n---\nname: ok2\nrun: {type: command, commands: [echo]}\n");
        Assert.Equal(["ok", "ok2"], read.Jobs.Select(j => j.Name));
        Assert.Equal(["4:missing_field"], read.Errors.Select(e => $"{e.Line}:{e.Code}"));
        Assert.Equal([1, 6], read.Jobs.Select(j => j.Line));
    }

    [Fact]
    public void TheReader_ATextOver256KBIsTooLarge()
    {
        var read = JobYaml.Read($"name: a\n# {new string('x', 256 * 1024)}\n");
        Assert.Equal(("too_large", 1, 1), (read.Errors[0].Code, read.Errors[0].Line, read.Errors[0].Column));
    }

    // ------------------------------------------------------------------ ported: jobs-params.test.ts, "YAML"

    [Fact]
    public void Params_AreWrittenAfterPermissionsAndReadBack_TheFileJobOfTheSpec()
    {
        const string yaml = "name: greet\npermissions: [commands:execute]\nparams:\n  - name: name\n    title: Name\n    type: string\n    default: world\nrun:\n  type: command\n  commands:\n    - echo Hello, {{ params.name }}\n";
        var checkedYaml = JobYaml.Read(yaml);
        Assert.Empty(checkedYaml.Errors);
        Assert.Equal("""[{"name":"name","title":"Name","type":"string","default":"world"}]""", FlowExpression.CompactJson(checkedYaml.Jobs[0].Definition["params"]));
        // The writer's canonical form: a plain scalar with {{ }} is quoted, the commands are a flow list
        Assert.Equal("name: greet\npermissions: [commands:execute]\nparams:\n  - name: name\n    title: Name\n    type: string\n    default: world\nrun:\n  type: command\n  commands: [\"echo Hello, {{ params.name }}\"]\n",
            JobYaml.Write([checkedYaml.Jobs[0].Definition]));
    }

    // ------------------------------------------------------------------ the rest

    [Fact]
    public void TheSnakeAndCamelNames_AreTheSharedOnes()
    {
        Assert.Equal("notify_on_failure", YamlNames.CamelToSnake("notifyOnFailure"));
        Assert.Equal("timeZone", YamlNames.SnakeToCamel("time_zone"));
        Assert.Equal("expectStatus", YamlNames.SnakeToCamel("expect_status"));
    }

    [Fact]
    public void TheWriter_AKeyOfARunTheOrderDoesNotKnowIsKeptAfterTheKnownOnes_AnEmptyRetryIsLeftOut()
    {
        var yaml = JobYaml.Write([new JsonObject { ["name"] = "x", ["run"] = Obj("""{"zeta":1,"type":"command","alpha":2,"commands":["a"]}"""), ["retry"] = new JsonObject() }]);
        Assert.Equal("name: x\nrun:\n  type: command\n  commands: [a]\n  alpha: 2\n  zeta: 1\n", yaml);
    }
}
