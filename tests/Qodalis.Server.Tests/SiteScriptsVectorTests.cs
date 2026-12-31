using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Site;
using Xunit;

namespace Qodalis.Server.Tests;

/// <summary>
/// The engine's shared vectors of site scripts (<c>site-vectors/site-scripts/validation.json</c>, <c>presets.json</c> and <c>build.json</c>, copied by <c>scripts/sync-site-engine.sh</c>, never edited): the checks of
/// <c>site.scripts</c>, the presets and the files they write, and for a build the hosts, the files and the exact tags of each page. This server does not render: the pages of <c>build.json</c> are the engine's
/// output, so they serve as the client builds the page check must accept under the plan this server makes.
/// </summary>
public class SiteScriptsVectorTests
{
    private static JsonNode Load(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream($"site-vectors.site-scripts.{name}.json")!;
        using var reader = new StreamReader(stream);
        return JsonNode.Parse(reader.ReadToEnd(), documentOptions: new System.Text.Json.JsonDocumentOptions { MaxDepth = 4096 })!;
    }

    public static IEnumerable<object[]> ValidationCases() => ((JsonArray)Load("validation")).Select((c, i) => new object[] { i, c!["name"]!.GetValue<string>() });
    public static IEnumerable<object[]> BuildCases() => ((JsonArray)Load("build")).Select((c, i) => new object[] { i, c!["name"]!.GetValue<string>() });
    public static IEnumerable<object[]> FileCases() => ((JsonArray)Load("presets")["files"]!).Select((c, i) => new object[] { i, c!["name"]!.GetValue<string>() });
    public static IEnumerable<object[]> PresetCases() => ((JsonArray)Load("presets")["cases"]!).Select((c, i) => new object[] { i, c!["id"]!.GetValue<string>() });

    private static string Sha256(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    [Fact]
    public void The_vector_files_are_all_there() => Assert.Equal((65, 5, 10, 5), (((JsonArray)Load("validation")).Count, ((JsonArray)Load("build")).Count, ((JsonArray)Load("presets")["cases"]!).Count, ((JsonArray)Load("presets")["files"]!).Count));

    [Theory]
    [MemberData(nameof(ValidationCases))]
    public void Validation_vector(int index, string name)
    {
        var c = (JsonObject)((JsonArray)Load("validation"))[index]!;
        Assert.Equal(name, c["name"]!.GetValue<string>());
        var pageIds = c["pageIds"] is JsonArray ids ? ids.Select(x => x!.GetValue<string>()).ToList() : null;
        var actual = SiteScripts.Validate(c["scripts"], pageIds, absent: !c.ContainsKey("scripts")).Select(e => (e.Path, e.Code)).ToList();
        var expected = ((JsonArray)c["errors"]!).Select(e => (e!["path"]!.GetValue<string>(), e["code"]!.GetValue<string>())).ToList();
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void The_presets_and_the_engine_files_of_the_vectors_are_the_catalogue_of_this_server()
    {
        var vector = Load("presets");
        Assert.True(JsonNode.DeepEquals(vector["presets"], SiteScripts.Presets), "siteScriptPresets differ from the vector");
        var engine = (JsonObject)vector["engineScripts"]!;
        foreach (var (name, address, body) in SiteScripts.EngineScripts())
        {
            Assert.Equal(engine[name]!["address"]!.GetValue<string>(), address);
            Assert.Equal(engine[name]!["sha256"]!.GetValue<string>(), Sha256(body));
            Assert.Equal(engine[name]!["body"]!.GetValue<string>(), body);
            Assert.Equal($"/assets/site.{Sha256(body)[..20]}.js", address);
        }
        Assert.Equal(2, SiteScripts.EngineScripts().Count());
    }

    [Theory]
    [MemberData(nameof(PresetCases))]
    public void Preset_vector(int index, string id)
    {
        var c = (JsonObject)((JsonArray)Load("presets")["cases"]!)[index]!;
        Assert.Equal(id, c["id"]!.GetValue<string>());
        var values = (JsonObject)c["values"]!;
        Assert.Equal(((JsonArray)c["hosts"]!).Select(h => h!.GetValue<string>()).Order().ToList(), SiteScripts.PresetHosts(id, values).Order().ToList());
        var parts = SiteScripts.RenderPreset(id, values);
        var expected = (JsonArray)c["parts"]!;
        Assert.Equal(expected.Count, parts.Count);
        for (var i = 0; i < parts.Count; i++)
        {
            var e = (JsonObject)expected[i]!;
            Assert.Equal(e["kind"]!.GetValue<string>(), parts[i].Kind);
            if (parts[i].Kind == "code") Assert.Equal(e["code"]!.GetValue<string>(), parts[i].Code);
            else
            {
                Assert.Equal(e["src"]!.GetValue<string>(), parts[i].Src);
                var attributes = new JsonObject();
                foreach (var (k, v) in parts[i].Attributes) attributes[k] = v == null ? true : v;
                Assert.True(JsonNode.DeepEquals(e["attributes"], attributes), $"attributes of {id}: {attributes.ToJsonString()}");
            }
        }
    }

    [Theory]
    [MemberData(nameof(FileCases))]
    public void Files_vector(int index, string name)
    {
        var c = (JsonObject)((JsonArray)Load("presets")["files"]!)[index]!;
        Assert.Equal(name, c["name"]!.GetValue<string>());
        var actual = SiteScripts.Files(c["scripts"]).Select(f => (f.Address, Sha256(f.Body), f.EntryId)).ToList();
        var expected = ((JsonArray)c["files"]!).Select(f => (f!["address"]!.GetValue<string>(), f["sha256"]!.GetValue<string>(), f["entryId"]!.GetValue<string>())).ToList();
        Assert.Equal(expected, actual);
    }

    [Theory]
    [MemberData(nameof(BuildCases))]
    public void Build_vector_plan_and_pages(int index, string name)
    {
        var c = (JsonObject)((JsonArray)Load("build")).ElementAt(index)!;
        Assert.Equal(name, c["name"]!.GetValue<string>());
        var bundle = c["bundle"]!;
        var plan = SiteScripts.PlanOf(bundle["site"]);
        // the hosts of the build, the files (address and hash) and the tags of each page
        Assert.Equal(((JsonArray)c["scriptHosts"]!).Select(h => h!.GetValue<string>()).ToList(), plan.Hosts.ToList());
        Assert.Equal(((JsonArray)c["scriptFiles"]!).Select(f => (f!["path"]!.GetValue<string>(), f["sha256"]!.GetValue<string>())).ToList(), plan.Files.Select(f => (f.Path, Sha256(f.Body))).ToList());
        var pageIds = new Dictionary<string, string>();
        foreach (var page in (JsonArray)bundle["pages"]!) pageIds[page!["path"]!.GetValue<string>()] = page["id"]!.GetValue<string>();
        foreach (var (pageId, expected) in (JsonObject)c["plans"]!)
        {
            var tags = plan.PageTags(pageId);
            Assert.Equal(((JsonArray)expected!["head"]!).Select(x => x!.GetValue<string>()).ToList(), tags.Head.ToList());
            Assert.Equal(((JsonArray)expected["bodyEnd"]!).Select(x => x!.GetValue<string>()).ToList(), tags.BodyEnd.ToList());
        }
        // the engine's own pages pass the check of a built page under that plan, and a page that loses or gains a tag does not
        var homeId = bundle["site"]!["homePageId"]!.GetValue<string>();
        foreach (var page in (JsonArray)c["pages"]!)
        {
            var path = page!["path"]!.GetValue<string>();
            var html = page["html"]!.GetValue<string>();
            var pageId = pageIds.GetValueOrDefault(path, homeId);
            var tags = plan.PageTags(pageId);
            var builtPlan = new SiteBuiltPlan(tags.Head, tags.BodyEnd, SiteService.SiteFormTargets((JsonObject)bundle));
            var checkedPage = SiteBuiltChecks.CheckBuiltScripts(html, [], builtPlan);
            Assert.True(checkedPage.Ok, $"{path}: {checkedPage.Code} {checkedPage.Message}");
            var stray = SiteBuiltChecks.CheckBuiltScripts(html.Replace("</body>", "<script src=\"https://evil.example.net/x.js\"></script></body>"), [], builtPlan);
            Assert.False(stray.Ok);
        }
    }
}
