using Qodalis.Server.Plugin.Messaging;
using System.Text.Json.Nodes;

namespace Qodalis.Server.Tests;

public class MessagingTemplateLimitsTests
{
    [Fact]
    public void NestingDeeperThan20_IsRefused()
    {
        string Nest(int depth) => string.Concat(Enumerable.Repeat("{{#if a}}", depth)) + "x" + string.Concat(Enumerable.Repeat("{{/if}}", depth));
        Assert.Equal("x", MessagingTemplate.Render(Nest(20), new JsonObject { ["a"] = true }));
        Assert.Throws<TemplateSyntaxException>(() => MessagingTemplate.Compile(Nest(21)));
    }

    [Fact]
    public void MoreThan10000LoopIterationsInOneRender_IsRefused()
    {
        var items = new JsonArray([.. Enumerable.Range(0, 10_000).Select(i => (JsonNode?)i)]);
        Assert.Equal(10_000, MessagingTemplate.Render("{{#each xs}}.{{/each}}", new JsonObject { ["xs"] = items.DeepClone() }).Length);
        items.Add(1);
        Assert.Throws<TemplateSyntaxException>(() => MessagingTemplate.Render("{{#each xs}}.{{/each}}", new JsonObject { ["xs"] = items }));
        // nested loops share the budget
        var hundred = new JsonArray([.. Enumerable.Range(0, 100).Select(i => (JsonNode?)i)]);
        Assert.Throws<TemplateSyntaxException>(() => MessagingTemplate.Render("{{#each xs}}{{#each ys}}.{{/each}}{{/each}}", new JsonObject { ["xs"] = hundred.DeepClone(), ["ys"] = hundred.DeepClone() }));
    }

    [Fact]
    public void OutputOver1MB_IsRefused()
    {
        var big = new string('a', 600_000);
        Assert.Throws<TemplateSyntaxException>(() => MessagingTemplate.Render("{{ t }}{{ t }}{{ t }}", new JsonObject { ["t"] = big }));
        Assert.Equal(600_000, MessagingTemplate.Render("{{ t }}", new JsonObject { ["t"] = big }).Length);
    }

    [Theory]
    [InlineData(1.005, 2, "1.01")]
    [InlineData(-2.25, 1, "-2.3")]
    [InlineData(2.5, 0, "3")]
    [InlineData(0.285, 2, "0.29")]
    public void Number_UsesDecimalSemantics(double value, int decimals, string expected) =>
        Assert.Equal(expected, MessagingTemplate.Render($"{{{{ n|number:{decimals} }}}}", new JsonObject { ["n"] = JsonValue.Create(value) }));
}
