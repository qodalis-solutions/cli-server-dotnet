using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Messaging;
using Qodalis.Server.Plugin.Reports;

namespace Qodalis.Server.Tests;

/// <summary>The reports plugin carries a copy of the messaging template renderer; both must render the same.</summary>
public class ReportsTemplateParityTests
{
    private static readonly JsonNode Data = JsonNode.Parse("""
        { "params": { "range": { "from": "2026-12-01T00:00:00Z" }, "n": 1234.5678 }, "run": { "startedAt": "2026-12-19T10:30:00Z" },
          "items": [{ "name": "a" }, { "name": "<b>" }], "empty": [], "flag": true }
        """)!;

    public static IEnumerable<object[]> Templates() =>
    [
        ["Hello {{ params.n | number:2 }}"],
        ["{{ run.startedAt | date:'yyyy-MM-dd HH:mm' }}"],
        ["{{#each items}}- {{ this.name }}\n{{/each}}"],
        ["{{#if flag}}yes{{else}}no{{/if}} {{#if empty}}x{{else}}empty{{/if}}"],
        ["{{{ params.n }}} {{ missing.path }} {{ params.range.from | upper }}"],
    ];

    [Theory]
    [InlineData("Europe/Chisinau")]
    [InlineData("America/New_York")]
    [InlineData("Not/AZone")]
    [InlineData(null)]
    public void BothRenderTheDateFilterInTheSameTimeZone(string? zone)
    {
        var data = System.Text.Json.Nodes.JsonNode.Parse("""{ "d": "2026-12-14T22:30:00Z" }""");
        const string template = "{{ d | date:'yyyy-MM-dd HH:mm' }}";
        Assert.Equal(MessagingTemplate.Render(template, data, false, zone), ReportsTemplate.Render(template, data, false, zone));
    }

    [Theory]
    [MemberData(nameof(Templates))]
    public void BothRenderTheSame(string template)
    {
        Assert.Equal(MessagingTemplate.Render(template, Data, false), ReportsTemplate.Render(template, Data, false));
        Assert.Equal(MessagingTemplate.Render(template, Data, true), ReportsTemplate.Render(template, Data, true));
    }

    [Theory]
    [InlineData("{{ x")]
    [InlineData("{{#if a}}")]
    [InlineData("{{ a | nope }}")]
    [InlineData("{{/if}}")]
    public void BothRejectTheSameSyntaxErrors(string bad)
    {
        var copy = Assert.Throws<Qodalis.Server.Plugin.Reports.TemplateSyntaxException>(() => ReportsTemplate.Compile(bad));
        var original = Assert.Throws<Qodalis.Server.Plugin.Messaging.TemplateSyntaxException>(() => MessagingTemplate.Compile(bad));
        Assert.Equal(original.Message, copy.Message);
        Assert.Equal(original.Position, copy.Position);
    }

    [Fact]
    public void TheFileIsACopy()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "plugins", "messaging", "MessagingTemplate.cs"))) dir = dir.Parent;
        Assert.NotNull(dir); // the repository's sources are next to the tests
        var original = File.ReadAllText(Path.Combine(dir!.FullName, "plugins", "messaging", "MessagingTemplate.cs"));
        var copy = File.ReadAllText(Path.Combine(dir.FullName, "plugins", "reports", "ReportsTemplate.cs"));
        var body = string.Join('\n', copy.Split('\n').Skip(1)).Replace("namespace Qodalis.Server.Plugin.Reports;", "namespace Qodalis.Server.Plugin.Messaging;").Replace("ReportsTemplate", "MessagingTemplate");
        Assert.Equal(original, body);
    }
}
