using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Tasks;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Plugin.Messaging;
using Qodalis.Server.Plugin.Tasks;

namespace Qodalis.Server.Tests;

/// <summary>The commands <c>site actions ...</c> and <c>site automations ...</c> and the MCP tools of buttons that start a flow (ports of the Node cases, plus the commands this server adds for every operation of the API).</summary>
public abstract class SiteActionsCommandsTests(SiteStoreKind kind) : SiteCommandsTestBase(kind)
{
    private async Task World()
    {
        var directory = new TestTasksDirectory();
        directory.Add("root", [], ["*"]);
        await Begin(qd =>
        {
            qd.AddMessaging(o => { o.TickInterval = TimeSpan.Zero; o.Secret = "test-secret"; });
            qd.AddTasks(t => t.Background(false).SetDirectory(() => directory));
            qd.AddFlows(f => f.WorkerIntervalMs = 20);
            qd.Services.AddSingleton<ITasksMembers>(new FakeTasksMembers());
        });
    }

    private async Task<string> FirstActionId() => (string)(await A.Get($"/sites/{SiteId}/actions")).Items[0]!["id"]!;

    [Fact]
    public async Task Actions_recipes_add_list_set_disable_stats_test_usage_and_remove()
    {
        await World();
        Assert.Matches(@"email-me[\s\S]*add-row", (await Run("site actions recipes")).Plain);
        var added = await Run($"site actions add {SiteId} recipe=email-me param-to=a@b.co page={About} name=\"Call me\" message=\"Thanks\"");
        Assert.Matches(@"Action ""Call me"" \(act-[0-9a-f]{12}\) made", added.Plain);
        var id = await FirstActionId();
        Assert.Matches(@"act-[0-9a-f]{12}[\s\S]*Call me", (await Run($"site actions list {SiteId}")).Plain);
        Assert.Equal(0, (await Run($"site actions set {SiteId} {id} per-visitor=3 failure=\"Try later\"")).ExitCode);
        (await A.Get($"/sites/{SiteId}/actions/{id}")).Body.AssertHolds("""{ "limit": { "perVisitor": 3 }, "failure": "Try later", "success": { "message": "Thanks" } }""");
        Assert.Equal(0, (await Run($"site actions set {SiteId} \"Call me\" param-to=c@d.co")).ExitCode);
        Assert.Equal("c@d.co", (string)(await A.Get($"/sites/{SiteId}/automations")).Items[0]!["recipe"]!["params"]!["to"]!);
        Assert.Equal(0, (await Run($"site actions disable {SiteId} {id}")).ExitCode);
        Assert.False((bool)(await A.Get($"/sites/{SiteId}/actions/{id}")).Body!["enabled"]!);
        Assert.Matches("Pressed 0 time", (await Run($"site actions stats {SiteId} {id}")).Plain);
        Assert.Matches("Test run .* started", (await Run($"site actions test {SiteId} {id}")).Plain);
        Assert.Matches("No button uses", (await Run($"site actions usage {SiteId} {id}")).Plain);
        Assert.Matches("Would remove|remove", (await Run($"site actions remove {SiteId} {id}")).Plain);
        Assert.Equal(1, (await A.Get($"/sites/{SiteId}/actions")).Body!["total"]!.GetValue<int>());
        Assert.Equal(0, (await Run($"site actions remove {SiteId} {id} --yes")).ExitCode);
        Assert.Equal(0, (await A.Get($"/sites/{SiteId}/actions")).Body!["total"]!.GetValue<int>());
    }

    [Fact]
    public async Task Automations_list_set_and_remove_a_form_flow_and_test_it_with_sample_values()
    {
        await World();
        var form = await A.Form(SiteId, name: "Contact");
        var made = await A.Post($"/sites/{SiteId}/actions/from-recipe", new { recipe = "email-me", @params = new { to = "a@b.co" }, target = new { kind = "form", formId = SiteApi.Id(form) } });
        var flowId = (string)made["flow"]["id"]!;
        Assert.Matches(@"flow:[\s\S]*email a@b\.co", (await Run($"site automations list {SiteId}")).Plain);
        Assert.Matches("email", (await Run($"site automations list {SiteId} kind=form --json")).Plain);
        Assert.Equal(0, (await Run($"site automations set {SiteId} flow:{flowId} param-to=z@y.co")).ExitCode);
        Assert.Equal("z@y.co", (string)(await A.Get($"/sites/{SiteId}/automations")).Items[0]!["recipe"]!["params"]!["to"]!);
        Assert.Matches("Test run .* started", (await Run($"site automations test {SiteId} {SiteApi.Id(form)} {flowId} a=x")).Plain);
        Assert.Equal(0, (await Run($"site automations remove {SiteId} flow:{flowId} --yes")).ExitCode);
        Assert.Equal(0, (await A.Get($"/sites/{SiteId}/automations")).Body!["total"]!.GetValue<int>());
    }
}

public sealed class SiteActionsCommandsMemoryTests() : SiteActionsCommandsTests(SiteStoreKind.Memory);

public sealed class SiteActionsCommandsSqliteTests() : SiteActionsCommandsTests(SiteStoreKind.Sqlite);

/// <summary>The MCP tools <c>site_actions_list</c> and <c>site_automations_list</c>.</summary>
public abstract class SiteActionsMcpTests(SiteStoreKind kind) : SiteTestBase(kind)
{
    [Fact]
    public async Task The_tools_list_the_actions_and_the_automations_of_a_site()
    {
        await Start(qd: c =>
        {
            c.AddMcp();
            c.AddMessaging(o => { o.TickInterval = TimeSpan.Zero; o.Secret = "test-secret"; });
            c.AddFlows(f => f.WorkerIntervalMs = 20);
        });
        var site = await A.Site("""{ "name": "Demo" }""");
        var siteId = SiteApi.Id(site);
        var page = SiteApi.Id(site, "homePageId");
        async Task<(bool IsError, string Text, JsonNode? Structured)> Call(string name, object args)
        {
            var json = await Mcp.RpcAsync(H.Client, "tools/call", new { name, arguments = args });
            if (!json.TryGetProperty("result", out var result)) return (true, json.GetProperty("error").GetProperty("message").GetString() ?? "", null);
            var text = result.TryGetProperty("content", out var content) && content.GetArrayLength() > 0 ? content[0].GetProperty("text").GetString() ?? "" : "";
            return (result.TryGetProperty("isError", out var e) && e.GetBoolean(), text, result.TryGetProperty("structuredContent", out var s) ? JsonNode.Parse(s.GetRawText()) : null);
        }
        Assert.Contains("No actions", (await Call("site_actions_list", new { siteId })).Text);
        Assert.Equal(201, (await A.Post($"/sites/{siteId}/actions/from-recipe", new { recipe = "email-me", @params = new { to = "a@b.co" }, target = new { kind = "button", pageId = page, blockId = "b", field = "x" }, name = "Mail me" })).Status);
        var actions = await Call("site_actions_list", new { siteId });
        Assert.False(actions.IsError, actions.Text);
        Assert.Matches(@"act-[0-9a-f]{12} Mail me \(on, flow site-act-[0-9a-f]{12}, 0 presses\)", actions.Text);
        var automations = await Call("site_automations_list", new { siteId, kind = "action" });
        Assert.Contains("Mail me -> email a@b.co", automations.Text);
        Assert.Equal(1, automations.Structured!["total"]!.GetValue<int>());
    }
}

public sealed class SiteActionsMcpMemoryTests() : SiteActionsMcpTests(SiteStoreKind.Memory);

public sealed class SiteActionsMcpSqliteTests() : SiteActionsMcpTests(SiteStoreKind.Sqlite);
