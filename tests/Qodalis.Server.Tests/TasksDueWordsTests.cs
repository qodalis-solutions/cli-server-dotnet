using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Tasks;
using static Qodalis.Server.Tests.TasksTestSupport;

namespace Qodalis.Server.Tests;

/// <summary>
/// Due words in the API (spec section 18): <c>dueAt</c> takes <c>today</c>, <c>tomorrow</c>, <c>yesterday</c>, a weekday and <c>+3d</c>/<c>-2d</c>/<c>+2w</c> besides ISO dates, from
/// <c>POST /tasks</c>, <c>PUT /tasks/{ref}</c>, bulk and the MCP tools, resolved by one function of the service from today in the tasks time zone. The shared vectors
/// (<c>dueTexts</c>) run through that function; <c>GET /my-work/count</c> names the zone and today. Ported from the Node <c>tasks-due-words</c> tests.
/// </summary>
public sealed class TasksDueWordsTests
{
    private static string Marker(string day) => $"{day}T00:00:00.000Z";

    private static JsonArray Cases => TasksVectors.Section("dueTexts")["cases"]!.AsArray();

    [Fact]
    public void TheVectors_HaveTheCasesTheSpecNames()
    {
        Assert.True(Cases.Count > 250);
        Assert.Equal(new[] { "America/New_York", "Australia/Sydney", "Europe/Chisinau", "Pacific/Kiritimati", "Pacific/Pago_Pago", "UTC" }, Cases.Select(c => c!["timeZone"]!.GetValue<string>()).Distinct().Order());
        Assert.Contains(Cases, c => c!["error"] != null);
        Assert.Contains(Cases, c => c!["day"] != null && c["text"]!.GetValue<string>().Trim() == "+0d");
    }

    [Fact]
    public async Task TheVectors_RunThroughTheServiceFunction_OneClockAndOneTimeZoneAtATime()
    {
        foreach (var zone in Cases.Select(c => c!["timeZone"]!.GetValue<string>()).Distinct())
        {
            await using var h = await TasksApiHost.StartAsync(d => d.Add("ann"), t => t.SetTimeZone(zone));
            foreach (var c in Cases.Where(x => x!["timeZone"]!.GetValue<string>() == zone))
            {
                h.TheClock.Value = DateTimeOffset.Parse(c!["now"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture);
                var label = $"{zone} {c["now"]} {c["text"]!.ToJsonString()}";
                var text = c["text"]!.GetValue<string>();
                if (c["error"] != null)
                {
                    var thrown = Assert.Throws<TasksException>(() => h.Tasks.ResolveDueAt(JsonValue.Create(text), "dueAt"));
                    Assert.True(thrown.Code == "invalid_field" && thrown.Field == "dueAt", label);
                }
                else Assert.True(Marker(c["day"]!.GetValue<string>()) == h.Tasks.ResolveDueAt(JsonValue.Create(text), "dueAt"), label);
            }
        }
    }

    [Fact]
    public async Task NullClears_AndAValueThatIsNotTextIsRefused()
    {
        await using var h = await TasksApiHost.StartAsync(d => d.Add("ann"));
        Assert.Null(h.Tasks.ResolveDueAt(null));
        foreach (var v in new JsonNode[] { JsonValue.Create(5), JsonValue.Create(true), new JsonObject(), new JsonArray() })
            Assert.Throws<TasksException>(() => h.Tasks.ResolveDueAt(v));
    }

    // 2026-12-27 is a Sunday in UTC; in Kiritimati (+14) it is already Monday the 28th at 10:00 UTC
    private static async Task<StoreHost> StartAsync(string store, string zone = "UTC", string now = "2026-12-27T10:00:00Z")
    {
        var s = await StoreHost.StartAsync(store, d => d.Add("ann"), t => t.SetTimeZone(zone), null, DateTimeOffset.Parse(now, System.Globalization.CultureInfo.InvariantCulture));
        await s.Host.ProjectAsync("RB", "ann");
        return s;
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    public async Task PostPutAndBulk_TakeAWord_AndAnswerTheResolvedDay(string store)
    {
        await using var s = await StartAsync(store);
        var h = s.Host;
        var created = await h.Post("/tasks", new { project = "RB", title = "a", dueAt = "Tomorrow" }, "ann");
        Assert.Equal((201, Marker("2026-12-28")), (created.Code, created["dueAt"]!.GetValue<string>()));
        var reference = created["ref"]!.GetValue<string>();
        var put = await h.Put($"/tasks/{reference}", new { expectedVersion = created["version"]!.GetValue<int>(), dueAt = " FRI " }, "ann");
        Assert.Equal((200, Marker("2027-01-01")), (put.Code, put["dueAt"]!.GetValue<string>()));
        var other = (await h.TaskAsync("RB", "b", "ann"))["ref"]!.GetValue<string>();
        var bulk = await h.Post("/tasks/bulk", new { refs = new[] { other, reference }, set = new { dueAt = "+2w" } }, "ann");
        Assert.Equal(200, bulk.Code);
        Assert.Equal([Marker("2027-01-10"), Marker("2027-01-10")], bulk["results"]!.AsArray().Select(r => r!["task"]!["dueAt"]!.GetValue<string>()));
        Assert.Equal(Marker("2027-01-10"), (await h.Get($"/tasks/{other}", "ann"))["dueAt"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    public async Task TheWordsAreCountedFromTodayInTheTasksTimeZone(string store)
    {
        await using var s = await StartAsync(store, "Pacific/Kiritimati");
        var h = s.Host;
        Assert.Equal(Marker("2026-12-28"), (await h.Post("/tasks", new { project = "RB", title = "a", dueAt = "today" }, "ann"))["dueAt"]!.GetValue<string>());
        Assert.Equal(Marker("2026-12-27"), (await h.Post("/tasks", new { project = "RB", title = "b", dueAt = "-1d" }, "ann"))["dueAt"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    public async Task NoneClearDashAndGarbage_Are400InvalidFieldOnDueAt_NullClears(string store)
    {
        await using var s = await StartAsync(store);
        var h = s.Host;
        foreach (var dueAt in new[] { "none", "clear", "-", "None", "", "   ", "someday", "+12345d", "2026-02-31" })
        {
            var res = await h.Post("/tasks", new { project = "RB", title = "x", dueAt }, "ann");
            Assert.True(res.Code == 400, dueAt);
            Assert.Equal(("invalid_field", "dueAt"), (res.Error, res["field"]!.GetValue<string>()));
        }
        var t = await h.TaskAsync("RB", "x", "ann", new { dueAt = "today" });
        var reference = t["ref"]!.GetValue<string>();
        var version = t["version"]!.GetValue<int>();
        var put = await h.Put($"/tasks/{reference}", new { expectedVersion = version, dueAt = "none" }, "ann");
        Assert.Equal((400, "invalid_field", "dueAt"), (put.Code, put.Error, put["field"]!.GetValue<string>()));
        var bulk = await h.Post("/tasks/bulk", new { refs = new[] { reference }, set = new { dueAt = "clear" } }, "ann");
        Assert.Equal((400, "invalid_field", "set.dueAt"), (bulk.Code, bulk.Error, bulk["field"]!.GetValue<string>()));
        var cleared = await h.Put($"/tasks/{reference}", "{\"expectedVersion\":" + version + ",\"dueAt\":null}", "ann");
        Assert.Equal(200, cleared.Code);
        Assert.Null(cleared["dueAt"]);
    }

    [Fact]
    public async Task TheBulkRequestResolvesTheWordOnce_SoEveryTaskGetsTheSameDay()
    {
        await using var s = await StartAsync("memory");
        var h = s.Host;
        var refs = new[] { (await h.TaskAsync("RB", "a", "ann"))["ref"]!.GetValue<string>(), (await h.TaskAsync("RB", "b", "ann"))["ref"]!.GetValue<string>() };
        var bulk = await h.Post("/tasks/bulk", new { refs, set = new { dueAt = "monday" } }, "ann");
        Assert.Equal([Marker("2026-12-28"), Marker("2026-12-28")], bulk["results"]!.AsArray().Select(r => r!["task"]!["dueAt"]!.GetValue<string>()));
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    public async Task TasksCreateAndTasksUpdate_TakeAWord_NullClears_NoneIsRefused(string store)
    {
        await using var s = await StartAsync(store, "America/New_York", "2026-12-28T03:00:00Z");
        var h = s.Host;
        // in New York it is still Sunday the 27th
        var created = await CallToolAsync(h, "ann", "tasks_create", new { project = "RB", title = "a", dueAt = "Tomorrow" });
        Assert.False(created.IsError, created.Text);
        Assert.Equal(Marker("2026-12-28"), created.Structured!["dueAt"]!.GetValue<string>());
        var reference = created.Structured["ref"]!.GetValue<string>();
        var updated = await CallToolAsync(h, "ann", "tasks_update", new { @ref = reference, dueAt = "+3d" });
        Assert.Equal(Marker("2026-12-30"), updated.Structured!["dueAt"]!.GetValue<string>());
        var versioned = await CallToolAsync(h, "ann", "tasks_update", new { @ref = reference, dueAt = "sat", expectedVersion = updated.Structured["version"]!.GetValue<int>() });
        Assert.Equal(Marker("2027-01-02"), versioned.Structured!["dueAt"]!.GetValue<string>());
        foreach (var args in new object[] { new { dueAt = "none" }, new { dueAt = "someday" }, new { dueAt = "none", expectedVersion = versioned.Structured["version"]!.GetValue<int>() } })
        {
            var merged = System.Text.Json.JsonSerializer.SerializeToNode(args)!.AsObject();
            merged["ref"] = reference;
            var bad = await CallToolAsync(h, "ann", "tasks_update", merged);
            Assert.True(bad.IsError, merged.ToJsonString());
            Assert.Equal(("invalid_field", "dueAt"), (bad.Structured!["error"]!.GetValue<string>(), bad.Structured["field"]!.GetValue<string>()));
        }
        var cleared = await CallToolAsync(h, "ann", "tasks_update", new JsonObject { ["ref"] = reference, ["dueAt"] = null });
        Assert.Null(cleared.Structured!["dueAt"]);
        var again = await CallToolAsync(h, "ann", "tasks_update", new { @ref = reference, dueAt = "2026-12-31", expectedVersion = cleared.Structured["version"]!.GetValue<int>() });
        Assert.Equal(Marker("2026-12-31"), again.Structured!["dueAt"]!.GetValue<string>());
        var clearedVersioned = await CallToolAsync(h, "ann", "tasks_update", new JsonObject { ["ref"] = reference, ["dueAt"] = null, ["expectedVersion"] = again.Structured["version"]!.GetValue<int>() });
        Assert.Null(clearedVersioned.Structured!["dueAt"]);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    public async Task TheCommands_PassTheTextToTheService_OnlyNoneClearAndDashAreTheCommandLinesWordsForNoDate(string store)
    {
        await using var s = await StartAsync(store);
        var h = s.Host;
        Assert.Equal(Marker("2027-01-01"), (await RunAsync(h, "ann", "todo add a --due Fri --json")).Json!["dueAt"]!.GetValue<string>());
        Assert.Null((await RunAsync(h, "ann", "todo add b --due none --json")).Json!["dueAt"]);
        foreach (var word in new[] { "none", "CLEAR", "-" })
        {
            await RunAsync(h, "ann", "todo edit RB-1 --due +1w --json");
            Assert.True((await RunAsync(h, "ann", $"todo edit RB-1 --due {word} --json")).Json!["dueAt"] == null, word);
        }
        var bad = await RunAsync(h, "ann", "todo edit RB-1 --due 2026-02-31");
        Assert.EndsWith("(dueAt)", bad.Text);
        Assert.EndsWith("(dueAt)", (await RunAsync(h, "ann", "todo add five --due someday")).Text);
    }

    // ---- GET /my-work/count

    [Theory]
    [InlineData("memory", "Pacific/Kiritimati", "2026-12-27T10:00:00Z", "2026-12-28")]
    [InlineData("memory", "Pacific/Pago_Pago", "2026-12-27T10:00:00Z", "2026-12-26")]
    [InlineData("sqlite", "UTC", "2026-12-27T23:59:00Z", "2026-12-27")]
    public async Task TheCount_AnswersTheTimeZoneAndToday(string store, string zone, string now, string today)
    {
        await using var s = await StartAsync(store, zone, now);
        var body = await s.Host.Get("/my-work/count", "ann");
        Assert.Equal(200, body.Code);
        Assert.Equal((zone, today), (body["timeZone"]!.GetValue<string>(), body["today"]!.GetValue<string>()));
    }

    [Fact]
    public async Task TodayIsNotCached_ACachedCountAnswersTheNewDayAfterMidnight()
    {
        await using var s = await StartAsync("memory", "UTC", "2026-12-27T23:59:00Z");
        var h = s.Host;
        var first = await h.Get("/my-work/count", "ann");
        Assert.Equal("2026-12-27", first["today"]!.GetValue<string>());
        // nothing changed, so the second answer comes from the cache; the day is the new one
        h.TheClock.Value = DateTimeOffset.Parse("2026-12-28T00:01:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var second = await h.Get("/my-work/count", "ann");
        Assert.Equal(("2026-12-28", "UTC"), (second["today"]!.GetValue<string>(), second["timeZone"]!.GetValue<string>()));
        Assert.Equal(first["totals"]!.ToJsonString(), second["totals"]!.ToJsonString());
    }
}
