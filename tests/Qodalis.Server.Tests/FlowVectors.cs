using System.Reflection;
using System.Text.Json.Nodes;
using Xunit.Abstractions;

namespace Qodalis.Server.Tests;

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

    /// <summary>
    /// Equality of an expected value of a vector file and the actual one, with numbers compared by their JSON TEXT where it matters: a number that is integral and
    /// within the safe integer range (|n| &lt;= 2^53-1) must be written without a fraction or an exponent (<c>1400</c>, never <c>1400.0</c> or <c>1.4E+3</c>), as Node's
    /// <c>JSON.stringify</c> writes it. Other numbers are compared by value. Objects are compared regardless of key order.
    /// </summary>
    public static bool Same(JsonNode? expected, JsonNode? actual)
    {
        if (expected == null || actual == null) return expected == null && actual == null;
        if (Qodalis.Server.Expressions.FlowExpression.IsNumber(expected, out var e))
        {
            if (!Qodalis.Server.Expressions.FlowExpression.IsNumber(actual, out var a) || a != e) return false;
            return !(a == Math.Floor(a) && Math.Abs(a) <= 9007199254740991d) || actual.ToJsonString() == ((long)a).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        if (expected is JsonArray xe)
        {
            if (actual is not JsonArray xa || xe.Count != xa.Count) return false;
            for (var i = 0; i < xe.Count; i++) if (!Same(xe[i], xa[i])) return false;
            return true;
        }
        if (expected is JsonObject oe)
        {
            if (actual is not JsonObject oa || oe.Count != oa.Count) return false;
            foreach (var (key, value) in oe) if (!oa.TryGetPropertyValue(key, out var other) || !Same(value, other)) return false;
            return true;
        }
        return Qodalis.Server.Expressions.FlowExpression.DeepEqual(expected, actual);
    }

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
