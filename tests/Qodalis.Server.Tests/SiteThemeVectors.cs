using System.Reflection;
using System.Text.Json.Nodes;

namespace Qodalis.Server.Tests;

/// <summary>Loads a file of the engine's <c>vectors/site-theme</c> (copied by <c>scripts/sync-site-engine.sh</c>, never edited) as a JSON array or object.</summary>
internal static class SiteThemeVectors
{
    public static JsonNode Load(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream($"site-vectors.site-theme.{name}.json")
            ?? throw new InvalidOperationException($"the vector file {name} is not embedded");
        using var reader = new StreamReader(stream);
        return JsonNode.Parse(reader.ReadToEnd(), documentOptions: new System.Text.Json.JsonDocumentOptions { MaxDepth = 4096 })!;
    }

    /// <summary>The cases of a vector file that is an array, as xunit rows: the index and the name (shown in the test report).</summary>
    public static IEnumerable<object[]> Rows(string name) =>
        ((JsonArray)Load(name)).Select((c, i) => new object[] { i, ((JsonObject)c!)["name"]!.GetValue<string>() });

    public static JsonObject Case(string file, int index) => (JsonObject)((JsonArray)Load(file))[index]!;

    public static string[] Strings(JsonNode? node) => node is JsonArray a ? a.Select(x => x!.GetValue<string>()).ToArray() : [];
}
