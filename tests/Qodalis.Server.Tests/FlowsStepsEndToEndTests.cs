using Microsoft.AspNetCore.Hosting;
using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Actions;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Abstractions.Commands;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Events;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Plugin.Flows.EfCore;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Config;

namespace Qodalis.Server.Tests;

/// <summary>
/// The service, the engine, the worker and the triggers together with the REAL action steps (a command through the server's executor, an HTTP call to a
/// local server, publishing an event, a notification) on the real clock with short intervals, on the memory store and on EF Core with SQLite
/// (ported from the end to end part of the Node <c>flows-steps</c> tests).
/// </summary>
public sealed class FlowsStepsEndToEndTests
{
    private sealed class Live : IAsyncDisposable
    {
        private readonly ServiceProvider? _provider;
        private readonly string? _file;
        private readonly ConfigTestHost _host;
        public readonly IFlowsStore Store;
        public readonly QdEventBus Bus = new();
        public readonly EventRecorder Events;
        public readonly FlowsFakeNotifications Notifications = new();
        public readonly FlowStepRegistry Registry = new();
        public readonly FlowsFakeJobRegistry Jobs = new();
        public readonly List<AuditEntry> Audits = [];
        public readonly List<string> Ran;
        public readonly FlowTriggers Triggers;
        public readonly FlowWorker Worker;
        public readonly FlowsService Service;

        public Live(string kind, ConfigTestHost host, List<string> ran, HttpActionDeps? http)
        {
            _host = host;
            Ran = ran;
            if (kind == "sqlite")
            {
                _file = Path.Combine(Path.GetTempPath(), $"qd-flows-steps-{Guid.NewGuid():N}.db");
                var services = new ServiceCollection();
                services.AddLogging();
                services.AddControllers().AddQd(qd => qd.AddFlowsEfCore(o => o.UseSqlite($"Data Source={_file}")));
                _provider = services.BuildServiceProvider();
                Store = _provider.GetRequiredService<IFlowsStore>();
            }
            else
            {
                Store = new InMemoryFlowsStore();
            }
            Events = new EventRecorder(Bus);
            var catalog = new QdEventCatalog();
            FlowBuiltInSteps.Register(Registry, () => true, new FlowStepDeps
            {
                Executor = host.Service<ICliPluginCommandExecutor>(),
                Http = new FlowHttpDeps { Action = http ?? new HttpActionDeps { AllowPrivate = false } },
                EventBus = Bus,
                Catalog = catalog,
                Notifications = () => Notifications,
            });
            var compiled = new CompiledCache(Registry);
            var settings = new FlowsServiceSettings { MaxRunSeconds = 60, WorkerIntervalMs = 20, MaxParallelRuns = 10 };
            FlowWorker? worker = null;
            var engine = new FlowEngine(new FlowEngineOptions
            {
                Store = Store, Registry = Registry, Compiled = compiled, EventBus = Bus, Settings = settings, Wake = after => worker?.Wake(after),
            });
            Triggers = new FlowTriggers(new FlowTriggersOptions
            {
                Store = Store, EventBus = Bus, Jobs = Jobs, IndexCheck = TimeSpan.FromMilliseconds(200), FullReconcile = TimeSpan.FromSeconds(5), WriterCoalesce = TimeSpan.FromMilliseconds(2),
                Audit = (entry, _) =>
                {
                    lock (Audits) Audits.Add(entry);
                    return Task.CompletedTask;
                },
                Wake = () => worker?.Wake(),
            });
            Worker = worker = new FlowWorker(new FlowWorkerOptions
            {
                Store = Store, Engine = engine, Settings = settings, Limits = id => Triggers.Index.Limits(id) ?? compiled.MaxConcurrentRuns(id),
            });
            Service = new FlowsService(new FlowsServiceOptions
            {
                Store = Store, Registry = Registry, EventBus = Bus, HasPermission = _ => true, Settings = settings, OnRunQueued = () => Worker.Wake(),
            });
        }

        public static async Task<Live> StartAsync(string kind, HttpActionDeps? http = null)
        {
            var (host, ran) = await FlowsStepsHelpers.CommandServerAsync();
            var live = new Live(kind, host, ran, http);
            await live.Store.ReadyAsync();
            await live.Triggers.StartAsync();
            await live.Worker.StartAsync(CancellationToken.None);
            return live;
        }

        public async Task<List<FlowRunListRow>> RunsAsync(string flowId) => [.. (await Store.ListRunsAsync(new FlowRunQuery { FlowId = flowId, Paging = new FlowPageRequest(1, 100) })).Items];

        public int Refusals
        {
            get
            {
                lock (Audits) return Audits.Count(a => a.Event == "flows.trigger.refused");
            }
        }

        public async Task<FlowView> PublishAsync(string name, JsonObject definition, bool enable = true)
        {
            var flow = await Service.CreateAsync(FlowsService.SystemCaller, new FlowCreateRequest { Name = name, Definition = definition });
            await Service.PublishAsync(FlowsService.SystemCaller, flow.Id);
            if (enable)
            {
                await Service.SetEnabledAsync(FlowsService.SystemCaller, flow.Id, true);
                // The index follows the flow's events a moment later: an event or a firing at once would be missed. The index is rebuilt first and the schedule jobs are
                // registered after it, so the index alone is not "ready": the sync that follows the change has to end (SyncAsync joins the one that runs and asks for another)
                await WaitUntil(() => Task.FromResult(Triggers.Index.Get(flow.Id) != null));
                await Triggers.SyncAsync();
            }
            return flow;
        }

        public async Task<FlowRunView> FinishedAsync(string runId) =>
            await Service.WaitForRunAsync(FlowsService.SystemCaller, runId, new FlowWaitOptions { Timeout = TimeSpan.FromSeconds(20), Poll = TimeSpan.FromMilliseconds(10) });

        public async ValueTask DisposeAsync()
        {
            await Triggers.DisposeAsync();
            await Worker.StopAsync(CancellationToken.None);
            Worker.Dispose();
            if (_provider != null) await _provider.DisposeAsync();
            await _host.DisposeAsync();
            if (_file != null)
            {
                SqliteConnection.ClearAllPools();
                File.Delete(_file);
            }
        }
    }

    private static JsonObject J(string json) => (JsonObject)JsonNode.Parse(json)!;

    private static async Task WaitUntil(Func<Task<bool>> condition, int timeoutMs = 15_000)
    {
        var watch = Stopwatch.StartNew();
        while (!await condition())
        {
            Assert.True(watch.ElapsedMilliseconds < timeoutMs, "the condition did not become true");
            await Task.Delay(10);
        }
    }

    private static JsonObject Node(string id, string type, string config) => new() { ["id"] = id, ["type"] = type, ["config"] = J(config) };

    private static JsonObject Edge(string id, string from, string to, string port = "out") => new() { ["id"] = id, ["from"] = from, ["to"] = to, ["port"] = port };

    private static JsonObject Def(JsonObject[] nodes, JsonObject[] edges, string? permissions = null)
    {
        var definition = new JsonObject { ["schema"] = 1, ["nodes"] = new JsonArray([.. nodes]), ["edges"] = new JsonArray([.. edges]) };
        if (permissions != null) definition["permissions"] = JsonNode.Parse(permissions);
        return definition;
    }

    // ------------------------------------------------------------------ hello, event chain, loop

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    public async Task Hello_Manual_Set_Notify_End_WithAnOutput(string store)
    {
        await using var e = await Live.StartAsync(store);
        var flow = await e.PublishAsync("hello", Def(
            [
                Node("trigger", "trigger.manual", """{"inputSchema":{"type":"object","properties":{"name":{"type":"string"}}}}"""),
                Node("greeting", "control.set", """{"values":{"text":"Hello, {{ coalesce(trigger.input.name, 'world') }}!"}}"""),
                Node("tell", "action.notify", """{"title":"Flows demo","message":"{{ vars.text }}"}"""),
                Node("done", "control.end", """{"output":{"greeting":"{{ vars.text }}"}}"""),
            ],
            [Edge("e1", "trigger", "greeting"), Edge("e2", "greeting", "tell"), Edge("e3", "tell", "done")]), enable: false);
        var runId = await e.Service.StartRunAsync(flow.Id, new FlowRunRequest { Input = J("""{"name":"Ana"}""") }, FlowsService.SystemCaller);
        var run = await e.FinishedAsync(runId);
        Assert.Equal(FlowRunStatuses.Completed, run.Status);
        Assert.Equal("Hello, Ana!", (string?)run.Output!["greeting"]);
        var note = e.Notifications.ByKey[$"flows:{flow.Id}:tell"];
        Assert.Equal("flows.notify", note.Kind);
        Assert.Equal("Hello, Ana!", note.Message);
        Assert.Equal("Flows demo", note.Title);
        Assert.Equal("info", note.Severity);
        var second = await e.FinishedAsync(await e.Service.StartRunAsync(flow.Id, new FlowRunRequest(), FlowsService.SystemCaller));
        Assert.Equal("Hello, world!", (string?)second.Output!["greeting"]);
        Assert.Single(e.Notifications.ByKey);
        Assert.Equal("Hello, world!", e.Notifications.ByKey[$"flows:{flow.Id}:tell"].Message);
        var rows = (await e.Store.ListStepsAsync(runId, new FlowPageRequest(1, 10))).Items.Select(r => (r.NodeId, r.Status)).ToList();
        Assert.Equal([("greeting", "completed"), ("tell", "completed"), ("done", "completed")], rows);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    public async Task AnEventFlow_If_Command_PublishEvent_RealSteps_ThePublishedEventCarriesTheChain(string store)
    {
        await using var e = await Live.StartAsync(store);
        var flow = await e.PublishAsync("check-order", Def(
            [
                Node("trigger", "trigger.event", """{"event":"shop:order","filter":"data.total > 100"}"""),
                Node("size", "control.if", """{"condition":"trigger.data.total > 500"}"""),
                Node("big", "action.command", """{"command":"echo big {{ trigger.data.id }}"}"""),
                Node("small", "action.command", """{"command":"echo small {{ trigger.data.id }}"}"""),
                Node("announce", "action.publishEvent", """{"event":"shop:checked","data":{"id":"{{ trigger.data.id }}","said":"{{ coalesce(steps.small.output.text, steps.big.output.text) }}"}}"""),
                Node("done", "control.end", "{}"),
            ],
            [Edge("e1", "trigger", "size"), Edge("e2", "size", "big", "true"), Edge("e3", "size", "small", "false"), Edge("e4", "big", "announce"), Edge("e5", "small", "announce"), Edge("e6", "announce", "done")],
            """["commands:execute","events:publish"]"""));
        await e.Bus.PublishAsync("shop:order", new Dictionary<string, object?> { ["id"] = "A1", ["total"] = 50 }, null, new Qodalis.Server.Abstractions.Events.QdEventPublishOptions(null, "shop"));
        await e.Bus.PublishAsync("shop:order", new Dictionary<string, object?> { ["id"] = "B2", ["total"] = 250 }, null, new Qodalis.Server.Abstractions.Events.QdEventPublishOptions(null, "shop", "chain-7", null, 2));
        await e.Bus.PublishAsync("shop:order", new Dictionary<string, object?> { ["id"] = "C3", ["total"] = 900 }, null, new Qodalis.Server.Abstractions.Events.QdEventPublishOptions(null, "shop"));
        await WaitUntil(() => Task.FromResult(e.Events.OfType("shop:checked").Count == 2));
        Assert.Equal(["echo big C3", "echo small B2"], e.Ran.Where(r => r.StartsWith("echo", StringComparison.Ordinal)).Order().ToList());
        var checkedEvents = e.Events.OfType("shop:checked");
        var chained = checkedEvents.Single(x => ((System.Text.Json.JsonElement)x.Data["id"]!).GetString() == "B2");
        Assert.Equal("flows", chained.Source);
        Assert.Equal("chain-7", chained.CorrelationId);
        Assert.Equal(3, chained.Hops);
        Assert.Equal("small B2", ((System.Text.Json.JsonElement)chained.Data["said"]!).GetString());
        var cause = e.Events.OfType("shop:order").Single(x => Convert.ToString(x.Data["id"]) == "B2");
        Assert.Equal(cause.Id, chained.CausationId);
        await WaitUntil(async () =>
        {
            var runs = await e.RunsAsync(flow.Id);
            return runs.Count == 2 && runs.All(r => FlowRunStatuses.Finished.Contains(r.Status));
        });
        Assert.Equal(2, (await e.RunsAsync(flow.Id)).Count);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    public async Task AFlowThatListensToItsOwnPublishedEventIsStoppedByTheHopsLimitAfter8Rounds_RealPublishStep(string store)
    {
        await using var e = await Live.StartAsync(store);
        var flow = await e.PublishAsync("echo-loop", Def(
            [Node("trigger", "trigger.event", """{"event":"loop:ping"}"""), Node("again", "action.publishEvent", """{"event":"loop:ping","data":{"round":"{{ trigger.data.round + 1 }}"}}""")],
            [Edge("e1", "trigger", "again")], """["events:publish"]"""));
        await e.Bus.PublishAsync("loop:ping", new Dictionary<string, object?> { ["round"] = 0 }, null, new Qodalis.Server.Abstractions.Events.QdEventPublishOptions(null, "test"));
        await WaitUntil(async () => e.Refusals == 1 && (await e.RunsAsync(flow.Id)) is { Count: 8 } runs && runs.All(r => FlowRunStatuses.Finished.Contains(r.Status)));
        await Task.Delay(300);
        var all = await e.RunsAsync(flow.Id);
        Assert.Equal(8, all.Count);
        Assert.Equal(Enumerable.Range(0, 9), e.Events.OfType("loop:ping").Select(x => x.Hops).Order());
        Assert.Equal(1, e.Refusals);
        Assert.All(all, r => Assert.Equal(FlowRunStatuses.Completed, r.Status));
    }

    // ------------------------------------------------------------------ a schedule flow with http, switch and an error branch

    private sealed class WeatherServer : IAsyncDisposable
    {
        private readonly WebApplication _app;
        public string Base { get; }

        private WeatherServer(WebApplication app, string baseUrl)
        {
            _app = app;
            Base = baseUrl;
        }

        public static async Task<WeatherServer> StartAsync()
        {
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            var app = builder.Build();
            app.Run(async ctx =>
            {
                if (ctx.Request.Path == "/warn")
                {
                    ctx.Response.ContentType = "application/json";
                    await ctx.Response.WriteAsync("""{"level":"warn"}""");
                }
                else
                {
                    ctx.Response.StatusCode = 503;
                    await ctx.Response.WriteAsync("down");
                }
            });
            await app.StartAsync();
            return new WeatherServer(app, app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First().TrimEnd('/'));
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

    private static JsonObject Weather(string baseUrl, string path, int retries = 0)
    {
        var def = Def(
            [
                Node("trigger", "trigger.schedule", """{"cron":"0 7 * * *","timeZone":"Europe/Chisinau"}"""),
                Node("forecast", "action.http", "{\"url\":\"" + baseUrl + "{{ vars.path }}\"}"),
                Node("level", "control.switch", """{"value":"steps.forecast.output.body.level","cases":["ok","warn"]}"""),
                Node("fine", "control.set", """{"values":{"verdict":"fine"}}"""),
                Node("watch", "control.set", """{"values":{"verdict":"watch out"}}"""),
                Node("other", "control.set", """{"values":{"verdict":"unknown"}}"""),
                Node("failed", "control.set", """{"values":{"verdict":"no data: {{ steps.forecast.error.code }}"}}"""),
            ],
            [
                Edge("e1", "trigger", "forecast"), Edge("e2", "forecast", "level"), Edge("e3", "forecast", "failed", "error"),
                Edge("e4", "level", "fine", "case:ok"), Edge("e5", "level", "watch", "case:warn"), Edge("e6", "level", "other", "default"),
            ], """["http:request"]""");
        def["variables"] = J($$"""{"path":"{{path}}"}""");
        ((JsonObject)((JsonArray)def["nodes"]!)[1]!)["policy"] = J($$"""{"retries":{{retries}},"retryDelay":"1s"}""");
        return def;
    }

    private static readonly HttpActionDeps Local = new() { AllowPrivate = true };

    /// <summary>
    /// The trigger index knows a flow before its schedule job is registered (the sync rebuilds the index, then reconciles the jobs): a test that fires the job as soon as the
    /// index has the flow reached a missing job once in a while (KeyNotFoundException). With a registry that takes 300 ms to register it fails every time unless the publish
    /// waits for the sync to finish.
    /// </summary>
    [Fact]
    public async Task APublishedScheduleFlow_HasItsJobWhenThePublishReturns_EvenWhenTheRegistryIsSlow()
    {
        await using var server = await WeatherServer.StartAsync();
        await using var e = await Live.StartAsync("memory", Local);
        e.Jobs.RegisterDelay = TimeSpan.FromMilliseconds(300);
        var flow = await e.PublishAsync("weather-slow-registry", Weather(server.Base, "/warn"));
        Assert.True(e.Jobs.IsRegistered($"flows:{flow.Id}"));
        var run = await e.FinishedAsync((string)(await e.Jobs.FireAsync(flow.Id))["runId"]!);
        Assert.Equal(FlowRunStatuses.Completed, run.Status);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    public async Task AScheduleFlow_TheScheduleFires_TheAnswerIsSwitchedOn_AFailingCallTakesTheErrorBranch(string store)
    {
        await using var server = await WeatherServer.StartAsync();
        await using var e = await Live.StartAsync(store, Local);
        var good = await e.PublishAsync("weather-good", Weather(server.Base, "/warn"));
        var bad = await e.PublishAsync("weather-bad", Weather(server.Base, "/down"));
        var goodRun = await e.FinishedAsync((string)(await e.Jobs.FireAsync(good.Id))["runId"]!);
        Assert.Equal(FlowRunStatuses.Completed, goodRun.Status);
        Assert.Equal("watch out", (string?)goodRun.State!["vars"]!["verdict"]);
        Assert.Equal("schedule", (string?)goodRun.Trigger!["kind"]);
        var badRun = await e.FinishedAsync((string)(await e.Jobs.FireAsync(bad.Id))["runId"]!);
        Assert.Equal(FlowRunStatuses.Completed, badRun.Status);
        Assert.Equal("no data: http_status", (string?)badRun.State!["vars"]!["verdict"]);
        // The answer of a failed call is in the state too, so the error branch can read it
        var forecast = badRun.State["steps"]!["forecast"]!;
        Assert.Equal("http_status", (string?)forecast["error"]!["code"]);
        Assert.Equal("HTTP 503", (string?)forecast["error"]!["message"]);
        Assert.Equal(503, (int?)forecast["output"]!["status"]);
        Assert.NotNull(forecast["output"]!["headers"]);
        Assert.Equal("down", (string?)forecast["output"]!["body"]);
        var rows = (await e.Store.ListStepsAsync(badRun.Id, new FlowPageRequest(1, 10))).Items.ToList();
        Assert.Equal("forecast", rows[0].NodeId);
        Assert.Equal("failed", rows[0].Status);
        Assert.Equal(503, (int?)rows[0].Output!["status"]);
        Assert.Equal("down", (string?)rows[0].Output!["body"]);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    public async Task AnErrorBranchReadsTheStatusAndTheBodyOfTheFailedAnswerAndTheErrorCode(string store)
    {
        await using var server = await WeatherServer.StartAsync();
        await using var e = await Live.StartAsync(store, Local);
        var def = Weather(server.Base, "/down");
        ((JsonArray)def["nodes"]!).Add(Node("peek", "control.if", """{"condition":"steps.forecast.output.status == 503 && steps.forecast.output.body == 'down' && steps.forecast.error.code == 'http_status'"}"""));
        ((JsonArray)def["nodes"]!).Add(Node("seen", "control.set", """{"values":{"saw":"the body","status":"{{ steps.forecast.output.status }}","error":"{{ steps.forecast.error.message }}"}}"""));
        foreach (var edge in (JsonArray)def["edges"]!) if ((string?)edge!["id"] == "e3") edge["to"] = "peek";
        ((JsonArray)def["edges"]!).Add(Edge("e7", "peek", "seen", "true"));
        var flow = await e.PublishAsync("weather-peek", def);
        var run = await e.FinishedAsync((string)(await e.Jobs.FireAsync(flow.Id))["runId"]!);
        Assert.Equal(FlowRunStatuses.Completed, run.Status);
        Assert.Equal("the body", (string?)run.State!["vars"]!["saw"]);
        Assert.Equal(503, (int?)run.State["vars"]!["status"]);
        Assert.Equal("HTTP 503", (string?)run.State["vars"]!["error"]);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    public async Task ARetryOfAFailingCallGivesUpWithTheErrorBranch(string store)
    {
        await using var server = await WeatherServer.StartAsync();
        await using var e = await Live.StartAsync(store, Local);
        var flow = await e.PublishAsync("weather-retry", Weather(server.Base, "/down", 1));
        var run = await e.FinishedAsync((string)(await e.Jobs.FireAsync(flow.Id))["runId"]!);
        Assert.Equal("no data: http_status", (string?)run.State!["vars"]!["verdict"]);
        var row = (await e.Store.ListStepsAsync(run.Id, new FlowPageRequest(1, 10))).Items.First();
        Assert.Equal("failed", row.Status);
        Assert.Equal(2, row.Attempt);
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("sqlite")]
    public async Task AFlowThatDoesNotGrantWhatAStepNeedsFailsWithPermissionDeniedAndIsNotRetried(string store)
    {
        await using var e = await Live.StartAsync(store);
        var def = Def(
            [Node("trigger", "trigger.manual", "{}"), Node("say", "action.command", """{"command":"echo hi"}""")],
            [Edge("e1", "trigger", "say")]);
        ((JsonObject)((JsonArray)def["nodes"]!)[1]!)["policy"] = J("""{"retries":2,"retryDelay":"1s"}""");
        var flow = await e.Service.CreateAsync(FlowsService.SystemCaller, new FlowCreateRequest { Name = "no-perm", Definition = def });
        // Publishing refuses it (the definition must grant commands:execute); a version that predates the rule is simulated
        var refused = await Assert.ThrowsAsync<FlowsException>(() => e.Service.PublishAsync(FlowsService.SystemCaller, flow.Id));
        Assert.Equal("invalid_definition", refused.Code);
        var now = FlowTime.Iso(DateTimeOffset.UtcNow);
        await e.Store.InsertVersionAsync(new FlowVersionRecord { FlowId = flow.Id, Version = 1, Definition = def, Note = null, PublishedAt = now, PublishedBy = null });
        await e.Store.SetFlowStateAsync(flow.Id, new FlowStatePatch { PublishedVersion = 1 }, new FlowStamp(now));
        var run = await e.FinishedAsync(await e.Service.StartRunAsync(flow.Id, new FlowRunRequest(), FlowsService.SystemCaller));
        Assert.Equal(FlowRunStatuses.Failed, run.Status);
        Assert.Equal("permission_denied", (string?)run.Error!["code"]);
        Assert.Equal("say", (string?)run.Error["nodeId"]);
        Assert.Empty(e.Ran);
        var row = (await e.Store.ListStepsAsync(run.Id, new FlowPageRequest(1, 5))).Items.First();
        Assert.Equal("failed", row.Status);
        Assert.Equal(1, row.Attempt);
    }
}
