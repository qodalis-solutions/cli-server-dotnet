using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Qodalis.Cli.Plugin.Identity;
using Qodalis.Cli.Plugin.Identity.GitHub;
using Qodalis.Cli.Plugin.Users.EfCore;
using Qodalis.Cli.Services;
using Qodalis.Cli.Tests.Helpers;

namespace Qodalis.Cli.Tests;

/// <summary>The attempt cookie against vectors produced by the Node implementation, the return-to rules, the stores and the GitHub provider.</summary>
public class IdentityUnitTests
{
    // Produced by the Node server (cli-server-node plugins/identity/cookie.ts) with the secret below
    private const string NodeSecret = "qcli-test-secret-do-not-use";
    private const string NodeKeyHex = "13cdaad7559b4ffb8dd2a4fdae815b1ce6bf7b8bda7a0e4ae0ddbbe10cbf0680";
    private const string NodeLinkCookie =
        "v1.MnLr4ldCfO1Mz04nGVQC6ou7CHOQfTBSC62BT4ElzYU6pyoOMihL9yBX1QZ2uAHtRqp41kbcViZ_bGmgWEMOzxIx9b1mIMLBh6faaNiKlrKlpuiVAnomCAz-Rx4Wgxg2SoJSEqFUABwb00xPJsCt9Oi04J3GmY5Ztq8_5YTo-tcD-rmzYa3l8K0eG7v0eGUnp7ZKy4ZK-6Xvee5MXbNGTVZkGZ-xFXBMBMkzsm_UqjJ3efD4r0_qUrl_aI2cUcy19galVUnDuCYTpZZf-A";
    private const string NodeSignInCookie =
        "v1.dd4py3qNevdGMxRMvLlQLncyHEu9mXP4biY2DWjDiTuMV-8BqSxkGKWvkzT_juY6-bVVWwdTX28_5xn1gLst2wU3F3c2uvbwtemiMV88ttidkwAujP_xwPp_ddy1UlJtigwzgc1lLleQcCjNWnDutbkDB9uTfx6geXULu5NGlUlOyLoz";

    private static readonly IdentityAttempt LinkAttempt = new("S4t3-state_value", "V3rifier_value-0123456789", "github", "/qcli/admin/?a=1&b=é#x", "link", "user-42", 4102444800000);

    [Fact]
    public void Key_IsHkdfSha256_OfTheSecret_LikeNode() =>
        Assert.Equal(NodeKeyHex, Convert.ToHexString(IdentityCookie.DeriveKey(NodeSecret)).ToLowerInvariant());

    [Fact]
    public void ACookieSealedByNode_Opens()
    {
        var key = IdentityCookie.DeriveKey(NodeSecret);
        Assert.Equal(LinkAttempt, IdentityCookie.Open(key, NodeLinkCookie));
        Assert.Equal(new IdentityAttempt("abc", "def", "github", "/x", "signin", null, 4102444800000), IdentityCookie.Open(key, NodeSignInCookie));
    }

    [Fact]
    public void ACookieSealedByNode_DoesNotOpenWithAnotherSecret_OrAfterATamper()
    {
        Assert.Null(IdentityCookie.Open(IdentityCookie.DeriveKey("another"), NodeLinkCookie));
        var key = IdentityCookie.DeriveKey(NodeSecret);
        var chars = NodeLinkCookie.ToCharArray();
        chars[20] = chars[20] == 'A' ? 'B' : 'A';
        Assert.Null(IdentityCookie.Open(key, new string(chars)));
        Assert.Null(IdentityCookie.Open(key, "v2." + NodeLinkCookie[3..]));
        Assert.Null(IdentityCookie.Open(key, NodeLinkCookie[3..]));
        Assert.Null(IdentityCookie.Open(key, "v1.AAAA"));
        Assert.Null(IdentityCookie.Open(key, "v1.!!!not base64!!!"));
        Assert.Null(IdentityCookie.Open(key, ""));
        Assert.Null(IdentityCookie.Open(key, null));
    }

    [Fact]
    public void TheSealedValue_HasTheContractsShape_AndTheJsonIsNodesJson()
    {
        var json = Encoding.UTF8.GetString(IdentityCookie.Json(LinkAttempt));
        Assert.Equal("""{"state":"S4t3-state_value","verifier":"V3rifier_value-0123456789","provider":"github","returnTo":"/qcli/admin/?a=1&b=é#x","mode":"link","userId":"user-42","exp":4102444800000}""", json);
        var withoutUser = Encoding.UTF8.GetString(IdentityCookie.Json(LinkAttempt with { UserId = null, Mode = "signin" }));
        Assert.DoesNotContain("userId", withoutUser);
        var key = IdentityCookie.DeriveKey(NodeSecret);
        var sealedValue = IdentityCookie.Seal(key, LinkAttempt);
        Assert.StartsWith("v1.", sealedValue);
        Assert.DoesNotContain('=', sealedValue);
        Assert.DoesNotContain('+', sealedValue);
        Assert.DoesNotContain('/', sealedValue);
        // iv (12) + ciphertext + tag (16)
        var raw = System.Buffers.Text.Base64Url.DecodeFromChars(sealedValue.AsSpan(3));
        Assert.Equal(12 + Encoding.UTF8.GetByteCount(json) + 16, raw.Length);
        Assert.Equal(LinkAttempt, IdentityCookie.Open(key, sealedValue));
        Assert.NotEqual(sealedValue, IdentityCookie.Seal(key, LinkAttempt));
    }

    [Fact]
    public void TheCookieIsBoundToItsName_AndOtherShapesAreRefused()
    {
        var key = IdentityCookie.DeriveKey(NodeSecret);
        Assert.Equal("abc", IdentityCookie.Read("a=1; qcli_identity=abc; b=2", "qcli_identity"));
        Assert.Null(IdentityCookie.Read("xqcli_identity=abc", "qcli_identity"));
        Assert.Null(IdentityCookie.Read(null, "qcli_identity"));
        Assert.Equal(43, IdentityCookie.RandomToken().Length);
        // RFC 7636 appendix B
        Assert.Equal("E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM", IdentityCookie.PkceChallenge("dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk"));
        Assert.True(IdentityCookie.SafeEqual("same", "same"));
        Assert.False(IdentityCookie.SafeEqual("same", "sama"));
        Assert.False(IdentityCookie.SafeEqual("short", "a much longer value"));
        Assert.NotNull(key);
    }

    // ----------------------------------------------------------- return-to

    [Theory]
    [InlineData("/x", true)]
    [InlineData("/", true)]
    [InlineData("/a/b?c=d#e", true)]
    [InlineData("//x", false)]
    [InlineData("/\\x", false)]
    [InlineData("x", false)]
    [InlineData("", false)]
    [InlineData("/a b", false)]
    [InlineData("/a\tb", false)]
    [InlineData("/a\u007fb", false)]
    [InlineData("https://allowed.example/x", true)]
    [InlineData("HTTPS://ALLOWED.example:443/x", true)]
    [InlineData("https://allowed.example:8443/x", false)]
    [InlineData("http://allowed.example/x", false)]
    [InlineData("https://user@allowed.example/x", false)]
    [InlineData("https://user:pw@allowed.example/x", false)]
    [InlineData("https://other.example/x", false)]
    [InlineData("ftp://allowed.example/x", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("https:allowed.example", false)]
    public void ReturnTo_Rules(string value, bool valid)
    {
        var allowed = IdentityReturnTo.NormalizeOrigins(["https://allowed.example/", "not a url", "ftp://x.example", "https://allowed.example"]);
        Assert.Equal(["https://allowed.example"], allowed);
        Assert.Equal(valid ? value : null, IdentityReturnTo.Validate(value, allowed));
    }

    [Fact]
    public void ReturnTo_TooLong_IsInvalid()
    {
        Assert.NotNull(IdentityReturnTo.Validate("/" + new string('a', 2047), []));
        Assert.Null(IdentityReturnTo.Validate("/" + new string('a', 2048), []));
    }

    [Theory]
    [InlineData("/x", "/x?identityError=e&provider=github")]
    [InlineData("/x?a=1", "/x?a=1&identityError=e&provider=github")]
    [InlineData("/x?identityError=old&b=2&provider=p", "/x?b=2&identityError=e&provider=github")]
    [InlineData("/x?a=1#frag", "/x?a=1&identityError=e&provider=github#frag")]
    [InlineData("/x#t=1", "/x?identityError=e&provider=github#t=1")]
    public void WithQuery_KeepsTheRest(string returnTo, string expected) =>
        Assert.Equal(expected, IdentityReturnTo.WithQuery(returnTo, ("identityError", "e"), ("provider", "github")));

    [Fact]
    public void WithToken_ReplacesTheFragment()
    {
        Assert.Equal("/x?a=1#token=T", IdentityReturnTo.WithToken("/x?a=1", "T"));
        Assert.Equal("/x?a=1#token=T", IdentityReturnTo.WithToken("/x?a=1#old", "T"));
    }

    // -------------------------------------------------------------- stores

    [Fact]
    public async Task MemoryStore_Contract()
    {
        var store = new InMemoryIdentityStore();
        var link = new IdentityLink { Id = "1", UserId = "u1", Provider = "github", Subject = "s1", Login = "a", Email = "a@x.com", CreatedAt = 10, LastUsedAt = 10 };
        await store.AddAsync(link);
        await Assert.ThrowsAsync<IdentityLinkConflictException>(() => store.AddAsync(new IdentityLink { Id = "2", UserId = "u2", Provider = "github", Subject = "s1" }));
        await Assert.ThrowsAsync<IdentityLinkConflictException>(() => store.AddAsync(new IdentityLink { Id = "3", UserId = "u1", Provider = "github", Subject = "s2" }));
        await store.AddAsync(new IdentityLink { Id = "4", UserId = "u1", Provider = "gitlab", Subject = "s1", CreatedAt = 5 });
        Assert.Equal(["gitlab", "github"], (await store.ListForUserAsync("u1")).Select(l => l.Provider));
        Assert.Equal(2, await store.CountForUserAsync("u1"));
        Assert.Equal("1", (await store.FindAsync("github", "s1"))!.Id);
        Assert.Null(await store.FindAsync("github", "nope"));

        await store.TouchAsync("1", null, null, 99);
        var touched = (await store.FindAsync("github", "s1"))!;
        Assert.Equal((99L, "a", "a@x.com"), (touched.LastUsedAt, touched.Login, touched.Email));
        await store.TouchAsync("1", "b", "b@x.com", 100);
        touched = (await store.FindAsync("github", "s1"))!;
        Assert.Equal((100L, "b", "b@x.com"), (touched.LastUsedAt, touched.Login, touched.Email));

        // a returned link is a copy
        touched.Login = "changed";
        Assert.Equal("b", (await store.FindAsync("github", "s1"))!.Login);

        Assert.True(await store.RemoveAsync("u1", "github"));
        Assert.False(await store.RemoveAsync("u1", "github"));
        await store.RemoveAllForUserAsync("u1");
        Assert.Equal(0, await store.CountForUserAsync("u1"));
    }

    // -------------------------------------------------------------- GitHub

    [Fact]
    public async Task GitHub_AuthorizeUrl_ParametersInOrder_FormEncoded_WithReadOrgWhenOrganizationsAreSet()
    {
        var provider = new GitHubIdentityProvider(new GitHubIdentityOptions { ClientId = "id", ClientSecret = "secret", AllowedOrganizations = ["acme"] });
        var url = await provider.AuthorizeUrlAsync(new IdentityAuthorizeContext("https://h.example/cb?x=1", "st", "ch"));
        Assert.Equal("https://github.com/login/oauth/authorize?client_id=id&redirect_uri=https%3A%2F%2Fh.example%2Fcb%3Fx%3D1&state=st&scope=read%3Auser+user%3Aemail+read%3Aorg&code_challenge=ch&code_challenge_method=S256&allow_signup=true", url);
        Assert.Equal("a+b%2Bc%7E*-._", GitHubIdentityProvider.Encode("a b+c~*-._"));
    }

    [Fact]
    public void GitHub_IsConfiguredOnlyWithBothValues_AndEnabledBySetting()
    {
        Assert.False(new GitHubIdentityProvider(new GitHubIdentityOptions { ClientId = "id" }).Configured());
        Assert.False(new GitHubIdentityProvider(new GitHubIdentityOptions { ClientSecret = "s" }).Configured());
        Assert.False(new GitHubIdentityProvider().Configured());
        var provider = new GitHubIdentityProvider(new GitHubIdentityOptions { ClientId = "id", ClientSecret = "s" });
        Assert.True(provider.Configured());
        Assert.True(provider.Enabled());
        Assert.Equal("github", provider.Id);
        Assert.Equal("github", provider.Icon);
        Assert.Equal("identity-github", provider.Settings.Id);
        Assert.Equal(["clientId", "clientSecret", "enabled", "allowedOrganizations"], GitHubIdentityProvider.SettingDefinitions(new GitHubIdentityOptions()).Select(d => d.Key));
        Assert.True(GitHubIdentityProvider.SettingDefinitions(new GitHubIdentityOptions()).Single(d => d.Key == "clientSecret").Sensitive);
    }

    [Fact]
    public async Task GitHub_TheSettingsAreLive()
    {
        var provider = new GitHubIdentityProvider(new GitHubIdentityOptions { ClientId = "id", ClientSecret = "s" });
        await provider.Settings.UpdateAsync("settings", new Dictionary<string, System.Text.Json.Nodes.JsonNode?> { ["enabled"] = false, ["clientId"] = "new-id" }, null, new Qodalis.Cli.Abstractions.Config.CliConfigContext(null, _ => true));
        Assert.False(provider.Enabled());
        Assert.Contains("client_id=new-id", await provider.AuthorizeUrlAsync(new IdentityAuthorizeContext("r", "s", "c")));
    }

    [Fact]
    public void IdentityProviders_IdRule()
    {
        Assert.True(IdentityProviders.IsValidId("github"));
        Assert.True(IdentityProviders.IsValidId("my-sso2"));
        Assert.False(IdentityProviders.IsValidId("G"));
        Assert.False(IdentityProviders.IsValidId("a"));
        Assert.False(IdentityProviders.IsValidId("1abc"));
        Assert.False(IdentityProviders.IsValidId("with space"));
        Assert.False(IdentityProviders.IsValidId(new string('a', 33)));
        Assert.True(IdentityProviders.IsValidId(new string('a', 32)));
    }

    [Fact]
    public async Task Registration_RefusesABadOrDuplicateProviderId()
    {
        var bad = new FakeIdProvider("Bad Id");
        Assert.Throws<InvalidOperationException>(() => new Qodalis.Cli.Extensions.CliBuilder(new Microsoft.Extensions.DependencyInjection.ServiceCollection()).AddIdentityProvider(bad));
        var builder = new Qodalis.Cli.Extensions.CliBuilder(new Microsoft.Extensions.DependencyInjection.ServiceCollection());
        builder.AddIdentityProvider(new FakeIdProvider("same"));
        Assert.Throws<InvalidOperationException>(() => builder.AddIdentityProvider(new FakeIdProvider("same")));
        await Task.CompletedTask;
    }

    private sealed class FakeIdProvider(string id) : ICliIdentityProvider
    {
        public string Id => id;
        public string Title => "Fake";
        public Task<string> AuthorizeUrlAsync(IdentityAuthorizeContext context) => Task.FromResult("https://fake.test");
        public Task<IdentityProfile> ProfileAsync(IdentityProfileContext context, CancellationToken cancellationToken = default) => Task.FromResult(new IdentityProfile { Subject = "1" });
        public bool Configured() => true;
    }
}

/// <summary>The links table of <c>Qodalis.Cli.Plugin.Users.EfCore</c> (sqlite): contract, constraints and a database that already has other tables.</summary>
public class IdentityEfCoreStoreTests : IDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly EfCoreIdentityStore _store;
    private readonly DbContextOptions<IdentityStorageDbContext> _options;

    public IdentityEfCoreStoreTests()
    {
        _connection.Open();
        using (var command = _connection.CreateCommand())
        {
            command.CommandText = "CREATE TABLE host_things (id INTEGER PRIMARY KEY)";
            command.ExecuteNonQuery();
        }
        _options = new DbContextOptionsBuilder<IdentityStorageDbContext>().UseSqlite(_connection).Options;
        _store = new EfCoreIdentityStore(new SqliteContextFactory<IdentityStorageDbContext>(_options, o => new IdentityStorageDbContext(o)));
    }

    public void Dispose() => _connection.Dispose();

    private static IdentityLink Link(string id, string user, string provider, string subject, long created = 1) =>
        new() { Id = id, UserId = user, Provider = provider, Subject = subject, Login = "l-" + id, Email = id + "@x.com", CreatedAt = created, LastUsedAt = created };

    [Fact]
    public async Task CreatesTheTable_NextToTheHostsOwn_AndRoundTrips()
    {
        await _store.AddAsync(Link("1", "u1", "github", "s1", 10));
        await _store.AddAsync(Link("2", "u1", "gitlab", "s1", 5));
        await _store.AddAsync(Link("3", "u2", "github", "s2", 7));
        Assert.Equal(["2", "1"], (await _store.ListForUserAsync("u1")).Select(l => l.Id));
        var found = (await _store.FindAsync("github", "s1"))!;
        Assert.Equal(("u1", "l-1", "1@x.com", 10L), (found.UserId, found.Login, found.Email, found.CreatedAt));
        Assert.Null(await _store.FindAsync("github", "nope"));
        Assert.Equal(2, await _store.CountForUserAsync("u1"));
        Assert.True(await _store.RemoveAsync("u1", "gitlab"));
        Assert.False(await _store.RemoveAsync("u1", "gitlab"));
        await _store.RemoveAllForUserAsync("u1");
        Assert.Equal(0, await _store.CountForUserAsync("u1"));
        Assert.Equal(1, await _store.CountForUserAsync("u2"));
    }

    [Fact]
    public async Task Add_RefusesATakenSubject_AndASecondLinkOfTheProvider()
    {
        await _store.AddAsync(Link("1", "u1", "github", "s1"));
        await Assert.ThrowsAsync<IdentityLinkConflictException>(() => _store.AddAsync(Link("2", "u2", "github", "s1")));
        await Assert.ThrowsAsync<IdentityLinkConflictException>(() => _store.AddAsync(Link("3", "u1", "github", "s9")));
        await _store.AddAsync(Link("4", "u1", "gitlab", "s1"));
    }

    [Fact]
    public async Task Unlink_IsOneStep_AndKeepsTheLastLinkWhenAsked()
    {
        await _store.AddAsync(Link("1", "u1", "github", "s1"));
        await _store.AddAsync(Link("2", "u1", "gitlab", "s1"));
        Assert.Equal(IdentityUnlinkResult.NotLinked, await _store.UnlinkAsync("u1", "apple", true));
        Assert.Equal(IdentityUnlinkResult.Removed, await _store.UnlinkAsync("u1", "github", true));
        Assert.Equal(IdentityUnlinkResult.Last, await _store.UnlinkAsync("u1", "gitlab", true));
        Assert.Equal(1, await _store.CountForUserAsync("u1"));
        Assert.Equal(IdentityUnlinkResult.Removed, await _store.UnlinkAsync("u1", "gitlab", false));
        Assert.Equal(0, await _store.CountForUserAsync("u1"));
    }

    [Fact]
    public async Task Touch_SetsLastUsed_AndReplacesLoginAndEmailOnlyWhenGiven()
    {
        await _store.AddAsync(Link("1", "u1", "github", "s1"));
        await _store.TouchAsync("1", null, null, 50);
        var a = (await _store.FindAsync("github", "s1"))!;
        Assert.Equal((50L, "l-1", "1@x.com"), (a.LastUsedAt, a.Login, a.Email));
        await _store.TouchAsync("1", "new", "n@x.com", 60);
        var b = (await _store.FindAsync("github", "s1"))!;
        Assert.Equal((60L, "new", "n@x.com"), (b.LastUsedAt, b.Login, b.Email));
    }

    [Fact]
    public async Task TheDatabaseEnforcesTheUniqueIndexes_WithTheContractsNames()
    {
        await _store.AddAsync(Link("1", "u1", "github", "s1"));
        await using var db = new IdentityStorageDbContext(_options);
        var names = new List<string>();
        await using (var command = _connection.CreateCommand())
        {
            command.CommandText = "SELECT name FROM sqlite_master WHERE type='index' AND tbl_name='QcliIdentities'";
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) names.Add(reader.GetString(0));
        }
        Assert.Contains("IX_QcliIdentities_Provider_Subject", names);
        Assert.Contains("IX_QcliIdentities_UserId_Provider", names);
        await using (var command = _connection.CreateCommand())
        {
            command.CommandText = "INSERT INTO QcliIdentities (Id, UserId, Provider, Subject, CreatedAt, LastUsedAt) VALUES ('x','u9','github','s1',1,1)";
            await Assert.ThrowsAsync<SqliteException>(() => command.ExecuteNonQueryAsync());
        }
        await using (var command = _connection.CreateCommand())
        {
            command.CommandText = "INSERT INTO QcliIdentities (Id, UserId, Provider, Subject, CreatedAt, LastUsedAt) VALUES ('y','u1','github','s77',1,1)";
            await Assert.ThrowsAsync<SqliteException>(() => command.ExecuteNonQueryAsync());
        }
    }

    [Fact]
    public async Task ColumnsAndTypes_MatchTheContract()
    {
        await _store.AddAsync(Link("1", "u1", "github", "s1"));
        var columns = new Dictionary<string, (string Type, bool NotNull, bool Pk)>();
        await using (var command = _connection.CreateCommand())
        {
            command.CommandText = "PRAGMA table_info('QcliIdentities')";
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) columns[reader.GetString(1)] = (reader.GetString(2), reader.GetInt32(3) == 1, reader.GetInt32(5) == 1);
        }
        Assert.Equal(["Id", "UserId", "Provider", "Subject", "Login", "Email", "CreatedAt", "LastUsedAt"], columns.Keys.OrderBy(k => Array.IndexOf(new[] { "Id", "UserId", "Provider", "Subject", "Login", "Email", "CreatedAt", "LastUsedAt" }, k)));
        Assert.True(columns["Id"].Pk);
        Assert.False(columns["Login"].NotNull);
        Assert.False(columns["Email"].NotNull);
        Assert.True(columns["Subject"].NotNull);
        Assert.Equal("INTEGER", columns["CreatedAt"].Type);
        var model = new IdentityStorageDbContext(_options).Model.FindEntityType(typeof(IdentityEntity))!;
        Assert.Equal(32, model.FindProperty("Provider")!.GetMaxLength());
        Assert.Equal(255, model.FindProperty("Subject")!.GetMaxLength());
        Assert.Equal(255, model.FindProperty("Login")!.GetMaxLength());
        Assert.Equal(320, model.FindProperty("Email")!.GetMaxLength());
    }
}
