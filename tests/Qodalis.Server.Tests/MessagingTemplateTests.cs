using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Messaging;

namespace Qodalis.Server.Tests;

/// <summary>The renderer against the shared vectors file of the three servers (messaging-fixtures/template-vectors.json).</summary>
public class MessagingTemplateTests
{
    public static IEnumerable<object[]> Vectors()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "messaging-fixtures", "template-vectors.json");
        var cases = JsonNode.Parse(File.ReadAllText(path))!["cases"]!.AsArray();
        foreach (var c in cases) yield return [c!["name"]!.GetValue<string>(), c.ToJsonString()];
    }

    [Fact]
    public void TheVectorsFile_HasEveryCase() => Assert.True(Vectors().Count() >= 30);

    [Theory]
    [MemberData(nameof(Vectors))]
    public void EveryVector_Passes(string name, string caseJson)
    {
        var c = JsonNode.Parse(caseJson)!.AsObject();
        var template = c["template"]!.GetValue<string>();
        var html = c["mode"]!.GetValue<string>() == "html";
        if (c["error"]?.GetValue<bool>() == true)
        {
            var error = Assert.Throws<TemplateSyntaxException>(() => MessagingTemplate.Compile(template));
            Assert.True(c["position"]!.GetValue<int>() == error.Position, $"{name}: position {error.Position}, expected {c["position"]}");
            return;
        }
        Assert.Equal(c["expected"]!.GetValue<string>(), MessagingTemplate.Render(template, c["data"], html, c["timeZone"]?.GetValue<string>()));
    }

    [Fact]
    public void LineAndColumn_AreOneBased()
    {
        const string source = "line one\nsecond {{ oops";
        var error = Assert.Throws<TemplateSyntaxException>(() => MessagingTemplate.Compile(source));
        Assert.Equal(16, error.Position);
        Assert.Equal((2, 8), MessagingTemplate.LineColumn(source, error.Position));
        Assert.Equal((1, 1), MessagingTemplate.LineColumn(source, 0));
    }

    [Fact]
    public void ElseOutsideIf_IsASyntaxError()
    {
        Assert.Throws<TemplateSyntaxException>(() => MessagingTemplate.Compile("{{else}}"));
        Assert.Throws<TemplateSyntaxException>(() => MessagingTemplate.Compile("{{#each xs}}a{{else}}b{{/each}}"));
        Assert.Throws<TemplateSyntaxException>(() => MessagingTemplate.Compile("{{ a | number }}"));
        Assert.Throws<TemplateSyntaxException>(() => MessagingTemplate.Compile("{{ a | date }}"));
        Assert.Throws<TemplateSyntaxException>(() => MessagingTemplate.Compile("{{ a b }}"));
    }

    [Fact]
    public void NumbersKeepTheirTextForm_AndObjectsRenderAsJson()
    {
        var data = JsonNode.Parse("""{"i": 4, "d": 0.1, "big": 12345678901, "o": {"a": 1}, "list": [1,2]}""");
        Assert.Equal("4 0.1 12345678901", MessagingTemplate.Render("{{ i }} {{ d }} {{ big }}", data));
        Assert.Equal("""{"a":1} [1,2]""", MessagingTemplate.Render("{{ o }} {{ list }}", data));
    }
}
