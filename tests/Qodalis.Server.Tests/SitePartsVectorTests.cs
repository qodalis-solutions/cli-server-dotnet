using System.Reflection;
using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Site;
using Xunit;

namespace Qodalis.Server.Tests;

/// <summary>
/// The site engine's vectors of the Phase 4 functions a server runs: <c>parts.json</c> (<see cref="SiteParts.ValidateChrome"/> and
/// <see cref="SiteParts.ValidateParts"/>, 26 cases) and <c>theme.json</c> (<see cref="SiteTheme.Validate"/>, 46 cases), copied by
/// <c>scripts/sync-site-engine.sh</c> and never edited here.
/// <c>warnings.json</c> (11 cases) is <c>buildSite(bundle).warnings</c> of the engine's renderer (page budgets, repeated forms, fallbacks of unknown parts):
/// rendering is not ported (a build is made by the Console or <c>site-engine publish</c>, the server stores it), so the cases are only checked to be there
/// and well formed; the same holds for the render vectors.
/// </summary>
public class SitePartsVectorTests
{
    private static JsonArray Load(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream($"site-vectors.{name}.json")!;
        using var reader = new StreamReader(stream);
        return (JsonArray)SiteDocuments.Parse(reader.ReadToEnd())!;
    }

    public static IEnumerable<object[]> PartCases() => Load("parts").Select(c => new object[] { c!["name"]!.GetValue<string>() });
    public static JsonArray ThemeCasesNodes() => Load("theme");
    public static IEnumerable<object[]> ThemeCases() => Load("theme").Select(c => new object[] { c!["name"]!.GetValue<string>() });

    private static JsonObject Case(string file, string name) => (JsonObject)Load(file).Single(c => c!["name"]!.GetValue<string>() == name)!;

    private static List<(string Path, string Code)> Expected(JsonNode? errors) =>
        ((JsonArray)errors!).Select(e => (e!["path"]!.GetValue<string>(), e["code"]!.GetValue<string>())).ToList();

    [Fact]
    public void The_vector_files_have_all_their_cases()
    {
        Assert.Equal(26, Load("parts").Count);
        Assert.Equal(46, Load("theme").Count);
        Assert.Equal(11, Load("warnings").Count);
    }

    [Theory]
    [MemberData(nameof(PartCases))]
    public void Parts_vector(string name)
    {
        var c = Case("parts", name);
        var fn = c["fn"]!.GetValue<string>();
        var actual = fn == "parts"
            ? SiteParts.ValidateParts(c["input"])
            : SiteParts.ValidateChrome(c["input"], SiteDocumentsVectorTests.PartKinds(c["parts"]), site: fn == "site");
        Assert.Equal(Expected(c["errors"]), actual.Select(e => (e.Path, e.Code)).ToList());
    }

    [Theory]
    [MemberData(nameof(ThemeCases))]
    public void Theme_vector(string name)
    {
        var c = Case("theme", name);
        var media = c["mediaIds"] is JsonArray ids ? ids.Select(x => x!.GetValue<string>()).ToList() : null;
        var actual = SiteTheme.Validate(c["theme"], media).Select(e => (e.Path, e.Code)).ToList();
        Assert.Equal(Expected(c["errors"]), actual);
    }

    [Fact]
    public void Warning_vectors_are_there_and_well_formed()
    {
        foreach (var c in Load("warnings"))
        {
            Assert.False(string.IsNullOrEmpty(c!["name"]!.GetValue<string>()));
            Assert.Equal(1, c["bundle"]!["engine"]!.GetValue<int>());
            Assert.NotNull(c["bundle"]!["pages"]);
            foreach (var w in (JsonArray)c["warnings"]!) Assert.False(string.IsNullOrEmpty(w!.GetValue<string>()));
        }
    }

    [Fact]
    public void The_style_table_equals_the_one_of_the_catalogue()
    {
        var json = (JsonObject)SiteDocuments.Parse(new StreamReader(typeof(SiteCatalog).Assembly.GetManifestResourceStream("site.catalog.json")!).ReadToEnd())!;
        var styles = (JsonObject)json["styles"]!;
        Assert.Equal(SiteStyles.Breakpoints, ((JsonArray)styles["breakpoints"]!).Select(x => x!.GetValue<string>()).ToArray());
        var keys = (JsonObject)styles["keys"]!;
        Assert.Equal(SiteStyles.Keys.Select(k => k.Name), keys.Select(k => k.Key));
        foreach (var key in SiteStyles.Keys)
        {
            var spec = (JsonObject)keys[key.Name]!;
            Assert.Equal(key.Abbr, spec["abbr"]!.GetValue<string>());
            var kind = spec["kind"]!.GetValue<string>();
            Assert.Equal(key.Kind.ToString().ToLowerInvariant(), kind);
            if (spec["values"] is JsonArray values) Assert.Equal(key.Values, values.Select(x => x!.GetValue<string>()).ToArray());
            else Assert.Empty(key.Values);
        }
    }

    [Fact]
    public void Every_style_key_a_block_takes_is_in_the_table()
    {
        foreach (var block in SiteCatalog.Load().Blocks)
            foreach (var key in block.Styles) Assert.NotNull(SiteStyles.Find(key));
    }

    [Fact]
    public void Warnings_are_cleaned_for_storing()
    {
        Assert.Equal(["abc", new string('x', 500)], SiteWarnings.Clean(["a\u0000b\nc", new string('x', 600)]));
        var emoji = SiteWarnings.Clean([string.Concat(Enumerable.Repeat("\U0001F600", 501))])[0];
        Assert.Equal(500, SiteDocuments.CodePointLength(emoji));
        var many = SiteWarnings.Clean(Enumerable.Range(1, 130).Select(i => $"w{i}"));
        Assert.Equal(100, many.Count);
        Assert.Equal("w99", many[98]);
        Assert.Equal("\u2026 and 31 more", many[99]);
        Assert.Equal(100, SiteWarnings.Clean(Enumerable.Range(1, 100).Select(i => $"w{i}")).Count);
    }
}
