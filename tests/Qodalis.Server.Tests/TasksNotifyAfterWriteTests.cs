using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Notifications;
using Qodalis.Server.Extensions;
using Qodalis.Server.Notifications;
using Qodalis.Server.Plugin.Tasks;
using static Qodalis.Server.Tests.TasksTestSupport;

namespace Qodalis.Server.Tests;

/// <summary>
/// Notifications never fail or delay a write (spec section 17): they are sent after the write was committed and answered, the audience reads sit inside that step, each notification
/// has its own guard, and a bulk request tells each person once. Ported from the Node tests <c>tasks-notify-after-write</c>.
/// </summary>
public sealed class TasksNotifyAfterWriteTests
{
    private static void People(TestTasksDirectory d) => d.Add("ann").Add("bob").Add("cy").Add("dee");

    private static async Task<TasksApiHost> StartAsync(Action<QdTasksBuilder>? tasks = null, Action<QdBuilder>? qd = null, Action<IServiceCollection>? services = null)
    {
        var h = await TasksApiHost.StartAsync(People, tasks, qd, null, null, services);
        await h.ProjectAsync("RB", "ann");
        return h;
    }

    [Fact]
    public async Task ANotificationThatThrows_DoesNotFailTheWrite_AndTheOthersAreStillTold()
    {
        SpyNotifications? spy = null;
        await using var h = await StartAsync(null, null, s => s.AddSingleton<IQdNotifications>(sp =>
        {
            spy = new SpyNotifications(sp.GetRequiredService<QdNotificationService>());
            spy.OnNotify = n => { if (n == 1) throw new ArgumentException("the key is longer than 200 characters"); };
            return spy;
        }));
        var created = await h.Post("/tasks", new { project = "RB", title = "Fix", assignees = new[] { "bob", "cy", "dee" } }, "ann");
        Assert.Equal(201, created.Code);
        Assert.Equal(3, spy!.Calls);
        // the first one failed, the other two arrived
        Assert.Equal([0, 1, 1], new[] { "bob", "cy", "dee" }.Select(w => KindsOf(h, w).Length).Order());
    }

    [Fact]
    public async Task TheWatchersCannotBeRead_TheCommentIsWrittenOnce_TheAnswerIs201_AMoveAndAnEditAre200_AndTheFailureIsOnlyLogged()
    {
        var logs = new LogCapture();
        var (store, control) = TasksStoreProxy.Wrap(new InMemoryTasksStore());
        await using var h = await StartAsync(t => t.UseStore(store), c => c.Services.AddSingleton<ILoggerProvider>(logs));
        var task = await h.TaskAsync("RB", "Fix", "ann", new { assignees = new[] { "bob" } });
        var reference = task["ref"]!.GetValue<string>();
        control.Before = name => name == "ListWatchersAsync" ? throw new InvalidOperationException("database blip") : Task.CompletedTask;
        var comment = await h.Post($"/tasks/{reference}/comments", new { body = "hello" }, "ann");
        Assert.Equal(201, comment.Code);
        var doing = await h.StatusIdAsync("RB", "In progress");
        Assert.Equal(200, (await h.Post($"/tasks/{reference}/move", new { statusId = doing }, "ann")).Code);
        // (a read of one task also reads its watchers, so the version comes from the list)
        var version = (await h.Get($"/tasks?q={reference}", "ann"))["items"]![0]!["version"]!.GetValue<int>();
        var edit = await h.Put($"/tasks/{reference}", new { expectedVersion = version, statusId = await h.StatusIdAsync("RB", "Done") }, "ann");
        Assert.Equal(200, edit.Code);
        // the comment exists once: nothing made the client retry
        Assert.Equal(1, (await h.Get($"/tasks/{reference}/comments", "ann"))["total"]!.GetValue<int>());
        Assert.Contains(logs.Messages, m => m.Contains("database blip"));
    }

    [Fact]
    public async Task ASlowAudienceRead_DoesNotDelayTheWrite_TheNotificationArrivesWhenItAnswers()
    {
        var (store, control) = TasksStoreProxy.Wrap(new InMemoryTasksStore());
        await using var h = await StartAsync(t => t.UseStore(store));
        var task = await h.TaskAsync("RB", "Fix", "ann", new { assignees = new[] { "bob" } });
        Assert.Equal(["tasks.assigned"], KindsOf(h, "bob"));
        // The audience of a comment is read in the step after the answer: held here as a slow database or user directory would hold it
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        control.Before = name => name == "ListWatchersAsync" ? gate.Task : Task.CompletedTask;
        var request = new HttpRequestMessage(HttpMethod.Post, $"{TasksApiHost.Api}/tasks/{task["ref"]!.GetValue<string>()}/comments") { Content = new StringContent("{\"body\":\"any news?\"}", System.Text.Encoding.UTF8, "application/json") };
        request.Headers.Add("X-Test-User", h.As("ann"));
        var sending = h.Client.SendAsync(request);
        // the bound only matters when the write is held back by the read: then the test fails instead of hanging
        Assert.Same(sending, await Task.WhenAny(sending, Task.Delay(TimeSpan.FromSeconds(10))));
        Assert.Equal(201, (int)(await sending).StatusCode);
        Assert.Equal(["tasks.assigned"], KindsOf(h, "bob"));
        var notified = h.Tasks.WhenNotifiedAsync();
        Assert.False(notified.IsCompleted);
        gate.SetResult();
        await notified;
        Assert.Equal(["tasks.assigned", "tasks.comment"], KindsOf(h, "bob"));
    }

    [Fact]
    public async Task TheHostsStop_IsNotHeldByANotificationThatNeverFinishes_AndSaysSo()
    {
        var logs = new LogCapture();
        var (store, control) = TasksStoreProxy.Wrap(new InMemoryTasksStore());
        await using var h = await StartAsync(t => t.UseStore(store), c => c.Services.AddSingleton<ILoggerProvider>(logs));
        var task = await h.TaskAsync("RB", "Fix", "ann", new { assignees = new[] { "bob" } });
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        control.Before = name => name == "ListWatchersAsync" ? never.Task : Task.CompletedTask;
        var request = new HttpRequestMessage(HttpMethod.Post, $"{TasksApiHost.Api}/tasks/{task["ref"]!.GetValue<string>()}/comments") { Content = new StringContent("{\"body\":\"hi\"}", System.Text.Encoding.UTF8, "application/json") };
        request.Headers.Add("X-Test-User", h.As("ann"));
        Assert.Equal(201, (int)(await h.Client.SendAsync(request)).StatusCode);
        var tasksHost = h.Host.Services.GetServices<IHostedService>().Single(s => s.GetType().Name == "TasksHost");
        // the host's patience ran out (its token is cancelled): the stop returns instead of waiting for the notification
        using var impatient = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        var stopping = tasksHost.StopAsync(impatient.Token);
        Assert.Same(stopping, await Task.WhenAny(stopping, Task.Delay(TimeSpan.FromSeconds(10))));
        await stopping;
        Assert.Contains(logs.Messages, m => m.Contains("host stopped before every notification was sent"));
        never.SetResult();
    }

    [Fact]
    public async Task ABulkRequest_TellsEachPersonOnce_AnnAssignedYou30Tasks_WithTheFirstRefs()
    {
        await using var h = await StartAsync();
        var refs = new List<string>();
        for (var i = 1; i <= 30; i++) refs.Add((await h.TaskAsync("RB", $"Task {i}", "ann"))["ref"]!.GetValue<string>());
        var bulk = await h.Post("/tasks/bulk", new { refs, set = new { addAssignees = new[] { "bob", "cy" } } }, "ann");
        Assert.Equal(200, bulk.Code);
        Assert.Equal(30, bulk["succeeded"]!.GetValue<int>());
        foreach (var who in new[] { "bob", "cy" })
        {
            var mine = Assert.Single(InboxOf(h, who));
            Assert.Equal(("tasks.assigned", "ann assigned you 30 tasks", "/x/tasks"), (mine.Kind, mine.Title, mine.Link));
            Assert.Equal([TestTasksDirectory.IdOf(who)], mine.AudienceUsers);
            Assert.Equal("RB-1 Task 1; RB-2 Task 2; RB-3 Task 3; RB-4 Task 4; RB-5 Task 5; and 25 more", mine.Message);
            Assert.Equal(("assigned", 30), (mine.Data!["kind"]!.GetValue<string>(), mine.Data["count"]!.GetValue<int>()));
            Assert.Equal(["RB-1", "RB-2", "RB-3", "RB-4", "RB-5"], mine.Data["refs"]!.AsArray().Take(5).Select(r => r!.GetValue<string>()));
        }
        Assert.Empty(InboxOf(h, "ann"));
    }

    [Fact]
    public async Task ABulkOfOneTask_ReadsLikeASingleWrite_AndAPersonAssignedAndWatchingIsToldOnce_ByTheFirstKind()
    {
        await using var h = await StartAsync();
        var a = (await h.TaskAsync("RB", "A", "ann", new { assignees = new[] { "cy" } }))["ref"]!.GetValue<string>();
        var b = (await h.TaskAsync("RB", "B", "ann", new { assignees = new[] { "cy" } }))["ref"]!.GetValue<string>();
        var c = (await h.TaskAsync("RB", "C", "ann", new { assignees = new[] { "cy" } }))["ref"]!.GetValue<string>();
        Assert.Equal(200, (await h.Post("/tasks/bulk", new { refs = new[] { a }, set = new { addAssignees = new[] { "bob" } } }, "ann")).Code);
        Assert.Equal(["ann assigned RB-1 to you"], InboxOf(h, "bob").Select(n => n.Title));
        var doing = await h.StatusIdAsync("RB", "In progress");
        var before = InboxOf(h, "cy").Length;
        Assert.Equal(200, (await h.Post("/tasks/bulk", new { refs = new[] { a, b, c }, set = new { statusId = doing, addAssignees = new[] { "bob" } } }, "ann")).Code);
        // cy watches the three tasks (assigned): one notification for the request
        var cy = Assert.Single(InboxOf(h, "cy").Skip(before));
        Assert.Equal(("tasks.status", "ann moved 3 tasks to In progress"), (cy.Kind, cy.Title));
        // bob: assigned to two more tasks (RB-1 already had him), told once, by the first kind
        var bob = InboxOf(h, "bob");
        Assert.DoesNotContain(bob, n => n.Title.Contains("bulk"));
        Assert.Equal(2, bob.Length);
        Assert.Equal(("tasks.assigned", "ann assigned you 2 tasks"), (bob[1].Kind, bob[1].Title));
    }

    [Fact]
    public async Task ABulkThatFailsForSomeTasks_TellsOnlyAboutTheOnesThatChanged()
    {
        await using var h = await StartAsync();
        var a = (await h.TaskAsync("RB", "A", "ann"))["ref"]!.GetValue<string>();
        var b = (await h.TaskAsync("RB", "B", "ann"))["ref"]!.GetValue<string>();
        var bulk = await h.Post("/tasks/bulk", new { refs = new[] { a, "RB-99", b }, set = new { addAssignees = new[] { "bob" } } }, "ann");
        Assert.Equal(200, bulk.Code);
        Assert.Equal((2, 1), (bulk["succeeded"]!.GetValue<int>(), bulk["failed"]!.GetValue<int>()));
        Assert.Equal(["ann assigned you 2 tasks"], InboxOf(h, "bob").Select(n => n.Title));
    }
}
