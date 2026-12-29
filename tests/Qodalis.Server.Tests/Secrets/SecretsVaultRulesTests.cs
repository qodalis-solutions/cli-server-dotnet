using Qodalis.Server.Abstractions.Secrets;
using Qodalis.Server.Secrets;
using static Qodalis.Server.Tests.Secrets.SecretsFixtures;

namespace Qodalis.Server.Tests.Secrets;

/// <summary>The vault with rules (spec 1b.4): lists, counts, folders, the caller's view, scoped views, flows, settings, connections.</summary>
public sealed class SecretsVaultRulesTests : IDisposable
{
    private readonly SecretsTempDir _dir = new();
    private readonly List<QdSecrets> _started = [];

    public void Dispose()
    {
        foreach (var s in _started) s.Stop();
        _dir.Dispose();
    }

    private QdSecrets Make()
    {
        var s = new QdSecrets(new QdSecretsOptions { Store = new JsonFileSecretStore(_dir.File("secrets.json")), Keys = KeysOf(1), Logger = new SecretsTestLogger(), Usage = new QdSecretUsageStore(null) });
        _started.Add(s);
        return s;
    }

    private static QdSecretRule Rule(string kind, string id, params string[] actions) => new() { Subject = new QdSecretRuleSubject { Kind = kind, Id = id }, Actions = [.. actions] };

    private static readonly QdSecretPerson Ann = new() { UserId = "u-1", UserName = "ann", Groups = ["dev"] };
    private static readonly QdSecretPerson Bob = new() { UserId = "u-2", UserName = "bob", Groups = ["ops"] };
    private static readonly QdSecretPerson Root = new() { UserId = "u-0", UserName = "root", Admin = true };

    private async Task<QdSecrets> Seeded()
    {
        var s = Make();
        await s.StartAsync();
        await s.SetAsync("prod/db", "prod-db-value-1");
        await s.SetAsync("prod/api", "prod-api-value-1");
        await s.SetAsync("dev/db", "dev-db-value-11");
        await s.SetAsync("top", "top-level-value1");
        await s.PutFolderAsync("prod", new QdSecretFolderPut { Rules = [Rule("group", "dev", "read")] });
        return s;
    }

    [Fact]
    public async Task ASecretTheCallerMayNotReadIsAbsentFromListsCountsAndFolders_DescribeAnswersNothing_AdminSeesAll()
    {
        var s = await Seeded();
        var forBob = s.ForCaller(Bob);
        Assert.Equal(["dev/db", "top"], (await forBob.ListAsync()).Items.Select(i => i.Name));
        Assert.Equal(2, (await forBob.ListAsync()).Total);
        Assert.Null(await forBob.DescribeAsync("prod/db"));
        Assert.Equal(2, forBob.Overview().Total);
        Assert.Equal([("dev", 1)], forBob.Folders().Select(f => (f.Path, f.Count)));
        var forAnn = s.ForCaller(Ann);
        Assert.Equal(["dev/db", "prod/api", "prod/db", "top"], (await forAnn.ListAsync()).Items.Select(i => i.Name));
        Assert.Equal(4, forAnn.Overview().Total);
        Assert.Equal(4, (await s.ForCaller(Root).ListAsync()).Total);
        Assert.Equal(4, s.ForCaller(Root).Overview().Total);
    }

    [Fact]
    public async Task AServerWithNoRulesShowsEveryoneEverything_TheViewEqualsTheService()
    {
        var s = Make();
        await s.StartAsync();
        await s.SetAsync("a/one", "one-value-1111");
        await s.SetAsync("b", "bee-value-11111");
        Assert.Equal((await s.ListAsync()).Items.Select(i => i.Name), (await s.ForCaller(Bob).ListAsync()).Items.Select(i => i.Name));
        Assert.Equal(s.Folders(), s.ForCaller(Bob).Folders());
    }

    [Fact]
    public async Task WithoutARightTheViewAnswersNotFoundOrForbiddenAndChangesNothing()
    {
        var s = await Seeded();
        var forBob = s.ForCaller(Bob);
        // a secret that bob may not read is judged like a name that is not there: the folders above it refuse him, as they refuse a new name (re-review finding 2)
        Assert.Equal("forbidden", (await Assert.ThrowsAnyAsync<QdSecretException>(() => forBob.PutAsync("prod/db", new QdSecretPut { Value = "changed-by-bob-1" }))).Code);
        var forAnn = s.ForCaller(Ann);
        Assert.Equal("forbidden", (await Assert.ThrowsAnyAsync<QdSecretException>(() => forAnn.PutAsync("prod/db", new QdSecretPut { Value = "changed-by-ann-1" }))).Code);
        Assert.Equal("forbidden", (await Assert.ThrowsAnyAsync<QdSecretException>(() => forAnn.DeleteAsync("prod/db"))).Code);
        Assert.Equal("forbidden", (await Assert.ThrowsAnyAsync<QdSecretException>(() => forAnn.GetAsync("prod/db"))).Code);
        Assert.Equal("forbidden", (await Assert.ThrowsAnyAsync<QdSecretException>(() => forAnn.PutAsync("prod/new", new QdSecretPut { Value = "created-by-ann-1" }))).Code);
        Assert.Equal("not_found", (await Assert.ThrowsAnyAsync<QdSecretException>(() => forBob.DeleteAsync("prod/db"))).Code);
        Assert.Equal("prod-db-value-1", s.Get("prod/db"));
        // a place without rules above it is free
        Assert.Equal("free/new", (await forBob.PutAsync("free/new", new QdSecretPut { Value = "free-new-value-1" })).Name);
    }

    [Fact]
    public async Task RulesOnASecretAddToThoseOfItsFolders_InheritFalseCutsTheChain_DeletingNeedsTheAdminAction()
    {
        var s = await Seeded();
        await s.SetRulesAsync("prod/db", [Rule("user", "bob", "admin")], false);
        var forBob = s.ForCaller(Bob);
        Assert.Equal("prod/db", (await forBob.DescribeAsync("prod/db"))?.Name);
        Assert.Null(await forBob.DescribeAsync("prod/api"));
        // the group rule of the folder no longer applies to prod/db: ann is refused there
        Assert.Null(await s.ForCaller(Ann).DescribeAsync("prod/db"));
        Assert.True(await forBob.DeleteAsync("prod/db"));
    }

    [Fact]
    public async Task APlugin_SharedSecretsAsIn12_UnlessAFolderCutsTheChain_ThenOnlyAUseRuleOrOwnershipLetsItIn()
    {
        var s = await Seeded();
        Assert.Equal("prod-db-value-1", s.Scoped("weather").Get("prod/db"));
        await s.PutFolderAsync("prod", new QdSecretFolderPut { Rules = [Rule("plugin", "weather", "use")], Inherit = false });
        Assert.Equal("prod-db-value-1", s.Scoped("weather").Get("prod/db"));
        Assert.Null(s.Scoped("mailer").Get("prod/db"));
        Assert.Null(s.Scoped("mailer").Resolve("secret://prod/db"));
        Assert.DoesNotContain("prod/db", (await s.Scoped("mailer").ListAsync()).Items.Select(i => i.Name));
        Assert.Contains("prod/db", (await s.Scoped("weather").ListAsync()).Items.Select(i => i.Name));
        Assert.Equal("top-level-value1", s.Scoped("mailer").Get("top"));
    }

    [Fact]
    public async Task AFlowAndASettingGoThroughTheSameRules_AndAConnectionCountsAsConnectionName()
    {
        var s = await Seeded();
        await s.PutFolderAsync("prod", new QdSecretFolderPut
        {
            Rules = [Rule("flow", "f-1", "use"), Rule("plugin", "weather", "use"), Rule("plugin", "connection:main", "use")],
            Inherit = false,
        });
        Assert.Equal("prod-db-value-1", s.Use("flow:f-1").Get("prod/db"));
        Assert.Null(s.Use("flow:f-2").Get("prod/db"));
        Assert.Null(s.Use("flow").Resolve("secret://prod/db"));
        Assert.Equal("prod-db-value-1", s.Use("setting:weather/api/key").Get("prod/db"));
        Assert.Null(s.Use("setting:mailer/smtp/password").Get("prod/db"));
        Assert.Equal("prod-db-value-1", s.Use("connection:main").Get("prod/db"));
        Assert.Null(s.Use("connection:other").Get("prod/db"));
        // a denied read is not a use
        Assert.Equal(["connection:main", "flow:f-1", "setting:weather/api/key"], s.UsageOf("prod/db").Select(r => r.Consumer).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task ManagedSecretsTakeNoRulesAndAreNeverCutOffFromTheirSetting()
    {
        var s = Make();
        await s.StartAsync();
        await s.SetAsync("config:p:s:k", "managed-value-11", new QdSecretSetOptions { Managed = true, OwnerSet = true, Owner = null });
        Assert.Equal("managed", (await Assert.ThrowsAnyAsync<QdSecretException>(() => s.SetRulesAsync("config:p:s:k", [Rule("user", "ann", "read")]))).Code);
        await s.PutFolderAsync("x", new QdSecretFolderPut { Rules = [], Inherit = false });
        Assert.Equal("managed-value-11", s.Use("setting:p/s/k").Get("config:p:s:k"));
    }

    [Fact]
    public async Task RulesAreValidatedAndKeptAcrossARestart()
    {
        var s = await Seeded();
        Assert.Equal("invalid", (await Assert.ThrowsAnyAsync<QdSecretException>(() => s.SetRulesAsync("prod/db", [Rule("robot", "x", "read")]))).Code);
        Assert.Equal("invalid", (await Assert.ThrowsAnyAsync<QdSecretException>(() => s.SetRulesAsync("prod/db", [Rule("user", "x", "fly")]))).Code);
        await s.SetRulesAsync("prod/db", [Rule("user", "ann", "write", "read")]);
        s.Stop();
        var again = Make();
        await again.StartAsync();
        Assert.Equal(
            [("user", "ann", "read,write", "secret", "prod/db"), ("group", "dev", "read", "folder", "prod")],
            again.ExplainAccess("prod/db").Rules.Select(r => (r.Subject.Kind, r.Subject.Id, string.Join(",", r.Actions), r.Origin.Kind, r.Origin.Path)));
    }
}
