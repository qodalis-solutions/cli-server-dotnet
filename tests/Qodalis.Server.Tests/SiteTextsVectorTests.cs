using System.Reflection;
using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Site;
using Xunit;

namespace Qodalis.Server.Tests;

/// <summary>
/// The engine's shared vectors of site texts (<c>site-vectors/site-texts/validation.json</c> and <c>bindings.json</c>, copied by <c>scripts/sync-site-engine.sh</c>, never edited): the checks of
/// <c>site.texts</c> and of a bound field. <c>build.json</c> is the render of a bundle with texts: this server does not render (the client's engine does), so it is not run here.
/// </summary>
public class SiteTextsVectorTests
{
    private static JsonArray Load(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream($"site-vectors.site-texts.{name}.json")!;
        using var reader = new StreamReader(stream);
        return (JsonArray)SiteDocuments.Parse(reader.ReadToEnd())!;
    }

    public static IEnumerable<object[]> ValidationCases() => Load("validation").Select((c, i) => new object[] { i, c!["name"]!.GetValue<string>() });
    public static IEnumerable<object[]> BindingCases() => Load("bindings").Select((c, i) => new object[] { i, c!["name"]!.GetValue<string>() });

    private static List<(string, string)> Expected(JsonNode? errors) => ((JsonArray)errors!).Select(e => (e!["path"]!.GetValue<string>(), e["code"]!.GetValue<string>())).ToList();

    [Fact]
    public void The_vector_files_are_all_there() => Assert.Equal((16, 5), (Load("validation").Count, Load("bindings").Count));

    [Theory]
    [MemberData(nameof(ValidationCases))]
    public void Validation_vector(int index, string name)
    {
        var c = (JsonObject)Load("validation")[index]!;
        Assert.Equal(name, c["name"]!.GetValue<string>());
        // an absent `texts` is valid (the engine's `undefined`); a null is not an object
        var absent = !c.ContainsKey("texts");
        var actual = SiteNamedTexts.Validate(c["texts"], absent).Select(e => (e.Path, e.Code)).ToList();
        Assert.Equal(Expected(c["errors"]), actual);
    }

    [Theory]
    [MemberData(nameof(BindingCases))]
    public void Binding_vector(int index, string name)
    {
        var c = (JsonObject)Load("bindings")[index]!;
        Assert.Equal(name, c["name"]!.GetValue<string>());
        var document = new JsonObject
        {
            ["version"] = 1,
            ["blocks"] = new JsonArray(new JsonObject { ["id"] = "h", ["type"] = "hero", ["settings"] = new JsonObject { ["title"] = c["value"]!.DeepClone() } }),
        };
        var names = ((JsonArray)c["textNames"]!).Select(n => n!.GetValue<string>()).ToList();
        var refs = new SiteRefs([], [], [], TextNames: names);
        var actual = SiteDocuments.Validate(document, SiteCatalog.Load(), refs).Select(e => (e.Path, e.Code)).ToList();
        Assert.Equal(Expected(c["errors"]), actual);
    }

    [Fact]
    public void A_binding_is_an_object_with_one_key_bind_that_holds_one_key_text_with_a_valid_name()
    {
        Assert.Equal("phone", SiteNamedTexts.Binding(JsonNode.Parse("""{ "bind": { "text": "phone" } }""")));
        Assert.Null(SiteNamedTexts.Binding(JsonNode.Parse("""{ "bind": { "text": "phone" }, "x": 1 }""")));
        Assert.Null(SiteNamedTexts.Binding(JsonNode.Parse("""{ "bind": { "text": "Phone" } }""")));
        Assert.Null(SiteNamedTexts.Binding(JsonNode.Parse("""{ "bind": { "text": "phone\n" } }""")));
        Assert.Null(SiteNamedTexts.Binding(JsonNode.Parse("""{ "bind": { "text": 5 } }""")));
        Assert.Null(SiteNamedTexts.Binding(JsonValue.Create("phone")));
        Assert.Null(SiteNamedTexts.Binding(null));
    }

    [Fact]
    public void Without_the_names_of_the_texts_a_binding_to_any_name_is_valid_as_the_Node_service_does()
    {
        var document = JsonNode.Parse("""{ "version": 1, "blocks": [{ "id": "h", "type": "hero", "settings": { "title": { "bind": { "text": "gone" } } } }] }""");
        Assert.Empty(SiteDocuments.Validate(document, SiteCatalog.Load(), new SiteRefs([], [], [])));
    }
}
