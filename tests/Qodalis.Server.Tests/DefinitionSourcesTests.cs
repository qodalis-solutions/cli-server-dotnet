using System.Security.Cryptography;
using System.Text;
using Qodalis.Server.Definitions;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

/// <summary>The shared definition source machinery: file helpers and DefinitionSourceSync (diffing, debounce, errors, failOnError). Ported name for name from the Node tests.</summary>
public sealed class DefinitionSourcesTests : IDisposable
{
    private static readonly string[] Ext = [".flow.yaml", ".flow.yml", ".flow.json"];
    private readonly List<string> _dirs = [];
    private static readonly DefinitionLoadContext Ctx = new();

    public void Dispose()
    {
        foreach (var d in _dirs)
        {
            try { Directory.Delete(d, true); } catch (IOException) { }
        }
    }

    private string Temp()
    {
        var dir = Path.Combine(Path.GetTempPath(), "qd-defsrc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _dirs.Add(dir);
        return dir;
    }

    private static void Put(string dir, string rel, string text)
    {
        var file = Path.Combine(dir, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
    }

    private static string Sha(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();

    private static async Task<List<string>> Details(IDefinitionSource<FileItem> source) => (await source.LoadAsync(Ctx, CancellationToken.None)).Select(i => i.Detail).ToList();

    // ------------------------------------------------------------ file sources

    [Fact]
    public async Task FilesSource_ReadsPathsAndGlobs_ByExtension_Sorted_BomRemoved_DetailRelativeToBaseDir()
    {
        var dir = Temp();
        Put(dir, "a.flow.yaml", "﻿name: a");
        Put(dir, "sub/b.flow.json", "{\"name\":\"b\"}");
        Put(dir, "sub/deep/c.flow.yml", "name: c");
        Put(dir, "sub/skip.txt", "no");
        Put(dir, "sub/other.yaml", "no");
        FilesDefinitionTextSource Make(params string[] patterns) => new(patterns, new FileSourceOptions { BaseDir = dir, Extensions = Ext });
        Assert.Equal(["a.flow.yaml"], await Details(Make("a.flow.yaml")));
        Assert.Equal(["sub/b.flow.json"], await Details(Make("sub/*")));
        Assert.Equal(["a.flow.yaml", "sub/b.flow.json", "sub/deep/c.flow.yml"], await Details(Make("**/*")));
        Assert.Equal(["sub/b.flow.json", "sub/deep/c.flow.yml"], await Details(Make("sub/**")));
        Assert.Empty(await Details(Make("nothing/*.flow.yaml")));
        var first = (await Make("a.flow.yaml").LoadAsync(Ctx, CancellationToken.None))[0];
        Assert.Equal("name: a", first.Text);
        Assert.Equal(Sha("﻿name: a"), first.Hash);
        var missing = await Assert.ThrowsAsync<DefinitionSourceException>(() => Make("missing.flow.yaml").LoadAsync(Ctx, CancellationToken.None));
        Assert.Equal("missing.flow.yaml", missing.Detail);
        Assert.Equal("file not found", missing.Reason);
        await Assert.ThrowsAsync<DefinitionSourceException>(() => Make("sub").LoadAsync(Ctx, CancellationToken.None));
    }

    [Fact]
    public async Task DirectorySource_ReadsOneLevelOrRecursively_TheDirectoryMustExist_DetailIsRelativeToIt()
    {
        var dir = Temp();
        Put(dir, "flows/a.flow.yaml", "a");
        Put(dir, "flows/more/b.flow.yaml", "b");
        DirectoryDefinitionTextSource Make(string d, bool recursive) => new(d, new DirectorySourceOptions { BaseDir = dir, Extensions = Ext, Recursive = recursive });
        Assert.Equal(["a.flow.yaml"], await Details(Make("flows", false)));
        Assert.Equal(["a.flow.yaml", "more/b.flow.yaml"], await Details(Make("flows", true)));
        var ex = await Assert.ThrowsAsync<DefinitionSourceException>(() => Make("nope", false).LoadAsync(Ctx, CancellationToken.None));
        Assert.Equal("directory not found", ex.Reason);
    }

    [Fact]
    public async Task FolderSource_ReadsTheFolderOfADirectory_ItsSubFolderWhenThereIsOne_AndFailsOnAMissingDirectory()
    {
        // Node's packageSource: the package-name half (resolution through node_modules) has no .NET counterpart and is not ported; a package is a directory here
        var dir = Temp();
        Put(dir, "pkg/flows/a.flow.yaml", "a");
        Put(dir, "plain/b.flow.yaml", "b");
        FolderDefinitionTextSource Make(string target) => new(target, "flows", new FileSourceOptions { Extensions = Ext });
        Assert.Equal(["a.flow.yaml"], await Details(Make(Path.Combine(dir, "pkg"))));
        Assert.Equal(["b.flow.yaml"], await Details(Make(Path.Combine(dir, "plain"))));
        await Assert.ThrowsAsync<DefinitionSourceException>(() => Make(Path.Combine(dir, "no-such-dir")).LoadAsync(Ctx, CancellationToken.None));
        Assert.Equal("embedded.pkg", Make(Path.Combine(dir, "pkg")).Id);
        Assert.Equal("embedded", Make(Path.Combine(dir, "pkg")).Kind);
    }

    [Fact]
    public async Task EmbeddedSource_ReadsTheResourcesOfAnAssemblyByExtensionAndPrefix()
    {
        var assembly = typeof(DefinitionSourcesTests).Assembly;
        var names = assembly.GetManifestResourceNames();
        var ext = names.Length > 0 ? new[] { Path.GetExtension(names[0]) } : [".none"];
        var source = new EmbeddedDefinitionTextSource(assembly, null, new FileSourceOptions { Extensions = ext });
        Assert.Equal("embedded.qodalis.server.tests", source.Id);
        Assert.Equal("embedded", source.Kind);
        var items = await source.LoadAsync(Ctx, CancellationToken.None);
        Assert.Equal(names.Where(n => n.EndsWith(ext[0], StringComparison.OrdinalIgnoreCase)).Order(StringComparer.Ordinal), items.Select(i => i.Detail));
        var none = new EmbeddedDefinitionTextSource(assembly, "no.such.prefix.", new FileSourceOptions { Extensions = ext });
        Assert.Empty(await none.LoadAsync(Ctx, CancellationToken.None));
    }

    [Fact]
    public void IdsTitlesAndOptions_SanitizeSourceIdAndGlobRegExp()
    {
        Assert.Equal("files", new FilesDefinitionTextSource(["x"], new FileSourceOptions { Extensions = Ext }).Id);
        var mine = new FilesDefinitionTextSource(["x"], new FileSourceOptions { Extensions = Ext, Id = "mine", Title = "Mine", Mode = DefinitionMode.Seed, FailOnError = false });
        Assert.Equal("mine", mine.Id);
        Assert.Equal("Mine", mine.Title);
        Assert.Equal(DefinitionMode.Seed, mine.Mode);
        Assert.False(mine.FailOnError);
        Assert.Equal("a-b-c", DefinitionSourceIds.Sanitize("@A/B c"));
        Assert.Equal("scope-pkg", DefinitionSourceIds.Sanitize("@scope/pkg"));
        Assert.Equal("source", DefinitionSourceIds.Sanitize("###"));
        Assert.True(DefinitionFiles.GlobRegex("/a/**/b/*.x").IsMatch("/a/b/c.x"));
        Assert.True(DefinitionFiles.GlobRegex("/a/**/b/*.x").IsMatch("/a/q/r/b/c.x"));
        Assert.False(DefinitionFiles.GlobRegex("/a/*.x").IsMatch("/a/q/c.x"));
    }

    // ------------------------------------------------------------ sync

    private sealed record Item(string Key, string Body, string Detail);

    private sealed class ListSource(string id, DefinitionMode mode = DefinitionMode.Code, bool failOnError = true) : IDefinitionSource<Item>
    {
        private readonly List<Action> _handlers = [];
        public List<Item> Items { get; set; } = [];
        public Exception? Fail { get; set; }
        public Func<Task<IReadOnlyList<Item>>>? Custom { get; set; }
        public string Id => id;
        public DefinitionMode Mode => mode;
        public bool FailOnError => failOnError;
        public int Watching { get { lock (_handlers) return _handlers.Count; } }

        public Task<IReadOnlyList<Item>> LoadAsync(DefinitionLoadContext context, CancellationToken cancellationToken)
        {
            if (Custom != null) return Custom();
            if (Fail != null) throw Fail;
            return Task.FromResult<IReadOnlyList<Item>>([.. Items]);
        }

        public IDisposable? Watch(Action onChange)
        {
            lock (_handlers) _handlers.Add(onChange);
            return new Unwatch(() => { lock (_handlers) _handlers.Remove(onChange); });
        }

        public void Emit()
        {
            Action[] copy;
            lock (_handlers) copy = [.. _handlers];
            foreach (var h in copy) h();
        }

        private sealed class Unwatch(Action undo) : IDisposable
        {
            public void Dispose() => undo();
        }
    }

    private sealed class Harness
    {
        public readonly List<(string Source, bool Startup, DefinitionDiff<string> Diff)> Applied = [];
        public readonly List<DefinitionSourceErrorEvent> Errors = [];
        public readonly List<string> Recovered = [];
        public readonly List<string> Warnings = [];
        public readonly FakeTimeProvider Time = new();
        public readonly DefinitionSourceSync<Item, string> Sync;

        public Harness()
        {
            Sync = new DefinitionSourceSync<Item, string>(new DefinitionSourceSyncOptions<Item, string>
            {
                Label = "Flows",
                ReservedIds = ["code"],
                Time = Time,
                Warn = m => { lock (Warnings) Warnings.Add(m); },
                Resolve = (ctx, _) => ValueTask.FromResult<IReadOnlyList<ResolvedDefinition<string>>>([.. ctx.Items.Select(i =>
                {
                    if (i.Body == "BAD") throw new DefinitionSourceException(i.Detail, "line 3, column 1", "bad content");
                    var other = ctx.OwnerOf(i.Key);
                    if (other is { } o && ctx.Source.Mode == DefinitionMode.Code)
                        throw new DefinitionSourceException(i.Detail, "", $"\"{i.Key}\" is also defined by source {o.Source}{(o.Detail != null ? $" ({o.Detail})" : "")}");
                    return new ResolvedDefinition<string>(i.Key, Sha(i.Body), i.Body, i.Detail);
                })]),
                Apply = (ctx, _) =>
                {
                    lock (Applied) Applied.Add((ctx.Source.Id, ctx.Startup, ctx.Diff));
                    return ValueTask.CompletedTask;
                },
                OnError = e => { lock (Errors) Errors.Add(e); },
                OnRecovered = s => { lock (Recovered) Recovered.Add(s); },
            });
        }
    }

    private static Item I(string key, string body, string detail) => new(key, body, detail);

    [Fact]
    public async Task DiffsEachLoadAgainstThePreviousOneByKeyAndContentHash_Added_Changed_Removed_Unchanged()
    {
        var h = new Harness();
        var source = new ListSource("s") { Items = [I("a", "1", "a.yaml"), I("b", "1", "b.yaml")] };
        h.Sync.Add(source);
        await h.Sync.StartAsync();
        Assert.Equal(["a", "b"], h.Applied[0].Diff.Added.Select(d => d.Key));
        Assert.True(h.Applied[0].Startup);
        source.Items = [I("a", "1", "a.yaml"), I("b", "2", "b.yaml"), I("c", "1", "c.yaml")];
        await h.Sync.ReloadAsync("s");
        Assert.Equal(1, h.Applied[1].Diff.Unchanged);
        Assert.Equal(["b"], h.Applied[1].Diff.Changed.Select(d => d.Key));
        Assert.Equal(["c"], h.Applied[1].Diff.Added.Select(d => d.Key));
        Assert.False(h.Applied[1].Startup);
        source.Items = [I("c", "1", "c.yaml")];
        await h.Sync.ReloadAsync("s");
        Assert.Equal(["a", "b"], h.Applied[2].Diff.Removed.Select(d => d.Key));
        var state = h.Sync.GetState("s")!;
        Assert.Equal(("s", "s", "custom", DefinitionMode.Code, 1, true), (state.Id, state.Title, state.Kind, state.Mode, state.Count, state.Reloadable));
        Assert.NotNull(state.LastLoadedAt);
        Assert.Equal(["c"], h.Sync.DefinitionsOf("s").Select(d => d.Key));
        h.Sync.Dispose();
    }

    [Fact]
    public async Task AReloadErrorKeepsThePreviousSet_IsReportedOncePerDistinctMessage_AndTheNextGoodLoadRecovers()
    {
        var h = new Harness();
        var source = new ListSource("s") { Items = [I("a", "1", "a.yaml")] };
        h.Sync.Add(source);
        await h.Sync.StartAsync();
        source.Items = [I("a", "BAD", "a.yaml")];
        var failure = await Assert.ThrowsAsync<DefinitionReloadException>(() => h.Sync.ReloadAsync("s"));
        Assert.Equal("Flows: source s: a.yaml: line 3, column 1: bad content", failure.Message);
        Assert.Equal("s", failure.Source);
        await Assert.ThrowsAsync<DefinitionReloadException>(() => h.Sync.ReloadAsync("s"));
        Assert.Equal([new DefinitionSourceErrorEvent("s", "Flows: source s: a.yaml: line 3, column 1: bad content", false)], h.Errors);
        Assert.Equal(["Flows: source s: a.yaml: line 3, column 1: bad content"], h.Warnings);
        Assert.Equal(["1"], h.Sync.DefinitionsOf("s").Select(d => d.Value));
        Assert.Contains("bad content", h.Sync.GetState("s")!.Error);
        Assert.Equal("s", Assert.Single(h.Sync.Errors()).Source);
        Assert.Single(h.Applied);
        source.Items = [I("a", "2", "a.yaml")];
        await h.Sync.ReloadAsync("s");
        Assert.Equal(["s"], h.Recovered);
        Assert.Null(h.Sync.GetState("s")!.Error);
        Assert.Empty(h.Sync.Errors());
        // a source whose load throws, and a message with no detail
        source.Fail = new InvalidOperationException("disk gone");
        var ex = await Assert.ThrowsAsync<DefinitionReloadException>(() => h.Sync.ReloadAsync("s"));
        Assert.Contains("Flows: source s: disk gone", ex.Message);
    }

    [Fact]
    public async Task FailOnErrorAtStartup_TrueThrowsTheMessage_FalseRecordsItAndGoesOn_ALateSourceNeverThrows()
    {
        var strict = new Harness();
        strict.Sync.Add(new ListSource("s") { Fail = new DefinitionSourceException("x.yaml", "", "unreadable") });
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => strict.Sync.StartAsync());
        Assert.Contains("Flows: source s: x.yaml: unreadable", ex.Message);
        var lax = new Harness();
        lax.Sync.Add(new ListSource("s", failOnError: false) { Fail = new DefinitionSourceException("x.yaml", "", "unreadable") });
        lax.Sync.Add(new ListSource("ok") { Items = [I("a", "1", "a")] });
        await lax.Sync.StartAsync();
        Assert.Equal([new DefinitionSourceErrorEvent("s", "Flows: source s: x.yaml: unreadable", true)], lax.Errors);
        Assert.Equal(1, lax.Sync.GetState("ok")!.Count);
        await lax.Sync.AddLateAsync(new ListSource("late") { Fail = new InvalidOperationException("nope") });
        Assert.Contains("nope", lax.Sync.GetState("late")!.Error);
        lax.Sync.Dispose();
    }

    [Fact]
    public async Task Conflicts_AKeyOwnedByAnotherCodeSourceIsAFaultNamingIt_ASeedSourceIsNotACodeOwner_ReservedAndDuplicateIdsAreRefused()
    {
        var h = new Harness();
        h.Sync.Add(new ListSource("one") { Items = [I("a", "1", "one.yaml")] });
        h.Sync.Add(new ListSource("two", failOnError: false) { Items = [I("a", "2", "two.yaml")] });
        h.Sync.Add(new ListSource("seeds", DefinitionMode.Seed) { Items = [I("a", "3", "seed.yaml")] });
        await h.Sync.StartAsync();
        Assert.Equal([new DefinitionSourceErrorEvent("two", "Flows: source two: two.yaml: \"a\" is also defined by source one (one.yaml)", true)], h.Errors);
        Assert.Equal(1, h.Sync.GetState("seeds")!.Count);
        Assert.Equal(("one", "one.yaml"), h.Sync.OwnerOf("a"));
        Assert.Null(h.Sync.OwnerOf("a", "one"));
        Assert.Matches("already taken", Assert.Throws<ArgumentException>(() => h.Sync.Add(new ListSource("one"))).Message);
        Assert.Matches("already taken", Assert.Throws<ArgumentException>(() => h.Sync.Add(new ListSource("code"))).Message);
        Assert.Matches("needs an id", Assert.Throws<ArgumentException>(() => h.Sync.Add(new ListSource("Bad Id"))).Message);
        Assert.Matches("unknown mode", Assert.Throws<ArgumentException>(() => h.Sync.Add(new ListSource("x", (DefinitionMode)99))).Message);
        await Assert.ThrowsAsync<DefinitionSourceNotFoundException>(() => h.Sync.ReloadAsync("ghost"));
        h.Sync.Dispose();
        // two items with one key in one source
        var dup = new Harness();
        dup.Sync.Add(new ListSource("d") { Items = [I("a", "1", "x.yaml"), I("a", "2", "y.yaml")] });
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => dup.Sync.StartAsync());
        Assert.Contains("Flows: source d: y.yaml: duplicate \"a\" (also in x.yaml)", ex.Message);
    }

    [Fact]
    public async Task AFailingApplyIsAFailedLoad_ThePreviousSetStays()
    {
        var fail = false;
        var sync = new DefinitionSourceSync<Item, string>(new DefinitionSourceSyncOptions<Item, string>
        {
            Label = "Flows",
            Resolve = (ctx, _) => ValueTask.FromResult<IReadOnlyList<ResolvedDefinition<string>>>([.. ctx.Items.Select(i => new ResolvedDefinition<string>(i.Key, Sha(i.Body), i.Body, i.Detail))]),
            Apply = (_, _) => fail ? throw new InvalidOperationException("store is down") : ValueTask.CompletedTask,
        });
        var source = new ListSource("s") { Items = [I("a", "1", "a")] };
        sync.Add(source);
        await sync.StartAsync();
        source.Items = [I("a", "2", "a")];
        fail = true;
        var ex = await Assert.ThrowsAsync<DefinitionReloadException>(() => sync.ReloadAsync("s"));
        Assert.Contains("store is down", ex.Message);
        Assert.Equal("1", sync.DefinitionsOf("s")[0].Value);
        sync.Dispose();
    }

    [Fact]
    public async Task TheDebounceCollapsesABurstOfChangeSignalsIntoOneLoad_DisposeAndRemoveGroupStopWatching()
    {
        var h = new Harness();
        var source = new ListSource("s") { Items = [I("a", "1", "a")] };
        h.Sync.Add(source);
        await h.Sync.StartAsync();
        Assert.Single(h.Applied);
        source.Items = [I("a", "2", "a")];
        source.Emit();
        h.Time.Advance(TimeSpan.FromMilliseconds(300));
        source.Emit();
        h.Time.Advance(TimeSpan.FromMilliseconds(300));
        source.Emit();
        h.Time.Advance(TimeSpan.FromMilliseconds(499));
        await h.Sync.WhenIdleAsync();
        Assert.Single(h.Applied);
        h.Time.Advance(TimeSpan.FromMilliseconds(2));
        await h.Sync.WhenIdleAsync();
        Assert.Equal(2, h.Applied.Count);
        Assert.Equal(["a"], h.Applied[1].Diff.Changed.Select(d => d.Key));
        var grouped = new ListSource("g") { Items = [I("z", "1", "z")] };
        await h.Sync.AddLateAsync(grouped, "plugin-x");
        Assert.Equal(1, grouped.Watching);
        await h.Sync.RemoveGroupAsync("plugin-x");
        Assert.Equal(0, grouped.Watching);
        Assert.False(h.Sync.Has("g"));
        h.Sync.Dispose();
        Assert.Equal(0, source.Watching);
        Assert.Equal(0, h.Time.ActiveTimers);
    }

    [Fact]
    public async Task AChangeSignalledDuringTheFirstLoadIsNotMissed_ExactlyOneExtraLoad_AndItSeesTheChange()
    {
        var h = new Harness();
        var source = new ListSource("s") { Items = [I("a", "1", "a")] };
        var loads = 0;
        var entered = new TaskCompletionSource();
        var gate = new TaskCompletionSource();
        source.Custom = async () =>
        {
            var n = Interlocked.Increment(ref loads);
            var seen = source.Items;
            // The first load is slow and has read the old content when the file changes under it
            if (n == 1)
            {
                entered.SetResult();
                await gate.Task;
            }
            return [.. seen];
        };
        h.Sync.Add(source);
        var started = h.Sync.StartAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        // The watcher is already armed while the first load runs
        Assert.Equal(1, source.Watching);
        source.Items = [I("a", "2", "a")];
        source.Emit();
        source.Emit();
        gate.SetResult();
        await started;
        Assert.Equal(1, loads);
        Assert.Equal("1", h.Sync.DefinitionsOf("s")[0].Value);
        h.Time.Advance(TimeSpan.FromMilliseconds(499));
        await h.Sync.WhenIdleAsync();
        Assert.Equal(1, loads);
        h.Time.Advance(TimeSpan.FromMilliseconds(2));
        await h.Sync.WhenIdleAsync();
        Assert.Equal(2, loads);
        Assert.Equal("2", h.Sync.DefinitionsOf("s")[0].Value);
        Assert.Equal(2, h.Applied.Count);
        Assert.Equal(["a"], h.Applied[1].Diff.Changed.Select(d => d.Key));
        // Nothing else is scheduled
        h.Time.Advance(TimeSpan.FromSeconds(5));
        await h.Sync.WhenIdleAsync();
        Assert.Equal(2, loads);
        h.Sync.Dispose();
    }

    [Fact]
    public async Task TwoSourcesWithOneKey_TheFirstAddedWinsEvenWhenAWatcherReloadOfTheSecondRunsWhileTheFirstIsStillLoadingItsFirstTime()
    {
        var h = new Harness();
        var entered = new TaskCompletionSource();
        var gate = new TaskCompletionSource();
        var oneDone = 0;
        var twoLoadedAfterOne = new List<bool>();
        var one = new ListSource("one");
        one.Custom = async () =>
        {
            entered.TrySetResult();
            await gate.Task;
            Interlocked.Exchange(ref oneDone, 1);
            return [I("same", "1", "one.yaml")];
        };
        var two = new ListSource("two", failOnError: false);
        two.Custom = () =>
        {
            lock (twoLoadedAfterOne) twoLoadedAfterOne.Add(Volatile.Read(ref oneDone) == 1);
            return Task.FromResult<IReadOnlyList<Item>>([I("same", "2", "two.yaml")]);
        };
        h.Sync.Add(one);
        h.Sync.Add(two);
        var started = h.Sync.StartAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        // The second source signals a change while the first is still on its first load
        two.Emit();
        h.Time.Advance(TimeSpan.FromMilliseconds(600));
        gate.SetResult();
        await started;
        await h.Sync.WhenIdleAsync();
        Assert.Equal(["same"], h.Sync.DefinitionsOf("one").Select(d => d.Key));
        Assert.Empty(h.Sync.DefinitionsOf("two"));
        Assert.Equal(["two"], h.Errors.Select(e => e.Source));
        Assert.Contains("is also defined by source one", h.Errors[0].Message);
        // Every load of the second source (the first load and the deferred reload) came after the first source's first load
        Assert.All(twoLoadedAfterOne, after => Assert.True(after));
        h.Sync.Dispose();
    }

    [Fact]
    public async Task AFailingFirstLoad_FailOnError_LeavesNoWatcherArmed()
    {
        var h = new Harness();
        var source = new ListSource("s") { Fail = new InvalidOperationException("boom") };
        h.Sync.Add(source);
        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Sync.StartAsync());
        Assert.Equal(0, source.Watching);
        Assert.Equal(0, h.Time.ActiveTimers);
    }

    [Fact]
    public async Task LoadsOfOneSourceNeverOverlap_SignalsDuringASlowLoadRunAfterIt()
    {
        var h = new Harness();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var running = 0;
        var maxRunning = 0;
        var source = new ListSource("s");
        source.Custom = async () =>
        {
            var n = Interlocked.Increment(ref calls);
            var now = Interlocked.Increment(ref running);
            int seen;
            while ((seen = Volatile.Read(ref maxRunning)) < now && Interlocked.CompareExchange(ref maxRunning, now, seen) != seen) { }
            try
            {
                if (n == 2)
                {
                    entered.SetResult();
                    await gate.Task;
                }
                return [I("a", n.ToString(), "a")];
            }
            finally
            {
                Interlocked.Decrement(ref running);
            }
        };
        h.Sync.Add(source);
        await h.Sync.StartAsync();
        var first = h.Sync.ReloadAsync("s");
        var second = h.Sync.ReloadAsync("s");
        // No sleeps: wait until the slow load is really inside the source, release it, then the order and the overlap are checked
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(1, Volatile.Read(ref running));
        gate.SetResult();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(3, calls);
        Assert.Equal(1, maxRunning);
        Assert.Equal(3, h.Applied.Count);
        h.Sync.Dispose();
    }

    [Fact]
    public async Task WorksWithFileItemsEndToEnd_TempFolder_Add_Edit_Remove()
    {
        var dir = Temp();
        Put(dir, "a.flow.yaml", "one");
        var applied = new List<DefinitionDiff<string>>();
        using var sync = new DefinitionSourceSync<FileItem, string>(new DefinitionSourceSyncOptions<FileItem, string>
        {
            Label = "Flows",
            Resolve = (ctx, _) => ValueTask.FromResult<IReadOnlyList<ResolvedDefinition<string>>>([.. ctx.Items.Select(i => new ResolvedDefinition<string>(i.Detail, Sha(i.Text), i.Text, i.Detail))]),
            Apply = (ctx, _) =>
            {
                applied.Add(ctx.Diff);
                return ValueTask.CompletedTask;
            },
        });
        sync.Add(new FilesDefinitionTextSource(["*.flow.yaml"], new FileSourceOptions { BaseDir = dir, Extensions = Ext, Id = "f" }));
        await sync.StartAsync();
        Put(dir, "b.flow.yaml", "two");
        Put(dir, "a.flow.yaml", "uno");
        await sync.ReloadAsync("f");
        File.Delete(Path.Combine(dir, "a.flow.yaml"));
        await sync.ReloadAsync("f");
        // a watcher signal after a change loads once more and applies an empty diff: only the applications that changed something are the shape
        var shape = applied.Where(d => d.Added.Count + d.Changed.Count + d.Removed.Count > 0).Select(d => (string.Join(",", d.Added.Select(x => x.Key)), string.Join(",", d.Changed.Select(x => x.Key)), string.Join(",", d.Removed.Select(x => x.Key)))).ToList();
        Assert.Equal([("a.flow.yaml", "", ""), ("b.flow.yaml", "a.flow.yaml", ""), ("", "", "a.flow.yaml")], shape);
    }

    // ------------------------------------------------------------ .NET additions

    [Fact]
    public async Task AnUnchangedFile_IsNotParsedAgain_ByContentHash()
    {
        var dir = Temp();
        Put(dir, "a.flow.yaml", "one");
        var resolves = 0;
        var applies = 0;
        using var sync = new DefinitionSourceSync<FileItem, string>(new DefinitionSourceSyncOptions<FileItem, string>
        {
            Label = "Flows",
            ItemFingerprint = FileItem.Fingerprint,
            Resolve = (ctx, _) =>
            {
                resolves++;
                return ValueTask.FromResult<IReadOnlyList<ResolvedDefinition<string>>>([.. ctx.Items.Select(i => new ResolvedDefinition<string>(i.Detail, i.Hash, i.Text, i.Detail))]);
            },
            Apply = (_, _) =>
            {
                applies++;
                return ValueTask.CompletedTask;
            },
        });
        sync.Add(new FilesDefinitionTextSource(["*.flow.yaml"], new FileSourceOptions { BaseDir = dir, Extensions = Ext, Id = "f" }));
        await sync.StartAsync();
        await sync.ReloadAsync("f");
        File.SetLastWriteTimeUtc(Path.Combine(dir, "a.flow.yaml"), DateTime.UtcNow.AddMinutes(5));
        await sync.ReloadAsync("f");
        Assert.Equal((1, 1), (resolves, applies));
        Put(dir, "a.flow.yaml", "two");
        await sync.ReloadAsync("f");
        Assert.Equal((2, 2), (resolves, applies));
    }

    [Fact]
    public async Task TheFileWatcher_SignalsAnEdit_ArmedBeforeTheFirstLoad_OneReloadAfterTheDebounce()
    {
        var dir = Temp();
        Put(dir, "a.flow.yaml", "one");
        var time = new FakeTimeProvider();
        var applied = new List<DefinitionDiff<string>>();
        await using var sync = new DefinitionSourceSync<FileItem, string>(new DefinitionSourceSyncOptions<FileItem, string>
        {
            Label = "Flows",
            Time = time,
            ItemFingerprint = FileItem.Fingerprint,
            Resolve = (ctx, _) => ValueTask.FromResult<IReadOnlyList<ResolvedDefinition<string>>>([.. ctx.Items.Select(i => new ResolvedDefinition<string>(i.Detail, i.Hash, i.Text, i.Detail))]),
            Apply = (ctx, _) =>
            {
                lock (applied) applied.Add(ctx.Diff);
                return ValueTask.CompletedTask;
            },
        });
        sync.Add(new FilesDefinitionTextSource(["*.flow.yaml"], new FileSourceOptions { BaseDir = dir, Extensions = Ext, Id = "f" }));
        await sync.StartAsync();
        Put(dir, "b.flow.yaml", "two");
        // The platform's watcher raises the signal on its own thread: wait (generously) for the debounce timer it arms, then move the clock
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (time.ActiveTimers == 0 && DateTime.UtcNow < deadline) await Task.Delay(20);
        Assert.True(time.ActiveTimers > 0, "the file watcher did not signal the new file");
        time.Advance(TimeSpan.FromMilliseconds(500));
        await sync.WhenIdleAsync();
        lock (applied)
        {
            Assert.Equal(2, applied.Count);
            Assert.Equal(["b.flow.yaml"], applied[1].Added.Select(d => d.Key));
        }
    }
}
