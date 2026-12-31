using System.Text.Json.Nodes;
using Qodalis.Server.Security;
using Qodalis.Server.Tests.Helpers;
using Qodalis.Server.Tools;
using Xunit;

namespace Qodalis.Server.Tests;

/// <summary>The read-only tools of the users plugin: <c>users_list</c>, <c>users_get</c>, <c>users_groups</c>.</summary>
public class UsersMcpTests
{
    private static readonly QdPrincipal Reader = new("r", "reader", ["users:read"], "s1");
    private static readonly QdPrincipal Nobody = new("n", "nobody", ["commands:execute"], "s2");

    private static async Task<UsersTestHost> StartAsync() => await UsersTestHost.StartAsync(configureQd: qd => qd.AddMcp());

    private static async Task SeedAsync(UsersTestHost h)
    {
        var root = await h.RootTokenAsync();
        await h.CreateGroupAsync(root, "ops", "jobs:read");
        await h.CreateUserAsync(root, "ann", groups: ["ops"], email: "ann@test.com");
        await h.CreateUserAsync(root, "bob", groups: ["ops"], email: "bob@test.com");
        await h.CreateUserAsync(root, "carl", email: "carl@elsewhere.org");
    }

    [Fact]
    public async Task The_tools_are_listed_only_with_users_read_and_all_three_are_read_only()
    {
        await using var h = await StartAsync();
        var tools = h.Service<IQdTools>();
        string[] names = ["users_get", "users_groups", "users_list"];
        Assert.Equal(names, (await tools.ListAsync(Reader)).Where(t => t.Name.StartsWith("users_")).Select(t => t.Name).Order());
        Assert.Empty((await tools.ListAsync(Nobody)).Where(t => t.Name.StartsWith("users_")));
        foreach (var t in (await tools.ListAsync(Reader)).Where(t => t.Name.StartsWith("users_"))) Assert.True(t.Annotations?.ReadOnlyHint);
        foreach (var name in names) Assert.Equal(QdToolClass.Read, await tools.ClassifyAsync(Reader, name, new()));
    }

    [Fact]
    public async Task Users_list_pages_filters_and_orders_by_name_and_shows_only_the_explicit_fields()
    {
        await using var h = await StartAsync();
        await SeedAsync(h);
        var tools = h.Service<IQdTools>();
        var all = await tools.CallAsync(Reader, "users_list", new JsonObject());
        Assert.False(all.IsError);
        var names = all.Structured!["items"]!.AsArray().Select(i => i!["name"]!.GetValue<string>()).ToList();
        Assert.Equal(names.Order(StringComparer.Ordinal), names);
        Assert.Contains("ann", names);
        Assert.Equal(names.Count, all.Structured["total"]!.GetValue<int>());
        var page = await tools.CallAsync(Reader, "users_list", new JsonObject { ["size"] = 1, ["page"] = 2 });
        Assert.Single(page.Structured!["items"]!.AsArray());
        Assert.Equal(names.Count, page.Structured["total"]!.GetValue<int>());
        Assert.Equal(names[1], page.Structured["items"]![0]!["name"]!.GetValue<string>());
        var byGroup = await tools.CallAsync(Reader, "users_list", new JsonObject { ["q"] = "ops" });
        Assert.Equal(["ann", "bob"], byGroup.Structured!["items"]!.AsArray().Select(i => i!["name"]!.GetValue<string>()).Order());
        var byMail = await tools.CallAsync(Reader, "users_list", new JsonObject { ["q"] = "elsewhere" });
        Assert.Equal(["carl"], byMail.Structured!["items"]!.AsArray().Select(i => i!["name"]!.GetValue<string>()));
        // the explicit field list: nothing else, and no secret word anywhere
        var ann = byGroup.Structured["items"]!.AsArray().Single(i => i!["name"]!.GetValue<string>() == "ann")!.AsObject();
        Assert.All(ann.Select(p => p.Key), key => Assert.Contains(key, new[] { "id", "name", "email", "groups", "disabled", "lastSignIn" }));
        var text = all.Text.ToLowerInvariant();
        foreach (var word in new[] { "password", "hash", "credential", "token", "homedir", "mustchangepassword", "createdat" }) Assert.DoesNotContain(word, text);
    }

    [Fact]
    public async Task The_schemas_carry_the_limits_and_a_value_outside_them_is_refused_not_clamped()
    {
        await using var h = await StartAsync();
        var tools = h.Service<IQdTools>();
        var list = (await tools.ListAsync(Reader)).Single(t => t.Name == "users_list").InputSchema["properties"]!.AsObject();
        Assert.Equal(200, list["q"]!["maxLength"]!.GetValue<long>());
        Assert.Equal(1, list["page"]!["minimum"]!.GetValue<long>());
        Assert.Equal(1, list["size"]!["minimum"]!.GetValue<long>());
        Assert.Equal(100, list["size"]!["maximum"]!.GetValue<long>());
        Assert.Equal(200, (await tools.ListAsync(Reader)).Single(t => t.Name == "users_get").InputSchema["properties"]!["user"]!["maxLength"]!.GetValue<long>());
        foreach (var bad in new JsonObject[] { new() { ["size"] = 0 }, new() { ["size"] = 500 }, new() { ["page"] = 0 }, new() { ["q"] = new string('x', 201) } })
        {
            var result = await tools.CallAsync(Reader, "users_list", bad);
            Assert.True(result.IsError, bad.ToJsonString());
        }
        Assert.True((await tools.CallAsync(Reader, "users_get", new JsonObject { ["user"] = new string('x', 201) })).IsError);
        Assert.False((await tools.CallAsync(Reader, "users_list", new JsonObject { ["size"] = 100, ["page"] = 1 })).IsError);
    }

    [Fact]
    public async Task Users_get_answers_one_account_with_its_permissions_by_name_or_id_and_user_not_found_otherwise()
    {
        await using var h = await StartAsync();
        await SeedAsync(h);
        var tools = h.Service<IQdTools>();
        var byName = await tools.CallAsync(Reader, "users_get", new JsonObject { ["user"] = "ann" });
        Assert.False(byName.IsError);
        Assert.Equal(["jobs:read"], byName.Structured!["permissions"]!.AsArray().Select(p => p!.GetValue<string>()));
        Assert.Equal(["ops"], byName.Structured["groups"]!.AsArray().Select(p => p!.GetValue<string>()));
        var byId = await tools.CallAsync(Reader, "users_get", new JsonObject { ["user"] = byName.Structured["id"]!.GetValue<string>() });
        Assert.Equal("ann", byId.Structured!["name"]!.GetValue<string>());
        var missing = await tools.CallAsync(Reader, "users_get", new JsonObject { ["user"] = "ghost" });
        Assert.True(missing.IsError);
        Assert.Equal("user not found", missing.Text);
        Assert.DoesNotContain("password", byName.Text.ToLowerInvariant());
    }

    [Fact]
    public async Task Users_groups_lists_the_groups_with_permissions_and_member_counts()
    {
        await using var h = await StartAsync();
        await SeedAsync(h);
        var result = await h.Service<IQdTools>().CallAsync(Reader, "users_groups", new JsonObject());
        Assert.False(result.IsError);
        var ops = result.Structured!["items"]!.AsArray().Single(g => g!["name"]!.GetValue<string>() == "ops")!;
        Assert.Equal(2, ops["memberCount"]!.GetValue<int>());
        Assert.Equal(["jobs:read"], ops["permissions"]!.AsArray().Select(p => p!.GetValue<string>()));
        Assert.Equal(result.Structured["items"]!.AsArray().Count, result.Structured["total"]!.GetValue<int>());
    }
}
