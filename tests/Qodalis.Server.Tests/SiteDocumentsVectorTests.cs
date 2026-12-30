using System.Reflection;
using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Site;
using Xunit;

namespace Qodalis.Server.Tests;

/// <summary>
/// The site engine's shared vectors (<c>site-vectors/validation.json</c> and <c>normalize.json</c>, copied by
/// <c>scripts/sync-site-engine.sh</c>, never edited here): every case runs against the C# validator and normalizer.
/// </summary>
public class SiteDocumentsVectorTests
{
    private static JsonArray Load(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream($"site-vectors.{name}.json")!;
        using var reader = new StreamReader(stream);
        return (JsonArray)SiteDocuments.Parse(reader.ReadToEnd())!;
    }

    private static readonly SiteCatalog Standard = SiteCatalog.Load();

    public static IEnumerable<object[]> ValidationCases() => Load("validation").Select(c => new object[] { ((JsonObject)c!)["name"]!.GetValue<string>() });
    public static IEnumerable<object[]> NormalizeCases() => Load("normalize").Select(c => new object[] { ((JsonObject)c!)["name"]!.GetValue<string>() });

    private static JsonObject Case(string file, string name) => (JsonObject)Load(file).Single(c => ((JsonObject)c!)["name"]!.GetValue<string>() == name)!;

    private static List<(string Path, string Code)> Expected(JsonNode errors) =>
        ((JsonArray)errors).Select(e => (e!["path"]!.GetValue<string>(), e["code"]!.GetValue<string>())).ToList();

    [Theory]
    [MemberData(nameof(ValidationCases))]
    public void Validation_vector(string name)
    {
        var c = Case("validation", name);
        var catalog = c["catalog"] is { } own ? SiteCatalog.FromNode(own) : Standard;
        SiteRefs? refs = c["refs"] is JsonObject r
            ? new SiteRefs(Ids(r["mediaIds"]), Ids(r["formIds"]), Ids(r["pageIds"]))
            : null;
        var actual = SiteDocuments.Validate(c["document"], catalog, refs).Select(e => (e.Path, e.Code)).ToList();
        Assert.Equal(Expected(c["errors"]!), actual);
    }

    private static IEnumerable<string> Ids(JsonNode? n) => n is JsonArray a ? a.Select(x => x!.GetValue<string>()) : [];

    [Fact]
    public void Validation_vectors_are_all_there() => Assert.True(Load("validation").Count >= 160);

    [Theory]
    [MemberData(nameof(NormalizeCases))]
    public void Normalize_vector(string name)
    {
        var c = Case("normalize", name);
        var normalized = SiteDocuments.Normalize(c["document"], Standard);
        Assert.True(JsonNode.DeepEquals(c["normalized"], normalized), $"expected {c["normalized"]?.ToJsonString()} but got {normalized?.ToJsonString()}");
        var actual = SiteDocuments.Validate(normalized, Standard).Select(e => (e.Path, e.Code)).ToList();
        Assert.Equal(Expected(c["errors"]!), actual);
    }
}
