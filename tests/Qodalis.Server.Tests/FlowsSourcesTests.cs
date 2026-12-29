using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Qodalis.Server.Tests.Helpers;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Abstractions.Commands;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Abstractions.Health;
using Qodalis.Server.Abstractions.Notifications;
using Qodalis.Server.Config;
using Qodalis.Server.Definitions;
using Qodalis.Server.Extensions;
using Qodalis.Server.Mcp;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Plugin.Flows.EfCore;
using Qodalis.Server.Plugins;
using Qodalis.Server.Security;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Config;

namespace Qodalis.Server.Tests;

/// <summary>Flow definition sources: files, directory, packages, code, seed mode, plugin-shared sources, errors, API, commands, MCP and the settings of the plugin entry.</summary>
[Collection("ServerPlugins")]
public sealed class FlowsSourcesTests : IAsyncLifetime
{
    private static readonly QdPrincipal Sys = FlowsService.SystemCaller;
    private readonly List<string> _dirs = [];
    private readonly List<IAsyncDisposable> _hosts = [];
    private readonly List<IHost> _entryHosts = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var host in _hosts) await host.DisposeAsync();
        foreach (var host in _entryHosts)
        {
            await host.StopAsync();
            host.Dispose();
        }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var dir in _dirs)
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    private string Tmp()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"qd-flowsrc-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        _dirs.Add(dir);
        return dir;
    }

    private static void Put(string dir, string file, string text)
    {
        var path = Path.Combine(dir, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    /// <summary>A flow document: one <c>set</c> step whose value tells the versions apart.</summary>
    private static string Doc(string name, string value = "1", string extra = "") =>
        $"name: {name}\ntitle: {name} title\ntrigger:\n  type: manual\n{extra}steps:\n  - id: s\n    type: set\n    values:\n      v: \"{value}\"\n";

    private static string Waiting(string name, string value) =>
        $"name: {name}\ntrigger:\n  type: manual\nsteps:\n  - id: w\n    type: wait\n    duration: 1s\n  - id: s\n    type: set\n    values:\n      v: \"{value}\"\n";

    /// <summary>Subscribes to <c>flow:source-error</c> when the host starts, before the definition sources load (startup errors are events too).</summary>
    private sealed class RecorderStarter : IHostedService
    {
        public EventRecorder? Recorder { get; private set; }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            Recorder = new EventRecorder(Bus!, "flow:source-error");
            return Task.CompletedTask;
        }

        public IQdEventBus? Bus { get; set; }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed record Ctx(FlowsApiHost Host, string Dir, EventRecorder Events)
    {
        public FlowsService Service => Host.Service<FlowsService>();
        public FlowSources Sources => Host.Service<FlowSources>();
        public IQdNotifications Notifications => Host.Service<IQdNotifications>();
    }

    private async Task<Ctx> Start(Action<QdFlowsBuilder, string>? configure = null, IFlowsStore? store = null, string? stateDir = null, TimeProvider? time = null, bool background = true,
        Action<QdBuilder>? qd = null, string? dir = null)
    {
        dir ??= Tmp();
        var starter = new RecorderStarter();
        var host = await FlowsApiHost.StartAsync(f =>
        {
            f.SetSourceDebounce(TimeSpan.FromMilliseconds(40));
            if (store != null) f.UseStore(store);
            if (stateDir != null) f.SetStateDir(stateDir);
            if (time != null) f.SetTimeProvider(time);
            if (!background) f.Background(false);
            configure?.Invoke(f, dir);
        }, c =>
        {
            c.Services.AddHostedService(sp =>
            {
                starter.Bus = sp.GetRequiredService<IQdEventBus>();
                return starter;
            });
            qd?.Invoke(c);
        });
        _hosts.Add(host);
        return new Ctx(host, dir, starter.Recorder!);
    }

    private async Task<Exception> StartFailing(Action<QdFlowsBuilder, string> configure)
    {
        var dir = Tmp();
        var failure = await Record.ExceptionAsync(() => FlowsApiHost.StartAsync(f =>
        {
            f.SetSourceDebounce(TimeSpan.FromMilliseconds(40));
            configure(f, dir);
        }));
        Assert.NotNull(failure);
        return failure is AggregateException { InnerException: { } inner } ? inner : failure;
    }

    private static Task<FlowView> Get(Ctx t, string name) => t.Service.GetAsync(Sys, name);

    private static async Task<bool> Missing(Ctx t, string name) => (await Record.ExceptionAsync(() => t.Service.GetAsync(Sys, name))) != null;

    private static async Task<int[]> Versions(Ctx t, string name) => [.. (await t.Service.VersionsAsync(Sys, name)).Items.Select(v => v.Version)];

    private static async Task Eventually(Func<Task> check, int seconds = 5, int interval = 25)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (true)
        {
            try
            {
                await check();
                return;
            }
            catch (Exception) when (DateTime.UtcNow < deadline)
            {
                await Task.Delay(interval);
            }
        }
    }

    private static DelegateDefinitionSource<FlowSourceItem> Custom(string id, Func<IReadOnlyList<FlowSourceItem>> load, Func<Action, IDisposable?>? watch = null, string? title = null, DefinitionMode mode = DefinitionMode.Code) =>
        new(id, (_, _) => Task.FromResult(load()), watch, title, mode);

    private static string[] Names(IEnumerable<FlowListRow> rows) => [.. rows.Select(r => r.Name).Order()];

    // ------------------------------------------------------------ files and directories

    [Fact]
    public async Task AFlowYamlInTheDirectory_BecomesAnEnabledCodeFlowWithItsOrigin()
    {
        var t = await Start((b, dir) =>
        {
            Put(dir, "flows/hello.flow.yaml", Doc("hello"));
            b.AddDefinitionDirectory("flows", new FlowFilesOptions { BaseDir = dir, Id = "mine", Title = "My flows" });
        });
        var flow = await Get(t, "hello");
        Assert.Equal((FlowOrigins.Code, "mine", "My flows", "hello.flow.yaml", true, 1, false, false, "hello title"),
            (flow.Origin, flow.OriginSource, flow.OriginTitle, flow.OriginDetail, flow.Enabled, flow.PublishedVersion, flow.Missing, flow.EnabledBySource, flow.Title));
        Assert.Matches("^[0-9a-f]{64}$", flow.ContentHash!);
        var listed = (await t.Host.Get("")).Body!["items"]!.AsArray().Single(f => f!["name"]!.GetValue<string>() == "hello")!;
        Assert.Equal(("mine", "My flows", "hello.flow.yaml"), (listed["originSource"]!.GetValue<string>(), listed["originTitle"]!.GetValue<string>(), listed["originDetail"]!.GetValue<string>()));
        Assert.Equal("from hello.flow.yaml", (await t.Service.VersionsAsync(Sys, "hello")).Items[0].Note);
    }

    [Fact]
    public async Task SeveralFlowsInOneFile_AFlowJsonFileAndFlowYml_OtherFilesAreIgnored()
    {
        var t = await Start((b, dir) =>
        {
            Put(dir, "f/two.flow.yaml", $"{Doc("one")}---\n{Doc("two")}");
            Put(dir, "f/json.flow.json", new JsonObject
            {
                ["name"] = "jsoned", ["trigger"] = new JsonObject { ["type"] = "manual" },
                ["steps"] = new JsonArray(new JsonObject { ["id"] = "s", ["type"] = "set", ["values"] = new JsonObject { ["v"] = "1" } }),
            }.ToJsonString());
            Put(dir, "f/yml.flow.yml", Doc("ymled"));
            Put(dir, "f/notes.txt", "not a flow");
            Put(dir, "f/plain.yaml", Doc("ignored"));
            b.AddDefinitionFiles(["f/*"], new FlowFilesOptions { BaseDir = dir });
        });
        Assert.Equal(["jsoned", "one", "two", "ymled"], Names((await t.Service.ListAsync(Sys, new FlowQuery { Size = "100" })).Items));
        Assert.Equal("f/two.flow.yaml", (await Get(t, "two")).OriginDetail);
    }

    [Fact]
    public async Task ChangingTheFile_PublishesANewVersion_AndARunInFlightKeepsTheOldOne()
    {
        var t = await Start((b, dir) =>
        {
            Put(dir, "w.flow.yaml", Waiting("w", "old"));
            b.AddDefinitionFiles(["w.flow.yaml"], new FlowFilesOptions { BaseDir = dir, Id = "f" });
        });
        var started = await t.Service.StartRunAsync("w");
        Put(t.Dir, "w.flow.yaml", Waiting("w", "new"));
        await t.Sources.ReloadAsync("f");
        Assert.Equal([2, 1], await Versions(t, "w"));
        var wait = new FlowWaitOptions { Timeout = TimeSpan.FromSeconds(15) };
        var run = await t.Service.WaitForRunAsync(Sys, started, wait);
        Assert.Equal("completed", run.Status);
        Assert.Equal(1, run.FlowVersion);
        Assert.Equal("old", run.State["vars"]!["v"]!.GetValue<string>());
        var later = await t.Service.WaitForRunAsync(Sys, await t.Service.StartRunAsync("w"), wait);
        Assert.Equal(2, later.FlowVersion);
        Assert.Equal("new", later.State["vars"]!["v"]!.GetValue<string>());
    }

    [Fact]
    public async Task SavingTheSameContent_MakesNoVersion_AChangeOfTheTitleAloneDoes()
    {
        var t = await Start((b, dir) =>
        {
            Put(dir, "a.flow.yaml", Doc("a"));
            b.AddDefinitionFiles(["a.flow.yaml"], new FlowFilesOptions { BaseDir = dir, Id = "f" });
        });
        Put(t.Dir, "a.flow.yaml", $"# a comment\n{Doc("a")}");
        await t.Sources.ReloadAsync("f");
        Assert.Equal([1], await Versions(t, "a"));
        Put(t.Dir, "a.flow.yaml", Doc("a").Replace("a title", "new title"));
        await t.Sources.ReloadAsync("f");
        Assert.Equal([2, 1], await Versions(t, "a"));
        Assert.Equal("new title", (await Get(t, "a")).Title);
    }

    [Fact]
    public async Task AnInvalidFile_KeepsTheLastGoodVersionAndRaisesOneNotificationAndOneEvent_ThatResolveWhenTheFileIsFixed()
    {
        var t = await Start((b, dir) =>
        {
            Put(dir, "a.flow.yaml", Doc("a"));
            b.AddDefinitionFiles(["a.flow.yaml"], new FlowFilesOptions { BaseDir = dir, Id = "files" });
        });
        Put(t.Dir, "a.flow.yaml", Doc("a", "2").Replace("type: set", "type: set\n    nope: 1"));
        var failure = await Assert.ThrowsAsync<FlowsException>(() => t.Sources.ReloadAsync("files"));
        Assert.Equal((422, "source_error"), (failure.Status, failure.Code));
        Assert.Matches(@"^Flows: source files: a\.flow\.yaml: line \d+, column \d+: ", failure.Message);
        await Assert.ThrowsAsync<FlowsException>(() => t.Sources.ReloadAsync("files"));
        Assert.Equal([1], await Versions(t, "a"));
        Assert.True((await Get(t, "a")).Enabled);
        Assert.Equal(failure.Message, t.Notifications.Get("flows:source:files")!.Message);
        await t.Events.WaitAsync("flow:source-error");
        var raised = Assert.Single(t.Events.OfType("flow:source-error"));
        Assert.Equal(("files", failure.Message, false), (raised.Data["source"], raised.Data["message"], raised.Data["startup"]));
        var attention = (await Attention(t)).Single(i => i.Id == "flows.source:files");
        Assert.Equal((QdAttentionLevels.Error, "flows.source", failure.Message), (attention.Level, attention.Source, attention.Detail));
        Put(t.Dir, "a.flow.yaml", Doc("a", "3"));
        await t.Sources.ReloadAsync("files");
        Assert.Null(t.Notifications.Get("flows:source:files"));
        Assert.Equal([2, 1], await Versions(t, "a"));
        Assert.DoesNotContain(await Attention(t), i => i.Id == "flows.source:files");
    }

    private static async Task<List<QdAttentionItem>> Attention(Ctx t)
    {
        var items = new List<QdAttentionItem>();
        foreach (var provider in t.Host.Host.Services.GetServices<IQdAttentionProvider>().Where(p => p.Source == "flows")) items.AddRange(await provider.GetAsync(CancellationToken.None));
        return items;
    }

    [Fact]
    public async Task RemovingTheFile_DisablesTheFlowAndMarksItMissing_ItsRunsStay_ItComesBackWithTheFile()
    {
        var t = await Start((b, dir) =>
        {
            Put(dir, "a.flow.yaml", Doc("a"));
            Put(dir, "b.flow.yaml", Doc("b"));
            b.AddDefinitionFiles(["*.flow.yaml"], new FlowFilesOptions { BaseDir = dir, Id = "g" });
        });
        var first = await t.Service.WaitForRunAsync(Sys, await t.Service.StartRunAsync("a"), new FlowWaitOptions { Timeout = TimeSpan.FromSeconds(15) });
        Assert.Equal("completed", first.Status);
        File.Delete(Path.Combine(t.Dir, "a.flow.yaml"));
        await t.Sources.ReloadAsync("g");
        var gone = await Get(t, "a");
        Assert.Equal((true, false, FlowOrigins.Code, 1), (gone.Missing, gone.Enabled, gone.Origin, gone.PublishedVersion));
        Assert.False((await Get(t, "b")).Missing);
        Assert.Equal("completed", (await t.Service.RunAsync(Sys, first.Id)).Status);
        Assert.Equal([1], await Versions(t, "a"));
        Put(t.Dir, "a.flow.yaml", Doc("a"));
        await t.Sources.ReloadAsync("g");
        var back = await Get(t, "a");
        Assert.Equal((false, true, 1), (back.Missing, back.Enabled, back.PublishedVersion));
    }

    [Fact]
    public async Task APathWithoutAWildcard_ThatIsGone_FailsTheReload_AndNothingChanges()
    {
        var t = await Start((b, dir) =>
        {
            Put(dir, "a.flow.yaml", Doc("a"));
            b.AddDefinitionFiles(["a.flow.yaml"], new FlowFilesOptions { BaseDir = dir, Id = "f" });
        });
        File.Delete(Path.Combine(t.Dir, "a.flow.yaml"));
        var failure = await Assert.ThrowsAsync<FlowsException>(() => t.Sources.ReloadAsync("f"));
        Assert.Equal("source_error", failure.Code);
        Assert.False((await Get(t, "a")).Missing);
    }

    [Fact]
    public async Task AFlowStoredByAnEarlierRunThatTheSourceNoLongerLists_IsMarkedMissingAtStartup()
    {
        var store = new InMemoryFlowsStore();
        var dir = Tmp();
        Put(dir, "a.flow.yaml", Doc("a"));
        Put(dir, "b.flow.yaml", Doc("b"));
        void Config(QdFlowsBuilder b, string d) => b.AddDefinitionFiles(["*.flow.yaml"], new FlowFilesOptions { BaseDir = d, Id = "g" });
        var first = await Start(Config, store, dir: dir);
        await first.Sources.ReloadAsync("g");
        File.Delete(Path.Combine(dir, "a.flow.yaml"));
        var second = await Start(Config, store, dir: dir);
        Assert.True((await Get(second, "a")).Missing);
        Assert.False((await Get(second, "b")).Missing);
        // a source taken out of the configuration: its flows are missing too
        var third = await Start(null, store);
        Assert.True((await Get(third, "b")).Missing);
    }

    [Fact]
    public async Task ABurstOfSaves_CollapsesIntoOneLoad_TheDebounce()
    {
        Action emit = () => { };
        var loads = 0;
        var value = "1";
        var source = Custom("burst", () =>
        {
            loads++;
            return [FlowSourceItem.FromText(Doc("burst", value), "burst.flow.yaml")];
        }, onChange =>
        {
            emit = onChange;
            return null;
        });
        var time = new FakeTimeProvider();
        var t = await Start((b, _) => b.AddDefinitionSource(source).SetSourceDebounce(TimeSpan.FromMilliseconds(500)), time: time, background: false);
        Assert.Equal(1, loads);
        value = "2";
        emit();
        time.Advance(TimeSpan.FromMilliseconds(300));
        emit();
        time.Advance(TimeSpan.FromMilliseconds(300));
        emit();
        time.Advance(TimeSpan.FromMilliseconds(499));
        await t.Sources.WhenIdleAsync();
        Assert.Equal(1, loads);
        time.Advance(TimeSpan.FromMilliseconds(2));
        await t.Sources.WhenIdleAsync();
        Assert.Equal([2, 1], await Versions(t, "burst"));
        Assert.Equal(2, loads);
    }

    [Fact]
    public async Task WatchingRealFiles_AnEditIsPickedUpWithoutAReloadCall()
    {
        var t = await Start((b, dir) =>
        {
            Put(dir, "w/a.flow.yaml", Doc("a"));
            b.AddDefinitionDirectory("w", new FlowFilesOptions { BaseDir = dir, Id = "dir" });
        });
        // The watcher may be armed a moment after the source loaded, and a loaded machine delays its events: write the same content again on every
        // poll (identical content makes no new version) until the change is seen
        void Write()
        {
            Put(t.Dir, "w/a.flow.yaml", Doc("a", "2"));
            Put(t.Dir, "w/b.flow.yaml", Doc("b"));
        }
        Write();
        // (the poll is slower than the debounce, else every write would restart it)
        await Eventually(async () =>
        {
            Write();
            Assert.Equal([2, 1], await Versions(t, "a"));
            Assert.False(await Missing(t, "b"));
        }, 20, interval: 200);
    }

    // ------------------------------------------------------------ code flows

    [Fact]
    public async Task AddFlow_YamlTextAndAnObject_OriginCode_SourceCode_NotReloadable()
    {
        var t = await Start((b, _) => b.AddFlow(Doc("from-text")).AddFlow(new JsonObject
        {
            ["name"] = "from-object", ["trigger"] = new JsonObject { ["type"] = "manual" },
            ["steps"] = new JsonArray(new JsonObject { ["id"] = "s", ["type"] = "set", ["values"] = new JsonObject { ["v"] = "1" } }),
        }));
        var text = await Get(t, "from-text");
        Assert.Equal((FlowOrigins.Code, "code", "code", null, true), (text.Origin, text.OriginSource, text.OriginTitle, text.OriginDetail, text.Enabled));
        var obj = await Get(t, "from-object");
        Assert.Equal((FlowOrigins.Code, "code"), (obj.Origin, obj.OriginSource));
        var rows = (await t.Host.Get("/sources")).Body!.AsArray();
        var row = Assert.Single(rows)!;
        Assert.Equal(("code", "code", "code", 2, false), (row["id"]!.GetValue<string>(), row["kind"]!.GetValue<string>(), row["mode"]!.GetValue<string>(), row["flows"]!.GetValue<int>(), row["reloadable"]!.GetValue<bool>()));
        var refused = await t.Host.Post("/sources/code/reload", "{}");
        Assert.Equal(409, refused.Code);
        Assert.Equal("not_reloadable", refused["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task EditingPublishingOrDeletingACodeFlow_Answers409CodeFlow_DuplicateMakesAnEditableCopy()
    {
        var t = await Start((b, _) => b.AddFlow(Doc("locked")));
        var flow = (await t.Host.Get("/locked")).Body!;
        var put = await t.Host.Put("/locked", $$"""{"title":"x","expectedRevision":{{flow["draftRevision"]}}}""");
        Assert.Equal((409, "code_flow"), (put.Code, put["error"]!.GetValue<string>()));
        Assert.Equal("code_flow", (await t.Host.Post("/locked/publish", "{}"))["error"]!.GetValue<string>());
        var del = await t.Host.Delete("/locked");
        Assert.Equal((409, "code_flow"), (del.Code, del["error"]!.GetValue<string>()));
        var dup = await t.Host.Post("/locked/duplicate", """{"name":"locked-copy"}""");
        Assert.Equal(201, dup.Code);
        Assert.Equal(("ui", null, "locked-copy"), (dup["origin"]!.GetValue<string>(), dup["originSource"]?.GetValue<string>(), dup["name"]!.GetValue<string>()));
        Assert.Equal(200, (await t.Host.Put("/locked-copy", $$"""{"title":"mine","expectedRevision":{{dup["draftRevision"]}}}""")).Code);
        var imported = await t.Host.Post("/import", new JsonObject { ["yaml"] = Doc("locked"), ["overwrite"] = true }.ToJsonString());
        Assert.Equal((409, "code_flow"), (imported.Code, imported["error"]!.GetValue<string>()));
    }

    [Fact]
    public async Task EnableAndDisableWorkFromTheConsole_UnlessTheDocumentHasAnEnabledKey_WhichThenDecides()
    {
        var t = await Start((b, _) => b.AddFlow(Doc("free")).AddFlow(Doc("fixed", "1", "enabled: false\n")).AddFlow(Doc("fixed-on", "1", "enabled: true\n")));
        var free = await Get(t, "free");
        Assert.Equal((true, false), (free.Enabled, free.EnabledBySource));
        var fixedOff = await Get(t, "fixed");
        Assert.Equal((false, true, 1), (fixedOff.Enabled, fixedOff.EnabledBySource, fixedOff.PublishedVersion));
        var fixedOn = await Get(t, "fixed-on");
        Assert.Equal((true, true), (fixedOn.Enabled, fixedOn.EnabledBySource));
        Assert.Equal(200, (await t.Host.Post("/free/disable")).Code);
        Assert.False((await Get(t, "free")).Enabled);
        Assert.Equal(200, (await t.Host.Post("/free/enable")).Code);
        var locked = await t.Host.Post("/fixed/enable");
        Assert.Equal((409, "code_flow"), (locked.Code, locked["error"]!.GetValue<string>()));
        Assert.Equal("code_flow", (await t.Host.Post("/fixed-on/disable"))["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task AConsoleDisable_SurvivesAReloadOfAnUnchangedFlow_AndAChangedOneKeepsIt()
    {
        var t = await Start((b, dir) =>
        {
            Put(dir, "a.flow.yaml", Doc("a"));
            b.AddDefinitionFiles(["a.flow.yaml"], new FlowFilesOptions { BaseDir = dir, Id = "f" });
        });
        await t.Service.SetEnabledAsync(Sys, "a", false);
        await t.Sources.ReloadAsync("f");
        Assert.False((await Get(t, "a")).Enabled);
        Put(t.Dir, "a.flow.yaml", Doc("a", "2"));
        await t.Sources.ReloadAsync("f");
        var after = await Get(t, "a");
        Assert.Equal((false, 2), (after.Enabled, after.PublishedVersion));
    }

    // ------------------------------------------------------------ conflicts and errors

    [Fact]
    public async Task TwoSourcesWithOneFlowName_TheSecondIsASourceErrorNamingBoth_CodeAndASourceToo()
    {
        var t = await Start((b, dir) =>
        {
            Put(dir, "one/a.flow.yaml", Doc("same"));
            Put(dir, "two/b.flow.yaml", Doc("same", "2"));
            Put(dir, "three/c.flow.yaml", Doc("coded"));
            b.AddDefinitionFiles(["one/*.flow.yaml"], new FlowFilesOptions { BaseDir = dir, Id = "one" });
            b.AddDefinitionFiles(["two/*.flow.yaml"], new FlowFilesOptions { BaseDir = dir, Id = "two", FailOnError = false });
            b.AddFlow(Doc("coded"));
            b.AddDefinitionFiles(["three/*.flow.yaml"], new FlowFilesOptions { BaseDir = dir, Id = "three", FailOnError = false });
        });
        var rows = (await t.Host.Get("/sources")).Body!.AsArray();
        JsonNode By(string id) => rows.Single(r => r!["id"]!.GetValue<string>() == id)!;
        Assert.Equal("Flows: source two: two/b.flow.yaml: the name \"same\" is also defined by source one (one/a.flow.yaml)", By("two")["error"]!.GetValue<string>());
        Assert.Equal("Flows: source three: three/c.flow.yaml: the name \"coded\" is also defined by code", By("three")["error"]!.GetValue<string>());
        Assert.Null(By("one")["error"]);
        Assert.Equal("one", (await Get(t, "same")).OriginSource);
        await Eventually(() =>
        {
            Assert.Equal(["three", "two"], t.Events.OfType("flow:source-error").Select(e => (string)e.Data["source"]!).Order().ToArray());
            return Task.CompletedTask;
        });
        Assert.All(t.Events.OfType("flow:source-error"), e => Assert.Equal(true, e.Data["startup"]));
    }

    [Fact]
    public async Task ACodeSourceVsAFlowOfTheConsoleWithTheSameName_IsASourceError_ASeedSourceIsNot()
    {
        var t = await Start((b, dir) =>
        {
            Put(dir, "a.flow.yaml", Doc("mine"));
            b.AddDefinitionFiles(["a.flow.yaml"], new FlowFilesOptions { BaseDir = dir, Id = "f", FailOnError = false });
        });
        // the file loaded first; now make a Console flow clash on a new name
        await t.Service.CreateAsync(Sys, new FlowCreateRequest { Name = JsonValue.Create("ui-flow") });
        Put(t.Dir, "a.flow.yaml", $"{Doc("mine")}---\n{Doc("ui-flow")}");
        var failure = await Assert.ThrowsAsync<FlowsException>(() => t.Sources.ReloadAsync("f"));
        Assert.Equal("Flows: source f: a.flow.yaml: the name \"ui-flow\" is also used by a flow of the Console", failure.Message);
        Assert.Equal("ui", (await Get(t, "ui-flow")).Origin);
        Assert.Equal([1], await Versions(t, "mine"));
    }

    [Fact]
    public async Task FailOnErrorAtStartup_TrueFailsTheStartWithTheMessage_FalseGoesOnWithoutThatSource()
    {
        var strict = await StartFailing((b, dir) =>
        {
            Put(dir, "bad.flow.yaml", "name: Bad Name!\n");
            b.AddDefinitionFiles(["bad.flow.yaml"], new FlowFilesOptions { BaseDir = dir, Id = "strict" });
        });
        Assert.Matches(@"^Flows: source strict: bad\.flow\.yaml: line 1, column \d+: ", strict.Message);
        var lax = await Start((b, dir) =>
        {
            Put(dir, "bad.flow.yaml", "name: Bad Name!\n");
            Put(dir, "good.flow.yaml", Doc("good"));
            b.AddDefinitionFiles(["bad.flow.yaml"], new FlowFilesOptions { BaseDir = dir, Id = "lax", FailOnError = false }).AddDefinitionFiles(["good.flow.yaml"], new FlowFilesOptions { BaseDir = dir, Id = "ok" });
        });
        Assert.True((await Get(lax, "good")).Enabled);
        Assert.NotNull(lax.Notifications.Get("flows:source:lax"));
        Assert.Null(lax.Notifications.Get("flows:source:ok"));
        var raised = await lax.Events.WaitAsync("flow:source-error");
        Assert.Equal(("lax", true), (raised.Data["source"], raised.Data["startup"]));
        var missing = await StartFailing((b, dir) => b.AddDefinitionFiles(["nope.flow.yaml"], new FlowFilesOptions { BaseDir = dir, Id = "gone" }));
        Assert.Equal("Flows: source gone: nope.flow.yaml: file not found", missing.Message);
    }

    [Fact]
    public async Task TheErrorMessage_HasTheLineAndColumnOfTheFault()
    {
        var failure = await StartFailing((b, dir) =>
        {
            Put(dir, "x/deep.flow.yaml", "name: ok\ntrigger:\n  type: manual\nsteps:\n  - id: a\n    type: set\n    values: 5\n");
            b.AddDefinitionDirectory("x", new FlowFilesOptions { BaseDir = dir, Id = "dir" });
        });
        Assert.Matches(@"^Flows: source dir: deep\.flow\.yaml: line 7, column \d+: .+", failure.Message);
    }

    [Fact]
    public async Task ASourceWhoseIdIsReserved_OrTaken_IsRefusedAtOnce()
    {
        var reserved = Assert.Throws<ArgumentException>(() => new QdFlowsBuilder().AddDefinitionSource(Custom("code", () => [])));
        Assert.Contains("reserved", reserved.Message);
        Assert.Throws<ArgumentException>(() => new QdFlowsBuilder().AddDefinitionSource(Custom("ui", () => [])));
        var taken = await StartFailing((b, _) => b.AddDefinitionSource(Custom("x", () => [])).AddDefinitionSource(Custom("x", () => [])));
        Assert.Contains("already taken", taken.Message);
    }

    // ------------------------------------------------------------ seed sources

    [Fact]
    public async Task ASeedSource_ImportsAFlowOnce_AndLeavesLaterEditsAlone_ADeletedSeedIsNotRecreated()
    {
        var t = await Start((b, dir) =>
        {
            Put(dir, "s.flow.yaml", Doc("seeded"));
            b.AddDefinitionFiles(["s.flow.yaml"], new FlowFilesOptions { BaseDir = dir, Id = "seed", Title = "Seeds", Mode = DefinitionMode.Seed });
        });
        var flow = await Get(t, "seeded");
        Assert.Equal((FlowOrigins.Ui, "seed", "Seeds", "s.flow.yaml", null, false), (flow.Origin, flow.OriginSource, flow.OriginTitle, flow.OriginDetail, flow.PublishedVersion, flow.Enabled));
        // editable like any flow
        await t.Service.SaveDraftAsync(Sys, "seeded", new FlowSaveRequest { Title = JsonValue.Create("edited"), ExpectedRevision = JsonValue.Create(flow.DraftRevision) });
        Put(t.Dir, "s.flow.yaml", Doc("seeded", "2").Replace("seeded title", "from file"));
        await t.Sources.ReloadAsync("seed");
        Assert.Equal("edited", (await Get(t, "seeded")).Title);
        await t.Service.RemoveAsync(Sys, "seeded");
        await t.Sources.ReloadAsync("seed");
        Assert.True(await Missing(t, "seeded"));
        var row = (await t.Host.Get("/sources")).Body!.AsArray()[1]!;
        Assert.Equal(("seed", "seed", 1), (row["id"]!.GetValue<string>(), row["mode"]!.GetValue<string>(), row["flows"]!.GetValue<int>()));
    }

    [Fact]
    public async Task ASeededFlowTheDocumentMarksEnabled_IsPublishedAndEnabledOnce_ASeedNameOwnedByCodeIsSkipped()
    {
        var t = await Start((b, dir) =>
        {
            Put(dir, "s.flow.yaml", $"{Doc("on", "1", "enabled: true\n")}---\n{Doc("taken")}");
            b.AddFlow(Doc("taken", "9"));
            b.AddDefinitionFiles(["s.flow.yaml"], new FlowFilesOptions { BaseDir = dir, Id = "seed", Mode = DefinitionMode.Seed });
        });
        var on = await Get(t, "on");
        Assert.Equal((FlowOrigins.Ui, true, 1), (on.Origin, on.Enabled, on.PublishedVersion));
        var taken = await Get(t, "taken");
        Assert.Equal((FlowOrigins.Code, "code"), (taken.Origin, taken.OriginSource));
    }

    private async Task<IHost> StartEntry(string dir, Action<QdBuilder> configure)
    {
        var host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(s => s.AddControllers().AddQd(qd =>
            {
                qd.AllowAnonymousAdmin();
                qd.ConfigureServerPlugins(o => o.DataDir = dir);
                configure(qd);
            }));
            web.Configure(app =>
            {
                app.UseRouting();
                app.UseEndpoints(e => e.MapControllers());
                app.UseQd();
            });
        }).StartAsyncOrDispose();
        _entryHosts.Add(host);
        await host.Services.GetRequiredService<QdConfigRegistry>().ReadyAsync();
        return host;
    }

    private static async Task<JsonNode?> Call(IHost host, HttpMethod method, string path, string? body = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (body != null) request.Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
        var response = await host.GetTestClient().SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{method} {path}: {(int)response.StatusCode} {text}");
        return text.Length == 0 ? null : JsonNode.Parse(text);
    }

    [Fact]
    public async Task TheSeededNames_AreKeptInTheStateDirectoryWithADatabaseStore_ARestartDoesNotRecreateADeletedSeed()
    {
        var dir = Tmp();
        void Configure(QdBuilder qd)
        {
            qd.AddPlugin<FlowsEfCorePluginEntry>(new { connectionString = "flows.db" });
            qd.AddPlugin<FlowsPluginEntry>(new { definitionFiles = new[] { "defs/s.flow.yaml" }, definitionMode = "seed" });
        }
        Put(dir, "defs/s.flow.yaml", Doc("once"));
        var first = await StartEntry(dir, Configure);
        var flow = await Call(first, HttpMethod.Get, $"{Api}/flows/once");
        Assert.Equal("ui", flow!["origin"]!.GetValue<string>());
        await Call(first, HttpMethod.Delete, $"{Api}/flows/once");
        await first.StopAsync();
        _entryHosts.Remove(first);
        first.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        var second = await StartEntry(dir, Configure);
        var list = await Call(second, HttpMethod.Get, $"{Api}/flows");
        Assert.Empty(list!["items"]!.AsArray());
        var seeded = Directory.GetFiles(dir, "seeded.json", SearchOption.AllDirectories).Single();
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"seeded:settings.files":["once"]}"""), JsonNode.Parse(File.ReadAllText(seeded))));
    }

    private const string Api = "/api/v1/qd";

    // ------------------------------------------------------------ plugin sources and packages

    private sealed class TestProvider(string pluginId) : IFlowDefinitionSourceProvider
    {
        public string PluginId => pluginId;
        public List<IDefinitionSource<FlowSourceItem>> Items { get; } = [];
        public IEnumerable<IDefinitionSource<FlowSourceItem>> Sources => [.. Items];
    }

    [Fact]
    public async Task ASourceSharedByAnotherPlugin_IsLoaded_AlsoWhenThePluginChangesLater()
    {
        var acme = new TestProvider("acme");
        acme.Items.Add(Custom("shared", () => [FlowSourceItem.FromText(Doc("shared-flow"), "shared.yaml")], title: "Shared"));
        var later = new TestProvider("later");
        var t = await Start(qd: c =>
        {
            c.Services.AddSingleton<IFlowDefinitionSourceProvider>(acme);
            c.Services.AddSingleton<IFlowDefinitionSourceProvider>(later);
        });
        var shared = await Get(t, "shared-flow");
        Assert.Equal(("shared", "Shared", FlowOrigins.Code), (shared.OriginSource, shared.OriginTitle, shared.Origin));
        // a source that comes later
        var definition = new JsonObject
        {
            ["name"] = "later-flow", ["trigger"] = new JsonObject { ["type"] = "manual" },
            ["steps"] = new JsonArray(new JsonObject { ["id"] = "s", ["type"] = "set", ["values"] = new JsonObject { ["v"] = "1" } }),
        };
        later.Items.Add(Custom("later", () => [FlowSourceItem.FromDefinition(definition.DeepClone(), "later")]));
        var bus = t.Host.Service<IQdEventBus>();
        await bus.PublishAsync("server:plugins-changed", new Dictionary<string, object?>());
        await Eventually(async () => Assert.False(await Missing(t, "later-flow")));
        // the plugin goes away: its flows are missing
        later.Items.Clear();
        await bus.PublishAsync("server:plugins-changed", new Dictionary<string, object?>());
        await Eventually(async () => Assert.True((await Get(t, "later-flow")).Missing));
    }

    [Fact]
    public async Task APackagesFlowsFolder_IsLoadedByAddPackageFlows_ADirectoryWithAFlowsFolder_OrTheDirectoryItself()
    {
        var t = await Start((b, dir) =>
        {
            Put(dir, "pkg/flows/p.flow.yaml", Doc("from-pkg"));
            Put(dir, "pkg/README.md", "x");
            Put(dir, "plain/q.flow.yaml", Doc("from-plain"));
            b.AddPackageFlows(Path.Combine(dir, "pkg")).AddPackageFlows(Path.Combine(dir, "plain"));
        });
        var pkg = await Get(t, "from-pkg");
        Assert.Equal(("embedded.pkg", "p.flow.yaml", FlowOrigins.Code), (pkg.OriginSource, pkg.OriginDetail, pkg.Origin));
        Assert.Equal("embedded.plain", (await Get(t, "from-plain")).OriginSource);
    }

    // ------------------------------------------------------------ API, commands and MCP

    [Fact]
    public async Task GetSourcesRowsAndPostReload_BothNeedFlowsAdmin()
    {
        var t = await Start((b, dir) =>
        {
            Put(dir, "a.flow.yaml", Doc("a"));
            b.AddDefinitionFiles(["a.flow.yaml"], new FlowFilesOptions { BaseDir = dir, Id = "f", Title = "Files" });
        });
        var rows = (await t.Host.Get("/sources")).Body!.AsArray();
        Assert.Equal(["code", "f"], rows.Select(r => r!["id"]!.GetValue<string>()).ToArray());
        var row = rows[1]!;
        Assert.Equal(("f", "Files", "files", "code", 1, true), (row["id"]!.GetValue<string>(), row["title"]!.GetValue<string>(), row["kind"]!.GetValue<string>(), row["mode"]!.GetValue<string>(), row["flows"]!.GetValue<int>(), row["reloadable"]!.GetValue<bool>()));
        Assert.False(string.IsNullOrEmpty(row["lastLoadedAt"]?.GetValue<string>()));
        var reloaded = await t.Host.Post("/sources/f/reload", "{}");
        Assert.Equal(200, reloaded.Code);
        Assert.Equal(("f", 1), (reloaded["id"]!.GetValue<string>(), reloaded["flows"]!.GetValue<int>()));
        Assert.Equal(404, (await t.Host.Post("/sources/ghost/reload", "{}")).Code);
        var reader = new QdPrincipal("ann", "ann", ["flows:read"]);
        Assert.Contains("flows:admin", Assert.Throws<FlowsException>(() => t.Service.ListSources(reader)).Message);
        Assert.Equal(403, (await Assert.ThrowsAsync<FlowsException>(() => t.Service.ReloadSourceAsync(reader, "f"))).Status);
        var asReader = FlowsApiHost.User("ann", "flows:read");
        Assert.Equal(403, (await t.Host.Get("/sources", asReader)).Code);
        Assert.Equal(403, (await t.Host.Post("/sources/f/reload", "{}", asReader)).Code);
        Assert.Equal(200, (await t.Host.Get("/sources", FlowsApiHost.User("root", FlowsApiHost.All))).Code);
        Put(t.Dir, "a.flow.yaml", "name: ???\n");
        var bad = await t.Host.Post("/sources/f/reload", "{}");
        Assert.Equal((422, "source_error", "f"), (bad.Code, bad["error"]!.GetValue<string>(), bad["source"]!.GetValue<string>()));
    }

    [Fact]
    public async Task TheReload_IsAuditedAsFlowsSourceReload()
    {
        var entries = new List<AuditEntry>();
        var t = await Start((b, dir) =>
        {
            Put(dir, "a.flow.yaml", Doc("a"));
            b.AddDefinitionFiles(["a.flow.yaml"], new FlowFilesOptions { BaseDir = dir, Id = "f" }).SetAudit((e, _) =>
            {
                lock (entries) entries.Add(e);
                return Task.CompletedTask;
            });
        });
        await t.Service.ReloadSourceAsync(Sys, "f");
        lock (entries) Assert.Contains("flows.source.reload", entries.Select(e => e.Event));
    }

    [Fact]
    public async Task FlowsSourcesAndFlowsSourcesReloadId_Terminal_FlowsSourcesMcp()
    {
        var t = await Start((b, dir) =>
        {
            Put(dir, "a.flow.yaml", Doc("a"));
            b.AddDefinitionFiles(["a.flow.yaml"], new FlowFilesOptions { BaseDir = dir, Id = "f" });
        }, qd: c => c.AddMcp());
        async Task<(int Exit, string Text)> Run(string line)
        {
            var (_, text, body) = await ConfigCommands.RunAsync(t.Host.Client, t.Host.Service<ICliCommandRegistry>(), line);
            return (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("exitCode", out var e) ? e.GetInt32() : -1, text);
        }
        var listed = await Run("flows sources");
        Assert.Equal(0, listed.Exit);
        Assert.Contains("code", listed.Text);
        Assert.Contains("files", listed.Text);
        var json = JsonNode.Parse((await Run("flows sources --json")).Text)!.AsArray();
        Assert.Equal(["code", "f"], json.Select(r => r!["id"]!.GetValue<string>()).ToArray());
        var reloaded = await Run("flows sources reload f");
        Assert.Contains("Source f reloaded: 1 flow(s).", reloaded.Text);
        var missing = await Run("flows sources reload ghost");
        Assert.Equal(1, missing.Exit);
        var provider = t.Host.Host.Services.GetServices<IMcpToolProvider>().OfType<FlowsMcpToolProvider>().Single();
        var tool = (await provider.GetToolsAsync(new McpToolContext(Sys, t.Host.Host.Services), CancellationToken.None)).Single(x => x.Name == "flows_sources");
        Assert.Equal(["flows:admin"], tool.RequiredPermissions);
        var result = await tool.CallAsync(new JsonObject(), new McpToolContext(Sys, t.Host.Host.Services), CancellationToken.None);
        Assert.False(result.IsError);
        Assert.Contains("f (files, code): 1 flow(s)", result.Text);
    }

    // ------------------------------------------------------------ settings (plugin entry)

    private static async Task<string[]> NamesOf(IHost host) =>
        [.. (await Call(host, HttpMethod.Get, $"{Api}/flows?size=100"))!["items"]!.AsArray().Select(i => i!["name"]!.GetValue<string>()).Order()];

    private static Task SetSettings(IHost host, Dictionary<string, JsonNode?> changes) =>
        host.Services.GetRequiredService<IQdConfigService>().UpdateAsync("flows", "settings", new QdConfigUpdateRequest { Changes = changes }, new QdConfigContext(null, _ => true));

    [Fact]
    public async Task DefinitionFilesAndDefinitionDirectory_RelativeToTheDataDirectory_Mode_RebuiltLiveWhenASettingChanges()
    {
        var dir = Tmp();
        var host = await StartEntry(dir, qd => qd.AddPlugin<FlowsPluginEntry>());
        Assert.Empty(await NamesOf(host));
        Put(dir, "defs/a.flow.yaml", Doc("a"));
        Put(dir, "drop/b.flow.yaml", Doc("b"));
        await SetSettings(host, new() { ["definitionFiles"] = new JsonArray("defs/*.flow.yaml") });
        await Eventually(async () => Assert.Equal(["a"], await NamesOf(host)));
        var a = (await Call(host, HttpMethod.Get, $"{Api}/flows/a"))!;
        Assert.Equal(("code", "settings.files", "defs/a.flow.yaml"), (a["origin"]!.GetValue<string>(), a["originSource"]!.GetValue<string>(), a["originDetail"]!.GetValue<string>()));
        await SetSettings(host, new() { ["definitionDirectory"] = "drop" });
        await Eventually(async () => Assert.Equal(["a", "b"], await NamesOf(host)));
        await SetSettings(host, new() { ["definitionMode"] = "seed" });
        await Eventually(async () => Assert.Equal("ui", (await Call(host, HttpMethod.Get, $"{Api}/flows/b"))!["origin"]!.GetValue<string>()));
        var sources = (await Call(host, HttpMethod.Get, $"{Api}/flows/sources"))!.AsArray().Select(s => s!["id"]!.GetValue<string>()).ToArray();
        Assert.Equal(["code", "settings.files", "settings.directory"], sources);
    }

    [Fact]
    public async Task ABadFileNamedByASetting_DoesNotStopTheServerFromStarting()
    {
        var dir = Tmp();
        Put(dir, "defs/bad.flow.yaml", "name: Bad Name!\n");
        var host = await StartEntry(dir, qd => qd.AddPlugin<FlowsPluginEntry>(new { definitionFiles = new[] { "defs/bad.flow.yaml" } }));
        var plugins = host.Services.GetRequiredService<QdServerPlugins>();
        await plugins.CheckSettingsAsync();
        var state = plugins.States().Single(s => s.Name == "flows");
        Assert.Equal(QdServerPluginStatuses.Loaded, state.Status);
        var rows = (await Call(host, HttpMethod.Get, $"{Api}/flows/sources"))!.AsArray();
        Assert.Matches(@"^Flows: source settings\.files: defs/bad\.flow\.yaml: line 1", rows.Single(r => r!["id"]!.GetValue<string>() == "settings.files")!["error"]!.GetValue<string>());
    }
}
