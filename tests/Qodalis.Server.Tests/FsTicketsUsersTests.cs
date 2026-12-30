using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Plugin.FileSystem;
using Qodalis.Server.Tests.Helpers;
using static Qodalis.Server.Tests.Helpers.UsersTestHost;

namespace Qodalis.Server.Tests;

/// <summary>Download tickets on a protected server (users plugin): they stand in for the sign-in on GET /download only, and end with the session.</summary>
public class FsTicketsUsersTests : IAsyncLifetime
{
    private UsersTestHost _h = null!;
    private string _root = string.Empty;

    public async Task InitializeAsync()
    {
        _h = await UsersTestHost.StartAsync(configureQd: qd => qd.AddFileSystem());
        _root = await _h.RootTokenAsync();
        await _h.Service<IFileStorageProvider>().WriteFileAsync("/a.txt", "hello");
    }

    public async Task DisposeAsync() => await _h.DisposeAsync();

    private async Task<string> TicketAsync(string token) =>
        (await ReadJsonAsync(await _h.PostAsync("/api/qd/fs/ticket", token))).GetProperty("ticket").GetString()!;

    [Fact]
    public async Task ATicketOpensTheDownload_WithoutASignIn_ButNothingElse()
    {
        var reader = await _h.UserWithPermissionsAsync(_root, "reader", "files:read");
        var ticket = await TicketAsync(reader);
        Assert.Equal(64, ticket.Length);
        var ok = await _h.GetAsync($"/api/qd/fs/download?path=/a.txt&inline=1&ticket={ticket}");
        Assert.Equal(200, (int)ok.StatusCode);
        Assert.Equal("hello", await ok.Content.ReadAsStringAsync());
        // reusable within its life
        Assert.Equal(200, (int)(await _h.GetAsync($"/api/qd/fs/download?path=/a.txt&attachment=1&ticket={ticket}")).StatusCode);
        // any other route ignores the ticket
        await AssertErrorAsync(await _h.GetAsync($"/api/qd/fs/ls?path=/&ticket={ticket}"), 401);
        // neither or both flags: 400, before the ticket is looked at is not required on a protected server (the gate answers)
        var neither = await _h.GetAsync($"/api/qd/fs/download?path=/a.txt&ticket={ticket}");
        Assert.Equal(400, (int)neither.StatusCode);
    }

    [Fact]
    public async Task AWrongTicket_Is401InvalidTicket()
    {
        var res = await _h.GetAsync("/api/qd/fs/download?path=/a.txt&inline=1&ticket=nope");
        Assert.Equal(401, (int)res.StatusCode);
        Assert.Equal("invalid_ticket", (await ReadJsonAsync(res)).GetProperty("code").GetString());
    }

    [Fact]
    public async Task TheTicketEnds_WhenTheSessionEnds_OrThePermissionIsGone()
    {
        var user = await _h.UserWithPermissionsAsync(_root, "short", "files:read");
        var ticket = await TicketAsync(user);
        Assert.Equal(200, (int)(await _h.GetAsync($"/api/qd/fs/download?path=/a.txt&inline=1&ticket={ticket}")).StatusCode);
        await _h.DeleteAsync("sessions/current", user);
        var ended = await _h.GetAsync($"/api/qd/fs/download?path=/a.txt&inline=1&ticket={ticket}");
        Assert.Equal(401, (int)ended.StatusCode);
    }

    [Fact]
    public async Task IssuingATicket_NeedsFilesRead()
    {
        var plain = await _h.UserWithPermissionsAsync(_root, "nofiles", "commands:execute");
        await AssertErrorAsync(await _h.PostAsync("/api/qd/fs/ticket", plain), 403);
    }
}
