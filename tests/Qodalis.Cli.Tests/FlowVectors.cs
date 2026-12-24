using System.Reflection;
using System.Text.Json.Nodes;
using Xunit.Abstractions;

namespace Qodalis.Cli.Tests;

/// <summary>One case of a shared vector file: the theory row's display name is the case's name.</summary>
public sealed class FlowVectorCase : IXunitSerializable
{
    private string _file = "";
    private int _index;

    public FlowVectorCase() { }

    public FlowVectorCase(string file, int index)
    {
        _file = file;
        _index = index;
    }

    public JsonObject Case => (JsonObject)((JsonArray)FlowVectors.Load(_file)["cases"]!)[_index]!;

    public string Name => (string)Case["name"]!;

    public override string ToString() => Name;

    public void Deserialize(IXunitSerializationInfo info)
    {
        _file = info.GetValue<string>("file");
        _index = info.GetValue<int>("index");
    }

    public void Serialize(IXunitSerializationInfo info)
    {
        info.AddValue("file", _file);
        info.AddValue("index", _index);
    }
}

public static class FlowVectors
{
    public const string Expression = "2026-12-24-flows-expression-vectors.json";
    public const string Validation = "2026-12-24-flows-validation-vectors.json";

    private static readonly Dictionary<string, JsonObject> Files = new();

    public static JsonObject Load(string file)
    {
        lock (Files)
        {
            if (Files.TryGetValue(file, out var cached)) return cached;
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("flows-vectors." + file) ?? throw new FileNotFoundException(file);
            return Files[file] = (JsonObject)JsonNode.Parse(stream)!;
        }
    }

    public static IEnumerable<object[]> Rows(string file)
    {
        var count = ((JsonArray)Load(file)["cases"]!).Count;
        for (var i = 0; i < count; i++) yield return [new FlowVectorCase(file, i)];
    }
}
