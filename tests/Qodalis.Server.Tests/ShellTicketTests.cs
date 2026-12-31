using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Extensions;
using Qodalis.Server.Security;
using Qodalis.Server.Tests.Helpers;
using static Qodalis.Server.Tests.Helpers.ShellTestClient;

namespace Qodalis.Server.Tests;

/// <summary>
/// WebSocket tickets for the shell in token mode (web-cli#275): <c>POST /api/v1/qd/sessions/ws-ticket</c> answered by the core
/// when the shell is protected by a static token and the users plugin is not installed, and <c>?ticket=</c> on the shell socket.
/// </summary>
[Collection(ProcessEnvironment.Collection)]
public class ShellTicketTests
{
    private const string Route = "/api/v1/qd/sessions/ws-ticket";
    private const string Secret = "s3cret-shell-token";
    private const string Path = "/ws/v1/qd/shell";

    private static Action<QdShellOptions> Token(Action<QdShellOptions>? more = null) => o =>
    {
        o.Shell = "/bin/sh";
        o.Token = Secret;
        more?.Invoke(o);
    };

    private static string Cmd(string command, string extra) =>
        $"{Path}?cols=80&rows=24&cmd={Uri.EscapeDataString(command)}&{extra}";

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, string? authorization, string body = "{}")
    {
        var request = new HttpRequestMessage(HttpMethod.Post, Route) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
        if (authorization != null) request.Headers.TryAddWithoutValidation("Authorization", authorization);
        return client.SendAsync(request);
    }

    private static async Task<string> TicketAsync(ShellTestHost h)
    {
        var res = await PostAsync(h.Client, $"Bearer {Secret}");
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        return JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("ticket").GetString()!;
    }

    [Fact]
    public async Task Route_IssuesTicket_ForTheRightBearer()
    {
        await using var h = await ShellTestHost.StartAsync(qd => qd.EnableShell(Token()));
        var res = await PostAsync(h.Client, $"bearer {Secret}", body: "");
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        Assert.Contains("no-store", res.Headers.CacheControl?.ToString());
        var json = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;
        Assert.Matches(new Regex("^[0-9a-f]{64}$"), json.GetProperty("ticket").GetString()!);
        Assert.Equal(30, json.GetProperty("expiresIn").GetInt32());
        Assert.DoesNotContain(h.Logs.Messages, m => m.Contains(Secret) || m.Contains(json.GetProperty("ticket").GetString()!));
    }

    [Fact]
    public async Task Route_Answers401WithoutBearer_AndForbiddenForAWrongOne()
    {
        await using var h = await ShellTestHost.StartAsync(qd => qd.EnableShell(Token()));
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync(h.Client, null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync(h.Client, $"Basic {Secret}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync(h.Client, "Bearer ")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(h.Client, "Bearer nope")).StatusCode);

        // the query parameter is not read here
        var viaQuery = await h.Client.PostAsync($"{Route}?_header_Authorization={Uri.EscapeDataString("Bearer " + Secret)}", new StringContent("{}"));
        Assert.Equal(HttpStatusCode.Unauthorized, viaQuery.StatusCode);
    }

    [Fact]
    public async Task Socket_OpensWithTicket_ButOnlyOnce()
    {
        await using var h = await ShellTestHost.StartAsync(qd => qd.EnableShell(Token()));
        var ticket = await TicketAsync(h);

        var ok = await CloseOfAsync(h.Host, Cmd("echo ticket-ok", $"ticket={ticket}"));
        Assert.True(ok.GotReady);
        Assert.Contains("ticket-ok", ok.Stdout);

        var again = await CloseOfAsync(h.Host, Cmd("echo no", $"ticket={ticket}"));
        Assert.Equal(4401, again.Code);
        Assert.Equal("login required", again.Reason);
        Assert.False(again.GotReady);

        var unknown = await CloseOfAsync(h.Host, Cmd("echo no", $"ticket={new string('a', 64)}"));
        Assert.Equal(4401, unknown.Code);

        Assert.DoesNotContain(h.Logs.Messages, m => m.Contains(ticket) || m.Contains(Secret));
    }

    [Fact]
    public async Task Ticket_DecidesAlone_EvenWithAValidBearerHeader()
    {
        await using var h = await ShellTestHost.StartAsync(qd => qd.EnableShell(Token()));
        var close = await CloseOfAsync(h.Host, Cmd("echo no", $"ticket={new string('b', 64)}"), r => r.Headers.Authorization = $"Bearer {Secret}");
        Assert.Equal(4401, close.Code);
    }

    [Fact]
    public async Task Socket_RefusesAnExpiredTicket()
    {
        var clock = new FakeTimeProvider();
        await using var h = await ShellTestHost.StartAsync(qd => qd.EnableShell(Token()), s => s.AddSingleton<TimeProvider>(clock));
        var ticket = await TicketAsync(h);
        clock.Advance(TimeSpan.FromSeconds(31));
        var close = await CloseOfAsync(h.Host, Cmd("echo no", $"ticket={ticket}"));
        Assert.Equal(4401, close.Code);
        Assert.False(close.GotReady);

        // a fresh one still works, and the used-up one is swept
        var fresh = await TicketAsync(h);
        Assert.Contains("fresh-ok", (await CloseOfAsync(h.Host, Cmd("echo fresh-ok", $"ticket={fresh}"))).Stdout);
    }

    [Fact]
    public async Task HeaderAndQueryTokens_StillOpenTheShell()
    {
        await using var h = await ShellTestHost.StartAsync(qd => qd.EnableShell(Token()));
        Assert.Contains("hdr-ok", (await CloseOfAsync(h.Host, Cmd("echo hdr-ok", "x=1"), r => r.Headers.Authorization = $"Bearer {Secret}")).Stdout);
        var q = "_header_Authorization=" + Uri.EscapeDataString($"Bearer {Secret}");
        Assert.Contains("qry-ok", (await CloseOfAsync(h.Host, Cmd("echo qry-ok", q))).Stdout);
    }

    [Fact]
    public async Task Route_IsStopAt503_WhenTooManyTicketsAreOutstanding()
    {
        await using var h = await ShellTestHost.StartAsync(qd => qd.EnableShell(Token()));
        h.Host.Services.GetRequiredService<QdShellTickets>().MaxOutstanding = 2;
        await TicketAsync(h);
        await TicketAsync(h);
        var full = await PostAsync(h.Client, $"Bearer {Secret}");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, full.StatusCode);
        Assert.DoesNotContain("ticket\"", await full.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Route_Is404_WhenTheShellIsDisabled()
    {
        await using var h = await ShellTestHost.StartAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(h.Client, $"Bearer {Secret}")).StatusCode);
    }

    [Fact]
    public async Task Route_Is404_WithoutAShellToken()
    {
        await using var anonymous = await ShellTestHost.StartAsync(qd => qd.EnableShell(o => o.AllowAnonymous = true));
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(anonymous.Client, $"Bearer {Secret}")).StatusCode);
        await using var locked = await ShellTestHost.StartAsync(qd => qd.EnableShell());
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(locked.Client, $"Bearer {Secret}")).StatusCode);
        await using var custom = await ShellTestHost.StartAsync(qd => qd.EnableShell(o => o.Authorize = _ => ValueTask.FromResult(true)));
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(custom.Client, $"Bearer {Secret}")).StatusCode);
    }

    [Fact]
    public async Task UsersMode_KeepsTheUsersPluginsRoute()
    {
        await using var host = await UsersTestHost.StartAsync(configureQd: qd => qd.EnableShell(Token()));
        // today: the plugin answers, and the shell token is no session
        var withShellToken = await PostAsync(host.Client, $"Bearer {Secret}");
        Assert.Equal(HttpStatusCode.Unauthorized, withShellToken.StatusCode);
        Assert.DoesNotContain("expiresIn", await withShellToken.Content.ReadAsStringAsync());

        // with a session the plugin issues its ticket as before
        var root = await host.RootTokenAsync();
        var res = await PostAsync(host.Client, $"Bearer {root}");
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        Assert.Equal(30, JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("expiresIn").GetInt32());
    }
}
