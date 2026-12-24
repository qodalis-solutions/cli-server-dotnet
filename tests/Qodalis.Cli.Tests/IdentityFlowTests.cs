using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Abstractions.Audit;
using Qodalis.Cli.Plugin.Identity;
using Qodalis.Cli.Plugin.Identity.GitHub;
using Qodalis.Cli.Plugin.Users.Models;
using Qodalis.Cli.Plugin.Users.Services;
using Qodalis.Cli.Plugin.Users.Stores;
using Qodalis.Cli.Tests.Helpers;

namespace Qodalis.Cli.Tests;

/// <summary>The identity plugin's sign-in, sign-up and link flows against a fake GitHub (contract section 11).</summary>
public class IdentityFlowTests
{
    private static async Task<JsonElement> Json(HttpResponseMessage res) => await UsersTestHost.ReadJsonAsync(res);

    private static async Task<string> CodeOf(HttpResponseMessage res) => (await Json(res)).GetProperty("code").GetString()!;

    // ------------------------------------------------------------ providers

    [Fact]
    public async Task Providers_ArePublic_NoStore_ConfiguredAndEnabledOnly()
    {
        await using var h = await IdentityHarness.StartAsync(identity: o => o.AllowSignUp());
        var res = await h.GetAsync("/api/v1/qcli/identity/providers");
        Assert.Equal(200, (int)res.StatusCode);
        Assert.Equal("no-store", res.Headers.CacheControl?.ToString());
        var body = await Json(res);
        Assert.Equal("""[{"id":"github","title":"GitHub","icon":"github"}]""", body.GetProperty("providers").GetRawText());
        Assert.True(body.GetProperty("signUp").GetBoolean());
        Assert.True(body.GetProperty("password").GetBoolean());
    }

    [Fact]
    public async Task Providers_UnconfiguredProviderIsNotListed_AndStartIs404()
    {
        await using var h = await IdentityHarness.StartAsync(github: o => { o.ClientId = ""; o.ClientSecret = ""; });
        var body = await Json(await h.GetAsync("/api/v1/qcli/identity/providers"));
        Assert.Empty(body.GetProperty("providers").EnumerateArray());
        var start = await h.StartAsync();
        Assert.Equal(404, (int)start.Response.StatusCode);
        Assert.Equal("unknown_provider", await CodeOf(start.Response));
    }

    [Fact]
    public async Task Providers_DisabledSettingHidesTheProvider()
    {
        await using var h = await IdentityHarness.StartAsync(github: o => o.Enabled = false);
        Assert.Empty((await Json(await h.GetAsync("/api/v1/qcli/identity/providers"))).GetProperty("providers").EnumerateArray());
    }

    [Fact]
    public async Task Providers_SignUpIsFalse_WhenUsersAreReadOnly()
    {
        await using var h = await IdentityHarness.StartAsync(identity: o => o.AllowSignUp(), users: o => o.UsersReadOnly = true);
        Assert.False((await Json(await h.GetAsync("/api/v1/qcli/identity/providers"))).GetProperty("signUp").GetBoolean());
    }

    [Fact]
    public async Task ProviderPlugins_RoutesAreOpenOnAProtectedServer_OnlyForRegisteredProviders()
    {
        await using var h = await IdentityHarness.StartAsync();
        // a registered provider: the plugin's own answer (a 302 with the attempt)
        Assert.Equal(302, (int)(await h.StartAsync()).Response.StatusCode);
        // a name nobody registered is not public: the server's 401
        var unknown = await h.StartAsync(provider: "gitlab");
        Assert.Equal(401, (int)unknown.Response.StatusCode);
        Assert.Equal("unauthorized", (await Json(unknown.Response)).GetProperty("error").GetString());
    }

    // ---------------------------------------------------------------- start

    [Fact]
    public async Task Start_RedirectsToGitHub_WithPkceAndTheEncryptedCookie()
    {
        await using var h = await IdentityHarness.StartAsync(identity: o => o.PublicUrl = "http://app.example.com/");
        var attempt = await h.StartAsync("returnTo=%2Fqcli%2Fadmin%2Fusers%3Fx%3D1");
        Assert.Equal(302, (int)attempt.Response.StatusCode);
        Assert.Equal("no-store", attempt.Response.Headers.CacheControl?.ToString());
        var url = new Uri(attempt.Location);
        Assert.Equal("fake.github.test", url.Host);
        Assert.Equal("/login/oauth/authorize", url.AbsolutePath);
        // the parameters in the contract's order, form-encoded
        Assert.Equal(
            $"client_id=client-id-1&redirect_uri=http%3A%2F%2Fapp.example.com%2Fapi%2Fv1%2Fqcli%2Fidentity%2Fgithub%2Fcallback&state={attempt.State}&scope=read%3Auser+user%3Aemail" +
            $"&code_challenge={IdentityHarness.QueryValue(attempt.Location, "code_challenge")}&code_challenge_method=S256&allow_signup=true",
            url.Query[1..]);
        Assert.Equal(43, attempt.State.Length);

        var cookie = IdentityCookie.Open(h.Key, attempt.CookieValue)!;
        Assert.Equal(attempt.State, cookie.State);
        Assert.Equal("github", cookie.Provider);
        Assert.Equal("/qcli/admin/users?x=1", cookie.ReturnTo);
        Assert.Equal("signin", cookie.Mode);
        Assert.Null(cookie.UserId);
        Assert.Equal(43, cookie.Verifier.Length);
        Assert.Equal(IdentityCookie.PkceChallenge(cookie.Verifier), IdentityHarness.QueryValue(attempt.Location, "code_challenge"));
        Assert.Equal(h.Host.Time.GetUtcNow().ToUnixTimeMilliseconds() + 600_000, cookie.Exp);
    }

    [Fact]
    public async Task Start_SetCookie_HasTheContractsAttributes()
    {
        await using var plain = await IdentityHarness.StartAsync();
        var set = (await plain.StartAsync()).SetCookie!;
        Assert.EndsWith("; Max-Age=600; Path=/api/v1/qcli/identity; HttpOnly; SameSite=Lax", set);
        await using var https = await IdentityHarness.StartAsync(identity: o => o.PublicUrl = "https://plugins.example.com");
        var secure = await https.StartAsync();
        Assert.EndsWith("; Max-Age=600; Path=/api/v1/qcli/identity; HttpOnly; SameSite=Lax; Secure", secure.SetCookie!);
        Assert.Contains("redirect_uri=https%3A%2F%2Fplugins.example.com%2Fapi", secure.Location);
    }

    [Fact]
    public async Task Start_RedirectUri_UsesTheRequestOrigin_WithoutADefaultPort()
    {
        await using var h = await IdentityHarness.StartAsync();
        var attempt = await h.StartAsync();
        Assert.Equal("http://localhost/api/v1/qcli/identity/github/callback", IdentityHarness.QueryValue(attempt.Location, "redirect_uri"));
    }

    [Fact]
    public async Task Start_TrustedProxy_UsesTheForwardedOrigin()
    {
        await using var h = await IdentityHarness.StartAsync(users: o => o.TrustProxy = true);
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/qcli/identity/github/start");
        request.Headers.Add("X-Forwarded-Proto", "https");
        request.Headers.Add("X-Forwarded-Host", "plugins.example.com:443");
        var res = await h.Host.Client.SendAsync(request);
        Assert.Equal("https://plugins.example.com/api/v1/qcli/identity/github/callback", IdentityHarness.QueryValue(res.Headers.Location!.OriginalString, "redirect_uri"));
        Assert.Contains("; Secure", IdentityHarness.SetCookie(res));
    }

    [Theory]
    [InlineData("returnTo=//evil.example")]
    [InlineData("returnTo=%2F%5Cevil.example")]
    [InlineData("returnTo=https%3A%2F%2Fevil.example%2F")]
    [InlineData("returnTo=javascript%3Aalert(1)")]
    [InlineData("returnTo=")]
    [InlineData("returnTo=%2Fa&returnTo=%2Fb")]
    [InlineData("returnTo=%2Fa%20b")]
    [InlineData("returnTo=%2Fa%0D%0Ab")]
    [InlineData("returnTo=https%3A%2F%2Fok.example%40evil.example%2F")]
    public async Task Start_InvalidReturnTo_Is400(string query)
    {
        await using var h = await IdentityHarness.StartAsync(identity: o => o.AllowReturnOrigins("https://ok.example"));
        var attempt = await h.StartAsync(query);
        Assert.Equal(400, (int)attempt.Response.StatusCode);
        var body = await Json(attempt.Response);
        Assert.Equal("invalid_return", body.GetProperty("code").GetString());
        Assert.Equal("returnTo must be a path of this server or an allowed address", body.GetProperty("error").GetString());
        Assert.Null(attempt.CookieValue);
    }

    [Theory]
    [InlineData("returnTo=%2Fpath%3Fa%3D1%23frag", "/path?a=1#frag")]
    [InlineData("returnTo=https%3A%2F%2Fok.example%2Fx", "https://ok.example/x")]
    [InlineData("returnTo=https%3A%2F%2FOK.example%3A443%2Fx", "https://OK.example:443/x")]
    [InlineData("", "/qcli/admin/")]
    public async Task Start_ValidReturnTo_IsKeptExactly(string query, string expected)
    {
        await using var h = await IdentityHarness.StartAsync(identity: o => o.AllowReturnOrigins("https://ok.example/"));
        var attempt = await h.StartAsync(query);
        Assert.Equal(302, (int)attempt.Response.StatusCode);
        Assert.Equal(expected, IdentityCookie.Open(h.Key, attempt.CookieValue)!.ReturnTo);
    }

    [Theory]
    [InlineData("mode=other")]
    [InlineData("mode=")]
    [InlineData("mode=link&mode=signin")]
    public async Task Start_InvalidMode_Is400(string query)
    {
        await using var h = await IdentityHarness.StartAsync();
        var attempt = await h.StartAsync(query);
        Assert.Equal(400, (int)attempt.Response.StatusCode);
        Assert.Equal("invalid_mode", await CodeOf(attempt.Response));
    }

    [Fact]
    public async Task Start_RateLimit_30PerMinute_429()
    {
        await using var h = await IdentityHarness.StartAsync();
        for (var i = 0; i < 30; i++) Assert.Equal(302, (int)(await h.StartAsync()).Response.StatusCode);
        var limited = await h.StartAsync();
        Assert.Equal(429, (int)limited.Response.StatusCode);
        var body = await Json(limited.Response);
        Assert.Equal("rate_limited", body.GetProperty("code").GetString());
        Assert.Equal("too many requests, try again later", body.GetProperty("error").GetString());
        h.Host.Time.Advance(TimeSpan.FromMinutes(1.1));
        Assert.Equal(302, (int)(await h.StartAsync()).Response.StatusCode);
    }

    [Fact]
    public async Task Callback_RateLimit_RedirectsWithRateLimited()
    {
        await using var h = await IdentityHarness.StartAsync();
        for (var i = 0; i < 30; i++) await h.GetAsync(IdentityHarness.Callback);
        var limited = await h.GetAsync(IdentityHarness.Callback);
        Assert.Equal(302, (int)limited.StatusCode);
        Assert.Equal("rate_limited", IdentityHarness.ErrorOf(limited));
    }

    // -------------------------------------------------------------- sign-in

    [Fact]
    public async Task SignIn_LinkedUser_GetsASessionInTheFragment()
    {
        await using var h = await IdentityHarness.StartAsync();
        var root = await h.Host.RootTokenAsync();
        var user = await h.Host.CreateUserAsync(root, "alice");
        await h.Store.AddAsync(new IdentityLink { Id = "l1", UserId = user.GetProperty("id").GetString()!, Provider = "github", Subject = "1001", CreatedAt = 1, LastUsedAt = 1 });

        var res = await h.SignInAsync("returnTo=%2Fqcli%2Fadmin%2Fusers%3Fx%3D1");
        Assert.Equal(302, (int)res.StatusCode);
        Assert.StartsWith("/qcli/admin/users?x=1#token=", IdentityHarness.Location(res));
        Assert.Equal("no-store", res.Headers.CacheControl?.ToString());
        Assert.Equal("no-referrer", res.Headers.GetValues("Referrer-Policy").Single());
        Assert.StartsWith("qcli_identity=; Max-Age=0; Expires=Thu, 01 Jan 1970 00:00:00 GMT; Path=/api/v1/qcli/identity; HttpOnly; SameSite=Lax", IdentityHarness.SetCookie(res));

        var token = IdentityHarness.TokenOf(res);
        var current = await Json(await h.Host.GetAsync("sessions/current", token));
        Assert.Equal("alice", current.GetProperty("user").GetProperty("name").GetString());
        // the link was touched with the profile, and lastLoginAt is set like a password login
        var link = (await h.Store.FindAsync("github", "1001"))!;
        Assert.Equal("octocat", link.Login);
        Assert.Equal("octocat@example.com", link.Email);
        Assert.NotNull((await h.Host.Service<IUserStore>().GetUserAsync("alice"))!.LastLoginAt);
    }

    [Fact]
    public async Task SignIn_CookieIsClearedOnEveryCallback_EvenAFailure()
    {
        await using var h = await IdentityHarness.StartAsync();
        var res = await h.GetAsync(IdentityHarness.Callback);
        Assert.Equal(302, (int)res.StatusCode);
        Assert.Equal("invalid_state", IdentityHarness.ErrorOf(res));
        Assert.Equal("", IdentityHarness.CookieValue(res));
        Assert.Equal("/qcli/admin/?identityError=invalid_state&provider=github", IdentityHarness.Location(res));
    }

    [Fact]
    public async Task SignIn_PasswordFlagMustChangePassword_StillSignsIn()
    {
        await using var h = await IdentityHarness.StartAsync();
        var root = await h.Host.RootTokenAsync();
        var user = await h.Host.CreateUserAsync(root, "carol");
        await h.Host.Service<IUserStore>().UpdateUserAsync(user.GetProperty("id").GetString()!, new UpdateUserDto { MustChangePassword = true });
        await h.Store.AddAsync(new IdentityLink { Id = "l1", UserId = user.GetProperty("id").GetString()!, Provider = "github", Subject = "1001" });
        Assert.Contains("#token=", IdentityHarness.Location(await h.SignInAsync()));
    }

    [Fact]
    public async Task SignIn_DisabledUser_AccountDisabled()
    {
        await using var h = await IdentityHarness.StartAsync();
        var root = await h.Host.RootTokenAsync();
        var user = await h.Host.CreateUserAsync(root, "dave");
        var id = user.GetProperty("id").GetString()!;
        await h.Store.AddAsync(new IdentityLink { Id = "l1", UserId = id, Provider = "github", Subject = "1001" });
        await h.Host.Service<IUserStore>().UpdateUserAsync(id, new UpdateUserDto { Disabled = true });
        var res = await h.SignInAsync();
        Assert.Equal("account_disabled", IdentityHarness.ErrorOf(res));
        Assert.DoesNotContain("#token", IdentityHarness.Location(res));
    }

    [Fact]
    public async Task SignIn_LinkOfADeletedUser_IsRemoved_AndTreatedAsNoLink()
    {
        await using var h = await IdentityHarness.StartAsync();
        await h.Store.AddAsync(new IdentityLink { Id = "l1", UserId = "ghost", Provider = "github", Subject = "1001" });
        var res = await h.SignInAsync();
        Assert.Equal("sign_up_disabled", IdentityHarness.ErrorOf(res));
        Assert.Null(await h.Store.FindAsync("github", "1001"));
    }

    // -------------------------------------------------------------- sign-up

    [Fact]
    public async Task SignUp_Off_IsRefused_AndNoUserIsCreated()
    {
        await using var h = await IdentityHarness.StartAsync();
        var res = await h.SignInAsync();
        Assert.Equal("sign_up_disabled", IdentityHarness.ErrorOf(res));
        Assert.Equal("/qcli/admin/?identityError=sign_up_disabled&provider=github", IdentityHarness.Location(res));
        Assert.Null(await h.Host.Service<IUserStore>().GetUserAsync("octocat"));
    }

    [Fact]
    public async Task SignUp_On_CreatesTheUser_WithTheProfile_AndNoPassword()
    {
        await using var h = await IdentityHarness.StartAsync(identity: o => o.AllowSignUp());
        var res = await h.SignInAsync();
        var token = IdentityHarness.TokenOf(res);
        var user = (await h.Host.Service<IUserStore>().GetUserAsync("octocat"))!;
        Assert.Equal("octocat@example.com", user.Email);
        Assert.Equal(["users"], user.Groups);
        Assert.False(user.MustChangePassword);
        Assert.Equal("https://avatars.example/octocat.png", user.Data!["avatarUrl"]);
        Assert.Equal("The Octocat", user.Data["displayName"]);
        Assert.False(await h.Host.Service<AuthService>().HasPasswordAsync(user.Id));
        Assert.Equal("octocat", (await Json(await h.Host.GetAsync("sessions/current", token))).GetProperty("user").GetProperty("name").GetString());
        // the second sign-in finds the link
        Assert.Contains("#token=", IdentityHarness.Location(await h.SignInAsync()));
        Assert.Equal(1, await h.Store.CountForUserAsync(user.Id));
    }

    [Fact]
    public async Task SignUp_Groups_FromTheOptionAndTheHook_AMissingGroupIsAProviderError()
    {
        await using var h = await IdentityHarness.StartAsync(identity: o => o.AllowSignUp(["publishers"]));
        Assert.Equal("provider_error", IdentityHarness.ErrorOf(await h.SignInAsync()));
        Assert.Null(await h.Host.Service<IUserStore>().GetUserAsync("octocat"));
        Assert.Contains(h.Logs.Messages, m => m.Contains("the callback failed") && m.Contains("publishers"));

        await using var ok = await IdentityHarness.StartAsync(identity: o => o.AllowSignUp(["publishers"]));
        await ok.Host.CreateGroupAsync(await ok.Host.RootTokenAsync(), "publishers", "reports:read");
        Assert.Contains("#token=", IdentityHarness.Location(await ok.SignInAsync()));
        Assert.Equal(["publishers"], (await ok.Host.Service<IUserStore>().GetUserAsync("octocat"))!.Groups);
    }

    [Fact]
    public async Task SignUp_DomainAllowList_NeedsAVerifiedEmailInOneOfThem()
    {
        await using var h = await IdentityHarness.StartAsync(identity: o => o.AllowSignUp().AllowEmailDomains("@Corp.example", "other.example"));
        Assert.Equal("domain_not_allowed", IdentityHarness.ErrorOf(await h.SignInAsync()));
        h.GitHub.Emails = [("o@corp.example", true, true)];
        Assert.Contains("#token=", IdentityHarness.Location(await h.SignInAsync()));

        await using var unverified = await IdentityHarness.StartAsync(identity: o => o.AllowSignUp().AllowEmailDomains("corp.example"),
            fake: new FakeGitHub { Emails = [("o@corp.example", true, false)] });
        Assert.Equal("domain_not_allowed", IdentityHarness.ErrorOf(await unverified.SignInAsync()));
    }

    [Fact]
    public async Task SignUp_Hook_CanRefuse_OrChangeTheGroupsAndTheName()
    {
        await using var refuse = await IdentityHarness.StartAsync(identity: o => o.AllowSignUp().OnSignUp((_, _) => Task.FromResult<IdentitySignUpDecision?>(IdentitySignUpDecision.Refuse())));
        Assert.Equal("sign_up_refused", IdentityHarness.ErrorOf(await refuse.SignInAsync()));

        string? seenProvider = null;
        await using var change = await IdentityHarness.StartAsync(identity: o => o.AllowSignUp().OnSignUp((p, provider) =>
        {
            seenProvider = provider + ":" + p.Subject;
            return Task.FromResult<IdentitySignUpDecision?>(IdentitySignUpDecision.Allow(["admin"], "Chosen Name!"));
        }));
        Assert.Contains("#token=", IdentityHarness.Location(await change.SignInAsync()));
        var user = (await change.Host.Service<IUserStore>().GetUserAsync("chosen-name-"))!;
        Assert.Equal(["admin"], user.Groups);
        Assert.Equal("github:1001", seenProvider);
    }

    [Fact]
    public async Task SignUp_NamesAreUnique_AgainstNamesAndEmails()
    {
        await using var h = await IdentityHarness.StartAsync(identity: o => o.AllowSignUp());
        var root = await h.Host.RootTokenAsync();
        await h.Host.CreateUserAsync(root, "octocat", email: "x@y.com");
        await h.Host.CreateUserAsync(root, "octocat-2", email: "octocat-3@github.users.invalid");
        Assert.Contains("#token=", IdentityHarness.Location(await h.SignInAsync()));
        var users = h.Host.Service<IUserStore>();
        Assert.NotNull(await users.GetUserAsync("octocat-4"));
    }

    [Fact]
    public async Task SignUp_NoVerifiedEmail_UsesTheNoreplyAddress_AndAnUnverifiedEmailIsNeverUsed()
    {
        await using var h = await IdentityHarness.StartAsync(identity: o => o.AllowSignUp(), fake: new FakeGitHub { Emails = [("secret@example.com", true, false)] });
        Assert.Contains("#token=", IdentityHarness.Location(await h.SignInAsync()));
        var user = (await h.Host.Service<IUserStore>().GetUserAsync("octocat"))!;
        Assert.Equal("octocat@github.users.invalid", user.Email);
        Assert.Null((await h.Store.FindAsync("github", "1001"))!.Email);
    }

    [Fact]
    public async Task SignUp_VerifiedEmailOfAnotherAccount_IsNotUsed()
    {
        await using var h = await IdentityHarness.StartAsync(identity: o => o.AllowSignUp());
        await h.Host.CreateUserAsync(await h.Host.RootTokenAsync(), "bob", email: "octocat@example.com");
        Assert.Contains("#token=", IdentityHarness.Location(await h.SignInAsync()));
        Assert.Equal("octocat@github.users.invalid", (await h.Host.Service<IUserStore>().GetUserAsync("octocat"))!.Email);
    }

    [Theory]
    [InlineData("Octo Cat!", "octo-cat-")]
    [InlineData("__x", "x")]
    [InlineData("---", "user")]
    [InlineData("Ünï", "n-")]
    public void BaseName_Algorithm(string login, string expected) => Assert.Equal(expected, IdentityService.BaseName(login));

    [Fact]
    public void BaseName_IsCutTo60()
    {
        Assert.Equal(new string('a', 60), IdentityService.BaseName(new string('A', 100)));
    }

    // ------------------------------------------------------------ link by email

    [Fact]
    public async Task LinkByEmail_Off_NeverLinksByEmail()
    {
        await using var h = await IdentityHarness.StartAsync();
        await h.Host.CreateUserAsync(await h.Host.RootTokenAsync(), "erin", email: "octocat@example.com");
        Assert.Equal("sign_up_disabled", IdentityHarness.ErrorOf(await h.SignInAsync()));
    }

    [Fact]
    public async Task LinkByEmail_On_LinksTheOneUserWithTheVerifiedEmail()
    {
        await using var h = await IdentityHarness.StartAsync(identity: o => o.UseLinkByEmail());
        var user = await h.Host.CreateUserAsync(await h.Host.RootTokenAsync(), "erin", email: "Octocat@Example.com");
        var res = await h.SignInAsync();
        Assert.Contains("#token=", IdentityHarness.Location(res));
        Assert.Equal(user.GetProperty("id").GetString(), (await h.Store.FindAsync("github", "1001"))!.UserId);
    }

    [Fact]
    public async Task LinkByEmail_UnverifiedEmail_IsNeverUsed()
    {
        await using var h = await IdentityHarness.StartAsync(identity: o => o.UseLinkByEmail(), fake: new FakeGitHub { Emails = [("octocat@example.com", true, false)] });
        await h.Host.CreateUserAsync(await h.Host.RootTokenAsync(), "erin", email: "octocat@example.com");
        Assert.Equal("sign_up_disabled", IdentityHarness.ErrorOf(await h.SignInAsync()));
        Assert.Null(await h.Store.FindAsync("github", "1001"));
    }

    [Fact]
    public async Task LinkByEmail_UserWithAnotherGitHubAccount_IsProviderAlreadyLinked()
    {
        await using var h = await IdentityHarness.StartAsync(identity: o => o.UseLinkByEmail());
        var user = await h.Host.CreateUserAsync(await h.Host.RootTokenAsync(), "erin", email: "octocat@example.com");
        await h.Store.AddAsync(new IdentityLink { Id = "l1", UserId = user.GetProperty("id").GetString()!, Provider = "github", Subject = "999" });
        Assert.Equal("provider_already_linked", IdentityHarness.ErrorOf(await h.SignInAsync()));
    }

    // ------------------------------------------------------- callback errors

    [Fact]
    public async Task Callback_StateMismatch_Missing_Tampered_Expired_AndAnotherProvidersCookie_AreInvalidState()
    {
        await using var h = await IdentityHarness.StartAsync(identity: o => o.AllowSignUp(), cli: c => c.AddIdentityProvider(new OtherProvider()));
        var attempt = await h.StartAsync();
        Assert.Equal("invalid_state", IdentityHarness.ErrorOf(await h.CallbackAsync(attempt, state: "wrong")));
        Assert.Equal("invalid_state", IdentityHarness.ErrorOf(await h.GetAsync($"{IdentityHarness.Callback}?code=c&state={attempt.State}")));
        Assert.Equal("invalid_state", IdentityHarness.ErrorOf(await h.GetAsync($"{IdentityHarness.Callback}?code=c", attempt.CookieValue)));
        var tampered = attempt.CookieValue![..^3] + (attempt.CookieValue![^3] == 'A' ? "BBB" : "AAA");
        Assert.Equal("invalid_state", IdentityHarness.ErrorOf(await h.GetAsync($"{IdentityHarness.Callback}?code=c&state={attempt.State}", tampered)));
        Assert.Equal("invalid_state", IdentityHarness.ErrorOf(await h.GetAsync($"{IdentityHarness.Callback}?code=c&state={attempt.State}", "v2." + attempt.CookieValue![3..])));

        // a cookie of another provider is refused (here: sealed for "other" and presented to github)
        var other = await h.StartAsync(provider: "other");
        Assert.Equal(302, (int)other.Response.StatusCode);
        Assert.Equal("invalid_state", IdentityHarness.ErrorOf(await h.GetAsync($"{IdentityHarness.Callback}?code=c&state={other.State}", other.CookieValue)));

        // expired
        var fresh = await h.StartAsync();
        h.Host.Time.Advance(TimeSpan.FromMinutes(10) + TimeSpan.FromSeconds(1));
        Assert.Equal("invalid_state", IdentityHarness.ErrorOf(await h.CallbackAsync(fresh)));
        // a failed attempt creates no user
        Assert.Null(await h.Host.Service<IUserStore>().GetUserAsync("octocat"));
    }

    [Fact]
    public async Task Callback_ACookieSealedWithAnotherSecret_IsInvalidState()
    {
        await using var h = await IdentityHarness.StartAsync();
        var attempt = await h.StartAsync();
        var forged = IdentityCookie.Seal(IdentityCookie.DeriveKey("another-secret"), IdentityCookie.Open(h.Key, attempt.CookieValue)!);
        Assert.Equal("invalid_state", IdentityHarness.ErrorOf(await h.GetAsync($"{IdentityHarness.Callback}?code=c&state={attempt.State}", forged)));
    }

    [Fact]
    public async Task Callback_ProviderError_AndAccessDenied()
    {
        await using var h = await IdentityHarness.StartAsync();
        var a = await h.StartAsync();
        var denied = await h.GetAsync($"{IdentityHarness.Callback}?error=access_denied&state={a.State}", a.CookieValue);
        Assert.Equal("access_denied", IdentityHarness.ErrorOf(denied));
        var b = await h.StartAsync();
        Assert.Equal("provider_error", IdentityHarness.ErrorOf(await h.GetAsync($"{IdentityHarness.Callback}?error=server_error&state={b.State}", b.CookieValue)));
        // an error with a wrong state is an invalid state first
        var c = await h.StartAsync();
        Assert.Equal("invalid_state", IdentityHarness.ErrorOf(await h.GetAsync($"{IdentityHarness.Callback}?error=access_denied&state=nope", c.CookieValue)));
        // nothing reached GitHub
        Assert.Empty(h.GitHub.Requests);
    }

    [Fact]
    public async Task Callback_GitHubFailures_AreProviderError_AndTheTokenIsNeverLogged()
    {
        var failures = new Action<FakeGitHub>[]
        {
            g => g.TokenStatus = 500,
            g => g.TokenBody = """{"error":"bad_verification_code"}""",
            g => g.TokenBody = """{"token_type":"bearer"}""",
            g => g.TokenBody = "not json",
            g => g.UserStatus = 500,
        };
        foreach (var fail in failures)
        {
            var fake = new FakeGitHub();
            fail(fake);
            await using var h = await IdentityHarness.StartAsync(identity: o => o.AllowSignUp(), fake: fake);
            Assert.Equal("provider_error", IdentityHarness.ErrorOf(await h.SignInAsync()));
            Assert.DoesNotContain(h.Logs.Messages, m => m.Contains(FakeGitHub.AccessToken));
        }
    }

    [Fact]
    public async Task Callback_GitHubNotReachable_IsProviderError()
    {
        var fake = new FakeGitHub { Delay = () => throw new HttpRequestException("boom") };
        await using var h = await IdentityHarness.StartAsync(fake: fake);
        Assert.Equal("provider_error", IdentityHarness.ErrorOf(await h.SignInAsync()));
    }

    [Fact]
    public async Task Callback_GitHubTimeout_IsProviderError()
    {
        var fake = new FakeGitHub { Delay = () => Task.Delay(TimeSpan.FromSeconds(30)) };
        await using var h = await IdentityHarness.StartAsync(github: o => o.TimeoutMs = 100, fake: fake);
        Assert.Equal("provider_error", IdentityHarness.ErrorOf(await h.SignInAsync()));
    }

    [Fact]
    public async Task Callback_Organizations_AMemberSignsIn_AnOutsiderIsNotAllowed_NoEmailCallBeforeTheCheck()
    {
        await using var outsider = await IdentityHarness.StartAsync(identity: o => o.AllowSignUp(), github: o => o.AllowedOrganizations = ["Acme"], fake: new FakeGitHub { Orgs = ["other"] });
        Assert.Equal("not_allowed", IdentityHarness.ErrorOf(await outsider.SignInAsync()));
        Assert.DoesNotContain(outsider.GitHub.Requests, r => r.Url.Contains("/user/emails"));
        Assert.Contains(outsider.GitHub.Requests, r => r.Url.EndsWith("/user/orgs?per_page=100&page=1"));
        var authorize = (await outsider.StartAsync()).Location;
        Assert.Contains("scope=read%3Auser+user%3Aemail+read%3Aorg", authorize);

        await using var member = await IdentityHarness.StartAsync(identity: o => o.AllowSignUp(), github: o => o.AllowedOrganizations = ["acme"], fake: new FakeGitHub { Orgs = ["ACME"] });
        Assert.Contains("#token=", IdentityHarness.Location(await member.SignInAsync()));
    }

    [Fact]
    public async Task Callback_Organizations_PaginatesUpTo5Pages_AndAFailureIsProviderError()
    {
        var orgs = Enumerable.Range(0, 250).Select(i => $"org{i}").ToList();
        await using var h = await IdentityHarness.StartAsync(identity: o => o.AllowSignUp(), github: o => o.AllowedOrganizations = ["org240"], fake: new FakeGitHub { Orgs = orgs });
        Assert.Contains("#token=", IdentityHarness.Location(await h.SignInAsync()));
        Assert.Equal(3, h.GitHub.Requests.Count(r => r.Url.Contains("/user/orgs")));

        await using var failing = await IdentityHarness.StartAsync(github: o => o.AllowedOrganizations = ["x"], fake: new FakeGitHub { OrgsStatus = 403 });
        Assert.Equal("provider_error", IdentityHarness.ErrorOf(await failing.SignInAsync()));
    }

    [Fact]
    public async Task Callback_TheGitHubCalls_CarryTheContractsHeadersAndBody()
    {
        await using var h = await IdentityHarness.StartAsync(identity: o => o.AllowSignUp());
        var attempt = await h.StartAsync();
        await h.CallbackAsync(attempt, code: "the-code");
        var requests = h.GitHub.Requests.ToList();
        var token = requests[0];
        Assert.Equal("POST", token.Method);
        Assert.Equal($"{FakeGitHub.BaseUrl}/login/oauth/access_token", token.Url);
        Assert.Equal("application/json", token.Headers["Accept"]);
        Assert.Equal("qodalis-cli-server", token.Headers["User-Agent"]);
        var form = System.Web.HttpUtility.ParseQueryString(token.Body);
        Assert.Equal("client-id-1", form["client_id"]);
        Assert.Equal("client-secret-1", form["client_secret"]);
        Assert.Equal("the-code", form["code"]);
        Assert.Equal("http://localhost/api/v1/qcli/identity/github/callback", form["redirect_uri"]);
        Assert.Equal(IdentityCookie.PkceChallenge(form["code_verifier"]!), IdentityHarness.QueryValue(attempt.Location, "code_challenge"));
        var user = requests[1];
        Assert.Equal($"{FakeGitHub.ApiUrl}/user", user.Url);
        Assert.Equal($"Bearer {FakeGitHub.AccessToken}", user.Headers["Authorization"]);
        Assert.Equal("application/vnd.github+json", user.Headers["Accept"]);
        Assert.Equal("2022-11-28", user.Headers["X-GitHub-Api-Version"]);
        Assert.Equal("qodalis-cli-server", user.Headers["User-Agent"]);
        Assert.Equal($"{FakeGitHub.ApiUrl}/user/emails", requests[2].Url);
    }

    [Fact]
    public async Task Callback_TheAccessToken_NeverReachesAResponseOrTheLogsOrTheAudit()
    {
        await using var h = await IdentityHarness.StartAsync(identity: o => o.AllowSignUp());
        var res = await h.SignInAsync();
        var all = string.Join("\n", res.Headers.Select(x => $"{x.Key}: {string.Join(",", x.Value)}"));
        Assert.DoesNotContain(FakeGitHub.AccessToken, all);
        Assert.DoesNotContain(h.Logs.Messages, m => m.Contains(FakeGitHub.AccessToken));
        var audit = await h.Host.Service<Qodalis.Cli.Abstractions.Audit.IAuditStore>().GetEntriesAsync();
        Assert.DoesNotContain(audit, e => JsonSerializer.Serialize(e).Contains(FakeGitHub.AccessToken));
    }

    [Fact]
    public async Task Callback_ProfileWithoutSubject_IsProviderError()
    {
        await using var h = await IdentityHarness.StartAsync(cli: c => c.AddIdentityProvider(new OtherProvider()));
        Assert.Throws<InvalidOperationException>(() => IdentityService.NormalizeProfile(new IdentityProfile { Subject = " " }));
        Assert.Throws<InvalidOperationException>(() => IdentityService.NormalizeProfile(new IdentityProfile { Subject = new string('x', 256) }));
        var p = IdentityService.NormalizeProfile(new IdentityProfile { Subject = " s ", Login = " l ", Email = " A@B.com ", AvatarUrl = "http://insecure.example/a.png", Name = new string('n', 300) });
        Assert.Equal(("s", "l", "a@b.com", null), (p.Subject, p.Login, p.Email, p.AvatarUrl));
        Assert.Equal(255, p.Name!.Length);
    }

    [Fact]
    public async Task Callback_FailureRedirect_KeepsTheReturnToQueryAndFragment_AndDropsItsOwnErrorParameters()
    {
        await using var h = await IdentityHarness.StartAsync();
        var attempt = await h.StartAsync("returnTo=%2Fx%3Fa%3D1%26identityError%3Dold%26provider%3Dold%23frag");
        var res = await h.GetAsync($"{IdentityHarness.Callback}?error=access_denied&state={attempt.State}", attempt.CookieValue);
        Assert.Equal("/x?a=1&identityError=access_denied&provider=github#frag", IdentityHarness.Location(res));
    }

    [Fact]
    public async Task Callback_ReturnTo_IsValidatedAgain_FromTheCookie()
    {
        await using var h = await IdentityHarness.StartAsync(identity: o => o.AllowReturnOrigins("https://ok.example"));
        var attempt = await h.StartAsync("returnTo=https%3A%2F%2Fok.example%2Fdone");
        var sealedOk = IdentityCookie.Open(h.Key, attempt.CookieValue)!;
        var forged = IdentityCookie.Seal(h.Key, sealedOk with { ReturnTo = "https://evil.example/steal" });
        var res = await h.GetAsync($"{IdentityHarness.Callback}?error=access_denied&state={attempt.State}", forged);
        Assert.StartsWith("/qcli/admin/?identityError=access_denied", IdentityHarness.Location(res));
        var ok = await h.GetAsync($"{IdentityHarness.Callback}?error=access_denied&state={attempt.State}", attempt.CookieValue);
        Assert.StartsWith("https://ok.example/done?identityError=access_denied&provider=github", IdentityHarness.Location(ok));
    }

    // ----------------------------------------------------------- link mode

    private static async Task<(string Id, string Token)> UserWithPasswordAsync(IdentityHarness h, string name)
    {
        var user = await h.Host.CreateUserAsync(await h.Host.RootTokenAsync(), name);
        return (user.GetProperty("id").GetString()!, (await h.Host.LoginAsync(name, "pass1234")).Token);
    }

    private static async Task<string> IntentAsync(IdentityHarness h, string token, string provider = "github")
    {
        var res = await h.Host.PostAsync("identity/link-intents", token, new { provider });
        Assert.Equal(200, (int)res.StatusCode);
        Assert.Equal("no-store", res.Headers.CacheControl?.ToString());
        var body = await Json(res);
        Assert.Equal(120, body.GetProperty("expiresIn").GetInt32());
        return body.GetProperty("intent").GetString()!;
    }

    /// <summary>The confirmation code of a callback's redirect in link mode.</summary>
    private static string CodeOfRedirect(HttpResponseMessage callback)
    {
        var location = IdentityHarness.Location(callback);
        Assert.Contains("identity=confirm&provider=github&code=", location);
        return Uri.UnescapeDataString(IdentityHarness.QueryValue(location, "code"));
    }

    private static Task<HttpResponseMessage> ConfirmAsync(IdentityHarness h, string token, string? code) => h.Host.PostAsync("identity/links/confirm", token, new { code });

    private static string Q(string value) => Uri.EscapeDataString(value);

    [Fact]
    public async Task Link_Flow_TheCallbackWritesNothing_TheSignedInConfirmationLinks()
    {
        await using var h = await IdentityHarness.StartAsync();
        var (id, token) = await UserWithPasswordAsync(h, "frank");
        var intent = await IntentAsync(h, token);
        var attempt = await h.StartAsync($"mode=link&intent={Q(intent)}&returnTo=%2Faccount%3Fx%3D1");
        Assert.Equal(302, (int)attempt.Response.StatusCode);
        Assert.Equal(id, IdentityCookie.Open(h.Key, attempt.CookieValue)!.UserId);
        var res = await h.CallbackAsync(attempt);
        Assert.StartsWith("/account?x=1&identity=confirm&provider=github&code=v1.", IdentityHarness.Location(res));
        // the callback never writes a link
        Assert.Null(await h.Store.FindAsync("github", "1001"));
        Assert.Empty(await h.Store.ListForUserAsync(id));
        Assert.Empty(await h.Host.Service<IAuditStore>().GetEntriesAsync(new AuditQueryOptions { Event = "identity.link" }));

        var code = CodeOfRedirect(res);
        var confirmed = await ConfirmAsync(h, token, code);
        Assert.Equal(200, (int)confirmed.StatusCode);
        Assert.Equal("no-store", confirmed.Headers.CacheControl?.ToString());
        var link = (await Json(confirmed)).GetProperty("link");
        Assert.Equal("github", link.GetProperty("provider").GetString());
        Assert.Equal("github", link.GetProperty("id").GetString());
        Assert.Equal("GitHub", link.GetProperty("title").GetString());
        Assert.Equal("octocat", link.GetProperty("login").GetString());
        Assert.Equal(id, (await h.Store.FindAsync("github", "1001"))!.UserId);
        Assert.Single(await h.Host.Service<IAuditStore>().GetEntriesAsync(new AuditQueryOptions { Event = "identity.link" }));
        // the same link again refreshes it, no error
        Assert.Equal(200, (int)(await ConfirmAsync(h, token, code)).StatusCode);
        Assert.Equal(1, await h.Store.CountForUserAsync(id));
    }

    [Fact]
    public async Task Link_Confirm_ABadCode_AnotherAccount_AnExpiredOne_AndConflicts()
    {
        await using var h = await IdentityHarness.StartAsync();
        var (idA, tokenA) = await UserWithPasswordAsync(h, "gina");
        var (idB, tokenB) = await UserWithPasswordAsync(h, "gus");
        var code = CodeOfRedirect(await h.CallbackAsync(await h.StartAsync($"mode=link&intent={Q(await IntentAsync(h, tokenA))}")));

        // missing, garbage, a value sealed for another purpose (an intent), tampered
        foreach (var bad in new string?[] { null, "", "nope", "v1.AAAA", await IntentAsync(h, tokenA), code[..^2] + (code[^2] == 'A' ? "BB" : "AA") })
        {
            var res = await ConfirmAsync(h, tokenA, bad);
            Assert.Equal(400, (int)res.StatusCode);
            Assert.Equal("invalid_code", await CodeOf(res));
            Assert.Equal("the link confirmation is missing, expired or invalid", (await Json(res)).GetProperty("error").GetString());
        }
        // another account's session cannot confirm it
        var other = await ConfirmAsync(h, tokenB, code);
        Assert.Equal(403, (int)other.StatusCode);
        Assert.Equal("forbidden", await CodeOf(other));
        Assert.Equal("this link was started by another account", (await Json(other)).GetProperty("error").GetString());
        Assert.Null(await h.Store.FindAsync("github", "1001"));
        // no session: the server's 401
        Assert.Equal(401, (int)(await h.Host.PostAsync("identity/links/confirm", null, new { code })).StatusCode);
        // a body that is not JSON
        Assert.Equal(400, (int)(await h.Host.PostAsync("identity/links/confirm", tokenA, "{nope")).StatusCode);

        // conflicts at confirmation time: the subject was linked to another user meanwhile
        await h.Store.AddAsync(new IdentityLink { Id = "x", UserId = idB, Provider = "github", Subject = "1001" });
        var taken = await ConfirmAsync(h, tokenA, code);
        Assert.Equal(409, (int)taken.StatusCode);
        Assert.Equal("already_linked", await CodeOf(taken));
        Assert.Equal("this GitHub account is already linked to another user", (await Json(taken)).GetProperty("error").GetString());
        await h.Store.RemoveAsync(idB, "github");
        await h.Store.AddAsync(new IdentityLink { Id = "y", UserId = idA, Provider = "github", Subject = "other-subject" });
        var second = await ConfirmAsync(h, tokenA, code);
        Assert.Equal(409, (int)second.StatusCode);
        Assert.Equal("provider_already_linked", await CodeOf(second));
        Assert.Equal("this account already has a GitHub account linked: unlink it first", (await Json(second)).GetProperty("error").GetString());

        // expired
        await h.Store.RemoveAsync(idA, "github");
        h.Host.Time.Advance(TimeSpan.FromSeconds(121));
        Assert.Equal("invalid_code", await CodeOf(await ConfirmAsync(h, tokenA, code)));
    }

    [Fact]
    public async Task Link_Confirm_Is10APerMinutePerUser()
    {
        await using var h = await IdentityHarness.StartAsync();
        var (_, token) = await UserWithPasswordAsync(h, "hal");
        for (var i = 0; i < 10; i++) Assert.Equal(400, (int)(await ConfirmAsync(h, token, "bad")).StatusCode);
        var limited = await ConfirmAsync(h, token, "bad");
        Assert.Equal(429, (int)limited.StatusCode);
        Assert.Equal("rate_limited", await CodeOf(limited));
    }

    [Fact]
    public async Task ApiTokens_NeverChangeSignInMethods()
    {
        await using var h = await IdentityHarness.StartAsync();
        var (id, session) = await UserWithPasswordAsync(h, "ida");
        await h.Store.AddAsync(new IdentityLink { Id = "l1", UserId = id, Provider = "github", Subject = "1" });
        var created = await Json(await h.Host.PostAsync("tokens", session, new { name = "ci" }));
        var apiToken = created.GetProperty("token").GetString()!;
        foreach (var res in new[]
                 {
                     await h.Host.PostAsync("identity/link-intents", apiToken, new { provider = "github" }),
                     await h.Host.PostAsync("identity/links/confirm", apiToken, new { code = "x" }),
                     await h.Host.DeleteAsync("identity/links/github", apiToken),
                 })
        {
            Assert.Equal(403, (int)res.StatusCode);
            var body = await Json(res);
            Assert.Equal("forbidden", body.GetProperty("code").GetString());
            Assert.Equal("API tokens cannot change sign-in methods", body.GetProperty("error").GetString());
        }
        Assert.Equal(1, await h.Store.CountForUserAsync(id));
        // reading is still allowed
        Assert.Equal(200, (int)(await h.Host.GetAsync("identity/links", apiToken)).StatusCode);
        // the terminal: an API token cannot unlink either
        var line = await OutputCommands.StreamAsync(h.Host.Client, h.Host.Service<Qodalis.Cli.Services.ICliCommandRegistry>(), "identity unlink github", token: apiToken);
        Assert.Contains("Error: API tokens cannot change sign-in methods", line.Text);
    }

    [Fact]
    public async Task Link_Intent_IsSealed_NotSingleUse_AndNotInterchangeableWithOtherSealedValues()
    {
        await using var h = await IdentityHarness.StartAsync();
        var (_, token) = await UserWithPasswordAsync(h, "jon");
        var intent = await IntentAsync(h, token);
        Assert.StartsWith("v1.", intent);
        Assert.Equal(302, (int)(await h.StartAsync($"mode=link&intent={Q(intent)}")).Response.StatusCode);
        // not single use: a replay only repeats a link only this user's session can confirm
        Assert.Equal(302, (int)(await h.StartAsync($"mode=link&intent={Q(intent)}")).Response.StatusCode);
        // sealed with other additional data: the cookie of an attempt is not an intent
        var cookie = (await h.StartAsync()).CookieValue!;
        Assert.Equal("invalid_intent", await CodeOf((await h.StartAsync($"mode=link&intent={Q(cookie)}")).Response));
    }

    [Fact]
    public async Task Link_Intent_BoundToProvider_AndRequiresASignedInCaller()
    {
        await using var h = await IdentityHarness.StartAsync(cli: c => c.AddIdentityProvider(new OtherProvider()));
        var (_, token) = await UserWithPasswordAsync(h, "gina");
        var intent = await IntentAsync(h, token);
        Assert.Equal(302, (int)(await h.StartAsync($"mode=link&intent={Q(intent)}")).Response.StatusCode);
        var bad = await h.StartAsync("mode=link&intent=nope");
        Assert.Equal(400, (int)bad.Response.StatusCode);
        Assert.Equal("invalid_intent", await CodeOf(bad.Response));
        Assert.Equal("the link intent is missing, expired or already used", (await Json(bad.Response)).GetProperty("error").GetString());

        // another provider's intent
        var otherIntent = await IntentAsync(h, token, "other");
        Assert.Equal(400, (int)(await h.StartAsync($"mode=link&intent={Q(otherIntent)}")).Response.StatusCode);
        // missing, unknown
        Assert.Equal(400, (int)(await h.StartAsync("mode=link")).Response.StatusCode);
        Assert.Equal(400, (int)(await h.StartAsync("mode=link&intent=nope")).Response.StatusCode);
        // expired
        var stale = await IntentAsync(h, token);
        h.Host.Time.Advance(TimeSpan.FromSeconds(121));
        Assert.Equal("invalid_intent", await CodeOf((await h.StartAsync($"mode=link&intent={Q(stale)}")).Response));

        // no sign-in: 401 with a code; a bad provider: 400/404
        var anonymous = await h.Host.PostAsync("identity/link-intents", null, new { provider = "github" });
        Assert.Equal(401, (int)anonymous.StatusCode);
        Assert.Equal("invalid_provider", await CodeOf(await h.Host.PostAsync("identity/link-intents", token, new { provider = "X!" })));
        Assert.Equal("invalid_provider", await CodeOf(await h.Host.PostAsync("identity/link-intents", token, new { })));
        var unknown = await h.Host.PostAsync("identity/link-intents", token, new { provider = "nobody" });
        Assert.Equal(404, (int)unknown.StatusCode);
        Assert.Equal("unknown_provider", await CodeOf(unknown));
        var badJson = await h.Host.PostAsync("identity/link-intents", token, "{nope");
        Assert.Equal(400, (int)badJson.StatusCode);
        Assert.Equal("invalid JSON body", (await Json(badJson)).GetProperty("error").GetString());
    }

    [Fact]
    public async Task Link_Intents_Are10APerMinutePerUser()
    {
        await using var h = await IdentityHarness.StartAsync();
        var (_, token) = await UserWithPasswordAsync(h, "hank");
        var (_, other) = await UserWithPasswordAsync(h, "ivy");
        for (var i = 0; i < 10; i++) await IntentAsync(h, token);
        var limited = await h.Host.PostAsync("identity/link-intents", token, new { provider = "github" });
        Assert.Equal(429, (int)limited.StatusCode);
        Assert.Equal("rate_limited", await CodeOf(limited));
        await IntentAsync(h, other);
    }

    [Fact]
    public async Task Link_AlreadyLinkedToAnotherUser_AndTheUsersOwnOtherAccount()
    {
        await using var h = await IdentityHarness.StartAsync();
        var (idA, tokenA) = await UserWithPasswordAsync(h, "jack");
        var (_, tokenB) = await UserWithPasswordAsync(h, "kate");
        await h.Store.AddAsync(new IdentityLink { Id = "l1", UserId = idA, Provider = "github", Subject = "1001" });
        var taken = await h.StartAsync($"mode=link&intent={Q(await IntentAsync(h, tokenB))}");
        Assert.Equal("already_linked", IdentityHarness.ErrorOf(await h.CallbackAsync(taken)));

        h.GitHub.Id = 2002;
        var second = await h.StartAsync($"mode=link&intent={Q(await IntentAsync(h, tokenA))}");
        Assert.Equal("provider_already_linked", IdentityHarness.ErrorOf(await h.CallbackAsync(second)));
    }

    [Fact]
    public async Task Link_WrongUser_DisabledUser_AndAMissingUser_AreRefused()
    {
        await using var h = await IdentityHarness.StartAsync();
        var (id, token) = await UserWithPasswordAsync(h, "liam");
        var disabledAttempt = await h.StartAsync($"mode=link&intent={Q(await IntentAsync(h, token))}");
        await h.Host.Service<IUserStore>().UpdateUserAsync(id, new UpdateUserDto { Disabled = true });
        Assert.Equal("account_disabled", IdentityHarness.ErrorOf(await h.CallbackAsync(disabledAttempt)));

        // a cookie naming a user that does not exist
        var attempt = await h.StartAsync();
        var forged = IdentityCookie.Seal(h.Key, IdentityCookie.Open(h.Key, attempt.CookieValue)! with { Mode = "link", UserId = "ghost" });
        Assert.Equal("invalid_state", IdentityHarness.ErrorOf(await h.GetAsync($"{IdentityHarness.Callback}?code=c&state={attempt.State}", forged)));
    }

    // ---------------------------------------------------------- links API

    [Fact]
    public async Task Links_List_Unlink_AndTheLastSignInMethod()
    {
        await using var h = await IdentityHarness.StartAsync(identity: o => o.AllowSignUp());
        // a sign-up creates a user without a password: its only way in is the link
        var token = IdentityHarness.TokenOf(await h.SignInAsync());
        var links = await Json(await h.Host.GetAsync("identity/links", token));
        Assert.False(links.GetProperty("hasPassword").GetBoolean());
        var link = links.GetProperty("links")[0];
        Assert.Equal("github", link.GetProperty("provider").GetString());
        Assert.Equal("github", link.GetProperty("id").GetString());
        Assert.Equal("GitHub", link.GetProperty("title").GetString());
        Assert.Equal("github", link.GetProperty("icon").GetString());
        Assert.Equal("octocat", link.GetProperty("login").GetString());
        Assert.Equal("octocat@example.com", link.GetProperty("email").GetString());
        Assert.True(link.GetProperty("createdAt").GetInt64() > 0);
        Assert.Equal("github", links.GetProperty("providers")[0].GetProperty("id").GetString());

        var last = await h.Host.DeleteAsync("identity/links/github", token);
        Assert.Equal(409, (int)last.StatusCode);
        Assert.Equal("last_sign_in_method", await CodeOf(last));
        Assert.Equal("this is the only way to sign in to this account: set a password or link another provider first", (await Json(last)).GetProperty("error").GetString());

        // with a password, the link can go
        var me = (await Json(await h.Host.GetAsync("sessions/current", token))).GetProperty("user").GetProperty("id").GetString()!;
        var set = await h.Host.PutAsync($"users/{me}/password", await h.Host.RootTokenAsync(), new { password = "brand-new-pass-1" });
        Assert.True((int)set.StatusCode < 300, await set.Content.ReadAsStringAsync());
        await h.Host.Service<IUserStore>().UpdateUserAsync(me, new UpdateUserDto { MustChangePassword = false }); // an admin reset asks for a change
        token = (await h.Host.LoginAsync("octocat", "brand-new-pass-1")).Token; // a password change ends the sessions
        Assert.Equal(204, (int)(await h.Host.DeleteAsync("identity/links/github", token)).StatusCode);
        var gone = await h.Host.DeleteAsync("identity/links/github", token);
        Assert.Equal(404, (int)gone.StatusCode);
        Assert.Equal("not_linked", await CodeOf(gone));
        Assert.Equal("this account is not linked to that provider", (await Json(gone)).GetProperty("error").GetString());
    }

    [Fact]
    public async Task Links_RequireASignedInCaller_WithACode()
    {
        await using var h = await IdentityHarness.StartAsync();
        var res = await h.Host.GetAsync("identity/links");
        Assert.Equal(401, (int)res.StatusCode);
    }

    [Fact]
    public async Task Links_WithoutTheMiddleware_AnUnauthenticatedCallerGets401WithACode()
    {
        var host = await UsersTestHost.StartAsync(o => o.ProtectServer = false, useMiddleware: false, configureCli: c => c.AddIdentity());
        await using var _ = host;
        var res = await host.GetAsync("identity/links");
        Assert.Equal(401, (int)res.StatusCode);
        Assert.Equal("unauthorized", await CodeOf(res));
        // and a signed-in one is served even though the middleware did not authenticate the route
        var ok = await host.GetAsync("identity/links", await host.RootTokenAsync());
        Assert.Equal(200, (int)ok.StatusCode);
    }

    [Fact]
    public async Task AdminRoutes_NeedUsersReadAndUpdate_AndRemoveLinksWithoutTheLastMethodCheck()
    {
        await using var h = await IdentityHarness.StartAsync(identity: o => o.AllowSignUp());
        var token = IdentityHarness.TokenOf(await h.SignInAsync());
        var root = await h.Host.RootTokenAsync();
        var id = (await Json(await h.Host.GetAsync("sessions/current", token))).GetProperty("user").GetProperty("id").GetString()!;
        var reader = await h.Host.UserWithPermissionsAsync(root, "reader", "users:read");

        var view = await Json(await h.Host.GetAsync($"identity/users/{id}/links", reader));
        Assert.Equal("octocat", view.GetProperty("links")[0].GetProperty("login").GetString());
        var forbidden = await h.Host.DeleteAsync($"identity/users/{id}/links/github", reader);
        Assert.Equal(403, (int)forbidden.StatusCode);
        Assert.Equal("forbidden", await CodeOf(forbidden));
        Assert.Equal("forbidden: missing permission users:update", (await Json(forbidden)).GetProperty("error").GetString());
        var nobody = await h.Host.UserWithPermissionsAsync(root, "nobody", "files:read");
        Assert.Equal("forbidden: missing permission users:read", (await Json(await h.Host.GetAsync($"identity/users/{id}/links", nobody))).GetProperty("error").GetString());

        var missing = await h.Host.GetAsync("identity/users/nobody-here/links", root);
        Assert.Equal(404, (int)missing.StatusCode);
        Assert.Equal("user_not_found", await CodeOf(missing));
        // the user has no password: an administrator may still remove the only link
        Assert.Equal(204, (int)(await h.Host.DeleteAsync($"identity/users/{id}/links/github", root)).StatusCode);
        Assert.Equal(404, (int)(await h.Host.DeleteAsync($"identity/users/{id}/links/github", root)).StatusCode);
    }

    [Fact]
    public async Task HostTokens_AreRefusedOnTheSignedInRoutes()
    {
        await using var h = await IdentityHarness.StartAsync();
        var res = await h.Host.GetAsync("identity/links", "qcli_pat_nonexistent");
        Assert.Equal(401, (int)res.StatusCode);
    }

    // ---------------------------------------------------------- password form

    [Fact]
    public async Task PasswordSignInOff_RefusesEveryoneButAdmins_AfterTheCorrectPassword()
    {
        await using var h = await IdentityHarness.StartAsync(identity: o => o.UsePasswordSignIn(false));
        var root = await h.Host.RootTokenAsync();   // the root user is in the admin group
        await h.Host.CreateUserAsync(root, "mallory");
        var res = await h.Host.PostAsync("sessions", null, new { username = "mallory", password = "pass1234" });
        Assert.Equal(403, (int)res.StatusCode);
        var body = await Json(res);
        Assert.Equal("password sign-in is disabled", body.GetProperty("error").GetString());
        Assert.Equal("password_sign_in_disabled", body.GetProperty("code").GetString());
        // a wrong password stays a 401, no oracle
        var wrong = await h.Host.PostAsync("sessions", null, new { username = "mallory", password = "wrong" });
        Assert.Equal(401, (int)wrong.StatusCode);
        Assert.False((await Json(wrong)).TryGetProperty("code", out _));
        var audit = await h.Host.Service<IAuditStore>().GetEntriesAsync(new AuditQueryOptions { Event = AuditEvents.LoginFailed });
        Assert.Contains(audit, e => e.Username == "mallory" && e.Details == "password sign-in is disabled");

        var info = await Json(await h.GetAsync("/api/v1/qcli/identity/providers"));
        Assert.False(info.GetProperty("password").GetBoolean());
    }

    [Fact]
    public async Task PasswordSignInOn_ByDefault_UnchangedErrorsHaveNoCode()
    {
        await using var h = await IdentityHarness.StartAsync();
        var res = await h.Host.PostAsync("sessions", null, new { username = "root", password = "nope" });
        Assert.Equal(401, (int)res.StatusCode);
        var body = await Json(res);
        Assert.Equal(["error"], body.EnumerateObject().Select(p => p.Name));
        Assert.Equal("invalid credentials", body.GetProperty("error").GetString());
    }

    // ------------------------------------------------------------------ audit

    [Fact]
    public async Task Audit_SignUp_SignIn_Link_Unlink_Failed()
    {
        await using var h = await IdentityHarness.StartAsync(identity: o => o.AllowSignUp());
        var token = IdentityHarness.TokenOf(await h.SignInAsync());
        var audits = await h.Host.Service<IAuditStore>().GetEntriesAsync();
        var signUp = audits.Single(e => e.Event == "identity.signUp");
        Assert.Equal("octocat", signUp.Username);
        Assert.Equal("github", signUp.Properties!["provider"]);
        Assert.Equal("octocat", signUp.Properties["login"]);
        var signIn = audits.Single(e => e.Event == "identity.signIn");
        Assert.Equal("octocat", signIn.Username);
        Assert.NotNull(signIn.UserId);
        var login = audits.Single(e => e.Event == AuditEvents.Login);
        Assert.Equal("Login with GitHub", login.Details);
        Assert.Contains(audits, e => e.Event == AuditEvents.UserCreated && e.Actor == "identity:github");

        await h.GetAsync(IdentityHarness.Callback);
        var failed = (await h.Host.Service<IAuditStore>().GetEntriesAsync(new AuditQueryOptions { Event = "identity.failed" })).Single();
        Assert.Equal("invalid_state", failed.Details);
        Assert.Equal("invalid_state", failed.Properties!["code"]);
        Assert.Equal("github", failed.Properties["provider"]);

        var me = (await Json(await h.Host.GetAsync("sessions/current", token))).GetProperty("user").GetProperty("id").GetString()!;
        await h.Host.PutAsync($"users/{me}/password", await h.Host.RootTokenAsync(), new { password = "brand-new-pass-1" });
        await h.Host.Service<IUserStore>().UpdateUserAsync(me, new UpdateUserDto { MustChangePassword = false });
        token = (await h.Host.LoginAsync("octocat", "brand-new-pass-1")).Token;
        await h.Host.DeleteAsync("identity/links/github", token);
        var unlink = (await h.Host.Service<IAuditStore>().GetEntriesAsync(new AuditQueryOptions { Event = "identity.unlink" })).Single();
        Assert.Equal("octocat", unlink.Actor);
        Assert.Equal(me, unlink.ActorId);
        Assert.Equal("Unlinked github", unlink.Details);
        Assert.Equal("github", unlink.Properties!["provider"]);
    }

    [Fact]
    public async Task Audit_Link_RecordsTheLogin()
    {
        await using var h = await IdentityHarness.StartAsync();
        var (_, token) = await UserWithPasswordAsync(h, "nina");
        var callback = await h.CallbackAsync(await h.StartAsync($"mode=link&intent={Q(await IntentAsync(h, token))}"));
        await ConfirmAsync(h, token, CodeOfRedirect(callback));
        var link = (await h.Host.Service<IAuditStore>().GetEntriesAsync(new AuditQueryOptions { Event = "identity.link" })).Single();
        Assert.Equal("nina", link.Username);
        Assert.Equal("octocat", link.Properties!["login"]);
    }

    // --------------------------------------------------------- inactive modes

    [Fact]
    public async Task ExternalAuth_NoRoutes_NoPolicy()
    {
        var host = await UsersTestHost.StartAsync(o => o.UseExternalAuth((_, _) => ValueTask.FromResult<Qodalis.Cli.Plugin.Users.Models.ExternalAuthResult?>(null)),
            configureCli: c => c.AddIdentity().AddGitHub(o => { o.ClientId = "a"; o.ClientSecret = "b"; }));
        await using var _ = host;
        var res = await host.GetAsync("identity/providers");
        Assert.Equal(404, (int)res.StatusCode);
        Assert.Equal(404, (int)(await host.GetAsync("identity/github/start")).StatusCode);
    }
}
