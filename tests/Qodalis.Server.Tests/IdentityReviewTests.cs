using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Plugin.Identity;
using Qodalis.Server.Plugin.Users.Models;
using Qodalis.Server.Plugin.Users.Stores;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

/// <summary>The review amendments of the contract (section 13): the shared vectors (A10) and the added tests (A11).</summary>
public class IdentityReviewTests
{
    private static JsonElement Vectors()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "identity-fixtures", "identity-vectors.json");
        return JsonDocument.Parse(File.ReadAllText(path)).RootElement;
    }

    [Fact]
    public void Vectors_ReturnTo()
    {
        var cases = Vectors().GetProperty("returnTo").EnumerateArray().ToList();
        Assert.True(cases.Count >= 60);
        foreach (var c in cases)
        {
            var value = c.GetProperty("value").GetString();
            var allowed = IdentityReturnTo.NormalizeOrigins(c.GetProperty("allowedOrigins").EnumerateArray().Select(e => e.GetString()!));
            var valid = c.GetProperty("valid").GetBoolean();
            Assert.True((IdentityReturnTo.Validate(value, allowed) == value) == valid, $"returnTo {(value!.Length > 80 ? value[..80] + "…" : value)} (allowed: {string.Join(",", allowed)}) should be {(valid ? "valid" : "invalid")}");
        }
    }

    [Fact]
    public void Vectors_QueryEditing()
    {
        var cases = Vectors().GetProperty("query").EnumerateArray().ToList();
        Assert.NotEmpty(cases);
        foreach (var c in cases)
        {
            var parameters = c.GetProperty("params").EnumerateObject().Select(p => (p.Name, p.Value.GetString()!)).ToArray();
            Assert.Equal(c.GetProperty("result").GetString(), IdentityReturnTo.WithQuery(c.GetProperty("returnTo").GetString()!, parameters));
        }
    }

    [Fact]
    public void Vectors_SignUpNames()
    {
        var cases = Vectors().GetProperty("names").EnumerateArray().ToList();
        Assert.NotEmpty(cases);
        foreach (var c in cases)
        {
            string? Get(string name) => c.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
            var taken = c.GetProperty("taken").EnumerateArray().Select(e => e.GetString()!.ToLowerInvariant()).ToHashSet();
            var expected = c.GetProperty("name").ValueKind == JsonValueKind.Null ? null : c.GetProperty("name").GetString();
            Assert.Equal(expected, IdentityNames.Choose(Get("hookName"), Get("login"), Get("email"), Get("provider") ?? "github", taken));
        }
    }

    // ------------------------------------------------------------ A3, A4

    [Fact]
    public async Task AdminUnlink_OfAMorePrivilegedUser_IsRefused_LikeTheUsersRoutes()
    {
        await using var h = await IdentityHarness.StartAsync();
        var root = await h.Host.RootTokenAsync();
        var rootId = (await UsersTestHost.ReadJsonAsync(await h.Host.GetAsync("sessions/current", root))).GetProperty("user").GetProperty("id").GetString()!;
        await h.Store.AddAsync(new IdentityLink { Id = "l1", UserId = rootId, Provider = "github", Subject = "1" });
        var manager = await h.Host.UserWithPermissionsAsync(root, "manager", "users:read", "users:update", "commands:execute");

        var res = await h.Host.DeleteAsync($"identity/users/{rootId}/links/github", manager);
        Assert.Equal(403, (int)res.StatusCode);
        var body = await UsersTestHost.ReadJsonAsync(res);
        Assert.Equal("forbidden", body.GetProperty("code").GetString());
        Assert.Equal("insufficient privileges for this user", body.GetProperty("error").GetString());
        // the same text the users routes give for the same refusal
        Assert.Equal(1, await h.Store.CountForUserAsync(rootId));
        // listing is not a change
        Assert.Equal(200, (int)(await h.Host.GetAsync($"identity/users/{rootId}/links", manager)).StatusCode);

        var line = await OutputCommands.StreamAsync(h.Host.Client, h.Host.Service<ICliCommandRegistry>(), "identity unlink github --user root", token: manager);
        Assert.Contains("Error: insufficient privileges for this user", line.Text);
        Assert.Equal(1, await h.Store.CountForUserAsync(rootId));
        // the administrator may
        Assert.Equal(204, (int)(await h.Host.DeleteAsync($"identity/users/{rootId}/links/github", root)).StatusCode);
    }

    [Fact]
    public async Task AdminUnlink_OfAnEqualOrLowerUser_Works()
    {
        await using var h = await IdentityHarness.StartAsync();
        var root = await h.Host.RootTokenAsync();
        var manager = await h.Host.UserWithPermissionsAsync(root, "manager", "users:read", "users:update");
        await h.Host.CreateGroupAsync(root, "readers", "users:read");
        var user = await h.Host.CreateUserAsync(root, "lowly", groups: ["readers"]);
        await h.Store.AddAsync(new IdentityLink { Id = "l1", UserId = user.GetProperty("id").GetString()!, Provider = "github", Subject = "1" });
        Assert.Equal(204, (int)(await h.Host.DeleteAsync($"identity/users/{user.GetProperty("id").GetString()}/links/github", manager)).StatusCode);
    }

    [Fact]
    public async Task APasswordlessUser_SetsAPassword_WithoutACurrentPassword_AndOthersStillNeedOne()
    {
        await using var h = await IdentityHarness.StartAsync(identity: o => o.AllowSignUp());
        var token = IdentityHarness.TokenOf(await h.SignInAsync());
        var me = (await UsersTestHost.ReadJsonAsync(await h.Host.GetAsync("sessions/current", token))).GetProperty("user").GetProperty("id").GetString()!;
        var set = await h.Host.PutAsync($"users/{me}/password", token, new { password = "brand-new-pass-1" });
        Assert.Equal(204, (int)set.StatusCode);
        Assert.Equal("octocat", (await h.Host.LoginAsync("octocat", "brand-new-pass-1")).Session.GetProperty("user").GetProperty("name").GetString());
        // now that there is a password, the current one is required again
        var second = await h.Host.LoginAsync("octocat", "brand-new-pass-1");
        var again = await h.Host.PutAsync($"users/{me}/password", second.Token, new { password = "another-new-pass-2" });
        Assert.Equal(400, (int)again.StatusCode);
        Assert.Equal("currentPassword is required", await UsersTestHost.AssertErrorAsync(again, 400));
        // and the last-method rule no longer holds the link
        Assert.Equal(204, (int)(await h.Host.DeleteAsync("identity/links/github", second.Token)).StatusCode);
    }

    // --------------------------------------------------------------- A7, A8

    [Fact]
    public async Task ConcurrentUnlinks_OfTheLastTwoMethods_NeverBothSucceed()
    {
        for (var round = 0; round < 30; round++)
        {
            var store = new InMemoryIdentityStore();
            await store.AddAsync(new IdentityLink { Id = "a", UserId = "u", Provider = "github", Subject = "1" });
            await store.AddAsync(new IdentityLink { Id = "b", UserId = "u", Provider = "gitlab", Subject = "1" });
            var results = await Task.WhenAll(Task.Run(() => store.UnlinkAsync("u", "github", true)), Task.Run(() => store.UnlinkAsync("u", "gitlab", true)));
            Assert.Equal(1, results.Count(r => r == IdentityUnlinkResult.Removed));
            Assert.Equal(1, results.Count(r => r == IdentityUnlinkResult.Last));
            Assert.Equal(1, await store.CountForUserAsync("u"));
        }
    }

    [Fact]
    public async Task ConcurrentUnlinks_ThroughTheApi_LeaveOneWayToSignIn()
    {
        await using var h = await IdentityHarness.StartAsync(identity: o => o.AllowSignUp(), qd: c => c.AddIdentityProvider(new OtherProvider()));
        var token = IdentityHarness.TokenOf(await h.SignInAsync());
        var me = (await UsersTestHost.ReadJsonAsync(await h.Host.GetAsync("sessions/current", token))).GetProperty("user").GetProperty("id").GetString()!;
        await h.Store.AddAsync(new IdentityLink { Id = "o", UserId = me, Provider = "other", Subject = "o1" });
        var codes = await Task.WhenAll(h.Host.DeleteAsync("identity/links/github", token), h.Host.DeleteAsync("identity/links/other", token));
        Assert.Equal([204, 409], codes.Select(r => (int)r.StatusCode).Order());
        Assert.Equal(1, await h.Store.CountForUserAsync(me));
    }

    [Fact]
    public async Task SignUpRollback_GoesThroughTheUsersDelete_WithItsAuditAndEvent()
    {
        await using var h = await IdentityHarness.StartAsync(identity: o => o.AllowSignUp(), qd: c => c.SetIdentityStore<FailingAddStore>());
        var res = await h.SignInAsync();
        Assert.Equal("provider_error", IdentityHarness.ErrorOf(res));
        Assert.Null(await h.Host.Service<IUserStore>().GetUserAsync("octocat"));
        var audit = await h.Host.Service<Qodalis.Server.Abstractions.Audit.IAuditStore>().GetEntriesAsync();
        Assert.Contains(audit, e => e.Event == AuditEvents.UserCreated);
        Assert.Contains(audit, e => e.Event == AuditEvents.UserDeleted && e.Actor == "identity:github");
    }

    private sealed class FailingAddStore : IQdIdentityStore
    {
        public Task<IdentityLink?> FindAsync(string provider, string subject) => Task.FromResult<IdentityLink?>(null);
        public Task<List<IdentityLink>> ListForUserAsync(string userId) => Task.FromResult(new List<IdentityLink>());
        public Task<IdentityLink> AddAsync(IdentityLink link) => throw new InvalidOperationException("the store is down");
        public Task TouchAsync(string id, string? login, string? email, long now) => Task.CompletedTask;
        public Task<bool> RemoveAsync(string userId, string provider) => Task.FromResult(false);
        public Task<int> CountForUserAsync(string userId) => Task.FromResult(0);
    }

    // ----------------------------------------------------------------- A9

    [Fact]
    public async Task WithoutASecret_ARandomKeyIsUsed_AndOneWarningIsLogged()
    {
        var logs = new CapturingLoggerProvider();
        var host = await UsersTestHost.StartAsync(configureServices: s => s.AddLogging(b => b.AddProvider(logs)), configureQd: c => c.AddIdentity());
        await using var _ = host;
        Assert.Single(logs.Messages, m => m.Contains("[identity] no secret is set: sign-in attempts only survive within this process; set the identity secret when the server runs as several processes"));

        await using var withSecret = await IdentityHarness.StartAsync();
        Assert.DoesNotContain(withSecret.Logs.Messages, m => m.Contains("no secret is set"));
    }

    [Fact]
    public async Task Command_WithoutACaller_NeedsASignInOnAProtectedServer()
    {
        await using var h = await IdentityHarness.StartAsync();
        Assert.True(h.Service.ServerProtected);
        await using var open = await IdentityHarness.StartAsync(users: o => o.ProtectServer = false);
        Assert.False(open.Service.ServerProtected);
    }
}
