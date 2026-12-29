using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Tasks;
using Qodalis.Server.Plugin.Tasks.EfCore;
using Qodalis.Server.Tests.Helpers;
using Xunit;

namespace Qodalis.Server.Tests;

/// <summary>
/// Memberships of kind <c>flow</c> whose flow was deleted while the tasks plugin was not listening (the server was down, the plugin was registered later, another copy deleted it) are
/// pruned once after the start-up, as soon as the flows plugin is ready, and by the daily cleanup. Nothing is pruned from an answer that is not a successful, complete one.
/// </summary>
public class TasksFlowsPruneTests
{
    private sealed class FakeNames : IFlowsNames
    {
        public HashSet<string> Existing { get; } = [];
        public Func<Task> Ready { get; set; } = () => Task.CompletedTask;
        public Func<int, Exception?> FailCall { get; set; } = _ => null;
        public ConcurrentQueue<int> Pages { get; } = new();
        public ConcurrentQueue<string> Ended { get; } = new();
        private int _calls;

        public Task WhenReadyAsync(CancellationToken cancellationToken = default) => Ready();

        public Task<IReadOnlyDictionary<string, string>> NamesAsync(IReadOnlyCollection<string> ids, CancellationToken cancellationToken = default)
        {
            var call = Interlocked.Increment(ref _calls);
            Pages.Enqueue(ids.Count);
            if (FailCall(call) is { } failure) throw failure;
            return Task.FromResult<IReadOnlyDictionary<string, string>>(ids.Where(Existing.Contains).ToDictionary(id => id, id => $"flow {id}"));
        }

        public Task<int> FailEventWaitsAsync(string flowId, string stepType, FlowStepErrorInfo error, Func<FlowWaitInfo, bool>? filter = null, CancellationToken cancellationToken = default)
        {
            Ended.Enqueue($"{flowId}:{stepType}:{error.Code}");
            return Task.FromResult(0);
        }
    }

    private static async Task<ProjectRecord> ProjectWithFlowsAsync(ITasksStore store, string key, params string[] flowIds)
    {
        var p = new ProjectRecord { Id = $"p-{key}", Key = key, Name = key, CreatedAt = "2026-12-20T08:00:00.000Z", UpdatedAt = "2026-12-20T08:00:00.000Z" };
        var members = new List<MemberRecord> { new(p.Id, "user", "u-root", "admin") };
        members.AddRange(flowIds.Select(id => new MemberRecord(p.Id, "flow", id, "member")));
        await store.CreateProjectAsync(p, [new StatusRecord($"{p.Id}-todo", p.Id, "To do", "todo", 0, null)], members);
        return p;
    }

    private static async Task<List<string>> FlowMembersAsync(ITasksStore store) => [.. await store.MemberSubjectsAsync("flow")];

    private static Task<TasksApiHost> StartAsync(ITasksStore store, FakeNames? names, TimeProvider? time = null) => TasksApiHost.StartAsync(
        tasks: t => { t.UseStore(store); if (time != null) t.SetTimeProvider(time); },
        services: s => { if (names != null) s.AddSingleton<IFlowsNames>(names); });

    [Fact]
    public async Task AMembershipOfAMissingFlow_IsPrunedAtStart_AndByTheDailyCleanup_AnExistingFlowsStays()
    {
        var store = new InMemoryTasksStore();
        await ProjectWithFlowsAsync(store, "AA", "ghost", "alive");
        var names = new FakeNames { Existing = { "alive" } };
        await using var h = await StartAsync(store, names);
        await h.Tasks.WhenStartupPruneAsync();
        Assert.Equal(["alive"], await FlowMembersAsync(store));
        Assert.Contains("ghost:tasks.wait:forbidden", names.Ended);
        // a flow deleted while the server was down is found by the cleanup of the next day
        await ProjectWithFlowsAsync(store, "BB", "alive", "ghost2");
        var cleaned = await h.Tasks.DailyCleanupAsync();
        Assert.Equal((1, 1), (cleaned.Pruned.Flows, cleaned.Pruned.Memberships));
        Assert.Equal(["alive"], await FlowMembersAsync(store));
        // the members of the project: the admin stays, the flow that exists stays
        Assert.Equal(["flow:alive", "user:u-root"], (await store.GetMembersAsync("p-BB")).Select(m => $"{m.Kind}:{m.SubjectId}").Order());
        // the projects are told, as for a live deletion
        Assert.Contains(h.Events, e => e.Type == "task:project-changed");
    }

    [Fact]
    public async Task APruneWithTheRealFlowsPlugin_RemovesTheFlowDeletedWhileTheTasksPluginWasNotListening_AndKeepsTheOneThatExists()
    {
        var store = new InMemoryTasksStore();
        await ProjectWithFlowsAsync(store, "AA", "deleted-while-down");
        await using var h = await FlowTasksHost.StartAsync(tasks: t => t.UseStore(store));
        await h.Tasks.WhenStartupPruneAsync();
        Assert.Empty(await FlowMembersAsync(store));
        var real = await h.MakeFlowAsync("real", [FlowTasksHost.Node("trigger", "trigger.manual"), FlowTasksHost.Node("end", "control.end")]);
        await h.AddFlowMemberAsync("AA", real);
        await h.Tasks.PruneStaleFlowMembersAsync();
        Assert.Equal([real], await FlowMembersAsync(store));
    }

    [Fact]
    public async Task NothingIsPruned_WhenFlowsIsAbsent()
    {
        var store = new InMemoryTasksStore();
        await ProjectWithFlowsAsync(store, "AA", "ghost");
        await using var h = await StartAsync(store, null);
        await h.Tasks.WhenStartupPruneAsync();
        var result = await h.Tasks.DailyCleanupAsync();
        Assert.Equal(0, result.Pruned.Memberships);
        Assert.NotNull(result.Pruned.Skipped);
        Assert.Equal(["ghost"], await FlowMembersAsync(store));
    }

    [Fact]
    public async Task NothingIsPruned_WhenFlowsIsNotReadyWithin30Seconds_AndTheNextCleanupTriesAgain()
    {
        var store = new InMemoryTasksStore();
        await ProjectWithFlowsAsync(store, "AA", "ghost");
        var gate = new TaskCompletionSource();
        var names = new FakeNames { Ready = () => gate.Task };
        var time = new FakeTimeProvider();
        await using var h = await StartAsync(store, names, time);
        var pending = h.Tasks.PruneStaleFlowMembersAsync();
        await Task.Delay(100);
        Assert.False(pending.IsCompleted);
        time.Advance(TimeSpan.FromSeconds(29));
        await Task.Delay(50);
        Assert.False(pending.IsCompleted);
        time.Advance(TimeSpan.FromSeconds(2));
        var result = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, result.Memberships);
        Assert.Empty(names.Pages);
        Assert.Equal(["ghost"], await FlowMembersAsync(store));
        // flows becomes ready: the next try removes it
        gate.SetResult();
        Assert.Equal(1, (await h.Tasks.PruneStaleFlowMembersAsync()).Memberships);
        Assert.Empty(await FlowMembersAsync(store));
    }

    [Fact]
    public async Task NothingIsPruned_WhenTheLookupThrows_WhenTheStoreOfFlowsFailedToOpen_OrWhenOnlyOnePageAnswered()
    {
        var store = new InMemoryTasksStore();
        // 300 member flows over three projects: two lookups (200 and 100 ids); the first answers, the second throws, so even the ids the first page found missing stay
        foreach (var key in new[] { "AA", "BB", "CC" }) await ProjectWithFlowsAsync(store, key, [.. Enumerable.Range(0, 100).Select(i => $"{key}-flow-{i:D3}")]);
        var names = new FakeNames { FailCall = call => call == 2 ? new InvalidOperationException("the flows database went away") : null };
        await using var h = await StartAsync(store, names);
        await h.Tasks.WhenStartupPruneAsync();
        Assert.Equal(300, (await FlowMembersAsync(store)).Count);
        Assert.Equal([200, 100], names.Pages.ToArray());
        // the lookup throws at once
        names.FailCall = _ => new InvalidOperationException("down");
        var thrown = await h.Tasks.PruneStaleFlowMembersAsync();
        Assert.Equal(0, thrown.Memberships);
        Assert.Equal(300, (await FlowMembersAsync(store)).Count);
        // the flows store failed to open: it would answer an empty list for every id
        names.FailCall = _ => null;
        names.Ready = () => Task.FromException(new InvalidOperationException("the database could not be opened"));
        var notOpen = await h.Tasks.PruneStaleFlowMembersAsync();
        Assert.Equal(0, notOpen.Memberships);
        Assert.Equal(300, (await FlowMembersAsync(store)).Count);
        // every page answered, and none of them knows the flows: now they go
        names.Ready = () => Task.CompletedTask;
        Assert.Equal(300, (await h.Tasks.PruneStaleFlowMembersAsync()).Memberships);
    }

    [Fact]
    public async Task TwoCopiesPruningAtOnce_LeaveTheStoreClean_AndNeitherFails_OnTheMemoryStoreAndOnSqlite()
    {
        await TwoCopiesAsync(new InMemoryTasksStore(), new InMemoryTasksStore(), shared: true);
        var path = Path.Combine(Path.GetTempPath(), $"tfd-prune-{Guid.NewGuid():N}.db");
        try
        {
            await TwoCopiesAsync(EfStore(path), EfStore(path), shared: false);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    private static ITasksStore EfStore(string path)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddControllers().AddQd(qd => qd.AddTasksEfCore(o => o.UseSqlite($"Data Source={path}")));
        return services.BuildServiceProvider().GetRequiredService<ITasksStore>();
    }

    private static async Task TwoCopiesAsync(ITasksStore first, ITasksStore second, bool shared)
    {
        await first.ReadyAsync();
        await ProjectWithFlowsAsync(first, "AA", [.. Enumerable.Range(0, 40).Select(i => $"gone-{i}")]);
        await ProjectWithFlowsAsync(first, "BB", "gone-1", "alive");
        var names = new FakeNames { Existing = { "alive" } };
        await using var a = await StartAsync(first, names);
        await using var b = await StartAsync(shared ? first : second, names);
        await a.Tasks.WhenStartupPruneAsync();
        await b.Tasks.WhenStartupPruneAsync();
        await ProjectWithFlowsAsync(first, "CC", [.. Enumerable.Range(0, 40).Select(i => $"later-{i}")]);
        var results = await Task.WhenAll(a.Tasks.PruneStaleFlowMembersAsync(), b.Tasks.PruneStaleFlowMembersAsync());
        Assert.Equal(["alive"], await FlowMembersAsync(first));
        Assert.All(results, r => Assert.Null(r.Skipped));
        // the 40 flows of CC were taken out by one copy or the other (or both reading the rows before the removal)
        Assert.InRange(results.Sum(r => r.Flows), 40, 80);
    }
}
