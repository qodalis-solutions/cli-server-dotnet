using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Health;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

/// <summary>Each sign-in provider is in the health list from the start (<c>identity:&lt;id&gt;</c>): unknown until its first profile read, failing when it cannot be read, gone when the host stops (contract 37, 38).</summary>
public sealed class IdentityHealthTests
{
    private static QdServiceStatus? Entry(IdentityHarness h) =>
        h.Host.Service<IQdServiceHealth>().GetAll().FirstOrDefault(s => s.Id == "identity:github");

    [Fact]
    public async Task TheProviderIsListedAtStartAsUnknown_FailingWhenTheExchangeFailed_OkAgainAfter()
    {
        var fake = new FakeGitHub();
        await using var h = await IdentityHarness.StartAsync(identity: o => o.AllowSignUp(), fake: fake);
        var listed = Entry(h)!;
        Assert.Equal(("Sign-in: GitHub", "GitHub sign-in", "unknown"), (listed.Name, listed.Description, listed.State));

        fake.TokenStatus = 500;
        Assert.Equal("provider_error", IdentityHarness.ErrorOf(await h.SignInAsync()));
        Assert.Equal("failing", Entry(h)!.State);

        fake.TokenStatus = 200;
        Assert.Contains("#token=", IdentityHarness.Location(await h.SignInAsync()));
        Assert.Equal("ok", Entry(h)!.State);
    }

    [Fact]
    public async Task ACodeThePersonCannotUse_AccessDeniedByThem_DoesNotFailTheProvider()
    {
        await using var h = await IdentityHarness.StartAsync();
        var attempt = await h.StartAsync();
        var res = await h.GetAsync($"{IdentityHarness.Callback}?error=access_denied&state={attempt.State}", attempt.CookieValue);
        Assert.Equal("access_denied", IdentityHarness.ErrorOf(res));
        Assert.Equal("unknown", Entry(h)!.State);
    }

    [Fact]
    public async Task TheEntryLeavesTheListWhenTheHostStops()
    {
        var h = await IdentityHarness.StartAsync();
        var health = h.Host.Service<IQdServiceHealth>();
        Assert.NotNull(Entry(h));
        await h.DisposeAsync();
        Assert.DoesNotContain(health.GetAll(), s => s.Id == "identity:github");
    }
}
