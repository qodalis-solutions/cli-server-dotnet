using System.Text.Json;
using Qodalis.Server.Abstractions.Secrets;
using Qodalis.Server.Secrets;
using static Qodalis.Server.Tests.Secrets.SecretsFixtures;

namespace Qodalis.Server.Tests.Secrets;

/// <summary>The one decision of the vault's access rules (spec 1b.4): the rule table of the shared fixture, byte for byte the cases of the Node server.</summary>
public sealed class SecretsAccessRulesTests
{
    public static IEnumerable<object[]> Cases() =>
        Section("secretRules").GetProperty("cases").EnumerateArray().Select((c, i) => new object[] { i, c.GetProperty("name").GetString()! });

    [Fact]
    public void TheImplicationsAreThoseOfTheFixture()
    {
        var expected = Section("secretRules").GetProperty("implies").EnumerateObject()
            .ToDictionary(p => p.Name, p => p.Value.EnumerateArray().Select(v => v.GetString()!).ToArray());
        Assert.Equal(expected.Keys.OrderBy(k => k), QdSecretAccess.Implies.Keys.OrderBy(k => k));
        foreach (var (action, implied) in expected) Assert.Equal(implied, QdSecretAccess.Implies[action]);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void TheDecisionIsTheOneOfTheFixture(int index, string name)
    {
        _ = name;
        var c = Section("secretRules").GetProperty("cases")[index];
        var levels = c.GetProperty("levels").EnumerateArray().Select(l => new QdSecretLevel(
            l.GetProperty("path").GetString()!, l.GetProperty("rules").EnumerateArray().Select(RuleOf).ToList(), l.GetProperty("inherit").GetBoolean())).ToList();
        var s = c.GetProperty("subject");
        QdSecretSubject subject = s.GetProperty("kind").GetString() == "person"
            ? new QdSecretPerson
            {
                UserId = Str(s, "userId"), UserName = Str(s, "userName"), TokenId = Str(s, "tokenId"),
                Groups = s.TryGetProperty("groups", out var g) && g.ValueKind == JsonValueKind.Array ? g.EnumerateArray().Select(x => x.GetString()!).ToList() : null,
                Admin = s.GetProperty("admin").GetBoolean(),
            }
            : new QdSecretMachine(s.GetProperty("kind").GetString()!, s.GetProperty("id").GetString()!);
        var owner = c.TryGetProperty("owner", out var o) && o.ValueKind == JsonValueKind.String ? o.GetString() : null;
        var managed = c.TryGetProperty("managed", out var m) && m.ValueKind == JsonValueKind.True;
        var got = QdSecretAccess.Evaluate(levels, subject, c.GetProperty("action").GetString()!, owner, managed);
        Assert.Equal((c.GetProperty("allowed").GetBoolean(), c.GetProperty("reason").GetString()), (got.Allowed, got.Reason));
        Assert.Equal(c.GetProperty("effective").EnumerateArray().Select(x => x.GetString()!), got.Effective);
    }

    private static string? Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static QdSecretRule RuleOf(JsonElement r) => new()
    {
        Subject = new QdSecretRuleSubject { Kind = r.GetProperty("subject").GetProperty("kind").GetString()!, Id = r.GetProperty("subject").GetProperty("id").GetString()! },
        Actions = r.GetProperty("actions").EnumerateArray().Select(a => a.GetString()!).ToList(),
    };

    [Fact]
    public void AConsumerStringStandsForAPluginOrAFlow()
    {
        Assert.Equal(new QdSecretMachine("flow", "f-1"), QdSecretAccess.SubjectOfConsumer("flow:f-1"));
        Assert.Equal(new QdSecretMachine("plugin", "weather"), QdSecretAccess.SubjectOfConsumer("plugin:weather"));
        Assert.Equal(new QdSecretMachine("plugin", "weather"), QdSecretAccess.SubjectOfConsumer("setting:weather/api/key"));
        Assert.Equal(new QdSecretMachine("plugin", "connection:main"), QdSecretAccess.SubjectOfConsumer("connection:main"));
        Assert.Equal(new QdSecretMachine("flow", ""), QdSecretAccess.SubjectOfConsumer("flow"));
    }

    [Fact]
    public void TheRulesOfAWriteAreChecked_AtMost100_KnownKinds_IdsOf1To200Characters_KnownActions_InTheOrderOfTheActionList()
    {
        string? Problem(object value) => QdSecretAccess.CheckRules(JsonSerializer.SerializeToNode(value)) is { Problem: { } p } ? p : null;
        Assert.Equal("rules is a list", QdSecretAccess.CheckRules(null).Problem);
        Assert.Equal("at most 100 rules", Problem(Enumerable.Range(0, 101).Select(_ => new { subject = new { kind = "user", id = "a" }, actions = new[] { "read" } }).ToArray()));
        Assert.Equal("rules.0.subject.kind is one of user, group, plugin, flow, token", Problem(new[] { new { subject = new { kind = "robot", id = "x" }, actions = new[] { "read" } } }));
        Assert.Equal("rules.0.subject.id is a name of 1 to 200 characters", Problem(new[] { new { subject = new { kind = "user", id = "" }, actions = new[] { "read" } } }));
        Assert.Equal("rules.0.actions lists some of use, read, reveal, write, admin", Problem(new[] { new { subject = new { kind = "user", id = "x" }, actions = new[] { "fly" } } }));
        var ok = QdSecretAccess.CheckRules(JsonSerializer.SerializeToNode(new[] { new { subject = new { kind = "user", id = "ann" }, actions = new[] { "write", "read" } } }));
        Assert.Null(ok.Problem);
        Assert.Equal(["read", "write"], ok.Rules![0].Actions);
    }
}
