using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Databases;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Plugin.Flows.EfCore;
using Xunit;

namespace Qodalis.Server.Tests.RealDatabases;

/// <summary>
/// The flows store's migrations on a real PostgreSQL 17, MySQL 8.4 and SQL Server 2022 (<c>QD_TEST_POSTGRES</c>, <c>QD_TEST_MYSQL</c>, <c>QD_TEST_MSSQL</c>, see <see cref="SiteRealDb"/>): from nothing and step by step
/// the same tables, each step run twice, and migration 13 (the nullable <c>RecipeJson</c> column of the flows table) down and up on a database that holds a flow, started twice after the upgrade.
/// </summary>
[Collection("site-real-databases")]
public class FlowsRealDatabaseTests
{
    private static readonly string[] AllSteps = ["1", "2", "3", "4", "5", "6", "7", "8", "9", "10", "11", "12", "13"];

    private static ServiceProvider Provider(SiteEngine e, string connection, bool schema)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddControllers().AddQd(qd =>
        {
            qd.AddFlowsEfCore(SiteRealDb.Use(e, connection), o => o.EnsureCreated = false);
            if (schema) qd.AddDatabases(m => m.AddFlowsSchema("flows"));
        });
        return services.BuildServiceProvider();
    }

    private static async Task UpToAsync(QdMigrationRunner runner, string to)
    {
        var run = await runner.UpAsync(new QdMigrationRunOptions { To = to });
        Assert.True(run.Status == "succeeded", $"up to {to}: {run.Status} {run.Error}");
    }

    private static Task ForgetHistoryAsync(SiteEngine e, string connection) =>
        SiteRealDb.ExecAsync(e, connection, $"DELETE FROM {SiteRealDb.Q(e, "QdMigrations")}");

    [SkippableTheory]
    [InlineData("postgres")]
    [InlineData("mysql")]
    [InlineData("mssql")]
    public async Task Migrations_from_nothing_and_step_by_step_each_run_twice_leave_the_same_tables_and_step_13_goes_down_and_up(string engine)
    {
        var e = SiteRealDb.Parse(engine);
        var (allCs, dropAll) = await SiteRealDb.NewDatabaseAsync(e);
        var (stepCs, dropStep) = await SiteRealDb.NewDatabaseAsync(e);
        try
        {
            await using var allSp = Provider(e, allCs, true);
            await using var stepSp = Provider(e, stepCs, true);
            var all = allSp.GetRequiredService<QdDatabases>().Require("flows");
            var step = stepSp.GetRequiredService<QdDatabases>().Require("flows");
            Assert.Equal(AllSteps, (await all.StatusAsync()).Select(s => s.Id));
            await UpToAsync(all, "13");
            foreach (var id in AllSteps) await UpToAsync(step, id);
            var a = await SiteRealDb.ColumnsAsync(e, allCs, "QdFlow");
            var indexes = await SiteRealDb.IndexesAsync(e, allCs, "QdFlow");
            Assert.Contains(a.Keys, k => k == "QdFlows.RecipeJson");
            Assert.DoesNotContain("NOT NULL", a["QdFlows.RecipeJson"]);
            Assert.Equal(a, await SiteRealDb.ColumnsAsync(e, stepCs, "QdFlow"));
            Assert.Equal(indexes, await SiteRealDb.IndexesAsync(e, stepCs, "QdFlow"));

            // every step a second time on the tables that are there
            await ForgetHistoryAsync(e, allCs);
            await UpToAsync(all, "13");
            Assert.Equal(a, await SiteRealDb.ColumnsAsync(e, allCs, "QdFlow"));
            Assert.Equal(indexes, await SiteRealDb.IndexesAsync(e, allCs, "QdFlow"));

            // 13 down (the column goes, the rest stays) and up again
            var down = await all.DownAsync(new QdMigrationRunOptions { To = "12" });
            Assert.True(down.Status == "succeeded", $"down: {down.Error}");
            var without = await SiteRealDb.ColumnsAsync(e, allCs, "QdFlow");
            Assert.DoesNotContain(without.Keys, k => k == "QdFlows.RecipeJson");
            Assert.Equal(a.Keys.Where(k => k != "QdFlows.RecipeJson"), without.Keys);
            await UpToAsync(all, "13");
            Assert.Equal(a, await SiteRealDb.ColumnsAsync(e, allCs, "QdFlow"));
        }
        finally
        {
            await dropAll();
            await dropStep();
        }
    }

    [SkippableTheory]
    [InlineData("postgres")]
    [InlineData("mysql")]
    [InlineData("mssql")]
    public async Task A_database_of_step_12_holding_a_flow_is_upgraded_to_13_twice_and_started_twice_and_the_recipe_is_kept(string engine)
    {
        var e = SiteRealDb.Parse(engine);
        var (cs, drop) = await SiteRealDb.NewDatabaseAsync(e);
        try
        {
            string flowId;
            await using (var sp = Provider(e, cs, true))
            {
                var runner = sp.GetRequiredService<QdDatabases>().Require("flows");
                await UpToAsync(runner, "13");
                var store = sp.GetRequiredService<IFlowsStore>();
                var flow = new FlowRecord { Id = Guid.NewGuid().ToString("N")[..26].ToUpperInvariant(), Name = "kept", Title = "Kept \U0001F600", CreatedAt = "2026-12-30T10:00:00.000Z", CreatedBy = "root", UpdatedAt = "2026-12-30T10:00:00.000Z", UpdatedBy = "root", HasDraftChanges = true };
                flowId = flow.Id;
                await store.InsertFlowAsync(flow);
                // the database as step 12 left it: the flow stays, the column is gone
                var down = await runner.DownAsync(new QdMigrationRunOptions { To = "12" });
                Assert.True(down.Status == "succeeded", $"down: {down.Error}");
                Assert.DoesNotContain("QdFlows.RecipeJson", (await SiteRealDb.ColumnsAsync(e, cs, "QdFlow")).Keys);
                for (var i = 0; i < 2; i++)
                {
                    await UpToAsync(runner, "13");
                    await SiteRealDb.ExecAsync(e, cs, $"DELETE FROM {SiteRealDb.Q(e, "QdMigrations")} WHERE {SiteRealDb.Q(e, "Id")} = '13'");
                }
                await UpToAsync(runner, "13");
            }
            for (var start = 1; start <= 2; start++)
            {
                await using var sp = Provider(e, cs, false);
                var store = sp.GetRequiredService<IFlowsStore>();
                var back = (await store.GetFlowAsync("kept"))!;
                Assert.Equal((flowId, "Kept \U0001F600"), (back.Id, back.Title));
                if (start == 1)
                {
                    Assert.Null(back.Recipe);
                    Assert.True(await store.SetFlowStateAsync(flowId, new FlowStatePatch { Recipe = new FlowSet<FlowRecipe?>(new FlowRecipe("site-form", new System.Text.Json.Nodes.JsonObject { ["form"] = "contact" }, new string('a', 64))) }, new FlowStamp("2026-12-30T11:00:00.000Z")));
                }
                else
                {
                    var recipe = (await store.GetFlowAsync("kept"))!.Recipe!;
                    Assert.Equal(("site-form", new string('a', 64)), (recipe.Recipe, recipe.Hash));
                }
            }
        }
        finally { await drop(); }
    }
}
