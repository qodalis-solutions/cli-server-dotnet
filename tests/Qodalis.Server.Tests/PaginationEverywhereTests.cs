using Qodalis.Server.FileSystem;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Qodalis.Server.Controllers;
using Qodalis.Server.Plugin.Admin.Controllers;
using Qodalis.Server.Plugin.FileSystem;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Helpers;
using static Qodalis.Server.Tests.Helpers.UsersTestHost;

namespace Qodalis.Server.Tests;

/// <summary>The shared checks of a paged list: total, first and last page, past the end, default size and the bounds.</summary>
public static class PagingChecks
{
    public static async Task CheckAsync(Func<string, Task<(int Status, JsonElement Body)>> get, string url, int total)
    {
        string Url(string query) => $"{url}{(url.Contains('?') ? '&' : '?')}{query}";
        var (_, first) = await get(Url("page=1&size=2"));
        Assert.Equal(total, first.GetProperty("total").GetInt32());
        Assert.Equal(Math.Min(2, total), first.GetProperty("items").GetArrayLength());
        var lastPage = (total + 1) / 2;
        var (_, last) = await get(Url($"page={lastPage}&size=2"));
        Assert.Equal(total - (lastPage - 1) * 2, last.GetProperty("items").GetArrayLength());
        var (_, beyond) = await get(Url($"page={lastPage + 1}&size=2"));
        Assert.Equal(0, beyond.GetProperty("items").GetArrayLength());
        Assert.Equal(total, beyond.GetProperty("total").GetInt32());
        var (_, all) = await get(Url("page=1"));
        Assert.Equal(Math.Min(total, 20), all.GetProperty("items").GetArrayLength());
        foreach (var bad in new[] { "page=1&size=0", "page=1&size=101", "page=1&size=x", "page=0", "page=-1", "page=x", "size=0" })
        {
            var (status, body) = await get(Url(bad));
            Assert.Equal(400, status);
            Assert.True(body.TryGetProperty("error", out _), bad);
        }
        Assert.Equal(200, (await get(Url("page=1&size=100"))).Status);
    }

    public static (int Status, JsonElement Body) Of(IActionResult result)
    {
        var (status, value) = result switch
        {
            ObjectResult o => (o.StatusCode ?? 200, o.Value),
            JsonResult j => (j.StatusCode ?? 200, j.Value),
            _ => (200, null),
        };
        return (status, JsonSerializer.SerializeToElement(value, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
    }
}

public class PaginationFileSystemAndWsTests
{
    private static T WithQuery<T>(T controller, string path) where T : ControllerBase
    {
        var http = new DefaultHttpContext();
        var q = path.Contains('?') ? path[(path.IndexOf('?') + 1)..] : "";
        http.Request.QueryString = new QueryString("?" + q);
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        return controller;
    }

    [Fact]
    public async Task FsLs_IsPaged_DirectoriesFirst_FilteredByName_AndKeepsTheOldAnswerWithoutPage()
    {
        var provider = new InMemoryFileStorageProvider();
        await provider.MkdirAsync("root");
        for (var i = 0; i < 4; i++) await provider.WriteFileAsync($"root/file{i}.txt", "x");
        for (var i = 0; i < 3; i++) await provider.MkdirAsync($"root/dir{i}");

        async Task<(int, JsonElement)> Get(string url)
        {
            var c = WithQuery(new FileSystemController(NullLogger<FileSystemController>.Instance, new FileService(provider), new FileSystemOptions()), url + (url.Contains('?') ? "&" : "?") + "path=root");
            return PagingChecks.Of(await c.ListDirectory(CancellationToken.None));
        }
        await PagingChecks.CheckAsync(Get, "ls?x=1", 7);
        var (_, first) = await Get("ls?page=1&size=3");
        Assert.All(first.GetProperty("items").EnumerateArray(), e => Assert.Equal("directory", e.GetProperty("type").GetString()));
        var (_, filtered) = await Get("ls?page=1&q=FILE1");
        Assert.Equal(1, filtered.GetProperty("total").GetInt32());
        var (_, old) = await Get("ls");
        Assert.Equal(7, old.GetProperty("entries").GetArrayLength());
    }

    [Fact]
    public void WsClients_ArePaged_NewestFirst_Filtered_AndKeepTheOldAnswerWithoutPage()
    {
        var esm = new FakeEventSocketManager();
        for (var i = 0; i < 5; i++)
            esm.Clients.Add(new QdWebSocketClientInfo { Id = $"c{i}", ConnectedAt = $"2026-12-15T10:0{i}:00Z", RemoteAddress = $"10.0.0.{i}", Type = i % 2 == 0 ? "events" : "shell" });
        (int, JsonElement) Get(string url) => PagingChecks.Of(WithQuery(new WsClientsController(esm), url).GetClients());

        PagingChecks.CheckAsync(u => Task.FromResult(Get(u)), "x?a=1", 5).GetAwaiter().GetResult();
        var (_, newest) = Get("x?page=1&size=2");
        Assert.Equal("c4", newest.GetProperty("items")[0].GetProperty("id").GetString());
        Assert.Equal(2, Get("x?page=1&q=shell").Item2.GetProperty("total").GetInt32());
        Assert.Equal(5, Get("x").Item2.GetProperty("total").GetInt32());
        Assert.True(Get("x").Item2.TryGetProperty("clients", out _));
    }
}

public class PaginationUsersTests : IAsyncLifetime
{
    private UsersTestHost _h = null!;
    private string _root = string.Empty;

    public async Task InitializeAsync()
    {
        _h = await UsersTestHost.StartAsync();
        _root = (await _h.LoginAsync("root", "root")).Item1;
    }

    public async Task DisposeAsync() => await _h.DisposeAsync();

    private async Task<(int, JsonElement)> Get(string path)
    {
        var res = await _h.GetAsync(path, _root);
        return ((int)res.StatusCode, await ReadJsonAsync(res));
    }

    [Fact]
    public async Task Users_ArePaged_WithFiltersOrderedByLogin_AndKeepTheOldAnswerWithoutPage()
    {
        await _h.PostAsync("groups", _root, new { name = "staff", permissions = new string[0] });
        for (var i = 0; i < 5; i++)
            await _h.PostAsync("users", _root, new { name = $"user{i}", email = $"user{i}@test.com", groups = i < 2 ? new[] { "users", "staff" } : new[] { "users" } });
        await _h.SendAsync(HttpMethod.Put, "users/user4", _root, new { disabled = true });
        await PagingChecks.CheckAsync(Get, "users", 6);
        Assert.Equal("root", (await Get("users?page=1&size=1")).Item2.GetProperty("items")[0].GetProperty("name").GetString());
        Assert.Equal(5, (await Get("users?page=1&q=USER")).Item2.GetProperty("total").GetInt32());
        Assert.Equal(1, (await Get("users?page=1&disabled=true")).Item2.GetProperty("total").GetInt32());
        Assert.Equal(2, (await Get("users?page=1&q=STAF")).Item2.GetProperty("total").GetInt32()); // a group name
        Assert.Equal(400, (await Get("users?page=1&disabled=maybe")).Item1);
        Assert.Equal(2, (await Get("users?page=1&group=staff")).Item2.GetProperty("total").GetInt32());
        Assert.Equal(JsonValueKind.Array, (await Get("users")).Item2.ValueKind);
    }

    [Fact]
    public async Task Groups_ArePaged_ByName_Filtered_AndKeepTheOldAnswerWithoutPage()
    {
        for (var i = 0; i < 3; i++) await _h.PostAsync("groups", _root, new { name = $"team{i}", description = $"Team number {i}", permissions = new string[0] });
        var existing = (await Get("groups")).Item2.GetArrayLength();
        await PagingChecks.CheckAsync(Get, "groups", existing);
        Assert.Equal(3, (await Get("groups?page=1&q=number")).Item2.GetProperty("total").GetInt32());
        Assert.Equal(JsonValueKind.Array, (await Get("groups")).Item2.ValueKind);
    }

    [Fact]
    public async Task Sessions_AndTokens_ArePaged_NewestFirst_Filtered_AndKeepTheOldAnswerWithoutPage()
    {
        for (var i = 0; i < 4; i++) await _h.LoginAsync("root", "root");
        var sessions = (await Get("sessions")).Item2.GetArrayLength();
        await PagingChecks.CheckAsync(Get, "sessions", sessions);
        Assert.Equal(sessions, (await Get("sessions?page=1&user=root")).Item2.GetProperty("total").GetInt32());
        Assert.Equal(0, (await Get("sessions?page=1&user=nobody")).Item2.GetProperty("total").GetInt32());

        for (var i = 0; i < 5; i++) Assert.Equal(201, (int)(await _h.PostAsync("tokens", _root, new { name = $"ci-{i}" })).StatusCode);
        await PagingChecks.CheckAsync(Get, "tokens", 5);
        await PagingChecks.CheckAsync(Get, "tokens?all=true", 5);
        Assert.Equal(1, (await Get("tokens?page=1&q=ci-3")).Item2.GetProperty("total").GetInt32());
        Assert.Equal(5, (await Get("tokens?page=1&user=root")).Item2.GetProperty("total").GetInt32());
        Assert.Equal(JsonValueKind.Array, (await Get("tokens")).Item2.ValueKind);
    }
}

public class UsersStatsTests : IAsyncLifetime
{
    private UsersTestHost _h = null!;
    private string _root = string.Empty;

    public async Task InitializeAsync()
    {
        _h = await UsersTestHost.StartAsync();
        _root = (await _h.LoginAsync("root", "root")).Item1;
    }

    public async Task DisposeAsync() => await _h.DisposeAsync();

    private async Task<JsonElement> Stats(string? token = null) => await ReadJsonAsync(await _h.GetAsync("users/stats", token ?? _root));

    [Fact]
    public async Task Stats_CountUsersGroupsAndLiveSessions_AndGroupsCarryMemberCount()
    {
        await _h.PostAsync("groups", _root, new { name = "staff", permissions = new string[0] });
        for (var i = 0; i < 3; i++) await _h.PostAsync("users", _root, new { name = $"u{i}", email = $"u{i}@t.com", groups = i == 0 ? new[] { "users" } : new[] { "users", "staff" } });
        await _h.SendAsync(HttpMethod.Put, "users/u2", _root, new { disabled = true });

        var s = await Stats();
        Assert.Equal(4, s.GetProperty("users").GetInt32());
        Assert.Equal(1, s.GetProperty("disabled").GetInt32());
        Assert.Equal(1, s.GetProperty("activeLast7Days").GetInt32()); // root signed in
        Assert.Equal(3, s.GetProperty("neverSignedIn").GetInt32());
        Assert.Equal(4, s.GetProperty("newLast30Days").GetInt32());
        Assert.Equal(3, s.GetProperty("groups").GetInt32());
        Assert.Equal(1, s.GetProperty("customGroups").GetInt32());
        Assert.Equal(1, s.GetProperty("sessions").GetInt32());
        Assert.Equal(1, s.GetProperty("usersWithSessions").GetInt32());

        var groups = (await ReadJsonAsync(await _h.GetAsync("groups", _root))).EnumerateArray().ToDictionary(g => g.GetProperty("name").GetString()!, g => g.GetProperty("memberCount").GetInt32());
        Assert.Equal(1, groups["admin"]);
        Assert.Equal(3, groups["users"]);
        Assert.Equal(2, groups["staff"]);
        var paged = (await ReadJsonAsync(await _h.GetAsync("groups?page=1&q=staff", _root))).GetProperty("items")[0];
        Assert.Equal(2, paged.GetProperty("memberCount").GetInt32());
        Assert.False((await ReadJsonAsync(await _h.GetAsync("groups/staff", _root))).TryGetProperty("memberCount", out _));
    }

    [Fact]
    public async Task Groups_CarryMemberCountOnlyWithUsersRead()
    {
        await _h.PostAsync("groups", _root, new { name = "staff", permissions = new string[0] });
        var plain = await _h.UserWithPermissionsAsync(_root, "plain"); // no users:read

        var all = (await ReadJsonAsync(await _h.GetAsync("groups", plain))).EnumerateArray().ToList();
        Assert.Equal(4, all.Count); // admin, users, staff, plain-group
        Assert.All(all, g => Assert.False(g.TryGetProperty("memberCount", out _)));
        var paged = await ReadJsonAsync(await _h.GetAsync("groups?page=1&size=100", plain));
        Assert.Equal(4, paged.GetProperty("total").GetInt32());
        Assert.All(paged.GetProperty("items").EnumerateArray(), g => Assert.False(g.TryGetProperty("memberCount", out _)));

        Assert.All((await ReadJsonAsync(await _h.GetAsync("groups", _root))).EnumerateArray(), g => Assert.True(g.TryGetProperty("memberCount", out _)));
        Assert.All((await ReadJsonAsync(await _h.GetAsync("groups?page=1&size=100", _root))).GetProperty("items").EnumerateArray(), g => Assert.True(g.TryGetProperty("memberCount", out _)));
    }

    [Fact]
    public async Task Stats_CountOnlyUnexpiredSessions_AndTheTimeWindows()
    {
        await _h.LoginAsync("root", "root");
        var second = (await _h.LoginAsync("root", "root")).Item1;
        Assert.Equal(3, (await Stats()).GetProperty("sessions").GetInt32());
        Assert.Equal(1, (await Stats()).GetProperty("usersWithSessions").GetInt32());

        // the first sessions are idle past the 30 minute timeout; the second one is kept alive
        _h.Time.Advance(TimeSpan.FromMinutes(20));
        Assert.Equal(200, (int)(await _h.GetAsync("users/stats", second)).StatusCode);
        _h.Time.Advance(TimeSpan.FromMinutes(15));
        var s = await Stats(second);
        Assert.Equal(1, s.GetProperty("sessions").GetInt32());

        _h.Time.Advance(TimeSpan.FromDays(8));
        var again = (await _h.LoginAsync("root", "root")).Item1;
        var later = await Stats(again);
        Assert.Equal(1, later.GetProperty("activeLast7Days").GetInt32()); // only the sign-in just made
        Assert.Equal(1, later.GetProperty("newLast30Days").GetInt32());
        _h.Time.Advance(TimeSpan.FromMinutes(10));
        // the sign-in of 8 days later (10 minutes idle) and the one just made
        Assert.Equal(2, (await Stats(await _h.RootTokenAsync())).GetProperty("sessions").GetInt32());
    }

    [Fact]
    public async Task Stats_NeedUsersRead()
    {
        Assert.Equal(401, (int)(await _h.GetAsync("users/stats")).StatusCode);
    }
}

public class PaginationAuditTests : IDisposable
{
    private readonly Microsoft.Data.Sqlite.SqliteConnection _connection = new("Data Source=:memory:");

    public PaginationAuditTests() => _connection.Open();

    public void Dispose() => _connection.Dispose();

    private static async Task SeedAsync(Qodalis.Server.Abstractions.Audit.IAuditStore store)
    {
        for (var i = 0; i < 7; i++)
            await store.LogAsync(new Qodalis.Server.Abstractions.Audit.AuditEntry { Event = i % 2 == 0 ? "login" : "user_updated", Username = $"user{i}", Actor = "root", Details = $"entry number {i}", Timestamp = 1000 + i });
    }

    private static Func<string, Task<(int, JsonElement)>> Getter(Qodalis.Server.Abstractions.Audit.IAuditStore store) => async query =>
    {
        var http = new DefaultHttpContext();
        http.Request.QueryString = new QueryString(query.Contains('?') ? query[query.IndexOf('?')..] : "");
        var controller = new Qodalis.Server.Plugin.Audit.Controllers.QdAuditController(store) { ControllerContext = new ControllerContext { HttpContext = http } };
        var qs = http.Request.Query;
        string? S(string k) => qs.TryGetValue(k, out var v) ? v.ToString() : null;
        return PagingChecks.Of(await controller.GetEntries(S("event"), S("username"), S("actor"), null, null, S("from"), S("to"), S("q")));
    };

    public static IEnumerable<object[]> Stores()
    {
        yield return [false];
        yield return [true];
    }

    [Theory]
    [MemberData(nameof(Stores))]
    public async Task Audit_IsPaged_NewestFirst_WithQ_AndKeepsTheOldAnswerWithoutPage(bool ef)
    {
        Qodalis.Server.Abstractions.Audit.IAuditStore store;
        if (ef)
        {
            var options = new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<Qodalis.Server.Plugin.Audit.EfCore.AuditStorageDbContext>().UseSqlite(_connection).Options;
            store = new Qodalis.Server.Plugin.Audit.EfCore.EfCoreAuditStore(new SqliteContextFactory<Qodalis.Server.Plugin.Audit.EfCore.AuditStorageDbContext>(options, o => new Qodalis.Server.Plugin.Audit.EfCore.AuditStorageDbContext(o)));
        }
        else store = new Qodalis.Server.Plugin.Audit.InMemoryAuditStore();
        await SeedAsync(store);
        var get = Getter(store);

        await PagingChecks.CheckAsync(get, "x?a=1", 7);
        var (_, newest) = await get("x?page=1&size=2");
        Assert.Equal("user6", newest.GetProperty("items")[0].GetProperty("username").GetString());
        Assert.Equal(4, (await get("x?page=1&event=LOGIN")).Item2.GetProperty("total").GetInt32());
        Assert.Equal(1, (await get("x?page=1&q=NUMBER%203")).Item2.GetProperty("total").GetInt32());
        Assert.Equal(7, (await get("x?page=1&q=root")).Item2.GetProperty("total").GetInt32());
        Assert.Equal(4, (await get("x?page=1&size=1&event=login&q=user")).Item2.GetProperty("total").GetInt32());
        Assert.Equal(JsonValueKind.Array, PagingChecks.Of(await new Qodalis.Server.Plugin.Audit.Controllers.QdAuditController(store).GetEntries(null, null, null, null, null)).Body.ValueKind);
    }

    [Theory]
    [MemberData(nameof(Stores))]
    public async Task AuditStats_CountTheWholeRange_PerBucketAndPerEvent_WithTheListFilters(bool ef)
    {
        Qodalis.Server.Abstractions.Audit.IAuditStore store;
        if (ef)
        {
            var options = new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<Qodalis.Server.Plugin.Audit.EfCore.AuditStorageDbContext>().UseSqlite(_connection).Options;
            store = new Qodalis.Server.Plugin.Audit.EfCore.EfCoreAuditStore(new SqliteContextFactory<Qodalis.Server.Plugin.Audit.EfCore.AuditStorageDbContext>(options, o => new Qodalis.Server.Plugin.Audit.EfCore.AuditStorageDbContext(o)));
        }
        else store = new Qodalis.Server.Plugin.Audit.InMemoryAuditStore(5000);
        await SeedAsync(store);
        // more than the 1000-entry page cap: 1100 more "bulk" entries in the same range
        for (var i = 0; i < 1100; i++)
            await store.LogAsync(new Qodalis.Server.Abstractions.Audit.AuditEntry { Event = "bulk", Username = "bulk", Timestamp = 1000 + i % 7 });

        async Task<JsonElement> Stats(string query)
        {
            var http = new DefaultHttpContext();
            var controller = new Qodalis.Server.Plugin.Audit.Controllers.QdAuditController(store) { ControllerContext = new ControllerContext { HttpContext = http } };
            var qs = new QueryString("?" + query);
            http.Request.QueryString = qs;
            string? S(string k) => http.Request.Query.TryGetValue(k, out var v) ? v.ToString() : null;
            var (status, body) = PagingChecks.Of(await controller.GetStats(S("event"), S("username"), S("actor"), S("q"), S("from"), S("to"), S("buckets")));
            Assert.Equal(200, status);
            return body;
        }

        var all = await Stats("from=1000&to=1007&buckets=7");
        Assert.Equal(1107, all.GetProperty("total").GetInt32());
        Assert.Equal(7, all.GetProperty("buckets").GetArrayLength());
        Assert.Equal(1107, all.GetProperty("buckets").EnumerateArray().Sum(b => b.GetProperty("count").GetInt32()));
        Assert.Equal("bulk", all.GetProperty("byEvent")[0].GetProperty("event").GetString());
        Assert.Equal(1100, all.GetProperty("byEvent")[0].GetProperty("count").GetInt32());
        Assert.Equal(4, all.GetProperty("byEvent").EnumerateArray().Single(e => e.GetProperty("event").GetString() == "login").GetProperty("count").GetInt32());
        // 7 entries by "root" and 1100 "bulk" ones without an actor; 30 more by 25 other actors
        Assert.Equal(1, all.GetProperty("actors").GetInt32());
        Assert.Equal("root", all.GetProperty("byActor")[0].GetProperty("actor").GetString());
        Assert.Equal(7, all.GetProperty("byActor")[0].GetProperty("count").GetInt32());
        for (var i = 0; i < 25; i++)
            for (var n = 0; n <= i % 3; n++) await store.LogAsync(new Qodalis.Server.Abstractions.Audit.AuditEntry { Event = "act", Username = "x", Actor = $"actor{i:00}", Timestamp = 1000 });
        var more = await Stats("from=1000&to=1007&buckets=7");
        Assert.Equal(26, more.GetProperty("actors").GetInt32());
        Assert.Equal(20, more.GetProperty("byActor").GetArrayLength()); // the top 20
        Assert.Equal(7, more.GetProperty("byActor")[0].GetProperty("count").GetInt32());
        Assert.True(more.GetProperty("byActor")[19].GetProperty("count").GetInt32() >= 1);
        Assert.Equal(1000, all.GetProperty("oldest").GetInt64());
        Assert.Equal(1006, all.GetProperty("newest").GetInt64());
        // each bucket splits its count by event
        foreach (var bucket in all.GetProperty("buckets").EnumerateArray())
            Assert.Equal(bucket.GetProperty("count").GetInt32(), bucket.GetProperty("byEvent").EnumerateArray().Sum(e => e.GetProperty("count").GetInt32()));
        Assert.Contains(all.GetProperty("buckets")[0].GetProperty("byEvent").EnumerateArray(), e => e.GetProperty("event").GetString() == "login");
        var none = await Stats("from=5000&to=6000&buckets=2");
        Assert.Equal(JsonValueKind.Null, none.GetProperty("oldest").ValueKind);
        Assert.Equal(JsonValueKind.Null, none.GetProperty("newest").ValueKind);
        Assert.Equal(7, (await Stats("from=1000&to=1007&actor=ROOT")).GetProperty("total").GetInt32());
        Assert.Equal(0, (await Stats("from=1000&to=1007&actor=nobody")).GetProperty("total").GetInt32());
        // the filters of the list narrow it; a narrower range leaves entries out
        Assert.Equal(4, (await Stats("from=1000&to=1007&event=login")).GetProperty("total").GetInt32());
        Assert.Equal(1, (await Stats("from=1000&to=1007&q=NUMBER%203")).GetProperty("total").GetInt32());
        Assert.Equal(2, (await Stats("from=1000&to=1003&event=login&buckets=3")).GetProperty("total").GetInt32());
        Assert.Equal(0, (await Stats("from=5000&to=6000&buckets=2")).GetProperty("total").GetInt32());
    }
}
