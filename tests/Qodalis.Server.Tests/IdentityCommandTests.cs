using Qodalis.Server.Plugin.Identity;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

/// <summary>The <c>identity</c> terminal command (contract decision 33).</summary>
public class IdentityCommandTests
{
    private static Task<OutputCommands.Result> Run(IdentityHarness h, string line, string token) =>
        OutputCommands.StreamAsync(h.Host.Client, h.Host.Service<ICliCommandRegistry>(), line, token: token);

    [Fact]
    public async Task Providers_ListsRegisteredProviders_AndIsTheDefault()
    {
        await using var h = await IdentityHarness.StartAsync();
        var root = await h.Host.RootTokenAsync();
        foreach (var line in new[] { "identity providers", "identity" })
        {
            var result = await Run(h, line, root);
            Assert.Equal(0, result.ExitCode);
            Assert.Contains("github", result.Text);
            Assert.Contains("GitHub", result.Text);
            Assert.Contains("yes", result.Text);
        }
    }

    [Fact]
    public async Task Links_ShowsPasswordAndLinks_ForYouAndAnotherUser()
    {
        await using var h = await IdentityHarness.StartAsync();
        var root = await h.Host.RootTokenAsync();
        var user = await h.Host.CreateUserAsync(root, "olga");
        await h.Store.AddAsync(new IdentityLink { Id = "l1", UserId = user.GetProperty("id").GetString()!, Provider = "github", Subject = "1", Login = "olga-gh", Email = "o@x.com", CreatedAt = 1_700_000_000_000, LastUsedAt = 1_700_000_100_000 });

        var own = await Run(h, "identity links", root);
        Assert.Contains("No linked accounts.", own.Text);
        Assert.Contains("root", own.Text);
        var other = await Run(h, "identity links --user olga", root);
        Assert.Contains("olga", other.Text);
        Assert.Contains("set", other.Text);
        Assert.Contains("olga-gh", other.Text);
        Assert.Contains("2023-11-14 22:13", other.Text);
        Assert.Contains("2023-11-14 22:15", other.Text);
    }

    [Fact]
    public async Task Unlink_RemovesTheLink_AndTheErrorsAreTheContractsTexts()
    {
        await using var h = await IdentityHarness.StartAsync();
        var root = await h.Host.RootTokenAsync();
        var user = await h.Host.CreateUserAsync(root, "paul");
        await h.Store.AddAsync(new IdentityLink { Id = "l1", UserId = user.GetProperty("id").GetString()!, Provider = "github", Subject = "1" });

        var unlinked = await Run(h, "identity unlink github --user paul", root);
        Assert.Equal(0, unlinked.ExitCode);
        Assert.Contains("Unlinked github from paul.", unlinked.Text);
        var again = await Run(h, "identity unlink github --user paul", root);
        Assert.Equal(1, again.ExitCode);
        Assert.Contains("Error: this account is not linked to that provider", again.Text);
        var unknown = await Run(h, "identity links --user nobody", root);
        Assert.Contains("Error: user not found: nobody", unknown.Text);
        var noProvider = await Run(h, "identity unlink", root);
        Assert.Contains("Error: name the provider: identity unlink <provider>", noProvider.Text);
    }

    [Fact]
    public async Task AnotherUser_NeedsThePermission_OwnUnlinkKeepsTheLastMethodRule()
    {
        await using var h = await IdentityHarness.StartAsync(identity: o => o.AllowSignUp());
        var root = await h.Host.RootTokenAsync();
        await h.Host.CreateUserAsync(root, "quinn");
        var plain = (await h.Host.LoginAsync("quinn", "pass1234")).Token;
        var denied = await Run(h, "identity links --user root", plain);
        Assert.Contains("Error: forbidden: missing permission users:read", denied.Text);
        var deniedUnlink = await Run(h, "identity unlink github --user root", plain);
        Assert.Contains("Error: forbidden: missing permission users:update", deniedUnlink.Text);

        // an account made by a sign-up has no password: its own last link stays
        var token = IdentityHarness.TokenOf(await h.SignInAsync());
        var last = await Run(h, "identity unlink github", token);
        Assert.Equal(1, last.ExitCode);
        Assert.Contains("Error: this is the only way to sign in to this account: set a password or link another provider first", last.Text);
        // an administrator removing it may
        Assert.Equal(0, (await Run(h, "identity unlink github --user octocat", root)).ExitCode);
    }
}
