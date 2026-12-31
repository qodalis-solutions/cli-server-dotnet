using System.Reflection;
using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Site;
using Xunit;

namespace Qodalis.Server.Tests;

/// <summary>
/// The engine's shared vectors of site actions (<c>site-vectors/site-actions/validation.json</c> and <c>links.json</c>, copied by <c>scripts/sync-site-engine.sh</c>, never edited): the checks of <c>site.actions</c> and of
/// an action link in a document. <c>build.json</c> is the render of a bundle with actions: this server does not render (the client's engine does), so it is not run here.
/// </summary>
public class SiteActionsVectorTests
{
    private static JsonArray Load(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream($"site-vectors.site-actions.{name}.json")!;
        using var reader = new StreamReader(stream);
        return (JsonArray)SiteDocuments.Parse(reader.ReadToEnd())!;
    }

    public static IEnumerable<object[]> ValidationCases() => Load("validation").Select((c, i) => new object[] { i, c!["name"]!.GetValue<string>() });
    public static IEnumerable<object[]> LinkCases() => Load("links").Select((c, i) => new object[] { i, c!["name"]!.GetValue<string>() });

    private static List<(string, string)> Expected(JsonNode? errors) => ((JsonArray)errors!).Select(e => (e!["path"]!.GetValue<string>(), e["code"]!.GetValue<string>())).ToList();

    [Fact]
    public void The_vector_files_are_all_there() => Assert.Equal((Load("validation").Count > 10, 12), (true, Load("links").Count));

    [Theory]
    [MemberData(nameof(ValidationCases))]
    public void Validation_vector(int index, string name)
    {
        var c = (JsonObject)Load("validation")[index]!;
        Assert.Equal(name, c["name"]!.GetValue<string>());
        var pageIds = c["pageIds"] is JsonArray ids ? ids.Select(i => i!.GetValue<string>()).ToList() : null;
        var actual = SiteActionRules.Validate(c["actions"], pageIds).Select(e => (e.Path, e.Code)).ToList();
        Assert.Equal(Expected(c["errors"]), actual);
    }

    [Theory]
    [MemberData(nameof(LinkCases))]
    public void Link_vector(int index, string name)
    {
        var c = (JsonObject)Load("links")[index]!;
        Assert.Equal(name, c["name"]!.GetValue<string>());
        var document = new JsonObject
        {
            ["version"] = 1,
            ["blocks"] = new JsonArray(new JsonObject { ["id"] = "h", ["type"] = "hero", ["settings"] = new JsonObject { ["title"] = "Hi", ["primaryLabel"] = "Go", ["primaryLink"] = c["link"]!.DeepClone() } }),
        };
        var refs = new SiteRefs([], [], ["P1"], ActionIds: ((JsonArray)c["actionIds"]!).Select(i => i!.GetValue<string>()).ToList());
        var actual = SiteDocuments.Validate(document, SiteCatalog.Load(), refs).Select(e => (e.Path, e.Code)).ToList();
        Assert.Equal(Expected(c["errors"]), actual);
    }

    [Fact]
    public void An_exported_document_carries_placeholders_named_after_the_actions_and_an_unknown_action_is_just_Action()
    {
        var actions = (JsonArray)JsonNode.Parse("""[{"id":"a1","name":"Request a callback","enabled":true}]""")!;
        var document = JsonNode.Parse("""{"version":1,"blocks":[{"id":"h","type":"hero","settings":{"primaryLink":{"type":"action","actionId":"a1","values":{"x":"1"}},"secondaryLink":{"type":"action","actionId":"gone"},"other":{"type":"page","pageId":"P1"}}}]}""")!;
        var clean = SiteActionRules.PlaceholderLinks(document, actions)!;
        Assert.True(clean["blocks"]![0]!["settings"]!["primaryLink"].Same("""{"type":"action","placeholder":"Request a callback"}"""));
        Assert.True(clean["blocks"]![0]!["settings"]!["secondaryLink"].Same("""{"type":"action","placeholder":"Action"}"""));
        Assert.True(clean["blocks"]![0]!["settings"]!["other"].Same("""{"type":"page","pageId":"P1"}"""));
        Assert.Contains("actionId", document.ToJsonString());
    }
}
