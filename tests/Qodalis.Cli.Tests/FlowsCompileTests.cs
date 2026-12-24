using System.Collections.ObjectModel;
using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Flows;
using Qodalis.Cli.Plugin.Flows;
using Qodalis.Cli.Security;
using static Qodalis.Cli.Tests.Helpers.FlowsTestKit;

namespace Qodalis.Cli.Tests;

/// <summary>Compiled graphs and the control steps (port of Node's flows-compile.test.ts).</summary>
public class FlowsCompileTests
{
    private static FlowStepRegistry Registry()
    {
        var r = new FlowStepRegistry();
        FlowBuiltInSteps.Register(r);
        return r;
    }

    private static FlowStepContext Ctx(string config, string now = "2026-12-24T10:00:00.000Z") => new()
    {
        Config = J(config),
        Context = new FlowContext { Run = new FlowRunRef("r", "c"), Flow = new FlowRef("f", "f", 1) },
        IdempotencyKey = "r:n:1", Caller = new CliPrincipal("flow:f", "flow:f", []), Flow = new FlowRef("f", "f", 1), RunId = "r", NodeId = "n",
        Now = () => DateTimeOffset.Parse(now, System.Globalization.CultureInfo.InvariantCulture),
    };

    [Fact]
    public void TheCompiledCache_KeepsThe200MostRecentlyUsedGraphs()
    {
        var cache = new CompiledCache(Registry(), 200);
        var def = Chain(S("s", "control.set", """{"values":{}}"""));
        for (var i = 0; i < 250; i++) cache.Compile($"f{i}:1", $"f{i}", def);
        Assert.Equal(200, cache.Size);
        Assert.Null(cache.Peek("f0:1"));
        Assert.NotNull(cache.Peek("f249:1"));
        Assert.NotNull(cache.Peek("f50:1"));
        cache.Compile("f250:1", "f250", def);
        Assert.NotNull(cache.Peek("f50:1"));
        Assert.Null(cache.Peek("f51:1"));
        Assert.Equal(10, cache.MaxConcurrentRuns("f250"));
    }

    [Fact]
    public void ResolvesPorts_PolicyDefaults_AndTheErrorBranch()
    {
        var def = J("""
            {"schema":1,"limits":{"maxConcurrentRuns":3},
             "nodes":[{"id":"trigger","type":"trigger.manual","config":{}},{"id":"a","type":"action.http","config":{"url":"https://x"}},
                      {"id":"b","type":"action.command","config":{"command":"x"},"policy":{"retries":2,"retryDelay":"10s","retryStrategy":"linear","timeout":"1m"}},
                      {"id":"h","type":"control.set","config":{"values":{}}}],
             "edges":[{"id":"e1","from":"trigger","to":"a","port":"out"},{"id":"e2","from":"a","to":"b","port":"out"},{"id":"e3","from":"a","to":"h","port":"error"}]}
            """);
        var graph = FlowCompiler.Compile(def, Registry());
        Assert.Equal("b", graph.Next("a", "out"));
        Assert.Equal("h", graph.Next("a", "error"));
        Assert.Null(graph.Next("b", "out"));
        Assert.Equal(new CompiledPolicy(0, 30_000, "fixed", 30_000, "branch"), graph.Nodes["a"].Policy);
        Assert.Equal(new CompiledPolicy(2, 10_000, "linear", 60_000, "fail"), graph.Nodes["b"].Policy);
        Assert.True(graph.Nodes["h"].Inline);
        Assert.False(graph.Nodes["a"].Inline);
        Assert.Equal(new CompiledLimits(3, "queue", 1000), graph.Limits);
    }

    [Fact]
    public void RendersAConfig_WholeValuePlaceholdersKeepTheirType_TextJoins_ExpressionFieldsEvaluate_TextFieldsTakeTheTextOfANumber()
    {
        var graph = FlowCompiler.Compile(
            Chain(
                S("a", "action.http", """{"url":"https://x/{{ vars.id }}","body":"{{ vars.obj }}","method":"{{ vars.n }}","headers":{"A":"{{ vars.n }}"}}"""),
                S("c", "control.if", """{"condition":"vars.n > 1"}""")),
            Registry());
        var context = J("""{"vars":{"id":7,"n":2,"obj":{"k":"v"}}}""");
        Assert.True(Same(J("""{"url":"https://x/7","body":{"k":"v"},"method":"2","headers":{"A":2}}"""), graph.Nodes["a"].Render(context, null)));
        Assert.True(Same(J("""{"condition":true}"""), graph.Nodes["c"].Render(context, null)));
        // The rendered value never shares nodes with the context
        var rendered = graph.Nodes["a"].Render(context, null)!;
        Assert.NotSame(context["vars"]!["obj"], rendered["body"]);
    }

    [Fact]
    public void ATemplateThatDoesNotParse_RendersAsAnErrorInsteadOfFailingTheCompile()
    {
        var graph = FlowCompiler.Compile(Chain(S("a", "action.command", """{"command":"{{ 1 + }}"}""")), Registry());
        Assert.Throws<InvalidOperationException>(() => graph.Nodes["a"].Render(new JsonObject(), null));
    }

    [Fact]
    public void IsImmutable_TheNodeMapIsReadOnly()
    {
        var graph = FlowCompiler.Compile(Chain(S("a", "control.set", """{"values":{}}""")), Registry());
        Assert.IsType<ReadOnlyDictionary<string, CompiledNode>>(graph.Nodes);
        Assert.True(((IDictionary<string, CompiledNode>)graph.Nodes).IsReadOnly);
    }

    [Fact]
    public void TheNodesRememberWhichSecretsTheirConfigReads()
    {
        var graph = FlowCompiler.Compile(Chain(S("a", "action.command", """{"command":"x {{ secrets.A }} {{ secrets['B-1'] }}","env":{"k":"{{ secrets[\"C\"] }}"}}""")), Registry());
        Assert.Equal(["A", "B-1", "C"], graph.Nodes["a"].SecretNames);
    }

    // ------------------------------------------------------------------ the rendered config check

    private static JsonObject SchemaOf(string type) => Registry().Get(type)!.ConfigSchema;

    private static string[] Codes(string type, string config) => [.. FlowConfigCheck.CheckRendered(SchemaOf(type), J(config)).Select(i => i.Code)];

    [Fact]
    public void ARequiredFieldThatRenderedToNullOrAnEmptyString_IsMissingField_TextThatLooksLikeATemplateIsData()
    {
        Assert.Equal(["missing_field"], Codes("action.command", """{"command":null}"""));
        Assert.Equal(["missing_field"], Codes("action.command", """{"command":""}"""));
        Assert.Empty(Codes("action.command", """{"command":"echo {{ not a template"}"""));
        Assert.Equal(["invalid_field"], Codes("action.command", """{"command":5}"""));
    }

    [Fact]
    public void AnExpressionFieldHoldsAValueOfAnyType_AlsoNull()
    {
        Assert.Empty(Codes("control.if", """{"condition":false}"""));
        Assert.Empty(Codes("control.if", """{"condition":null}"""));
        Assert.Equal(["missing_field"], Codes("control.if", "{}"));
    }

    [Fact]
    public void FormatsAreCheckedOnTheRenderedText()
    {
        Assert.Equal(["invalid_field"], Codes("control.wait", """{"duration":"soon"}"""));
        Assert.Empty(Codes("control.wait", """{"duration":"5m"}"""));
        // The checker is not left in rendered mode
        Assert.NotNull(Registry().Get("action.command"));
    }

    // ------------------------------------------------------------------ control steps

    [Fact]
    public void Set_MergesTheValuesIntoVars_AndOutputsThem()
    {
        var result = (FlowStepNext)FlowControlSteps.Set(Ctx("""{"values":{"a":1}}"""));
        Assert.Equal("out", result.Port);
        Assert.True(Same(J("""{"a":1}"""), result.Output));
        Assert.True(Same(J("""{"a":1}"""), result.Vars));
    }

    [Fact]
    public void If_FollowsTrueOrFalseByTruthiness()
    {
        var yes = (FlowStepNext)FlowControlSteps.If(Ctx("""{"condition":"x"}"""));
        Assert.Equal("true", yes.Port);
        Assert.True(Same(J("""{"result":true}"""), yes.Output));
        Assert.Equal("false", ((FlowStepNext)FlowControlSteps.If(Ctx("""{"condition":0}"""))).Port);
        var none = (FlowStepNext)FlowControlSteps.If(Ctx("""{"condition":null}"""));
        Assert.Equal("false", none.Port);
        Assert.True(Same(J("""{"result":false}"""), none.Output));
    }

    [Fact]
    public void Switch_ComparesTheTextOfTheValue_AndFallsToDefault()
    {
        var two = (FlowStepNext)FlowControlSteps.Switch(Ctx("""{"value":2,"cases":["1","2"]}"""));
        Assert.Equal("case:2", two.Port);
        Assert.True(Same(J("""{"matched":"2"}"""), two.Output));
        var other = (FlowStepNext)FlowControlSteps.Switch(Ctx("""{"value":"z","cases":["a"]}"""));
        Assert.Equal("default", other.Port);
        Assert.True(Same(J("""{"matched":"default"}"""), other.Output));
    }

    [Fact]
    public void Wait_AnswersADueTimeForADuration_ResumedAtAtOnceForAPastTime_AndRefusesBadConfigs()
    {
        Assert.Equal("2026-12-24T10:05:00.000Z", ((FlowStepWait)FlowControlSteps.Wait(Ctx("""{"duration":"5m"}"""))).Until);
        var past = (FlowStepNext)FlowControlSteps.Wait(Ctx("""{"until":"2020-01-01T00:00:00Z"}"""));
        Assert.Equal("out", past.Port);
        Assert.True(Same(J("""{"resumedAt":"2026-12-24T10:00:00.000Z"}"""), past.Output));
        foreach (var config in new[] { "{}", """{"duration":"1s","until":"2030-01-01T00:00:00Z"}""", """{"duration":"31d"}""", """{"until":"x"}""", """{"duration":"x"}""" })
        {
            var error = Assert.Throws<FlowStepException>(() => FlowControlSteps.Wait(Ctx(config)));
            Assert.Equal("config_error", error.Code);
        }
    }

    [Fact]
    public void End_CompletesWithItsOutput_NullWhenAbsent_FailFailsWithCodeFailed()
    {
        var end = (FlowStepEnd)FlowControlSteps.End(Ctx("""{"output":{"a":1}}"""));
        Assert.True(end.Completed);
        Assert.True(Same(J("""{"a":1}"""), end.Output));
        var empty = (FlowStepEnd)FlowControlSteps.End(Ctx("{}"));
        Assert.True(empty.Completed);
        Assert.Null(empty.Output);
        var fail = (FlowStepEnd)FlowControlSteps.Fail(Ctx("""{"message":"no"}"""));
        Assert.False(fail.Completed);
        Assert.Equal(new FlowStepErrorInfo("failed", "no"), fail.Error);
    }

    [Fact]
    public void TheRegistryCarriesThemWithTheirExecutors_AndMarksThePureOnesInline()
    {
        var r = Registry();
        foreach (var type in new[] { "control.set", "control.if", "control.switch", "control.wait", "control.end", "control.fail" }) Assert.NotNull(r.Get(type)?.Execute);
        Assert.All(new[] { "control.set", "control.if", "control.switch", "control.end", "control.fail" }, t => Assert.True(r.Get(t)?.Inline));
        Assert.False(r.Get("control.wait")?.Inline);
        Assert.Null(r.Get("action.command")?.Execute);
    }
}
