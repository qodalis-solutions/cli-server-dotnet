using System.Text.Json;
using Qodalis.Server.Plugin.PublicApi;
using Qodalis.Server.Plugin.Users.Models;
using Qodalis.Server.Plugin.Users.Services;
using Qodalis.Server.Plugin.Users.Stores;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Config;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

/// <summary>
/// The public-api plugin's <c>api usage</c> terminal command through <c>POST /execute</c>: your own usage per token
/// and day with the quota, --days, --json, another account by name or id (tokens:read), no tokens, unknown users and
/// bad arguments. Today is 2026-11-19 (<see cref="PublicApiTestHost.LateEvening"/>).
/// </summary>
public sealed class ApiCommandTests : IAsyncLifetime
{
    private UsersTestHost? _h;
    private string _alice = null!, _auditor = null!, _root = null!;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_h != null) await _h.DisposeAsync();
    }

    private async Task<UsersTestHost> StartAsync(Func<string, PublicApiQuota>? quota = null)
    {
        _h = await PublicApiTestHost.StartAsync(o =>
        {
            if (quota != null) o.UseQuotaResolver((caller, _, _) => ValueTask.FromResult(quota(caller.UserName)));
        });
        _root = await _h.RootTokenAsync();
        _alice = await _h.UserWithPermissionsAsync(_root, "alice", "commands:execute", "rates:read");
        _auditor = await _h.UserWithPermissionsAsync(_root, "auditor", "commands:execute", "tokens:read");
        return _h;
    }

    private async Task<(int Status, string Text, JsonElement Body)> Run(string line, string? token) =>
        await ConfigCommands.RunAsync(_h!.Client, _h.Service<ICliCommandRegistry>(), line, token);

    /// <summary>The plain text a v1 client (and MCP) sees; asserts exit code 0.</summary>
    private async Task<string> Plain(string line, string? token)
    {
        var (exitCode, text) = await ConfigCommands.PlainAsync(_h!.Client, _h.Service<ICliCommandRegistry>(), line, token);
        Assert.Equal(0, exitCode);
        return text;
    }

    /// <summary>An error: one error text, exit code 1.</summary>
    private async Task<string> Error(string line, string? token)
    {
        var result = await OutputCommands.StreamAsync(_h!.Client, _h.Service<ICliCommandRegistry>(), line, token: token);
        Assert.Equal(1, result.ExitCode);
        var text = Assert.IsType<Qodalis.Server.Models.TextOutput>(Assert.Single(result.Blocks));
        Assert.Equal("error", text.Style);
        return text.Value!;
    }

    /// <summary>A host token of the user and <paramref name="requests"/> counted on each of the days.</summary>
    private async Task<(string UserId, string TokenId)> TokenWithUsageAsync(string userName, string name, Dictionary<string, int> requests)
    {
        var user = (await _h!.Service<IUserStore>().GetUserAsync(userName))!;
        var created = await _h.Service<IApiTokenManager>().CreateAsync(user.Id, new ApiTokenCreateOptions
        {
            Name = name, Audience = ApiTokenAudience.Host, Permissions = ["rates:read"],
        });
        var store = _h.Service<IPublicApiUsageStore>();
        foreach (var (day, n) in requests)
        {
            for (var i = 0; i < n; i++) await store.IncrementAsync(created.ApiToken.Id, user.Id, day, CancellationToken.None);
        }
        return (user.Id, created.ApiToken.Id);
    }

    [Fact]
    public async Task IsRegisteredAsApiWithUsage_NeedingNoPermissionBeyondCommandsExecute()
    {
        var h = await StartAsync();
        var root = h.Service<ICliCommandRegistry>().FindProcessor("api")!;
        Assert.Null(root.RequiredPermissions);
        var usage = Assert.Single(root.Processors!);
        Assert.Equal("usage", usage.Command);
        Assert.Null(usage.RequiredPermissions);
    }

    [Fact]
    public async Task Usage_YourRequestsPerDayAndToken_TotalsTodayAndTheQuota()
    {
        await StartAsync(_ => new PublicApiQuota(1000, 60));
        await TokenWithUsageAsync("alice", "website", new() { ["2026-11-19"] = 3, ["2026-11-18"] = 2, ["2026-11-04"] = 9 });
        await TokenWithUsageAsync("alice", "ci-bot", new() { ["2026-11-19"] = 10 });
        Assert.Equal(string.Join('\n',
            "User: alice",
            "Requests today: 13",
            "Quota: 1000 per day, 60 per minute",
            "Day | website | ci-bot | Total",
            "2026-11-17 | 0 | 0 | 0",
            "2026-11-18 | 2 | 0 | 2",
            "2026-11-19 | 3 | 10 | 13",
            "Total | 5 | 10 | 15"), await Plain("api usage --days 3", _alice));
        // api alone is api usage, 7 days by default
        Assert.Equal(3 + 1 + 7 + 1, (await Plain("api", _alice)).Split('\n').Length);
        Assert.EndsWith("\nTotal | 14 | 10 | 24", await Plain("api usage --days 30", _alice));
    }

    [Fact]
    public async Task Usage_V2_TypedKeyValue_AndOneNumberColumnPerTokenByPosition()
    {
        await StartAsync(_ => new PublicApiQuota(1000, 60));
        await TokenWithUsageAsync("alice", "website", new() { ["2026-11-19"] = 3 });
        await TokenWithUsageAsync("alice", "ci-bot", new() { ["2026-11-18"] = 1 });
        var result = await OutputCommands.StreamAsync(_h!.Client, _h.Service<ICliCommandRegistry>(), "api usage --days 2", token: _alice);
        Assert.Equal(0, result.ExitCode);
        var kv = Assert.IsType<Qodalis.Server.Models.KeyValueOutput>(result.Blocks[0]).Entries!;
        Assert.Equal(["User", "Requests today", "Quota"], kv.Select(e => e.Key));
        Assert.Equal([null, "number", null], kv.Select(e => e.Type));
        Assert.Equal(["alice", "3", "1000 per day, 60 per minute"], kv.Select(e => e.Value?.ToString()));
        var table = Assert.IsType<Qodalis.Server.Models.TableOutput>(result.Blocks[1]);
        Assert.Equal(["day text Day", "token1 number website", "token2 number ci-bot", "total number Total"],
            table.Columns!.Select(c => $"{c.Key} {c.Type} {c.Title}"));
        Assert.Equal(["2026-11-18", "2026-11-19", "Total"], table.Rows.Select(r => r[0]!.ToString()));
        Assert.Null(table.RowCommands);
    }

    [Fact]
    public async Task Json_TheAccountUsage_WithTheDaysAskedFor()
    {
        await StartAsync();
        var (userId, tokenId) = await TokenWithUsageAsync("alice", "website", new() { ["2026-11-19"] = 4 });
        var body = JsonDocument.Parse((await Run("api usage --days 2 --json", _alice)).Text).RootElement;
        Assert.Equal(
            $$$"""{"user":{"id":"{{{userId}}}","name":"alice"},"days":2,"today":4,"quota":{"requestsPerDay":null,"requestsPerMinute":null},"tokens":[{"tokenId":"{{{tokenId}}}","name":"website","usage":{"today":4,"last30Days":4,"days":[{"date":"2026-11-18","requests":0},{"date":"2026-11-19","requests":4}]}}]}""",
            JsonSerializer.Serialize(body));
    }

    [Fact]
    public async Task AnAccountWithoutTokens_Unlimited()
    {
        await StartAsync();
        Assert.Equal(string.Join('\n', "User: alice", "Requests today: 0", "Quota: unlimited", "alice has no API tokens."),
            await Plain("api usage", _alice));
        var info = Assert.IsType<Qodalis.Server.Models.TextOutput>(
            (await OutputCommands.StreamAsync(_h!.Client, _h.Service<ICliCommandRegistry>(), "api usage", token: _alice)).Blocks[^1]);
        Assert.Equal(("info", "alice has no API tokens."), (info.Style, info.Value));
    }

    [Fact]
    public async Task AnotherAccountsUsage_NeedsTokensRead_ByNameOrId()
    {
        await StartAsync();
        var (userId, _) = await TokenWithUsageAsync("alice", "website", new() { ["2026-11-19"] = 1 });
        Assert.Equal("Error: another account's usage needs tokens:read", await Error("api usage --user auditor", _alice));
        Assert.StartsWith("User: alice\nRequests today: 1\n", await Plain("api usage --user alice", _auditor));
        Assert.StartsWith("User: alice\nRequests today: 1\n", await Plain($"api usage --user {userId}", _auditor));
        Assert.StartsWith("User: alice\nRequests today: 1\n", await Plain("api usage --user ALICE", _root));
        // naming yourself needs nothing more
        Assert.StartsWith("User: alice\nRequests today: 1\n", await Plain("api usage --user alice", _alice));
    }

    [Fact]
    public async Task RefusesUnknownUsersAndBadArguments()
    {
        await StartAsync();
        Assert.Equal("Error: user not found: nobody", await Error("api usage --user nobody", _root));
        Assert.Equal("Error: --user needs a name or id", await Error("api usage --user", _root));
        foreach (var bad in new[] { "0", "31", "x", "2.5" })
            Assert.Equal("Error: --days must be a whole number from 1 to 30", await Error($"api usage --days {bad}", _root));
        Assert.Equal((1, "Error: user not found: nobody"),
            await ConfigCommands.PlainAsync(_h!.Client, _h.Service<ICliCommandRegistry>(), "api usage --user nobody", _root));
    }

    [Fact]
    public async Task TheQuota_AsTheResolverGivesItForTheAccount()
    {
        await StartAsync(name => name == "alice" ? new PublicApiQuota(0, null) : new PublicApiQuota(null, 5));
        Assert.Contains("\nQuota: no API access", await Plain("api usage", _alice));
        Assert.Contains("\nQuota: 5 per minute", await Plain("api usage", _auditor));
    }

    [Fact]
    public async Task AnonymousCallersAreRefused_TheUsersPluginProtectsTheServer()
    {
        await StartAsync();
        Assert.Equal(401, (await Run("api usage", null)).Status);
    }

    [Fact]
    public async Task OnAnOpenServer_NeedsTheAccount()
    {
        _h = await PublicApiTestHost.StartAsync(configureUsers: o => o.ProtectServer = false);
        Assert.Equal("Error: no signed-in user: name the account with --user <name|id>", await Error("api usage", null));
        Assert.Equal("User: root\nRequests today: 0\nQuota: unlimited\nroot has no API tokens.", await Plain("api usage --user root", null));
    }

    [Fact]
    public void FormatQuota()
    {
        Assert.Equal("unlimited", CliApiCommandProcessor.FormatQuota(PublicApiQuota.Unlimited));
        Assert.Equal("10 per day", CliApiCommandProcessor.FormatQuota(new PublicApiQuota(10, null)));
        Assert.Equal("no API access", CliApiCommandProcessor.FormatQuota(new PublicApiQuota(10, -1)));
    }
}
