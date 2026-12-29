using Qodalis.Server.Expressions;
using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Flows;

namespace Qodalis.Server.Tests;

/// <summary>The shared expression vectors (contract section 5): every case of the file, plus the cache and clock.</summary>
public sealed class FlowExpressionVectorTests
{
    public static IEnumerable<object[]> Cases() => FlowVectors.Rows(FlowVectors.Expression);

    [Theory]
    [MemberData(nameof(Cases))]
    public void Vector(FlowVectorCase vector)
    {
        var c = vector.Case;
        var file = FlowVectors.Load(FlowVectors.Expression);
        var now = DateTimeOffset.Parse((string)file["now"]!, System.Globalization.CultureInfo.InvariantCulture);
        var options = new FlowEvalOptions { Now = () => now };
        var context = c["context"] ?? new JsonObject();
        JsonNode? Run() => c["template"] != null ? FlowExpression.RenderTemplate((string)c["template"]!, context, options) : FlowExpression.Evaluate((string)c["expression"]!, context, options);

        if (c["error"] is JsonObject error)
        {
            var caught = Assert.Throws<FlowExpressionException>(Run);
            Assert.Equal((string)error["code"]!, caught.Code);
            if (error["position"] != null) Assert.Equal((int)error["position"]!, caught.Position);
        }
        else
        {
            var actual = Run();
            Assert.True(FlowVectors.Same(c["result"], actual), $"expected {FlowExpression.CompactJson(c["result"])} but got {FlowExpression.CompactJson(actual)}");
        }
    }
}

public sealed class FlowExpressionTests
{
    private static JsonNode? Eval(string source, JsonNode? context = null) => FlowExpression.Evaluate(source, context ?? new JsonObject());

    [Fact]
    public void CheckExpressionAndCheckTemplate_AnswerTheParseErrorOrNull()
    {
        Assert.Null(FlowExpression.Check("a + 1"));
        var e = FlowExpression.Check("a +")!;
        Assert.Equal("expression_syntax", e.Code);
        Assert.Equal(4, e.Position);
        Assert.Null(FlowExpression.CheckTemplate("x {{ a }} y"));
        var t = FlowExpression.CheckTemplate("x {{ a")!;
        Assert.Equal("expression_syntax", t.Code);
        Assert.Equal(3, t.Position);
    }

    [Fact]
    public void ParsesOnce_TheCacheAnswersTheSameTree() => Assert.Same(FlowExpression.Parse("a.b + 1"), FlowExpression.Parse("a.b + 1"));

    [Fact]
    public void ReadsOwnKeysOnly()
    {
        Assert.Null(Eval("__proto__"));
        Assert.Null(Eval("a.constructor", JsonNode.Parse("{\"a\":{}}")));
        Assert.Null(Eval("a.toString", JsonNode.Parse("{\"a\":{}}")));
        Assert.Equal(5, (int)Eval("a.__proto__", JsonNode.Parse("{\"a\":{\"__proto__\":5}}"))!);
    }

    [Fact]
    public void Now_ReadsTheInjectedClock() =>
        Assert.Equal("2030-01-02T03:04:05.006Z", (string)FlowExpression.Evaluate("now()", new JsonObject(), new FlowEvalOptions { Now = () => DateTimeOffset.Parse("2030-01-02T03:04:05.006Z", System.Globalization.CultureInfo.InvariantCulture) })!);

    [Fact]
    public void ALongLeftAssociativeChain_DoesNotRecurse()
    {
        var source = string.Join("+", Enumerable.Repeat("1", 990));
        Assert.True(source.Length < 2000);
        Assert.Equal(990, (double)Eval(source)!);
    }

    [Fact]
    public void RenderConfig_RendersStringsAnywhereExceptExpressionFields_AndNotKeys()
    {
        var schema = (JsonObject)JsonNode.Parse("{\"type\":\"object\",\"properties\":{\"condition\":{\"type\":\"string\",\"format\":\"expression\"},\"values\":{\"type\":\"object\"}}}")!;
        var config = JsonNode.Parse("{\"condition\":\"a > 1\",\"values\":{\"{{ k }}\":\"v {{ a }}\",\"list\":[\"{{ a }}\",5,true,null]},\"n\":3}");
        var output = FlowExpression.RenderConfig(config, schema, JsonNode.Parse("{\"a\":2,\"k\":\"key\"}"));
        var expected = JsonNode.Parse("{\"condition\":true,\"values\":{\"{{ k }}\":\"v 2\",\"list\":[2,5,true,null]},\"n\":3}");
        Assert.True(FlowExpression.DeepEqual(expected, output), FlowExpression.CompactJson(output));
    }
}

public sealed class FlowExpressionAssemblyTests
{
    [Fact]
    public void TheExpressionLanguage_LivesInTheAbstractions_AndRendersATemplateWithoutTheFlowsAssembly()
    {
        Assert.Equal(typeof(Qodalis.Server.Abstractions.ICliCommandProcessor).Assembly, typeof(FlowExpression).Assembly);
        Assert.Equal("Qodalis.Server.Expressions", typeof(FlowExpression).Namespace);
        var context = new JsonObject { ["name"] = "Ada" };
        Assert.Equal("Hello Ada", (string?)FlowExpression.RenderTemplate("Hello {{ name }}", context, new FlowEvalOptions())!.GetValue<string>());
    }
}
