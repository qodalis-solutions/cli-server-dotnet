using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Tasks;

namespace Qodalis.Server.Tests;

/// <summary>
/// The shared vectors of the tasks plugin (<c>2026-12-26-tasks-vectors.json</c>, unchanged): ranks, refs and keys, who sees what, the place of a moved card,
/// the rules of statuses and categories, limits, mentions, dates, due days and the days of the filters. The permission matrix runs in the API tests.
/// </summary>
public class TasksVectorTests
{
    private static JsonArray Cases(string section, string? sub = null) => (sub == null ? TasksVectors.Section(section) : TasksVectors.Section(section)[sub]!).AsArray();

    private static string? S(JsonNode? n) => TasksVectors.Str(n);

    [Fact]
    public void Ranks_Between()
    {
        foreach (var c in Cases("ranks", "between"))
        {
            string? a = S(c!["a"]), b = S(c["b"]), want = S(c["expect"]);
            var got = TasksRanks.Between(a, b);
            Assert.Equal(want, got);
            Assert.True(TasksRanks.IsRank(got));
            if (a != null) Assert.True(string.CompareOrdinal(got, a) > 0);
            if (b != null) Assert.True(string.CompareOrdinal(got, b) < 0);
        }
    }

    [Fact]
    public void Ranks_RefuseInvalidPairs()
    {
        foreach (var c in Cases("ranks", "invalid")) Assert.Throws<TasksRankException>(() => TasksRanks.Between(S(c!["a"]), S(c["b"])));
    }

    [Fact]
    public void Ranks_Sequences()
    {
        foreach (var s in Cases("ranks", "sequences"))
        {
            var name = S(s!["name"])!;
            var times = s["times"]!.GetValue<int>();
            var start = s["start"]!.AsArray();
            var got = new List<string>();
            if (name.StartsWith("append", StringComparison.Ordinal))
            {
                string? last = null;
                for (var i = 0; i < times; i++) got.Add(last = TasksRanks.Between(last, null));
                for (var i = 1; i < got.Count; i++) Assert.True(string.CompareOrdinal(got[i - 1], got[i]) < 0);
            }
            else if (name.StartsWith("prepend", StringComparison.Ordinal))
            {
                string? first = null;
                for (var i = 0; i < times; i++) got.Add(first = TasksRanks.Between(null, first));
                for (var i = 1; i < got.Count; i++) Assert.True(string.CompareOrdinal(got[i - 1], got[i]) > 0);
            }
            else
            {
                var upper = S(start[1])!;
                for (var i = 0; i < times; i++) got.Add(upper = TasksRanks.Between(S(start[0]), upper));
                for (var i = 1; i < got.Count; i++) Assert.True(string.CompareOrdinal(got[i - 1], got[i]) > 0);
            }
            Assert.Equal(s["expect"]!.AsArray().Select(x => S(x)!), got);
        }
    }

    [Fact]
    public void Ranks_Spread_AfterBefore_Renumber_Compare_Order()
    {
        foreach (var c in Cases("ranks", "spread")) Assert.Equal(c!["expect"]!.AsArray().Select(x => S(x)!), TasksRanks.Spread(c["count"]!.GetValue<int>()));
        foreach (var c in Cases("ranks", "afterBefore"))
        {
            Assert.Equal(S(c!["after"]), TasksRanks.After(S(c["a"])));
            Assert.Equal(S(c["before"]), TasksRanks.Before(S(c["a"])!));
        }
        foreach (var c in Cases("ranks", "renumber")) Assert.Equal(c!["expect"]!.GetValue<bool>(), TasksRanks.NeedsRenumbering(new string('x', c["length"]!.GetValue<int>())));
        foreach (var c in Cases("ranks", "compare"))
        {
            var want = c!["expect"]!.GetValue<int>();
            Assert.Equal(want, TasksRanks.Compare(S(c["a"])!, S(c["b"])!));
            Assert.Equal(-want, TasksRanks.Compare(S(c["b"])!, S(c["a"])!));
        }
        foreach (var c in Cases("ranks", "order"))
        {
            var items = c!["items"]!.AsArray().Select(i => (Id: S(i!["id"])!, Rank: S(i["rank"])!)).ToList();
            items.Sort((x, y) => TasksRanks.CompareByRankThenId(x.Rank, x.Id, y.Rank, y.Id));
            Assert.Equal(c["expect"]!.AsArray().Select(x => S(x)!), items.Select(i => i.Id));
        }
    }

    [Fact]
    public void Refs_AndKeys()
    {
        foreach (var c in Cases("refs", "parse"))
        {
            var got = TasksRules.ParseTaskRef(S(c!["input"]));
            var want = c["expect"];
            if (want == null) Assert.Null(got);
            else if (S(want["kind"]) == "ref") Assert.Equal(new TaskRef(S(want["key"]), want["number"]!.GetValue<int>(), null), got);
            else Assert.Equal(new TaskRef(null, 0, S(want["id"])), got);
        }
        var keys = TasksVectors.Section("refs")["projectKeys"]!;
        foreach (var k in keys["valid"]!.AsArray()) Assert.True(TasksRules.IsProjectKey(S(k)), S(k));
        foreach (var k in keys["invalid"]!.AsArray()) Assert.False(TasksRules.IsProjectKey(S(k)), S(k));
    }

    private static MemberRecord Member(JsonNode? m) => new("p", S(m!["kind"])!, S(m["subjectId"])!, S(m["role"])!);

    [Fact]
    public void Access_RoleIn()
    {
        foreach (var c in Cases("access", "roleIn"))
        {
            var s = c!["subject"]!;
            var subject = new AccessSubject(S(s["userId"]), s["groups"]!.AsArray().Select(g => S(g)!).ToList(), s["use"]!.GetValue<bool>(), s["admin"]!.GetValue<bool>());
            var role = TasksRules.RoleIn(c["project"]!["private"]!.GetValue<bool>(), c["members"]!.AsArray().Select(Member), subject);
            Assert.True(S(c["expect"]) == role, S(c["name"]));
        }
    }

    private static Anchor? AnchorOf(JsonNode? n) => n == null ? null : new Anchor(S(n["id"])!, S(n["rank"])!);

    private static MoveWindow WindowOf(JsonNode? w)
    {
        BeforeInfo? before = w!["before"] is { } b ? new BeforeInfo(AnchorOf(b["anchor"])!, AnchorOf(b["prev"])) : null;
        AfterInfo? after = w["after"] is { } a ? new AfterInfo(AnchorOf(a["anchor"])!, AnchorOf(a["next"])) : null;
        return new MoveWindow { Last = AnchorOf(w["last"]), Before = before, After = after };
    }

    [Fact]
    public void Moves_PlaceOfAMovedCard()
    {
        foreach (var c in Cases("moves"))
        {
            var plan = TasksRules.PlanMove(WindowOf(c!["window"]));
            var want = c["expect"]!;
            if (want["tie"] != null)
            {
                Assert.True(plan.Tie, S(c["name"]));
            }
            else
            {
                Assert.False(plan.Tie, S(c["name"]));
                Assert.Equal(S(want["rank"]), plan.Rank);
                Assert.Equal(want["renumber"]!.GetValue<bool>(), plan.Renumber);
            }
        }
    }

    [Fact]
    public void MentionsAdded_Placement_StatusMove()
    {
        foreach (var c in Cases("mentionsAdded")) Assert.Equal(c!["expect"]!.AsArray().Select(x => S(x)!), TasksRules.AddedMentionNames(S(c["before"])!, S(c["after"])!));
        foreach (var c in Cases("placement"))
        {
            var windows = c!["windows"]!.AsArray().Select(WindowOf).ToList();
            var renumbered = 0;
            var plan = TasksRules.PlanPlacement(() => windows[Math.Min(renumbered, windows.Count - 1)], () => renumbered++);
            var want = c["expect"]!;
            Assert.Equal(S(want["rank"]), plan.Rank);
            Assert.Equal(want["renumber"]!.GetValue<bool>(), plan.Renumber);
            Assert.Equal(want["renumbered"]!.GetValue<int>(), renumbered);
        }
        foreach (var c in Cases("statusMove"))
        {
            StatusRecord? from = c!["from"] is { } f ? new StatusRecord(S(f["id"])!, "p", "n", S(f["category"])!, 0, null) : null;
            var to = new StatusRecord(S(c["to"]!["id"])!, "p", "n", S(c["to"]!["category"])!, 0, null);
            var got = TasksRules.StatusMoveData(from, to);
            foreach (var (key, value) in c["expect"]!.AsObject()) Assert.Equal(S(value), (string?)got[key]);
        }
    }

    private static List<(string Id, string Category)> Statuses(JsonNode? list) => list!.AsArray().Select(s => (S(s!["id"])!, S(s["category"])!)).ToList();

    [Fact]
    public void StatusRules()
    {
        foreach (var c in Cases("statusRules", "completedAt"))
            Assert.Equal(S(c!["expect"]), TasksRules.CompletedAtAfter(S(c["from"]), S(c["to"])!, S(c["current"]), S(c["now"])!));
        foreach (var c in Cases("statusRules", "deleteStatus")) Assert.Equal(S(c!["expect"]), TasksRules.DeleteStatusProblem(Statuses(c["statuses"]), S(c["id"])!, S(c["moveTo"])));
        foreach (var c in Cases("statusRules", "changeCategory")) Assert.Equal(S(c!["expect"]), TasksRules.ChangeCategoryProblem(Statuses(c["statuses"]), S(c["id"])!, S(c["category"])!));
        foreach (var c in Cases("statusRules", "workflow")) Assert.Equal(c!["expect"]!.AsArray().Select(x => S(x)!), TasksRules.WorkflowProblems(Statuses(c["statuses"])));
        foreach (var c in Cases("statusRules", "defaultStatus"))
        {
            var statuses = c!["statuses"]!.AsArray().Select(s => new StatusRecord(S(s!["id"])!, "p", "n", S(s["category"])!, s["position"]!.GetValue<int>(), null));
            Assert.Equal(S(c["expect"]), TasksRules.DefaultStatusOf(statuses)?.Id);
        }
    }

    [Fact]
    public void Limits_Mentions_Dates()
    {
        foreach (var c in Cases("limits", "cases")) Assert.Equal(c!["ok"]!.GetValue<bool>(), TasksLimits.Within(S(c["limit"])!, c["n"]!.GetValue<int>()));
        foreach (var c in Cases("limits", "textLength")) Assert.Equal(c!["expect"]!.GetValue<int>(), TasksLimits.TextLength(S(c["text"])!));
        foreach (var c in Cases("mentions")) Assert.Equal(c!["expect"]!.AsArray().Select(x => S(x)!), TasksRules.ParseMentions(S(c["text"])!));
        foreach (var c in Cases("dates")) Assert.True(S(c!["expect"]) == TasksRules.ParseDateText(S(c["input"])), S(c["input"]));
        foreach (var c in Cases("dueDay", "inputs")) Assert.True(S(c!["expect"]) == TasksRules.ParseDueDay(S(c["input"])), S(c["input"]));
        var lists = TasksVectors.Section("lists");
        Assert.Equal(lists["boardPageSize"]!.GetValue<int>(), TasksLimits.BoardPageSize);
        Assert.Equal(lists["bulkMax"]!.GetValue<int>(), TasksLimits.BulkRefs);
        Assert.Equal(lists["pageSize"]!["max"]!.GetValue<int>(), TasksLimits.MaxPageSize);
    }

    [Fact]
    public void DueText_AsTyped()
    {
        var now = DateTimeOffset.Parse(S(TasksVectors.Section("dueText")["now"])!, System.Globalization.CultureInfo.InvariantCulture);
        foreach (var c in Cases("dueText", "cases"))
        {
            var at = c!["now"] != null ? DateTimeOffset.Parse(S(c["now"])!, System.Globalization.CultureInfo.InvariantCulture) : now;
            var got = TasksWhen.ParseDueText(S(c["input"]), at, S(c["timeZone"]) ?? "UTC", c["allowClear"]?.GetValue<bool>() ?? false);
            if (c["expect"]!["error"] != null) Assert.False(got.Ok, S(c["input"]));
            else
            {
                Assert.True(got.Ok, S(c["input"]));
                Assert.Equal(S(c["expect"]!["value"]), got.Value);
            }
        }
    }

    [Fact]
    public void Reminders_TheDaysInATimeZone()
    {
        foreach (var c in Cases("reminders", "cases"))
        {
            var now = DateTimeOffset.Parse(S(c!["now"])!, System.Globalization.CultureInfo.InvariantCulture);
            var zone = S(c["timeZone"])!;
            var b = TasksWhen.BoundsOf(now, zone);
            var w = TasksWhen.ReminderWindowsOf(now, zone);
            var want = c["expect"]!;
            Assert.Equal(S(want["today"]), b.Today);
            Assert.Equal(S(want["startOfToday"]), b.StartOfToday);
            Assert.Equal(S(want["endOfToday"]), b.EndOfToday);
            Assert.Equal(S(want["endOfWeek"]), b.EndOfWeek);
            Assert.Equal(S(want["dueBefore"]), b.DueBefore);
            Assert.Equal(S(want["startOfTomorrow"]), w.StartOfTomorrow);
            Assert.Equal(S(want["startOfDayAfter"]), w.StartOfDayAfter);
            Assert.Equal(S(want["overdueFrom"]), w.OverdueFrom);
            foreach (var row in c["classify"]!.AsArray())
            {
                var dueAt = S(row![0])!;
                var e = row[1]!;
                var what = $"{dueAt} (today {b.Today}, {zone})";
                Assert.True(S(e["reminder"]) == TasksWhen.ReminderKind(dueAt, w), what);
                Assert.Equal(e["overdue"]!.GetValue<bool>(), string.CompareOrdinal(dueAt, b.StartOfToday) < 0);
                Assert.Equal(e["dueToday"]!.GetValue<bool>(), string.CompareOrdinal(dueAt, b.StartOfToday) >= 0 && string.CompareOrdinal(dueAt, b.EndOfToday) < 0);
                Assert.Equal(e["dueThisWeek"]!.GetValue<bool>(), string.CompareOrdinal(dueAt, b.StartOfToday) >= 0 && string.CompareOrdinal(dueAt, b.EndOfWeek) < 0);
                Assert.Equal(e["myWorkDue"]!.GetValue<bool>(), string.CompareOrdinal(dueAt, b.DueBefore) < 0);
            }
        }
    }
}
