using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Cache;
using Qodalis.Server.Cache;
using Qodalis.Server.Plugin.Users.Services;
using Qodalis.Server.Plugin.Users.Stores;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

/// <summary>The users plugin's principal cache (contract section 20.1): what it keeps, what drops it, and that a change is honoured at once.</summary>
public class PrincipalCacheTests
{
    private static Task<UsersTestHost> Host(Action<Qodalis.Server.Plugin.Users.UsersModuleOptions>? configure = null, Action<IServiceCollection>? services = null) =>
        UsersTestHost.StartAsync(configure, configureServices: services);

    private static async Task<int> UsersStatus(UsersTestHost h, string token) => (int)(await h.GetAsync("users", token)).StatusCode;

    private static async Task<int> Status(UsersTestHost h, string token) => (int)(await h.GetAsync("commands", token)).StatusCode;

    [Fact]
    public async Task ARepeatedRequest_ReadsNoStoreAtAll_AndLooksLikeAnUncachedOne()
    {
        await using var h = await Host(services: s => s.AddSingleton(CountingProxy<ISessionStore>.Wrap(new InMemorySessionStore())));
        var token = await h.RootTokenAsync();
        Assert.Equal(200, await Status(h, token));
        CountingProxy<ISessionStore>.Calls.Clear();
        for (var i = 0; i < 5; i++) Assert.Equal(200, await Status(h, token));
        Assert.Empty(CountingProxy<ISessionStore>.Calls.Where(c => c.Key.Contains("GetSession")));
        var me = await UsersTestHost.ReadJsonAsync(await h.GetAsync("sessions/current", token));
        Assert.Equal("root", me.GetProperty("user").GetProperty("name").GetString());
    }


    [Fact]
    public async Task TheCache_HoldsNoTokenHash_AndNoPasswordHash()
    {
        await using var h = await Host();
        var token = await h.RootTokenAsync();
        await Status(h, token);
        var hash = AuthService.HashToken(token);
        var local = h.Service<IQdCache>().Namespace("users").Local;
        var found = await local.GetAsync<JsonElement>("principal:" + hash);
        Assert.True(found.Found);
        var text = found.Value.GetRawText();
        Assert.DoesNotContain(hash, text);
        Assert.DoesNotContain(token, text);
        Assert.DoesNotMatch("[0-9a-f]{64}", text); // no SHA-256 of anything
        Assert.Contains("\"root\"", text);
        // and it is not listed, so no API, command or MCP tool can show it
        Assert.Empty((await h.Service<QdCache>().KeysAsync("users", "", 1, 100)).Items);
    }

    [Fact]
    public async Task ARevokedSession_IsRefusedAtOnce_EvenWithinTheCacheSeconds()
    {
        await using var h = await Host();
        var root = await h.RootTokenAsync();
        await h.CreateUserAsync(root, "bob");
        var (bob, session) = await h.LoginAsync("bob", "pass1234");
        Assert.Equal(200, await Status(h, bob));
        Assert.Equal(204, (int)(await h.DeleteAsync($"sessions/{session.GetProperty("id").GetString()}", root)).StatusCode);
        Assert.Equal(401, await Status(h, bob));
    }

    [Fact]
    public async Task ADisabledUser_ADeletedUser_AndALoggedOutSession_AreRefusedAtOnce()
    {
        await using var h = await Host();
        var root = await h.RootTokenAsync();
        await h.CreateUserAsync(root, "dis");
        await h.CreateUserAsync(root, "del");
        var dis = (await h.LoginAsync("dis", "pass1234")).Token;
        var del = (await h.LoginAsync("del", "pass1234")).Token;
        var out_ = (await h.LoginAsync("root", "root")).Token;
        foreach (var t in new[] { dis, del, out_ }) Assert.Equal(200, await Status(h, t));
        Assert.Equal(200, (int)(await h.PutAsync("users/dis", root, new { disabled = true })).StatusCode);
        Assert.Equal(204, (int)(await h.DeleteAsync("users/del", root)).StatusCode);
        Assert.Equal(204, (int)(await h.DeleteAsync("sessions/current", out_)).StatusCode);
        Assert.Equal([401, 401, 401], [await Status(h, dis), await Status(h, del), await Status(h, out_)]);
    }

    [Fact]
    public async Task ChangingAGroupsPermissions_IsSeenAtOnce()
    {
        await using var h = await Host();
        var root = await h.RootTokenAsync();
        await h.CreateGroupAsync(root, "ops", "users:read");
        await h.CreateUserAsync(root, "ann", groups: ["ops"]);
        var ann = (await h.LoginAsync("ann", "pass1234")).Token;
        Assert.Equal(200, await UsersStatus(h, ann));
        Assert.Equal(200, (int)(await h.PutAsync("groups/ops", root, new { permissions = new[] { "files:read" } })).StatusCode);
        Assert.Equal(403, await UsersStatus(h, ann));
        Assert.Equal(200, (int)(await h.PutAsync("groups/ops", root, new { permissions = new[] { "users:read" } })).StatusCode);
        Assert.Equal(200, await UsersStatus(h, ann));
        Assert.Equal(204, (int)(await h.DeleteAsync("groups/ops", root)).StatusCode);
        Assert.Equal(403, await UsersStatus(h, ann));
    }

    [Fact]
    public async Task ARevokedApiToken_IsRefusedAtOnce()
    {
        await using var h = await Host();
        var root = await h.RootTokenAsync();
        var created = await UsersTestHost.ReadJsonAsync(await h.PostAsync("tokens", root, new { name = "ci" }));
        var pat = created.GetProperty("token").GetString()!;
        Assert.Equal(200, await Status(h, pat));
        Assert.Equal(200, await Status(h, pat));
        Assert.Equal(204, (int)(await h.DeleteAsync($"tokens/{created.GetProperty("apiToken").GetProperty("id").GetString()}", root)).StatusCode);
        Assert.Equal(401, await Status(h, pat));
    }

    [Fact]
    public async Task PrincipalCacheSecondsZero_ReadsTheStoresEveryTime()
    {
        await using var h = await Host(o => o.PrincipalCacheSeconds = 0, s => s.AddSingleton(CountingProxy<ISessionStore>.Wrap(new InMemorySessionStore())));
        var token = await h.RootTokenAsync();
        CountingProxy<ISessionStore>.Calls.Clear();
        for (var i = 0; i < 3; i++) Assert.Equal(200, await Status(h, token));
        Assert.Equal(3, CountingProxy<ISessionStore>.Calls.Where(c => c.Key.Contains("GetSessionAsync")).Sum(c => c.Value));
    }

    [Fact]
    public async Task TheLastActivityWrite_IsThrottledOnHits()
    {
        await using var h = await Host(services: s => s.AddSingleton(CountingProxy<ISessionStore>.Wrap(new InMemorySessionStore())));
        var token = await h.RootTokenAsync();
        await Status(h, token);
        CountingProxy<ISessionStore>.Calls.Clear();
        for (var i = 0; i < 10; i++) Assert.Equal(200, await Status(h, token));
        Assert.Equal(0, CountingProxy<ISessionStore>.Calls.Where(c => c.Key.Contains("UpdateLastActivity")).Sum(c => c.Value));
        h.Time.Advance(TimeSpan.FromSeconds(61));
        Assert.Equal(200, await Status(h, token));
        Assert.Equal(1, CountingProxy<ISessionStore>.Calls.Where(c => c.Key.Contains("UpdateLastActivity")).Sum(c => c.Value));
    }

    [Fact]
    public async Task AKickDuringTheResolve_IsNotStoredAfterIt()
    {
        var gate = new TaskCompletionSource();
        var entered = new TaskCompletionSource();
        var slow = new SlowSessions(new InMemorySessionStore(), gate.Task, entered);
        await using var h = await Host(services: s => s.AddSingleton<ISessionStore>(slow));
        var root = await h.RootTokenAsync();
        await h.CreateUserAsync(root, "kim");
        var kim = await h.LoginAsync("kim", "pass1234");
        slow.Arm();
        var request = Status(h, kim.Token); // resolves: stops inside the session read
        await entered.Task;
        Assert.Equal(204, (int)(await h.DeleteAsync($"sessions/{kim.Session.GetProperty("id").GetString()}", root)).StatusCode);
        gate.SetResult();
        await request; // answered from what it read before the kick
        Assert.Equal(401, await Status(h, kim.Token)); // but nothing was kept
    }

    private sealed class SlowSessions(ISessionStore inner, Task gate, TaskCompletionSource entered) : ISessionStore
    {
        private int _armed;
        public void Arm() => Interlocked.Exchange(ref _armed, 1);
        public Task<Qodalis.Server.Plugin.Users.Models.Session> CreateSessionAsync(Qodalis.Server.Plugin.Users.Models.Session s) => inner.CreateSessionAsync(s);
        public async Task<Qodalis.Server.Plugin.Users.Models.Session?> GetSessionAsync(string tokenHash)
        {
            var found = await inner.GetSessionAsync(tokenHash);
            if (Interlocked.Exchange(ref _armed, 0) == 1) { entered.TrySetResult(); await gate; }
            return found;
        }
        public Task<Qodalis.Server.Plugin.Users.Models.Session?> GetSessionByIdAsync(string id) => inner.GetSessionByIdAsync(id);
        public Task<List<Qodalis.Server.Plugin.Users.Models.Session>> GetActiveSessionsAsync() => inner.GetActiveSessionsAsync();
        public Task<List<Qodalis.Server.Plugin.Users.Models.Session>> GetUserSessionsAsync(string userId) => inner.GetUserSessionsAsync(userId);
        public Task DeleteSessionAsync(string tokenHash) => inner.DeleteSessionAsync(tokenHash);
        public Task DeleteSessionByIdAsync(string id) => inner.DeleteSessionByIdAsync(id);
        public Task DeleteUserSessionsAsync(string userId) => inner.DeleteUserSessionsAsync(userId);
        public Task UpdateLastActivityAsync(string tokenHash, long timestamp) => inner.UpdateLastActivityAsync(tokenHash, timestamp);
        public Task DeleteIdleSessionsAsync(long lastActivityBefore) => inner.DeleteIdleSessionsAsync(lastActivityBefore);
    }
}
