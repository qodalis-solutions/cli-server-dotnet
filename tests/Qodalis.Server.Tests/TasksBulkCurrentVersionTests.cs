using System.Reflection;
using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Tasks;
using Xunit;

namespace Qodalis.Server.Tests;

/// <summary>Bulk applies each item to the task as it is now: one conflict is absorbed, two in a row give that item <c>conflict</c>, a throwing item is <c>internal</c> and the rest go on.</summary>
public class TasksBulkCurrentVersionTests
{
    /// <summary>A store that lets a test act in front of every write of a task (a concurrent writer between the read and the write of the bulk) or make it throw.</summary>
    public class InterceptingStore : DispatchProxy
    {
        public ITasksStore Inner { get; set; } = null!;
        public Func<string, int, Task>? Before { get; set; }
        public Func<string, Exception?>? Throw { get; set; }
        public Dictionary<string, int> Calls { get; } = [];

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name == nameof(ITasksStore.UpdateTaskAsync))
            {
                var id = (string)args![0]!;
                Calls[id] = Calls.GetValueOrDefault(id) + 1;
                if (Throw?.Invoke(id) is { } error) throw error;
                Before?.Invoke(id, Calls[id]).GetAwaiter().GetResult();
            }
            try
            {
                return method.Invoke(Inner, args);
            }
            catch (TargetInvocationException e) when (e.InnerException != null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw();
                throw;
            }
        }

        /// <summary>Someone else writes the task first (through the real store, so its version moves).</summary>
        public async Task BumpAsync(string id)
        {
            var task = (await Inner.GetTaskByIdAsync(id))!;
            await Inner.UpdateTaskAsync(id, new TaskChange { ProjectId = task.ProjectId, Title = $"someone else {Guid.NewGuid():N}", Now = "2026-12-28T10:00:00.000Z" });
        }
    }

    private static async Task<(TasksApiHost H, InterceptingStore Store, string[] Refs, string[] Ids)> SetupAsync()
    {
        var proxy = DispatchProxy.Create<ITasksStore, InterceptingStore>();
        var store = (InterceptingStore)(object)proxy;
        store.Inner = new InMemoryTasksStore();
        var h = await TasksApiHost.StartAsync(d => d.Add("ann").Add("bob"), t => t.UseStore(proxy));
        await h.ProjectAsync("RB", "ann", members: new[] { new { kind = "user", subjectId = TestTasksDirectory.IdOf("ann"), role = "admin" }, new { kind = "user", subjectId = TestTasksDirectory.IdOf("bob"), role = "member" } });
        var made = new List<JsonNode>();
        foreach (var title in new[] { "a", "b", "c" }) made.Add(await h.TaskAsync("RB", title, "ann"));
        return (h, store, [.. made.Select(t => t["ref"]!.GetValue<string>())], [.. made.Select(t => t["id"]!.GetValue<string>())]);
    }

    [Fact]
    public async Task AWriteBetweenTheReadAndTheWriteOfOneItem_IsAbsorbed_TheItemIsAppliedToTheNewVersion()
    {
        var (h, store, refs, ids) = await SetupAsync();
        await using var _ = h;
        store.Before = async (id, n) =>
        {
            if (n == 1 && id == ids[0]) await store.BumpAsync(id);
        };
        var res = (await h.Post("/tasks/bulk", new { refs = new[] { refs[0], refs[1] }, set = new { priority = "high" } }, "ann")).Body!;
        Assert.Equal([true, true], res["results"]!.AsArray().Select(r => r!["ok"]!.GetValue<bool>()));
        Assert.Equal("high", res["results"]![0]!["task"]!["priority"]!.GetValue<string>());
        Assert.StartsWith("someone else", res["results"]![0]!["task"]!["title"]!.GetValue<string>());
        Assert.Equal(2, store.Calls[ids[0]]);
        Assert.Equal((2, 0), (res["succeeded"]!.GetValue<int>(), res["failed"]!.GetValue<int>()));
    }

    [Fact]
    public async Task TwoConflictsInARow_GiveThatItemConflict_AndNoOther()
    {
        var (h, store, refs, ids) = await SetupAsync();
        await using var _ = h;
        store.Before = async (id, _) =>
        {
            if (id == ids[0]) await store.BumpAsync(id);
        };
        var res = (await h.Post("/tasks/bulk", new { refs = new[] { refs[0], refs[1] }, set = new { priority = "high" } }, "ann")).Body!;
        Assert.Equal((refs[0], false, "conflict"), (res["results"]![0]!["ref"]!.GetValue<string>(), res["results"]![0]!["ok"]!.GetValue<bool>(), res["results"]![0]!["error"]!.GetValue<string>()));
        Assert.True(res["results"]![1]!["ok"]!.GetValue<bool>());
        Assert.Equal((1, 1), (res["succeeded"]!.GetValue<int>(), res["failed"]!.GetValue<int>()));
    }

    [Fact]
    public async Task AThrowingItem_IsInternal_TheOthersContinue_AndTheDigestIsSentOnceAfterTheLoop()
    {
        var (h, store, refs, ids) = await SetupAsync();
        await using var _ = h;
        store.Throw = id => id == ids[1] ? new InvalidOperationException("the database went away") : null;
        var res = (await h.Post("/tasks/bulk", new { refs, set = new { addAssignees = new[] { "bob" } } }, "ann")).Body!;
        var items = res["results"]!.AsArray();
        Assert.Equal([(refs[0], true, (string?)null), (refs[1], false, "internal"), (refs[2], true, null)], items.Select(r => (r!["ref"]!.GetValue<string>(), r["ok"]!.GetValue<bool>(), r["error"]?.GetValue<string>())));
        Assert.Null(items[1]!["stack"]);
        Assert.DoesNotContain("database went away", items[1]!.ToJsonString());
        Assert.Equal((2, 1), (res["succeeded"]!.GetValue<int>(), res["failed"]!.GetValue<int>()));
        await h.Service<TasksService>().WhenNotifiedAsync();
        var told = h.BellOf("bob").Where(n => n.Kind.StartsWith("tasks.")).ToList();
        var one = Assert.Single(told);
        Assert.Contains(refs[0], System.Text.Json.JsonSerializer.Serialize(one));
        Assert.Contains(refs[2], System.Text.Json.JsonSerializer.Serialize(one));
    }
}
