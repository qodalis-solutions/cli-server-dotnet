using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Plugins;

namespace Qodalis.Server.Tests;

/// <summary>
/// The shared test vectors of the plugin setup plan (<c>fixtures/plugin-setup-vectors.json</c>, copied from
/// web-cli/docs/superpowers/specs/2026-12-30-plugin-setup-vectors.json): the same file runs on every server.
/// </summary>
public class PluginSetupVectorsTests
{
    private static readonly JsonObject Vectors = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "plugin-setup-vectors.json")))!.AsObject();

    public static IEnumerable<object[]> Plans() => Vectors["plans"]!.AsArray().Select(v => new object[] { v!["name"]!.GetValue<string>() });

    internal static QdPluginSetupPlanOptions OptionsOf(JsonObject? o) => new()
    {
        UsersPlugin = o?["usersPlugin"]?.GetValue<bool>() ?? false,
        CanUpdateGroups = o?["canUpdateGroups"]?.GetValue<bool>() ?? true,
        Held = o?["held"] is JsonArray held ? [.. held.Select(h => h!.GetValue<string>())] : null,
    };

    [Theory]
    [MemberData(nameof(Plans))]
    public void Plan(string name)
    {
        var vector = Vectors["plans"]!.AsArray().OfType<JsonObject>().Single(p => p["name"]!.GetValue<string>() == name);
        var plan = QdPluginSetup.Plan(vector["qodalis"], OptionsOf(vector["options"] as JsonObject));
        var expected = vector["expected"]!.AsObject();
        Assert.Equal(expected["hasSetup"]!.GetValue<bool>(), plan.HasSetup);
        var steps = expected["steps"]!.AsArray().Select(s => (s!["id"]!.GetValue<string>(), string.Join(",", s["keys"]!.AsArray().Select(k => k!.GetValue<string>())))).ToList();
        Assert.Equal(steps, plan.Steps.Select(s => (s.Id, string.Join(",", s.Keys))).ToList());
    }

    [Fact]
    public void AMalformedBlockIsIgnoredAndSaysWhy()
    {
        var reasons = new List<string>();
        Assert.Null(QdPluginSetup.Parse(JsonNode.Parse("{\"intro\":3}"), reasons.Add));
        Assert.Null(QdPluginSetup.Parse(JsonValue.Create("x"), reasons.Add));
        Assert.Equal(2, reasons.Count);
        Assert.Null(QdPluginSetup.Parse(null));
    }

    [Fact]
    public void KeepsTheFieldsAndDropsDuplicatesAndUnknownOnes()
    {
        var parsed = QdPluginSetup.Parse(JsonNode.Parse("""{"intro":"hi","intros":{"ro":"salut"},"docs":"https://a.example/x","extra":1,"permissions":[{"name":"a:b","groups":["users","users"]},{"name":"a:b"}]}"""))!;
        Assert.Equal("hi", parsed.Intro);
        Assert.Equal("salut", parsed.Intros!["ro"]);
        Assert.Equal("https://a.example/x", parsed.Docs);
        var permission = Assert.Single(parsed.Permissions!);
        Assert.Equal("a:b", permission.Name);
        Assert.Equal(["users"], permission.Groups);
    }

    [Fact]
    public void RejectsAnIntroOfMoreThan500Characters()
    {
        Assert.Null(QdPluginSetup.Parse(JsonNode.Parse($"{{\"intro\":\"{new string('x', 501)}\"}}")));
        Assert.Equal(500, QdPluginSetup.Parse(JsonNode.Parse($"{{\"intro\":\"{new string('x', 500)}\"}}"))!.Intro!.Length);
    }
}
