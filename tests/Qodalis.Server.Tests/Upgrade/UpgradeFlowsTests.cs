using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Plugin.Flows.EfCore;

namespace Qodalis.Server.Tests.Upgrade;

/// <summary>The names of 3.0.0 a flows store holds: the removed event type and permission, and a code source id from an assembly named for the old package.</summary>
public sealed class UpgradeFlowsTests : IDisposable
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"qd-flows-upgrade-{Guid.NewGuid():N}.db");
    private readonly List<ServiceProvider> _providers = [];

    public void Dispose()
    {
        foreach (var p in _providers) p.Dispose();
        SqliteConnection.ClearAllPools();
        File.Delete(_file);
    }

    private readonly List<string> _commands = [];

    private IFlowsStore Open()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddControllers().AddQd(qd => qd.AddFlowsEfCore(o => o.UseSqlite($"Data Source={_file}").LogTo(_commands.Add, [Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.CommandExecuting])));
        var sp = services.BuildServiceProvider();
        _providers.Add(sp);
        return sp.GetRequiredService<IFlowsStore>();
    }

    private async Task Sql(string sql, params (string, object)[] parameters)
    {
        await using var connection = new SqliteConnection($"Data Source={_file}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (n, v) in parameters) command.Parameters.AddWithValue(n, v);
        await command.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task AFlowStoredBy30_GetsTheNewEventTypePermissionAndSourceId_OnceAndNothingElseChanges()
    {
        var first = Open();
        var flow = FlowsStoreContract.Flow(f => f with { Name = "old", Enabled = true });
        await first.InsertFlowAsync(flow);
        await first.InsertVersionAsync(new FlowVersionRecord { FlowId = flow.Id, Version = 1, Definition = FlowsStoreContract.Definition(), PublishedAt = FlowsStoreContract.At(1) });
        // What 3.0.0 wrote
        await Sql("UPDATE QdFlows SET TriggerType = 'event', TriggerEvent = 'dashboard:extensions-changed', TriggerFilter = 'data.name == \"dashboard:x\"', OriginSource = 'embedded.qodalis.cli.tests', " +
                  "RunnersJson = '{\"users\":[\"bob\"],\"permission\":\"dashboard:install\"}', DraftJson = '{\"trigger\":{\"type\":\"event\",\"event\":\"dashboard:extensions-changed\"},\"permissions\":[\"dashboard:*\",\"jobs:read\"],\"title\":\"dashboard:keep\"}'");
        await Sql("UPDATE QdFlowVersions SET DefinitionJson = '{\"nodes\":[{\"event\":\"dashboard:*\",\"permissions\":[\"dashboard:install\"]}]}'");

        var store = Open();
        var read = (await store.GetFlowAsync("old"))!;
        Assert.Equal("console:extensions-changed", read.Trigger.Event);
        Assert.Equal("data.name == \"dashboard:x\"", read.Trigger.Filter);
        Assert.Equal("embedded.qodalis.server.tests", read.OriginSource);
        Assert.Equal("console:install", read.Runners!.Permission);
        Assert.Equal(["bob"], read.Runners.Users);
        Assert.Equal("console:extensions-changed", read.Draft["trigger"]!["event"]!.GetValue<string>());
        Assert.Equal(["console:*", "jobs:read"], read.Draft["permissions"]!.AsArray().Select(p => p!.GetValue<string>()));
        Assert.Equal("dashboard:keep", read.Draft["title"]!.GetValue<string>());
        var version = (await store.GetVersionAsync(flow.Id, 1))!;
        Assert.Equal("console:*", version.Definition["nodes"]![0]!["event"]!.GetValue<string>());
        Assert.Equal("console:install", version.Definition["nodes"]![0]!["permissions"]![0]!.GetValue<string>());
    }

    [Fact]
    public async Task TheCheckForOldNames_FiltersInSql_AndLoadsNoRowThatHasNone()
    {
        var first = Open();
        var flow = FlowsStoreContract.Flow(f => f with { Name = "plain", Enabled = true });
        await first.InsertFlowAsync(flow);
        await first.InsertVersionAsync(new FlowVersionRecord { FlowId = flow.Id, Version = 1, Definition = FlowsStoreContract.Definition(), PublishedAt = FlowsStoreContract.At(1) });

        _commands.Clear();
        var store = Open();
        await store.GetFlowAsync("plain");
        var selects = _commands.Where(c => c.Contains("FROM \"QdFlows\"") || c.Contains("FROM \"QdFlowVersions\"") || c.Contains("FROM \"QdFlowActions\"") || c.Contains("FROM \"QdFlowEventWaits\"")).ToList();
        Assert.NotEmpty(selects);
        Assert.All(selects, c => Assert.Contains("WHERE", c));
    }

    [Fact]
    public async Task AWaitOnTheRemovedEventType_FollowsItsNewName()
    {
        var first = Open();
        var flow = FlowsStoreContract.Flow(f => f with { Name = "w", Enabled = true });
        await first.InsertFlowAsync(flow);
        await first.GetFlowAsync("w");
        await Sql("INSERT INTO QdFlowEventWaits (Id, RunId, StepId, TokenId, Type, MatchJson, CreatedAt) VALUES ('w1', 'r', 's', 't', 'dashboard:extensions-changed', '{\"data\":\"dashboard:x\"}', '2026-12-01T00:00:00Z'), " +
                  "('w2', 'r', 's', 't2', 'my-dashboard:extensions-changed', NULL, '2026-12-01T00:00:00Z')");

        var waits = await Open().ListEventWaitsAsync(["console:extensions-changed", "my-dashboard:extensions-changed", "dashboard:extensions-changed"]);
        Assert.Equal("console:extensions-changed", waits.Single(w => w.Id == "w1").Type);
        Assert.Equal("{\"data\":\"dashboard:x\"}", waits.Single(w => w.Id == "w1").MatchJson);
        Assert.Equal("my-dashboard:extensions-changed", waits.Single(w => w.Id == "w2").Type);
    }

    [Fact]
    public void TheDocumentRule_PermissionsAndEventsOnly()
    {
        Assert.Equal("""{"permission":"console:install","note":"dashboard:install"}""", QdPreviousNames.RewriteDocument("""{"permission":"dashboard:install","note":"dashboard:install"}"""));
        Assert.Equal("not json", QdPreviousNames.RewriteDocument("not json"));
        Assert.Equal("embedded.acme", QdPreviousNames.OriginSource("embedded.acme"));
    }
}
