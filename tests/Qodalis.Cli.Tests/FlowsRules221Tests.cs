using System.Text.Json.Nodes;
using Qodalis.Cli.Plugin.Flows;

namespace Qodalis.Cli.Tests;

/// <summary>The rules of contract section 22.1 (permissions and identity) that need no shared vector.</summary>
public sealed class FlowsRules221Tests
{
    private static string Who(string name, params string[] permissions) => FlowsApiHost.User(name, permissions);

    private static readonly string Ann = Who("ann", "flows:read", "flows:run");
    private static readonly string Bob = Who("bob", "flows:read", "flows:run");
    private static readonly string Editor = Who("ed", "flows:read", "flows:run", "flows:edit", "flows:publish");

    private static string Def(string extra = "") => """
        {"schema":1,"nodes":[{"id":"trigger","type":"trigger.manual","config":{}},{"id":"done","type":"control.end","config":{"output":{"ok":true}}}],
         "edges":[{"id":"e1","from":"trigger","to":"done","port":"out"}]@@}
        """.Replace("@@", extra);

    private static async Task<FlowsApiHost> StartAsync()
    {
        var h = await FlowsApiHost.StartAsync();
        h.Service<FlowsService>().ActorMatcher = (c, actors, _) => Task.FromResult(actors.Users?.Contains(c.UserId ?? "") == true);
        return h;
    }

    private static string Error(FlowsReply r) => r["error"]!.GetValue<string>();

    [Fact]
    public async Task RunningTheDraft_NeedsThePermissionsTheDraftDeclares_AsPublishingDoes()
    {
        await using var h = await StartAsync();
        var id = await h.MakeAsync("drafty", Def(""","permissions":["flows:admin"]"""));
        var refused = await h.Post($"/{id}/run", """{"version":"draft"}""", Editor);
        Assert.Equal((403, "permission_escalation"), (refused.Code, Error(refused)));
        // a caller who holds them all may run it
        Assert.Equal(202, (await h.Post($"/{id}/run", """{"version":"draft"}""")).Code);
    }
}
