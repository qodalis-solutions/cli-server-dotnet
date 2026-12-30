using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Plugin.Ai;
using Xunit;
using static Qodalis.Server.Tests.AiTestHelpers;

namespace Qodalis.Server.Tests;

/// <summary>The AI stores (port of Node's <c>ai-store.test.ts</c>): one suite against the memory store and the SQL store (SQLite).</summary>
public class AiStoreTests
{
    private static QdPageRequest Page(int page = 1, int size = 20) => new((page - 1) * size, size);

    private static bool Same(JsonNode? a, JsonNode? b) => JsonNode.DeepEquals(a, b);

    [Theory]
    [InlineData("memory")]
    [InlineData("sql")]
    public async Task Events_Are_Numbered_1_2_3_Per_Conversation_And_Read_After_A_Number_In_Order(string kind)
    {
        using var rig = await Rig.MakeAsync(kind);
        var store = rig.Store;
        var a = Conversation();
        var b = Conversation();
        await store.Conversations.CreateAsync(a);
        await store.Conversations.CreateAsync(b);
        Assert.Equal(1, await store.Events.AppendAsync(a.Id, "text", new JsonObject { ["delta"] = "x" }));
        Assert.Equal(2, await store.Events.AppendAsync(a.Id, "text", new JsonObject { ["delta"] = "y" }));
        Assert.Equal(3, await store.Events.AppendAsync(a.Id, "end", new JsonObject { ["reason"] = "stop" }));
        Assert.Equal(1, await store.Events.AppendAsync(b.Id, "text", new JsonObject()));
        var after = await store.Events.AfterAsync(a.Id, 1, 10);
        Assert.Equal([2, 3], after.Select(e => e.Seq));
        Assert.Equal(["text", "end"], after.Select(e => e.Type));
        Assert.True(Same(after[0].Data, new JsonObject { ["delta"] = "y" }));
        Assert.Equal([1, 2], (await store.Events.AfterAsync(a.Id, 0, 2)).Select(e => e.Seq));
        Assert.Equal(3, (await store.Conversations.GetAsync(a.Id))?.LastSeq);
        // events of a finished conversation older than the cut are pruned
        Assert.Equal(4, await store.Events.PruneAsync(DateTimeOffset.UtcNow.AddMinutes(1).ToString("yyyy-MM-ddTHH:mm:ss.fffZ")));
        Assert.Empty(await store.Events.AfterAsync(a.Id, 0, 10));
        // and the numbers do not start again
        Assert.Equal(4, await store.Events.AppendAsync(a.Id, "text", new JsonObject()));
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sql")]
    public async Task Prune_Keeps_The_Events_Of_A_Running_Conversation(string kind)
    {
        using var rig = await Rig.MakeAsync(kind);
        var store = rig.Store;
        var live = Conversation(c => c.Status = "running");
        await store.Conversations.CreateAsync(live);
        await store.Events.AppendAsync(live.Id, "text", new JsonObject());
        Assert.Equal(0, await store.Events.PruneAsync(DateTimeOffset.UtcNow.AddMinutes(1).ToString("yyyy-MM-ddTHH:mm:ss.fffZ")));
        Assert.Single(await store.Events.AfterAsync(live.Id, 0, 10));
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sql")]
    public async Task Update_With_An_Expectation_That_Does_Not_Match_Changes_Nothing_And_Answers_False(string kind)
    {
        using var rig = await Rig.MakeAsync(kind);
        var store = rig.Store;
        var c = Conversation();
        await store.Conversations.CreateAsync(c);
        Assert.True(await store.Conversations.UpdateAsync(c.Id, new AiConversationPatch { Status = "running", OwnerId = "o1", LeaseUntil = At(60) }, new AiExpect { Status = "idle" }));
        Assert.False(await store.Conversations.UpdateAsync(c.Id, new AiConversationPatch { Title = "Changed", Status = "idle" }, new AiExpect { Status = "idle" }));
        var now = await store.Conversations.GetAsync(c.Id);
        Assert.Equal(("Hello", "running", "o1", At(60)), (now!.Title, now.Status, now.OwnerId, now.LeaseUntil));
        Assert.True(await store.Conversations.UpdateAsync(c.Id, new AiConversationPatch
        {
            OwnerId = (string?)null, LeaseUntil = (string?)null, Status = "idle", Grants = new List<string> { "a" }, Tokens = new AiUsage { Input = 5, Output = 6, CacheRead = 1, CacheWrite = 2 },
        }));
        var after = await store.Conversations.GetAsync(c.Id);
        Assert.Equal("idle", after!.Status);
        Assert.Equal(["a"], after.Grants);
        Assert.Equal((5L, 6L, 1L, 2L), (after.Tokens.Input, after.Tokens.Output, after.Tokens.CacheRead, after.Tokens.CacheWrite));
        Assert.Null(after.OwnerId);
        Assert.Null(after.LeaseUntil);
        Assert.False(await store.Conversations.UpdateAsync("missing", new AiConversationPatch { Title = "x" }));
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sql")]
    public async Task Update_Can_Require_The_Owner_Too_A_Renewal_By_A_Stale_Owner_Answers_False_And_Writes_Nothing(string kind)
    {
        using var rig = await Rig.MakeAsync(kind);
        var store = rig.Store;
        var c = Conversation();
        await store.Conversations.CreateAsync(c);
        // nobody owns it: only an expectation of no owner passes
        Assert.False(await store.Conversations.UpdateAsync(c.Id, new AiConversationPatch { LeaseUntil = At(5) }, new AiExpect { Status = "idle", OwnerId = "A" }));
        Assert.True(await store.Conversations.UpdateAsync(c.Id, new AiConversationPatch { Status = "running", OwnerId = "B", LeaseUntil = At(60) }, new AiExpect { Status = "idle", OwnerId = (string?)null }));
        // copy A, whose lease ran out, renews: the owner is B now
        Assert.False(await store.Conversations.UpdateAsync(c.Id, new AiConversationPatch { LeaseUntil = At(120), OwnerId = "A" }, new AiExpect { Status = "running", OwnerId = "A" }));
        var now = await store.Conversations.GetAsync(c.Id);
        Assert.Equal(("running", "B", At(60)), (now!.Status, now.OwnerId, now.LeaseUntil));
        // 'no owner' does not match an owned conversation; the owner alone (no status) is enough
        Assert.False(await store.Conversations.UpdateAsync(c.Id, new AiConversationPatch { Title = "x" }, new AiExpect { OwnerId = (string?)null }));
        Assert.True(await store.Conversations.UpdateAsync(c.Id, new AiConversationPatch { LeaseUntil = At(120) }, new AiExpect { OwnerId = "B" }));
        Assert.Equal(At(120), (await store.Conversations.GetAsync(c.Id))!.LeaseUntil);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sql")]
    public async Task Decides_An_Approval_Once_True_Then_False(string kind)
    {
        using var rig = await Rig.MakeAsync(kind);
        var store = rig.Store;
        var c = Conversation();
        await store.Conversations.CreateAsync(c);
        var preview = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "p" });
        var ap = Approval(c.Id, a => a.Preview = preview.DeepClone());
        await store.Approvals.CreateAsync(ap);
        var got = (await store.Approvals.GetAsync(ap.Id))!;
        Assert.Equal("pending", got.Status);
        Assert.True(Same(new JsonObject { ["path"] = "/a" }, got.Args));
        Assert.True(Same(preview, got.Preview));
        Assert.Equal([(ap.Id, "pending")], (await store.Approvals.ListAsync(c.Id)).Select(a => (a.Id, a.Status)));
        Assert.Equal([ap.Id], (await store.Approvals.PendingAsync(c.Id)).Select(a => a.Id));
        Assert.True(await store.Approvals.DecideAsync(ap.Id, new AiDecision { Status = "approved", Scope = "once", DecidedBy = "u2", DecidedAt = At(5) }));
        Assert.False(await store.Approvals.DecideAsync(ap.Id, new AiDecision { Status = "denied", DecidedBy = "u3", DecidedAt = At(6) }));
        var decided = (await store.Approvals.GetAsync(ap.Id))!;
        Assert.Equal(("approved", "once", "u2", At(5)), (decided.Status, decided.Scope, decided.DecidedBy, decided.DecidedAt));
        Assert.Empty(await store.Approvals.PendingAsync(c.Id));
        var reclassed = Approval(c.Id, a => a.CallId = "c9");
        await store.Approvals.CreateAsync(reclassed);
        await store.Approvals.DecideAsync(reclassed.Id, new AiDecision { Status = "approved", DecidedBy = "u2", DecidedAt = At(7), Class = "destructive", Args = new JsonObject { ["path"] = "/b" }, ArgsHash = "h2" });
        var edited = (await store.Approvals.GetAsync(reclassed.Id))!;
        Assert.Equal(("destructive", "h2"), (edited.Class, edited.ArgsHash));
        Assert.True(Same(new JsonObject { ["path"] = "/b" }, edited.Args));
        var other = Approval(c.Id, a => a.CallId = "c2");
        await store.Approvals.CreateAsync(other);
        Assert.Equal(1, await store.Approvals.ExpireAsync(c.Id));
        Assert.Equal("expired", (await store.Approvals.GetAsync(other.Id))!.Status);
        Assert.Equal(["approved", "approved", "expired"], (await store.Approvals.ListAsync(c.Id)).Select(a => a.Status).Order());
        // An approved decision whose call never ran expires; one of another call, or a pending one, does not
        Assert.Equal(0, await store.Approvals.ExpireApprovedAsync(c.Id, []));
        Assert.Equal(1, await store.Approvals.ExpireApprovedAsync(c.Id, ["c9", "nope"]));
        Assert.Equal("expired", (await store.Approvals.GetAsync(reclassed.Id))!.Status);
        Assert.Equal("approved", (await store.Approvals.GetAsync(ap.Id))!.Status);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sql")]
    public async Task DeleteForUser_Removes_Conversations_Messages_Approvals_And_Events_And_Keeps_Usage_Rows(string kind)
    {
        using var rig = await Rig.MakeAsync(kind);
        var store = rig.Store;
        var mine = Conversation(c => c.UserId = "gone");
        var other = Conversation(c => c.UserId = "stays");
        foreach (var c in new[] { mine, other })
        {
            await store.Conversations.CreateAsync(c);
            await store.Messages.AppendAsync(Message(c.Id));
            await store.Approvals.CreateAsync(Approval(c.Id));
            await store.Events.AppendAsync(c.Id, "text", new JsonObject());
            await store.Usage.AddAsync(new AiUsageRow { UserId = c.UserId, ConversationId = c.Id, Purpose = "assistant", ProviderType = "test", Model = "m", Input = 10, Output = 5, At = At(2) });
        }
        Assert.Equal(1, await store.Conversations.DeleteForUserAsync("gone"));
        Assert.Null(await store.Conversations.GetAsync(mine.Id));
        Assert.Empty(await store.Messages.AllAsync(mine.Id));
        Assert.Empty(await store.Approvals.PendingAsync(mine.Id));
        Assert.Empty(await store.Events.AfterAsync(mine.Id, 0, 10));
        Assert.Equal(15, await store.Usage.SumBillableAsync("gone", At(0), At(100)));
        // the other person's data is untouched
        Assert.NotNull(await store.Conversations.GetAsync(other.Id));
        Assert.Single(await store.Messages.AllAsync(other.Id));
        Assert.Single(await store.Events.AfterAsync(other.Id, 0, 10));
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sql")]
    public async Task Sums_Billable_Tokens_As_Input_Output_CacheWrite_Plus_Ceil_CacheRead_Over_10_Per_User_Or_For_Everyone_In_A_Range(string kind)
    {
        using var rig = await Rig.MakeAsync(kind);
        var store = rig.Store;
        Task Row(string user, double secs, long input, long output, long cacheRead, long cacheWrite) =>
            store.Usage.AddAsync(new AiUsageRow { UserId = user, Purpose = "assistant", ProviderType = "test", Model = "m", Input = input, Output = output, CacheRead = cacheRead, CacheWrite = cacheWrite, At = At(secs) });
        await Row("u1", 0, 100, 50, 25, 10); // 100 + 50 + 10 + 3 = 163
        await Row("u1", 10, 1, 1, 1, 0); // 1 + 1 + 0 + 1 = 3
        await Row("u2", 20, 7, 3, 0, 0); // 10
        Assert.Equal(166, await store.Usage.SumBillableAsync("u1", At(0), At(100)));
        Assert.Equal(176, await store.Usage.SumBillableAsync(null, At(0), At(100)));
        // from is inclusive, to is exclusive
        Assert.Equal(3, await store.Usage.SumBillableAsync("u1", At(1), At(100)));
        Assert.Equal(163, await store.Usage.SumBillableAsync("u1", At(0), At(10)));
        Assert.Equal(0, await store.Usage.SumBillableAsync("nobody", At(0), At(100)));
        var day = Assert.Single(await store.Usage.ByDayAsync("u1", At(0), At(100)));
        Assert.Equal(("2026-12-30", 101L, 51L, 26L, 10L, 166L), (day.Day, day.Input, day.Output, day.CacheRead, day.CacheWrite, day.Billable));
        await store.Usage.AddAsync(new AiUsageRow { UserId = "u1", Purpose = "title", ProviderType = "test", Model = "other", Input = 2, Output = 2, At = At(30) });
        var perModel = await store.Usage.ByDayModelAsync("u1", At(0), At(100));
        Assert.Equal([("2026-12-30", "m", 101L, 51L, 26L, 10L, 166L), ("2026-12-30", "other", 2L, 2L, 0L, 0L, 4L)], perModel.Select(r => (r.Day, r.Model, r.Input, r.Output, r.CacheRead, r.CacheWrite, r.Billable)));
        Assert.Equal([("m", 176L), ("other", 4L)], (await store.Usage.ByDayModelAsync(null, At(0), At(100))).Select(r => (r.Model, r.Billable)));
        var users = await store.Usage.ByUserAsync(At(0), At(100), Page(1, 1));
        Assert.Equal(2, users.Total);
        var first = Assert.Single(users.Items);
        Assert.Equal(("u1", 103L, 53L, 26L, 10L, 170L), (first.UserId, first.Input, first.Output, first.CacheRead, first.CacheWrite, first.Billable));
        Assert.Equal(["u2"], (await store.Usage.ByUserAsync(At(0), At(100), Page(2, 1))).Items.Select(u => u.UserId));
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sql")]
    public async Task Pages_Conversations_Of_One_Person_Newest_First_With_A_Title_Search_And_Messages_By_Index(string kind)
    {
        using var rig = await Rig.MakeAsync(kind);
        var store = rig.Store;
        for (var i = 0; i < 5; i++)
        {
            var n = i;
            await store.Conversations.CreateAsync(Conversation(c => { c.Id = $"c{n}"; c.Title = n % 2 == 1 ? $"Odd {n}" : $"Even {n}"; c.UpdatedAt = At(n); }));
        }
        await store.Conversations.CreateAsync(Conversation(c => { c.Id = "x"; c.UserId = "u2"; }));
        var first = await store.Conversations.ListAsync("u1", Page(1, 2));
        Assert.Equal(5, first.Total);
        Assert.Equal(["c4", "c3"], first.Items.Select(c => c.Id));
        Assert.Equal(["c0"], (await store.Conversations.ListAsync("u1", Page(3, 2))).Items.Select(c => c.Id));
        Assert.Equal(2, (await store.Conversations.ListAsync("u1", Page(), "odd")).Total);
        // a search is a substring of the title, not a pattern: % and _ match themselves
        await store.Conversations.CreateAsync(Conversation(c => { c.Id = "pct"; c.Title = "100% done_ok"; c.UpdatedAt = At(9); }));
        Assert.Equal(["pct"], (await store.Conversations.ListAsync("u1", Page(), "0% d")).Items.Select(c => c.Id));
        Assert.Empty((await store.Conversations.ListAsync("u1", Page(), "%")).Items.Where(c => c.Id != "pct"));
        var m = new List<AiStoredMessage>();
        for (var i = 0; i < 3; i++)
        {
            var n = i;
            m.Add(await store.Messages.AppendAsync(Message("c0", x => { x.CreatedAt = At(n); x.Parts = [new JsonObject { ["kind"] = "text", ["text"] = $"m{n}" }]; })));
        }
        Assert.Equal([0, 1, 2], m.Select(x => x.Index));
        var page = await store.Messages.ListAsync("c0", Page(2, 2));
        Assert.Equal(3, page.Total);
        Assert.Equal([2], page.Items.Select(x => x.Index));
        var tool = await store.Messages.AppendAsync(Message("c0", x =>
        {
            x.Role = "tool";
            x.Parts = [];
            x.Result = new AiToolResult { CallId = "k", Text = "out", IsError = false, Truncated = true, Structured = new JsonObject { ["a"] = 1 } };
            x.ProviderData = new AiProviderData { Type = "test", Data = new JsonArray(1) };
            x.Context = new JsonObject { ["page"] = "x" };
        }));
        var last = (await store.Messages.AllAsync("c0"))[^1];
        Assert.Equal(AiJson.Serialize(tool), AiJson.Serialize(last));
        Assert.Equal(3, tool.Index);
        Assert.Equal(("k", true), (last.Result!.CallId, last.Result.Truncated));
        Assert.Equal("test", last.ProviderData!.Type);
        Assert.True(Same(new JsonObject { ["page"] = "x" }, last.Context));
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sql")]
    public async Task Finds_The_Conversations_To_Take_Over_Running_Or_Restarting_With_A_Lease_That_Ran_Out_And_Deletes_The_Old_Ones(string kind)
    {
        using var rig = await Rig.MakeAsync(kind);
        var store = rig.Store;
        await store.Conversations.CreateAsync(Conversation(c => { c.Id = "dead"; c.Status = "running"; c.OwnerId = "o"; c.LeaseUntil = At(10); }));
        await store.Conversations.CreateAsync(Conversation(c => { c.Id = "alive"; c.Status = "running"; c.OwnerId = "o"; c.LeaseUntil = At(100); }));
        await store.Conversations.CreateAsync(Conversation(c => { c.Id = "restart"; c.Status = "restarting"; c.LeaseUntil = At(5); }));
        await store.Conversations.CreateAsync(Conversation(c => { c.Id = "idle"; c.Status = "idle"; c.LeaseUntil = At(5); }));
        Assert.Equal(["dead", "restart"], (await store.Conversations.TakeOverCandidatesAsync(At(50))).Select(c => c.Id).Order());
        await store.Conversations.UpdateAsync("idle", new AiConversationPatch { UpdatedAt = At(-1000) });
        await store.Conversations.UpdateAsync("dead", new AiConversationPatch { UpdatedAt = At(-1000) });
        await store.Messages.AppendAsync(Message("idle"));
        // a running conversation is never retention's
        Assert.Equal(1, await store.Conversations.DeleteOlderThanAsync(At(0)));
        Assert.Null(await store.Conversations.GetAsync("idle"));
        Assert.Empty(await store.Messages.AllAsync("idle"));
        Assert.NotNull(await store.Conversations.GetAsync("dead"));
        Assert.True(await store.Conversations.DeleteAsync("alive"));
        Assert.False(await store.Conversations.DeleteAsync("alive"));
    }

    [Fact]
    public async Task Concurrent_Events_And_Messages_Get_Distinct_Numbers_In_The_Sql_Store()
    {
        using var rig = await Rig.MakeAsync("sql");
        var store = rig.Store;
        var c = Conversation();
        await store.Conversations.CreateAsync(c);
        var seqs = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => store.Events.AppendAsync(c.Id, "text", new JsonObject())));
        Assert.Equal(Enumerable.Range(1, 8), seqs.Order());
        var messages = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => store.Messages.AppendAsync(Message(c.Id))));
        Assert.Equal(Enumerable.Range(0, 8), messages.Select(m => m.Index).Order());
        Assert.Equal(8, (await store.Conversations.GetAsync(c.Id))!.LastSeq);
    }

    [Fact]
    public async Task Tables_Are_Named_QdAiConversations_QdAiMessages_QdAiApprovals_QdAiEvents_And_QdAiUsage()
    {
        Assert.Equal(["QdAiConversations", "QdAiMessages", "QdAiApprovals", "QdAiEvents", "QdAiUsage"],
            AiSqlStore.TableBases.Select(b => Qodalis.Server.Abstractions.Helpers.QdTableNames.Resolve("Ai" + b)));
        using var rig = await Rig.MakeAsync("sql");
        var names = await rig.Runner!.WithSessionAsync(async db => (await db.QueryAsync("SELECT name FROM sqlite_master WHERE type = 'table'")).Select(r => (string)r["name"]!).ToList());
        foreach (var n in new[] { "QdAiConversations", "QdAiMessages", "QdAiApprovals", "QdAiEvents", "QdAiUsage" }) Assert.Contains(n, names);
    }

    [Fact]
    public async Task The_Sql_Store_Reads_What_The_Other_Servers_Write_The_Same_Json_Shapes()
    {
        using var rig = await Rig.MakeAsync("sql");
        var store = rig.Store;
        var c = Conversation(x => { x.Id = "shared"; x.Grants = ["a_b"]; x.LoadedTools = ["t"]; });
        await store.Conversations.CreateAsync(c);
        await store.Messages.AppendAsync(Message(c.Id, m => { m.Role = "assistant"; m.ProviderData = new AiProviderData { Type = "test", Data = new JsonObject { ["k"] = 1 } }; }));
        var raw = await rig.Runner!.WithSessionAsync(async db => (await db.QueryAsync("SELECT \"Auth\", \"Grants\", \"LoadedTools\" FROM \"QdAiConversations\" WHERE \"Id\" = ?", "shared"))[0]);
        Assert.Equal("{\"userId\":\"u1\"}", raw["Auth"]);
        Assert.Equal("[\"a_b\"]", raw["Grants"]);
        Assert.Equal("[\"t\"]", raw["LoadedTools"]);
        var message = await rig.Runner!.WithSessionAsync(async db => (await db.QueryAsync("SELECT \"Parts\", \"ProviderData\" FROM \"QdAiMessages\" WHERE \"ConversationId\" = ?", "shared"))[0]);
        Assert.Equal("[{\"kind\":\"text\",\"text\":\"hi\"}]", message["Parts"]);
        Assert.Equal("{\"type\":\"test\",\"data\":{\"k\":1}}", message["ProviderData"]);
    }
}
