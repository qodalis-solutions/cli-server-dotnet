using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Notifications;
using Qodalis.Server.Notifications;
using Qodalis.Server.Plugin.Tasks;
using static Qodalis.Server.Tests.TasksTestSupport;

namespace Qodalis.Server.Tests;

/// <summary>Who the daily reminders leave out and the claim of a day across copies of the server (ported from the Node <c>tasks-reminders</c> tests); each runs on the in-memory store and on SQLite.</summary>
public sealed class TasksRemindersTests
{
    private static readonly object[] Team =
    [
        new { kind = "user", subjectId = "ann", role = "admin" }, new { kind = "user", subjectId = "bob", role = "member" },
        new { kind = "user", subjectId = "cy", role = "member" }, new { kind = "user", subjectId = "dee", role = "member" }, new { kind = "user", subjectId = "eve", role = "member" },
    ];

    private static QdNotification[] Digests(TasksApiHost h, string who) => [.. h.BellOf(who).Where(n => n.Kind == "tasks.reminders").Reverse()];

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    public async Task LeftOut_APersonWhoCannotSeeTheProjectNow_ADeletedTask_ADoneTask_ADisabledAccount_AnAccountWithoutTasksUse_AnArchivedProject(string store)
    {
        var settings = TasksSettings.Default;
        await using var s = await StoreHost.StartAsync(store, d => d.Add("ann").Add("bob").Add("cy").Add("dee").Add("eve"), t => t.SetTimeZone("UTC").SetSettings(() => settings), null, new DateTimeOffset(2026, 12, 28, 8, 0, 0, TimeSpan.Zero));
        var h = s.Host;
        await h.ProjectAsync("PR", "ann", isPrivate: true, members: Team);
        await h.TaskAsync("PR", "Secret", "ann", new { assignees = new[] { "bob", "cy", "dee", "eve" }, dueAt = "2026-12-29" });
        var gone = await h.TaskAsync("PR", "Gone", "ann", new { assignees = new[] { "cy" }, dueAt = "2026-12-29" });
        await h.TaskAsync("PR", "Finished", "ann", new { assignees = new[] { "cy" }, dueAt = "2026-12-29", statusId = await h.StatusIdAsync("PR", "Done") });
        Assert.Equal(204, (await h.Delete($"/tasks/{gone["ref"]!.GetValue<string>()}?expectedVersion={gone["version"]!.GetValue<int>()}", "ann")).Code);
        await h.ProjectAsync("AR", "ann");
        await h.TaskAsync("AR", "Archived", "ann", new { assignees = new[] { "cy" }, dueAt = "2026-12-29" });
        Assert.Equal(200, (await h.Post("/projects/AR/archive", null, "ann")).Code);
        // bob is removed from the private project, dee's account is disabled, eve's group lost tasks:use
        Assert.Equal(200, (await h.Put("/projects/PR/members", new { members = Team.Where(m => !m.ToString()!.Contains("bob")).ToArray() }, "ann")).Code);
        h.Directory.Add("dee", disabled: true).Add("eve", [], ["commands:execute"]);
        await h.Tasks.Cache!.Local.DeleteByTagAsync(TasksService.DirectoryTag);
        var result = await h.Tasks.SendDueRemindersAsync();
        Assert.Equal(1, result.Notified);
        Assert.Equal([0, 1, 0, 0], new[] { "bob", "cy", "dee", "eve" }.Select(w => Digests(h, w).Length));
        // cy's digest names the one task they still have: not the deleted one, the done one or the archived project's
        var cy = Assert.Single(Digests(h, "cy"));
        Assert.Equal((1, "PR-1"), (cy.Data!["due"]!.GetValue<int>(), cy.Data["refs"]![0]!.GetValue<string>()));
        Assert.Single(cy.Data["refs"]!.AsArray());

        // both reminder kinds switched off: no run, and the day is not used up
        settings = new TasksSettings { Notify = new Dictionary<string, bool> { ["due"] = false, ["overdue"] = false } };
        h.TheClock.Value = new DateTimeOffset(2026, 12, 29, 8, 0, 0, TimeSpan.Zero);
        Assert.Equal(new ReminderResult(0, 0, 0, 0, false), await h.Tasks.SendDueRemindersAsync());
        settings = TasksSettings.Default;
        Assert.False((await h.Tasks.SendDueRemindersAsync()).Skipped);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    public async Task AKindThatIsOff_IsLeftOutOfTheDigest(string store)
    {
        var settings = new TasksSettings { Notify = new Dictionary<string, bool> { ["overdue"] = false } };
        await using var s = await StoreHost.StartAsync(store, d => d.Add("ann").Add("bob"), t => t.SetTimeZone("UTC").SetSettings(() => settings), null, new DateTimeOffset(2026, 12, 28, 8, 0, 0, TimeSpan.Zero));
        var h = s.Host;
        await h.ProjectAsync("RB", "ann");
        await h.TaskAsync("RB", "Soon", "ann", new { assignees = new[] { "bob" }, dueAt = "2026-12-29" });
        await h.TaskAsync("RB", "Late", "ann", new { assignees = new[] { "bob" }, dueAt = "2026-12-26" });
        await h.Tasks.SendDueRemindersAsync();
        var digest = Assert.Single(Digests(h, "bob"));
        Assert.Equal(("1 task is due tomorrow", "info"), (digest.Title, digest.Severity));
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    public async Task TwoCopiesOfTheServerOnOneStore_OnlyOneSendsTheRemindersOfADay(string store)
    {
        await using var s = await StoreHost.StartAsync(store, d => d.Add("ann").Add("bob"), t => t.SetTimeZone("UTC"), null, new DateTimeOffset(2026, 12, 28, 8, 0, 0, TimeSpan.Zero));
        var h = s.Host;
        await h.ProjectAsync("RB", "ann");
        await h.TaskAsync("RB", "Soon", "ann", new { assignees = new[] { "bob" }, dueAt = "2026-12-29" });
        // a second copy: its own service and notifications, the same store
        var copyNotes = new SpyNotifications(new QdNotificationService());
        var second = new TasksService(new TasksServiceOptions
        {
            Store = h.Service<ITasksStore>(), Directory = () => h.Directory, Settings = () => TasksSettings.Default, Clock = () => h.TheClock.Value, TimeZone = "UTC", Notifications = () => copyNotes,
        });
        var results = await Task.WhenAll(h.Tasks.SendDueRemindersAsync(), second.SendDueRemindersAsync());
        Assert.Equal([false, true], results.Select(r => r.Skipped).Order());
        // one digest was sent in all: by the copy that won the day
        Assert.Equal(1, copyNotes.Calls + Digests(h, "bob").Length);
    }
}
