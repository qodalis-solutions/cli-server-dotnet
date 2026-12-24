using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Qodalis.Cli.Plugin.Identity;
using Qodalis.Cli.Plugin.Users.Models;
using Qodalis.Cli.Services;
using Qodalis.Cli.Tests.Helpers;

namespace Qodalis.Cli.Tests;

/// <summary>The second review amendments of the contract (section 14: A12 to A16).</summary>
public class IdentitySecondReviewTests
{
    private static async Task<JsonElement> Json(HttpResponseMessage res) => await UsersTestHost.ReadJsonAsync(res);

    private static async Task<string> UserIdAsync(IdentityHarness h, string token) =>
        (await Json(await h.Host.GetAsync("sessions/current", token))).GetProperty("user").GetProperty("id").GetString()!;

    // ------------------------------------------------------------------ A12

    [Fact]
    public async Task AdminUnlink_OnYourOwnAccount_RefusesAnApiToken_AndTheTerminalToo()
    {
        await using var h = await IdentityHarness.StartAsync();
        var root = await h.Host.RootTokenAsync();
        var rootId = await UserIdAsync(h, root);
        await h.Store.AddAsync(new IdentityLink { Id = "l1", UserId = rootId, Provider = "github", Subject = "1" });
        var apiToken = (await Json(await h.Host.PostAsync("tokens", root, new { name = "ci" }))).GetProperty("token").GetString()!;

        var res = await h.Host.DeleteAsync($"identity/users/{rootId}/links/github", apiToken);
        Assert.Equal(403, (int)res.StatusCode);
        var body = await Json(res);
        Assert.Equal("forbidden", body.GetProperty("code").GetString());
        Assert.Equal("API tokens cannot change sign-in methods", body.GetProperty("error").GetString());
        var line = await OutputCommands.StreamAsync(h.Host.Client, h.Host.Service<ICliCommandRegistry>(), "identity unlink github --user root", token: apiToken);
        Assert.Contains("Error: API tokens cannot change sign-in methods", line.Text);
        Assert.Equal(1, await h.Store.CountForUserAsync(rootId));
    }

    [Fact]
    public async Task AdminUnlink_OnYourOwnAccount_KeepsTheLastMethod_ButAnotherUsersMayLoseIt()
    {
        await using var h = await IdentityHarness.StartAsync(identity: o => o.AllowSignUp(["publishers"]));
        var root = await h.Host.RootTokenAsync();
        await h.Host.CreateGroupAsync(root, "publishers", "users:read", "users:update", "commands:execute");
        var session = IdentityHarness.TokenOf(await h.SignInAsync());   // a passwordless user with a single link
        var id = await UserIdAsync(h, session);

        var res = await h.Host.DeleteAsync($"identity/users/{id}/links/github", session);
        Assert.Equal(409, (int)res.StatusCode);
        Assert.Equal("last_sign_in_method", (await Json(res)).GetProperty("code").GetString());
        var line = await OutputCommands.StreamAsync(h.Host.Client, h.Host.Service<ICliCommandRegistry>(), "identity unlink github --user octocat", token: session);
        Assert.Contains("only way to sign in", line.Text);
        Assert.Equal(1, await h.Store.CountForUserAsync(id));
        // the administrator removing it from someone else's account is still allowed
        Assert.Equal(204, (int)(await h.Host.DeleteAsync($"identity/users/{id}/links/github", root)).StatusCode);
    }

    // ------------------------------------------------------------------ A13

    [Fact]
    public async Task LinkConflict_ALinkOfADeletedUser_IsRemovedAndIgnored_OnCallbackAndConfirm()
    {
        await using var h = await IdentityHarness.StartAsync();
        var root = await h.Host.RootTokenAsync();
        var user = await h.Host.CreateUserAsync(root, "ann");
        var id = user.GetProperty("id").GetString()!;
        var token = (await h.Host.LoginAsync("ann", "pass1234")).Token;
        await h.Store.AddAsync(new IdentityLink { Id = "ghost-link", UserId = "ghost", Provider = "github", Subject = "1001" });

        var intent = (await Json(await h.Host.PostAsync("identity/link-intents", token, new { provider = "github" }))).GetProperty("intent").GetString()!;
        var res = await h.CallbackAsync(await h.StartAsync($"mode=link&intent={Uri.EscapeDataString(intent)}"));
        var location = IdentityHarness.Location(res);
        Assert.Contains("identity=confirm", location);
        Assert.DoesNotContain("identityError", location);
        Assert.Null(await h.Store.FindAsync("github", "1001"));

        // the confirm path: a ghost link that appeared after the callback
        await h.Store.AddAsync(new IdentityLink { Id = "ghost-link-2", UserId = "ghost2", Provider = "github", Subject = "1001" });
        var code = Uri.UnescapeDataString(IdentityHarness.QueryValue(location, "code"));
        var confirmed = await h.Host.PostAsync("identity/links/confirm", token, new { code });
        Assert.Equal(200, (int)confirmed.StatusCode);
        Assert.Equal(id, (await h.Store.FindAsync("github", "1001"))!.UserId);
        Assert.Equal(0, await h.Store.CountForUserAsync("ghost2"));
    }

    [Fact]
    public async Task DeletingAUser_RemovesTheirLinks()
    {
        await using var h = await IdentityHarness.StartAsync();
        var root = await h.Host.RootTokenAsync();
        var id = (await h.Host.CreateUserAsync(root, "bob")).GetProperty("id").GetString()!;
        await h.Store.AddAsync(new IdentityLink { Id = "l1", UserId = id, Provider = "github", Subject = "77" });
        Assert.Equal(204, (int)(await h.Host.DeleteAsync($"users/{id}", root)).StatusCode);
        Assert.Equal(0, await h.Store.CountForUserAsync(id));
        Assert.Null(await h.Store.FindAsync("github", "77"));
    }

    // ------------------------------------------------------------------ A14

    [Theory]
    [InlineData("/qcli/admin/?q=café", "/qcli/admin/?q=caf%C3%A9")]
    [InlineData("/x?q=caf%C3%A9é", "/x?q=caf%C3%A9%C3%A9")]
    [InlineData("/😀?a=1", "/%F0%9F%98%80?a=1")]
    [InlineData("/plain?a=1", "/plain?a=1")]
    public void AsciiOnly_EncodesOnlyNonAscii(string input, string expected) => Assert.Equal(expected, IdentityReturnTo.AsciiOnly(input));

    [Fact]
    public void AsciiOnly_ALoneSurrogate_BecomesTheReplacementCharacter() =>
        Assert.Equal("/a%EF%BF%BDb", IdentityReturnTo.AsciiOnly("/a\ud800b"));

    [Fact]
    public async Task Callback_WithANonAsciiReturnTo_RedirectsThroughRealKestrel_AndClearsTheCookie()
    {
        await using var h = await IdentityHarness.StartAsync(identity: o => o.AllowSignUp(), kestrel: true);
        var returnTo = Uri.EscapeDataString("/qcli/admin/café?q=café#frag");
        var attempt = await h.StartAsync($"returnTo={returnTo}");
        Assert.Equal(302, (int)attempt.Response.StatusCode);
        var res = await h.CallbackAsync(attempt);
        Assert.Equal(302, (int)res.StatusCode);
        var location = IdentityHarness.Location(res);
        Assert.StartsWith("/qcli/admin/caf%C3%A9?q=caf%C3%A9#token=", location);
        Assert.All(location, c => Assert.True(c <= 0x7F));
        Assert.Contains("Max-Age=0", IdentityHarness.SetCookie(res));

        // a failure redirect with the same address
        var denied = await h.StartAsync($"returnTo={returnTo}");
        var failure = await h.GetAsync($"{IdentityHarness.Callback}?error=access_denied&state={denied.State}", denied.CookieValue);
        Assert.Equal(302, (int)failure.StatusCode);
        Assert.StartsWith("/qcli/admin/caf%C3%A9?q=caf%C3%A9&identityError=access_denied&provider=github", IdentityHarness.Location(failure));
        Assert.Contains("Max-Age=0", IdentityHarness.SetCookie(failure));
    }

    // ------------------------------------------------------------------ A15

    [Fact]
    public async Task Start_TrustedProxy_UsesTheHopFromTheRight_NotTheLeftmostEntry()
    {
        await using var h = await IdentityHarness.StartAsync(users: o => { o.TrustProxy = true; o.TrustedProxyHops = 1; });
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/qcli/identity/github/start");
        request.Headers.Add("X-Forwarded-Proto", "http, https");
        request.Headers.Add("X-Forwarded-Host", "evil.example, plugins.example.com");
        var res = await h.Host.Client.SendAsync(request);
        Assert.Equal("https://plugins.example.com/api/v1/qcli/identity/github/callback", IdentityHarness.QueryValue(res.Headers.Location!.OriginalString, "redirect_uri"));

        await using var two = await IdentityHarness.StartAsync(users: o => { o.TrustProxy = true; o.TrustedProxyHops = 2; });
        var second = new HttpRequestMessage(HttpMethod.Get, "/api/v1/qcli/identity/github/start");
        second.Headers.Add("X-Forwarded-Proto", "http, https");
        second.Headers.Add("X-Forwarded-Host", "evil.example, plugins.example.com");
        var res2 = await two.Host.Client.SendAsync(second);
        Assert.StartsWith("http%3A%2F%2Fevil.example", Uri.EscapeDataString(IdentityHarness.QueryValue(res2.Headers.Location!.OriginalString, "redirect_uri")));
    }

    // ------------------------------------------------------------------ A16

    private static async Task<HttpResponseMessage> RawPostAsync(IdentityHarness h, string path, string token, string body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/qcli/{path}") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await h.Host.Client.SendAsync(request);
    }

    [Theory]
    [InlineData("identity/link-intents", "invalid_provider")]
    [InlineData("identity/links/confirm", "invalid_code")]
    public async Task EmptyOrWhitespaceBody_IsAnEmptyObject(string path, string code)
    {
        await using var h = await IdentityHarness.StartAsync();
        var token = (await h.Host.LoginAsync("root", "root")).Token;
        foreach (var body in new[] { "", "   ", "\n\t " })
        {
            var res = await RawPostAsync(h, path, token, body);
            Assert.Equal(400, (int)res.StatusCode);
            Assert.Equal(code, (await Json(res)).GetProperty("code").GetString());
        }
    }

    [Theory]
    [InlineData("identity/link-intents", 4096)]
    [InlineData("identity/links/confirm", 8192)]
    public async Task OversizeBody_Is413(string path, int max)
    {
        await using var h = await IdentityHarness.StartAsync();
        var token = (await h.Host.LoginAsync("root", "root")).Token;
        var res = await RawPostAsync(h, path, token, "{\"x\":\"" + new string('a', max) + "\"}");
        Assert.Equal(413, (int)res.StatusCode);
        var body = await Json(res);
        Assert.Equal("payload_too_large", body.GetProperty("code").GetString());
        Assert.Equal("request body too large", body.GetProperty("error").GetString());
        // exactly at the limit is read (and is just not a valid request), one byte more is 413
        var padded = "{\"x\":\"" + new string('a', max - 8) + "\"}";
        Assert.Equal(max, Encoding.UTF8.GetByteCount(padded));
        Assert.Equal(400, (int)(await RawPostAsync(h, path, token, padded)).StatusCode);
        Assert.Equal(413, (int)(await RawPostAsync(h, path, token, padded + " ")).StatusCode);
        // multi-byte characters count as bytes
        Assert.Equal(413, (int)(await RawPostAsync(h, path, token, "{\"x\":\"" + new string('é', max / 2) + "\"}")).StatusCode);
    }

    [Fact]
    public async Task TheTerminal_RefusesAnApiToken_OnlyForTheOwnUnlink()
    {
        await using var h = await IdentityHarness.StartAsync();
        var root = await h.Host.RootTokenAsync();
        var id = (await h.Host.CreateUserAsync(root, "cat")).GetProperty("id").GetString()!;
        await h.Store.AddAsync(new IdentityLink { Id = "l1", UserId = id, Provider = "github", Subject = "5" });
        var apiToken = (await Json(await h.Host.PostAsync("tokens", root, new { name = "ci" }))).GetProperty("token").GetString()!;
        var line = await OutputCommands.StreamAsync(h.Host.Client, h.Host.Service<ICliCommandRegistry>(), "identity unlink github --user cat", token: apiToken);
        Assert.DoesNotContain("API tokens cannot", line.Text);
        Assert.Contains("Unlinked github from cat", line.Text);
        Assert.Equal(0, await h.Store.CountForUserAsync(id));
    }

    [Fact]
    public async Task TheFallbackCookieClear_CarriesSecureOnHttps()
    {
        await using var h = await IdentityHarness.StartAsync();
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";   // no host: the origin cannot be worked out
        Assert.Contains("; Secure", h.Service.ClearCookieHeader(context));
        var plain = new DefaultHttpContext();
        plain.Request.Scheme = "http";
        Assert.DoesNotContain("Secure", h.Service.ClearCookieHeader(plain));
    }

    [Fact]
    public void RateLimiter_CapsTrackedKeys()
    {
        var limiter = new IdentityRateLimiter(5);
        for (var i = 0; i < IdentityRateLimiter.MaxKeys + 500; i++) Assert.True(limiter.TryAcquire($"k{i}", 1000));
        Assert.True(limiter.Count <= IdentityRateLimiter.MaxKeys);
        Assert.False(Enumerable.Range(0, 6).All(_ => limiter.TryAcquire("same", 1000)));
    }

    [Fact]
    public async Task RateLimiter_ASweepNeverLetsAnAttemptEscapeTheLimit()
    {
        for (var round = 0; round < 200; round++)
        {
            var limiter = new IdentityRateLimiter(3);
            using var stop = new CancellationTokenSource();
            var sweeper = Task.Run(() => { while (!stop.IsCancellationRequested) limiter.Sweep(1000); });
            var granted = 0;
            await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(() => { if (limiter.TryAcquire("k", 1000)) Interlocked.Increment(ref granted); })));
            stop.Cancel();
            await sweeper;
            Assert.Equal(3, granted);
        }
    }
}
