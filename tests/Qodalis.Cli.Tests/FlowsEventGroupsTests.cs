using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Abstractions.Flows;
using Qodalis.Cli.Events;
using Qodalis.Cli.Plugin.Flows;

namespace Qodalis.Cli.Tests;

/// <summary>Flows triggers and waits as event groups (contract sections 3A.1, 8 and 21.4): what automation may read, delivery again after a failure.</summary>
public sealed class FlowsEventGroupsTests
{
    private static CliEventCatalog Catalog(Action<CliEventCatalogBuilder> declare)
    {
        var catalog = new CliEventCatalog();
        var builder = new CliEventCatalogBuilder();
        declare(builder);
        catalog.Add("acme", builder.Entries);
        return catalog;
    }

    private static CliEventCatalog Secret() => Catalog(e => e
        .Add("acme:secret", "needs a permission", "Acme", audience: CliEventAudienceSpec.WithPermission("acme:read"), schema: CliEventPolicy.Fields("n"))
        .Add("acme:quiet", "never starts automation", "Acme", audience: CliEventAudienceSpec.Authenticated, triggers: false, schema: CliEventPolicy.Fields("n"))
        .Add("acme:mine", "one user's", "Acme", audience: CliEventAudienceSpec.UserOnly, schema: CliEventPolicy.Fields("n"))
        .Add("acme:open", "every signed-in user", "Acme", audience: CliEventAudienceSpec.Authenticated, schema: CliEventPolicy.Fields("n")));

    [Fact]
    public async Task AFlowIsStartedByATypeWithAPermissionOnlyWhenItHoldsIt_ATypeThatNeverTriggersOrIsOneUsersStartsNothing()
    {
        // published while the types were undeclared (so valid), then the catalog learns them
        var catalog = new CliEventCatalog();
        await using var e = new TriggersEnv(new TriggersEnvOptions { Catalog = catalog });
        var without = await e.EventFlow("acme:secret", name: "without");
        var holding = await e.EventFlow("acme:secret", name: "holding", permissions: ["acme:read"]);
        var quiet = await e.EventFlow("acme:quiet", name: "quiet");
        var mine = await e.EventFlow("acme:mine", name: "mine");
        var open = await e.EventFlow("acme:open", name: "open");
        await e.Triggers.StartAsync();
        catalog.Add("acme", Secret().All().Select(x => new CliEventDeclaration(x.Type, x.Description, x.Group, null, x.Schema, null, false, x.Audience, false, x.Triggers)));

        foreach (var type in new[] { "acme:secret", "acme:quiet", "acme:mine", "acme:open" }) await e.Emit(type, TriggersEnv.D(("n", 1)));
        await e.Settle();

        Assert.Equal(0, await e.RunTotal(without.Id));
        Assert.Equal(1, await e.RunTotal(holding.Id));
        Assert.Equal(0, await e.RunTotal(quiet.Id));
        Assert.Equal(0, await e.RunTotal(mine.Id));
        Assert.Equal(1, await e.RunTotal(open.Id));
    }

    [Fact]
    public async Task ALiteralTriggerOrWaitTypeThatCannotStartTheFlow_IsAValidationIssue()
    {
        await using var e = new TriggersEnv(new TriggersEnvOptions { Catalog = Secret() });
        async Task<List<FlowIssue>> Issues(string type, string[]? permissions = null)
        {
            var flow = await e.Service.CreateAsync(FlowsService.SystemCaller, new FlowCreateRequest { Name = $"v{Guid.NewGuid():N}"[..10], Definition = TriggersEnv.EventDefinition(type, null, null, permissions) });
            return [.. flow.Issues.Where(i => i.Field == "event")];
        }
        Assert.Contains(await Issues("acme:secret"), i => i.Code == "event_permission" && i.Message.Contains("acme:read"));
        Assert.Empty(await Issues("acme:secret", ["acme:read"]));
        Assert.Contains(await Issues("acme:quiet"), i => i.Code == "event_not_triggerable");
        Assert.Contains(await Issues("acme:mine"), i => i.Code == "event_not_triggerable");
        Assert.Empty(await Issues("acme:open"));
        Assert.Empty(await Issues("never:declared"));
        // a pattern is not checked: events that fail the rule are skipped when they arrive
        Assert.Empty(await Issues("acme:*"));
    }

    [Fact]
    public async Task AGroupHandlerThatFindsTheStoreDown_ThrowsSoTheEventIsDeliveredAgain_AndTheFlowReadOfItsPermissionsIsNotRemembered()
    {
        var catalog = new CliEventCatalog();
        await using var e = new TriggersEnv(new TriggersEnvOptions { Catalog = catalog });
        var holding = await e.EventFlow("acme:secret", name: "holding", permissions: ["acme:read"]);
        await e.Triggers.StartAsync();
        catalog.Add("acme", Secret().All().Select(x => new CliEventDeclaration(x.Type, x.Description, x.Group, null, x.Schema, null, false, x.Audience, false, x.Triggers)));
        // the permission read of the first delivery fails: nothing is remembered, the event is delivered again
        var fail = 1;
        e.Store.OnInsertRuns = _ => Task.CompletedTask;
        e.Store.OnGetVersion = () => fail-- > 0 ? throw new InvalidOperationException("database away") : Task.CompletedTask;
        await e.Emit("acme:secret", TriggersEnv.D(("n", 1)));
        await e.Settle();
        Assert.Equal(0, await e.RunTotal(holding.Id));
        await e.Advance(TimeSpan.FromSeconds(6));
        await e.Settle();
        Assert.Equal(1, await e.RunTotal(holding.Id));
    }
}
