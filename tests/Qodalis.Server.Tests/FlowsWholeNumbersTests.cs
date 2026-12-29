using System.Text;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Expressions;
using Qodalis.Server.Plugin.Flows;

namespace Qodalis.Server.Tests;

/// <summary>
/// A whole number leaves the server and is stored without a fraction, as Node writes it: <c>1400</c>, never <c>1400.0</c> or <c>1.4E+3</c>. Every entry point of a
/// value is checked on the JSON TEXT of the result, since a comparison by value hides the difference.
/// </summary>
public sealed class FlowsWholeNumbersTests
{
    private static string Text(JsonNode? node) => node?.ToJsonString() ?? "null";

    [Fact]
    public void AnExpressionResult_AndALiteral_AreWrittenWithoutAFraction()
    {
        Assert.Equal("1400", Text(FlowExpression.Evaluate("1400.0", new JsonObject())));
        Assert.Equal("1400", Text(FlowExpression.Evaluate("1.4e3", new JsonObject())));
        Assert.Equal("1400", Text(FlowExpression.Evaluate("7 * 200", new JsonObject())));
        Assert.Equal("1400", Text(FlowExpression.RenderTemplate("{{ 7 * 200 }}", new JsonObject())));
        Assert.Equal("1400", Text(FlowExpression.RenderTemplate("{{ 1400.0 }}", new JsonObject())));
        Assert.Equal("1400.5", Text(FlowExpression.Evaluate("1400.5", new JsonObject())));
        Assert.Equal("0", Text(FlowExpression.Evaluate("-0", new JsonObject())));
    }

    [Fact]
    public void ParseJson_AndAValueOfTheContextThatWasParsedFromText_AreWrittenWithoutAFraction()
    {
        Assert.Equal("""{"a":1400,"b":[2,3.5]}""", Text(FlowExpression.Evaluate("parseJson(text)", new JsonObject { ["text"] = """{"a":1400.0,"b":[2.0,3.5]}""" })));
        var context = JsonNode.Parse("""{"n":1400.0,"deep":{"list":[1.4e3]}}""")!;
        Assert.Equal("1400", Text(FlowExpression.Evaluate("n", context)));
        Assert.Equal("""{"list":[1400]}""", Text(FlowExpression.Evaluate("deep", context)));
    }

    [Fact]
    public void ANumberBeyondTheSafeRange_KeepsItsValue()
    {
        Assert.Equal("9007199254740991", Text(FlowExpression.WholeNumbers(JsonNode.Parse("9007199254740991.0"))));
        Assert.Equal(9007199254740992d, (double)FlowExpression.WholeNumbers(JsonNode.Parse("9007199254740992.0"))!);
        Assert.Equal("1400", Text(FlowExpression.WholeNumbers(JsonValue.Create(1400.0m))));
    }

    private static JsonObject Case(string output, string input) => (JsonObject)JsonNode.Parse("""
        {"name":"n","clock":"2026-12-24T10:00:00.000Z",
         "definition":{"schema":1,"nodes":[{"id":"trigger","type":"trigger.manual","config":{}},{"id":"done","type":"control.end","config":{"output":@OUTPUT@}}],
           "edges":[{"id":"e1","from":"trigger","to":"done","port":"out"}]},
         "trigger":{"input":@INPUT@},
         "expect":{"status":"completed"}}
        """.Replace("@OUTPUT@", output).Replace("@INPUT@", input))!;

    [Fact]
    public async Task TheRunInput_TheTemplatesAndTheOutput_AreWrittenWithoutAFraction()
    {
        var summary = await FlowsEngineVectors2Tests.RunCaseAsync(Case("""{"in":"{{ trigger.input }}","n":"{{ trigger.input.n }}","sum":"{{ trigger.input.n + 100.0 }}","product":"{{ 7 * 200 }}","text":"n={{ trigger.input.n }}","lit":"{{ 1400.0 }}"}""", """{"n":1400.0,"list":[2.0,2.5]}"""));
        Assert.Equal("""{"in":{"n":1400,"list":[2,2.5]},"n":1400,"sum":1500,"product":1400,"text":"n=1400","lit":1400}""", Text(summary["output"]));
    }

    [Fact]
    public async Task AStepOutput_AndAVariable_AreWrittenWithoutAFraction()
    {
        var summary = await FlowsEngineVectors2Tests.RunCaseAsync((JsonObject)JsonNode.Parse("""
            {"name":"n","clock":"2026-12-24T10:00:00.000Z",
             "definition":{"schema":1,"nodes":[{"id":"trigger","type":"trigger.manual","config":{}},
               {"id":"set","type":"control.set","config":{"values":{"v":"{{ parseJson('{\"a\":1400.0}') }}"}}},
               {"id":"done","type":"control.end","config":{"output":"{{ vars.v }}"}}],
               "edges":[{"id":"e1","from":"trigger","to":"set","port":"out"},{"id":"e2","from":"set","to":"done","port":"out"}]},
             "trigger":{"input":{}},"expect":{"status":"completed"}}
            """)!);
        Assert.Equal("""{"a":1400}""", Text(summary["output"]));
        Assert.Equal("""{"v":{"a":1400}}""", Text(summary["vars"]));
    }

    [Fact]
    public async Task AnHttpResponseBody_IsWrittenWithoutAFraction()
    {
        var summary = await FlowsEngineVectors2Tests.RunCaseAsync((JsonObject)JsonNode.Parse("""
            {"name":"n","clock":"2026-12-24T10:00:00.000Z",
             "definition":{"schema":1,"nodes":[{"id":"trigger","type":"trigger.manual","config":{}},
               {"id":"h","type":"action.http","config":{"url":"http://stub.test/n"}},
               {"id":"done","type":"control.end","config":{"output":"{{ steps.h.output.body }}"}}],
               "edges":[{"id":"e1","from":"trigger","to":"h","port":"out"},{"id":"e2","from":"h","to":"done","port":"out"}],"permissions":["http:request"]},
             "http":{"/n":{"status":200,"body":{"total":1400.0,"items":[3.0,3.25]}}},
             "trigger":{"input":{}},"expect":{"status":"completed"}}
            """)!);
        Assert.Equal("""{"total":1400,"items":[3,3.25]}""", Text(summary["output"]));
    }

    [Fact]
    public async Task AWebhookBody_IsWrittenWithoutAFraction()
    {
        var host = await FlowsApiHost.StartAsync();
        await using var _ = host;
        var id = await host.MakeAsync("hooked", """
            {"schema":1,"nodes":[{"id":"trigger","type":"trigger.webhook","config":{}},
              {"id":"done","type":"control.end","config":{"output":{"data":"{{ trigger.data }}","n":"{{ trigger.input.n }}"}}}],
             "edges":[{"id":"e1","from":"trigger","to":"done","port":"out"}]}
            """, publish: true);
        Assert.Equal(200, (await host.Post($"/{id}/enable")).Code);
        var path = (await host.Get($"/{id}/webhook"))["path"]!.GetValue<string>();
        var response = await host.Client.PostAsync(path, new StringContent("""{"n":1400.0,"l":[1.0]}""", Encoding.UTF8, "application/json"));
        var runId = JsonNode.Parse(await response.Content.ReadAsStringAsync())!["runId"]!.GetValue<string>();
        var done = await host.FinishedAsync(runId);
        Assert.Equal("""{"data":{"n":1400,"l":[1]},"n":1400}""", Text(done["output"]));
        Assert.Equal("""{"n":1400,"l":[1]}""", Text(done["input"]));
    }

    [Fact]
    public void AnEventPayload_IsWrittenWithoutAFraction()
    {
        var e = new QdEvent { Type = "e2e:order", Timestamp = DateTime.UtcNow, Data = new Dictionary<string, object?> { ["total"] = 1400.0m, ["parts"] = new[] { 2.0m, 2.5m } } };
        Assert.Equal("""{"total":1400,"parts":[2,2.5]}""", Text(FlowTriggers.EventJson(e)["data"]));
    }

    [Fact]
    public void TheErrorBodiesOfTheTaskAndEscalationErrors_MatchNode_TheDetailsMergeAtTheTopLevel()
    {
        Assert.Equal("""{"error":"task_closed","message":"the task is expired","status":"expired"}""", Text(FlowsException.TaskClosed("expired").ToBody()));
        Assert.Equal("""{"error":"conflict","message":"the task is claimed by ann","claimedBy":"ann"}""", Text(FlowsException.TaskClaimed("ann").ToBody()));
        Assert.Equal("""{"error":"permission_escalation","message":"you may not start the flow other, so you cannot save something that starts it","field":"flow","flow":"other"}""", Text(FlowsException.RunnerEscalation("other").ToBody()));
        Assert.Equal("""{"error":"permission_escalation","message":"the flow grants permissions you do not hold: a:b, c:d","field":"permissions","permissions":["a:b","c:d"]}""", Text(FlowsException.PermissionEscalation(["a:b", "c:d"]).ToBody()));
        Assert.Equal("""{"error":"invalid_input","message":"outcome must be one of yes","field":"outcome"}""", Text(FlowsException.InvalidInput("outcome", "outcome must be one of yes").ToBody()));
    }
}
