using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Config;
using Qodalis.Cli.Plugin.Admin.Services;

namespace Qodalis.Cli.Tests;

/// <summary>A reload never puts an older value over a newer one (contract 36): reloads and saves of a section run one at a time, so a snapshot is read when its turn comes. A snapshot with another version than the one held is applied, not only a greater one (contract 38).</summary>
public sealed class ConfigReloadOrderTests
{
    /// <summary>A store whose reads can be held back, to put a save in the middle of a reload.</summary>
    private sealed class HeldStore : ICliConfigStore
    {
        private readonly object _gate = new();
        public Dictionary<string, JsonNode?> Values = new();
        public long Version = 1;
        public bool Hold;
        public readonly List<TaskCompletionSource> Gates = [];
        public string Source => "runtime";

        public async Task<CliConfigStoredSection> ReadAsync(string provider, string section, CancellationToken cancellationToken = default)
        {
            CliConfigStoredSection snapshot;
            TaskCompletionSource? gate = null;
            lock (_gate)
            {
                snapshot = new CliConfigStoredSection(Values.ToDictionary(p => p.Key, p => p.Value?.DeepClone()), Version);
                if (Hold)
                {
                    gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    Gates.Add(gate);
                }
            }
            if (gate != null) await gate.Task;
            return snapshot;
        }

        public Task<CliConfigStoredSection> WriteAsync(string provider, string section, IReadOnlyDictionary<string, JsonNode?> changes, long? expectedVersion = null, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                foreach (var (k, v) in changes)
                {
                    if (v == null) Values.Remove(k);
                    else Values[k] = v.DeepClone();
                }
                Version++;
                return Task.FromResult(new CliConfigStoredSection(Values.ToDictionary(p => p.Key, p => p.Value?.DeepClone()), Version));
            }
        }

        public async Task WaitForGatesAsync(int count)
        {
            for (var i = 0; i < 4000; i++)
            {
                lock (_gate) if (Gates.Count >= count) return;
                await Task.Delay(5);
            }
            throw new TimeoutException("the read never reached the store");
        }

        public void Release()
        {
            TaskCompletionSource[] gates;
            lock (_gate)
            {
                gates = [.. Gates];
                Gates.Clear();
            }
            foreach (var g in gates) g.TrySetResult();
        }
    }

    private static CliStoredConfigProvider Make(List<JsonNode?> applied) => new(new CliStoredConfigProviderOptions
    {
        Id = "p",
        Title = "P",
        Sections = [new CliConfigSectionDefinition { Id = "s", Settings = [new() { Key = "k", Type = "string", Default = "d", Apply = v => { lock (applied) applied.Add(v?.DeepClone()); } }] }],
    });

    private static string? Value(CliStoredConfigProvider p) => (string?)p.GetValue("s", "k");

    [Fact]
    public async Task ASaveDuringAReloadRead_TheSavedValueStays()
    {
        var store = new HeldStore();
        var applied = new List<JsonNode?>();
        var p = Make(applied);
        await p.AttachStoreAsync(store);
        store.Values["k"] = "A";
        store.Version++; // another copy saved A
        store.Hold = true;
        var reload = p.ReloadSectionAsync("s"); // the read took its snapshot (A)
        await store.WaitForGatesAsync(1);
        store.Hold = false;
        var save = p.UpdateAsync("s", new Dictionary<string, JsonNode?> { ["k"] = "B" }, null, CliConfigContext.For(null));
        store.Release();
        await Task.WhenAll(reload, save);
        Assert.Equal("B", Value(p));
        Assert.Equal("B", (string?)store.Values["k"]);
        Assert.Equal("B", (string?)applied[^1]);
    }

    [Fact]
    public async Task TwoReloadsThatWouldFinishOutOfOrder_TheNewerSnapshotStays()
    {
        var store = new HeldStore();
        var p = Make([]);
        await p.AttachStoreAsync(store);
        store.Hold = true;
        store.Values["k"] = "one";
        store.Version++;
        var first = p.ReloadSectionAsync("s"); // snapshot "one" (version 2)
        await store.WaitForGatesAsync(1);
        store.Values["k"] = "two";
        store.Version++;
        var second = p.ReloadSectionAsync("s"); // queued behind the first
        store.Hold = false;
        store.Release();
        await Task.WhenAll(first, second);
        Assert.Equal("two", Value(p));
    }

    [Fact]
    public async Task ASnapshotWithTheVersionAlreadyHeld_IsNotAppliedAgain_OneWithAnotherVersionIs()
    {
        var store = new HeldStore();
        var p = Make([]);
        await p.AttachStoreAsync(store);
        store.Values["k"] = "new";
        store.Version = 5;
        Assert.True(await p.ReloadSectionAsync("s"));
        store.Values["k"] = "same-version";
        Assert.False(await p.ReloadSectionAsync("s"));
        Assert.Equal("new", Value(p));
        store.Values["k"] = "older";
        store.Version = 4;
        Assert.True(await p.ReloadSectionAsync("s"));
        Assert.Equal("older", Value(p));
    }

    [Fact]
    public async Task AStoreWhoseVersionsWentBack_IsFollowed_AndASaveAfterwardsWorks()
    {
        var store = new HeldStore();
        var p = Make([]);
        await p.AttachStoreAsync(store);
        store.Values["k"] = "three";
        store.Version = 3;
        Assert.True(await p.ReloadSectionAsync("s"));
        Assert.Equal(3, p.HeldVersions().Sections.Single().Version);
        // The store lost its data (Redis without persistence, an expired key, a restored file): the next version is 1
        store.Values["k"] = "after-reset";
        store.Version = 1;
        Assert.True(await p.ReloadSectionAsync("s"));
        Assert.Equal("after-reset", Value(p));
        Assert.Equal(1, p.HeldVersions().Sections.Single().Version);
        await p.UpdateAsync("s", new Dictionary<string, JsonNode?> { ["k"] = "console save" }, "1", CliConfigContext.For(null));
        Assert.Equal("console save", (string?)store.Values["k"]);
    }

    [Fact]
    public async Task TheQueueRunsOneKeyAtATime_AFailedTaskDoesNotStopTheNext()
    {
        var queue = new CliSectionQueue();
        var order = new List<string>();
        var gate = new TaskCompletionSource();
        var a = queue.RunAsync<int>("k", async () => { await gate.Task; order.Add("a"); throw new InvalidOperationException("a failed"); });
        var b = queue.RunAsync("k", () => { order.Add("b"); return Task.FromResult(1); });
        var other = await queue.RunAsync("other", () => { order.Add("other"); return Task.FromResult(2); });
        Assert.Equal(2, other);
        Assert.Equal(["other"], order);
        gate.SetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => a);
        Assert.Equal(1, await b);
        Assert.Equal(["other", "a", "b"], order);
    }

    private static ConsolePluginsConfigProvider MakeConsole()
    {
        var provider = new ConsolePluginsConfigProvider();
        provider.SetSection("tickets", "Tickets", ConsolePluginConfigs.Parse(JsonNode.Parse("""{"entries":[{"key":"k","type":"string","default":"d"}]}"""))!);
        return provider;
    }

    private static async Task<string?> ConsoleValue(ConsolePluginsConfigProvider p) => (string?)(await p.ValuesAsync("tickets"))!.Value.Values["k"];

    [Fact]
    public async Task ConsolePlugins_ASaveDuringAReloadRead_TheSavedValueStays()
    {
        var store = new HeldStore();
        var p = MakeConsole();
        await p.AttachStoreAsync(store);
        store.Values["k"] = "A";
        store.Version++;
        store.Hold = true;
        var reload = p.ReloadSectionAsync("tickets");
        await store.WaitForGatesAsync(1);
        store.Hold = false;
        var save = p.UpdateAsync("tickets", new Dictionary<string, JsonNode?> { ["k"] = "B" }, null, CliConfigContext.For(null));
        store.Release();
        await Task.WhenAll(reload, save);
        Assert.Equal("B", await ConsoleValue(p));
    }

    [Fact]
    public async Task ConsolePlugins_ASnapshotWithTheVersionAlreadyHeld_IsNotAppliedAgain_OneWithAnotherVersionIs()
    {
        var store = new HeldStore();
        var p = MakeConsole();
        await p.AttachStoreAsync(store);
        store.Values["k"] = "new";
        store.Version = 5;
        Assert.True(await p.ReloadSectionAsync("tickets"));
        store.Values["k"] = "same-version";
        Assert.False(await p.ReloadSectionAsync("tickets"));
        Assert.Equal("new", await ConsoleValue(p));
        store.Values["k"] = "older";
        store.Version = 4;
        Assert.True(await p.ReloadSectionAsync("tickets"));
        Assert.Equal("older", await ConsoleValue(p));
    }

    [Fact]
    public async Task ConsolePlugins_AStoreWhoseVersionsWentBack_IsFollowed_AndASaveAfterwardsWorks()
    {
        var store = new HeldStore();
        var p = MakeConsole();
        await p.AttachStoreAsync(store);
        store.Values["k"] = "three";
        store.Version = 3;
        Assert.True(await p.ReloadSectionAsync("tickets"));
        store.Values["k"] = "after-reset";
        store.Version = 1;
        Assert.True(await p.ReloadSectionAsync("tickets"));
        Assert.Equal("after-reset", await ConsoleValue(p));
        await p.UpdateAsync("tickets", new Dictionary<string, JsonNode?> { ["k"] = "console save" }, "1", CliConfigContext.For(null));
        Assert.Equal("console save", (string?)store.Values["k"]);
    }

    [Fact]
    public async Task ConsolePlugins_AFirstReadOfASection_NeverPutsOlderValuesOverASaveThatCameDuringIt()
    {
        // .NET only: a section nobody read yet is read from the store the first time it is asked for, outside the queue of the reloads and saves
        var store = new HeldStore();
        var p = MakeConsole();
        await p.AttachStoreAsync(store);
        p.SetSection("late", "Late", ConsolePluginConfigs.Parse(JsonNode.Parse("""{"entries":[{"key":"k","type":"string","default":"d"}]}"""))!);
        store.Hold = true;
        var first = p.ValuesAsync("late"); // its read took the snapshot of nothing stored
        await store.WaitForGatesAsync(1);
        store.Hold = false;
        await p.UpdateAsync("late", new Dictionary<string, JsonNode?> { ["k"] = "saved" }, null, CliConfigContext.For(null));
        store.Release();
        await first;
        Assert.Equal("saved", (string?)(await p.ValuesAsync("late"))!.Value.Values["k"]);
    }
}
