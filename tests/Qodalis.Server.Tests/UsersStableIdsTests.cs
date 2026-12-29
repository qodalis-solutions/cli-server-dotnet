using Qodalis.Server.Plugin.Users.Models;
using Qodalis.Server.Plugin.Users.Stores;
using Xunit;

namespace Qodalis.Server.Tests;

/// <summary>An account can get an id of the host's choosing, so a host that keeps records by account id outside the users store (the demo's tasks) survives a restart.</summary>
public class UsersStableIdsTests
{
    private static string IdOf(string name) => $"id-of-{name.ToLowerInvariant()}";

    [Fact]
    public async Task The_store_gives_a_new_account_the_id_the_host_asks_for_and_a_random_one_when_it_does_not()
    {
        var stable = new InMemoryUserStore(IdOf);
        var ann = await stable.CreateUserAsync(new CreateUserDto { Name = "Ann", Email = "ann@x.test" });
        Assert.Equal("id-of-ann", ann.Id);
        Assert.Equal("Ann", (await stable.GetUserAsync("id-of-ann"))!.Name);
        var bob = await new InMemoryUserStore().CreateUserAsync(new CreateUserDto { Name = "bob", Email = "bob@x.test" });
        Assert.True(Guid.TryParse(bob.Id, out _));
    }

    [Fact]
    public async Task A_second_store_on_a_restart_gives_the_same_id()
    {
        var first = await new InMemoryUserStore(IdOf).CreateUserAsync(new CreateUserDto { Name = "root", Email = "root@localhost" });
        var second = await new InMemoryUserStore(IdOf).CreateUserAsync(new CreateUserDto { Name = "root", Email = "root@localhost" });
        Assert.Equal(first.Id, second.Id);
    }
}
