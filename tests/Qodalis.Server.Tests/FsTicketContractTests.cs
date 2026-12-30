using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Cache;
using Qodalis.Server.FileSystem;
using Qodalis.Server.Plugin.FileSystem;
using Qodalis.Server.Security;
using Qodalis.Server.Cache;
using Qodalis.Server.Tests.Helpers;
using static Qodalis.Server.Tests.Helpers.UsersTestHost;

namespace Qodalis.Server.Tests;

/// <summary>Download tickets, cases ticket-1 to ticket-9 of the Node CONTRACT.md, on a server protected by the users plugin.</summary>
public class FsTicketContractTests : IAsyncLifetime
{
    private const string Url = "/api/qd/fs/download?path=/pic.txt&inline=1";
    private UsersTestHost _h = null!;
    private string _root = string.Empty;

    public async Task InitializeAsync()
    {
        _h = await UsersTestHost.StartAsync(configureQd: qd => qd.AddFileSystem());
        _root = await _h.RootTokenAsync();
        await _h.Service<IFileStorageProvider>().WriteFileAsync("/pic.txt", "0123456789");
        await _h.Service<IFileStorageProvider>().MkdirAsync("/d", true);
    }

    public async Task DisposeAsync() => await _h.DisposeAsync();

    private async Task<string> TicketAsync(string token) =>
        (await ReadJsonAsync(await _h.PostAsync("/api/qd/fs/ticket", token))).GetProperty("ticket").GetString()!;

    private static string? Header(HttpResponseMessage res, string name) =>
        res.Headers.TryGetValues(name, out var v) || res.Content.Headers.TryGetValues(name, out v) ? string.Join(",", v) : null;

    /// <summary>The header is parsed and rewritten by the HTTP client, so the order of its directives is not the one sent.</summary>
    internal static void AssertTicketCache(string? value)
    {
        Assert.NotNull(value);
        Assert.Contains("private", value);
        Assert.Contains("max-age=300", value);
    }

    private async Task<string> ReaderAsync(string name = "reader", params string[] permissions) =>
        await _h.UserWithPermissionsAsync(_root, name, permissions.Length == 0 ? ["files:read"] : permissions);

    [Fact]
    public async Task Ticket1_Issues64HexFor300Seconds_NeedsASignInAndTheReadPermission()
    {
        var token = await ReaderAsync();
        var res = await _h.PostAsync("/api/qd/fs/ticket", token);
        Assert.Equal(200, (int)res.StatusCode);
        var json = await ReadJsonAsync(res);
        Assert.Matches("^[0-9a-f]{64}$", json.GetProperty("ticket").GetString()!);
        Assert.Equal(300, json.GetProperty("expiresIn").GetInt32());
        Assert.NotEqual(json.GetProperty("ticket").GetString(), await TicketAsync(token));
        Assert.Equal(401, (int)(await _h.PostAsync("/api/qd/fs/ticket", null)).StatusCode);
        var writer = await ReaderAsync("writer", "files:write");
        Assert.Equal(403, (int)(await _h.PostAsync("/api/qd/fs/ticket", writer)).StatusCode);
    }

    [Fact]
    public async Task Ticket2_OpensTheInlineDownloadWithoutASignIn_WithTheSandboxHeaders_AndIsReusable()
    {
        var ticket = await TicketAsync(await ReaderAsync());
        for (var i = 0; i < 3; i++)
        {
            var res = await _h.GetAsync($"{Url}&ticket={ticket}");
            Assert.Equal(200, (int)res.StatusCode);
            Assert.Equal("0123456789", await res.Content.ReadAsStringAsync());
            Assert.Equal("inline", Header(res, "Content-Disposition"));
            Assert.Equal("default-src 'none'; style-src 'unsafe-inline'; sandbox", Header(res, "Content-Security-Policy"));
            Assert.Equal("nosniff", Header(res, "X-Content-Type-Options"));
            AssertTicketCache(Header(res, "Cache-Control"));
            Assert.Equal("no-referrer", Header(res, "Referrer-Policy"));
        }
        // a normal sign-in download carries neither
        var plain = await _h.GetAsync(Url, await ReaderAsync("plain"));
        Assert.Null(Header(plain, "Referrer-Policy"));
        Assert.DoesNotContain("max-age=300", Header(plain, "Cache-Control") ?? "");
    }

    [Theory]
    [InlineData("nope")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public async Task Ticket3_AWrongOrMalformedTicket_Is401InvalidTicket(string ticket)
    {
        var res = await _h.GetAsync($"{Url}&ticket={ticket}");
        Assert.Equal(401, (int)res.StatusCode);
        Assert.Equal("invalid_ticket", (await ReadJsonAsync(res)).GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("&inline=1&attachment=1")]
    public async Task Ticket3_TheFlagIsCheckedBeforeTheTicketIsLookedUp(string flags)
    {
        // a ticket that does not exist, and no (or both) delivery flags: 400 before any lookup, not 401
        var res = await _h.GetAsync($"/api/qd/fs/download?path=/pic.txt{flags}&ticket=unknown");
        Assert.Equal(400, (int)res.StatusCode);
        Assert.Equal("invalid_request", (await ReadJsonAsync(res)).GetProperty("code").GetString());
    }

    [Fact]
    public async Task Ticket3_ALongTicket_AndAnEmptyOne()
    {
        var res = await _h.GetAsync($"{Url}&ticket={new string('a', 300)}");
        Assert.Equal(401, (int)res.StatusCode);
        Assert.Equal("invalid_ticket", (await ReadJsonAsync(res)).GetProperty("code").GetString());
        // empty: no ticket at all, so the normal sign-in applies
        Assert.Equal(401, (int)(await _h.GetAsync($"{Url}&ticket=")).StatusCode);
    }

    [Fact]
    public async Task Ticket5_AnyOtherRouteOrMethod_IgnoresIt_AndDownloadNeedsExactlyOneFlag()
    {
        var ticket = await TicketAsync(await ReaderAsync());
        foreach (var url in new[] { $"/api/qd/fs/stat?path=/pic.txt&inline=1&ticket={ticket}", $"/api/qd/fs/ls?path=/&ticket={ticket}", $"/api/qd/fs/cat?path=/pic.txt&inline=1&ticket={ticket}" })
        {
            var res = await _h.GetAsync(url);
            Assert.Equal(401, (int)res.StatusCode);
            Assert.False((await ReadJsonAsync(res)).TryGetProperty("code", out _), url);
        }
        Assert.Equal(401, (int)(await _h.PostAsync($"/api/qd/fs/ticket?inline=1&ticket={ticket}", null)).StatusCode);
        foreach (var q in new[] { "", "&inline=0", "&inline=1&attachment=1" })
        {
            var res = await _h.GetAsync($"/api/qd/fs/download?path=/pic.txt{q}&ticket={ticket}");
            Assert.Equal(400, (int)res.StatusCode);
            Assert.Equal("invalid_request", (await ReadJsonAsync(res)).GetProperty("code").GetString());
        }
    }

    [Fact]
    public async Task Ticket5b_AttachmentWithATicket_ForcesTheAttachmentDisposition()
    {
        var ticket = await TicketAsync(await ReaderAsync());
        var res = await _h.GetAsync($"/api/qd/fs/download?path=/pic.txt&attachment=1&ticket={ticket}");
        Assert.Equal(200, (int)res.StatusCode);
        Assert.Equal("0123456789", await res.Content.ReadAsStringAsync());
        Assert.StartsWith("attachment; filename=\"pic.txt\"", Header(res, "Content-Disposition"));
        Assert.Null(Header(res, "Content-Security-Policy"));
        AssertTicketCache(Header(res, "Cache-Control"));
        Assert.Equal("no-referrer", Header(res, "Referrer-Policy"));
    }

    [Fact]
    public async Task Ticket6_TheReadPermission_IsCheckedOnEveryRequest()
    {
        var token = await ReaderAsync("revoked");
        var ticket = await TicketAsync(token);
        Assert.Equal(200, (int)(await _h.GetAsync($"{Url}&ticket={ticket}")).StatusCode);
        Assert.Equal(200, (int)(await _h.PutAsync("groups/revoked-group", _root, new { permissions = new[] { "commands:execute" } })).StatusCode);
        Assert.Equal(403, (int)(await _h.GetAsync($"{Url}&ticket={ticket}")).StatusCode);
    }

    [Fact]
    public async Task Ticket7_ADisabledUser_EndsItsTickets()
    {
        var token = await ReaderAsync("disabled");
        var ticket = await TicketAsync(token);
        Assert.Equal(200, (int)(await _h.PutAsync("users/disabled", _root, new { disabled = true })).StatusCode);
        var res = await _h.GetAsync($"{Url}&ticket={ticket}");
        Assert.Equal(401, (int)res.StatusCode);
        Assert.Equal("invalid_ticket", (await ReadJsonAsync(res)).GetProperty("code").GetString());
    }

    [Fact]
    public async Task Ticket8_ARangeIs206_ThePathIsStillValidated()
    {
        var ticket = await TicketAsync(await ReaderAsync());
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{Url}&ticket={ticket}");
        request.Headers.Range = new RangeHeaderValue(2, 4);
        var ranged = await _h.Client.SendAsync(request);
        Assert.Equal(206, (int)ranged.StatusCode);
        Assert.Equal("bytes 2-4/10", Header(ranged, "Content-Range"));
        Assert.Equal("234", await ranged.Content.ReadAsStringAsync());
        AssertTicketCache(Header(ranged, "Cache-Control"));
        Assert.Equal(404, (int)(await _h.GetAsync($"/api/qd/fs/download?path=/missing&inline=1&ticket={ticket}")).StatusCode);
        var dir = await _h.GetAsync($"/api/qd/fs/download?path=/d&inline=1&ticket={ticket}");
        Assert.Equal(400, (int)dir.StatusCode);
        Assert.DoesNotContain("max-age=300", Header(dir, "Cache-Control") ?? "");
    }

    [Fact]
    public async Task Ticket8_A416_KeepsNoDownloadOrTicketHeader()
    {
        var ticket = await TicketAsync(await ReaderAsync());
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{Url}&ticket={ticket}");
        request.Headers.Range = new RangeHeaderValue(100, null);
        var res = await _h.Client.SendAsync(request);
        Assert.Equal(416, (int)res.StatusCode);
        Assert.Equal("bytes */10", Header(res, "Content-Range"));
        Assert.Equal("range_not_satisfiable", (await ReadJsonAsync(res)).GetProperty("code").GetString());
        foreach (var name in new[] { "Content-Disposition", "Cache-Control", "Referrer-Policy", "Content-Security-Policy", "X-Content-Type-Options", "ETag", "Last-Modified", "Accept-Ranges" })
            Assert.Null(Header(res, name));
    }

    [Fact]
    public async Task HeadWithATicket_IsAccepted_AndNeedsNoWritePermission()
    {
        var ticket = await TicketAsync(await ReaderAsync());
        using var head = new HttpRequestMessage(HttpMethod.Head, $"{Url}&ticket={ticket}");
        Assert.Equal(200, (int)(await _h.Client.SendAsync(head)).StatusCode);
        using var signedIn = new HttpRequestMessage(HttpMethod.Head, Url);
        signedIn.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await ReaderAsync("headreader"));
        Assert.Equal(200, (int)(await _h.Client.SendAsync(signedIn)).StatusCode);
    }
}

/// <summary>Ticket cases that need no sign-in provider: expiry with a fake clock (ticket-4) and an unprotected server (ticket-9).</summary>
public class FsTicketUnitTests
{
    [Fact]
    public async Task Ticket4_ATicketExpiresAfter300Seconds()
    {
        long now = 1_000_000;
        var cache = new QdCache(new QdCacheInit { Store = new MemoryCacheStore() });
        var tickets = new FsDownloadTickets(cache, null, () => now);
        var (ticket, expiresIn) = await tickets.IssueAsync(new QdPrincipal("u1", "ann", ["files:read"]));
        Assert.Equal(300, expiresIn);
        now += 299_000;
        Assert.NotNull(await tickets.ResolveAsync(ticket));
        now += 2_000;
        Assert.Null(await tickets.ResolveAsync(ticket));
        Assert.Null(await tickets.ResolveAsync(null));
        Assert.Null(await tickets.ResolveAsync(new string('a', 300)));
    }

    [Fact]
    public async Task Ticket9_AnUnprotectedServer_HasTheRoute_AndTheDownloadNeedsNone()
    {
        await using var h = await FsHarness.StartAsync("in-memory");
        await h.PutAsync("pic.txt", "x");
        var res = await h.PostAsync("/api/qd/fs/ticket", new { });
        Assert.Equal(200, res.Code);
        var ticket = res.Json.GetProperty("ticket").GetString()!;
        Assert.Matches("^[0-9a-f]{64}$", ticket);
        Assert.Equal(300, res.Json.GetProperty("expiresIn").GetInt32());
        var dl = await h.GetAsync($"/api/qd/fs/download?path=/pic.txt&inline=1&ticket={ticket}");
        Assert.Equal(200, dl.Code);
        FsTicketContractTests.AssertTicketCache(dl.Header("Cache-Control"));
    }
}
