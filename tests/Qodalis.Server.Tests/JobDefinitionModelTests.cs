using System.Text.Json.Nodes;
using Qodalis.Server.Definitions;
using Qodalis.Server.Expressions;
using Qodalis.Server.Plugin.Jobs.Definitions;

namespace Qodalis.Server.Tests;

/// <summary>The job definition model: the shared vectors (validation, exact), then the tests ported from Node (jobs-definitions-yaml, jobs-params).</summary>
public class JobDefinitionModelTests
{
    internal const string File = "2026-12-24-jobs-definition-vectors.json";

    public static IEnumerable<object[]> Validate() => ListVectorCase.Rows(File, "validate");

    internal static RunKindContext Context(string? name) => name switch
    {
        "none" => new RunKindContext(),
        "deferred" => new RunKindContext(null, true),
        _ => new RunKindContext(new VectorActionRegistry((JsonArray)FlowVectors.Load(File)["flows"]!["steps"]!)),
    };

    private static string Key(string code, string field, string? severity) => $"{code} {field} {severity ?? "error"}";

    [Theory]
    [MemberData(nameof(Validate))]
    public void Vector_Validate(ListVectorCase row)
    {
        var c = row.Case;
        var issues = JobDefinitionModel.Validate(JobDefinitionModel.Canonicalize(c["definition"]!.DeepClone()), Context((string?)c["context"]));
        var expected = ((JsonArray)c["issues"]!).Select(i => Key((string)i!["code"]!, (string)i["field"]!, (string?)i["severity"])).OrderBy(s => s, StringComparer.Ordinal).ToList();
        Assert.Equal(expected, issues.Select(i => Key(i.Code, i.Field, i.Severity)).OrderBy(s => s, StringComparer.Ordinal).ToList());
    }

    // ------------------------------------------------------------------ ported: jobs-definitions-yaml.test.ts, "validation"

    private static readonly JsonObject Ok = (JsonObject)JsonNode.Parse("""{"name":"a","run":{"type":"command","commands":["echo"]}}""")!;

    private static JsonObject With(string json)
    {
        var o = (JsonObject)Ok.DeepClone();
        foreach (var (k, v) in (JsonObject)JsonNode.Parse(json)!) o[k] = v?.DeepClone();
        return o;
    }

    private static List<string> Codes(JsonObject d, RunKindContext? context = null) => [.. JobDefinitionModel.Validate(d, context).Select(i => $"{i.Code}:{i.Field}")];

    [Fact]
    public void Validation_IntervalAtLeast10s_TimeoutAtMost24h_RetryBounds_Overlap_Tags()
    {
        Assert.Equal(["invalid_field:interval"], Codes(With("""{"interval":"9s"}""")));
        Assert.Empty(Codes(With("""{"interval":"10s"}""")));
        Assert.Equal(["invalid_field:timeout"], Codes(With("""{"timeout":"25h"}""")));
        Assert.Empty(Codes(With("""{"timeout":"1d"}""")));
        Assert.Equal(["invalid_field:retry.times", "invalid_field:retry.delay", "invalid_field:retry.strategy"], Codes(With("""{"retry":{"times":11,"delay":"x","strategy":"wild"}}""")));
        Assert.Equal(["invalid_field:overlap"], Codes(With("""{"overlap":"maybe"}""")));
        Assert.Equal(["invalid_field:tags"], Codes(With("""{"tags":"a"}""")));
    }

    [Fact]
    public void Validation_ScheduleIntervalAndOnEventAreExclusive_AFilterNeedsOnEventAndTheFlowsPlugin()
    {
        var flows = Context("flows");
        Assert.Equal(["invalid_field:onEvent"], Codes(With("""{"schedule":"* * * * *","onEvent":"job:failed"}"""), new RunKindContext()));
        Assert.Equal(["invalid_field:filter"], Codes(With("""{"filter":"x"}"""), new RunKindContext()));
        Assert.Equal(["flows_required:filter"], Codes(With("""{"onEvent":"job:failed","filter":"data.jobId == \"x\""}"""), new RunKindContext()));
        Assert.Empty(Codes(With("""{"onEvent":"job:failed","filter":"data.jobId == \"x\""}"""), new RunKindContext(null, true)));
        Assert.Equal(["invalid_expression:filter"], Codes(With("""{"onEvent":"job:failed","filter":"f(("}"""), flows));
        Assert.Empty(Codes(With("""{"onEvent":"user:*"}"""), new RunKindContext()));
        Assert.Equal(["invalid_field:onEvent"], Codes(With("""{"onEvent":"bad event"}"""), new RunKindContext()));
    }

    // ------------------------------------------------------------------ ported: jobs-params.test.ts, "definition rules for params and templates"

    private static readonly JsonObject Base = (JsonObject)JsonNode.Parse("""{"name":"a","permissions":["commands:execute"],"run":{"type":"command","commands":["echo x"]}}""")!;

    private static List<string> Fields(JsonObject definition) => [.. JobDefinitionModel.Validate(JobDefinitionModel.Canonicalize(definition), new RunKindContext()).Select(e => e.Field)];

    private static JsonObject Merge(string json)
    {
        var o = (JsonObject)Base.DeepClone();
        foreach (var (k, v) in (JsonObject)JsonNode.Parse(json)!) o[k] = v?.DeepClone();
        return o;
    }

    [Fact]
    public void Params_AreValidatedLikeTheSharedList_ARequiredParameterWithoutADefaultIsAnIssueOnAScheduledIntervalOrEventJob()
    {
        Assert.Equal(["params.0.name"], Fields(Merge("""{"params":[{"name":"Bad","type":"string"}]}""")));
        const string required = """{"name":"n","type":"string","required":true}""";
        Assert.Empty(Fields(Merge($$"""{"params":[{{required}}]}""")));
        Assert.Equal(["params.0.required"], Fields(Merge($$"""{"interval":"1m","params":[{{required}}]}""")));
        Assert.Equal(["params.0.required"], Fields(Merge($$"""{"schedule":"* * * * *","params":[{{required}}]}""")));
        Assert.Equal(["params.0.required"], Fields(Merge($$"""{"onEvent":"user:*","params":[{{required}}]}""")));
        Assert.Empty(Fields(Merge("""{"interval":"1m","params":[{"name":"n","type":"string","required":true,"default":"x"}]}""")));
    }

    private static List<string> Check(string run, string extra = "{}")
    {
        var d = Merge(extra);
        d["run"] = JsonNode.Parse(run);
        return [.. JobDefinitionModel.Validate(JobDefinitionModel.Canonicalize(d), new RunKindContext()).Select(e => $"{e.Code} {e.Field}")];
    }

    [Fact]
    public void Templates_AWrongOneIsAnIssue_UnknownRootsAreIssues_EventOnlyOnAnOnEventJob_SecretsNeedTheFlowsPlugin()
    {
        Assert.Empty(Check("""{"type":"command","commands":["echo {{ job.name }} {{ run.id }} {{ params.x }}"]}"""));
        Assert.Equal(["invalid_expression run.commands.0"], Check("""{"type":"command","commands":["echo {{ "]}"""));
        Assert.Equal(["invalid_expression run.commands.0"], Check("""{"type":"command","commands":["echo {{ vars.x }}"]}"""));
        Assert.Equal(["invalid_expression run.commands.0"], Check("""{"type":"command","commands":["echo {{ event.data.a }}"]}"""));
        Assert.Empty(Check("""{"type":"command","commands":["echo {{ event.data.a }}"]}""", """{"onEvent":"user:*"}"""));
        Assert.Equal(["flows_required run.commands.0"], Check("""{"type":"command","commands":["echo {{ secrets.k }}"]}"""));
    }

    // ------------------------------------------------------------------ the rest of the model

    [Fact]
    public void Canonicalize_DropsWhatIsEmpty_ListsASingleExpectStatus_KeepsUnknownKeys()
    {
        var raw = JsonNode.Parse("""
            {"name":"j","title":"","description":null,"tags":[],"unknown":1,"permissions":[],
             "run":{"type":"http","url":"https://x.test","expectStatus":"2xx","headers":{},"body":"","with":{}},
             "retry":{"times":null,"delay":""},"params":[{"name":"p","type":"string","title":"","required":false}]}
            """);
        var canonical = JobDefinitionModel.Canonicalize(raw);
        Assert.Equal("""{"name":"j","unknown":1,"run":{"type":"http","url":"https://x.test","expectStatus":["2xx"]},"params":[{"name":"p","type":"string"}]}""", FlowExpression.CompactJson(canonical));
    }

    [Fact]
    public void Canonicalize_KeepsAnEmptyCommandsListOfTheRun_AndDoesNotShareWithItsInput()
    {
        var raw = (JsonObject)JsonNode.Parse("""{"name":"j","run":{"type":"command","commands":[]}}""")!;
        var canonical = JobDefinitionModel.Canonicalize(raw);
        Assert.Equal("""{"name":"j","run":{"type":"command","commands":[]}}""", FlowExpression.CompactJson(canonical));
        canonical["run"]!["type"] = "http";
        Assert.Equal("command", (string)raw["run"]!["type"]!);
        Assert.Empty(JobDefinitionModel.Canonicalize(JsonValue.Create("x")));
    }

    [Theory]
    [InlineData("* * * * *", true)]
    [InlineData("0 0 * * 0", true)]
    [InlineData("*/15 9-17 * * 1-5", true)]
    [InlineData("0,30 * 1 1 7", true)]
    [InlineData("5/10 * * * *", true)]
    [InlineData("* * * *", false)]
    [InlineData("61 * * * *", false)]
    [InlineData("*/0 * * * *", false)]
    [InlineData("5-1 * * * *", false)]
    [InlineData("a * * * *", false)]
    [InlineData("* * 0 * *", false)]
    public void CronProblem_FiveFieldsOfDigitsAndStarSlashCommaDashWithinRange(string cron, bool ok) => Assert.Equal(ok, JobDefinitionModel.CronProblem(cron) == null);

    [Theory]
    [InlineData("30s", 30_000)]
    [InlineData("5m", 300_000)]
    [InlineData("2h", 7_200_000)]
    [InlineData("1d", 86_400_000)]
    public void ParseIntervalMs_UnitsSMHD(string text, double ms) => Assert.Equal(ms, JobDefinitionModel.ParseIntervalMs(text));

    [Theory]
    [InlineData("0s")]
    [InlineData("5")]
    [InlineData("5w")]
    [InlineData("-5s")]
    [InlineData("5s\n")]
    [InlineData("")]
    public void ParseIntervalMs_NotAnIntervalIsNull(string text) => Assert.Null(JobDefinitionModel.ParseIntervalMs(text));

    [Fact]
    public void ExpressionRoots_EveryNameAnExpressionReads_InTheOrderMet()
    {
        var roots = FlowExpression.ExpressionRoots(FlowExpression.Parse("a.b == c[d] && !e || (f ? len(g) : [h, 1]) > -i"));
        Assert.Equal(["a", "c", "d", "e", "f", "g", "h", "i"], roots.ToList());
        Assert.Empty(FlowExpression.ExpressionRoots(FlowExpression.Parse("1 + 2")));
    }

    [Fact]
    public void KindOf_JobIdOf_NameOfJobId()
    {
        Assert.Equal("http", JobDefinitionModel.KindOf((JsonObject)JsonNode.Parse("""{"run":{"type":"http"}}""")!));
        Assert.Equal("command", JobDefinitionModel.KindOf(new JsonObject()));
        Assert.Equal("def:x", JobDefinitionModel.JobIdOf("x"));
        Assert.Equal("x", JobDefinitionModel.NameOfJobId("def:x"));
        Assert.Equal("x", JobDefinitionModel.NameOfJobId("x"));
    }

    [Theory]
    [InlineData("""{"name":"j","tags":["a","A"],"run":{"type":"command","commands":["x"]}}""", "")]
    [InlineData("""{"name":"j","tags":["a,b"],"run":{"type":"command","commands":["x"]}}""", "invalid_field:tags")]
    [InlineData("""{"name":"j","tags":[""," "],"run":{"type":"command","commands":["x"]}}""", "invalid_field:tags")]
    [InlineData("""{"name":"j","timeZone":5,"schedule":"* * * * *","run":{"type":"command","commands":["x"]}}""", "invalid_field:timeZone")]
    [InlineData("""{"name":"j","overlap":["skip"],"run":{"type":"command","commands":["x"]}}""", "")]
    public void Validate_EdgesOfTheJavaScriptRules_OnTheRawDefinition(string json, string expected) =>
        Assert.Equal(expected.Length == 0 ? [] : [expected], Codes((JsonObject)JsonNode.Parse(json)!, new RunKindContext()));
}
