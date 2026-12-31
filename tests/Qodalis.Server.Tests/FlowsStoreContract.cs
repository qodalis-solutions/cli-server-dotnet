using Qodalis.Server.Expressions;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Plugin.Flows;

namespace Qodalis.Server.Tests;

/// <summary>
/// The flows store contract: one suite, run against the memory store and against EF Core on SQLite (a subclass supplies the store). A fresh store per test
/// keeps the cases independent.
/// </summary>
public abstract class FlowsStoreContract : IAsyncLifetime
{
    protected IFlowsStore Store = null!;

    protected abstract Task<IFlowsStore> MakeAsync();

    protected virtual Task CleanupAsync() => Task.CompletedTask;

    public async Task InitializeAsync()
    {
        Store = await MakeAsync();
        await Store.ReadyAsync();
    }

    public Task DisposeAsync() => CleanupAsync();

    // ------------------------------------------------------------------ fixtures

    private static readonly DateTimeOffset T0 = new(2026, 12, 24, 10, 0, 0, TimeSpan.Zero);

    internal static string At(int seconds) => T0.AddSeconds(seconds).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);

    internal static FlowPageRequest Paging(int page = 1, int size = 20) => new(page, size);

    internal static JsonObject Definition(string ev = "a:b") =>
        new() { ["schema"] = 1, ["nodes"] = new JsonArray(new JsonObject { ["id"] = "trigger", ["type"] = "trigger.event", ["config"] = new JsonObject { ["event"] = ev } }), ["edges"] = new JsonArray() };

    private static int _counter;

    internal static string Uid(string prefix) => $"{prefix}{Interlocked.Increment(ref _counter):D6}";

    internal static FlowRecord Flow(Func<FlowRecord, FlowRecord>? over = null)
    {
        var id = Uid("f");
        var flow = new FlowRecord
        {
            Id = id, Name = $"flow-{id}", Title = $"Flow {id}", CreatedAt = At(0), CreatedBy = "root", UpdatedAt = At(0), UpdatedBy = "root", HasDraftChanges = true, Draft = Definition(),
        };
        return over?.Invoke(flow) ?? flow;
    }

    internal static FlowRunRecord Run(string flowId, Func<FlowRunRecord, FlowRunRecord>? over = null)
    {
        var id = Uid("r");
        var run = new FlowRunRecord
        {
            Id = id, FlowId = flowId, FlowName = $"flow-{flowId}", FlowVersion = 1, CorrelationId = $"c-{id}", CreatedAt = At(1),
            Trigger = new JsonObject { ["kind"] = "manual", ["input"] = new JsonObject { ["a"] = 1 } }, Input = new JsonObject { ["a"] = 1 },
        };
        return over?.Invoke(run) ?? run;
    }

    internal static FlowRunStepRecord Step(string runId, int seq, Func<FlowRunStepRecord, FlowRunStepRecord>? over = null)
    {
        var step = new FlowRunStepRecord { RunId = runId, Seq = seq, NodeId = $"n{seq}", Type = "control.set", Visit = 1, Attempt = 1, Input = new JsonObject { ["seq"] = seq }, StartedAt = At(2) };
        return over?.Invoke(step) ?? step;
    }

    internal static FlowClaim Claim(string token = "tok1", int leaseSeconds = 1000) => new(token, At(leaseSeconds));

    internal static readonly Func<string, int> Unlimited = _ => 100;

    private static JsonObject Obj(string json) => (JsonObject)JsonNode.Parse(json)!;

    protected static void SameJson(JsonNode? expected, JsonNode? actual) =>
        Assert.True(FlowExpression.DeepEqual(expected, actual), $"expected {FlowExpression.CompactJson(expected)} but got {FlowExpression.CompactJson(actual)}");

    protected static void SameFlow(FlowRecord expected, FlowRecord? actual)
    {
        Assert.NotNull(actual);
        Assert.Equal(expected.ToListRow(), actual!.ToListRow());
        Assert.Equal(expected.DraftRevision, actual.DraftRevision);
        SameJson(expected.Draft, actual.Draft);
    }

    // ------------------------------------------------------------------ flows

    [SkippableFact]
    public async Task GetFlow_FindsAFlowByIdAndByName_AndAnswersNullForNeither()
    {
        var f = Flow(x => x with { Name = "big-orders" });
        await Store.InsertFlowAsync(f);
        Assert.Equal("big-orders", (await Store.GetFlowAsync(f.Id))?.Name);
        Assert.Equal(f.Id, (await Store.GetFlowAsync("big-orders"))?.Id);
        Assert.Null(await Store.GetFlowAsync("nope"));
        SameFlow(f, await Store.GetFlowAsync(f.Id));
    }

    [SkippableFact]
    public async Task InsertFlow_WithATakenName_ThrowsNameTaken_AlsoWhenUpdateFlowRenamesIntoIt()
    {
        await Store.InsertFlowAsync(Flow(x => x with { Name = "taken" }));
        await Assert.ThrowsAsync<FlowNameTakenException>(() => Store.InsertFlowAsync(Flow(x => x with { Name = "taken" })));
        var other = Flow(x => x with { Name = "other" });
        await Store.InsertFlowAsync(other);
        await Assert.ThrowsAsync<FlowNameTakenException>(() => Store.UpdateFlowAsync(other with { Name = "taken" }, 1));
        Assert.Equal("other", (await Store.GetFlowAsync(other.Id))?.Name);
    }

    [SkippableFact]
    public async Task UpdateFlow_WithAStaleRevision_ReturnsFalse_AndChangesNothing()
    {
        var f = Flow();
        await Store.InsertFlowAsync(f);
        Assert.False(await Store.UpdateFlowAsync(f with { Title = "Changed" }, 5));
        Assert.Equal(f.Title, (await Store.GetFlowAsync(f.Id))?.Title);
        Assert.Equal(1, (await Store.GetFlowAsync(f.Id))?.DraftRevision);
    }

    [SkippableFact]
    public async Task UpdateFlow_BumpsTheRevision_AndKeepsTheVersions()
    {
        var f = Flow();
        await Store.InsertFlowAsync(f);
        await Store.InsertVersionAsync(new FlowVersionRecord { FlowId = f.Id, Version = 1, Definition = Definition(), Note = "first", PublishedAt = At(5), PublishedBy = "root" });
        Assert.True(await Store.UpdateFlowAsync(f with { Title = "Second", Draft = Definition("x:y"), UpdatedAt = At(10) }, 1));
        Assert.False(await Store.UpdateFlowAsync(f with { Title = "Third", UpdatedAt = At(11) }, 1));
        var read = (await Store.GetFlowAsync(f.Id))!;
        Assert.Equal("Second", read.Title);
        Assert.Equal(2, read.DraftRevision);
        Assert.Equal(At(10), read.UpdatedAt);
        Assert.Equal(At(0), read.CreatedAt);
        Assert.Equal("root", read.CreatedBy);
        SameJson(Definition("x:y"), read.Draft);
        Assert.Equal("first", (await Store.GetVersionAsync(f.Id, 1))?.Note);
    }

    [SkippableFact]
    public async Task Versions_GetVersion_AndListVersionsNewestFirstWithoutTheDefinition_Paged()
    {
        var f = Flow();
        await Store.InsertFlowAsync(f);
        for (var v = 1; v <= 5; v++)
            await Store.InsertVersionAsync(new FlowVersionRecord { FlowId = f.Id, Version = v, Definition = Definition($"e:{v}"), Note = v == 2 ? null : $"v{v}", PublishedAt = At(v), PublishedBy = "root" });
        SameJson(Definition("e:3"), (await Store.GetVersionAsync(f.Id, 3))?.Definition);
        Assert.Null(await Store.GetVersionAsync(f.Id, 9));
        var page = await Store.ListVersionsAsync(f.Id, Paging(2, 2));
        Assert.Equal(5, page.Total);
        Assert.Equal([3, 2], page.Items.Select(v => v.Version));
        Assert.Equal(new FlowVersionListRow { FlowId = f.Id, Version = 2, Note = null, PublishedAt = At(2), PublishedBy = "root" }, page.Items[1]);
        await Assert.ThrowsAnyAsync<Exception>(() => Store.InsertVersionAsync(new FlowVersionRecord { FlowId = f.Id, Version = 5, Definition = Definition(), PublishedAt = At(9) }));
    }

    [SkippableFact]
    public async Task ListFlows_FiltersByQOnNameAndTitle_EnabledAndOrigin_PagesWithTotals()
    {
        await Store.InsertFlowAsync(Flow(x => x with { Name = "alpha-sync", Title = "Sync the stock", Enabled = true }));
        await Store.InsertFlowAsync(Flow(x => x with { Name = "beta", Title = "Nightly ALPHA report", Enabled = false }));
        await Store.InsertFlowAsync(Flow(x => x with { Name = "gamma", Title = "Other", Enabled = true, Origin = "code", OriginSource = "files", OriginDetail = "flows/gamma.flow.yaml" }));
        await Store.InsertFlowAsync(Flow(x => x with { Name = "delta_x%", Title = "100% sure", Origin = "code", OriginSource = "embedded" }));
        async Task<List<string>> Names(FlowListQuery q) => (await Store.ListFlowsAsync(q with { Paging = Paging() })).Items.Select(f => f.Name).ToList();
        var none = new FlowListQuery();
        Assert.Equal(["alpha-sync", "beta", "delta_x%", "gamma"], await Names(none));
        Assert.Equal(["alpha-sync", "beta"], await Names(none with { Q = "alpha" }));
        Assert.Equal(["alpha-sync", "beta"], await Names(none with { Q = "ALPHA" }));
        Assert.Equal(["alpha-sync"], await Names(none with { Q = "stock" }));
        Assert.Equal(["delta_x%"], await Names(none with { Q = "%" }));
        Assert.Equal(["delta_x%"], await Names(none with { Q = "_x" }));
        Assert.Equal(["alpha-sync", "gamma"], await Names(none with { Enabled = true }));
        Assert.Equal(["beta", "delta_x%"], await Names(none with { Enabled = false }));
        Assert.Equal(["alpha-sync", "beta"], await Names(none with { Origin = "ui" }));
        Assert.Equal(["delta_x%", "gamma"], await Names(none with { Origin = "code" }));
        Assert.Equal(["gamma"], await Names(none with { Origin = "files" }));
        Assert.Equal(["alpha-sync"], await Names(none with { Q = "alpha", Enabled = true }));
        var second = await Store.ListFlowsAsync(new FlowListQuery { Paging = Paging(2, 3) });
        Assert.Equal(4, second.Total);
        Assert.Equal(["gamma"], second.Items.Select(f => f.Name));
    }

    [SkippableFact]
    public async Task ListFlows_FiltersByScope_SetFlowStateSetsAndClearsIt_AndTheRowCarriesIt()
    {
        await Store.InsertFlowAsync(Flow(x => x with { Name = "a", Scope = new FlowScope("site", "s1") }));
        await Store.InsertFlowAsync(Flow(x => x with { Name = "b", Scope = new FlowScope("site", "s1"), Enabled = true }));
        await Store.InsertFlowAsync(Flow(x => x with { Name = "c", Scope = new FlowScope("site", "s2") }));
        await Store.InsertFlowAsync(Flow(x => x with { Name = "d", Scope = new FlowScope("other", "s1") }));
        await Store.InsertFlowAsync(Flow(x => x with { Name = "e" }));
        async Task<List<string>> Names(FlowListQuery q) => (await Store.ListFlowsAsync(q with { Paging = Paging() })).Items.Select(f => f.Name).ToList();
        Assert.Equal(["a", "b"], await Names(new FlowListQuery { Scope = new FlowScope("site", "s1") }));
        Assert.Equal(["b"], await Names(new FlowListQuery { Scope = new FlowScope("site", "s1"), Enabled = true }));
        Assert.Equal(["d"], await Names(new FlowListQuery { Scope = new FlowScope("other", "s1") }));
        Assert.Empty(await Names(new FlowListQuery { Scope = new FlowScope("site", "nope") }));
        var page = await Store.ListFlowsAsync(new FlowListQuery { Scope = new FlowScope("site", "s1"), Paging = Paging(2, 1) });
        Assert.Equal(2, page.Total);
        Assert.Equal(["b"], page.Items.Select(f => f.Name));
        var all = (await Store.ListFlowsAsync(new FlowListQuery { Paging = Paging() })).Items;
        Assert.Null(all.Single(f => f.Name == "e").Scope);
        Assert.Equal(new FlowScope("site", "s2"), all.Single(f => f.Name == "c").Scope);
        var c = all.Single(f => f.Name == "c");
        await Store.SetFlowStateAsync(c.Id, new FlowStatePatch { Scope = new FlowSet<FlowScope?>(null) }, new FlowStamp(At(5)));
        Assert.Null((await Store.GetFlowAsync(c.Id))!.Scope);
        await Store.SetFlowStateAsync(c.Id, new FlowStatePatch { Scope = new FlowSet<FlowScope?>(new FlowScope("site", "s1")) }, new FlowStamp(At(6)));
        Assert.Equal(["a", "b", "c"], await Names(new FlowListQuery { Scope = new FlowScope("site", "s1") }));
        // an update of the flow carries the scope with the rest
        var a = (await Store.GetFlowAsync("a"))!;
        Assert.True(await Store.UpdateFlowAsync(a with { Scope = new FlowScope("site", "s9"), UpdatedAt = At(7) }, a.DraftRevision));
        Assert.Equal(new FlowScope("site", "s9"), (await Store.GetFlowAsync("a"))!.Scope);
    }

    [SkippableFact]
    public async Task TheRecipeMarker_IsStoredWithTheFlow_SetAndClearedByTheStatePatch_AndCarriedByAnUpdate()
    {
        var marker = new FlowRecipe("notify-me", new JsonObject { ["message"] = "hi" }, "abc123");
        await Store.InsertFlowAsync(Flow(x => x with { Name = "made", Recipe = marker }));
        await Store.InsertFlowAsync(Flow(x => x with { Name = "plain" }));
        var made = (await Store.GetFlowAsync("made"))!;
        Assert.Equal(("notify-me", "hi", "abc123"), (made.Recipe!.Recipe, (string)made.Recipe.Params["message"]!, made.Recipe.Hash));
        Assert.Null((await Store.GetFlowAsync("plain"))!.Recipe);
        var listed = (await Store.ListFlowsAsync(new FlowListQuery { Paging = Paging() })).Items;
        Assert.Equal("notify-me", listed.Single(f => f.Name == "made").Recipe!.Recipe);
        Assert.Null(listed.Single(f => f.Name == "plain").Recipe);
        await Store.SetFlowStateAsync(made.Id, new FlowStatePatch { Recipe = new FlowSet<FlowRecipe?>(null) }, new FlowStamp(At(5)));
        Assert.Null((await Store.GetFlowAsync("made"))!.Recipe);
        await Store.SetFlowStateAsync(made.Id, new FlowStatePatch { Recipe = new FlowSet<FlowRecipe?>(marker with { Hash = "def456" }) }, new FlowStamp(At(6)));
        Assert.Equal("def456", (await Store.GetFlowAsync("made"))!.Recipe!.Hash);
        var again = (await Store.GetFlowAsync("made"))!;
        Assert.True(await Store.UpdateFlowAsync(again with { Recipe = null, UpdatedAt = At(7) }, again.DraftRevision));
        Assert.Null((await Store.GetFlowAsync("made"))!.Recipe);
    }

    /// <summary>The stamp is the count and the latest time, with the sum of the revisions after a <c>#</c> (a store may leave it out).</summary>
    private static void StampIs(FlowChangeStamp stamp, int count, string latest)
    {
        Assert.Equal(count, stamp.Count);
        Assert.Matches($"^{System.Text.RegularExpressions.Regex.Escape(latest)}(#\\d+)?$", stamp.Latest);
    }

    [SkippableFact]
    public async Task TheActionStamp_ChangesWithTwoWritesInOneTimestampTick()
    {
        var first = Action("a1", a => a with { UpdatedAt = At(1) });
        await Store.InsertActionAsync(first);
        var one = await Store.ActionStampAsync();
        var current = (await Store.GetActionAsync(first.Id))!;
        Assert.True(await Store.UpdateActionAsync(current with { Title = "changed", UpdatedAt = At(1) }, current.Revision));
        var two = await Store.ActionStampAsync();
        Assert.NotEqual(one, two);
        Assert.Equal(one.Count, two.Count);
    }

    internal static FlowActionRecord Action(string name, Func<FlowActionRecord, FlowActionRecord>? over = null)
    {
        var action = new FlowActionRecord
        {
            Id = $"id-{name}", Name = name, Title = $"Title of {name}", Group = "Custom",
            Definition = new JsonObject
            {
                ["name"] = name, ["run"] = new JsonObject { ["type"] = "command", ["commands"] = new JsonArray("echo hi") },
                ["inputs"] = new JsonArray(new JsonObject { ["name"] = "x", ["type"] = "string" }),
            },
            Revision = 1, CreatedAt = At(1), CreatedBy = "ann", UpdatedAt = At(1), UpdatedBy = "ann",
        };
        return over?.Invoke(action) ?? action;
    }

    [SkippableFact]
    public async Task Actions_InsertGetByIdAndName_ListByNameWithQAndPaging_StaleUpdateRefused_Delete_TheStampMoves()
    {
        Assert.Equal(new FlowChangeStamp(0, null), await Store.ActionStampAsync());
        await Store.InsertActionAsync(Action("b_two"));
        await Store.InsertActionAsync(Action("a_one", a => a with { UpdatedAt = At(5) }));
        await Assert.ThrowsAsync<FlowNameTakenException>(() => Store.InsertActionAsync(Action("a_one", a => a with { Id = "other" })));
        StampIs(await Store.ActionStampAsync(), 2, At(5));
        Assert.Equal("b_two", (await Store.GetActionAsync("id-b_two"))!.Name);
        var one = (await Store.GetActionAsync("a_one"))!;
        Assert.Equal(("a_one", 1, "Custom", At(5), "ann"), (one.Name, one.Revision, one.Group, one.UpdatedAt, one.UpdatedBy));
        Assert.True(JsonNode.DeepEquals(Action("a_one").Definition, one.Definition));
        Assert.Null(await Store.GetActionAsync("nope"));
        Assert.Equal(["a_one", "b_two"], (await Store.ListActionsAsync(null, Paging(1, 10))).Items.Select(a => a.Name));
        Assert.Equal(2, (await Store.ListActionsAsync(null, Paging(1, 1))).Total);
        Assert.Equal(["b_two"], (await Store.ListActionsAsync("TWO", Paging(1, 10))).Items.Select(a => a.Name));
        Assert.Equal(["a_one", "b_two"], (await Store.AllActionsAsync()).Select(a => a.Name));
        // The revision is the guard: a stale one writes nothing, the right one moves it by one and keeps the creation
        Assert.False(await Store.UpdateActionAsync(one with { Title = "x" }, 7));
        Assert.True(await Store.UpdateActionAsync(one with { Title = "Changed", UpdatedAt = At(9), CreatedBy = "someone else" }, 1));
        var changed = (await Store.GetActionAsync("a_one"))!;
        Assert.Equal(("Changed", 2, At(9), "ann"), (changed.Title, changed.Revision, changed.UpdatedAt, changed.CreatedBy));
        StampIs(await Store.ActionStampAsync(), 2, At(9));
        await Store.DeleteActionAsync("id-b_two");
        Assert.Null(await Store.GetActionAsync("b_two"));
        Assert.Equal(1, (await Store.ActionStampAsync()).Count);
    }

    [SkippableFact]
    public async Task Hooks_OneTokenPerFlow_ASecondTokenReplacesIt_ATakenTokenIsRefused_DeletingTheFlowDropsIt()
    {
        var a = Flow();
        var b = Flow();
        await Store.InsertFlowAsync(a);
        await Store.InsertFlowAsync(b);
        Assert.Null(await Store.HookOfFlowAsync(a.Id));
        Assert.Null(await Store.FlowOfHookAsync("t1"));
        Assert.True(await Store.SetHookAsync(a.Id, "t1", At(1)));
        Assert.Equal((a.Id, "t1"), (await Store.FlowOfHookAsync("t1"), await Store.HookOfFlowAsync(a.Id)));
        // another flow may not take the token
        Assert.False(await Store.SetHookAsync(b.Id, "t1", At(2)));
        Assert.Null(await Store.HookOfFlowAsync(b.Id));
        // a new token replaces the old one
        Assert.True(await Store.SetHookAsync(a.Id, "t2", At(3)));
        Assert.Null(await Store.FlowOfHookAsync("t1"));
        Assert.Equal("t2", await Store.HookOfFlowAsync(a.Id));
        // the flow's own token again is fine
        Assert.True(await Store.SetHookAsync(a.Id, "t2", At(4)));
        await Store.DeleteFlowAsync(a.Id);
        Assert.Null(await Store.FlowOfHookAsync("t2"));
    }

    [SkippableFact]
    public async Task SearchingActionsWithQ_TreatsPercentUnderscoreBangAndBackslashAsPlainCharacters()
    {
        string[] specials = ["50%off", "a_b", "wow!", "back\\slash"];
        for (var i = 0; i < specials.Length; i++) await Store.InsertActionAsync(Action($"act{i}", a => a with { Title = specials[i] }));
        await Store.InsertActionAsync(Action("plain", a => a with { Title = "axb" }));
        async Task<List<string>> Titles(string q) => [.. (await Store.ListActionsAsync(q, Paging())).Items.Select(a => a.Title)];
        foreach (var (q, title) in new[] { ("%", "50%off"), ("_", "a_b"), ("!", "wow!"), ("\\", "back\\slash"), ("0%o", "50%off"), ("a_b", "a_b") })
            Assert.Equal([title], await Titles(q));
        Assert.Empty(await Titles("a_c"));
    }

    [SkippableFact]
    public async Task SetFlowState_ChangesStateColumns_NotTheDraftOrItsRevision_AndMovesUpdatedAt()
    {
        var f = Flow();
        await Store.InsertFlowAsync(f);
        Assert.True(await Store.SetFlowStateAsync(f.Id, new FlowStatePatch
        {
            Enabled = true, PublishedVersion = new FlowSet<int?>(3), DraftChanged = false, Trigger = new FlowTrigger("trigger.event", "a:*"), Missing = true, ContentHash = new FlowSet<string?>("abc"), OriginSource = new FlowSet<string?>("files"),
        }, new FlowStamp(At(20), new FlowSet<string?>("bob"))));
        var read = (await Store.GetFlowAsync(f.Id))!;
        Assert.True(read.Enabled);
        Assert.Equal(3, read.PublishedVersion);
        Assert.False(read.HasDraftChanges);
        Assert.Equal(new FlowTrigger("trigger.event", "a:*"), read.Trigger);
        Assert.True(read.Missing);
        Assert.Equal("abc", read.ContentHash);
        Assert.Equal("files", read.OriginSource);
        Assert.Equal(At(20), read.UpdatedAt);
        Assert.Equal("bob", read.UpdatedBy);
        Assert.Equal(1, read.DraftRevision);
        SameJson(f.Draft, read.Draft);
        Assert.False(await Store.SetFlowStateAsync("nope", new FlowStatePatch { Enabled = true }, new FlowStamp(At(21))));
        // A patch may set a nullable column to null, and a stamp without a name leaves the name alone
        Assert.True(await Store.SetFlowStateAsync(f.Id, new FlowStatePatch { PublishedVersion = new FlowSet<int?>(null), ContentHash = new FlowSet<string?>(null) }, new FlowStamp(At(22))));
        read = (await Store.GetFlowAsync(f.Id))!;
        Assert.Null(read.PublishedVersion);
        Assert.Null(read.ContentHash);
        Assert.Equal("bob", read.UpdatedBy);
    }

    [SkippableFact]
    public async Task ListTriggerFlows_AnswersEnabledFlowsWithAPublishedVersion_TriggerColumnsOnly()
    {
        var lim = new FlowLimitColumns(3, "skip", 50);
        var a = Flow(x => x with { Name = "a", Enabled = true, PublishedVersion = 2, Trigger = new FlowTrigger("trigger.event", "x:y", "data.n > 1"), Limits = lim });
        await Store.InsertFlowAsync(a);
        await Store.InsertFlowAsync(Flow(x => x with { Name = "b", Enabled = false, PublishedVersion = 1 }));
        await Store.InsertFlowAsync(Flow(x => x with { Name = "c", Enabled = true, PublishedVersion = null }));
        await Store.InsertFlowAsync(Flow(x => x with { Name = "d", Enabled = true, PublishedVersion = 1, Trigger = new FlowTrigger("trigger.schedule", Cron: "*/5 * * * *", TimeZone: "UTC") }));
        var rows = (await Store.ListTriggerFlowsAsync()).OrderBy(r => r.Name, StringComparer.Ordinal).ToList();
        Assert.Equal(2, rows.Count);
        Assert.Equal(new FlowTriggerRow(a.Id, "a", 2, new FlowTrigger("trigger.event", "x:y", "data.n > 1"), lim), rows[0]);
        Assert.Equal(new FlowTriggerRow(rows[1].Id, "d", 1, new FlowTrigger("trigger.schedule", Cron: "*/5 * * * *", TimeZone: "UTC"), new FlowLimitColumns()), rows[1]);
    }

    [SkippableFact]
    public async Task TheChangeStamp_MovesOnEveryWriteThatMattersToTriggers_AndNotOnRunActivity()
    {
        Assert.Equal(new FlowChangeStamp(0, null), await Store.ChangeStampAsync());
        var f = Flow(x => x with { UpdatedAt = At(1) });
        await Store.InsertFlowAsync(f);
        Assert.Equal(new FlowChangeStamp(1, At(1)), await Store.ChangeStampAsync());
        await Store.UpdateFlowAsync(f with { UpdatedAt = At(2) }, 1);
        Assert.Equal(At(2), (await Store.ChangeStampAsync()).Latest);
        await Store.SetFlowStateAsync(f.Id, new FlowStatePatch { Enabled = true }, new FlowStamp(At(3)));
        var s3 = await Store.ChangeStampAsync();
        Assert.Equal(At(3), s3.Latest);
        await Store.InsertRunAsync(Run(f.Id));
        await Store.ClaimRunsAsync(At(5), 5, Claim(), Unlimited);
        Assert.Equal(s3, await Store.ChangeStampAsync());
        await Store.InsertFlowAsync(Flow(x => x with { UpdatedAt = At(1) }));
        Assert.Equal(2, (await Store.ChangeStampAsync()).Count);
        await Store.DeleteFlowAsync(f.Id);
        Assert.Equal(new FlowChangeStamp(1, At(1)), await Store.ChangeStampAsync());
    }

    // ------------------------------------------------------------------ runs

    [SkippableFact]
    public async Task InsertRun_WithAnExistingDedupKey_ReturnsFalse()
    {
        var f = Flow();
        await Store.InsertFlowAsync(f);
        Assert.True(await Store.InsertRunAsync(Run(f.Id, r => r with { DedupKey = "event:f:1" })));
        Assert.False(await Store.InsertRunAsync(Run(f.Id, r => r with { DedupKey = "event:f:1" })));
        Assert.True(await Store.InsertRunAsync(Run(f.Id, r => r with { DedupKey = null })));
        Assert.True(await Store.InsertRunAsync(Run(f.Id, r => r with { DedupKey = null })));
        Assert.Equal(3, (await Store.ListRunsAsync(new FlowRunQuery { Paging = Paging() })).Total);
    }

    [SkippableFact]
    public async Task InsertRuns_SkipsExistingDedupKeysAndRepeatsInTheBatch_AndCountsTheNewOnes()
    {
        var f = Flow();
        await Store.InsertFlowAsync(f);
        await Store.InsertRunAsync(Run(f.Id, r => r with { DedupKey = "k1" }));
        var added = await Store.InsertRunsAsync([Run(f.Id, r => r with { DedupKey = "k1" }), Run(f.Id, r => r with { DedupKey = "k2" }), Run(f.Id, r => r with { DedupKey = "k2" }), Run(f.Id), Run(f.Id, r => r with { DedupKey = "k3" })]);
        Assert.Equal(3, added);
        Assert.Equal(4, (await Store.ListRunsAsync(new FlowRunQuery { Paging = Paging() })).Total);
        Assert.Equal(0, await Store.InsertRunsAsync([]));
    }

    [SkippableFact]
    public async Task ClaimRuns_TakesQueuedDueWaitingAndLeaseExpiredRunningRuns_NotFutureWaits()
    {
        var f = Flow();
        await Store.InsertFlowAsync(f);
        var queued = Run(f.Id, r => r with { CreatedAt = At(1) });
        var dueWait = Run(f.Id, r => r with { CreatedAt = At(2), Status = "waiting", WakeAt = At(40) });
        var futureWait = Run(f.Id, r => r with { CreatedAt = At(3), Status = "waiting", WakeAt = At(500) });
        var stale = Run(f.Id, r => r with { CreatedAt = At(4), Status = "running", ClaimToken = "old", LeaseUntil = At(30) });
        var live = Run(f.Id, r => r with { CreatedAt = At(5), Status = "running", ClaimToken = "live", LeaseUntil = At(900) });
        var released = Run(f.Id, r => r with { CreatedAt = At(6), Status = "running", ClaimToken = null, LeaseUntil = null });
        var finished = Run(f.Id, r => r with { CreatedAt = At(7), Status = "completed", CompletedAt = At(8) });
        await Store.InsertRunsAsync([queued, dueWait, futureWait, stale, live, released, finished]);
        var claimed = await Store.ClaimRunsAsync(At(100), 10, new FlowClaim("tok", At(160)), Unlimited);
        Assert.Equal([queued.Id, dueWait.Id, stale.Id, released.Id], claimed.Select(r => r.Id));
        foreach (var r in claimed)
        {
            Assert.Equal("running", r.Status);
            Assert.Equal("tok", r.ClaimToken);
            Assert.Equal(At(160), r.LeaseUntil);
        }
        SameJson(FlowRunRecord.EmptyState(), claimed[0].State);
        SameJson(Obj("""{"kind":"manual","input":{"a":1}}"""), claimed[0].Trigger);
        Assert.Empty(await Store.ClaimRunsAsync(At(100), 10, Claim("tok2"), Unlimited));
        Assert.Equal("waiting", (await Store.GetRunAsync(futureWait.Id))?.Status);
    }

    [SkippableFact]
    public async Task ARunWithACancelRequested_IsClaimedAtOnce_AWaitingOneWhateverItsWakeAt_AndNeedsNoSlot()
    {
        var f = Flow();
        await Store.InsertFlowAsync(f);
        var busy = Run(f.Id, r => r with { CreatedAt = At(1), Status = "running", ClaimToken = "x", LeaseUntil = At(900) });
        var waiting = Run(f.Id, r => r with { CreatedAt = At(2), Status = "waiting", WakeAt = At(9_000_000) });
        var queued = Run(f.Id, r => r with { CreatedAt = At(3) });
        var queued2 = Run(f.Id, r => r with { CreatedAt = At(4) });
        var farWait = Run(f.Id, r => r with { CreatedAt = At(5), Status = "waiting", WakeAt = At(9_000_000) });
        await Store.InsertRunsAsync([busy, waiting, queued, queued2, farWait]);
        await Store.RequestCancelAsync(waiting.Id);
        await Store.RequestCancelAsync(queued2.Id);
        // The flow allows one run and holds one: queued waits for a slot, the cancelled ones do not
        var claimed = await Store.ClaimRunsAsync(At(100), 10, Claim(), _ => 1);
        Assert.Equal([waiting.Id, queued2.Id], claimed.Select(r => r.Id));
        Assert.All(claimed, r => Assert.True(r.CancelRequested));
        Assert.Empty(await Store.ClaimRunsAsync(At(100), 10, Claim("t2"), _ => 1));
    }

    [SkippableFact]
    public async Task EventWaitCounts_CountTheWaitsPerFlowAndType_OrderedByFlowNameThenType_UpToTheLimit_AndSkipWaitsWithoutARunOrFlow()
    {
        var a = Flow(f => f with { Name = "alpha" });
        var b = Flow(f => f with { Name = "beta" });
        await Store.InsertFlowAsync(a);
        await Store.InsertFlowAsync(b);
        var ra = Run(a.Id);
        var rb = Run(b.Id);
        var rb2 = Run(b.Id);
        await Store.InsertRunsAsync([ra, rb, rb2]);
        Task Wait(string id, string runId, string type) => Store.AddEventWaitAsync(new FlowEventWaitRow(id, runId, "s" + id, "t" + id, type, null, At(1)));
        await Wait("w1", rb.Id, "order:paid");
        await Wait("w2", rb2.Id, "order:paid");
        await Wait("w3", rb.Id, "a:b");
        await Wait("w4", ra.Id, "order:paid");
        await Wait("w5", "no-such-run", "x:y");
        var counts = await Store.EventWaitCountsAsync(10);
        Assert.Equal([("alpha", "order:paid", 1), ("beta", "a:b", 1), ("beta", "order:paid", 2)], counts.Select(c => (c.FlowName, c.Type, c.Count)));
        Assert.Equal([a.Id, b.Id, b.Id], counts.Select(c => c.FlowId));
        Assert.Equal(["alpha", "beta"], (await Store.EventWaitCountsAsync(2)).Select(c => c.FlowName));
        Assert.Empty(await Store.EventWaitCountsAsync(0));
        await Store.DeleteEventWaitsOfRunAsync(rb.Id);
        Assert.Equal(1, (await Store.EventWaitCountsAsync(10)).Single(c => c.FlowName == "beta").Count);
    }

    [SkippableFact]
    public async Task CancellingAWaitingRun_SetsItsWakeAtToTheEpoch_SoItIsDueAtOnce_ARunInAnotherStatusKeepsItsWakeAt()
    {
        var f = Flow();
        await Store.InsertFlowAsync(f);
        var waiting = Run(f.Id, r => r with { CreatedAt = At(1), Status = "waiting", WakeAt = At(9_000_000) });
        var running = Run(f.Id, r => r with { CreatedAt = At(2), Status = "running", ClaimToken = "x", LeaseUntil = At(900), WakeAt = At(9_000_001) });
        var queued = Run(f.Id, r => r with { CreatedAt = At(3) });
        await Store.InsertRunsAsync([waiting, running, queued]);
        Assert.True(await Store.RequestCancelAsync(waiting.Id));
        Assert.True(await Store.RequestCancelAsync(running.Id));
        Assert.True(await Store.RequestCancelAsync(queued.Id));
        Assert.Equal("1970-01-01T00:00:00.000Z", (await Store.GetRunAsync(waiting.Id))?.WakeAt);
        Assert.Equal(At(9_000_001), (await Store.GetRunAsync(running.Id))?.WakeAt);
        Assert.Null((await Store.GetRunAsync(queued.Id))?.WakeAt);
        // Due at once: claimed with a clock long before its old wake time
        Assert.Equal([waiting.Id, queued.Id], (await Store.ClaimRunsAsync(At(10), 10, Claim(), Unlimited)).Select(r => r.Id));
    }

    [SkippableFact]
    public async Task ARunsListFilteredByStatuses_IsPagedAndCountedAsOneList_NewestFirst()
    {
        var f = Flow();
        var g = Flow();
        await Store.InsertFlowAsync(f);
        await Store.InsertFlowAsync(g);
        string[] statuses = ["queued", "completed", "failed", "cancelled"];
        var all = Enumerable.Range(0, 120).Select(i => Run(i % 2 == 1 ? f.Id : g.Id, r => r with { Id = $"r{i:D3}", Status = statuses[i % 4], CreatedAt = At(i) })).ToList();
        for (var i = 0; i < all.Count; i += 50) await Store.InsertRunsAsync(all.Skip(i).Take(50).ToList());
        var queries = new (FlowRunQuery Query, Func<FlowRunRecord, bool> Where)[]
        {
            (new FlowRunQuery { Status = ["queued", "failed"], Paging = Paging(1, 10) }, r => r.Status is "queued" or "failed"),
            (new FlowRunQuery { Status = ["completed", "failed", "cancelled"], Paging = Paging(3, 7) }, r => r.Status is "completed" or "failed" or "cancelled"),
            (new FlowRunQuery { Status = ["queued", "failed"], FlowId = f.Id, Paging = Paging(1, 50) }, r => r.Status is "queued" or "failed" && r.FlowId == f.Id),
            (new FlowRunQuery { Status = ["queued", "cancelled"], From = At(20), To = At(100), Paging = Paging(2, 5) }, r => r.Status is "queued" or "cancelled" && string.CompareOrdinal(r.CreatedAt, At(20)) >= 0 && string.CompareOrdinal(r.CreatedAt, At(100)) < 0),
            (new FlowRunQuery { Status = ["queued", "failed"], Paging = Paging(100, 10) }, r => r.Status is "queued" or "failed"),
        };
        foreach (var (query, where) in queries)
        {
            var expected = all.Where(where).OrderByDescending(r => r.CreatedAt, StringComparer.Ordinal).ThenByDescending(r => r.Id, StringComparer.Ordinal).ToList();
            var page = await Store.ListRunsAsync(query);
            Assert.Equal(expected.Count, page.Total);
            Assert.Equal(expected.Skip(query.Paging.Skip).Take(query.Paging.Size).Select(r => r.Id), page.Items.Select(r => r.Id));
        }
    }

    [SkippableFact]
    public async Task ABatchOfRuns_MovesTheLastRunOfEachFlowToItsNewestRun()
    {
        var f = Flow();
        var g = Flow();
        await Store.InsertFlowAsync(f);
        await Store.InsertFlowAsync(g);
        var runs = Enumerable.Range(0, 120).Select(i => Run(i % 3 == 0 ? g.Id : f.Id, r => r with { Id = $"b{i:D3}", CreatedAt = At(i) })).ToList();
        Assert.Equal(120, await Store.InsertRunsAsync(runs));
        Assert.Equal(new FlowLastRun("b119", "queued", At(119)), (await Store.GetFlowAsync(f.Id))?.LastRun);
        Assert.Equal(new FlowLastRun("b117", "queued", At(117)), (await Store.GetFlowAsync(g.Id))?.LastRun);
    }

    [SkippableFact]
    public async Task RunCounts_AnswersQueuedAndHeldRunsOfTheGivenFlowsOnly_FinishedOnesNot()
    {
        var a = Flow(x => x with { Name = "a" });
        var b = Flow(x => x with { Name = "b" });
        await Store.InsertFlowAsync(a);
        await Store.InsertFlowAsync(b);
        await Store.InsertRunsAsync([
            Run(a.Id), Run(a.Id), Run(a.Id, r => r with { Status = "running", ClaimToken = "x", LeaseUntil = At(900) }), Run(a.Id, r => r with { Status = "waiting", WakeAt = At(900) }),
            Run(a.Id, r => r with { Status = "completed", CompletedAt = At(3) }), Run(b.Id),
        ]);
        var counts = await Store.RunCountsAsync([a.Id]);
        Assert.Equal(new FlowRunCounts(2, 2), counts[a.Id]);
        Assert.Single(counts);
        Assert.Equal(new FlowRunCounts(1, 0), (await Store.RunCountsAsync([a.Id, b.Id]))[b.Id]);
        Assert.Empty(await Store.RunCountsAsync([]));
    }

    [SkippableFact]
    public async Task ClaimRuns_TakesTheOldestFirst_AndNoMoreThanTheLimit()
    {
        var f = Flow();
        await Store.InsertFlowAsync(f);
        await Store.InsertRunsAsync(new[] { 3, 1, 4, 2, 5 }.Select(s => Run(f.Id, r => r with { CreatedAt = At(s) })).ToList());
        var first = await Store.ClaimRunsAsync(At(100), 2, Claim("a"), Unlimited);
        Assert.Equal([At(1), At(2)], first.Select(r => r.CreatedAt));
        var second = await Store.ClaimRunsAsync(At(100), 10, Claim("b"), Unlimited);
        Assert.Equal([At(3), At(4), At(5)], second.Select(r => r.CreatedAt));
    }

    [SkippableFact]
    public async Task ClaimRuns_RespectsTheFreeSlotsOfEachFlow_RunningAndWaitingCount_AQueuedRunNeedsASlot()
    {
        var a = Flow(x => x with { Name = "a" });
        var b = Flow(x => x with { Name = "b" });
        await Store.InsertFlowAsync(a);
        await Store.InsertFlowAsync(b);
        await Store.InsertRunsAsync([
            Run(a.Id, r => r with { CreatedAt = At(1), Status = "running", ClaimToken = "x", LeaseUntil = At(900) }),
            Run(a.Id, r => r with { CreatedAt = At(2), Status = "waiting", WakeAt = At(900) }),
            Run(a.Id, r => r with { CreatedAt = At(3) }),
            Run(a.Id, r => r with { CreatedAt = At(4) }),
            Run(b.Id, r => r with { CreatedAt = At(5) }),
            Run(b.Id, r => r with { CreatedAt = At(6) }),
            Run(b.Id, r => r with { CreatedAt = At(7) }),
        ]);
        // a allows 3 (2 held, 1 free); b allows 2
        Func<string, int> max = id => id == a.Id ? 3 : 2;
        var claimed = await Store.ClaimRunsAsync(At(100), 10, Claim(), max);
        Assert.Equal([At(3), At(5), At(6)], claimed.Select(r => r.CreatedAt));
        var counts = await Store.ActiveRunCountsAsync();
        Assert.Equal(2, counts.Count);
        Assert.Equal(3, counts[a.Id]);
        Assert.Equal(2, counts[b.Id]);
        Assert.Equal(2, (await Store.ActiveRunCountsAsync([b.Id]))[b.Id]);
        Assert.Empty(await Store.ActiveRunCountsAsync([]));
        // Nothing frees up until a slot does: the capped flows' queued runs stay queued
        Assert.Empty(await Store.ClaimRunsAsync(At(100), 10, Claim("t2"), max));
        Assert.Equal(1, await Store.QueuedRunCountAsync(a.Id));
        Assert.Equal(1, await Store.QueuedRunCountAsync(b.Id));
        Assert.Equal(4, await Store.UnfinishedRunCountAsync(a.Id));
    }

    [SkippableFact]
    public async Task AFlowAtItsLimit_DoesNotStarveTheOthers_OlderQueuedRunsBehindItAreLookedPast()
    {
        var a = Flow(x => x with { Name = "a" });
        var b = Flow(x => x with { Name = "b" });
        await Store.InsertFlowAsync(a);
        await Store.InsertFlowAsync(b);
        await Store.InsertRunsAsync([
            Run(a.Id, r => r with { CreatedAt = At(1), Status = "running", ClaimToken = "x", LeaseUntil = At(900) }),
            .. new[] { 2, 3, 4 }.Select(s => Run(a.Id, r => r with { CreatedAt = At(s) })),
            Run(b.Id, r => r with { CreatedAt = At(5) }),
        ]);
        var claimed = await Store.ClaimRunsAsync(At(100), 1, Claim(), id => id == a.Id ? 1 : 5);
        Assert.Equal([b.Id], claimed.Select(r => r.FlowId));
    }

    [SkippableFact]
    public async Task AClaimedRun_IsReclaimedOnceItsLeaseExpires_AndAtOnceAfterReleaseClaim()
    {
        var f = Flow();
        await Store.InsertFlowAsync(f);
        var r = Run(f.Id);
        await Store.InsertRunAsync(r);
        Assert.Single(await Store.ClaimRunsAsync(At(10), 5, new FlowClaim("t1", At(70)), Unlimited));
        Assert.Empty(await Store.ClaimRunsAsync(At(69), 5, new FlowClaim("t2", At(130)), Unlimited));
        var again = await Store.ClaimRunsAsync(At(71), 5, new FlowClaim("t2", At(130)), Unlimited);
        Assert.Equal([(r.Id, "t2")], again.Select(x => (x.Id, x.ClaimToken!)));
        Assert.False(await Store.ReleaseClaimAsync(r.Id, "t1"));
        Assert.True(await Store.ReleaseClaimAsync(r.Id, "t2"));
        var read = (await Store.GetRunAsync(r.Id))!;
        Assert.Null(read.ClaimToken);
        Assert.Null(read.LeaseUntil);
        Assert.Equal("running", read.Status);
        Assert.Equal(["t3"], (await Store.ClaimRunsAsync(At(72), 5, new FlowClaim("t3", At(140)), Unlimited)).Select(x => x.ClaimToken!));
    }

    [SkippableFact]
    public async Task RenewLease_NeedsTheClaimAndARunningRun()
    {
        var f = Flow();
        await Store.InsertFlowAsync(f);
        var r = Run(f.Id);
        await Store.InsertRunAsync(r);
        await Store.ClaimRunsAsync(At(10), 5, new FlowClaim("t1", At(70)), Unlimited);
        Assert.False(await Store.RenewLeaseAsync(r.Id, "other", At(200)));
        Assert.True(await Store.RenewLeaseAsync(r.Id, "t1", At(200)));
        Assert.Equal(At(200), (await Store.GetRunAsync(r.Id))?.LeaseUntil);
        Assert.Empty(await Store.ClaimRunsAsync(At(100), 5, Claim("t2"), Unlimited));
        Assert.False(await Store.RenewLeaseAsync("nope", "t1", At(200)));
    }

    private async Task<(FlowRecord Flow, FlowRunRecord Run, FlowRunRecord Mine)> ClaimedRunAsync(string token = "mine")
    {
        var f = Flow();
        await Store.InsertFlowAsync(f);
        var r = Run(f.Id);
        await Store.InsertRunAsync(r);
        var mine = (await Store.ClaimRunsAsync(At(10), 5, Claim(token), Unlimited)).Single();
        return (f, r, mine);
    }

    [SkippableFact]
    public async Task SaveRun_WithALostClaim_ReturnsFalse_AndWritesNeitherTheRunNorAnyStep()
    {
        var (f, r, mine) = await ClaimedRunAsync();
        var changed = mine with { Status = "completed", Output = new JsonObject { ["done"] = true }, CompletedAt = At(20), ClaimToken = null, LeaseUntil = null };
        Assert.False(await Store.SaveRunAsync(changed, "someone-else", new FlowStepWrites([Step(r.Id, 1)])));
        var read = (await Store.GetRunAsync(r.Id))!;
        Assert.Equal("running", read.Status);
        Assert.Null(read.Output);
        Assert.Equal(0, (await Store.ListStepsAsync(r.Id, Paging())).Total);
        Assert.Equal("queued", (await Store.GetFlowAsync(f.Id))?.LastRun?.Status);
    }

    [SkippableFact]
    public async Task SaveRun_IsOneCheckpoint_TheRunStepInsertsAndUpdates_AnInsertedSeqThatExistsIsReplaced_AndTheLastRun()
    {
        var (f, r, mine) = await ClaimedRunAsync();
        var state = Obj("""{"tokens":[{"id":"t","nodeId":"a","visit":1,"attempt":1}],"vars":{"n":1},"steps":{"a":{"output":{"ok":true}}},"visits":{"a":1},"stepCount":1}""");
        Assert.True(await Store.SaveRunAsync(mine with { State = state, StartedAt = At(10) }, "mine", new FlowStepWrites([Step(r.Id, 1), Step(r.Id, 2)])));
        Assert.True(await Store.SaveRunAsync(mine with { State = state, StartedAt = At(10) }, "mine", new FlowStepWrites(
            [Step(r.Id, 2, s => s with { Status = "running", Input = Obj("""{"replaced":true}""") }), Step(r.Id, 3)],
            [Step(r.Id, 1, s => s with { Status = "completed", Port = "out", Output = Obj("""{"ok":true}"""), CompletedAt = At(11) })])));
        var steps = await Store.ListStepsAsync(r.Id, Paging());
        Assert.Equal([(1, "completed"), (2, "running"), (3, "running")], steps.Items.Select(s => (s.Seq, s.Status)));
        Assert.Equal("out", steps.Items[0].Port);
        SameJson(Obj("""{"ok":true}"""), steps.Items[0].Output);
        Assert.Equal(At(11), steps.Items[0].CompletedAt);
        SameJson(Obj("""{"replaced":true}"""), steps.Items[1].Input);
        SameJson(state, (await Store.GetRunAsync(r.Id))?.State);
        Assert.Equal(new FlowLastRun(r.Id, "running", At(10)), (await Store.GetFlowAsync(f.Id))?.LastRun);
    }

    [SkippableFact]
    public async Task SaveRun_WritesTheFlowsLastRunWhenARunStartsAndEnds_NotAtEveryCheckpoint()
    {
        var (f, r, mine) = await ClaimedRunAsync();
        Assert.True(await Store.SaveRunAsync(mine with { StartedAt = At(10) }, "mine"));
        Assert.Equal(new FlowLastRun(r.Id, "running", At(10)), (await Store.GetFlowAsync(f.Id))?.LastRun);
        // a checkpoint in between (here the run parks) leaves the flow's row as it was
        Assert.True(await Store.SaveRunAsync(mine with { StartedAt = At(10), Status = "waiting", WakeAt = At(500), ClaimToken = null, LeaseUntil = null }, "mine"));
        Assert.Equal("running", (await Store.GetFlowAsync(f.Id))?.LastRun?.Status);
        var again = (await Store.ClaimRunsAsync(At(600), 5, Claim("again"), Unlimited)).Single();
        Assert.True(await Store.SaveRunAsync(again with { Status = "completed", CompletedAt = At(601), ClaimToken = null, LeaseUntil = null }, "again"));
        Assert.Equal("completed", (await Store.GetFlowAsync(f.Id))?.LastRun?.Status);
    }

    [SkippableFact]
    public async Task ListStepsByStatus_ReadsEveryRowOfTheStatus_WhateverItsPositionAmongTheRows()
    {
        var (_, r, mine) = await ClaimedRunAsync();
        var rows = Enumerable.Range(1, 150).Select(n => Step(r.Id, n, s => s with { Type = n == 140 ? "control.subflow" : "control.set", Status = n is 140 or 3 ? "waiting" : "completed" })).ToList();
        await Store.SaveRunAsync(mine, "mine", new FlowStepWrites(rows));
        var waiting = await Store.ListStepsByStatusAsync(r.Id, ["waiting"]);
        Assert.Equal([3, 140], waiting.Select(s => s.Seq));
        Assert.Empty(await Store.ListStepsByStatusAsync(r.Id, ["failed"]));
        Assert.Empty(await Store.ListStepsByStatusAsync("nope", ["waiting"]));
    }

    private static FlowTaskRecord TaskOf(FlowRecord f, FlowRunRecord r, string node) => new()
    {
        Id = Uid("t"), RunId = r.Id, FlowId = f.Id, FlowName = f.Name, NodeId = node, Visit = 1, Title = node, Status = FlowTaskStatuses.Open, Actors = new FlowActors { Users = ["ann"] }, CreatedAt = At(3),
    };

    [SkippableFact]
    public async Task PruningRuns_DeletesTheTasksAndTaskActorsOfThoseRuns_AndOthersStay()
    {
        var f = Flow();
        await Store.InsertFlowAsync(f);
        var old = Run(f.Id, r => r with { Status = "completed", CompletedAt = At(10), StartedAt = At(2) });
        var fresh = Run(f.Id, r => r with { Status = "completed", CompletedAt = At(5000), StartedAt = At(2) });
        await Store.InsertRunsAsync([old, fresh]);
        var gone = TaskOf(f, old, "a");
        var kept = TaskOf(f, fresh, "a");
        Assert.True(await Store.InsertTaskAsync(gone));
        Assert.True(await Store.InsertTaskAsync(kept));
        Assert.Equal(1, await Store.PruneRunsAsync(At(100)));
        Assert.Null(await Store.GetTaskAsync(gone.Id));
        Assert.NotNull(await Store.GetTaskAsync(kept.Id));
        var mine = await Store.ListTasksAsync(new FlowTaskQuery { Mine = new FlowTaskMine("u-ann", [new FlowActorKey("user", "ann")]), Paging = Paging() });
        Assert.Equal([kept.Id], mine.Items.Select(t => t.Id));
    }

    [SkippableFact]
    public async Task DeletingAFlow_DeletesTheTasksOfItsRuns()
    {
        var f = Flow();
        await Store.InsertFlowAsync(f);
        var r = Run(f.Id);
        await Store.InsertRunAsync(r);
        var task = TaskOf(f, r, "a");
        Assert.True(await Store.InsertTaskAsync(task));
        await Store.DeleteFlowAsync(f.Id);
        Assert.Null(await Store.GetTaskAsync(task.Id));
        Assert.Empty((await Store.ListTasksAsync(new FlowTaskQuery { Mine = new FlowTaskMine("u-ann", [new FlowActorKey("user", "ann")]), Paging = Paging() })).Items);
    }

    [SkippableFact]
    public async Task ListSteps_PagesBySeq()
    {
        var (_, r, mine) = await ClaimedRunAsync();
        await Store.SaveRunAsync(mine, "mine", new FlowStepWrites(new[] { 5, 1, 3, 2, 4 }.Select(s => Step(r.Id, s)).ToList()));
        var page = await Store.ListStepsAsync(r.Id, Paging(2, 2));
        Assert.Equal(5, page.Total);
        Assert.Equal([3, 4], page.Items.Select(s => s.Seq));
    }

    [SkippableFact]
    public async Task TheLastRunColumns_FollowTheNewestRunOfAFlow()
    {
        var f = Flow();
        await Store.InsertFlowAsync(f);
        Assert.Null((await Store.GetFlowAsync(f.Id))?.LastRun);
        var old = Run(f.Id, r => r with { CreatedAt = At(1) });
        var newer = Run(f.Id, r => r with { CreatedAt = At(5) });
        await Store.InsertRunAsync(newer);
        await Store.InsertRunAsync(old);
        Assert.Equal(new FlowLastRun(newer.Id, "queued", At(5)), (await Store.ListFlowsAsync(new FlowListQuery { Paging = Paging() })).Items[0].LastRun);
    }

    [SkippableFact]
    public async Task RunStats_GroupsByFlowNameStatusAndBucket_CountsTheActiveOnesWhateverTheirAge_AndCutsTheSample()
    {
        var a = Flow(x => x with { Name = "a", Enabled = true });
        var b = Flow(x => x with { Name = "b" });
        await Store.InsertFlowAsync(a);
        await Store.InsertFlowAsync(b);
        FlowRunRecord R(string flow, string name, string status, string created, string? started = null, string? completed = null, string? waitSince = null) =>
            Run(flow, r => r with { FlowName = name, Status = status, CreatedAt = created, StartedAt = started, CompletedAt = completed, WaitSince = waitSince });
        var runs = new[]
        {
            R(a.Id, "a", "completed", "2026-12-26T10:00:10.000Z", "2026-12-26T10:00:11.000Z", "2026-12-26T10:00:12.000Z"),
            R(a.Id, "a", "completed", "2026-12-26T10:00:50.000Z", "2026-12-26T10:00:51.000Z", "2026-12-26T10:00:54.000Z"),
            R(a.Id, "a-old", "failed", "2026-12-26T10:01:00.000Z", completed: "2026-12-26T10:01:05.000Z"),
            R(b.Id, "b", "timed_out", "2026-12-26T10:59:59.999Z", "2026-12-26T10:59:59.999Z", "2026-12-26T11:00:00.500Z"),
            R(b.Id, "b", "completed", "2026-12-26T09:59:59.999Z", "2026-12-26T10:00:00.000Z", "2026-12-26T10:00:01.000Z"),
            R(a.Id, "a", "waiting", "2026-11-01T00:00:00.000Z", waitSince: "2026-11-02T00:00:00.000Z"),
            R(b.Id, "b", "running", "2026-12-26T10:30:00.000Z"),
            R(b.Id, "b", "queued", "2026-12-26T10:31:00.000Z"),
        };
        await Store.InsertRunsAsync(runs);
        var rows = await Store.RunStatsAsync(new FlowStatsQuery("2026-12-26T10:00:00.000Z", "2026-12-26T11:00:00.000Z", 60, 2));
        Assert.Equal((2, 1), (rows.FlowsTotal, rows.FlowsEnabled));
        Assert.Equal(new FlowStatsNow(1, 1, 1, "2026-11-02T00:00:00.000Z"), rows.Now);
        Assert.Equal(
            ["a|a|completed|2|2026-12-26T10:00:50.000Z|2026-12-26T10:00:54.000Z", "a|a-old|failed|1|2026-12-26T10:01:00.000Z|2026-12-26T10:01:05.000Z", "b|b|queued|1|2026-12-26T10:31:00.000Z|2026-12-26T10:31:00.000Z",
             "b|b|running|1|2026-12-26T10:30:00.000Z|2026-12-26T10:30:00.000Z", "b|b|timed_out|1|2026-12-26T10:59:59.999Z|2026-12-26T11:00:00.500Z"],
            rows.ByFlow.OrderBy(g => g.FlowId == a.Id ? 0 : 1).ThenBy(g => g.FlowName, StringComparer.Ordinal).ThenBy(g => g.Status, StringComparer.Ordinal).Select(g => $"{(g.FlowId == a.Id ? "a" : "b")}|{g.FlowName}|{g.Status}|{g.Runs}|{g.LastCreatedAt}|{g.LastDoneAt}"));
        Assert.Equal(
            ["2026-12-26T10:00:00.000Z|completed|2", "2026-12-26T10:01:00.000Z|failed|1", "2026-12-26T10:30:00.000Z|running|1", "2026-12-26T10:31:00.000Z|queued|1", "2026-12-26T10:59:00.000Z|timed_out|1"],
            rows.ByBucket.OrderBy(g => g.At, StringComparer.Ordinal).Select(g => $"{g.At}|{g.Status}|{g.Runs}"));
        // The finished runs that have both times, the most recently completed first, cut at the limit (the failed run never started: out)
        Assert.Equal(["2026-12-26T11:00:00.500Z", "2026-12-26T10:00:54.000Z"], rows.Sample.Select(s => s.CompletedAt));
        var hours = await Store.RunStatsAsync(new FlowStatsQuery("2026-12-26T10:00:00.000Z", "2026-12-26T11:00:00.000Z", 3600, 10));
        Assert.Equal(["2026-12-26T10:00:00.000Z|completed|2", "2026-12-26T10:00:00.000Z|failed|1", "2026-12-26T10:00:00.000Z|queued|1", "2026-12-26T10:00:00.000Z|running|1", "2026-12-26T10:00:00.000Z|timed_out|1"],
            hours.ByBucket.OrderBy(g => g.Status, StringComparer.Ordinal).Select(g => $"{g.At}|{g.Status}|{g.Runs}"));
        Assert.Equal(3, hours.Sample.Count);
    }

    [SkippableFact]
    public async Task LastFailureCodes_IsTheCodeOfTheLatestFailureByWhenItEnded_ThenTheLargerId_NullWithoutOne_AbsentWithoutAFailure()
    {
        var a = Flow();
        var b = Flow();
        var c = Flow();
        await Store.InsertFlowAsync(a);
        await Store.InsertFlowAsync(b);
        await Store.InsertFlowAsync(c);
        FlowRunRecord F(string flow, string id, string status, string created, string? completed, string? code) =>
            Run(flow, r => r with { Id = id, Status = status, CreatedAt = created, CompletedAt = completed, Error = code == null ? null : new JsonObject { ["code"] = code, ["message"] = "m" } });
        await Store.InsertRunsAsync(
        [
            F(a.Id, "ra1", "failed", "2026-12-26T10:00:00.000Z", "2026-12-26T10:05:00.000Z", "early"),
            F(a.Id, "ra2", "timed_out", "2026-12-26T10:01:00.000Z", "2026-12-26T10:09:00.000Z", "late"),
            F(a.Id, "ra3", "failed", "2026-12-26T10:02:00.000Z", "2026-12-26T10:07:00.000Z", "middle"),
            F(a.Id, "ra4", "failed", "2026-12-25T10:02:00.000Z", "2026-12-26T10:30:00.000Z", "out-of-range"),
            F(b.Id, "rb1", "failed", "2026-12-26T10:00:00.000Z", "2026-12-26T10:05:00.000Z", "x"),
            F(b.Id, "rb2", "failed", "2026-12-26T10:00:00.000Z", "2026-12-26T10:05:00.000Z", null),
            F(c.Id, "rc1", "completed", "2026-12-26T10:00:00.000Z", "2026-12-26T10:05:00.000Z", null),
        ]);
        var codes = await Store.LastFailureCodesAsync([a.Id, b.Id, c.Id], "2026-12-26T10:00:00.000Z", "2026-12-26T11:00:00.000Z");
        Assert.Equal("late", codes[a.Id]);
        Assert.Null(codes[b.Id]);
        Assert.True(codes.ContainsKey(b.Id));
        Assert.False(codes.ContainsKey(c.Id));
        Assert.Empty(await Store.LastFailureCodesAsync([], "2026-12-26T10:00:00.000Z", "2026-12-26T11:00:00.000Z"));
    }

    [SkippableFact]
    public async Task ListRuns_FiltersByFlowStatusAndDates_Pages_NewestFirst_AndCarriesNoDocuments()
    {
        var a = Flow(x => x with { Name = "a" });
        var b = Flow(x => x with { Name = "b" });
        await Store.InsertFlowAsync(a);
        await Store.InsertFlowAsync(b);
        var runs = new[]
        {
            Run(a.Id, r => r with { CreatedAt = At(1), Status = "completed", CompletedAt = At(2), Output = Obj("""{"big":true}""") }),
            Run(a.Id, r => r with { CreatedAt = At(10), Status = "failed", CompletedAt = At(11), Error = Obj("""{"code":"step_error","message":"boom","nodeId":"x"}""") }),
            Run(a.Id, r => r with { CreatedAt = At(20) }),
            Run(b.Id, r => r with { CreatedAt = At(30), Status = "completed", CompletedAt = At(31) }),
        };
        await Store.InsertRunsAsync(runs);
        async Task<List<string>> Ids(FlowRunQuery q) => (await Store.ListRunsAsync(q with { Paging = Paging() })).Items.Select(r => r.Id).ToList();
        var none = new FlowRunQuery();
        Assert.Equal([runs[3].Id, runs[2].Id, runs[1].Id, runs[0].Id], await Ids(none));
        Assert.Equal([runs[2].Id, runs[1].Id, runs[0].Id], await Ids(none with { FlowId = a.Id }));
        Assert.Equal([runs[3].Id, runs[0].Id], await Ids(none with { Status = ["completed"] }));
        Assert.Equal([runs[2].Id, runs[1].Id], await Ids(none with { Status = ["failed", "queued"] }));
        Assert.Equal([runs[2].Id, runs[1].Id], await Ids(none with { From = At(10), To = At(30) }));
        var page = await Store.ListRunsAsync(new FlowRunQuery { Paging = Paging(2, 3) });
        Assert.Equal(4, page.Total);
        Assert.Equal([runs[0].Id], page.Items.Select(r => r.Id));
        var row = (await Store.ListRunsAsync(new FlowRunQuery { FlowId = a.Id, Status = ["failed"], Paging = Paging() })).Items[0];
        SameJson(Obj("""{"code":"step_error","message":"boom","nodeId":"x"}"""), row.Error);
        Assert.False(row is FlowRunRecord);
    }

    [SkippableFact]
    public async Task RequestCancel_SetsTheFlagOnAnUnfinishedRun_AndIsFalseForAFinishedOrUnknownOne()
    {
        var f = Flow();
        await Store.InsertFlowAsync(f);
        var queued = Run(f.Id);
        var finished = Run(f.Id, r => r with { Status = "completed", CompletedAt = At(3) });
        await Store.InsertRunsAsync([queued, finished]);
        Assert.True(await Store.RequestCancelAsync(queued.Id));
        Assert.True((await Store.GetRunAsync(queued.Id))?.CancelRequested);
        Assert.False(await Store.RequestCancelAsync(finished.Id));
        Assert.False((await Store.GetRunAsync(finished.Id))?.CancelRequested);
        Assert.False(await Store.RequestCancelAsync("nope"));
    }

    [SkippableFact]
    public async Task SaveRun_NeverOverwritesACancelRequestedMeanwhile_AndIsCancelRequestedReadsIt()
    {
        var (_, r, mine) = await ClaimedRunAsync();
        Assert.False(await Store.IsCancelRequestedAsync(r.Id));
        await Store.RequestCancelAsync(r.Id);
        Assert.True(await Store.IsCancelRequestedAsync(r.Id));
        var state = (JsonObject)mine.State.DeepClone();
        state["stepCount"] = 3;
        Assert.True(await Store.SaveRunAsync(mine with { CancelRequested = false, State = state }, "mine"));
        Assert.True(await Store.IsCancelRequestedAsync(r.Id));
        Assert.Equal(3, (int)(await Store.GetRunAsync(r.Id))!.State["stepCount"]!);
        Assert.False(await Store.IsCancelRequestedAsync("nope"));
    }

    [SkippableFact]
    public async Task CloseTasksOfRun_AnswersOnlyTheTasksItClosed_ATaskAlreadyCompletedIsNotReportedAsCancelled()
    {
        var f = Flow();
        await Store.InsertFlowAsync(f);
        var r = Run(f.Id);
        await Store.InsertRunAsync(r);
        FlowTaskRecord Task(string node, string id) => new()
        {
            Id = id, RunId = r.Id, FlowId = f.Id, FlowName = f.Name, NodeId = node, Visit = 1, Title = node, Status = FlowTaskStatuses.Open, Actors = new FlowActors { Users = ["ann"] }, CreatedAt = At(3),
        };
        var done = Task("a", Uid("t"));
        var open = Task("b", Uid("t"));
        Assert.True(await Store.InsertTaskAsync(done));
        Assert.True(await Store.InsertTaskAsync(open));
        Assert.True(await Store.CloseTaskAsync(done.Id, FlowTaskStatuses.Expired, At(5)));
        var closed = await Store.CloseTasksOfRunAsync(r.Id, At(6));
        Assert.Equal([open.Id], closed.Select(t => t.Id));
        Assert.Equal(FlowTaskStatuses.Expired, (await Store.GetTaskAsync(done.Id))?.Status);
        Assert.Empty(await Store.CloseTasksOfRunAsync(r.Id, At(7)));
    }

    [SkippableFact]
    public async Task ARunSavedAsWaitingWhileACancelWasRequestedOnItsRow_IsDueAtOnce_ForTheClaimQueryAndTheConditionalUpdate()
    {
        var (_, r, mine) = await ClaimedRunAsync();
        // The cancel lands while the step still runs (the run is `running`, so its WakeAt stays), then the step parks with no deadline
        Assert.True(await Store.RequestCancelAsync(r.Id));
        Assert.True(await Store.SaveRunAsync(mine with { Status = "waiting", WakeAt = FlowEngine.NoDeadline, ClaimToken = null, LeaseUntil = null }, "mine"));
        Assert.Equal("1970-01-01T00:00:00.000Z", (await Store.GetRunAsync(r.Id))?.WakeAt);
        var claimed = await Store.ClaimRunsAsync(At(10), 10, Claim("t2"), Unlimited);
        Assert.Equal([r.Id], claimed.Select(x => x.Id));
        Assert.True(claimed[0].CancelRequested);
    }

    [SkippableFact]
    public async Task SignalRun_DeliversAResultToARunParkedForASignal_Once_AndMakesItDue()
    {
        var f = Flow();
        await Store.InsertFlowAsync(f);
        FlowRunRecord Parked(string id, bool signal) => Run(f.Id, r => r with
        {
            Id = id, Status = FlowRunStatuses.Waiting, WakeAt = "9999-12-31T23:59:59.999Z",
            State = Obj("{\"tokens\":[{\"id\":\"t\",\"nodeId\":\"ask\",\"visit\":2,\"attempt\":1,\"wait\":true" + (signal ? ",\"signal\":true" : "") + "}],\"vars\":{},\"steps\":{},\"visits\":{\"ask\":2},\"stepCount\":1}"),
        });
        await Store.InsertRunAsync(Parked("r1", true));
        await Store.InsertRunAsync(Parked("r2", false));
        await Store.InsertRunAsync(Run(f.Id, r => r with { Id = "r3" }));
        var yes = new Qodalis.Server.Abstractions.Flows.FlowSignalResult("yes");
        Assert.Equal(FlowSignalOutcome.NotWaiting, await Store.SignalRunAsync("r1", "ask", 1, yes, At(50)));
        Assert.Equal(FlowSignalOutcome.NotWaiting, await Store.SignalRunAsync("r1", "x", 2, yes, At(50)));
        Assert.Equal(FlowSignalOutcome.NotWaiting, await Store.SignalRunAsync("r2", "ask", 2, yes, At(50)));
        Assert.Equal(FlowSignalOutcome.NotWaiting, await Store.SignalRunAsync("r3", "ask", 2, yes, At(50)));
        Assert.Equal(FlowSignalOutcome.NotWaiting, await Store.SignalRunAsync("nope", "ask", 2, yes, At(50)));
        Assert.Equal(FlowSignalOutcome.Delivered, await Store.SignalRunAsync("r1", "ask", 2, new Qodalis.Server.Abstractions.Flows.FlowSignalResult("yes", Obj("{\"a\":1}")), At(50)));
        Assert.Equal(FlowSignalOutcome.NotWaiting, await Store.SignalRunAsync("r1", "ask", 2, new Qodalis.Server.Abstractions.Flows.FlowSignalResult("no"), At(60)));
        var read = (await Store.GetRunAsync("r1"))!;
        Assert.Equal("waiting", read.Status);
        Assert.Equal(At(50), read.WakeAt);
        SameJson(Obj("{\"port\":\"yes\",\"output\":{\"a\":1}}"), ((JsonArray)read.State["tokens"]!)[0]!["result"]);
    }

    [SkippableFact]
    public async Task SignalRun_KeepsASignalForAStepThatIsStillExecuting_SaveRunHandsItOverAsTheRunParks_OrDropsItWithAFinishedRun()
    {
        var f = Flow();
        await Store.InsertFlowAsync(f);
        FlowRunRecord Running(string id) => Run(f.Id, r => r with
        {
            Id = id, Status = FlowRunStatuses.Running, ClaimToken = "c-" + id, LeaseUntil = At(100),
            State = Obj("{\"tokens\":[{\"id\":\"t\",\"nodeId\":\"ask\",\"visit\":1,\"attempt\":1}],\"vars\":{},\"steps\":{},\"visits\":{\"ask\":1},\"stepCount\":1}"),
        });
        await Store.InsertRunAsync(Running("k1"));
        await Store.InsertRunAsync(Running("k2"));
        var approve = new Qodalis.Server.Abstractions.Flows.FlowSignalResult("approve", Obj("{\"by\":\"ann\"}"));
        // the token is on the step but not parked: kept, once per visit; another node or visit is not kept
        Assert.Equal(FlowSignalOutcome.Recorded, await Store.SignalRunAsync("k1", "ask", 1, approve, At(50)));
        Assert.Equal(FlowSignalOutcome.Recorded, await Store.SignalRunAsync("k1", "ask", 1, new Qodalis.Server.Abstractions.Flows.FlowSignalResult("reject"), At(51)));
        Assert.Equal(FlowSignalOutcome.NotWaiting, await Store.SignalRunAsync("k1", "other", 1, approve, At(50)));
        Assert.Equal(FlowSignalOutcome.NotWaiting, await Store.SignalRunAsync("k1", "ask", 2, approve, At(50)));
        Assert.Equal("running", (await Store.GetRunAsync("k1"))!.Status);
        // the park: the kept signal (the first one) is in the token and the run is due at once
        var read = (await Store.GetRunAsync("k1"))!;
        var parkedState = Obj("{\"tokens\":[{\"id\":\"t\",\"nodeId\":\"ask\",\"visit\":1,\"attempt\":1,\"wait\":true,\"signal\":true}],\"vars\":{},\"steps\":{},\"visits\":{\"ask\":1},\"stepCount\":1}");
        Assert.True(await Store.SaveRunAsync(read with { Status = FlowRunStatuses.Waiting, WakeAt = "9999-12-31T23:59:59.999Z", ClaimToken = null, LeaseUntil = null, State = parkedState }, "c-k1"));
        var after = (await Store.GetRunAsync("k1"))!;
        Assert.Equal("waiting", after.Status);
        SameJson(Obj("{\"port\":\"approve\",\"output\":{\"by\":\"ann\"}}"), ((JsonArray)after.State["tokens"]!)[0]!["result"]);
        Assert.True(string.CompareOrdinal(after.WakeAt, At(1)) < 0);
        // taken once: a second signal finds the token with its result
        Assert.Equal(FlowSignalOutcome.NotWaiting, await Store.SignalRunAsync("k1", "ask", 1, new Qodalis.Server.Abstractions.Flows.FlowSignalResult("reject"), At(60)));
        // a run that ends with a kept signal drops it with the run
        Assert.Equal(FlowSignalOutcome.Recorded, await Store.SignalRunAsync("k2", "ask", 1, approve, At(50)));
        var k2 = (await Store.GetRunAsync("k2"))!;
        Assert.True(await Store.SaveRunAsync(k2 with { Status = FlowRunStatuses.Failed, ClaimToken = null, LeaseUntil = null, CompletedAt = At(70) }, "c-k2"));
        Assert.Equal(FlowSignalOutcome.NotWaiting, await Store.SignalRunAsync("k2", "ask", 1, approve, At(80)));
    }

    [SkippableFact]
    public async Task RetryRun_PutsAFailedOrTimedOutRunBackToQueuedWithANewState_AndNothingElse()
    {
        var f = Flow();
        await Store.InsertFlowAsync(f);
        var failed = Run(f.Id, r => r with
        {
            Status = "failed", StartedAt = At(2), CompletedAt = At(5), Error = Obj("""{"code":"x","message":"y"}"""), Output = Obj("""{"a":1}"""), CancelRequested = true, WakeAt = At(9), ClaimToken = "old", LeaseUntil = At(1),
        });
        var timedOut = Run(f.Id, r => r with { Status = "timed_out", CompletedAt = At(5), Error = Obj("""{"code":"run_timeout","message":"t"}""") });
        var others = new[] { "completed", "cancelled", "queued", "running", "waiting" }
            .Select(status => Run(f.Id, r => r with { Status = status, CompletedAt = status is "completed" or "cancelled" ? At(5) : null })).ToList();
        await Store.InsertRunsAsync([failed, timedOut, .. others]);
        var state = Obj("""{"tokens":[{"id":"t1","nodeId":"bad","visit":2,"attempt":1}],"vars":{"v":1},"steps":{},"visits":{"bad":2},"stepCount":4}""");
        var back = (await Store.RetryRunAsync(failed.Id, state))!;
        Assert.Equal(failed.Id, back.Id);
        Assert.Equal("queued", back.Status);
        SameJson(state, back.State);
        Assert.Null(back.Error);
        Assert.Null(back.Output);
        Assert.Null(back.StartedAt);
        Assert.Null(back.CompletedAt);
        Assert.Null(back.WakeAt);
        Assert.Null(back.ClaimToken);
        Assert.Null(back.LeaseUntil);
        Assert.False(back.CancelRequested);
        // A retried run keeps its creation time
        Assert.Equal(failed.CreatedAt, back.CreatedAt);
        Assert.Equal("queued", (await Store.RetryRunAsync(timedOut.Id, state))?.Status);
        foreach (var other in others) Assert.Null(await Store.RetryRunAsync(other.Id, state));
        Assert.Null(await Store.RetryRunAsync("nope", state));
        Assert.Equal("completed", (await Store.GetRunAsync(others[0].Id))?.Status);
        Assert.Equal("queued", (await Store.GetFlowAsync(f.Id))?.LastRun?.Status);
    }

    [SkippableFact]
    public async Task PruneRuns_RemovesFinishedRunsAndTheirStepsOlderThanTheCutoff_InBatches_AndLeavesActiveRuns()
    {
        var f = Flow();
        await Store.InsertFlowAsync(f);
        var oldRuns = Enumerable.Range(1, 5).Select(s => Run(f.Id, r => r with { CreatedAt = At(s), Status = s == 5 ? "failed" : s == 4 ? "cancelled" : "completed", CompletedAt = At(s + 1) })).ToList();
        var recent = Run(f.Id, r => r with { CreatedAt = At(100), Status = "completed", CompletedAt = At(101) });
        var active = new[] { Run(f.Id, r => r with { CreatedAt = At(1) }), Run(f.Id, r => r with { CreatedAt = At(1), Status = "waiting", WakeAt = At(999) }) };
        await Store.InsertRunsAsync([.. oldRuns, recent, .. active]);
        // Steps of the old runs go with them: write one through a claim of a throwaway run first
        var holder = Run(f.Id, r => r with { CreatedAt = At(1) });
        await Store.InsertRunAsync(holder);
        var mine = (await Store.ClaimRunsAsync(At(1000), 50, Claim("mine"), Unlimited)).Single(r => r.Id == holder.Id);
        await Store.SaveRunAsync(mine with { Status = "completed", CompletedAt = At(2), ClaimToken = null, LeaseUntil = null }, "mine", new FlowStepWrites([Step(holder.Id, 1), Step(holder.Id, 2)]));
        var removed = await Store.PruneRunsAsync(At(50), 2);
        Assert.Equal(6, removed);
        Assert.Equal(0, (await Store.ListStepsAsync(holder.Id, Paging())).Total);
        Assert.Null(await Store.GetRunAsync(oldRuns[0].Id));
        Assert.NotNull(await Store.GetRunAsync(recent.Id));
        Assert.NotNull(await Store.GetRunAsync(active[0].Id));
        Assert.NotNull(await Store.GetRunAsync(active[1].Id));
        Assert.Equal(0, await Store.PruneRunsAsync(At(50)));
    }

    [SkippableFact]
    public async Task DeleteFlow_RemovesItsVersionsRunsAndSteps_AndNoOtherFlows()
    {
        var a = Flow(x => x with { Name = "a" });
        var b = Flow(x => x with { Name = "b" });
        await Store.InsertFlowAsync(a);
        await Store.InsertFlowAsync(b);
        await Store.InsertVersionAsync(new FlowVersionRecord { FlowId = a.Id, Version = 1, Definition = Definition(), PublishedAt = At(1) });
        await Store.InsertVersionAsync(new FlowVersionRecord { FlowId = b.Id, Version = 1, Definition = Definition(), PublishedAt = At(1) });
        var ra = Run(a.Id, r => r with { DedupKey = "ka" });
        var rb = Run(b.Id, r => r with { DedupKey = "kb" });
        await Store.InsertRunsAsync([ra, rb]);
        foreach (var r in await Store.ClaimRunsAsync(At(10), 5, Claim("t"), Unlimited)) await Store.SaveRunAsync(r, "t", new FlowStepWrites([Step(r.Id, 1)]));
        await Store.DeleteFlowAsync(a.Id);
        Assert.Null(await Store.GetFlowAsync(a.Id));
        Assert.Null(await Store.GetVersionAsync(a.Id, 1));
        Assert.Null(await Store.GetRunAsync(ra.Id));
        Assert.Equal(0, (await Store.ListStepsAsync(ra.Id, Paging())).Total);
        Assert.NotNull(await Store.GetFlowAsync(b.Id));
        Assert.NotNull(await Store.GetVersionAsync(b.Id, 1));
        Assert.Equal(1, (await Store.ListStepsAsync(rb.Id, Paging())).Total);
        // The dedup key is free again
        Assert.True(await Store.InsertRunAsync(Run(b.Id, r => r with { DedupKey = "ka" })));
    }

    [SkippableFact]
    public async Task KeepsTheFilterAndTheLimitsWithTheFlow_SetFlowStateAndUpdateFlowWriteThem_ListsReadThem()
    {
        var f = Flow(x => x with { Enabled = true, PublishedVersion = 1 });
        await Store.InsertFlowAsync(f);
        await Store.SetFlowStateAsync(f.Id, new FlowStatePatch { Trigger = new FlowTrigger("trigger.event", "a:b", "data.x == 1"), Limits = new FlowLimitColumns(2, "skip", 7) }, new FlowStamp(At(5)));
        var read = (await Store.GetFlowAsync(f.Id))!;
        Assert.Equal(new FlowTrigger("trigger.event", "a:b", "data.x == 1"), read.Trigger);
        Assert.Equal(new FlowLimitColumns(2, "skip", 7), read.Limits);
        Assert.Equal(new FlowLimitColumns(2, "skip", 7), (await Store.ListTriggerFlowsAsync()).Single().Limits);
        Assert.True(await Store.UpdateFlowAsync((await Store.GetFlowAsync(f.Id))! with { Limits = new FlowLimitColumns(9, "queue", 8) }, 1));
        Assert.Equal(new FlowLimitColumns(9, "queue", 8), (await Store.ListFlowsAsync(new FlowListQuery { Paging = Paging() })).Items[0].Limits);
    }

    [SkippableFact]
    public async Task KeepsTheRunnersWithTheFlow_AsWrittenInTheStatePatch()
    {
        var f = Flow();
        await Store.InsertFlowAsync(f);
        Assert.Null((await Store.GetFlowAsync(f.Id))!.Runners);
        await Store.SetFlowStateAsync(f.Id, new FlowStatePatch { Runners = new FlowSet<FlowActors?>(new FlowActors { Groups = ["ops"] }) }, new FlowStamp(At(5)));
        Assert.Equal(["ops"], (await Store.GetFlowAsync(f.Id))!.Runners!.Groups);
        Assert.Equal(["ops"], (await Store.ListFlowsAsync(new FlowListQuery { Paging = Paging() })).Items[0].Runners!.Groups);
        await Store.SetFlowStateAsync(f.Id, new FlowStatePatch { Runners = new FlowSet<FlowActors?>(null) }, new FlowStamp(At(6)));
        Assert.Null((await Store.GetFlowAsync(f.Id))!.Runners);
        Assert.True(await Store.UpdateFlowAsync((await Store.GetFlowAsync(f.Id))! with { Runners = new FlowActors { Users = ["ann"], Permission = "flows:admin" } }, 1));
        var back = (await Store.GetFlowAsync(f.Id))!.Runners!;
        Assert.Equal(["ann"], back.Users);
        Assert.Equal("flows:admin", back.Permission);
    }

    private static FlowTaskRecord TaskOf(string id, Func<FlowTaskRecord, FlowTaskRecord>? over = null)
    {
        var task = new FlowTaskRecord
        {
            Id = id, RunId = $"run-{id}", FlowId = "f", FlowName = "refunds", NodeId = "approve", Visit = 1, Title = $"Task {id}",
            Form = new JsonArray(new JsonObject { ["name"] = "note", ["type"] = "text" }), Outcomes = new JsonArray(new JsonObject { ["name"] = "approve" }, new JsonObject { ["name"] = "reject" }),
            Actors = new FlowActors { Groups = ["finance"] }, CreatedAt = At(int.TryParse(new string(id.Where(char.IsDigit).ToArray()), out var n) ? n : 1),
        };
        return over?.Invoke(task) ?? task;
    }

    [SkippableFact]
    public async Task Tasks_InsertOncePerVisit_ListMineByActorKeysOrClaim_Count_Claim_Release_Complete_Close_Reassign_DueAndReminders()
    {
        var ann = new FlowTaskPerson("u-ann", "ann");
        var bob = new FlowTaskPerson("u-bob", "bob");
        Assert.True(await Store.InsertTaskAsync(TaskOf("t1")));
        Assert.False(await Store.InsertTaskAsync(TaskOf("t1x", t => t with { RunId = "run-t1" })));
        await Store.InsertTaskAsync(TaskOf("t2", t => t with { Actors = new FlowActors { Users = ["Ann"] } }));
        await Store.InsertTaskAsync(TaskOf("t3", t => t with { Actors = new FlowActors { Permission = "flows:admin" }, DueAt = At(10), RemindAt = At(5) }));
        await Store.InsertTaskAsync(TaskOf("t4", t => t with { Actors = new FlowActors { Groups = ["ops"] } }));
        var t1 = (await Store.GetTaskAsync("t1"))!;
        Assert.Equal(("t1", "Task t1", "refunds", FlowTaskStatuses.Open, null), (t1.Id, t1.Title, t1.FlowName, t1.Status, t1.ClaimedBy));
        Assert.Equal(["finance"], t1.Actors.Groups);
        Assert.Equal("""[{"name":"note","type":"text"}]""", t1.Form.ToJsonString());
        Assert.Equal("t2", (await Store.GetTaskByVisitAsync("run-t2", "approve", 1))!.Id);
        FlowTaskMine Mine(string userId, params (string Kind, string Value)[] keys) => new(userId, [.. keys.Select(k => new FlowActorKey(k.Kind, k.Value))]);
        var mine = Mine(ann.Id, ("group", "finance"), ("user", "ann"), ("permission", "flows:admin"));
        Task<FlowPage<FlowTaskRecord>> List(FlowTaskQuery q) => Store.ListTasksAsync(q);
        FlowTaskQuery Q(FlowTaskMine? m = null, string? flow = null, string? run = null, string[]? status = null, int page = 1, int size = 20) => new() { Mine = m, Flow = flow, Run = run, Status = status, Paging = Paging(page, size) };
        Assert.Equal(["t3", "t2", "t1"], (await List(Q(mine))).Items.Select(t => t.Id));
        Assert.Equal(4, (await List(Q())).Total);
        Assert.Equal(["t3", "t2"], (await List(Q(mine, "refunds", status: ["open"], size: 2))).Items.Select(t => t.Id));
        Assert.Equal(0, (await List(Q(flow: "other"))).Total);
        // by run: only that run's tasks, and the total follows
        var byRun = await List(Q(run: "run-t2"));
        Assert.Equal(["t2"], byRun.Items.Select(t => t.Id));
        Assert.Equal(1, byRun.Total);
        Assert.Equal(1, (await List(Q(mine, run: "run-t2", status: ["open"]))).Total);
        Assert.Equal(0, (await List(Q(mine, run: "run-t4"))).Total);
        Assert.Equal(0, (await List(Q(run: "nope"))).Total);
        Assert.Equal(new FlowTaskCounts(3, 0), await Store.CountTasksAsync(mine));
        Assert.Equal(["flows:admin"], (await Store.OpenTaskPermissionsAsync()).Order());
        Assert.True(await Store.ClaimTaskAsync("t1", ann, At(20)));
        Assert.False(await Store.ClaimTaskAsync("t1", bob, At(21)));
        Assert.True(await Store.ClaimTaskAsync("t1", ann, At(22)));
        Assert.Equal(ann, (await Store.GetTaskAsync("t1"))!.ClaimedBy);
        Assert.Equal(new FlowTaskCounts(3, 1), await Store.CountTasksAsync(mine));
        // a claim shows the task to its claimer even when the actors no longer match
        Assert.Equal(0, (await List(Q(Mine(bob.Id)))).Total);
        Assert.False(await Store.ReleaseTaskAsync("t1", bob.Id));
        Assert.True(await Store.ReleaseTaskAsync("t1", ann.Id));
        Assert.False(await Store.ReleaseTaskAsync("t1", null));
        await Store.ClaimTaskAsync("t1", ann, At(23));
        Assert.False(await Store.CompleteTaskAsync("t1", bob, new FlowTaskAnswer("approve", null, null), At(24)));
        Assert.True(await Store.CompleteTaskAsync("t1", ann, new FlowTaskAnswer("approve", new JsonObject { ["note"] = "ok" }, "fine"), At(25)));
        Assert.False(await Store.CompleteTaskAsync("t1", ann, new FlowTaskAnswer("reject", null, null), At(26)));
        var done = (await Store.GetTaskAsync("t1"))!;
        Assert.Equal((FlowTaskStatuses.Completed, "approve", "fine", ann, At(25)), (done.Status, done.Outcome, done.Comment, done.CompletedBy, done.CompletedAt));
        Assert.Equal("""{"note":"ok"}""", done.Values!.ToJsonString());
        Assert.Equal(new FlowTaskCounts(2, 0), await Store.CountTasksAsync(mine));
        Assert.True(await Store.ReassignTaskAsync("t4", new FlowActors { Users = ["bob"] }));
        Assert.Equal(["t4"], (await List(Q(Mine(bob.Id, ("user", "bob"))))).Items.Select(t => t.Id));
        Assert.Equal(0, (await List(Q(Mine(ann.Id, ("group", "ops")), status: ["open"]))).Total);
        Assert.Empty(await Store.DueTasksAsync(At(9), 10));
        Assert.Equal(["t3"], (await Store.DueTasksAsync(At(10), 10)).Select(t => t.Id));
        Assert.Equal(["t3"], (await Store.RemindableTasksAsync(At(6), 10)).Select(t => t.Id));
        await Store.ClearRemindAsync("t3");
        Assert.Empty(await Store.RemindableTasksAsync(At(6), 10));
        Assert.True(await Store.CloseTaskAsync("t3", FlowTaskStatuses.Expired, At(11)));
        Assert.False(await Store.CloseTaskAsync("t3", FlowTaskStatuses.Cancelled, At(12)));
        Assert.Equal(FlowTaskStatuses.Expired, (await Store.GetTaskAsync("t3"))!.Status);
        Assert.Equal([("t2", FlowTaskStatuses.Cancelled)], (await Store.CloseTasksOfRunAsync("run-t2", At(30))).Select(t => (t.Id, t.Status)));
        Assert.Empty(await Store.CloseTasksOfRunAsync("run-t2", At(31)));
        Assert.False(await Store.ReassignTaskAsync("t2", new FlowActors { Users = ["x"] }));
    }

    [SkippableFact]
    public async Task ReadsAtATime_AnOpenTaskPastItsDueTimeIsNotOpen_IsExpiredInTheMapping_AndNothingIsWritten()
    {
        await Store.InsertTaskAsync(TaskOf("t1", t => t with { Actors = new FlowActors { Users = ["ann"] }, DueAt = At(10) }));
        await Store.InsertTaskAsync(TaskOf("t2", t => t with { Actors = new FlowActors { Users = ["ann"] }, DueAt = At(50) }));
        await Store.InsertTaskAsync(TaskOf("t3", t => t with { Actors = new FlowActors { Users = ["ann"] } }));
        await Store.InsertTaskAsync(TaskOf("t4", t => t with { Actors = new FlowActors { Users = ["ann"] }, Status = FlowTaskStatuses.Expired, DueAt = At(5) }));
        await Store.InsertTaskAsync(TaskOf("t5", t => t with { Actors = new FlowActors { Users = ["ann"] }, Status = FlowTaskStatuses.Cancelled }));
        var mine = new FlowTaskMine("u-ann", [new FlowActorKey("user", "ann")]);
        async Task<List<string>> Ids(string[] status, string? now) =>
            [.. (await Store.ListTasksAsync(new FlowTaskQuery { Mine = mine, Status = status, Now = now, Paging = Paging() })).Items.Select(t => $"{t.Id}:{t.Status}").Order()];
        // at 20: t1 is past due (the stored row is still open), t2 and t3 are open
        Assert.Equal(["t2:open", "t3:open"], await Ids(["open"], At(20)));
        Assert.Equal(["t1:expired", "t4:expired"], await Ids(["expired"], At(20)));
        Assert.Equal(["t1:expired", "t2:open", "t3:open", "t4:expired"], await Ids(["open", "expired"], At(20)));
        Assert.Equal(["t5:cancelled"], await Ids(["cancelled"], At(20)));
        Assert.Equal(2, (await Store.ListTasksAsync(new FlowTaskQuery { Mine = mine, Status = ["open"], Now = At(20), Paging = Paging() })).Total);
        Assert.Equal(new FlowTaskCounts(2, 0), await Store.CountTasksAsync(mine, At(20)));
        Assert.Equal(new FlowTaskCounts(1, 0), await Store.CountTasksAsync(mine, At(60)));
        Assert.Equal(new FlowTaskCounts(3, 0), await Store.CountTasksAsync(mine));
        // without a time the stored status is what a list shows
        Assert.Equal(["t1:open", "t2:open", "t3:open"], await Ids(["open"], null));
        Assert.Equal(FlowTaskStatuses.Open, (await Store.GetTaskAsync("t1"))!.Status);
    }

    [SkippableFact]
    public async Task SurvivesDocumentsOfEveryShape_UnicodeNestedLarge()
    {
        var draft = Obj("""{"schema":1,"nodes":[{"id":"trigger","type":"trigger.manual","config":{"text":"a \"quoted\" \\ back\nslash","list":[1,{"z":null}]}}],"edges":[]}""");
        var f = Flow(x => x with { Title = "Ünïcode ✓ 日本語", Draft = draft });
        await Store.InsertFlowAsync(f);
        SameFlow(f, await Store.GetFlowAsync(f.Id));
        var big = new JsonObject { ["text"] = new string('x', 300_000) };
        var r = Run(f.Id, x => x with { Input = big.DeepClone(), Trigger = new JsonObject { ["kind"] = "event", ["data"] = big.DeepClone() } });
        await Store.InsertRunAsync(r);
        SameJson(big, (await Store.GetRunAsync(r.Id))?.Input);
    }

    // ------------------------------------------------------------------ 23.1 why a run waits; 23.2 the trace of a step

    [SkippableFact]
    public async Task TheWaitColumns_AreSavedWithThePark_ComeBackOnTheRow_AndAreClearedByTheClaim()
    {
        var f = Flow();
        await Store.InsertFlowAsync(f);
        var run = Run(f.Id, r => r with { Status = "running", ClaimToken = "tok", LeaseUntil = At(900), CreatedAt = At(1) });
        await Store.InsertRunAsync(run);
        Assert.True(await Store.SaveRunAsync(run with
        {
            Status = "waiting", WakeAt = At(500), ClaimToken = null, LeaseUntil = null, Debug = true,
            WaitKind = "task", WaitNodeId = "review", WaitSince = At(10), WaitRef = "task-1", WaitDetail = "Finance reviews: groups finance", WaitData = new JsonObject { ["title"] = "Finance reviews" },
        }, "tok"));
        var row = (await Store.ListRunsAsync(new FlowRunQuery { Paging = Paging() })).Items.Single();
        Assert.Equal(("task", "review", At(10), "task-1", "Finance reviews: groups finance", true, At(500)), (row.WaitKind, row.WaitNodeId, row.WaitSince, row.WaitRef, row.WaitDetail, row.Debug, row.WakeAt));
        Assert.Equal("""{"title":"Finance reviews"}""", row.WaitData!.ToJsonString());
        var read = (await Store.GetRunAsync(run.Id))!;
        Assert.Equal(("task", "review", "task-1"), (read.WaitKind, read.WaitNodeId, read.WaitRef));
        var claimed = (await Store.ClaimRunsAsync(At(600), 10, Claim(), Unlimited)).Single();
        Assert.Equal((null, null, null, null, null), (claimed.WaitKind, claimed.WaitNodeId, claimed.WaitSince, claimed.WaitRef, claimed.WaitDetail));
        Assert.Null(claimed.WaitData);
        Assert.True(claimed.Debug);
        var after = (await Store.ListRunsAsync(new FlowRunQuery { Paging = Paging() })).Items.Single();
        Assert.Null(after.WaitKind);
    }

    [SkippableFact]
    public async Task TheRunsList_FiltersByWaitKind_WaitingSince_Debug_AndSortsByWaiting_QueueAndWorkerFromTheQueuedRuns()
    {
        var f = Flow();
        await Store.InsertFlowAsync(f);
        FlowRunRecord Waiting(string kind, int since, bool debug = false) => Run(f.Id, r => r with { Status = "waiting", WakeAt = At(9000), CreatedAt = At(since), WaitKind = kind, WaitNodeId = "n", WaitSince = At(since), Debug = debug });
        var timer = Waiting("timer", 10);
        var task = Waiting("task", 20, debug: true);
        var event_ = Waiting("event", 30);
        var queued = Run(f.Id, r => r with { Status = "queued", CreatedAt = At(5) });
        await Store.InsertRunsAsync([timer, task, event_, queued]);
        async Task<List<string>> Ids(FlowRunQuery q) => [.. (await Store.ListRunsAsync(q with { Paging = Paging() })).Items.Select(r => r.Id)];
        Assert.Equal([event_.Id, task.Id], await Ids(new FlowRunQuery { WaitingFor = ["task", "event"] }));
        Assert.Equal([task.Id], await Ids(new FlowRunQuery { WaitingFor = ["task", "event"], Debug = true }));
        Assert.Equal([event_.Id, timer.Id, queued.Id], await Ids(new FlowRunQuery { Debug = false }));
        // waiting since 20 or before
        Assert.Equal([task.Id, timer.Id], await Ids(new FlowRunQuery { WaitingBefore = At(20) }));
        // the longest-waiting first (a run that waits for nothing last)
        Assert.Equal([timer.Id, task.Id, event_.Id, queued.Id], await Ids(new FlowRunQuery { Sort = "waiting" }));
        // the flow has room: its queued run waits for a worker (once older than WorkerBefore), never for the queue
        Assert.Equal([queued.Id], await Ids(new FlowRunQuery { WaitingFor = ["worker"], WorkerBefore = At(100) }));
        Assert.Empty(await Ids(new FlowRunQuery { WaitingFor = ["worker"], WorkerBefore = At(1) }));
        Assert.Empty(await Ids(new FlowRunQuery { WaitingFor = ["queue"] }));
        // the total is the filtered one
        Assert.Equal(2, (await Store.ListRunsAsync(new FlowRunQuery { WaitingFor = ["task", "event"], Paging = Paging(1, 1) })).Total);
        // a flow at its limit: its queued run waits for the queue
        var full = Flow(x => x with { Limits = new FlowLimitColumns(1, "queue", 1000) });
        await Store.InsertFlowAsync(full);
        var busy = Run(full.Id, r => r with { Status = "running", ClaimToken = "x", LeaseUntil = At(900), CreatedAt = At(40) });
        var stuck = Run(full.Id, r => r with { Status = "queued", CreatedAt = At(41) });
        await Store.InsertRunsAsync([busy, stuck]);
        Assert.Equal([stuck.Id], await Ids(new FlowRunQuery { WaitingFor = ["queue"] }));
        Assert.DoesNotContain(stuck.Id, await Ids(new FlowRunQuery { WaitingFor = ["worker"], WorkerBefore = At(1000) }));
    }

    [SkippableFact]
    public async Task TheTraceOfAStep_IsSavedWithItsRow_AndReadBack()
    {
        var f = Flow();
        await Store.InsertFlowAsync(f);
        var run = Run(f.Id, r => r with { Status = "running", ClaimToken = "tok", LeaseUntil = At(900), Debug = true });
        await Store.InsertRunAsync(run);
        var trace = new JsonObject { ["evaluations"] = new JsonArray(new JsonObject { ["path"] = "url", ["source"] = "{{ a }}", ["value"] = 1 }), ["mocked"] = false, ["events"] = new JsonArray() };
        var step = new FlowRunStepRecord { RunId = run.Id, Seq = 1, NodeId = "n", Type = "control.set", Status = "completed", Visit = 1, Attempt = 1, StartedAt = At(1), Trace = trace };
        Assert.True(await Store.SaveRunAsync(run, "tok", new FlowStepWrites([step], [])));
        var read = (await Store.ListStepsAsync(run.Id, Paging())).Items.Single();
        Assert.Equal(trace.ToJsonString(), read.Trace!.ToJsonString());
        Assert.True(await Store.SaveRunAsync(run, "tok", new FlowStepWrites([], [step with { Trace = new JsonObject { ["mocked"] = true } }])));
        Assert.True((bool)(await Store.ListStepsAsync(run.Id, Paging())).Items.Single().Trace!["mocked"]!);
        var plain = new FlowRunStepRecord { RunId = run.Id, Seq = 2, NodeId = "m", Type = "control.set", Status = "completed", Visit = 1, Attempt = 1, StartedAt = At(2) };
        Assert.True(await Store.SaveRunAsync(run, "tok", new FlowStepWrites([plain], [])));
        Assert.Null((await Store.ListStepsAsync(run.Id, Paging())).Items.Single(s => s.Seq == 2).Trace);
    }

    // ------------------------------------------------------------------ the last trigger error is kept with the flow

    [SkippableFact]
    public async Task TheLastTriggerError_IsWrittenOnceAMinuteJudgedByTheStoredAt_ClearedAndAWriteIsNoEdit()
    {
        var f = Flow(x => x with { Enabled = true, PublishedVersion = 1, HasDraftChanges = false });
        await Store.InsertFlowAsync(f);
        var before = (await Store.GetFlowAsync(f.Id))!;
        Assert.Null(before.LastTriggerError);
        var minute = TimeSpan.FromSeconds(60);
        Assert.True(await Store.RecordTriggerErrorAsync(f.Id, new FlowTriggerError("one", "2026-12-28T10:00:00.000Z", "forbidden"), minute));
        // within the minute: nothing is written, whatever the message
        Assert.False(await Store.RecordTriggerErrorAsync(f.Id, new FlowTriggerError("two", "2026-12-28T10:00:30.000Z", "not_member"), minute));
        Assert.Equal(new FlowTriggerError("one", "2026-12-28T10:00:00.000Z", "forbidden"), (await Store.GetFlowAsync(f.Id))!.LastTriggerError);
        // a minute later: written again (no code this time)
        Assert.True(await Store.RecordTriggerErrorAsync(f.Id, new FlowTriggerError("two", "2026-12-28T10:01:00.000Z"), minute));
        var after = (await Store.GetFlowAsync(f.Id))!;
        Assert.Equal(new FlowTriggerError("two", "2026-12-28T10:01:00.000Z"), after.LastTriggerError);
        // no edit: the stamp, the revision, the published version and the draft are as they were
        Assert.Equal((before.UpdatedAt, before.UpdatedBy, before.DraftRevision, before.PublishedVersion, before.HasDraftChanges), (after.UpdatedAt, after.UpdatedBy, after.DraftRevision, after.PublishedVersion, after.HasDraftChanges));
        Assert.True(JsonNode.DeepEquals(before.Draft, after.Draft));
        // lists carry it, the trigger index rows say it
        Assert.Equal("two", (await Store.ListFlowsAsync(new FlowListQuery { Paging = Paging() })).Items.Single(x => x.Id == f.Id).LastTriggerError!.Message);
        Assert.True((await Store.ListTriggerFlowsAsync()).Single(x => x.Id == f.Id).HasTriggerError);
        // saving the draft keeps it
        // (the record the caller saves does not carry it: a copy read before the error was written)
        Assert.True(await Store.UpdateFlowAsync(after with { Title = "Renamed", LastTriggerError = null }, after.DraftRevision));
        Assert.Equal("two", (await Store.GetFlowAsync(f.Id))!.LastTriggerError!.Message);
        // clear: how many had one
        Assert.Equal(1, await Store.ClearTriggerErrorAsync([f.Id, "nobody"]));
        Assert.Equal(0, await Store.ClearTriggerErrorAsync([f.Id]));
        Assert.Null((await Store.GetFlowAsync(f.Id))!.LastTriggerError);
        Assert.False((await Store.ListTriggerFlowsAsync()).Single(x => x.Id == f.Id).HasTriggerError);
        // an unknown flow: nothing
        Assert.False(await Store.RecordTriggerErrorAsync("nobody", new FlowTriggerError("x", "2026-12-28T10:00:00.000Z"), minute));
        Assert.Equal(0, await Store.ClearTriggerErrorAsync([]));
    }
}
