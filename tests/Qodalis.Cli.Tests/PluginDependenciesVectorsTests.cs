using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Plugins;
using R = Qodalis.Cli.Abstractions.Plugins.CliPluginDependencyResolver;

namespace Qodalis.Cli.Tests;

/// <summary>
/// The shared test vectors of plugin dependencies (<c>fixtures/plugin-dependencies-vectors.json</c>, copied from
/// web-cli/docs/superpowers/specs/2026-12-02-plugin-dependencies-vectors.json): the same file runs on the Node and
/// Python servers.
/// </summary>
public class PluginDependenciesVectorsTests
{
    private static readonly JsonObject Vectors = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "plugin-dependencies-vectors.json")))!.AsObject();

    private static string S(JsonNode? node) => node!.GetValue<string>();

    public static IEnumerable<object[]> Normalize() => Vectors["normalize"]!.AsArray().Select(v => new object[] { S(v!["input"]), S(v["output"]) });

    public static IEnumerable<object[]> Ranges() =>
        Vectors["ranges"]!.AsArray().Select(v => new object[] { S(v!["range"]), S(v["version"]), v["satisfies"]!.GetValue<bool>() });

    public static IEnumerable<object[]> InvalidRanges() => Vectors["invalidRanges"]!.AsArray().Select(v => new object[] { S(v) });

    public static IEnumerable<object[]> Scenarios() => Vectors["resolution"]!["scenarios"]!.AsArray().Select(v => new object[] { S(v!["name"]) });

    [Theory]
    [MemberData(nameof(Normalize))]
    public void NormalizesVersions(string input, string output) => Assert.Equal(output, R.NormalizeVersion(input));

    [Theory]
    [MemberData(nameof(Ranges))]
    public void Ranges_(string range, string version, bool satisfies) => Assert.Equal(satisfies, R.Satisfies(version, range));

    [Theory]
    [MemberData(nameof(InvalidRanges))]
    public void InvalidRanges_(string range)
    {
        Assert.False(R.IsValidRange(range));
        Assert.False(R.Satisfies("1.0.0", range));
    }

    /// <summary>A vectors plugin with the defaults: version 1.0.0, order 50, source code.</summary>
    internal static CliPluginGraphNode NodeOf(JsonObject p) => new()
    {
        Id = S(p["id"]),
        Version = p["version"] is JsonValue v ? v.GetValue<string>() : "1.0.0",
        Order = p["order"] is JsonValue o ? o.GetValue<int>() : 50,
        Source = p["source"] is JsonValue s ? s.GetValue<string>() : "code",
        Dependencies = R.DeclarationOf(p),
    };

    [Theory]
    [MemberData(nameof(Scenarios))]
    public void Resolution(string name)
    {
        var scenario = Vectors["resolution"]!["scenarios"]!.AsArray().OfType<JsonObject>().Single(s => S(s["name"]) == name);
        var plugins = scenario["plugins"]!.AsArray().OfType<JsonObject>().Select(NodeOf).ToList();
        var host = (scenario["host"] as JsonArray)?.OfType<JsonObject>()
            .Select(h => new CliPluginGraphHost(S(h["id"]), h["version"] is JsonValue v ? v.GetValue<string>() : null)).ToList() ?? [];
        var failAtLoad = (scenario["failAtLoad"] as JsonArray)?.Select(S).ToHashSet() ?? [];
        var expected = scenario["expected"]!.AsObject();

        // Loads in order like the server does: a plugin whose hard dependency did not load is not-loaded
        var resolution = R.Resolve(plugins, host);
        var status = resolution.Blocked.Keys.ToDictionary(id => id, _ => "needs-dependencies");
        var notLoaded = new List<string>();
        var hostIds = host.Select(h => h.Id).ToHashSet();
        foreach (var i in resolution.Indexes)
        {
            var id = plugins[i].Id;
            var atLoad = R.AtLoad(resolution.Plugins[i].Dependencies, x => status.GetValueOrDefault(x) == "loaded", hostIds.Contains);
            if (atLoad.Any(d => d.Status == CliPluginDependencyStatuses.NotLoaded))
            {
                status[id] = "needs-dependencies";
                notLoaded.Add(id);
            }
            else status[id] = failAtLoad.Contains(id) ? "failed" : "loaded";
        }

        Assert.Equal(expected["order"]!.AsArray().Select(S), resolution.Order);
        var expectedBlocked = expected["blocked"]!.AsObject()
            .Select(kv => $"{kv.Key}=" + string.Join(",", kv.Value!.AsArray().Select(d => $"{S(d!["id"])}:{S(d["status"])}"))).Order(StringComparer.Ordinal);
        var blocked = resolution.Blocked.Select(kv => $"{kv.Key}=" + string.Join(",", kv.Value.Select(d => $"{d.Id}:{d.Status}"))).Order(StringComparer.Ordinal);
        Assert.Equal(expectedBlocked, blocked);
        if (expected["effectiveOrder"] is JsonObject effective)
            foreach (var (id, order) in effective) Assert.Equal(order!.GetValue<int>(), resolution.EffectiveOrder[id]);
        Assert.Equal((expected["notLoaded"] as JsonArray)?.Select(S).ToList() ?? [], notLoaded);
    }

    [Fact]
    public void ComparesVersionsBySemverPrecedence()
    {
        Assert.Equal(1, R.CompareVersions("1.0.0-beta.100", "1.0.0-beta.36"));
        Assert.Equal(1, R.CompareVersions("1.0.0", "1.0.0-rc.1"));
        Assert.Equal(0, R.CompareVersions("1.0.0b35", "1.0.0-beta.35"));
        Assert.Equal(-1, R.CompareVersions("not-a-version", "0.0.1"));
    }

    [Fact]
    public void NormalizesDeclarations_TheEntryWinsPerField_TheBeforeFormAsAString_BadValuesKeptAsInvalid()
    {
        var d = R.Normalize(
            R.DeclarationOf(JsonNode.Parse("""{ "requires": { "a": "*" }, "optional": { "s": "*" }, "provides": ["x"] }""")),
            R.DeclarationOf(JsonNode.Parse("""{ "requires": { "users": { "range": ">=1.0", "order": "before" }, "b": { "range": 5 }, "c": 7 }, "provides": ["Bad Name", "ok.cap"] }""")));
        Assert.Equal(new Dictionary<string, string> { ["users"] = "before:>=1.0", ["b"] = "invalid", ["c"] = "invalid" }, d.Requires);
        Assert.Equal(new Dictionary<string, string> { ["s"] = "*" }, d.Optional);
        Assert.Empty(d.RequiresCapability);
        Assert.Equal(["ok.cap"], d.Provides);
    }

    [Fact]
    public void NormalizesTheTypedDeclarations_ANullFieldKeepsTheEarlierOne()
    {
        var d = R.Normalize(
            new CliPluginDependencyDeclaration { Requires = new Dictionary<string, string> { ["users"] = " before:* " }, Provides = ["store"] },
            new CliPluginDependencyDeclaration { Optional = new Dictionary<string, string> { ["search"] = "*" }, RequiresCapability = ["messaging.email", "messaging.email"] });
        Assert.Equal(new Dictionary<string, string> { ["users"] = "before:*" }, d.Requires);
        Assert.Equal(new Dictionary<string, string> { ["search"] = "*" }, d.Optional);
        Assert.Equal(["messaging.email"], d.RequiresCapability);
        Assert.Equal(["store"], d.Provides);
        Assert.True(R.HasDependencies(d));
        Assert.False(R.HasDependencies(R.Normalize()));
    }

    [Fact]
    public void MarksInvalidIds_Capabilities_AndTheInvalidForm_AsInvalid()
    {
        var r = R.Resolve([
            new CliPluginGraphNode
            {
                Id = "a",
                Dependencies = R.DeclarationOf(JsonNode.Parse("""{ "requires": { "Bad Id": "*", "b": 7 }, "requiresCapability": ["NOPE"] }""")),
            },
            new CliPluginGraphNode { Id = "b" },
        ]);
        Assert.Equal(["Bad Id:invalid", "b:invalid", "NOPE:invalid"], r.Blocked["a"].Select(d => $"{d.Id}:{d.Status}"));
    }

    [Fact]
    public void AcceptsTheBeforeStringForm_AndReportsDependents()
    {
        var r = R.Resolve([
            new CliPluginGraphNode { Id = "users", Order = 10, Version = "1.0.0" },
            new CliPluginGraphNode { Id = "users-postgres", Order = 5, Dependencies = new() { Requires = new Dictionary<string, string> { ["users"] = "before:>=1.0" } } },
            new CliPluginGraphNode { Id = "portal", Dependencies = new() { RequiresCapability = ["users"] } },
        ]);
        Assert.Equal(["users-postgres", "users", "portal"], r.Order);
        Assert.Equal(["users-postgres", "portal"], r.Plugins[0].Dependents);
        var d = Assert.Single(r.Plugins[1].Dependencies);
        Assert.Equal(
            """{"kind":"requires","id":"users","range":">=1.0","order":"before","status":"ok","version":"1.0.0"}""",
            JsonSerializer.Serialize(d, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
    }

    [Fact]
    public void DescribesTheProblemsInOneLine()
    {
        var r = R.Resolve([
            new CliPluginGraphNode { Id = "store", Dependencies = new() { Requires = new Dictionary<string, string> { ["contacts"] = "*", ["messaging"] = ">=1.2" } } },
            new CliPluginGraphNode { Id = "messaging", Version = "1.1.0" },
        ]);
        Assert.Equal("contacts (missing), messaging >=1.2 (found 1.1.0)", R.Problems(r.Blocked["store"]));
        // never an optional dependency, present or not
        var withOptional = R.Resolve([
            new CliPluginGraphNode
            {
                Id = "store",
                Dependencies = new() { Requires = new Dictionary<string, string> { ["contacts"] = ">=1.2" }, Optional = new Dictionary<string, string> { ["search"] = "*" } },
            },
        ]);
        Assert.Equal("contacts >=1.2 (missing)", R.Problems(withOptional.Plugins[0].Dependencies));
        Assert.Equal(["contacts"], R.Blocking(withOptional.Plugins[0].Dependencies).Select(d => d.Id));
        Assert.Equal(["needs contacts: not installed", "needs messaging >=1.2: 1.1.0 is installed"], r.Blocked["store"].Select(d => d.Message));
    }

    [Fact]
    public void DerivesTheIdOfAHostPackage()
    {
        Assert.Equal("users", R.PluginIdOfPackage("@qodalis/cli-server-plugin-users"));
        Assert.Equal("users-postgres", R.PluginIdOfPackage("qodalis-cli-server-plugin-users-postgres"));
        Assert.Equal("users-postgres", R.PluginIdOfPackage("Qodalis.Cli.Plugin.Users.Postgres"));
        Assert.Equal("billing", R.PluginIdOfPackage("@acme/billing"));
    }
}
