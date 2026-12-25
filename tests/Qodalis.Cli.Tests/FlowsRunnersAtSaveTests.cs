using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Flows;
using Qodalis.Cli.Plugin.Flows;
using Qodalis.Cli.Plugin.Jobs.Definitions;
using Qodalis.Cli.Security;

namespace Qodalis.Cli.Tests;

/// <summary>Runners are for people (spec 7c): jobs, custom actions and subflow steps are checked when they are saved, not when they run (port of Node's flows-runners-at-save.test.ts).</summary>
public sealed class FlowsRunnersAtSaveTests
{
    private static readonly CliPrincipal Sys = FlowsService.SystemCaller;

    private static CliPrincipal Caller(string id, params string[] permissions) => new(id, id, permissions);

    private static JsonObject FlowDef(JsonObject? extra = null)
    {
        var def = JsonNode.Parse("""
            {"schema":1,"nodes":[{"id":"trigger","type":"trigger.manual","config":{}},{"id":"done","type":"control.end","config":{"output":{"ok":true}}}],
             "edges":[{"id":"e1","from":"trigger","to":"done","port":"out"}]}
            """)!.AsObject();
        if (extra != null) foreach (var (k, v) in extra) def[k] = v?.DeepClone();
        return def;
    }

    private static JsonObject JobOf(string name, string flow) =>
        JsonNode.Parse($$$"""{"name":"{{{name}}}","interval":"1m","permissions":["flows:run"],"run":{"type":"flow","flow":"{{{flow}}}"}}""")!.AsObject();

    /// <summary>Only bob may start the flow gated; ann holds flows:run but is not a runner.</summary>
    private static async Task<JobsHost> SetupAsync()
    {
        var h = await JobsHost.StartAsync(new JobsHostOptions { Flows = true });
        var flows = h.Service<FlowsService>();
        flows.ActorMatcher = (c, actors, _) => Task.FromResult(actors.Users?.Contains(c.UserId ?? "") == true);
        var gated = await flows.CreateAsync(Sys, new FlowCreateRequest { Name = JsonValue.Create("gated"), Definition = FlowDef(new JsonObject { ["runners"] = JsonNode.Parse("""{"users":["bob"]}""") }) });
        await flows.PublishAsync(Sys, gated.Id);
        var open = await flows.CreateAsync(Sys, new FlowCreateRequest { Name = JsonValue.Create("open"), Definition = FlowDef() });
        await flows.PublishAsync(Sys, open.Id);
        return h;
    }

    [Fact]
    public async Task AJobOfKindFlow_TheSaverMustBeARunner_PermissionEscalationNamingTheFlow_TheRunItselfIsNotCheckedAgain()
    {
        await using var h = await SetupAsync();
        var ann = Caller("ann", "jobs:edit", "jobs:read", "flows:run");
        var bob = Caller("bob", "jobs:edit", "jobs:read", "flows:run");
        var refused = await Assert.ThrowsAsync<JobDefinitionException>(() => h.Jobs.CreateAsync(ann, JobOf("by-ann", "gated")));
        Assert.Equal((403, "permission_escalation"), (refused.Status, refused.Code));
        Assert.Equal("gated", refused.Details!["flow"]!.GetValue<string>());
        Assert.Contains("gated", refused.Message);
        Assert.Equal("open-by-ann", (await h.Jobs.CreateAsync(ann, JobOf("open-by-ann", "open"))).Name);
        Assert.Equal("by-bob", (await h.Jobs.CreateAsync(bob, JobOf("by-bob", "gated"))).Name);
        // the job runs as itself (no user): the flow's runners do not stop it
        var result = await h.Jobs.TestAsync(Sys, "by-bob");
        Assert.Equal("completed", result.Status);
    }

    [Fact]
    public async Task ACustomActionOfKindFlow_IsCheckedOnCreateAndUpdate()
    {
        await using var h = await SetupAsync();
        var actions = h.Service<FlowActionsService>();
        var action = JsonNode.Parse("""{"name":"start_gated","run":{"type":"flow","flow":"gated"}}""")!.AsObject();
        var ann = Caller("ann", "flows:edit", "flows:read", "flows:run");
        var bob = Caller("bob", "flows:edit", "flows:read", "flows:run");
        var refused = await Assert.ThrowsAsync<FlowsException>(() => actions.CreateAsync(ann, new FlowActionRequest { Definition = action }));
        Assert.Equal((403, "permission_escalation", "gated"), (refused.Status, refused.Code, refused.Details!["flow"]!.GetValue<string>()));
        var made = await actions.CreateAsync(bob, new FlowActionRequest { Definition = action });
        var changed = (JsonObject)action.DeepClone();
        changed["title"] = "x";
        var update = await Assert.ThrowsAsync<FlowsException>(() => actions.UpdateAsync(ann, "start_gated", new FlowActionRequest { Definition = changed, ExpectedRevision = JsonValue.Create(made.Revision) }));
        Assert.Equal("permission_escalation", update.Code);
        var open = JsonNode.Parse("""{"name":"start_open","run":{"type":"flow","flow":"open"}}""")!;
        Assert.Equal("start_open", (await actions.CreateAsync(ann, new FlowActionRequest { Definition = open })).Name);
    }

    // The third Node test (a flow with a subflow step is checked when it is published, the subflow then starts unchecked) needs the step control.subflow, which is
    // part 3d: the publish-time check (FlowsService.CheckSubflowRunnersAsync) is in place and is ported with that step.
    [Fact]
    public async Task StartingARunnerGatedFlowByHand_IsRefusedForANonRunner()
    {
        await using var h = await SetupAsync();
        var flows = h.Service<FlowsService>();
        var refused = await Assert.ThrowsAsync<FlowsException>(() => flows.StartRunAsync("gated", null, Caller("ann", "flows:run")));
        Assert.Equal("not_runner", refused.Code);
        Assert.NotEmpty(await flows.StartRunAsync("gated", null, Caller("bob", "flows:run")));
    }
}
