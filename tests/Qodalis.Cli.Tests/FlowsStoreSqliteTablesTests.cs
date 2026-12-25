using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Abstractions.Flows;
using Qodalis.Cli.Plugin.Flows;

namespace Qodalis.Cli.Tests;

/// <summary>What one SQLite file holds after a store wrote to it: the data of every table of the flows store, written and read back by the same code.</summary>
internal static class FlowsStoreSeed
{
    public const string Hook = "hook-token-1";

    /// <summary>A flow with a published version, a parked run waiting for a signal (with steps), a task with its actors (claimed), a custom action and a webhook token.</summary>
    public static async Task<string> WriteAsync(IFlowsStore store, bool withRunners)
    {
        var flow = FlowsStoreContract.Flow(f => f with
        {
            Name = "persisted", Enabled = true, PublishedVersion = 1,
            Runners = withRunners ? new FlowActors { Users = ["bob"], Groups = ["ops"] } : null,
        });
        await store.InsertFlowAsync(flow);
        await store.InsertVersionAsync(new FlowVersionRecord { FlowId = flow.Id, Version = 1, Definition = FlowsStoreContract.Definition(), Note = "first", PublishedAt = FlowsStoreContract.At(1), PublishedBy = "ann" });
        var run = FlowsStoreContract.Run(flow.Id, r => r with
        {
            Id = "run-persisted", Status = FlowRunStatuses.Waiting, WakeAt = "9999-12-31T23:59:59.999Z",
            State = JsonNode.Parse("""{"tokens":[{"id":"t","nodeId":"ask","visit":1,"attempt":1,"wait":true,"signal":true}],"vars":{},"steps":{},"visits":{"ask":1},"stepCount":1}""")!.AsObject(),
        });
        await store.InsertRunAsync(run);
        await store.InsertTaskAsync(new FlowTaskRecord
        {
            Id = "task-persisted", RunId = run.Id, FlowId = flow.Id, FlowName = flow.Name, NodeId = "ask", Visit = 1, Title = "Approve", Description = "Please look",
            Form = new JsonArray(new JsonObject { ["name"] = "note", ["type"] = "text" }), Outcomes = new JsonArray(new JsonObject { ["name"] = "approve" }),
            Actors = new FlowActors { Users = ["ann"], Groups = ["finance"], Permission = "flows:admin" }, DueAt = FlowsStoreContract.At(500), CreatedAt = FlowsStoreContract.At(2),
        });
        await store.ClaimTaskAsync("task-persisted", new FlowTaskPerson("u-ann", "ann"), FlowsStoreContract.At(3));
        await store.InsertActionAsync(FlowsStoreContract.Action("persisted_action"));
        await store.SetHookAsync(flow.Id, Hook, FlowsStoreContract.At(4));
        return flow.Id;
    }

    public static async Task CheckAsync(IFlowsStore store, string flowId, bool withRunners)
    {
        var flow = (await store.GetFlowAsync("persisted"))!;
        Assert.Equal((flowId, 1, true), (flow.Id, flow.PublishedVersion, flow.Enabled));
        if (withRunners)
        {
            Assert.Equal(["bob"], flow.Runners!.Users);
            Assert.Equal(["ops"], flow.Runners.Groups);
        }
        else Assert.True(flow.Runners == null || flow.Runners.IsEmpty);
        Assert.Equal("first", (await store.GetVersionAsync(flowId, 1))!.Note);
        var run = (await store.GetRunAsync("run-persisted"))!;
        Assert.Equal((FlowRunStatuses.Waiting, "9999-12-31T23:59:59.999Z"), (run.Status, run.WakeAt));
        Assert.Equal("ask", run.State["tokens"]![0]!["nodeId"]!.GetValue<string>());
        var task = (await store.GetTaskAsync("task-persisted"))!;
        Assert.Equal(("Approve", FlowTaskStatuses.Open, "ann"), (task.Title, task.Status, task.ClaimedBy?.Name));
        Assert.Equal(["ann"], task.Actors.Users);
        Assert.Equal(["finance"], task.Actors.Groups);
        Assert.Equal("flows:admin", task.Actors.Permission);
        Assert.Equal("""[{"name":"note","type":"text"}]""", task.Form.ToJsonString());
        // "my tasks" goes by the actor table
        var byGroup = await store.ListTasksAsync(new FlowTaskQuery { Mine = new FlowTaskMine("u-nobody", [new FlowActorKey("group", "finance")]), Paging = new FlowPageRequest(1, 20) });
        Assert.Equal(["task-persisted"], byGroup.Items.Select(t => t.Id));
        Assert.Equal(new FlowTaskCounts(1, 1), await store.CountTasksAsync(new FlowTaskMine("u-ann", [new FlowActorKey("user", "ann")])));
        Assert.Equal("task-persisted", (await store.GetTaskByVisitAsync(run.Id, "ask", 1))!.Id);
        Assert.Equal("persisted_action", (await store.GetActionAsync("persisted_action"))!.Name);
        Assert.Equal((flowId, Hook), (await store.FlowOfHookAsync(Hook), await store.HookOfFlowAsync(flowId)));
        // the parked run still takes its signal, once
        Assert.Equal(FlowSignalOutcome.Delivered, await store.SignalRunAsync("run-persisted", "ask", 1, new FlowSignalResult("approve"), FlowsStoreContract.At(50)));
        Assert.Equal(FlowSignalOutcome.NotWaiting, await store.SignalRunAsync("run-persisted", "ask", 1, new FlowSignalResult("approve"), FlowsStoreContract.At(51)));
    }
}

/// <summary>The flows tables on a real SQLite file: the columns and indexes of the tasks, actors and webhook tables, the data across a restart, and a database of the first release opened by the new code.</summary>
public sealed partial class EfCoreFlowsStoreTests
{
    private static readonly string[] EarlierTables = ["QcliFlowActions", "QcliFlowHooks", "QcliFlowTaskActors", "QcliFlowTasks"];

    private void Sql(string sql)
    {
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    [Fact]
    public void TheTasksActorsAndWebhookTables_HaveTheColumnsAndIndexesOfTheSpec()
    {
        Assert.Equal(
            ["Id", "RunId", "FlowId", "FlowName", "NodeId", "Visit", "Title", "Description", "FormJson", "OutcomesJson", "ActorsJson", "Status", "ClaimedBy", "ClaimedByName", "ClaimedAt", "CompletedBy", "CompletedByName", "CompletedAt",
             "Outcome", "ValuesJson", "Comment", "DueAt", "RemindAt", "CreatedAt"],
            Query("SELECT name FROM pragma_table_info('QcliFlowTasks') ORDER BY cid"));
        Assert.Equal(["TaskId", "Kind", "Value"], Query("SELECT name FROM pragma_table_info('QcliFlowTaskActors') ORDER BY cid"));
        Assert.Equal(["Token", "FlowId", "CreatedAt"], Query("SELECT name FROM pragma_table_info('QcliFlowHooks') ORDER BY cid"));
        Assert.Equal(["IX_QcliFlowTasks_ClaimedBy", "IX_QcliFlowTasks_RunId", "IX_QcliFlowTasks_RunId_NodeId_Visit", "IX_QcliFlowTasks_Status_CreatedAt", "IX_QcliFlowTasks_Status_DueAt"],
            Query("SELECT name FROM pragma_index_list('QcliFlowTasks') WHERE origin = 'c' ORDER BY name"));
        Assert.Equal(["IX_QcliFlowTaskActors_Kind_Value"], Query("SELECT name FROM pragma_index_list('QcliFlowTaskActors') WHERE origin = 'c'"));
        Assert.Equal(["IX_QcliFlowHooks_FlowId"], Query("SELECT name FROM pragma_index_list('QcliFlowHooks') WHERE origin = 'c'"));
        // one task per run, node and visit; one token per flow; the actors' key is the whole row
        Assert.Equal(["IX_QcliFlowHooks_FlowId"], Query("SELECT name FROM pragma_index_list('QcliFlowHooks') WHERE \"unique\" = 1 AND origin = 'c'"));
        Assert.Equal(["IX_QcliFlowTasks_RunId_NodeId_Visit"], Query("SELECT name FROM pragma_index_list('QcliFlowTasks') WHERE \"unique\" = 1 AND origin = 'c'"));
        Assert.Equal(["TaskId", "Kind", "Value"], Query("SELECT name FROM pragma_table_info('QcliFlowTaskActors') WHERE pk > 0 ORDER BY pk"));
        // my tasks by an actor key is an index search, never a scan of the actors
        var plan = QueryDetails("EXPLAIN QUERY PLAN SELECT \"TaskId\" FROM \"QcliFlowTaskActors\" WHERE \"Kind\" = 'user' AND \"Value\" = 'ann'");
        Assert.Contains(plan, d => d.Contains("IX_QcliFlowTaskActors_Kind_Value"));
    }

    [Fact]
    public async Task EveryTableKeepsItsRows_WhenTheStoreIsClosedAndOpenedAgainOnTheSameFile()
    {
        var flowId = await FlowsStoreSeed.WriteAsync(Store, withRunners: true);
        foreach (var sp in _providers) await sp.DisposeAsync();
        _providers.Clear();
        SqliteConnection.ClearAllPools();
        var reopened = Open();
        await reopened.ReadyAsync();
        await FlowsStoreSeed.CheckAsync(reopened, flowId, withRunners: true);
    }

    [Fact]
    public async Task ADatabaseOfTheFirstRelease_GainsTheLaterTablesIndexesAndColumns_WhenTheStoreOpens_AndItsRowsSurvive()
    {
        var flowId = await FlowsStoreSeed.WriteAsync(Store, withRunners: false);
        foreach (var sp in _providers) await sp.DisposeAsync();
        _providers.Clear();
        SqliteConnection.ClearAllPools();
        // the file as the first release left it: the flows, versions, runs and steps tables, no status indexes, no runners column, none of the later tables
        // (the later tables' rows are written back below, so the first release's rows are the ones that must survive)
        Sql("DROP TABLE QcliFlowTaskActors; DROP TABLE QcliFlowTasks; DROP TABLE QcliFlowHooks; DROP TABLE QcliFlowActions; DROP TABLE QcliFlowEventWaits; " +
            "DROP INDEX IX_QcliFlowRuns_Status_CreatedAt; DROP INDEX IX_QcliFlowRuns_Status_FlowId; ALTER TABLE QcliFlows DROP COLUMN RunnersJson");
        Assert.Equal(["QcliFlowRunSteps", "QcliFlowRuns", "QcliFlowVersions", "QcliFlows"], Query("SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name"));
        Assert.DoesNotContain("RunnersJson", Query("SELECT name FROM pragma_table_info('QcliFlows')"));

        var upgraded = Open();
        await upgraded.ReadyAsync();
        Assert.Equal(["QcliFlowActions", "QcliFlowEventWaits", "QcliFlowHooks", "QcliFlowRunSteps", "QcliFlowRuns", "QcliFlowTaskActors", "QcliFlowTasks", "QcliFlowVersions", "QcliFlows"],
            Query("SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name"));
        Assert.Contains("RunnersJson", Query("SELECT name FROM pragma_table_info('QcliFlows')"));
        Assert.Equal(["IX_QcliFlowRuns_Status_CreatedAt", "IX_QcliFlowRuns_Status_FlowId"], Query("SELECT name FROM pragma_index_list('QcliFlowRuns') WHERE name IN ('IX_QcliFlowRuns_Status_CreatedAt', 'IX_QcliFlowRuns_Status_FlowId') ORDER BY name"));
        Assert.Equal(["IX_QcliFlowTaskActors_Kind_Value"], Query("SELECT name FROM pragma_index_list('QcliFlowTaskActors') WHERE origin = 'c'"));
        Assert.Equal(5, Query("SELECT name FROM pragma_index_list('QcliFlowTasks') WHERE origin = 'c'").Count);
        // the first release's rows are there and readable, and the new tables take rows
        var flow = (await upgraded.GetFlowAsync("persisted"))!;
        Assert.Equal((flowId, 1, "first"), (flow.Id, flow.PublishedVersion, (await upgraded.GetVersionAsync(flowId, 1))!.Note));
        Assert.Equal(FlowRunStatuses.Waiting, (await upgraded.GetRunAsync("run-persisted"))!.Status);
        Assert.Null(await upgraded.GetTaskAsync("task-persisted"));
        Assert.True(await upgraded.InsertTaskAsync(new FlowTaskRecord { Id = "t-new", RunId = "run-persisted", FlowId = flowId, FlowName = "persisted", NodeId = "ask", Visit = 1, Title = "New", Actors = new FlowActors { Users = ["ann"] }, CreatedAt = FlowsStoreContract.At(9) }));
        Assert.Equal(new FlowTaskCounts(1, 0), await upgraded.CountTasksAsync(new FlowTaskMine("u-ann", [new FlowActorKey("user", "ann")])));
        Assert.True(await upgraded.SetHookAsync(flowId, "t-new-token", FlowsStoreContract.At(10)));
        await upgraded.InsertActionAsync(FlowsStoreContract.Action("after_upgrade"));
        // and the flow takes its runners now
        await upgraded.SetFlowStateAsync(flowId, new FlowStatePatch { Runners = new FlowSet<FlowActors?>(new FlowActors { Users = ["bob"] }) }, new FlowStamp(FlowsStoreContract.At(11), "ann"));
        Assert.Equal(["bob"], (await upgraded.GetFlowAsync("persisted"))!.Runners!.Users);
    }
}
